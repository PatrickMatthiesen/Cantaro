using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistAppendRecoveryTests
{
    private const int YouTubeAdditions = 12;
    private const int YouTubeBatchCap = 25;
    private const int InterruptedAfter = 4;
    private const string PhoneVideoId = "phone-video";
    private static readonly TimeSpan YouTubeQuotaDelay = TimeSpan.FromMinutes(7);

    [Fact]
    public async Task Sync_YouTubeAcceptedBatchWaitsForFreshMembershipWithoutReinserting()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: true, YouTubeAdditions);
        var clock = BatchClock();
        await using var inspection = scope.NewContext();
        var originalEntries = await ReadEntryState(inspection).ToArrayAsync();
        var baselineBefore = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(scope.Link.BaselineJson));
        provider.ReturnStaleConfirmation = true;

        var pending = await RunFreshSyncAsync(scope, provider, clock);

        Assert.Equal(("pending", PlaylistSyncIssue.VerifyingChanges), (pending.LastSyncStatus, pending.LastSyncIssueCode));
        Assert.Null(pending.LastError);
        Assert.Equal(clock.GetUtcNow().AddSeconds(1), pending.NextAttemptAt);
        var retained = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(inspection, pending, default));
        Assert.Equal(baselineBefore.ProviderRevision, retained.ProviderRevision);
        Assert.Equal(baselineBefore.Items, retained.Items);
        Assert.Equal(originalEntries, await ReadEntryState(inspection).ToArrayAsync());
        var batch = Assert.Single(provider.Batches);
        AssertBatch(batch, ids, ids.Length);
        Assert.Null(batch.Intent.TrackWrite!.YouTubeAcceptedAt);
        Assert.All(batch.Checkpoints.Take(ids.Length - 1), checkpoint => Assert.Null(checkpoint.TrackWrite!.YouTubeAcceptedAt));
        Assert.Equal(batch.Checkpoints[^1].Serialize(), pending.PendingWriteJson);
        var write = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(pending.PendingWriteJson)?.TrackWrite);
        Assert.False(write.Completed);
        Assert.Equal(clock.GetUtcNow(), write.YouTubeAcceptedAt);
        var applied = provider.Remote;
        var inserted = applied.Tracks.Skip(provider.Original.Tracks.Count).ToArray();
        Assert.Equal(ids, inserted.Select(slot => slot.ExternalId));
        Assert.Equal(inserted.Select(slot => slot.RemoteItemId), write.Append!.InsertedItemIds);
        Assert.Equal(ids, provider.AttemptedInserts);
        Assert.Equal((2, 1, 1), provider.Reads);
        Assert.False(provider.ReturnStaleConfirmation);

        var early = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);
        Assert.Equal(pending.PendingWriteJson, early.PendingWriteJson);
        Assert.Equal(pending.NextAttemptAt, early.NextAttemptAt);
        Assert.Equal((2, 1, 1), provider.Reads);

        clock.Advance(TimeSpan.FromSeconds(1));
        var confirmed = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);

        Assert.Equal((3, 2, 1), provider.Reads);
        Assert.Same(batch, Assert.Single(provider.Batches));
        Assert.Equal(ids, provider.AttemptedInserts);
        Assert.Same(applied, provider.Remote);
        Assert.Equal(originalEntries, await ReadEntryState(inspection).ToArrayAsync());
        await AssertAcceptedBatchStateAsync(scope, provider, confirmed, held: true);
        await AssertStableBatchAsync(scope, provider, clock, confirmed, held: true);
    }

    [Theory]
    [InlineData(false, YouTubeAdditions)]
    [InlineData(true, YouTubeAdditions)]
    [InlineData(false, YouTubeBatchCap + 2)]
    [InlineData(true, YouTubeBatchCap + 2)]
    public async Task Sync_YouTubeVerifiedAdditionsUseOneBatchPerRun(bool held, int count)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held, count);
        var clock = BatchClock();
        await using var inspection = scope.NewContext();
        var originalEntries = await ReadEntryState(inspection).ToArrayAsync();
        var firstCount = Math.Min(YouTubeBatchCap, count);

        var first = await RunFreshSyncAsync(scope, provider, clock);

        Assert.Empty(provider.OtherCalls);
        AssertBatch(Assert.Single(provider.Batches), ids[..firstCount], firstCount);
        Assert.Equal(ids[..firstCount], provider.AttemptedInserts);
        Assert.Equal(ids[..firstCount], provider.Remote.Tracks.Skip(provider.Original.Tracks.Count).Select(slot => slot.ExternalId));
        Assert.Equal((2, 1, 1), provider.Reads);
        await AssertAcceptedBatchStateAsync(scope, provider, first, held);
        var completed = first;
        if (count > firstCount)
        {
            Assert.Equal("pending", first.LastSyncStatus);
            Assert.Equal(clock.GetUtcNow().AddSeconds(1), first.NextAttemptAt);
            var early = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);
            Assert.Equal(first.NextAttemptAt, early.NextAttemptAt);
            Assert.Single(provider.Batches);
            Assert.Equal((2, 1, 1), provider.Reads);

            clock.Advance(TimeSpan.FromSeconds(1));
            completed = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);

            Assert.Equal(2, provider.Batches.Count);
            AssertBatch(provider.Batches[1], ids[firstCount..], count - firstCount);
            Assert.Equal(ids, provider.AttemptedInserts);
            Assert.Equal(ids, provider.Remote.Tracks.Skip(provider.Original.Tracks.Count).Select(slot => slot.ExternalId));
            Assert.Equal((4, 2, 2), provider.Reads);
            await AssertAcceptedBatchStateAsync(scope, provider, completed, held);
        }

        Assert.Equal(originalEntries, await ReadEntryState(inspection).ToArrayAsync());
        await AssertStableBatchAsync(scope, provider, clock, completed, held);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_YouTubeInterruptedBatchRecoversItsPrefixAndPreservesUnrelatedSlots(bool lostResponse)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: true, YouTubeAdditions);
        var clock = BatchClock();
        await using var inspection = scope.NewContext();
        var originalEntries = await ReadEntryState(inspection).ToArrayAsync();
        if (lostResponse)
            provider.LoseResponseOn = ids[InterruptedAfter];
        else
            provider.RejectInsertFor = ids[InterruptedAfter];

        var failed = await RunFreshSyncAsync(scope, provider, clock);

        var first = Assert.Single(provider.Batches);
        AssertBatch(first, ids, InterruptedAfter);
        Assert.Equal(ids[..(InterruptedAfter + 1)], provider.AttemptedInserts);
        Assert.Equal((1, 1, 1), provider.Reads);
        var pending = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(failed.PendingWriteJson));
        Assert.Equal(first.Checkpoints[^1].TrackWrite!.Append!.InsertedItemIds, pending.TrackWrite!.Append!.InsertedItemIds);
        Assert.Equal(!lostResponse, pending.TrackWrite.Append.Rejected);
        Assert.Null(pending.TrackWrite.YouTubeAcceptedAt);
        Assert.Equal(BeforeRevision, PlaylistSyncBaseline.Parse(failed.BaselineJson)!.ProviderRevision);
        Assert.Equal(originalEntries, await ReadEntryState(inspection).ToArrayAsync());
        var appliedCount = InterruptedAfter + (lostResponse ? 1 : 0);
        var appliedPrefix = provider.Remote.Tracks.Select(PositionAndIdentity).ToArray();
        Assert.Equal(ids[..appliedCount], appliedPrefix.Skip(provider.Original.Tracks.Count).Select(slot => slot.ExternalId));

        TrackObservation? phone = null;
        if (lostResponse)
        {
            Assert.Equal(("error", PlaylistSyncIssue.WriteUncertain), (failed.LastSyncStatus, failed.LastSyncIssueCode));
            phone = await AddPhoneSongAsync(scope, provider);
        }
        else
        {
            Assert.Equal("rate_limited", failed.LastSyncStatus);
            Assert.Equal(clock.GetUtcNow() + YouTubeQuotaDelay, failed.NextAttemptAt);
        }

        var retryAt = Assert.IsType<DateTimeOffset>(failed.NextAttemptAt);
        clock.Advance(retryAt - clock.GetUtcNow() - TimeSpan.FromSeconds(1));
        var waiting = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);
        Assert.Equal(failed.PendingWriteJson, waiting.PendingWriteJson);
        Assert.Equal((1, 1, 1), provider.Reads);
        Assert.Single(provider.Batches);

        var beforeRetry = provider.Remote;
        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);

        Assert.Equal(2, provider.Batches.Count);
        var resumed = provider.Batches[1];
        AssertBatch(resumed, ids[appliedCount..], ids.Length - appliedCount);
        Assert.Equal(beforeRetry.Tracks.Select(PositionAndIdentity), resumed.Expected.Tracks.Select(PositionAndIdentity));
        Assert.Equal(beforeRetry.Tracks.Select(PositionAndIdentity),
            provider.Remote.Tracks.Take(beforeRetry.Tracks.Count).Select(PositionAndIdentity));
        Assert.Equal(ids[..(InterruptedAfter + 1)].Concat(ids[appliedCount..]), provider.AttemptedInserts);
        Assert.Equal(ids, provider.Remote.Tracks.Select(slot => slot.ExternalId).Where(ids.Contains));
        Assert.Equal((3, 2, 2), provider.Reads);
        await AssertAcceptedBatchStateAsync(scope, provider, recovered, held: true);

        var local = await ReadEntryState(inspection).ToArrayAsync();
        if (phone is null)
            Assert.Equal(originalEntries, local);
        else
        {
            var imported = Assert.Single(local, entry => entry.ObservationId == phone.Id);
            Assert.Equal((phone.TrackId, "youtube"), (imported.TrackId, imported.SourceService));
            Assert.Equal(originalEntries, local.Where(entry => entry.Id != imported.Id)
                .Select((entry, position) => entry with { Position = position }));
            var slots = await inspection.PlaylistSourceOccurrences.AsNoTracking().ToArrayAsync();
            Assert.Equal(imported.Id, Assert.Single(slots, slot => slot.ExternalId == PhoneVideoId).EntryId);
        }
        await AssertStableBatchAsync(scope, provider, clock, recovered, held: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_YouTubeRestartDistinguishesAnUnsentInsertFromAnUnknownResponse(bool requestStarted)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: true, count: 3);
        var clock = BatchClock();
        provider.InterruptBeforeNextRequest = !requestStarted;

        var interrupted = await RunFreshSyncAsync(scope, provider, clock);

        var saved = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(interrupted.PendingWriteJson));
        var append = Assert.IsType<PlaylistAppendCheckpoint>(saved.TrackWrite!.Append);
        Assert.Equal(!requestStarted, append.BetweenInserts);
        Assert.Single(append.InsertedItemIds!);
        Assert.Equal(ids[..1], provider.Remote.Tracks.Skip(provider.Original.Tracks.Count).Select(slot => slot.ExternalId));
        clock.Advance(Assert.IsType<DateTimeOffset>(interrupted.NextAttemptAt) - clock.GetUtcNow());

        var recovered = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);

        if (requestStarted)
        {
            Assert.Equal(("error", PlaylistSyncIssue.WriteUncertain), (recovered.LastSyncStatus, recovered.LastSyncIssueCode));
            Assert.Equal(interrupted.PendingWriteJson, recovered.PendingWriteJson);
            Assert.Single(provider.Batches);
            Assert.Equal(ids[..2], provider.AttemptedInserts);
            return;
        }
        Assert.Equal(2, provider.Batches.Count);
        AssertBatch(provider.Batches[1], ids[1..], 2);
        Assert.Equal(ids, provider.AttemptedInserts);
        await AssertAcceptedBatchStateAsync(scope, provider, recovered, held: true);
        await AssertStableBatchAsync(scope, provider, clock, recovered, held: true);
    }

    private static FakeTimeProvider BatchClock()
        => new(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));

    private static async Task<(YouTubeBatchProvider Provider, string[] Ids)> SeedYouTubeBatchAsync(
        Scope scope, bool held, int count, bool unavailable = false)
    {
        var account = new PlatformAccountContext(scope.UserId, scope.Link.ConnectedServiceAccountId, scope.Link.ExternalAccountId);
        var firstSlot = Slot("youtube", HeldId, 0);
        var firstReceipt = Receipt(scope.Link, scope.Entry, firstSlot);
        AddVerifiedDestination(scope, scope.Entry, HeldId);
        firstSlot = held ? firstSlot with
        {
            ReadScope = new PlaylistReadScope(account.UserId, account.ConnectedServiceAccountId, scope.Link.ExternalAccountId,
                "youtube", scope.Link.ServicePlaylistId, firstReceipt.DestinationBinding!.ObservationTrackId)
            {
                Held = new PlaylistHeldMatch(firstReceipt, PlaylistSyncIssue.DuplicateMatch, null)
            }
        } : WithReceipt(firstSlot, firstReceipt);
        var original = new PlaylistRemoteSnapshot(scope.Link.ServicePlaylistId, scope.Playlist.Name,
            held || unavailable ? [firstSlot, OpaqueSlot("youtube", 1)] : [firstSlot], BeforeRevision,
            UnavailableItemCount: held || unavailable ? 1 : 0);
        scope.Link.BaselineName = scope.Playlist.Name;
        scope.Link.BaselineJson = new PlaylistSyncBaseline([firstReceipt], BeforeRevision).Serialize();
        scope.Playlist.SyncRevision = LocalRevision;

        var additions = new Dictionary<string, PlaylistSyncItem>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            var id = $"batch-video-{index}";
            var entry = scope.AddEntry($"Song {index}", $"source-song-{index}");
            entry.Position = index + 1;
            entry.TrackObservation!.SourceType = "spotify";
            AddVerifiedDestination(scope, entry, id);
            additions.Add(id, Receipt(scope.Link, entry, Slot("youtube", id, 0)) with { RemoteItemId = null });
        }
        await scope.Db.SaveChangesAsync();
        return (new YouTubeBatchProvider(scope, account, original, additions), additions.Keys.ToArray());
    }

    private static async Task<TrackObservation> AddPhoneSongAsync(Scope scope, YouTubeBatchProvider provider)
    {
        var track = new Track { Id = Guid.NewGuid() };
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = PhoneVideoId,
            InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Matched, TrackId = track.Id,
            Title = "Added from phone"
        };
        await using var db = scope.NewContext();
        db.AddRange(track, observation);
        await db.SaveChangesAsync();
        provider.AddPhoneSlot(observation);
        return observation;
    }

    private static void AssertBatch(YouTubeBatchProvider.Batch batch, string[] ids, int confirmedCount)
    {
        Assert.Equal(ids, batch.Additions);
        var intent = batch.Intent;
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        var append = Assert.IsType<PlaylistAppendCheckpoint>(write.Append);
        Assert.Equal((batch.Account, batch.MappingId, batch.Expected.Id, batch.LocalRevision),
            (append.Account, append.MappingId, append.PlaylistId, append.LocalRevision));
        Assert.Equal(batch.Expected.Revision, intent.ProviderRevision);
        Assert.Equal(batch.Expected.Tracks.Select(slot => slot.ExternalId), write.Before);
        Assert.Equal(batch.Expected.Tracks.Select(slot => slot.RemoteItemId), append.SlotIds);
        Assert.Equal(batch.Expected.Tracks.Where(slot => !slot.IsAvailable).Select(slot => slot.Position), append.UnavailablePositions);
        Assert.Equal(write.Before.Concat(ids), write.Target);
        Assert.Equal(ids, intent.Items.Select(item => item.ExternalId));
        Assert.Empty(Assert.IsType<string[]>(append.InsertedItemIds));
        Assert.False(append.Rejected);
        Assert.Equal(confirmedCount, batch.Checkpoints.Count);
        for (var index = 0; index < confirmedCount; index++)
        {
            var saved = batch.Checkpoints[index];
            var checkpoint = Assert.IsType<PlaylistAppendCheckpoint>(saved.TrackWrite!.Append);
            Assert.Equal(intent.Items, saved.Items);
            Assert.Equal(write.Target, saved.TrackWrite.Target);
            Assert.Equal(Enumerable.Range(batch.Expected.Tracks.Count, index + 1).Select(position => $"slot-{position}"),
                checkpoint.InsertedItemIds);
            Assert.False(checkpoint.Rejected);
        }
    }

    private static async Task AssertAcceptedBatchStateAsync(Scope scope, YouTubeBatchProvider provider,
        ServicePlaylistMapping saved, bool held)
    {
        Assert.Null(saved.PendingWriteJson);
        var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(scope.Db, saved, default));
        var remote = provider.Remote;
        Assert.Equal(remote.Revision, baseline.ProviderRevision);
        Assert.Equal(remote.Tracks.Where(slot => slot.IsAvailable).Select(slot => ((string?)slot.ExternalId, slot.RemoteItemId)),
            baseline.Items.Select(item => (item.ExternalId, item.RemoteItemId)));
        await using var db = scope.NewContext();
        var slots = await ReadSourceOccurrencesAsync(db, scope.Link, remote.Revision!, remote.Tracks.Count);
        Assert.Equal(remote.Tracks.Select(PositionAndIdentity),
            slots.Select(slot => (slot.Position, slot.ExternalId, slot.IsAvailable, slot.RemoteItemId)));
        Assert.Equal((scope.Entry.Id, held ? PlaylistSyncIssue.DuplicateMatch : null), (slots[0].EntryId, slots[0].IssueCode));
        Assert.Empty(provider.OtherCalls);
    }

    private static async Task AssertStableBatchAsync(Scope scope, YouTubeBatchProvider provider, TimeProvider clock,
        ServicePlaylistMapping accepted, bool held)
    {
        var status = held ? "partial" : "success";
        Assert.Equal(status, accepted.LastSyncStatus);
        Assert.Null(accepted.NextAttemptAt);
        var (captures, materializations, preflights) = provider.Reads;
        var inserts = provider.AttemptedInserts.ToArray();
        await using var inspection = scope.NewContext();
        var entries = await ReadEntryState(inspection).ToArrayAsync();

        var stable = await RunFreshSyncAsync(scope, provider, clock);

        Assert.Equal(status, stable.LastSyncStatus);
        Assert.Null(stable.NextAttemptAt);
        Assert.Equal((captures + 1, materializations + 1, preflights), provider.Reads);
        Assert.Equal(inserts, provider.AttemptedInserts);
        Assert.Equal(entries, await ReadEntryState(inspection).ToArrayAsync());
        await AssertAcceptedBatchStateAsync(scope, provider, stable, held);
    }

    private sealed class YouTubeBatchProvider(Scope scope, PlatformAccountContext account, PlaylistRemoteSnapshot original,
        Dictionary<string, PlaylistSyncItem> additions) : IPlaylistSyncProvider, IPlaylistSnapshotSource, IYouTubeAppendBatchWriter
    {
        private int _captures, _materializations, _preflights, _revision;

        public string PlatformId => "youtube";
        public PlaylistRemoteSnapshot Original { get; } = original;
        public PlaylistRemoteSnapshot Remote { get; private set; } = original;
        public (int Captures, int Materializations, int WriterPreflights) Reads => (_captures, _materializations, _preflights);
        public bool ResolveAdditions { get; set; }
        public string? RejectInsertFor { get; set; }
        public string? LoseResponseOn { get; set; }
        public bool? InterruptBeforeNextRequest { get; set; }
        public bool ManualSortRequired { get; set; }
        public bool NewestFirst { get; set; }
        public bool ReturnStaleConfirmation { get; set; }
        public List<Batch> Batches { get; } = [];
        public List<string> AttemptedInserts { get; } = [];
        public List<string> OtherCalls { get; } = [];

        public sealed record Batch(PlatformAccountContext Account, Guid MappingId, long LocalRevision,
            string[] Additions, PlaylistRemoteSnapshot Expected, PlaylistSyncBaseline Intent)
        {
            public List<PlaylistSyncBaseline> Checkpoints { get; } = [];
        }

        public Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext requestedAccount, string playlistId, CancellationToken ct)
        {
            Assert.Equal(account, requestedAccount);
            Assert.Equal(Remote.Id, playlistId);
            _captures++;
            var snapshot = Remote;
            if (ReturnStaleConfirmation && Batches.Count > 0)
            {
                ReturnStaleConfirmation = false;
                snapshot = Original;
            }
            var membership = snapshot with
            {
                Tracks = snapshot.Tracks.Select(slot => slot with
                {
                    ReadScope = null, DestinationBinding = null, TrackId = null, ObservationId = null
                }).ToArray()
            };
            return Task.FromResult(new PlaylistCapturedRead(new(account, PlatformId, scope.Link.ExternalAccountId, TokenVersion: 0),
                membership, (mappingId, _) =>
                {
                    Assert.Equal(scope.Link.Id, mappingId);
                    _materializations++;
                    return Task.FromResult(snapshot);
                }));
        }

        public async Task AppendBatchAsync(PlatformAccountContext requestedAccount, string playlistId,
            IReadOnlyList<string> ids, PlaylistRemoteSnapshot expected, Func<CancellationToken, Task> beforeSend,
            Func<int, string, CancellationToken, Task> checkpoint, CancellationToken ct)
        {
            _preflights++;
            Assert.Equal(account, requestedAccount);
            Assert.Equal(Remote.Id, playlistId);
            Assert.Equal(Remote.Revision, expected.Revision);
            Assert.Equal(Remote.Tracks.Select(PositionAndIdentity), expected.Tracks.Select(PositionAndIdentity));
            Assert.InRange(ids.Count, 1, YouTubeBatchCap);
            await beforeSend(ct);
            await using var observer = scope.NewContext();
            var playlist = await observer.Playlists.AsNoTracking().SingleAsync(ct);
            Assert.NotNull(playlist.SyncLeaseId);
            var batch = new Batch(requestedAccount, scope.Link.Id, playlist.SyncRevision, ids.ToArray(), expected, await ReadIntentAsync());
            Batches.Add(batch);
            foreach (var id in ids)
            {
                if (batch.Checkpoints.Count > 0)
                {
                    if (InterruptBeforeNextRequest is true)
                    {
                        InterruptBeforeNextRequest = null;
                        throw new HttpRequestException("Stopped between requests.");
                    }
                    await beforeSend(ct);
                }
                AttemptedInserts.Add(id);
                if (batch.Checkpoints.Count > 0 && InterruptBeforeNextRequest is false)
                {
                    InterruptBeforeNextRequest = null;
                    throw new HttpRequestException("The next insert may have reached YouTube.");
                }
                if (ManualSortRequired)
                    throw new PlatformApiException("youtube_manual_sort_required", "Manual sorting required.", 422);
                if (id == RejectInsertFor)
                {
                    RejectInsertFor = null;
                    throw new PlatformApiException("youtube_rate_limited", "Quota exhausted.", 429, retryAfter: YouTubeQuotaDelay);
                }

                var slot = WithReceipt(Slot("youtube", id, Remote.Tracks.Count), additions[id]);
                AppendSlot(slot);
                if (NewestFirst)
                    Remote = WithTracks(Remote, [slot, .. Remote.Tracks.SkipLast(1)]);
                if (id == LoseResponseOn)
                {
                    LoseResponseOn = null;
                    throw new HttpRequestException("The response was lost after YouTube saved the slot.");
                }
                await checkpoint(batch.Checkpoints.Count + 1, slot.RemoteItemId!, ct);
                batch.Checkpoints.Add(await ReadIntentAsync());
            }

            async Task<PlaylistSyncBaseline> ReadIntentAsync()
                => Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(
                    await observer.ServicePlaylistMappings.Select(link => link.PendingWriteJson).SingleAsync(ct)));
        }

        public void AddPhoneSlot(TrackObservation phone)
            => AppendSlot(Slot("youtube", phone.ExternalId, Remote.Tracks.Count) with
            {
                TrackId = phone.TrackId, ObservationId = phone.Id, Title = phone.Title!
            });

        private void AppendSlot(PlaylistRemoteTrack slot)
            => Remote = Remote with { Tracks = [.. Remote.Tracks, slot], Revision = $"batch-revision-{++_revision}" };

        private Exception Unexpected(string operation)
        {
            OtherCalls.Add(operation);
            return new InvalidOperationException($"Unexpected provider call {operation}.");
        }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext a, string id, CancellationToken ct)
            => throw Unexpected(nameof(ReadAsync));
        public Task<string?> ResolveAsync(PlatformAccountContext a, PlaylistEntry entry, CancellationToken ct)
            => ResolveAdditions ? Task.FromResult(additions.Values.Single(item =>
                item.DestinationBinding!.EntryId == entry.Id).ExternalId) : throw Unexpected(nameof(ResolveAsync));
        public Task<string> AppendAsync(PlatformAccountContext a, string id, IReadOnlyList<string> ids,
            PlaylistRemoteSnapshot expected, CancellationToken ct, Func<CancellationToken, Task>? beforeSend = null)
            => throw Unexpected(nameof(AppendAsync));
        public Task ReconcileAsync(PlatformAccountContext a, string id, IReadOnlyList<string> ids,
            PlaylistRemoteSnapshot expected, CancellationToken ct) => throw Unexpected(nameof(ReconcileAsync));
        public Task ValidateDestinationAsync(PlatformAccountContext a, string id, CancellationToken ct)
            => throw Unexpected(nameof(ValidateDestinationAsync));
        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext a, CancellationToken ct)
            => throw Unexpected(nameof(ListPlaylistsAsync));
        public Task RenameAsync(PlatformAccountContext a, string id, string name, CancellationToken ct)
        {
            if (name != "New name") throw Unexpected(nameof(RenameAsync));
            Remote = Remote with { Name = name };
            return Task.CompletedTask;
        }
        public Task DeleteAsync(PlatformAccountContext a, string id, CancellationToken ct)
            => throw Unexpected(nameof(DeleteAsync));
        public Task ValidateCreationAsync(PlatformAccountContext a, CancellationToken ct)
            => throw Unexpected(nameof(ValidateCreationAsync));
        public Task<string> CreatePlaylistAsync(PlatformAccountContext a, string name, CancellationToken ct)
            => throw Unexpected(nameof(CreatePlaylistAsync));
    }
}
