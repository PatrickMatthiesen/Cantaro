using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistMetadataRecoveryTests
{
    [Theory]
    [InlineData("append", false, false)]
    [InlineData("move", false, false)]
    [InlineData("remove", false, false)]
    [InlineData("batch", false, false)]
    [InlineData("append", true, false)]
    [InlineData("append", false, true)]
    public async Task Sync_ConfirmedTargetedSpotifyWriteWaitsForSnapshotVisibility(
        string mutation, bool originalListVisible, bool independentAddition)
    {
        const string addedId = "localAddition";
        const string independentId = "remoteAddition";
        await using var scenario = await Scenario.CreateAsync(mutation == "batch" ? 7 : 2);
        var scope = scenario.Scope;
        var db = scope.Db;
        var handler = scenario.Handler;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        IPlaylistWriter writer = mutation == "batch" ? new BatchOnlyWriter(scenario.Writer) : scenario.Writer;
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [writer], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        var seededReceipt = PlaylistSyncBaseline.Parse(scope.Link.BaselineJson)!;
        foreach (var catalogItem in await db.ProviderCatalogItems.ToListAsync())
        {
            catalogItem.TrackId = seededReceipt.Items.Single(item => item.ExternalId == catalogItem.ExternalId).TrackId;
            scope.VerifyMapping(catalogItem, $"Verified track {catalogItem.ExternalId}");
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Empty(handler.PlaylistWrites);
        var originalLink = await ReadLinkAsync();
        Assert.True(originalLink.LastSyncStatus == "success", originalLink.LastError);
        var originalReceipt = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, originalLink, default));
        var originalRevision = handler.Revision;
        Assert.Equal(originalRevision, originalReceipt.ProviderRevision);
        Assert.Equal(handler.Ids, originalReceipt.Items.Select(item => item.ExternalId));

        db.ChangeTracker.Clear();
        var move = mutation == "move";
        var remove = mutation == "remove";
        if (move)
        {
            var entries = await db.PlaylistEntries.OrderBy(entry => entry.Position).ToArrayAsync();
            entries[0].Position = 2;
            await db.SaveChangesAsync();
            entries[1].Position = 0;
            await db.SaveChangesAsync();
            entries[0].Position = 1;
        }
        else if (remove)
        {
            db.PlaylistEntries.Remove(await db.PlaylistEntries.SingleAsync(item => item.Position == 1));
        }
        else
        {
            var entry = scope.AddEntry("Independent local track", "local-source");
            entry.Position = handler.Ids.Count;
            AddVerifiedDestination(scope, entry, addedId);
        }
        (await db.Playlists.SingleAsync()).SyncRevision++;
        await db.SaveChangesAsync();
        var editedEntries = await ReadEntryState(db).ToArrayAsync();
        var target = move ? handler.Ids.Reverse().ToArray() : remove ? handler.Ids.Take(1).ToArray() : handler.Ids.Append(addedId).ToArray();
        var method = move ? HttpMethod.Put : remove ? HttpMethod.Delete : HttpMethod.Post;

        // The write response carries the successor, while both reads around the items page still report the old snapshot.
        handler.VisibleRevisionAfterWrite = originalRevision;
        if (originalListVisible) handler.VisibleIdsAfterWrite = handler.Ids;
        db.ChangeTracker.Clear();
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal(method, Assert.Single(handler.PlaylistWrites));
        Assert.Equal(target, handler.RemoteIds);
        var successor = handler.Revision;
        Assert.NotEqual(originalRevision, successor);
        Assert.Collection(handler.PlaylistReadsAfterWrite,
            metadata => Assert.Equal((originalRevision, (string[]?)null), metadata),
            items =>
            {
                Assert.Null(items.Revision);
                Assert.Equal(originalListVisible ? handler.Ids : target, items.Ids);
            },
            metadata => Assert.Equal((originalRevision, (string[]?)null), metadata));

        var pending = await ReadLinkAsync();
        Assert.True(pending.LastSyncStatus == "pending", $"Sync status '{pending.LastSyncStatus}'. {pending.LastError}");
        Assert.Equal(PlaylistSyncIssue.VerifyingChanges, pending.LastSyncIssueCode);
        Assert.Null(pending.LastError);
        Assert.NotNull(pending.NextAttemptAt);
        Assert.True(pending.NextAttemptAt > clock.GetUtcNow());
        Assert.Equal(originalLink.BaselineJson, pending.BaselineJson);
        var retained = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, pending, default));
        Assert.Equal(originalReceipt.Items, retained.Items);
        Assert.Equal(editedEntries, await ReadEntryState(db).ToArrayAsync());

        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(pending.PendingWriteJson));
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        Assert.Equal(originalRevision, intent.ProviderRevision);
        Assert.Equal(handler.Ids, write.Before);
        Assert.Equal(target, write.Target);
        Assert.Equal(clock.GetUtcNow(), write.SpotifyAcceptedAt);
        if (move || remove)
        {
            var edit = Assert.IsType<PlaylistEditCheckpoint>(write.Edit);
            Assert.Equal(move, Assert.Single(edit.Steps).MoveTo.HasValue);
            Assert.Equal(1, edit.Completed);
            Assert.Equal(successor, edit.LastRevision);
        }
        else if (mutation == "batch")
        {
            var checkpoint = Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint);
            Assert.Equal((8, successor), (checkpoint.Offset, checkpoint.Revision));
        }
        else
        {
            var append = Assert.IsType<PlaylistAppendCheckpoint>(write.Append);
            Assert.Null(append.InsertAt);
            Assert.Equal(successor, append.Confirmation);
            Assert.Equal(editedEntries[^1].Id, Assert.Single(intent.Items).DestinationBinding?.EntryId);
        }

        if (originalListVisible)
        {
            await RunRetryAsync(pending.NextAttemptAt!.Value);
            var stillPending = await ReadLinkAsync();
            Assert.Equal("pending", stillPending.LastSyncStatus);
            Assert.Equal(PlaylistSyncIssue.VerifyingChanges, stillPending.LastSyncIssueCode);
            Assert.Equal(pending.BaselineJson, stillPending.BaselineJson);
            Assert.Equal(pending.PendingWriteJson, stillPending.PendingWriteJson);
            Assert.True(stillPending.NextAttemptAt > clock.GetUtcNow());
            Assert.Equal(method, Assert.Single(handler.PlaylistWrites));
            pending = stillPending;
        }

        handler.VisibleRevisionAfterWrite = null;
        handler.VisibleIdsAfterWrite = null;
        if (independentAddition)
        {
            handler.RemoteIds.Add(independentId);
            handler.Revision = "snapshot-after-independent-addition";
        }
        await RunRetryAsync(pending.NextAttemptAt!.Value);

        Assert.Equal(handler.Revision, handler.PlaylistReadsAfterWrite.First().Revision);
        if (mutation == "batch") Assert.Single(handler.PlaylistReadsAfterWrite, read => read.Ids is not null);
        Assert.Equal(method, Assert.Single(handler.PlaylistWrites));
        Assert.Equal(independentAddition ? target.Append(independentId) : target, handler.RemoteIds);
        var settled = await ReadLinkAsync();
        Assert.True(settled.LastSyncStatus == "success", $"Sync status '{settled.LastSyncStatus}'. {settled.LastError}");
        Assert.Null(settled.LastSyncIssueCode);
        Assert.Null(settled.LastError);
        Assert.Null(settled.NextAttemptAt);
        Assert.Null(settled.PendingWriteJson);
        var receipt = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, settled, default));
        Assert.Equal(handler.Revision, receipt.ProviderRevision);
        Assert.Equal(handler.RemoteIds, receipt.Items.Select(item => item.ExternalId));
        var finalEntries = await ReadEntryState(db).ToArrayAsync();
        Assert.Equal(editedEntries, independentAddition ? finalEntries[..^1] : finalEntries);
        if (independentAddition)
        {
            var importedId = finalEntries[^1].ObservationId;
            var imported = await db.TrackObservations.AsNoTracking().SingleAsync(item => item.Id == importedId);
            Assert.Equal(("spotify", independentId), (imported.SourceType, imported.ExternalId));
        }

        Task<ServicePlaylistMapping> ReadLinkAsync() => db.ServicePlaylistMappings.AsNoTracking().SingleAsync();

        Task RunRetryAsync(DateTimeOffset due)
        {
            handler.PlaylistReadsAfterWrite.Clear();
            clock.SetUtcNow(due);
            db.ChangeTracker.Clear();
            return coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, automaticEnabled: true, default);
        }
    }

    // Exercise the same full projection as a new cross-provider match. Use
    // the real Spotify writer, without advertising its pre-matched shortcuts.
    private sealed class BatchOnlyWriter(ISpotifyPlaylistBatchWriter writer) : ISpotifyPlaylistBatchWriter
    {
        public string PlatformId => writer.PlatformId;
        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task ValidateDestinationAsync(PlatformAccountContext account, string id, CancellationToken ct) => throw new NotSupportedException();
        public Task ReconcileAsync(PlatformAccountContext account, string id, IReadOnlyList<string> tracks,
            PlaylistRemoteSnapshot expected, CancellationToken ct) => throw new NotSupportedException();
        public Task ReconcileBatchesAsync(PlatformAccountContext account, string id, IReadOnlyList<string> tracks,
            PlaylistRemoteSnapshot expected, int? offset, Func<int, string, Task> checkpoint, CancellationToken ct)
            => writer.ReconcileBatchesAsync(account, id, tracks, expected, offset, checkpoint, ct);
    }
}
