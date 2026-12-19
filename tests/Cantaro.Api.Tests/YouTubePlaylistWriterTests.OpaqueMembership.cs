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
