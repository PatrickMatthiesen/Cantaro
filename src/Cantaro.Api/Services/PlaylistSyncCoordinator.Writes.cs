using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    private async Task CreateMissingLinksAsync(Playlist playlist, List<LinkRead> reads,
        CancellationToken ct, string? service = null, bool skipDuplicateNameCheck = false, bool ignoreUnlinked = false,
        PlatformAccountContext? expectedAccount = null, bool automatic = false)
    {
        var expectedAccountId = expectedAccount?.ConnectedServiceAccountId;
        var expectedExternalId = expectedAccount?.ExpectedExternalAccountId;
        var accounts = await db.ConnectedServiceAccounts.AsNoTracking().Where(account => account.UserId == playlist.UserId
            && (expectedAccountId == null ? account.ConnectionState == "connected"
                : account.Id == expectedAccountId && account.ExternalAccountId == expectedExternalId)
            && (account.Service == "youtube" || account.Service == "spotify")
            && (service == null || account.Service == service)).ToListAsync(ct);
        if (expectedAccount is not null && accounts.Count != 1)
            throw new PlatformApiException("account_changed", "The connected platform account changed.", 409);
        foreach (var account in accounts)
        {
            ProviderReconnectState.RequireUsable(account);
            var existing = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlist.Id && link.Service == account.Service
                && (link.ExternalAccountId == account.ExternalAccountId || (link.ExternalAccountId == "" && link.ConnectedServiceAccountId == account.Id))
                && (!ignoreUnlinked || link.State != "unlinked")).ToListAsync(ct);
            if (existing.Any(link => !IsUnwrittenCreation(link) || link.AttemptCount >= 5
                || link.NextAttemptAt is null || link.NextAttemptAt > clock.GetUtcNow())) continue;
            if (!skipDuplicateNameCheck)
            {
                try
                {
                    var remote = await Provider(account.Service).ListPlaylistsAsync(
                        new PlatformAccountContext(playlist.UserId, account.Id, account.ExternalAccountId), ct);
                    if (remote.Any(item => PlaylistLinkLifecycleService.NormalizePlaylistName(item.Name)
                        == PlaylistLinkLifecycleService.NormalizePlaylistName(playlist.Name)))
                        continue;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (PlatformReconnectRequiredException) when (expectedAccount is not null) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not check existing {Service} playlists before automatic creation for {PlaylistId}",
                        account.Service, playlist.Id);
                    continue;
                }
            }
            var attempt = existing.Select(link => link.AttemptCount).DefaultIfEmpty(0).Max();
            db.ServicePlaylistMappings.RemoveRange(existing);
            await db.SaveChangesAsync(ct);
            var context = new PlatformAccountContext(playlist.UserId, account.Id, account.ExternalAccountId);
            var writer = Writer(account.Service);
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = playlist.UserId,
                Service = account.Service, ConnectedServiceAccountId = account.Id, ExternalAccountId = account.ExternalAccountId,
                ServicePlaylistId = $"pending:{Guid.NewGuid():N}", SyncMode = "bidirectional", State = "creating", LastSyncStatus = "creating",
                AttemptCount = attempt, AutomaticAttempt = automatic
            };
            try
            {
                db.ServicePlaylistMappings.Add(link);
                await db.SaveChangesAsync(ct); // reserve before the non-idempotent provider POST
                await db.Entry(link).Reference(item => item.ConnectedServiceAccount).LoadAsync(ct);
                try { await writer.ValidateCreationAsync(context, ct); }
                catch { link.State = "creation_failed"; throw; }
                var pendingId = link.ServicePlaylistId;
                try
                {
                    link.ServicePlaylistId = await writer.CreatePlaylistAsync(context, playlist.Name, ct);
                    link.State = "active";
                    link.BaselineName = playlist.Name;
                    var baseline = new PlaylistSyncBaseline([]);
                    if (link.Service == "youtube")
                    {
                        // The insert can succeed before playlists.list sees its ID. Persist the
                        // ID and a due read together so a restart can't replay the insert.
                        var now = clock.GetUtcNow();
                        baseline = baseline with { YouTubeVisibilityDeadline = now.AddMinutes(2) };
                        link.AttemptCount = 0;
                        link.LastSyncStatus = "pending";
                        link.NextAttemptAt = now;
                    }
                    link.BaselineJson = baseline.Serialize();
                    await db.SaveChangesAsync(ct);
                }
                catch (PlatformApiException ex) when (ex.Code == "spotify_quota_exceeded"
                    || ex.Code.EndsWith("playlist_creation_rejected", StringComparison.Ordinal))
                {
                    link.State = "creation_failed";
                    await db.SaveChangesAsync(CancellationToken.None);
                    if (ex.Code == "youtube_playlist_creation_rejected"
                        && ex.InnerException is PlatformReconnectRequiredException reconnect) throw reconnect;
                    throw;
                }
                catch
                {
                    link.ServicePlaylistId = pendingId;
                    link.State = "creation_uncertain";
                    link.LastSyncStatus = "creation_uncertain";
                    link.LastError = "The platform may have created this playlist. Check it before attaching the resulting copy.";
                    await db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                var source = await CaptureLinkAsync(playlist, link, ct);
                var snapshot = await MaterializeLinkAsync(link, source, ct);
                RequireComplete(snapshot);
                link.ArtworkUrl = snapshot.ArtworkUrl;
                // Someone may have edited the new playlist before Cantaro
                // received its ID. Merge those edits in a fresh run.
                if (source.Capture is not null && snapshot.Tracks.Count != 0)
                    throw PlaylistWritePreflight.RemoteChanged();
                link.BaselineJson = new PlaylistSyncBaseline([], snapshot.Revision).Serialize();
                await db.SaveChangesAsync(ct);
                reads.Add(new(link, context, snapshot, [], []) { Source = source });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                if (TryDeferYouTubeVisibility(link, ex))
                {
                    await db.SaveChangesAsync(ct);
                    continue;
                }
                logger.LogWarning(ex, "Could not create {Service} counterpart for playlist {PlaylistId}", account.Service, playlist.Id);
                if (expectedAccount is not null && ex is PlatformReconnectRequiredException && IsUnwrittenCreation(link))
                {
                    // Validation failed before any POST. Release only this unwritten reservation.
                    db.ServicePlaylistMappings.Remove(link);
                    await db.SaveChangesAsync(ct);
                    throw;
                }
                if (db.Entry(link).State != EntityState.Detached && link.State != "creation_uncertain")
                    RecordFailure(link, ex);
                await db.SaveChangesAsync(ct);
                if (expectedAccount is not null && ex is PlatformReconnectRequiredException
                    && link.State != "creation_uncertain") throw;
            }
        }
    }

    private static bool IsUnwrittenCreation(ServicePlaylistMapping link)
        => link.State == "creation_failed" && link.ServicePlaylistId.StartsWith("pending:", StringComparison.Ordinal)
            && link.BaselineJson is null && link.PendingWriteJson is null && link.MatchingProgressJson is null;

    private async Task ReconcileAsync(Playlist playlist, LinkRead read, MatchedPlaylist match, CancellationToken ct)
    {
        var link = read.Link;
        var provider = Provider(link.Service);
        var recovery = read.SpotifyPendingWrite;
        var interrupted = recovery?.TrackWrite;
        var progress = match.Progress;
        var entries = match.Entries;
        var destinations = match.Destinations.ToDictionary(item => item.EntryId);
        var ids = match.Destinations.Select(item => item.ExternalId).ToArray();
        var resolvedEntryIds = match.Destinations.Select(item => item.EntryId).ToList();
        var desiredMembers = match.Destinations.Select(item => item.Member).ToList();
        var retainedScopedYouTube = match.RetainedScopedYouTube;

        // Search and metadata resolution can take time. Refuse to overwrite an edit made since the read phase.
        // A complete read of the acknowledged final Spotify batch already checked
        // its exact revision and every slot. Reuse it only if there is no further
        // edit or rename to send. A partial checkpoint still needs preflight.
        var confirming = interrupted is { SpotifyAcceptedAt: not null, SpotifyCheckpoint: { PreviousPrefix: null } finalBatch }
            && link.DesiredName is null && finalBatch.Offset == ids.Length && ids.SequenceEqual(interrupted.Target);
        var fresh = !match.ResolvedTracks && (read.Source?.Capture is not null && recovery is null || confirming)
            ? read.Snapshot : await RefreshForWriteAsync(playlist, read, ct);
        RequireComplete(fresh);
        VerifyScopedYouTube(fresh);
        if (fresh.Name != read.Snapshot.Name || fresh.Tracks.Count != read.Snapshot.Tracks.Count
            || read.Snapshot.Tracks.Zip(fresh.Tracks).Any(pair =>
                pair.First.ExternalId != pair.Second.ExternalId || pair.First.IsAvailable != pair.Second.IsAvailable
                || link.Service == "youtube" && IsStableYouTubeItemId(pair.First.RemoteItemId)
                    && pair.First.RemoteItemId != pair.Second.RemoteItemId))
            throw new PlatformApiException("remote_changed", "The platform playlist changed during sync. Cantaro will read it again before writing.", 409);
        var revision = await db.Playlists.AsNoTracking().Where(item => item.Id == playlist.Id).Select(item => item.SyncRevision).SingleAsync(ct);
        if (revision != match.Revision)
            throw new PlatformApiException("remote_changed", "The Cantaro playlist changed during sync. The platform was not overwritten.", 409);

        var unavailableIds = UnavailableTrackIds(fresh);
        // The YouTube resolutions already exclude new writes for unavailable IDs and
        // retain each separately observed readable occurrence at most once.
        var protectedIds = unavailableIds.ToHashSet(StringComparer.Ordinal);
        var writableIds = link.Service == "youtube" ? ids.ToArray()
            : ids.Where(id => !protectedIds.Contains(id)).ToArray();
        var before = ReadableTrackIds(fresh);
        if (read.YouTubeRecovery != YouTubeRecoveryMode.None)
        {
            // Matching can change the target after the merge. Keep every observed
            // video exactly once and only reorder when the owner chose Cantaro.
            var observed = before.ToHashSet(StringComparer.Ordinal);
            var target = writableIds.ToHashSet(StringComparer.Ordinal);
            if (observed.Count != before.Length || target.Count != writableIds.Length || !observed.IsSubsetOf(target)
                || target.Overlaps(match.AbsentProtectedYouTubeVideos))
                throw PlaylistWritePreflight.RemoteChanged();
        }
        if (read.KeepYouTubeSurvivorOrder)
            ProjectYouTubeSurvivorOrder(before, writableIds, desiredMembers);
        // A fresh local move after the first checkpoint is still pending if
        // recovery projected it out of the verified target.
        var deferredLocalMove = read.YouTubeRecovery == YouTubeRecoveryMode.KeepOrder
            && !read.StartingYouTubeRecovery && read.LocalReordered && !ids.SequenceEqual(writableIds);
        var changesTracks = !writableIds.SequenceEqual(before);
        var writer = changesTracks ? Writer(link.Service) : null;
        var retainedYouTubeOccurrences = writer is YouTubePlaylistWriter && playlist.AllowDuplicateTracks
            ? SelectRetainedYouTubeOccurrences(read, entries, resolvedEntryIds, writableIds)
            : null;
        VerifyRetainedYouTubeOccurrences(fresh);
        int? resumeOffset = null;
        var recoveryExports = new HashSet<Guid>();
        if (interrupted is not null)
        {
            if (!MatchesSpotifyCheckpoint(interrupted, link, read.Account, fresh))
                throw PlaylistWritePreflight.RemoteChanged();

            var scope = PlaylistDestinationBinding.From(link, new PlaylistEntry());
            var previousEntries = recovery!.Items.Where(item => item.DestinationBinding is { } binding
                && binding == (scope with { EntryId = binding.EntryId, ObservationTrackId = binding.ObservationTrackId }))
                .Select(item => item.DestinationBinding!.EntryId).ToHashSet();
            var unboundMembers = recovery.Items.Where(item => item.DestinationBinding is null)
                .Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
            var missing = entries.Where(entry => !destinations.ContainsKey(entry.Id)
                && (previousEntries.Contains(entry.Id) || unboundMembers.Contains(PlaylistSyncItem.From(entry).Identity)))
                .ToArray();
            if (missing.Length > 0)
            {
                // A failed match for a surviving occurrence cannot shrink the target.
                foreach (var entry in missing)
                    if (progress.TryGetValue(entry.Id, out var saved) && saved.ExternalId is null)
                        progress.Remove(entry.Id);
                await SaveMatchingProgressAsync(link, progress, ct);
                throw SpotifyEvidenceUnavailable();
            }

            if (before.SequenceEqual(writableIds.Take(before.Length)))
                resumeOffset = before.Length;
            if (changesTracks)
                recoveryExports.UnionWith(resolvedEntryIds.Skip(resumeOffset ?? 0));
        }

        // Recheck the exact source and catalog revisions after the potentially
        // slow remote read. An expired or withdrawn shared association cannot
        // authorize a new outbound write using an earlier matching checkpoint.
        var toVerify = destinations.Values.Where(item => !item.MembershipOnly
                && (!item.RetainedAcknowledgment || recoveryExports.Contains(item.EntryId)))
            .Select(item => item.EntryId).ToArray();
        List<PlaylistEntry> finalEntries = toVerify.Length == 0 ? [] :
            await MatchingEntries(playlist).Where(entry => toVerify.Contains(entry.Id)).ToListAsync(ct);
        if (finalEntries.Count != toVerify.Length) throw PlaylistWritePreflight.RemoteChanged();
        var associations = await LoadExportEvidenceAsync(playlist, finalEntries, ct);
        var exports = new List<(PlaylistEntry Entry, string ExternalId)>();
        HashSet<(string ExternalId, Guid? TrackId, Guid? ObservationId)>? scopedFreshTracks = null;
        foreach (var entry in finalEntries)
        {
            var requiresExport = recoveryExports.Contains(entry.Id);
            if (!destinations.TryGetValue(entry.Id, out var destination) || destination.MembershipOnly
                || destination.RetainedAcknowledgment && !requiresExport) continue;
            var id = destination.ExternalId;
            if (!await CanExportFromObservationAsync(entry, associations, playlist.UserId, ct))
                throw new PlatformApiException("remote_changed", "Track evidence changed during sync. Cantaro will refresh before writing.", 409);
            if (!HasExportProof(entry, id, progress, link))
            {
                // Keeping a scoped occurrence that is still present does not
                // renew permission to recreate it after removal.
                scopedFreshTracks ??= fresh.Tracks
                    .Where(item => item.ReadScope is { } scope
                        && scope.UserId == playlist.UserId && scope.ConnectedServiceAccountId == link.ConnectedServiceAccountId
                        && scope.ExternalAccountId == link.ExternalAccountId && scope.Service == link.Service
                        && scope.ServicePlaylistId == link.ServicePlaylistId)
                    .Select(item => (item.ExternalId, item.TrackId, item.ObservationId))
                    .ToHashSet();
                if (!requiresExport && scopedFreshTracks.Contains((id, entry.TrackId, entry.TrackObservationId))) continue;
                throw new PlatformApiException("remote_changed", "Track evidence changed during sync. Cantaro will refresh before writing.", 409);
            }
            exports.Add((entry, id));
        }
        if (!recoveryExports.IsSubsetOf(exports.Select(export => export.Entry.Id)))
            throw new PlatformApiException("remote_changed",
                "Track evidence changed during sync. Cantaro will refresh before writing.", 409);

        var exportIds = exports.Select(export => export.ExternalId).ToArray();
        var finalRestrictions = await PlaylistDestinationIdentityEvidence.LoadRestrictionsAsync(db, playlist.UserId,
            link.Service, exportIds.Concat(progress.Values.Select(proof => proof.ExternalId).OfType<string>()),
            clock.GetUtcNow(), ct);
        foreach (var entry in entries)
            if (progress.TryGetValue(entry.Id, out var proof) && proof.ExternalId is { } id
                && PlaylistDestinationIdentityEvidence.IsRestricted(finalRestrictions, id, entry.TrackId))
                progress.Remove(entry.Id);
        if (exports.Any(export => PlaylistDestinationIdentityEvidence.IsRestricted(
            finalRestrictions, export.ExternalId, export.Entry.TrackId)))
        {
            await SaveMatchingProgressAsync(link, progress, ct);
            throw new PlatformApiException("remote_changed", "Track evidence changed during sync. Cantaro will refresh before writing.", 409);
        }

        // Even an approved export requiring no HTTP mutation creates a scoped
        // acknowledgement. Retain its suppression before that receipt can go away.
        await PlaylistExportAttemptStore.RecordAsync(db, read.Account, link.Service, link.ServicePlaylistId, exportIds, ct);
        var verified = fresh;
        List<PlaylistSyncItem> appendCandidates = [];
        // Full matching can find additions between survivors. Those gaps can
        // use the append writer when their existing videos need no edits.
        if (writer is IYouTubeAppendBatchWriter && read.Source?.Capture is not null
            && link.PendingWriteJson is null && fresh.Revision == read.Snapshot.Revision
            && writableIds.Length > before.Length)
        {
            var survivors = before.ToHashSet(StringComparer.Ordinal);
            if (writableIds.Where(survivors.Contains).SequenceEqual(before)
                && (read.YouTubeRecovery != YouTubeRecoveryMode.AllowReorder || writableIds.AsSpan().StartsWith(before)))
                appendCandidates = desiredMembers.Where(item => !survivors.Contains(item.ExternalId!)).ToList();
        }
        if (appendCandidates.Count > 0
            && appendCandidates.DistinctBy(item => item.ExternalId).Count() == appendCandidates.Count
            && appendCandidates.All(item => item.TrackId is not null && item.DestinationBinding is not null)
            && !appendCandidates.Select(item => item.ExternalId!).Except(exportIds, StringComparer.Ordinal).Any())
        {
            var additions = appendCandidates.Take(IYouTubeAppendBatchWriter.BatchSize).ToList();
            var more = additions.Count < appendCandidates.Count;
            if (await AppendAsync(playlist, read, new(additions, match.Unresolved, more), entries, revision, ct)
                is not { } appended) return;
            if (more)
            {
                QueueFreshMerge(link, read.OrderConflict);
                return;
            }
            verified = appended.Snapshot;
            // AppendAsync verified every retained slot and matched each new
            // playlist item ID. The provider controls the new items' positions.
            VerifyTracks(verified, providerPlacement: true);
            // A subsequent rename must preserve the order YouTube confirmed.
            writableIds = ReadableTrackIds(verified);
        }
        else if (changesTracks || recovery is not null)
        {
            var pendingMembers = desiredMembers;
            if (recovery is not null && resumeOffset is null)
            {
                // The old prefix may still be read before the replacement succeeds.
                // Keep its receipts available to the provider's ingestion guard.
                var previousPrefixIds = before.ToHashSet(StringComparer.Ordinal);
                pendingMembers = recovery.Items.Where(item => item.ExternalId is { } id && previousPrefixIds.Contains(id))
                    .Concat(desiredMembers).Distinct().ToList();
            }
            var spotify = link.Service == "spotify" ? writer as ISpotifyPlaylistBatchWriter : null;
            var pending = new PlaylistSyncBaseline(pendingMembers, recovery?.ProviderRevision ?? fresh.Revision)
            {
                TrackWrite = new PlaylistTrackWrite(interrupted?.Before ?? before, writableIds, unavailableIds)
                {
                    SpotifyBatchInFlight = spotify is not null ? false : interrupted?.SpotifyBatchInFlight,
                    SpotifyAcceptedAt = changesTracks ? null : interrupted?.SpotifyAcceptedAt,
                    SpotifyCheckpoint = interrupted?.SpotifyCheckpoint is { } checkpoint
                        ? checkpoint with
                        {
                            PreviousPrefix = resumeOffset is null ? before : null,
                            BeforeFinalBatch = changesTracks ? null : checkpoint.BeforeFinalBatch
                        }
                        : null
                }
            };
            await InstallIntentAsync(playlist, read, revision, pending, ct, link.PendingWriteJson);
            if (writer is not null)
            {
                var youtubeMutationStarted = false;
                try
                {
                    if (spotify is not null)
                    {
                        await spotify.ReconcileBatchesAsync(read.Account, link.ServicePlaylistId, writableIds, fresh,
                            resumeOffset, SaveSpotifyCheckpointAsync, ct,
                            beforeSend: offset => SaveSpotifySendStateAsync(true, offset),
                            onRejected: () => SaveSpotifySendStateAsync(false));
                    }
                    else if (writer is YouTubePlaylistWriter youtube)
                        await youtube.ReconcileKeepingOccurrencesAsync(read.Account, link.ServicePlaylistId, writableIds,
                            fresh, retainedYouTubeOccurrences, ct, BeforeYouTubeSendAsync,
                            id => SaveCheckpointAsync(pending.TrackWrite! with
                            {
                                YouTubeStep = pending.TrackWrite!.YouTubeStep! with { ReturnedId = id }
                            }));
                    else if (recovery is null)
                        await writer.ReconcileAsync(read.Account, link.ServicePlaylistId, writableIds, fresh, ct);
                    else
                        throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);
                }
                catch (PlatformApiException ex) when (ex.StatusCode is 400 or 401 or 403 or 404 or 422 or 429
                    && pending.TrackWrite?.YouTubeStep is { AfterSlots: null, ReturnedId: null } rejected)
                {
                    // A rejection permits a retry only after the next complete
                    // read proves that the attempted insertion did not land.
                    await SaveCheckpointAsync(pending.TrackWrite with { YouTubeStep = rejected with { Rejected = true } });
                    throw;
                }
                catch (PlatformApiException ex) when (ex.Code == "remote_changed"
                    && !youtubeMutationStarted && recovery is null
                    && pending.TrackWrite is { SpotifyCheckpoint: null, SpotifyBatchInFlight: not true })
                {
                    // The initial snapshot rejection happened before any mutations.
                    link.PendingWriteJson = null;
                    await db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                if (link.Service == "youtube")
                {
                    // Retain the successful response across cancellation or a restart
                    // before playlists.list and playlistItems.list agree on the result.
                    pending = pending with { TrackWrite = pending.TrackWrite! with { YouTubeAcceptedAt = clock.GetUtcNow() } };
                    link.PendingWriteJson = pending.Serialize();
                    link.AttemptCount = 0;
                    await db.SaveChangesAsync(CancellationToken.None);
                }
                verified = await RefreshForWriteAsync(playlist, read, ct);

                async Task BeforeYouTubeSendAsync(YouTubeReconcileStep step, CancellationToken token)
                {
                    await InstallRequestAsync(pending.TrackWrite! with { YouTubeStep = step }, token);
                    youtubeMutationStarted = true;
                }
            }
            if (pending.TrackWrite!.YouTubeStep is { } receipt
                && verified.Tracks.Count > writableIds.Length + unavailableIds.Length
                && unavailableIds.SequenceEqual(UnavailableTrackIds(verified))
                && receipt.IndependentAdditions(link, read.Account, pending.TrackWrite, verified) is not null)
            {
                // Keep the receipt until a fresh merge can import the new slots.
                QueueFreshMerge(link, read.OrderConflict);
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            VerifyTracks(verified);
            if (pending.TrackWrite.YouTubeStep is { } step
                && !step.MatchesStep(link, read.Account, verified, accepted: true))
                throw PlaylistWritePreflight.RemoteChanged();
            if (pending.TrackWrite.SpotifyCheckpoint is not null
                && !MatchesSpotifyCheckpoint(pending.TrackWrite, link, read.Account, verified))
                throw PlaylistWritePreflight.RemoteChanged();
            link.PendingWriteJson = (pending with
            {
                Items = desiredMembers,
                YouTubeLocalOrder = deferredLocalMove || read.YouTubeLocalOrder is null ? read.YouTubeLocalOrder
                    : CaptureYouTubeLocalOrder(entries.Select(PlaylistSyncItem.From), [.. desiredMembers, .. read.Deferred],
                        read.YouTubeLocalOrder, read.Deferred),
                TrackWrite = pending.TrackWrite with { Completed = true }
            }).Serialize();
            await db.SaveChangesAsync(CancellationToken.None);

            Task SaveSpotifySendStateAsync(bool inFlight, int? appendOffset = null)
            {
                var write = pending.TrackWrite!;
                var previous = write.SpotifyCheckpoint?.Revision ?? fresh.Revision;
                var next = write with
                {
                    SpotifyBatchInFlight = inFlight,
                    SpotifyRequest = inFlight && !string.IsNullOrWhiteSpace(previous)
                        ? new(read.Account, link.Id, link.ServicePlaylistId,
                            appendOffset ?? Math.Min(write.Target.Length, ISpotifyPlaylistBatchWriter.BatchSize),
                            previous, appendOffset is null) : null
                };
                return inFlight ? InstallRequestAsync(next, ct) : SaveCheckpointAsync(next);
            }

            Task SaveSpotifyCheckpointAsync(int offset, string snapshot)
            {
                var write = pending.TrackWrite!;
                var previous = write.SpotifyCheckpoint;
                SpotifyPlaylistBatchView? beforeFinalBatch = null;
                if (offset == write.Target.Length && !string.IsNullOrWhiteSpace(snapshot)
                    && snapshot != (previous?.Revision ?? fresh.Revision))
                {
                    write = write with { SpotifyAcceptedAt = clock.GetUtcNow() };
                    if (previous is not null)
                        beforeFinalBatch = new(previous.Revision, previous.Offset, previous.PreviousPrefix);
                    link.AttemptCount = 0;
                }
                pending = pending with { Items = desiredMembers };
                return SaveCheckpointAsync(write with
                {
                    SpotifyBatchInFlight = false,
                    SpotifyRequest = null,
                    SpotifyCheckpoint = new(read.Account, link.Id, link.ServicePlaylistId, offset, snapshot)
                        { BeforeFinalBatch = beforeFinalBatch }
                });
            }

            async Task InstallRequestAsync(PlaylistTrackWrite write, CancellationToken token)
            {
                var sending = pending with { TrackWrite = write };
                await InstallIntentAsync(playlist, read, revision, sending, token, link.PendingWriteJson);
                pending = sending;
            }

            Task SaveCheckpointAsync(PlaylistTrackWrite write)
            {
                pending = pending with { TrackWrite = write };
                link.PendingWriteJson = pending.Serialize();
                return db.SaveChangesAsync(CancellationToken.None);
            }
        }

        if (link.DesiredName is { } desiredName && desiredName != verified.Name)
        {
            // Track writes can take several provider requests. Their verification
            // read must still show the name the approved rename would replace.
            if (verified.Name != fresh.Name)
            {
                link.DesiredName = null;
                ObserveRemoteName(playlist, link, verified.Name);
            }
            else
            {
                await provider.RenameAsync(read.Account, link.ServicePlaylistId, desiredName, verified.Name, ct);
                var renamed = await RefreshForWriteAsync(playlist, read, ct);
                VerifyTracks(renamed);
                if (link.Service == "youtube" && !verified.Tracks.Select(slot => slot.RemoteItemId)
                        .SequenceEqual(renamed.Tracks.Select(slot => slot.RemoteItemId)))
                    throw PlaylistWritePreflight.RemoteChanged();
                verified = renamed;
            }
        }
        if (link.DesiredName is { } expectedName && verified.Name != expectedName)
            throw new PlatformApiException("playlist_verification_failed", "The platform did not retain the approved name. Cantaro will retry.", 502);
        link.ArtworkUrl = verified.ArtworkUrl;
        ObserveRemoteName(playlist, link, verified.Name);
        link.DesiredName = null;
        link.PendingWriteJson = null;
        if (link.PendingName is null) link.BaselineName = verified.Name;
        var verifiedItems = await BindDestinationChoicesAsync(link, read.Account,
            await ReadKnownTracksAsync(verified, link.Service, ct), ct,
            acknowledged: retainedScopedYouTube.Count == 0 ? desiredMembers : desiredMembers.Concat(read.Deferred).ToList(),
            spotifyAliasRead: playlist.AllowDuplicateTracks && link.Service == "spotify" ? verified : null,
            youtubeRead: verified);
        var acknowledged = DeferUnavailableMembership(link, verified, read.Acknowledged, verifiedItems).Acknowledged;
        string[]? youtubeLocalOrder = null;
        if (deferredLocalMove)
            youtubeLocalOrder = read.YouTubeLocalOrder;
        else if (read.YouTubeRecovery == YouTubeRecoveryMode.KeepOrder || read.YouTubeLocalOrder is not null)
        {
            var localOrder = CaptureYouTubeLocalOrder(entries.Select(PlaylistSyncItem.From), acknowledged,
                read.YouTubeLocalOrder, read.Deferred);
            var shared = localOrder.ToHashSet(StringComparer.Ordinal);
            var remoteOrder = acknowledged.Select(item => item.ExternalId).OfType<string>()
                .Where(shared.Contains);
            if (!localOrder.SequenceEqual(remoteOrder))
                youtubeLocalOrder = localOrder;
            else if (acknowledged.Count != verified.Tracks.Count
                || verified.Tracks.Any(item => IsOpaqueUnavailableId(item.ExternalId)))
                youtubeLocalOrder = read.YouTubeLocalOrder;
        }
        var guarded = read.ProtectedYouTubeObservations;
        if (read.YouTubeRecovery != YouTubeRecoveryMode.None || guarded is not null)
        {
            guarded = entries.Where(entry => entry.TrackId is null && entry.TrackObservationId is not null
                    && entry.TrackObservation?.MatchStatus != TrackMatchingStatuses.NotMusic)
                .Select(entry => entry.TrackObservationId!.Value)
                .Where(id => read.YouTubeRecovery != YouTubeRecoveryMode.None || read.ProtectedYouTubeObservations!.Contains(id))
                .ToHashSet();
        }
        await PlaylistReceiptStore.StageAsync(db, link, new PlaylistSyncBaseline(acknowledged, verified.Revision)
        {
            PreserveRepeatedItems = false,
            YouTubeLocalOrder = youtubeLocalOrder,
            ProtectedYouTubeObservations = guarded is { Count: > 0 } ? guarded : null
        }, ct);
        link.CanonicalRevision = playlist.SyncRevision;
        link.UnresolvedCount = match.Unresolved;
        link.LastSyncedAt = clock.GetUtcNow();
        link.LastSyncStatus = match.Unresolved > 0 ? "partial" : "success";
        link.NextAttemptAt = null; // unresolved identities are looked up again on the next daily run
        link.AttemptCount = 0;
        link.LastError = null;
        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress
            .Where(item => item.Value.ExternalId is not null).ToDictionary());
        link.MatchingProcessedCount = 0;
        link.MatchingTotalCount = 0;

        void VerifyTracks(PlaylistRemoteSnapshot snapshot, bool providerPlacement = false)
        {
            RequireComplete(snapshot);
            if (read.YouTubeRecovery != YouTubeRecoveryMode.None
                && (snapshot.Id != link.ServicePlaylistId || !HasUniqueYouTubeSlots(snapshot)))
                throw PlaylistWritePreflight.RemoteChanged();
            VerifyScopedYouTube(snapshot);
            VerifyRetainedYouTubeOccurrences(snapshot);
            var actual = ReadableTrackIds(snapshot);
            var matches = providerPlacement
                ? actual.Order(StringComparer.Ordinal).SequenceEqual(writableIds.Order(StringComparer.Ordinal))
                : writableIds.SequenceEqual(actual);
            if (!matches || !unavailableIds.SequenceEqual(UnavailableTrackIds(snapshot)))
                throw new PlatformApiException("playlist_verification_failed",
                    "The platform did not retain the requested tracks. Cantaro will retry from fresh state.", 502);
        }

        void VerifyRetainedYouTubeOccurrences(PlaylistRemoteSnapshot snapshot)
        {
            if (retainedYouTubeOccurrences is not { Count: > 0 }) return;
            var slots = snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            foreach (var (itemId, videoId) in retainedYouTubeOccurrences)
                if (snapshot.Id != link.ServicePlaylistId
                    || slots[itemId].Take(2).ToArray() is not [{ IsAvailable: true } slot]
                    || slot.ExternalId != videoId)
                    throw PlaylistWritePreflight.RemoteChanged();
        }

        void VerifyScopedYouTube(PlaylistRemoteSnapshot snapshot)
        {
            if (retainedScopedYouTube.Count == 0) return;
            var slots = snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            foreach (var item in retainedScopedYouTube.Values)
                if (snapshot.Id != link.ServicePlaylistId
                    || slots[item.RemoteItemId].Take(2).ToArray() is not [var slot] || !slot.IsAvailable
                    || slot.ExternalId != item.ExternalId || slot.TrackId != item.TrackId
                    || slot.ObservationId != item.ObservationId || slot.ReadScope != item.ReadScope)
                    throw PlaylistWritePreflight.RemoteChanged();
        }
    }

    private static void ProjectYouTubeSurvivorOrder(IReadOnlyList<string> before,
        string[] target, List<PlaylistSyncItem> members)
    {
        var targetSlots = target.Select((id, index) => (VideoId: id, Index: index))
            .GroupBy(item => item.VideoId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<int>(group.Select(item => item.Index)), StringComparer.Ordinal);
        var survivors = new List<int>();
        foreach (var id in before)
            if (targetSlots.TryGetValue(id, out var slots) && slots.TryDequeue(out var index))
                survivors.Add(index);

        // Fill only the survivor slots, leaving the intended addition positions
        // intact. Keep each destination receipt with the video it describes.
        var destinations = survivors.Order().ToArray();
        if (survivors.SequenceEqual(destinations)) return;
        var orderedMembers = survivors.Select(index => members[index]).ToArray();
        for (var index = 0; index < destinations.Length; index++)
        {
            var destination = destinations[index];
            var member = orderedMembers[index];
            target[destination] = member.ExternalId!;
            members[destination] = member;
        }
    }

    private static Dictionary<string, string>? SelectRetainedYouTubeOccurrences(LinkRead read,
        List<PlaylistEntry> entries, List<Guid> resolvedEntryIds, string[] desiredVideoIds)
    {
        var link = read.Link;
        if (read.Snapshot.Id != link.ServicePlaylistId
            || !PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, read.Account, "youtube")
            || read.Acknowledged is not { } baseline)
            return null;

        var readableByVideo = read.Snapshot.Tracks.Where(item => item.IsAvailable)
            .ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var reductions = resolvedEntryIds.Zip(desiredVideoIds)
            .GroupBy(item => item.Second, StringComparer.Ordinal)
            .Where(group => group.Count() < readableByVideo[group.Key].Count()).ToArray();
        if (reductions.Length == 0) return null;

        var entriesById = entries.ToDictionary(entry => entry.Id);
        var priorByEntry = baseline.Where(item => item.DestinationBinding is not null)
            .ToLookup(item => (item.DestinationBinding!.EntryId, item.ExternalId));
        var priorById = baseline.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var slots = read.Snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var retained = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in reductions)
        {
            var exactIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (entryId, videoId) in group)
            {
                var entry = entriesById[entryId];
                if (priorByEntry[(entryId, videoId)].Take(2).ToArray() is not [var prior]
                    || prior.Service != "youtube" || prior.DestinationBinding != PlaylistDestinationBinding.From(link, entry)
                    || prior.TrackId != entry.TrackId || prior.ObservationId != entry.TrackObservationId
                    || prior.RemoteItemId is not { } itemId || !IsStableYouTubeItemId(itemId)
                    || priorById[itemId].Count() != 1
                    || slots[itemId].Take(2).ToArray() is not [{ IsAvailable: true } slot]
                    || slot.ExternalId != videoId
                    || slot.TrackId is { } trackId && trackId != prior.TrackId
                    || slot.ObservationId is { } observationId && observationId != prior.ObservationId)
                    break;
                exactIds.Add(itemId);
            }
            // Incomplete receipts leave surplus selection to the normal matcher.
            if (exactIds.Count == group.Count())
                foreach (var itemId in exactIds)
                    retained.Add(itemId, group.Key);
        }
        return retained;
    }

    private readonly record struct SpotifyDestinationClaim(Guid? EntryId, Guid? TrackId);

    private static void AddSpotifyDestinationClaim(Dictionary<string, SpotifyDestinationClaim> claims, string id,
        SpotifyDestinationClaim claim)
    {
        if (!claims.TryAdd(id, claim))
        {
            var existing = claims[id];
            claims[id] = new(existing.EntryId == claim.EntryId ? claim.EntryId : null,
                existing.TrackId == claim.TrackId ? claim.TrackId : null);
        }
    }

    private static Dictionary<string, SpotifyDestinationClaim> ReadSpotifyDestinationClaims(LinkRead read, List<PlaylistEntry> entries)
    {
        var claims = new Dictionary<string, SpotifyDestinationClaim>(StringComparer.Ordinal);
        var scope = PlaylistDestinationBinding.From(read.Link, new PlaylistEntry());
        var remoteIds = read.Snapshot.Tracks.Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
        var byId = entries.ToDictionary(entry => entry.Id);
        foreach (var item in (read.Previous ?? []).Concat(read.Acknowledged ?? read.Items))
        {
            if (item.ExternalId is not { } id || !remoteIds.Contains(id)
                || item.DestinationBinding is not { } binding
                || binding != (scope with { EntryId = binding.EntryId, ObservationTrackId = binding.ObservationTrackId }))
                continue;
            var trackId = byId.GetValueOrDefault(binding.EntryId)?.TrackId == item.TrackId ? item.TrackId : null;
            AddSpotifyDestinationClaim(claims, id, new(binding.EntryId, trackId));
        }

        var byObservation = entries.ToLookup(entry => entry.TrackObservationId);
        var byTrack = entries.ToLookup(entry => entry.TrackId);
        foreach (var group in read.Snapshot.Tracks.GroupBy(item => item.ExternalId, StringComparer.Ordinal))
        {
            if (claims.TryGetValue(group.Key, out var bound))
            {
                if (bound.TrackId is { } trackId && group.Any(item => item.TrackId is { } observed && observed != trackId))
                    claims[group.Key] = bound with { TrackId = null };
                continue;
            }
            // Independent provider reads need no destination binding. Reserve
            // the ID even if the local member cannot be identified uniquely.
            foreach (var item in group)
            {
                var owner = item.ObservationId is { } observationId && byObservation[observationId].Take(2).ToArray() is [var observed]
                    ? observed
                    : item.TrackId is { } trackId && byTrack[trackId].Take(2).ToArray() is [var tracked] ? tracked : null;
                var canonical = owner is null || owner.TrackId == item.TrackId ? item.TrackId : null;
                AddSpotifyDestinationClaim(claims, group.Key, new(owner?.Id, canonical));
            }
        }
        return claims;
    }

    private static HashSet<Guid> UnavailableEntries(LinkRead read, List<PlaylistEntry> entries, HashSet<string> unavailable,
        out HashSet<Guid> exactUnavailableEntries)
    {
        exactUnavailableEntries = [];
        var protectedEntries = new HashSet<Guid>();
        if (unavailable.Count == 0) return protectedEntries;
        var link = read.Link;
        var entriesById = entries.ToDictionary(entry => entry.Id);
        var exact = read.ConfirmedYouTubeOccurrences.ToHashSet();
        foreach (var item in read.Deferred)
            if (item.DestinationBinding is { } binding && entriesById.TryGetValue(binding.EntryId, out var entry)
                && binding == (PlaylistDestinationBinding.From(link, entry) with { ObservationTrackId = binding.ObservationTrackId }))
            {
                protectedEntries.Add(entry.Id);
                if (exact.Contains(item) && entry.TrackId == item.TrackId && entry.TrackObservationId == item.ObservationId)
                    exactUnavailableEntries.Add(entry.Id);
            }

        var acknowledgedIds = read.Deferred.Select(item => item.ExternalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unbound = read.Deferred.Where(item => item.DestinationBinding is null)
            .Concat(read.Snapshot.Tracks.Where(item => !item.IsAvailable && !IsOpaqueUnavailableId(item.ExternalId)
                && !acknowledgedIds.Contains(item.ExternalId)
                && (item.TrackId is not null || item.ObservationId is not null))
                .Select(item => PlaylistSyncItem.From(item, link.Service)));
        foreach (var item in unbound)
        {
            var available = entries.Where(entry => !protectedEntries.Contains(entry.Id));
            var match = available.FirstOrDefault(entry => item.ObservationId is { } observationId && entry.TrackObservationId == observationId)
                ?? available.FirstOrDefault(entry => PlaylistSyncItem.From(entry).Identity == item.Identity);
            if (match is not null) protectedEntries.Add(match.Id);
        }
        return protectedEntries;
    }

    private static string? AttachedDestinationId(PlaylistEntry entry, string service, int userId)
    {
        var observation = entry.TrackObservation;
        var track = entry.Track;
        if (observation?.SourceType == service && ProviderCatalogPolicy.HasOwnedInput(observation, userId)
            && (track is null || observation.TrackId == track.Id))
            return observation.ExternalId;
        return null;
    }
}
