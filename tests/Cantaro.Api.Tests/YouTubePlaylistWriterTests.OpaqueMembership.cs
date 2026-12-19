using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task Coordinator_KeepsExactOpaqueDuplicateWhenEarlierCopyIsDeleted()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c", "b");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync();
        playlist.AllowDuplicateTracks = true;
        db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
            PlaylistId = playlistId, TrackId = tracks["b"], Position = 3 });
        await db.SaveChangesAsync();
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        var link = await db.ServicePlaylistMappings.SingleAsync();
        var entries = await ReadEntriesAsync();
        var receipts = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items;
        Assert.Equal(["item-0", "item-1", "item-2", "item-3"], receipts.Select(item => item.RemoteItemId));
        Assert.Equal(entries[1], receipts[1].DestinationBinding!.EntryId);
        var survivor = receipts[3].DestinationBinding;
        Assert.NotNull(survivor);
        Assert.Equal(entries[3], survivor.EntryId);
        Assert.NotEqual(receipts[1].DestinationBinding, survivor);
        var exportsBeforeSync = await ReadOpaqueExportIdsAsync(db);
        provider.ResolvedEntryIds.Clear();

        client.SetVideoIdAt(3, null);
        await client.DeletePlaylistItemAsync(Account, "item-1", ct);
        var writesBeforeSync = client.WriteCount;
        await SyncAndAssertAsync();
        await SyncAndAssertAsync();
        client.SetVideoIdAt(2, "b");
        await SyncAndAssertAsync();

        Task<List<Guid>> ReadEntriesAsync() => db.PlaylistEntries.OrderBy(entry => entry.Position)
            .Select(entry => entry.Id).ToListAsync(ct);

        async Task SyncAndAssertAsync()
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal([entries[0], entries[2], entries[3]], await ReadEntriesAsync());
            Assert.Equal([tracks["a"], tracks["c"], tracks["b"]], await ReadOpaqueMembershipAsync(db));
            var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items;
            Assert.Equal(["item-0", "item-2", "item-3"], baseline.Select(item => item.RemoteItemId));
            Assert.Equal(survivor, baseline[2].DestinationBinding);
            Assert.Equal(writesBeforeSync, client.WriteCount);
            Assert.Equal(exportsBeforeSync, await ReadOpaqueExportIdsAsync(db));
            Assert.DoesNotContain(survivor.EntryId, provider.ResolvedEntryIds);
        }
    }

    [Theory]
    [InlineData("stable", true)]
    [InlineData("stable", false)]
    [InlineData("legacy", true)]
    [InlineData("missing", true)]
    [InlineData("duplicate", true)]
    [InlineData("synthetic", true)]
    public async Task Coordinator_DeletesMissingReadableItemBesideOpaqueSlotOnlyWithStableIds(
        string identity, bool opaqueAtImport)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db,
            opaqueAtImport ? ["a", "c", "b"] : ["a", "b"]);
        var ct = CancellationToken.None;
        if (opaqueAtImport) client.SetVideoIdAt(1, null);
        provider.ChangeReadItem = item => !item.IsAvailable ? item with
        {
            RemoteItemId = identity switch
            {
                "missing" => null,
                "duplicate" => "item-0",
                "synthetic" => YouTubeService.MissingPlaylistItemIdPrefix + "1",
                _ => item.RemoteItemId
            }
        } : item;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var link = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal([tracks["a"], tracks["b"]], await ReadOpaqueMembershipAsync(db));
        if (identity == "legacy")
        {
            var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
            link.BaselineJson = (baseline with
            {
                Items = baseline.Items.Select(item => item with { RemoteItemId = null }).ToList()
            }).Serialize();
            await db.SaveChangesAsync(ct);
        }

        await client.DeletePlaylistItemAsync(Account, opaqueAtImport ? "item-2" : "item-1", ct);
        if (!opaqueAtImport)
        {
            await client.InsertPlaylistItemAsync(Account, "owned", "c", 1, ct);
            client.SetVideoIdAt(1, null);
        }
        var writesBeforeSync = client.WriteCount;
        for (var run = 0; run < 2; run++)
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            Assert.Equal("success", link.LastSyncStatus);
            Guid[] expected = identity == "stable" ? [tracks["a"]] : [tracks["a"], tracks["b"]];
            Assert.Equal(expected, await ReadOpaqueMembershipAsync(db));
            Assert.Equal(writesBeforeSync, client.WriteCount);
            Assert.DoesNotContain("b", await ReadOpaqueExportIdsAsync(db));
        }
    }

    [Fact]
    public async Task Coordinator_TracksOpaqueCopiesAcrossImportAndWriteVerification()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, _, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c", "b");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync();
        playlist.AllowDuplicateTracks = true;
        var link = await db.ServicePlaylistMappings.SingleAsync();
        AssertBaseline("item-0", "item-1", "item-2", "item-3");

        // The import initially deduplicates the local playlist. Enable and restore the second copy.
        db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
            PlaylistId = playlistId, TrackId = tracks["b"], Position = 3 });
        db.PlaylistEntries.Add(new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
            PlaylistId = playlistId, TrackId = tracks["d"], Position = 4 });
        await db.SaveChangesAsync();
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        AssertBaseline("item-0", "item-1", "item-2", "item-3", "item-4");
        var exportIds = await ReadOpaqueExportIdsAsync(db);

        client.SetVideoIdAt(1, null);
        client.SetVideoIdAt(3, null);
        client.SetVideoIdAt(4, null);
        await client.DeletePlaylistItemAsync(Account, "item-2", ct);
        var writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        AssertBaseline("item-0", "item-1", "item-3", "item-4");
        Assert.Equal([tracks["a"], tracks["b"], tracks["b"], tracks["d"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);
        Assert.Equal(exportIds, await ReadOpaqueExportIdsAsync(db));

        client.SetVideoIdAt(1, "b");
        client.SetVideoIdAt(2, "b");
        client.SetVideoIdAt(3, "d");
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        AssertBaseline("item-0", "item-1", "item-3", "item-4");
        Assert.Equal([tracks["a"], tracks["b"], tracks["b"], tracks["d"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);

        client.SetVideoIdAt(1, null);
        await client.DeletePlaylistItemAsync(Account, "item-3", ct);
        writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        AssertBaseline("item-0", "item-1", "item-4");
        Assert.Equal([tracks["a"], tracks["b"], tracks["d"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);

        void AssertBaseline(params string[] ids)
        {
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal(ids, PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items.Select(item => item.RemoteItemId));
        }
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    public async Task Coordinator_DefersMissingMembershipWhenOpaqueItemIdIsUncertain(string uncertainty)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var link = await db.ServicePlaylistMappings.SingleAsync();
        if (uncertainty == "legacy")
        {
            var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
            link.BaselineJson = (baseline with { Items = baseline.Items.Select(item => item with { RemoteItemId = null }).ToList() })
                .Serialize();
            await db.SaveChangesAsync();
        }
        else if (uncertainty == "missing")
            provider.ChangeReadItem = item => item.IsAvailable ? item : item with { RemoteItemId = null };
        else
            provider.ChangeReadItem = item => item with { RemoteItemId = "item-1" };

        client.SetVideoIdAt(1, null);
        await client.DeletePlaylistItemAsync(Account, "item-2", ct);
        var writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal([tracks["a"], tracks["b"], tracks["c"]], await ReadOpaqueMembershipAsync(db));
        Assert.Equal(writesBeforeSync, client.WriteCount);
        Assert.Equal(["a"], await ReadOpaqueExportIdsAsync(db));
    }

    private static ApplicationDbContext CreateOpaqueMembershipDb()
        => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<(Dictionary<string, Guid> Tracks, FakeClient Client, CoordinatorProvider Provider,
        PlaylistSyncCoordinator Coordinator)> SeedOpaqueMembershipAsync(ApplicationDbContext db, params string[] videoIds)
    {
        var tracks = new[] { "a", "b", "c", "d" }.ToDictionary(id => id, _ => Guid.NewGuid(), StringComparer.Ordinal);
        db.Tracks.AddRange(tracks.Values.Select(id => new Track { Id = id }));
        db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = Account.ConnectedServiceAccountId, UserId = Account.UserId, Service = "youtube",
            ExternalAccountId = Account.ExpectedExternalAccountId!, ConnectionState = "connected"
        });
        await db.SaveChangesAsync();
        var client = new FakeClient(videoIds);
        var provider = new CoordinatorProvider(client, tracks, unavailableHasTrack: false);
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [new YouTubePlaylistWriter(client)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
        return (tracks, client, provider, coordinator);
    }

    private static Task<List<Guid>> ReadOpaqueMembershipAsync(ApplicationDbContext db)
        => db.PlaylistEntries.OrderBy(item => item.Position).Select(item => item.TrackId!.Value).ToListAsync();

    private static Task<List<string>> ReadOpaqueExportIdsAsync(ApplicationDbContext db)
        => db.PlaylistExportAttempts.OrderBy(item => item.ExternalTrackId).Select(item => item.ExternalTrackId).ToListAsync();
}
