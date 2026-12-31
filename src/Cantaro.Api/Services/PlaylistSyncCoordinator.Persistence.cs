using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    private Task PersistAtomicallyAsync(Func<Task> operation, CancellationToken ct)
        => new PlaylistTransactionStrategy(db).ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(ct) : null;
            await operation();
            if (transaction is not null) await transaction.CommitAsync(ct);
        });

    // SaveItemsAsync saves in stages to release unique positions. Replaying the delegate
    // would reuse tracked entities from a rolled-back attempt. Suppress command-level
    // retries for this transaction; a later sync retries with a fresh context and read.
    // Provider calls stay outside this scope so database retries cannot replay them.
    // Manual confirmation also saves materialization in stages and uses this policy.
    internal sealed class PlaylistTransactionStrategy(DbContext context)
        : ExecutionStrategy(context, 0, TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => false;
    }

    private async Task WithLeaseAsync(int userId, Guid playlistId, Func<Playlist, CancellationToken, Task> operation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ActiveLeases.TryAdd(playlistId, 0)) throw new PlatformApiException("sync_in_progress", "This playlist is already being synced.", 409);
        var leaseId = Guid.NewGuid();
        var acquired = false;
        try
        {
            var now = clock.GetUtcNow();
            var playlist = await RequirePlaylistAsync(userId, playlistId, ct);
            if (db.Database.IsRelational())
            {
                var count = await db.Playlists.Where(item => item.Id == playlistId && item.UserId == userId
                    && (item.SyncLeaseExpiresAt == null || item.SyncLeaseExpiresAt <= now))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SyncLeaseId, leaseId)
                        .SetProperty(item => item.SyncLeaseExpiresAt, now.AddMinutes(30)), ct);
                if (count != 1) throw new PlatformApiException("sync_in_progress", "This playlist is already being synced.", 409);
                // Record acquisition before the cancellable reload so finally can release it.
                acquired = true;
                await db.Entry(playlist).ReloadAsync(ct);
            }
            else
            {
                if (playlist.SyncLeaseExpiresAt > now) throw new PlatformApiException("sync_in_progress", "This playlist is already being synced.", 409);
                playlist.SyncLeaseId = leaseId;
                playlist.SyncLeaseExpiresAt = now.AddMinutes(30);
                await db.SaveChangesAsync(ct);
                acquired = true;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            await operation(playlist, deadline.Token);
        }
        finally
        {
            try
            {
                if (acquired)
                {
                    try
                    {
                        if (db.Database.IsRelational())
                        {
                            await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId
                                    && link.LastSyncStatus == "running" && link.Playlist!.SyncLeaseId == leaseId)
                                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.LastSyncStatus, "pending")
                                    .SetProperty(link => link.LastSyncIssueCode, (string?)null),
                                    CancellationToken.None);
                            foreach (var link in db.ServicePlaylistMappings.Local.Where(link => link.PlaylistId == playlistId
                                         && link.LastSyncStatus == "running"))
                            {
                                link.LastSyncStatus = "pending";
                                link.LastSyncIssueCode = null;
                            }
                        }
                        else
                        {
                            var running = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId
                                && link.LastSyncStatus == "running").ToListAsync(CancellationToken.None);
                            foreach (var link in running)
                            {
                                link.LastSyncStatus = "pending";
                                link.LastSyncIssueCode = null;
                            }
                            if (running.Count > 0) await db.SaveChangesAsync(CancellationToken.None);
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Could not clear running status for playlist {PlaylistId}", playlistId);
                    }
                    if (db.Database.IsRelational())
                        await db.Playlists.Where(item => item.Id == playlistId && item.SyncLeaseId == leaseId)
                            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SyncLeaseId, (Guid?)null)
                                .SetProperty(item => item.SyncLeaseExpiresAt, (DateTimeOffset?)null), CancellationToken.None);
                    else
                    {
                        var playlist = await db.Playlists.SingleOrDefaultAsync(item => item.Id == playlistId, CancellationToken.None);
                        if (playlist?.SyncLeaseId == leaseId)
                        {
                            playlist.SyncLeaseId = null;
                            playlist.SyncLeaseExpiresAt = null;
                            await db.SaveChangesAsync(CancellationToken.None);
                        }
                    }
                }
            }
            finally { ActiveLeases.TryRemove(playlistId, out _); }
        }
    }

    private Task<List<PlaylistEntry>> ReadEntriesAsync(Guid playlistId, CancellationToken ct)
        => db.PlaylistEntries.Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == playlistId).OrderBy(item => item.Position).ToListAsync(ct);

    private async Task<List<PlaylistSyncItem>> ReadItemsAsync(Guid playlistId, CancellationToken ct,
        string? mergingService = null, List<PlaylistEntry>? entries = null)
    {
        entries ??= await ReadEntriesAsync(playlistId, ct);
        // A Spotify-only merge has no YouTube read to supply the recovery guards.
        var guarded = new HashSet<Guid>();
        if (mergingService == "spotify" && entries.Any(entry => entry.TrackObservation?.SourceType == "youtube"))
        {
            var baselines = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId
                    && link.Service == "youtube" && link.State == "active")
                .Select(link => link.BaselineJson).ToListAsync(ct);
            foreach (var json in baselines)
                if (PlaylistSyncBaseline.Parse(json) is { YouTubeRecovery: not YouTubeRecoveryMode.None,
                    ProtectedYouTubeObservations: { } sources })
                    guarded.UnionWith(sources);
        }
        return entries.Select(entry => PlaylistSyncItem.From(entry) with
        {
            LocalEntryId = entry.Id,
            PreserveLocalEntry = entry.TrackObservationId is { } source && guarded.Contains(source)
        }).ToList();
    }

    private Task<List<PlaylistSyncItem>> BindDestinationChoicesAsync(ServicePlaylistMapping link,
        PlatformAccountContext account, List<PlaylistSyncItem> incoming, CancellationToken ct,
        HashSet<Guid>? confirmedEntries = null, IReadOnlyList<PlaylistSyncItem>? acknowledged = null,
        PlaylistRemoteSnapshot? spotifyAliasRead = null, PlaylistRemoteSnapshot? youtubeRead = null,
        List<PlaylistEntry>? localEntries = null)
        => PlaylistDestinationReadBindings.BindAsync(db, link, account, incoming, ct, confirmedEntries, acknowledged,
            spotifyAliasRead: spotifyAliasRead, youtubeRead: youtubeRead, localEntries: localEntries);

    private async Task<(List<PlaylistSyncItem> Confirmed, HashSet<PlaylistSyncItem> Comparisons)> ConfirmYouTubeOccurrencesAsync(
        ServicePlaylistMapping link, IReadOnlyList<PlaylistSyncItem> previous, List<PlaylistSyncItem> exactOccurrences,
        List<(PlaylistSyncItem Receipt, bool RemotePresent)> comparisonCandidates,
        HashSet<Guid> confirmedEntries, CancellationToken ct)
    {
        if (exactOccurrences.Count == 0 && comparisonCandidates.Count == 0) return ([], []);
        var byBinding = previous.ToLookup(item => item.DestinationBinding?.EntryId);
        var scope = PlaylistDestinationBinding.From(link, new PlaylistEntry());
        bool IsScoped(PlaylistSyncItem item) => item.DestinationBinding is { } binding
            && binding.EntryId != Guid.Empty && byBinding[binding.EntryId].Count() == 1
            && binding == (scope with { EntryId = binding.EntryId, ObservationTrackId = binding.ObservationTrackId });

        var candidates = exactOccurrences.Where(IsScoped).ToList();
        var comparable = comparisonCandidates.Where(candidate => IsScoped(candidate.Receipt)).ToList();
        var ids = candidates.Concat(comparable.Select(candidate => candidate.Receipt))
            .Select(item => item.DestinationBinding!.EntryId).Distinct().ToArray();
        if (ids.Length == 0) return ([], []);
        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == link.PlaylistId && item.OwnerUserId == link.UserId && ids.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, ct);
        var confirmed = new List<PlaylistSyncItem>();
        foreach (var item in candidates)
        {
            if (!entries.TryGetValue(item.DestinationBinding!.EntryId, out var entry) || !MatchesEntry(item, entry)) continue;
            if (item.TrackId is null && (item.ObservationId is null
                || entry.TrackObservation is not { TrackId: null, SourceType: "youtube", MatchStatus: TrackMatchingStatuses.Pending } source
                || source.ExternalId != item.ExternalId))
                continue;
            confirmedEntries.Add(entry.Id);
            confirmed.Add(item);
        }

        var comparisons = new HashSet<PlaylistSyncItem>();
        var missing = new List<PlaylistSyncItem>();
        foreach (var (item, remotePresent) in comparable)
        {
            if (item.TrackId is null) continue;
            if (!entries.TryGetValue(item.DestinationBinding!.EntryId, out var entry))
                missing.Add(item);
            else if (!remotePresent && MatchesEntry(item, entry))
                comparisons.Add(item);
        }
        if (missing.Count > 0)
        {
            // A row outside this playlist or owner is not a local deletion.
            var missingIds = missing.Select(item => item.DestinationBinding!.EntryId).ToArray();
            var wrongScopeIds = await db.PlaylistEntries.Where(item => missingIds.Contains(item.Id))
                .Select(item => item.Id).ToHashSetAsync(ct);
            missing.RemoveAll(item => wrongScopeIds.Contains(item.DestinationBinding!.EntryId));
        }
        if (missing.Count > 0)
        {
            // A deleted entry can identify a previous occurrence for the merge.
            // Check that the recording and any source evidence still agree.
            var trackIds = missing.Select(item => item.TrackId!.Value).Distinct().ToArray();
            var tracks = await db.Tracks.Where(item => trackIds.Contains(item.Id)).Select(item => item.Id).ToHashSetAsync(ct);
            var observationIds = missing.Select(item => item.ObservationId).OfType<Guid>().Distinct().ToArray();
            var observations = observationIds.Length == 0 ? [] : await db.TrackObservations.AsNoTracking()
                .Where(item => item.OwnerUserId == link.UserId && observationIds.Contains(item.Id)
                    && item.MatchStatus != TrackMatchingStatuses.NotMusic).ToDictionaryAsync(item => item.Id, ct);
            foreach (var item in missing)
                if (tracks.Contains(item.TrackId!.Value)
                    && (item.ObservationId is { } id
                        ? observations.TryGetValue(id, out var observation)
                            && observation.TrackId == item.DestinationBinding!.ObservationTrackId
                        : item.DestinationBinding!.ObservationTrackId is null))
                    comparisons.Add(item);
        }

        if (comparisons.Count > 0)
        {
            // Keep ordinal matching for uncertain siblings. An unverified
            // prior copy could otherwise consume the new slot's canonical key.
            var keyed = confirmed.ToHashSet();
            keyed.UnionWith(comparisons);
            var uncertain = previous.Where(item => !keyed.Contains(item)).Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
            comparisons.RemoveWhere(item => uncertain.Contains(item.Identity));
        }
        return (confirmed, comparisons);

        bool MatchesEntry(PlaylistSyncItem item, PlaylistEntry entry)
            => entry.TrackId == item.TrackId && entry.TrackObservationId == item.ObservationId
                && item.DestinationBinding == PlaylistDestinationBinding.From(link, entry)
                && (item.ObservationId is null || entry.TrackObservation?.OwnerUserId == link.UserId);
    }

    private async Task<List<PlaylistSyncItem>> NormalizeIdentitiesAsync(IEnumerable<PlaylistSyncItem> source, CancellationToken ct)
    {
        var items = source.ToList();
        var ids = items.Where(item => item.DestinationBinding is null && item.ReadScope is null
            && item.ObservationId.HasValue).Select(item => item.ObservationId!.Value).Distinct().ToList();
        if (ids.Count == 0) return items;
        var observations = await db.TrackObservations.AsNoTracking().Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.SourceType, item.ExternalId }).ToDictionaryAsync(item => item.Id, ct);
        return items.Select(item => item.DestinationBinding is null && item.ReadScope is null
            && item.ObservationId is { } id && observations.TryGetValue(id, out var observation)
            ? item with { ExternalId = observation.ExternalId, Service = observation.SourceType }
            : item).ToList();
    }

    private async Task<bool> SaveItemsAsync(Playlist playlist, IReadOnlyList<PlaylistSyncItem> target, CancellationToken ct,
        IReadOnlySet<Guid>? confirmedEntries = null, List<PlaylistEntry>? entries = null)
    {
        var normalized = PlaylistSyncMerge.Normalize(target, playlist.AllowDuplicateTracks);
        entries ??= await ReadEntriesAsync(playlist.Id, ct);
        var existing = entries.Select(entry => (Entry: entry, Item: PlaylistSyncItem.From(entry))).ToArray();
        var byIdentity = existing.GroupBy(candidate => candidate.Item.Identity)
            .ToDictionary(group => group.Key, group => new Queue<PlaylistEntry>(group.Select(item => item.Entry)));
        var byObservation = existing.Where(candidate => candidate.Entry.TrackObservationId is not null)
            .GroupBy(candidate => (candidate.Item.Identity, candidate.Entry.TrackObservationId!.Value))
            .ToDictionary(group => group.Key, group => new Queue<PlaylistEntry>(group.Select(item => item.Entry)));
        var bySource = existing.Where(candidate => candidate.Item.ExternalId is not null)
            .GroupBy(candidate => (candidate.Item.Identity, candidate.Item.Service, candidate.Item.ExternalId!))
            .ToDictionary(group => group.Key, group => new Queue<PlaylistEntry>(group.Select(item => item.Entry)));
        var consumed = new HashSet<Guid>();
        var retained = new PlaylistEntry?[normalized.Count];
        if (normalized.Any(item => item.PreserveLocalEntry))
        {
            // Reserve the validated row before an earlier canonical sibling can consume it.
            var byId = entries.ToDictionary(entry => entry.Id);
            for (var index = 0; index < normalized.Count; index++)
            {
                var item = normalized[index];
                if (item.PreserveLocalEntry && item.LocalEntryId is { } id && confirmedEntries?.Contains(id) == true
                    && byId.TryGetValue(id, out var entry) && entry.OwnerUserId == playlist.UserId && entry.TrackId == item.TrackId
                    && entry.TrackObservationId == item.ObservationId && consumed.Add(id))
                    retained[index] = entry;
            }
        }
        for (var index = 0; index < normalized.Count; index++)
        {
            if (retained[index] is not null) continue;
            var item = normalized[index];
            var match = (item.ObservationId is { } observationId
                    ? Consume(byObservation.GetValueOrDefault((item.Identity, observationId))) : null)
                ?? (item.ExternalId is { } externalId
                    ? Consume(bySource.GetValueOrDefault((item.Identity, item.Service, externalId))) : null)
                ?? Consume(byIdentity.GetValueOrDefault(item.Identity));
            retained[index] = match;
        }

        PlaylistEntry? Consume(Queue<PlaylistEntry>? candidates)
        {
            if (candidates is null) return null;
            while (candidates.TryDequeue(out var candidate))
                if (consumed.Add(candidate.Id)) return candidate;
            return null;
        }

        var available = entries.Where(entry => !consumed.Contains(entry.Id)).ToArray();
        var playlistChanged = available.Length > 0 || retained.Any(entry => entry is null);
        var observationChanged = false;
        var positionsChanged = false;
        for (var index = 0; index < normalized.Count; index++)
        {
            var item = normalized[index];
            var entry = retained[index];
            if (entry is null) continue;
            // Reading another occurrence of this canonical track must not replace
            // the original source evidence bound to this entry's manual choice.
            if (entry.TrackId == item.TrackId && confirmedEntries?.Contains(entry.Id) == true)
                normalized[index] = item = item with { ObservationId = entry.TrackObservationId };
            positionsChanged |= entry.Position != index;
            playlistChanged |= entry.Position != index || entry.TrackId != item.TrackId;
            observationChanged |= entry.TrackObservationId != item.ObservationId;
        }
        if (!playlistChanged && !observationChanged) return false;

        // The shared graph is read-only. Track only playlist rows for the
        // change, never attach the provider metadata brought in with them.
        if (entries.Count > 0 && db.Entry(entries[0]).State == EntityState.Detached)
        {
            var tracked = db.PlaylistEntries.Local.Where(row => row.PlaylistId == playlist.Id).ToDictionary(row => row.Id);
            for (var index = 0; index < retained.Length; index++)
                if (retained[index] is { } entry) retained[index] = Track(entry);
            available = available.Select(Track).ToArray();

            PlaylistEntry Track(PlaylistEntry entry)
            {
                if (tracked.TryGetValue(entry.Id, out var current))
                {
                    if (current.Position != entry.Position || current.TrackId != entry.TrackId
                        || current.TrackObservationId != entry.TrackObservationId)
                        throw PlaylistWritePreflight.RemoteChanged();
                    return current;
                }
                db.Entry(entry).State = EntityState.Unchanged;
                return entry;
            }
        }
        db.PlaylistEntries.RemoveRange(available);
        if (positionsChanged && db.Database.IsNpgsql())
        {
            if (available.Length > 0) await db.SaveChangesAsync(ct);
            await MoveEntriesAsync(playlist, retained, ct);
        }
        else if (positionsChanged)
        {
            // SQLite enforces uniqueness per row. Park just the changing rows.
            var temporaryPosition = checked(Math.Max(entries.Max(entry => entry.Position), normalized.Count - 1) + 1);
            for (var i = 0; i < retained.Length; i++)
                if (retained[i] is { } entry && entry.Position != i) entry.Position = checked(temporaryPosition++);
            await db.SaveChangesAsync(ct);
        }
        else if (available.Length > 0)
            await db.SaveChangesAsync(ct);

        for (var index = 0; index < normalized.Count; index++)
        {
            var item = normalized[index];
            if (retained[index] is { } entry)
            {
                entry.Position = index;
                if (entry.TrackId != item.TrackId || entry.TrackObservationId != item.ObservationId)
                    entry.SourceService = item.Service;
                entry.TrackId = item.TrackId;
                entry.TrackObservationId = item.ObservationId;
            }
            else
                db.PlaylistEntries.Add(new PlaylistEntry
                {
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = playlist.UserId, Position = index,
                    TrackId = item.TrackId, TrackObservationId = item.ObservationId,
                    SourceService = item.Service, AddedAt = clock.GetUtcNow()
                });
        }
        playlist.SyncRevision++;
        playlist.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return playlistChanged;
    }

    private async Task MoveEntriesAsync(Playlist playlist, PlaylistEntry?[] retained, CancellationToken ct)
    {
        var positions = Enumerable.Range(0, retained.Length)
            .Where(i => retained[i] is { } entry && entry.Position != i).ToArray();
        var ids = positions.Select(i => retained[i]!.Id).ToArray();
        // The deferrable unique constraint checks the complete statement's result.
        var moved = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "PlaylistEntries" AS entry SET "Position" = moved.position
              FROM unnest({ids}::uuid[], {positions}::int[]) AS moved(id, position)
             WHERE entry."Id" = moved.id AND entry."PlaylistId" = {playlist.Id}
               AND entry."OwnerUserId" = {playlist.UserId}
            """, ct);
        if (moved != positions.Length) throw PlaylistWritePreflight.RemoteChanged();
        foreach (var position in positions)
        {
            var entry = retained[position]!;
            var property = db.Entry(entry).Property(item => item.Position);
            entry.Position = position;
            property.OriginalValue = position;
        }
    }

    private bool TryDeferYouTubeVisibility(ServicePlaylistMapping link, Exception exception)
    {
        if (exception is not PlatformApiException { Code: "youtube_playlist_unavailable", StatusCode: 404 }
            || link is not { Service: "youtube", State: "active", LastSyncedAt: null, PendingWriteJson: null }
            || PlaylistReceiptStore.Header(link) is not
                { YouTubeVisibilityDeadline: { } deadline, Items.Count: 0, ProviderRevision: null, ReceiptIndex: null })
            return false;

        return ScheduleConfirmationRead(link, PlaylistSyncIssue.AwaitingPlaylist, deadline);
    }

    private bool ScheduleConfirmationRead(ServicePlaylistMapping link, string issue, DateTimeOffset deadline)
    {
        if (link.AttemptCount >= 4) return false;
        var delay = link.AttemptCount switch { 0 => 1, 1 => 5, 2 => 15, _ => 30 };
        var due = clock.GetUtcNow().AddSeconds(delay);
        if (due > deadline) return false;

        link.AttemptCount++;
        link.LastSyncStatus = "pending";
        link.LastSyncIssueCode = issue;
        link.LastError = null;
        link.NextAttemptAt = due;
        logger.LogInformation("Waiting for {Platform} for mapping {MappingId}. Reason {Issue}, read attempt {AttemptCount}, retry at {NextAttemptAt}",
            link.Service, link.Id, issue, link.AttemptCount, due);
        return true;
    }

    private static DateTimeOffset? ConfirmationTime(ServicePlaylistMapping link, Exception exception)
    {
        if (link is not { State: "active", PendingWriteJson: not null }
            || exception is not PlatformApiException { StatusCode: 503 } error
            || PlaylistSyncBaseline.Parse(link.PendingWriteJson) is not { TrackWrite: { Completed: false } write } pending)
            return null;
        return link.Service switch
        {
            "youtube" when error.Code is "incomplete_playlist" or "youtube_changes_not_visible" => write.YouTubeAcceptedAt,
            "spotify" when error.Code is "incomplete_playlist" or "spotify_changes_not_visible"
                && SpotifyConfirmationRevision(link, pending) is not null => write.SpotifyAcceptedAt,
            _ => null
        };
    }

    private void RecordFailure(ServicePlaylistMapping link, Exception exception, string stage = "lifecycle")
    {
        if (stage == "read" && TryDeferYouTubeVisibility(link, exception)) return;
        if (stage is "read" or "write" && ConfirmationTime(link, exception) is { } acceptedAt)
        {
            if (ScheduleConfirmationRead(link, PlaylistSyncIssue.VerifyingChanges, acceptedAt.AddMinutes(2))) return;
            link.LastSyncStatus = "error";
            link.LastSyncIssueCode = PlaylistSyncIssue.WriteUncertain;
            link.LastError = PlaylistSyncIssue.UnverifiedChangeMessage;
            link.NextAttemptAt = null;
            logger.LogWarning("{Platform} changes could not be verified for mapping {MappingId}. Keeping the pending write",
                link.Service, link.Id);
            return;
        }
        link.LastSyncIssueCode = null;
        var diagnosticReason = (exception as PlatformApiException)?.DiagnosticReason;
        if (exception is Spotify.SpotifyCatalogContinuationRequired continuation && continuation.MappingId == link.Id)
        {
            ScheduleSpotifyCatalogContinuation(link);
            return;
        }
        if (exception is PlatformReconnectRequiredException reconnect)
        {
            link.LastSyncStatus = "reconnect_required";
            link.LastError = exception.Message;
            link.NextAttemptAt ??= clock.GetUtcNow();
            LogFailure(reconnect.Code);
            return;
        }
        if (exception is PlatformApiException { StatusCode: 429 } rateLimit)
        {
            link.LastSyncStatus = IsSpotifyQuotaExceeded(rateLimit) ? "quota_limited" : "rate_limited";
            link.LastError = null;
            link.NextAttemptAt = clock.GetUtcNow().Add(rateLimit.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
                ? retryAfter : link.Service == "spotify"
                    ? (IsSpotifyQuotaExceeded(rateLimit) ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30))
                    : TimeSpan.FromMinutes(1));
            LogFailure(rateLimit.Code);
            return;
        }
        var failure = MusicSyncFailureClassifier.Classify(exception);
        link.LastSyncStatus = "error";
        link.LastError = failure.Message;
        link.AttemptCount++;
        var verifyMutation = stage == "write" && PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.TrackWrite
            is { Append: not null } or { Edit: not null };
        // A manual-sort rejection has a definite remedy even when we still need
        // a fresh read to verify earlier steps of the write.
        var uncertain = verifyMutation && failure.Code != "youtube_manual_sort_required";
        var issue = uncertain ? PlaylistSyncIssue.WriteUncertain : PlaylistSyncIssue.Classify(failure.Code, diagnosticReason);
        // A catalog disagreement or duplicate will survive a short backoff.
        // Leave daily and manual reads enabled. Preserve interrupted write recovery.
        var persistentReadConflict = stage == "read" && link.PendingWriteJson is null
            && issue is PlaylistSyncIssue.RecordingConflict or PlaylistSyncIssue.DuplicateMatch;
        var retryable = failure.Retryable || failure.Code == "sync_in_progress"
            || verifyMutation && exception is PlatformApiException { StatusCode: 401 or 409 }
            || failure.Code == "remote_changed" && !persistentReadConflict;
        var delay = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, link.AttemptCount)));
        if (exception is PlatformApiException { RetryAfter: { } providerDelay } && providerDelay > delay) delay = providerDelay;
        link.NextAttemptAt = retryable && link.AttemptCount < 5
            ? clock.GetUtcNow().Add(delay) : null;
        // A bare 404 may mean lost access. Retain the identity and ask the user; never cascade deletion.
        if (exception is PlatformApiException { StatusCode: 404 })
        {
            link.ArtworkUrl = null;
            link.State = "missing";
            link.LastError = PlaylistSyncIssue.MissingPlaylistMessage;
            link.NextAttemptAt = null;
        }
        if (link.State == "active")
        {
            link.LastSyncIssueCode = issue;
            link.LastError = uncertain ? PlaylistSyncIssue.UnverifiedChangeMessage
                : PlaylistSyncIssue.FailureMessage(link.LastSyncIssueCode, failure.Code, failure.Message);
        }
        LogFailure(failure.Code, exception is PlatformApiException or HttpRequestException or OperationCanceledException
            ? null : exception);

        void LogFailure(string reason, Exception? unexpectedException = null) => logger.LogWarning(unexpectedException,
            "Playlist sync failed at {Stage} on {Platform} for mapping {MappingId}. Reason {Reason}, attempt {AttemptCount}, retry at {NextAttemptAt}",
            stage, link.Service, link.Id, diagnosticReason ?? reason, link.AttemptCount, link.NextAttemptAt);
    }

    private static bool IsSpotifyQuotaExceeded(PlatformApiException exception)
        => exception.Code == "spotify_quota_exceeded"
            || exception.InnerException is PlatformApiException { Code: "spotify_quota_exceeded" };

    private void ScheduleSpotifyCatalogContinuation(ServicePlaylistMapping link)
    {
        link.LastSyncStatus = "pending";
        link.LastError = null;
        link.LastSyncIssueCode = null;
        link.NextAttemptAt = clock.GetUtcNow() + Spotify.SpotifyPlaylistCatalogRefresh.ContinuationDelay;
        link.AttemptCount = 0;
    }
}
