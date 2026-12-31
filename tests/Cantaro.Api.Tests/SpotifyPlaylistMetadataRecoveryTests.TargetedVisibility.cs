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
    [InlineData(1)]
    [InlineData(2)]
    public async Task Sync_RealSpotifyRangeRecoversALostResponseWithoutReplayingTheRange(int loseAt)
    {
        await using var scenario = await Scenario.CreateAsync(12);
        var scope = scenario.Scope;
        var db = scope.Db;
        var handler = scenario.Handler;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [scenario.Writer], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var original = handler.Ids.ToArray();
        await PrepareBatchAsync(scenario, original);
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);
        Assert.Empty(handler.PlaylistWrites);

        db.ChangeTracker.Clear();
        await db.PlaylistEntries.ExecuteUpdateAsync(setters =>
            setters.SetProperty(entry => entry.Position, entry => entry.Position + original.Length));
        var entries = await db.PlaylistEntries.OrderBy(entry => entry.Position).ToArrayAsync();
        int[] positions = [3, 4, 0, 1, 2, 8, 9, 5, 6, 7, 10, 11];
        var target = positions.Select(index => original[index]).ToArray();
        for (var position = 0; position < positions.Length; position++) entries[positions[position]].Position = position;
        (await db.Playlists.SingleAsync()).SyncRevision++;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var visible = original;
        handler.AfterPlaylistMutation = _ =>
        {
            if (handler.PlaylistWrites.Count == loseAt) throw new HttpRequestException("Lost the Spotify reorder response.");
            visible = handler.RemoteIds.ToArray();
            return Task.CompletedTask;
        };
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal(Enumerable.Repeat(2, loseAt), handler.ReorderLengths);
        var interrupted = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(PlaylistSyncIssue.WriteUncertain, interrupted.LastSyncIssueCode);
        var edit = Assert.IsType<PlaylistEditCheckpoint>(PlaylistSyncBaseline.Parse(interrupted.PendingWriteJson)?.TrackWrite?.Edit);
        Assert.True(edit.SpotifyRangeMoves);
        Assert.Equal((loseAt - 1) * 2, edit.Completed);
        Assert.Equal(loseAt == 1 ? null : "snapshot-after-1", edit.LastRevision);
        Assert.Equal(4, edit.Steps.Length);

        db.ChangeTracker.Clear();
        clock.SetUtcNow(interrupted.NextAttemptAt!.Value);
        handler.AfterPlaylistMutation = null;
        handler.VisibleIdsAfterWrite = visible;
        await coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, automaticEnabled: true, default);
        var stale = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(loseAt, handler.PlaylistWrites.Count);
        Assert.Equal(interrupted.PendingWriteJson, stale.PendingWriteJson);
        handler.VisibleIdsAfterWrite = null;
        db.ChangeTracker.Clear();
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal([HttpMethod.Put, HttpMethod.Put], handler.PlaylistWrites);
        Assert.Equal([2, 2], handler.ReorderLengths);
        Assert.Equal(target, handler.RemoteIds);
        var settled = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(settled.LastSyncStatus == "success", settled.LastError);
        Assert.Null(settled.PendingWriteJson);
        var receipt = await PlaylistReceiptStore.ReadAsync(db, settled, default);
        Assert.Equal(handler.Revision, receipt?.ProviderRevision);
        Assert.Equal(target, receipt?.Items.Select(item => item.ExternalId));
    }

    [Theory]
    [InlineData(false, false, 105, 2)]
    [InlineData(false, true, 105, 2)]
    [InlineData(true, false, 105, 2)]
    [InlineData(true, true, 105, 2)]
    [InlineData(true, true, 105, 1)]
    [InlineData(true, true, 3, 1)]
    [InlineData(false, true, 6, 1)]
    [InlineData(false, true, 205, 2)]
    public async Task Sync_RealSpotifyBatchUsesTheSendBoundaryWhenThePreviousBatchIsStillVisible(
        bool replace, bool loseResponse, int targetSize, int staleAt)
    {
        await using var scenario = await Scenario.CreateAsync(targetSize);
        var scope = scenario.Scope;
        var db = scope.Db;
        var handler = scenario.Handler;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [new BatchOnlyWriter(scenario.Writer)],
            clock, NullLogger<PlaylistSyncCoordinator>.Instance);
        var target = handler.Ids.ToArray();
        var original = replace ? target.Take(3).Reverse().ToArray() : target[..3];
        await PrepareBatchAsync(scenario, original);
        var entries = await ReadEntryState(db).ToArrayAsync();
        var precedingRevision = handler.Revision;
        var preceding = original;
        var finishAt = (targetSize - (replace ? 0 : original.Length) + 99) / 100;
        handler.AfterPlaylistMutation = async ct =>
        {
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            var write = PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.TrackWrite;
            Assert.NotNull(write);
            Assert.True(write.SpotifyBatchInFlight);
            if (handler.PlaylistWrites.Count > staleAt) return;
            if (handler.PlaylistWrites.Count < staleAt)
            {
                Assert.Null(write.SpotifyCheckpoint);
                precedingRevision = handler.Revision;
                preceding = handler.RemoteIds.ToArray();
                return;
            }
            Assert.Equal(precedingRevision, write.SpotifyRequest?.PreviousRevision);
            Assert.Equal(handler.RemoteIds.Count, write.SpotifyRequest?.TargetOffset);
            Assert.Equal(replace && staleAt == 1, write.SpotifyRequest?.Replaces);
            Assert.Equal(target.Take(handler.RemoteIds.Count), handler.RemoteIds);
            handler.VisibleRevisionAfterWrite = precedingRevision;
            handler.VisibleIdsAfterWrite = preceding;
            if (loseResponse) throw new HttpRequestException("Response lost after Spotify applied the batch.");
        };

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        var methods = Enumerable.Range(0, staleAt).Select(index => index == 0 && replace ? HttpMethod.Put : HttpMethod.Post)
            .ToArray();
        Assert.Equal(methods, handler.PlaylistWrites);
        var applied = handler.RemoteIds.ToArray();
        Assert.Equal(target.Take(applied.Length), applied);
        Assert.Equal(Math.Min(targetSize, staleAt * 100 + (replace ? 0 : original.Length)), applied.Length);
        var pending = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var pendingWrite = PlaylistSyncBaseline.Parse(pending.PendingWriteJson)?.TrackWrite;
        Assert.NotNull(pendingWrite);
        Assert.Equal(loseResponse, pendingWrite.SpotifyBatchInFlight);
        db.ChangeTracker.Clear();

        if (loseResponse)
        {
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

            var blocked = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.Equal(PlaylistSyncIssue.WriteUncertain, blocked.LastSyncIssueCode);
            Assert.Equal(pending.PendingWriteJson, blocked.PendingWriteJson);
            Assert.Equal(pending.BaselineJson, blocked.BaselineJson);
            Assert.Equal(methods, handler.PlaylistWrites);
            Assert.Equal(applied, handler.RemoteIds);

            db.ChangeTracker.Clear();
            handler.VisibleRevisionAfterWrite = null;
            handler.VisibleIdsAfterWrite = null;
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);
        }
        else
        {
            Assert.Equal(PlaylistSyncIssue.VerifyingChanges, pending.LastSyncIssueCode);
            Assert.NotNull(pending.NextAttemptAt);
            handler.VisibleRevisionAfterWrite = null;
            handler.VisibleIdsAfterWrite = null;
            clock.SetUtcNow(pending.NextAttemptAt.Value);
            await coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id, scope.Link.Id, automaticEnabled: true, default);

        }
        var confirmed = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        var receipt = await PlaylistReceiptStore.ReadAsync(db, confirmed, default);
        Assert.Equal(handler.Revision, receipt?.ProviderRevision);
        Assert.Equal(target, receipt?.Items.Select(item => item.ExternalId));
        Assert.Equal(methods.Concat(Enumerable.Repeat(HttpMethod.Post, finishAt - staleAt)), handler.PlaylistWrites);
        Assert.Equal(target, handler.RemoteIds);
        Assert.Equal(entries, await ReadEntryState(db).ToArrayAsync());
    }

    [Fact]
    public async Task Sync_ChangedPlaylistBetweenBatchesKeepsFirstCheckpointWithoutSendingTheOldSuffix()
    {
        await using var scenario = await Scenario.CreateAsync(105);
        var scope = scenario.Scope;
        var db = scope.Db;
        var handler = scenario.Handler;
        var target = handler.Ids.ToArray();
        await PrepareBatchAsync(scenario, target.Take(3).Reverse().ToArray());
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [new BatchOnlyWriter(scenario.Writer)],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);
        handler.AfterPlaylistMutation = async ct =>
        {
            if (handler.PlaylistWrites.Count == 1)
                await db.Playlists.Where(item => item.Id == scope.Playlist.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SyncRevision, item => item.SyncRevision + 1), ct);
        };

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal([HttpMethod.Put], handler.PlaylistWrites);
        Assert.Equal(target[..100], handler.RemoteIds);
        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var write = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.TrackWrite);
        Assert.Equal(100, write.SpotifyCheckpoint?.Offset);
        Assert.Equal(handler.Revision, write.SpotifyCheckpoint?.Revision);
        Assert.False(write.SpotifyBatchInFlight);
        Assert.Null(write.SpotifyRequest);
    }

    private static async Task PrepareBatchAsync(Scenario scenario, string[] original)
    {
        var scope = scenario.Scope;
        var db = scope.Db;
        var handler = scenario.Handler;
        handler.RemoteIds.Clear();
        handler.RemoteIds.AddRange(original);
        var seededReceipt = PlaylistSyncBaseline.Parse(scope.Link.BaselineJson)!;
        var byId = seededReceipt.Items.ToDictionary(item => item.ExternalId!);
        scope.Link.BaselineJson = (seededReceipt with { Items = original.Select(id => byId[id]).ToList() }).Serialize();
        foreach (var catalogItem in await db.ProviderCatalogItems.ToListAsync())
        {
            catalogItem.TrackId = byId[catalogItem.ExternalId].TrackId;
            scope.VerifyMapping(catalogItem, $"Verified track {catalogItem.ExternalId}");
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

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
            PlaylistRemoteSnapshot expected, int? offset, Func<int, string, Task> checkpoint, CancellationToken ct,
            Func<int?, Task>? beforeSend = null, Func<Task>? onRejected = null)
            => writer.ReconcileBatchesAsync(account, id, tracks, expected, offset, checkpoint, ct, beforeSend, onRejected);
    }
}
