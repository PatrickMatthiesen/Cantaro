using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Coordinator_ReleasesOnlyTheRemovedYouTubeSlotAfterAnotherLinkClearsItsHold(int index)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a");
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", default);
        (await db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
        var copies = Enumerable.Range(1, 2).Select(position => new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, PlaylistId = playlistId, TrackId = tracks["b"], Position = position
        }).ToArray();
        db.PlaylistEntries.AddRange(copies);
        await db.SaveChangesAsync();
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", default);
        Assert.Equal(["item-0", "item-1", "item-2"], client.ItemIds);
        provider.ReadBindingDb = db;
        provider.UseExportReadGuard = true;

        var other = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlistId, UserId = Account.UserId, Service = "spotify",
            ConnectedServiceAccount = new ConnectedServiceAccount
            {
                Id = Account.ConnectedServiceAccountId + 1, UserId = Account.UserId, Service = "spotify",
                ExternalAccountId = "spotify-account", ConnectionState = "connected"
            },
            ConnectedServiceAccountId = Account.ConnectedServiceAccountId + 1,
            ExternalAccountId = "spotify-account", ServicePlaylistId = "other", SyncMode = "bidirectional"
        };
        var receipt = new PlaylistSyncItem(tracks["b"], null, "spotify-b", "spotify", PlaylistDestinationBinding.From(other, copies[index]));
        var clean = new PlaylistSyncBaseline([receipt]);
        other.BaselineJson = (clean with { HeldRecordings = new() { [copies[index].Id] = Guid.NewGuid() } }).Serialize();
        db.Add(other);
        await db.SaveChangesAsync();
        var original = await ReadOpaqueEntryIdsAsync(db);
        await client.DeletePlaylistItemAsync(Account, $"item-{index + 1}", default);
        var writesBeforeSync = client.WriteCount;
        for (var pass = 0; pass < 2; pass++)
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", default);
            Assert.Equal(original, await ReadOpaqueEntryIdsAsync(db));
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Service == "youtube");
            var waiting = Assert.Single(PlaylistSyncBaseline.Parse(link.BaselineJson)!.DeferredRemovals!);
            Assert.Equal(copies[index].Id, waiting.EntryId);
        }
        other.BaselineJson = clean.Serialize();
        await db.SaveChangesAsync();
        for (var pass = 0; pass < 2; pass++)
        {
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", default);
            Assert.Equal([original[0], copies[1 - index].Id], await ReadOpaqueEntryIdsAsync(db));
            Assert.Equal(writesBeforeSync, client.WriteCount);
            Assert.Equal(["item-0", $"item-{2 - index}"], client.ItemIds);
        }
    }

    [Fact]
    public async Task ReconcileAsync_PreservesAnExactSurvivorDuringAReorder()
    {
        var client = new FakeClient("a", "b", "b", null, "c");
        var writer = new YouTubePlaylistWriter(client);

        await writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["c", "a", "b"], client.Snapshot(),
            new Dictionary<string, string> { ["item-1"] = "b" }, CancellationToken.None);

        Assert.Equal(["item-2"], client.DeletedItemIds);
        Assert.Equal(["item-4"], client.MovedItemIds);
        Assert.Equal(["item-4", "item-0", "item-1", "item-3"], client.ItemIds);
        Assert.Empty(client.InsertedVideoIds);
        Assert.Equal(1, client.ReadCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("item-0")]
    [InlineData("item-1")]
    public async Task ReconcileAsync_RejectsMissingWrongVideoOrUnavailableSurvivorBeforeWriting(string retainedId)
    {
        var client = new FakeClient("a", "b", "b", "b");
        client.SetUnavailableAt(1);
        var writer = new YouTubePlaylistWriter(client);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ReconcileKeepingOccurrencesAsync(
            Account, "owned", ["a", "b"], client.Snapshot(),
            new Dictionary<string, string> { [retainedId] = "b" }, CancellationToken.None));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(0, client.WriteCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Coordinator_DeletesTheExactReadableDuplicateRemovedLocally(bool removeFirst, bool restoreFirst)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync(ct);
        playlist.AllowDuplicateTracks = true;
        var copies = Enumerable.Range(1, 2).Select(position => new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, PlaylistId = playlistId,
            TrackId = tracks["b"], Position = position
        }).ToArray();
        db.PlaylistEntries.AddRange(copies);
        await db.SaveChangesAsync(ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        Assert.Equal(["b", "b"], client.InsertedVideoIds);
        Assert.Equal(["item-0", "item-1", "item-2"], client.ItemIds);

        provider.ReadBindingDb = db;
        provider.UseExportReadGuard = true;
        if (restoreFirst)
        {
            client.SetVideoIdAt(1, null);
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            await AssertReceiptsAsync();
            client.SetVideoIdAt(1, "b");
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        }
        await AssertReceiptsAsync();

        var removedIndex = removeFirst ? 0 : 1;
        var survivingIndex = 1 - removedIndex;
        var survivorId = $"item-{survivingIndex + 1}";
        var deletedId = $"item-{removedIndex + 1}";
        var entries = await ReadOpaqueEntryIdsAsync(db);
        Assert.True(await new MusicLibraryQueryService(db)
            .RemoveEntryFromPlaylistAsync(copies[removedIndex].Id, playlistId, Account.UserId, ct));

        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);

        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
        Assert.Multiple(
            () => Assert.Equal([deletedId], client.DeletedItemIds),
            () => Assert.Equal(["item-0", survivorId], client.ItemIds),
            () => Assert.True(link.LastSyncStatus == "success", link.LastError ?? link.LastSyncStatus),
            () => Assert.Null(link.PendingWriteJson),
            () => Assert.Equal(3, client.WriteCount));
        Assert.Equal([entries[0], copies[survivingIndex].Id], await ReadOpaqueEntryIdsAsync(db));
        var survivor = Assert.Single((await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items, item => item.ExternalId == "b");
        Assert.Equal(survivorId, survivor.RemoteItemId);
        Assert.Equal(PlaylistDestinationBinding.From(link, copies[survivingIndex]), survivor.DestinationBinding);

        async Task AssertReceiptsAsync()
        {
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            Assert.True(link.LastSyncStatus == "success", link.LastError ?? link.LastSyncStatus);
            var receipts = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items.Where(item => item.ExternalId == "b").ToArray();
            Assert.Equal(["item-1", "item-2"], receipts.Select(item => item.RemoteItemId));
            Assert.Equal(copies.Select(entry => PlaylistDestinationBinding.From(link, entry)),
                receipts.Select(item => item.DestinationBinding));
        }
    }

    [Fact]
    public async Task Coordinator_RefusesToDeleteAReplacementForTheSecondReadableDuplicate()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, _, link) = await SeedVerifiedOpaqueDuplicatesAsync(db);
        var ct = CancellationToken.None;
        provider.ReadBindingDb = db;
        provider.UseExportReadGuard = true;
        var entries = await ReadOpaqueEntryIdsAsync(db);
        Assert.True(await new MusicLibraryQueryService(db)
            .RemoveEntryFromPlaylistAsync(entries[3], link.PlaylistId, Account.UserId, ct));

        var writesBeforeReplacement = client.WriteCount;
        var replacingProvider = new ReplacingDuplicateProvider(provider, async () =>
        {
            Assert.Equal(writesBeforeReplacement, client.WriteCount);
            var original = client.Snapshot().Tracks[3];
            Assert.Equal("item-3", original.RemoteItemId);
            await client.DeletePlaylistItemAsync(Account, "item-3", ct);
            Assert.Equal("item-4", await client.InsertPlaylistItemAsync(Account, "owned", "b", 3, ct));
            Assert.Equal(original with { RemoteItemId = "item-4" }, client.Snapshot().Tracks[3]);
        });
        var coordinator = new PlaylistSyncCoordinator(db, [replacingProvider], [new YouTubePlaylistWriter(client)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(Account.UserId, link.PlaylistId, "youtube", ct);

        var savedLink = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
        Assert.Multiple(
            () => Assert.Equal(["item-3"], client.DeletedItemIds),
            () => Assert.Equal(["item-0", "item-1", "item-2", "item-4"], client.ItemIds),
            () => Assert.Equal(writesBeforeReplacement + 2, client.WriteCount),
            () => Assert.Equal("The platform playlist changed during sync. Cantaro will read it again before writing.", savedLink.LastError),
            () => Assert.Null(savedLink.PendingWriteJson));

        var replacementId = await SyncAndAssertAsync();
        Assert.Equal(replacementId, await SyncAndAssertAsync());

        async Task<Guid> SyncAndAssertAsync()
        {
            await coordinator.RunAsync(Account.UserId, link.PlaylistId, "youtube", ct);

            var syncedLink = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            var local = await db.PlaylistEntries.AsNoTracking().Where(entry => entry.PlaylistId == link.PlaylistId)
                .OrderBy(entry => entry.Position).ToListAsync(ct);
            Assert.Multiple(
                () => Assert.True(syncedLink.LastSyncStatus == "success", syncedLink.LastError ?? syncedLink.LastSyncStatus),
                () => Assert.Null(syncedLink.PendingWriteJson),
                () => Assert.Equal(["item-0", "item-1", "item-2", "item-4"], client.ItemIds),
                () => Assert.Equal(writesBeforeReplacement + 2, client.WriteCount),
                () => Assert.Equal([tracks["a"], tracks["b"], tracks["c"], tracks["b"]], local.Select(entry => entry.TrackId)));
            Assert.Equal(entries.Take(3), local.Take(3).Select(entry => entry.Id));
            Assert.DoesNotContain(local[3].Id, entries);
            var receipts = (await PlaylistReceiptStore.ReadAsync(db, syncedLink, default))!.Items.Where(item => item.ExternalId == "b").ToArray();
            Assert.Equal(["item-1", "item-4"], receipts.Select(item => item.RemoteItemId));
            Assert.Equal([PlaylistDestinationBinding.From(syncedLink, local[1]), PlaylistDestinationBinding.From(syncedLink, local[3])],
                receipts.Select(item => item.DestinationBinding));
            return local[3].Id;
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Coordinator_PropagatesSimultaneousRemovalsOfDifferentReadableDuplicates(
        bool removeFirstLocally, bool hasUnrelatedOpaqueSlot)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (_, client, provider, coordinator, link) = await SeedVerifiedOpaqueDuplicatesAsync(db);
        var ct = CancellationToken.None;
        provider.ReadBindingDb = db;
        provider.UseExportReadGuard = true;
        var entries = await ReadOpaqueEntryIdsAsync(db);
        var locallyRemovedIndex = removeFirstLocally ? 1 : 3;
        var remotelyRemovedId = removeFirstLocally ? "item-3" : "item-1";
        Assert.True(await new MusicLibraryQueryService(db)
            .RemoveEntryFromPlaylistAsync(entries[locallyRemovedIndex], link.PlaylistId, Account.UserId, ct));
        await client.DeletePlaylistItemAsync(Account, remotelyRemovedId, ct);
        string[] expectedItemIds = ["item-0", "item-2"];
        if (hasUnrelatedOpaqueSlot)
        {
            var position = client.ItemIds.Length;
            var opaqueId = await client.InsertPlaylistItemAsync(Account, "owned", "d", position, ct);
            client.SetVideoIdAt(position, null);
            expectedItemIds = [.. expectedItemIds, opaqueId];
        }
        var writesBeforeSync = client.WriteCount;
        var insertsBeforeSync = client.InsertCount;

        await SyncAndAssertAsync();
        await SyncAndAssertAsync();

        async Task SyncAndAssertAsync()
        {
            await coordinator.RunAsync(Account.UserId, link.PlaylistId, "youtube", ct);

            var localEntries = await ReadOpaqueEntryIdsAsync(db);
            Assert.Multiple(
                () => Assert.True(link.LastSyncStatus == "success", link.LastError ?? link.LastSyncStatus),
                () => Assert.Null(link.PendingWriteJson),
                () => Assert.Equal([entries[0], entries[2]], localEntries),
                () => Assert.Equal(expectedItemIds, client.ItemIds),
                () => Assert.Equal([remotelyRemovedId, $"item-{locallyRemovedIndex}"], client.DeletedItemIds),
                () => Assert.Equal(writesBeforeSync + 1, client.WriteCount),
                () => Assert.Equal(insertsBeforeSync, client.InsertCount));
        }
    }

    private sealed class ReplacingDuplicateProvider(CoordinatorProvider provider, Func<Task> replaceDuplicate)
        : IPlaylistSyncProvider
    {
        private int readCount;

        public string PlatformId => provider.PlatformId;

        public async Task<PlaylistRemoteSnapshot> ReadAsync(
            PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        {
            if (++readCount == 2) await replaceDuplicate();
            return await provider.ReadAsync(account, playlistId, cancellationToken);
        }

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
            => provider.ResolveAsync(account, entry, cancellationToken);

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
            PlatformAccountContext account, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
