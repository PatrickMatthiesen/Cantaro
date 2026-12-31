using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    // Each service owns its retry deadline. A read-only preview needs every
    // selected copy to succeed before it can show the owner a choice.
    private async Task<(List<LinkRead> Reads, bool Incomplete)> ReadSelectedAsync(Playlist playlist, string? service,
        bool readOnly, HashSet<Guid> confirmedEntries, bool automatic, Guid[]? requestedLinks,
        PlaylistReadEntries local, CancellationToken ct)
    {
        var links = await db.ServicePlaylistMappings.AsSplitQuery().Include(link => link.ConnectedServiceAccount)
            .Where(link => link.PlaylistId == playlist.Id && link.State == "active" && (service == null || link.Service == service))
            .OrderBy(link => link.Service).ThenBy(link => link.Id).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var selected = links.Where(link => readOnly || (service is not null
            ? !IsProviderCooldown(link.LastSyncStatus) || !(link.NextAttemptAt > now)
            : Eligible(link))).ToArray();
        if (selected.Length == 0) return ([], links.Count != 0);

        bool Eligible(ServicePlaylistMapping link)
        {
            if (requestedLinks is not null && !requestedLinks.Contains(link.Id)) return false;
            if (link.NextAttemptAt > now && (automatic || IsProviderCooldown(link.LastSyncStatus)
                    || link.LastSyncStatus is "error" or "reconnect_required")) return false;
            if (link.ConnectedServiceAccount is { } account && (account.ConnectionState != "connected"
                || link.ExternalAccountId.Length > 0 && link.ExternalAccountId != account.ExternalAccountId))
                return false;
            return true;
        }

        var previous = selected.ToDictionary(link => link.Id, link => link.LastSyncStatus);
        foreach (var link in selected)
        {
            if (!readOnly)
            {
                link.AutomaticAttempt = automatic && (link.NextAttemptAt is null || link.AutomaticAttempt);
                // A failed read cannot establish which previous matches still apply.
                // Retain their evidence and recount after the merge.
                link.MatchingProcessedCount = 0;
                link.MatchingTotalCount = 0;
            }
            link.LastSyncStatus = "running";
        }
        await db.SaveChangesAsync(ct);

        var reads = new List<LinkRead>(selected.Length);
        // Parallelize only network capture. Each provider has its own scoped
        // dependencies. Materialization and merging stay in service order.
        var scopes = new List<AsyncServiceScope>();
        try
        {
            var sources = await CaptureSelectedAsync();
            ct.ThrowIfCancellationRequested();

            foreach (var (link, result) in selected.Zip(sources))
            {
                try
                {
                    if (result.Failure is { } failure)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                    reads.Add(await MaterializeAsync(link, result.Source!));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    RecordFailure(link, ex, stage: "read");
                    if (readOnly || service is not null && ex is PlatformReconnectRequiredException)
                    {
                        foreach (var other in selected.Where(other => other.Id != link.Id))
                            other.LastSyncStatus = previous[other.Id];
                        await db.SaveChangesAsync(ct);
                        throw;
                    }
                }
            }
        }
        finally
        {
            foreach (var scope in scopes) await scope.DisposeAsync();
        }
        if (reads.Count != selected.Length) await db.SaveChangesAsync(ct);
        return (reads, reads.Count != links.Count);

        async Task<LinkRead> MaterializeAsync(ServicePlaylistMapping link, SourceRead source)
        {
            if (selected.Length == 1)
                return await ReadLinkAsync(playlist, link, previous[link.Id], confirmedEntries, ct, source, local: local);

            // After up to five minutes of capture, give each link its own share
            // of four minutes and reserve the rest of the run for merging.
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4) / selected.Length, clock);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var linkConfirmations = new HashSet<Guid>();
            try
            {
                var read = await ReadLinkAsync(playlist, link, previous[link.Id], linkConfirmations,
                    cancellation.Token, source, local: local);
                cancellation.Token.ThrowIfCancellationRequested();
                confirmedEntries.UnionWith(linkConfirmations);
                return read;
            }
            catch (OperationCanceledException ex) when (cancellation.IsCancellationRequested)
            {
                DiscardUnsavedReadChanges(link);
                ct.ThrowIfCancellationRequested();
                throw ReadTimeout(ex);
            }
            finally
            {
                // The shared entry cache stores only a completed load. Receipts
                // are scoped to this link even if materialization is cancelled.
                local.Receipt = null;
            }
        }

        void DiscardUnsavedReadChanges(ServicePlaylistMapping link)
        {
            // A retry status save can only keep checkpoints that were already saved.
            foreach (var entry in db.ChangeTracker.Entries().ToArray())
            {
                var belongsToRead = entry.Entity switch
                {
                    ServicePlaylistMapping mapping => mapping == link,
                    Playlist item => item == playlist,
                    PlaylistEntry item => item.PlaylistId == playlist.Id,
                    PlaylistSourceOccurrence slot => slot.MappingId == link.Id,
                    _ => false
                };
                if (!belongsToRead) continue;
                if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
                else if (entry.State is EntityState.Modified or EntityState.Deleted)
                {
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                }
            }
            link.LoadedReceipt = null;
        }

        async Task<(SourceRead? Source, Exception? Failure)[]> CaptureSelectedAsync()
        {
            // Reserve time under the playlist lease for materialization and merge.
            var budget = TimeSpan.FromMinutes(5);
            using var deadline = selected.Length > 1
                ? new CancellationTokenSource(budget, clock) : null;
            using var cancellation = deadline is null ? null
                : CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            var captureToken = cancellation?.Token ?? ct;
            var requests = new List<Task<(SourceRead? Source, Exception? Failure)>>(selected.Length);
            (SourceRead? Source, Exception? Failure)[] results;
            try
            {
                foreach (var link in selected)
                {
                    if (scopeFactory is not null && selected.Length > 1 && link.ExternalAccountId.Length > 0
                        && Provider(link.Service) is IPlaylistSnapshotSource)
                    {
                        var scope = scopeFactory.CreateAsyncScope();
                        scopes.Add(scope);
                        requests.Add(CaptureAsync(link, scope.ServiceProvider, captureToken));
                    }
                    else
                    {
                        // Captures sharing the coordinator context run in series.
                        // Give later captures a share of the phase budget.
                        using var serialDeadline = deadline is null ? null
                            : new CancellationTokenSource(budget / selected.Length, clock);
                        using var serialCancellation = serialDeadline is null ? null
                            : CancellationTokenSource.CreateLinkedTokenSource(captureToken, serialDeadline.Token);
                        var result = await CaptureAsync(link, null, serialCancellation?.Token ?? captureToken);
                        requests.Add(Task.FromResult(result));
                    }
                }
            }
            finally
            {
                // Drain started captures before their scoped dependencies can be disposed.
                results = await Task.WhenAll(requests);
            }
            return results;
        }

        async Task<(SourceRead? Source, Exception? Failure)> CaptureAsync(ServicePlaylistMapping link,
            IServiceProvider? services, CancellationToken token)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                var reader = services?.GetRequiredService<PlaylistSyncCoordinator>() ?? this;
                return (await reader.CaptureLinkAsync(playlist, link, token), null);
            }
            catch (OperationCanceledException ex) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return (null, ReadTimeout(ex));
            }
            catch (Exception ex) { return (null, ex); }
        }

        static PlatformApiException ReadTimeout(OperationCanceledException ex)
            => new("sync_connection_failed", "The playlist read timed out. Retry the sync.",
                StatusCodes.Status504GatewayTimeout, innerException: ex);
    }

    // The provider page data lives only for this run. Publishing a complete
    // list does not acknowledge edits, assign recordings or allow any write.
    private sealed record SourceRead(PlatformAccountContext Account, PlaylistCapturedRead? Capture, Guid Generation, long? CapturedAt = null);

    // A first read cannot borrow receipts from a mapping which is still
    // being attached. Publish it only if the new link becomes active.
    private async Task<(PlaylistRemoteSnapshot Snapshot, PlaylistCapturedRead? Capture)> ReadInitialAsync(
        PlatformAccountContext account, string service, string remoteId, CancellationToken ct, Guid? newMappingId = null)
    {
        var provider = Provider(service);
        if (provider is not IPlaylistSnapshotSource source)
            return (await provider.ReadAsync(account, remoteId, ct), null);
        var capture = await source.CaptureAsync(account, remoteId, ct);
        if (capture.Account.Context != account || capture.Membership.Id != remoteId)
            throw PlaylistWritePreflight.RemoteChanged();
        return (await capture.MaterializeAsync(newMappingId, ct), capture);
    }

    private async Task PublishInitialAsync(ServicePlaylistMapping link, PlaylistCapturedRead? capture,
        PlaylistRemoteSnapshot snapshot, CancellationToken ct)
    {
        if (capture is null) return;
        var generation = await PlaylistMembershipStore.PublishAsync(db, link, capture.Account,
            capture.Membership, clock.GetUtcNow(), ct);
        await PlaylistMembershipStore.ClassifyAsync(db, link, capture.Account, generation, snapshot, ct);
    }

    private async Task<SourceRead> CaptureLinkAsync(Playlist playlist, ServicePlaylistMapping link, CancellationToken ct)
    {
        var needsPin = string.IsNullOrEmpty(link.ExternalAccountId);
        var account = await RequireAccountAsync(playlist, link, ct);
        if (Provider(link.Service) is not IPlaylistSnapshotSource source) return new(account, null, Guid.Empty);
        if (needsPin) await db.SaveChangesAsync(ct);
        var captured = await source.CaptureAsync(account, link.ServicePlaylistId, ct);
        if (captured.Account.Context != account) throw PlaylistWritePreflight.RemoteChanged();
        if (link.PendingWriteJson is not null)
            CheckWriteVisibility(link, account, captured.Membership with
                { CapturedAccount = captured.Membership.CapturedAccount ?? captured.Account });
        var capturedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var generation = await PlaylistMembershipStore.PublishAsync(db, link, captured.Account,
            captured.Membership, clock.GetUtcNow(), ct);
        return new(account, captured, generation, capturedAt);
    }

    private async Task<PlaylistRemoteSnapshot> MaterializeLinkAsync(ServicePlaylistMapping link,
        SourceRead source, CancellationToken ct, PlaylistReadEntries? local = null)
    {
        if (source.Capture is not { } capture)
        {
            var direct = await Provider(link.Service).ReadAsync(source.Account, link.ServicePlaylistId, ct);
            CheckWriteVisibility(link, source.Account, direct);
            return direct;
        }

        var snapshot = await capture.MaterializeAsync(link.Id, ct, local);
        await PlaylistMembershipStore.ClassifyAsync(db, link, capture.Account, source.Generation, snapshot, ct);
        return snapshot with { CapturedAccount = capture.Account, CapturedTimestamp = source.CapturedAt };
    }

    private static void CheckWriteVisibility(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistRemoteSnapshot snapshot)
    {
        if (link.PendingWriteJson is null || snapshot.Id != link.ServicePlaylistId
            || PlaylistSyncBaseline.Parse(link.PendingWriteJson) is not { TrackWrite: { Completed: false } write } pending) return;
        if (link.Service == "spotify")
        {
            if (SpotifyConfirmationRevision(link, pending) is { } successor
                && PlaylistAppendPlan.ValidSnapshot(link, account, snapshot)
                && SpotifyReadIsStale(write, pending.ProviderRevision!, successor, snapshot))
                throw new PlatformApiException("spotify_changes_not_visible", PlaylistSyncIssue.UnverifiedChangeMessage, 503);
            return;
        }
        if (link.Service != "youtube" || write.YouTubeAcceptedAt is null) return;

        // A phone edit or automatic sorting can hide a partial batch from
        // prefix comparisons. Wait for every returned playlist item ID.
        if (write.Append?.InsertedItemIds is { Length: > 0 } inserted
            && PlaylistAppendPlan.ValidSnapshot(link, account, snapshot))
        {
            var visibleIds = snapshot.Tracks.Select(slot => slot.RemoteItemId).ToHashSet(StringComparer.Ordinal);
            if (!inserted.All(visibleIds.Contains))
                throw new PlatformApiException("youtube_changes_not_visible", PlaylistSyncIssue.UnverifiedChangeMessage, 503);
        }

        // A successful write can briefly be followed by the old (otherwise
        // complete) list. Do not publish it or let recovery resend the change.
        // Leave independent edits and unavailable slots to the usual checks.
        var fullWrite = write.Append is null && write.Edit is null;
        if (fullWrite && !write.Unavailable.SequenceEqual(UnavailableTrackIds(snapshot))) return;
        var visible = fullWrite ? ReadableTrackIds(snapshot) : snapshot.Tracks.Select(item => item.ExternalId).ToArray();
        // A fresh phone addition can appear before YouTube hides a deleted item.
        var previousStep = fullWrite
            ? write.YouTubeStep?.MatchesBefore(link, account, snapshot) == true
            : write.Edit?.ShowsOriginalYouTubeSlots(write, snapshot) == true;
        if (!previousStep && visible.SequenceEqual(write.Target)) return;
        var partialAddition = visible.Length > write.Before.Length && visible.Length < write.Target.Length
            && visible.AsSpan(0, write.Before.Length).SequenceEqual(write.Before)
            && write.Target.AsSpan(0, visible.Length).SequenceEqual(visible);
        var looksStale = previousStep || visible.SequenceEqual(write.Before) || partialAddition
            || fullWrite && IsCompatiblePartialWrite(write.Before, write.Target, visible);
        if (!looksStale) return;

        // A phone can re-add a removed video in the very same position. Only
        // the playlist item IDs distinguish that edit from the old video list.
        if (!previousStep && (fullWrite
            ? write.YouTubeStep?.IndependentAdditions(link, account, write, snapshot) is not null
            : PlaylistEditCheckpoint.MatchesCompletedEdit(link, account, pending, snapshot))) return;
        throw new PlatformApiException("youtube_changes_not_visible", PlaylistSyncIssue.UnverifiedChangeMessage, 503);
    }

    private async Task<PlaylistRemoteSnapshot> RefreshForWriteAsync(Playlist playlist, LinkRead read, CancellationToken ct)
    {
        var fresh = await CaptureLinkAsync(playlist, read.Link, ct);
        if (fresh.Account != read.Account) throw PlaylistWritePreflight.RemoteChanged();
        var snapshot = await MaterializeLinkAsync(read.Link, fresh, ct);
        // A disagreement discovered during a preflight must be replanned before
        // a writer can act on its earlier, unprotected projection.
        if (snapshot.Tracks.Any(track => track.ReadScope?.Held is not null))
            throw PlaylistWritePreflight.RemoteChanged();
        read.Source = fresh;
        return snapshot;
    }

    private static List<PlaylistSyncItem> RestoreHeldMembership(ServicePlaylistMapping link, PlaylistRemoteSnapshot snapshot,
        List<PlaylistSyncItem> incoming, HashSet<Guid> confirmedEntries)
    {
        // Only a scoped receipt can fill a hole in the materialized tracks. It
        // does not supply an observation or catalog fact to the matching pass.
        if (!snapshot.Tracks.Any(slot => slot.ReadScope?.Held is not null)) return incoming;
        var restored = new List<PlaylistSyncItem>(snapshot.Tracks.Count);
        var next = 0;
        foreach (var slot in snapshot.Tracks)
        {
            if (!slot.IsAvailable) continue;
            if (slot.ReadScope?.Held is not { } held)
            {
                if (next >= incoming.Count) throw PlaylistWritePreflight.RemoteChanged();
                restored.Add(incoming[next++]);
                continue;
            }
            if (held.Receipt.DestinationBinding is not { } binding || !binding.BelongsTo(link)
                || slot.TrackId is not null || slot.ObservationId is not null || slot.ExternalId != held.Receipt.ExternalId)
                throw PlaylistWritePreflight.RemoteChanged();
            confirmedEntries.Add(binding.EntryId);
            restored.Add(held.Receipt with { ReadScope = slot.ReadScope });
        }
        while (next < incoming.Count) restored.Add(incoming[next++]);
        return restored;
    }

    private static IEnumerable<PlaylistRemoteTrack> KnownTracks(PlaylistRemoteSnapshot snapshot, string service)
        => snapshot.Tracks.Where(item => (item.IsAvailable || service != "youtube")
            && (item.TrackId is not null || item.ObservationId is not null));

    private Task<List<PlaylistSyncItem>> ReadKnownTracksAsync(PlaylistRemoteSnapshot snapshot, string service, CancellationToken ct)
    {
        var known = service == "spotify" ? snapshot.Tracks.Where(item => item.ReadScope?.DeferredSpotify is not null
            || item.TrackId is not null || item.ObservationId is not null) : KnownTracks(snapshot, service);
        var items = known.Select(item => PlaylistSyncItem.From(item, service) with
        {
            RemoteItemId = service == "youtube" ? item.RemoteItemId : null
        });
        return service == "youtube" ? Task.FromResult(items.ToList()) : NormalizeIdentitiesAsync(items, ct);
    }

    private static void RequireComplete(PlaylistRemoteSnapshot snapshot, bool allowDeferredSpotify = false, bool allowHeld = false)
    {
        if (!snapshot.IsComplete || snapshot.Tracks.Any(item => item.IsAvailable && item.TrackId is null && item.ObservationId is null
            && !(allowDeferredSpotify && item.ReadScope?.DeferredSpotify is not null)
            && !(allowHeld && item.ReadScope?.Held is not null)))
            throw new PlatformApiException("incomplete_playlist", "The platform returned an incomplete playlist. Its missing items were not treated as removals.", 503);
    }

    private async Task<LinkRead> ReadLinkAsync(Playlist playlist, ServicePlaylistMapping link, string? previousStatus,
        HashSet<Guid> confirmedEntries, CancellationToken ct, SourceRead? source = null, string? orderPreviewToken = null,
        PlaylistReadEntries? local = null)
    {
        source ??= await CaptureLinkAsync(playlist, link, ct);
        var account = source.Account;
        var baseline = await PlaylistReceiptStore.ReadAsync(db, link, ct);
        if (baseline is { YouTubeRecovery: not YouTubeRecoveryMode.None } && !SupportsYouTubeRecovery(playlist, link))
            throw new PlatformApiException("interrupted_playlist_write",
                PlaylistSyncIssue.RestoreRecoverySettingsMessage, 409);
        if (PlaylistSyncBaseline.Parse(link.PendingWriteJson) is { TrackWrite: { } writeIntent } pendingIntent
            && (writeIntent.Append is not null || writeIntent.Edit is not null))
        {
            // Attribute our own edits before materializing any new provider data.
            if (source.Capture is null)
                throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);
            var verified = baseline is null ? null : writeIntent.Edit is not null
                ? PlaylistEditCheckpoint.Verify(link, account, baseline, pendingIntent, source.Capture.Membership)
                : PlaylistAppendPlan.Verify(link, account, baseline, pendingIntent, source.Capture.Membership);
            if (verified is null)
            {
                // This copy is readable but we cannot yet attribute its edits.
                // Keep its evidence untouched while importing independent songs
                // from the other complete source.
                return new(link, account, source.Capture.Membership, [], baseline?.Items, previousStatus)
                    { Source = source, AmbiguousWrite = true, AmbiguousAppend = writeIntent.Append is not null };
            }
            baseline = verified;
            await PlaylistReceiptStore.StageAsync(db, link, verified, ct);
            link.PendingWriteJson = null;
            await db.SaveChangesAsync(ct);
        }
        if (local is not null) local.Receipt = link.LoadedReceipt;
        var snapshot = await MaterializeLinkAsync(link, source, ct, local);
        RequireComplete(snapshot, allowDeferredSpotify: link.Service == "spotify" && snapshot.Id == link.ServicePlaylistId,
            allowHeld: source.Capture is not null);
        if (orderPreviewToken is not null && (source.Capture is null
            || (await PlaylistOrderComparison.LoadAsync(db, link, source.Generation, ct))?.PreviewToken != orderPreviewToken))
            throw PlaylistOrderComparison.Changed();
        link.ArtworkUrl = snapshot.ArtworkUrl;
        var incoming = await ReadKnownTracksAsync(snapshot, link.Service, ct);
        if (link.Service == "youtube" && baseline?.ProtectedYouTubeObservations is { Count: > 0 } guarded)
            await ResumeProtectedMatchesAsync(playlist, link, snapshot, guarded, ct);
        var localEntries = local is null ? null : await local.GetAsync(ct);
        incoming = await BindDestinationChoicesAsync(link, account, incoming, ct, confirmedEntries,
            spotifyAliasRead: playlist.AllowDuplicateTracks && link.Service == "spotify" ? snapshot : null,
            youtubeRead: snapshot, localEntries: localEntries);
        incoming = RestoreHeldMembership(link, snapshot, incoming, confirmedEntries);
        var previous = baseline?.Items;
        if (previous is not null && link.Service != "youtube")
            previous = await NormalizeIdentitiesAsync(previous, ct);
        var ambiguousWrite = false;
        var legacyYouTubeAdditionsOnly = false;
        PlaylistSyncItem? missingYouTubeReference = null;
        var protectedYouTubeObservations = baseline?.ProtectedYouTubeObservations;
        var youtubeLocalOrder = baseline?.YouTubeLocalOrder;
        PlaylistSyncBaseline? spotifyPendingWrite = null;
        if (PlaylistSyncBaseline.Parse(link.PendingWriteJson) is { } pending)
        {
            var actual = ReadableTrackIds(snapshot);
            var unavailable = UnavailableTrackIds(snapshot);
            var write = pending.TrackWrite;
            var beforeRevision = pending.ProviderRevision ?? baseline?.ProviderRevision;
            var target = write?.Target ?? pending.Items.Select(item => item.ExternalId)
                .OfType<string>().Where(id => !unavailable.Contains(id)).ToArray();
            var before = write?.Before ?? previous?.Select(item => item.ExternalId)
                .OfType<string>().Where(id => !unavailable.Contains(id)).ToArray() ?? [];
            var sameUnavailable = write is null || unavailable.SequenceEqual(write.Unavailable);
            if (write?.Completed == true)
            {
                // The post-write read verified the requested order. Compare
                // subsequent removals and reorders against that verified order.
                youtubeLocalOrder = pending.YouTubeLocalOrder ?? youtubeLocalOrder;
                previous = link.Service == "youtube"
                    ? RecoverCompletedYouTubeWrite(pending.Items, write, previous, snapshot)
                    : PlaylistSyncMerge.DeferMissing(previous?.Where(item => !before.Contains(item.ExternalId)).ToList(),
                        await NormalizeIdentitiesAsync(pending.Items, ct), playlist.AllowDuplicateTracks, _ => true).Acknowledged;
            }
            else if (link.Service == "spotify" && write is { SpotifyBatchInFlight: true })
            {
                if (ObserveSpotifyBatch(pending, link, account, snapshot) is { } observed)
                {
                    spotifyPendingWrite = pending with { TrackWrite = observed };
                    link.PendingWriteJson = spotifyPendingWrite.Serialize();
                    await db.SaveChangesAsync(ct);
                }
                else
                    ambiguousWrite = true;
            }
            else if (link.Service == "spotify" && write is { SpotifyCheckpoint: not null })
            {
                if (MatchesSpotifyCheckpoint(write, link, account, snapshot))
                    spotifyPendingWrite = pending;
                else
                    ambiguousWrite = true;
            }
            else if (link.Service == "spotify" && write is { SpotifyBatchInFlight: null } && !actual.SequenceEqual(target))
            {
                // A stale original view can hide even the first request. Older
                // full-write intents lack durable proof that nothing was sent.
                ambiguousWrite = true;
            }
            else if (link.Service == "youtube" && write?.YouTubeStep is { } step)
            {
                // A stale original list does not prove that the insert failed.
                // Wait for its exact occurrence before planning another write.
                var accepted = write.YouTubeAcceptedAt is not null;
                if (sameUnavailable && (!accepted || actual.SequenceEqual(target))
                    && step.MatchesStep(link, account, snapshot, accepted))
                    previous = DeferUnavailableMembership(link, snapshot, previous, incoming).Acknowledged;
                else if (sameUnavailable && step.IndependentAdditions(link, account, write, snapshot) is { } additions)
                    // Acknowledge only our changes. The other slots must enter
                    // the merge as additions, not as rows removed from Cantaro.
                    previous = DeferUnavailableMembership(link, snapshot, previous, incoming).Acknowledged
                        .Where(item => item.RemoteItemId is not { } id || !additions.Contains(id)).ToList();
                else
                    ambiguousWrite = true;
            }
            else if (sameUnavailable && (actual.SequenceEqual(target)
                || link.Service == "youtube" && IsCompatiblePartialWrite(before, target, actual)))
            {
                previous = DeferUnavailableMembership(link, snapshot, previous, incoming).Acknowledged;
            }
            // Legacy membership-only receipts had no write revision. An unchanged
            // baseline can restart matching, but never authorizes a batch resume.
            else if (!sameUnavailable || !actual.SequenceEqual(before)
                || link.Service == "spotify" && (snapshot.Id != link.ServicePlaylistId
                    || (beforeRevision is null ? write is not null
                        : string.IsNullOrWhiteSpace(beforeRevision) || snapshot.Revision != beforeRevision)))
            {
                if (previousStatus != "order_conflict")
                    (legacyYouTubeAdditionsOnly, missingYouTubeReference) =
                        await CheckLegacyYouTubeAdditionsAsync(playlist, link, baseline, pending, snapshot, ct);
                ambiguousWrite = !legacyYouTubeAdditionsOnly;
                if (missingYouTubeReference is not null)
                {
                    // The missing video is neither a deletion from Cantaro nor
                    // an acknowledgement from YouTube.
                    previous = previous!.Where(item => item != missingYouTubeReference).ToList();
                }
            }
        }
        if (link.Service == "youtube")
            previous = PlaylistDestinationReadBindings.RebaseYouTubeMembership(previous, incoming)?.ToList();
        // The local view of these repeats contained only the first copy.
        // Enabling duplicates exposes the other copies as remote additions.
        if (baseline?.PreserveRepeatedItems == true && playlist.AllowDuplicateTracks && link.PendingWriteJson is null)
            previous = previous?.DistinctBy(item => item.Identity).ToList();
        var confirmExactMembership = playlist.AllowDuplicateTracks && link.PendingWriteJson is null
            && PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, "youtube");
        var unavailableMembership = DeferUnavailableMembership(link, snapshot, previous, incoming, confirmExactMembership);
        var (acknowledged, deferred, positioned) = link.Service == "spotify"
            ? DeferExpiredSpotifyMembership(incoming)
            : (unavailableMembership.Acknowledged, unavailableMembership.Deferred, unavailableMembership.Positioned);
        if (link.Service == "spotify" && snapshot.Tracks.Any(slot => !slot.IsAvailable))
        {
            // An unsupported Spotify slot could be any missing track. Import
            // readable additions without inferring any removals or moves.
            if (link.PendingWriteJson is not null) ambiguousWrite = true;
            // Even when Cantaro displays a single song, all of its original
            // Spotify occurrences may still be hidden in these slots.
            var missing = PlaylistSyncMerge.DeferMissing(previous, acknowledged, true,
                _ => true, RemoteOccurrenceIdentity);
            acknowledged = missing.Acknowledged;
            deferred.AddRange(missing.Deferred);
            positioned = acknowledged;
        }
        var recovery = legacyYouTubeAdditionsOnly ? YouTubeRecoveryMode.KeepOrder
            : baseline?.YouTubeRecovery ?? YouTubeRecoveryMode.None;
        if (recovery != YouTubeRecoveryMode.None)
        {
            // Disabling duplicate tracks leaves existing rows in place. Even a
            // read-only merge would normalize them before the write checks run.
            var entries = await ReadItemsAsync(playlist.Id, ct, entries: localEntries);
            if (entries.DistinctBy(item => item.Identity).Count() != entries.Count)
                throw new PlatformApiException("interrupted_playlist_write",
                    PlaylistSyncIssue.ReviewRecoveryDuplicatesMessage, 409);

            // Two videos for one recording would collapse during a normal sync
            // and could cause the writer to remove a retained occurrence.
            if (previous is null || snapshot.Id != link.ServicePlaylistId || !HasUniqueYouTubeSlots(snapshot)
                || acknowledged.Count != snapshot.Tracks.Count
                || acknowledged.Any(item => IsOpaqueUnavailableId(item.ExternalId ?? ""))
                || missingYouTubeReference is not null
                    && acknowledged.Any(item => item.ObservationId == missingYouTubeReference.ObservationId)
                || acknowledged.DistinctBy(item => item.ExternalId).Count() != acknowledged.Count
                || acknowledged.DistinctBy(item => item.Identity).Count() != acknowledged.Count)
                ambiguousWrite = true;
            else
            {
                // Rebase by video on every retry, including order resolution.
                // A changed recording does not mean the video was removed.
                var byVideo = acknowledged.ToDictionary(item => item.ExternalId!, StringComparer.Ordinal);
                if (previous.Any(item => item.ExternalId is null || !byVideo.ContainsKey(item.ExternalId)))
                    ambiguousWrite = true;
                else
                {
                    previous = previous.Select(item => byVideo[item.ExternalId!]).ToList();
                    if (missingYouTubeReference?.ObservationId is { } sourceId)
                        (protectedYouTubeObservations ??= []).Add(sourceId);
                }
            }
        }
        if (deferred.Count > 0 && link.Service == "spotify")
            incoming = incoming.Where(item => item.ReadScope?.DeferredSpotify is null).ToList();
        List<PlaylistSyncItem> confirmedYouTubeOccurrences = [];
        if (previous is not null)
        {
            (confirmedYouTubeOccurrences, var comparisons) = await ConfirmYouTubeOccurrencesAsync(link, previous,
                unavailableMembership.ExactOccurrences, unavailableMembership.ComparisonCandidates, confirmedEntries, ct);
            if (comparisons.Count > 0)
                previous = previous.Select(item => comparisons.Contains(item)
                    ? item with { CompareYouTubeSlot = true } : item).ToList();
        }
        // An unavailable YouTube slot can retain a receipt for the same
        // recording as a readable song. Only readable copies can be collapsed
        // by the writer. Opaque slots have their own protection.
        var repeatCandidates = link.Service == "youtube" ? incoming : acknowledged;
        var repeats = !playlist.AllowDuplicateTracks && link.SyncMode != "from_cantaro"
            && repeatCandidates.DistinctBy(item => item.Identity).Count() < repeatCandidates.Count;
        var replaceReviewed = repeats && baseline?.ReplaceReviewedRepeats == true
            && baseline.ProviderRevision == snapshot.Revision
            && baseline.Items.Select(item => (item.ExternalId, item.RemoteItemId))
                .SequenceEqual(acknowledged.Select(item => (item.ExternalId, item.RemoteItemId)));
        return new(link, account, snapshot, incoming, previous, previousStatus)
        {
            Source = source,
            DeferredRemovals = baseline?.DeferredRemovals,
            PreserveRepeatedItems = repeats && !replaceReviewed,
            ReplaceReviewedRepeats = replaceReviewed,
            Acknowledged = acknowledged,
            Deferred = deferred,
            Positioned = positioned,
            ConfirmedYouTubeOccurrences = confirmedYouTubeOccurrences,
            AmbiguousWrite = ambiguousWrite,
            YouTubeRecovery = recovery,
            StartingYouTubeRecovery = legacyYouTubeAdditionsOnly,
            YouTubeLocalOrder = youtubeLocalOrder is not null
                && link is { Service: "youtube", State: "active", SyncMode: "bidirectional" or "from_cantaro" }
                && (recovery != YouTubeRecoveryMode.None || CanCompareOrder(previous) && CanCompareOrder(acknowledged))
                ? youtubeLocalOrder : null,
            ProtectedYouTubeObservations = protectedYouTubeObservations,
            SpotifyPendingWrite = spotifyPendingWrite,
            OrderConflict = baseline?.OrderConflict == true || previousStatus == "order_conflict"
        };

        // A phone can add a second copy of a video during confirmation.
        // Compare those in occurrence order, but never guess between aliases.
        static bool CanCompareOrder(List<PlaylistSyncItem>? items)
        {
            if (items is null) return false;
            var pairs = items.DistinctBy(item => (item.ExternalId, item.Identity)).ToArray();
            return pairs.DistinctBy(item => item.ExternalId).Count() == pairs.Length
                && pairs.DistinctBy(item => item.Identity).Count() == pairs.Length;
        }
    }
}
