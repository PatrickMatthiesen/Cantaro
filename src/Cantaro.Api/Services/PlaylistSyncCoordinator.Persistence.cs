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
                                .ExecuteUpdateAsync(setters => setters.SetProperty(link => link.LastSyncStatus, "pending"),
                                    CancellationToken.None);
                            foreach (var link in db.ServicePlaylistMappings.Local.Where(link => link.PlaylistId == playlistId
                                         && link.LastSyncStatus == "running"))
                                link.LastSyncStatus = "pending";
                        }
                        else
                        {
                            var running = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId
                                && link.LastSyncStatus == "running").ToListAsync(CancellationToken.None);
                            foreach (var link in running) link.LastSyncStatus = "pending";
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

    private async Task<List<PlaylistSyncItem>> ReadItemsAsync(Guid playlistId, CancellationToken ct,
        string? mergingService = null)
    {
        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == playlistId).OrderBy(item => item.Position).ToListAsync(ct);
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
        return await NormalizeIdentitiesAsync(entries.Select(entry => PlaylistSyncItem.From(entry) with
        {
            LocalEntryId = entry.Id,
            PreserveLocalEntry = entry.TrackObservationId is { } source && guarded.Contains(source)
        }), ct);
    }

    private Task<List<PlaylistSyncItem>> BindDestinationChoicesAsync(ServicePlaylistMapping link,
        PlatformAccountContext account, List<PlaylistSyncItem> incoming, CancellationToken ct,
        HashSet<Guid>? confirmedEntries = null, IReadOnlyList<PlaylistSyncItem>? acknowledged = null,
        PlaylistRemoteSnapshot? spotifyAliasRead = null, PlaylistRemoteSnapshot? youtubeRead = null)
        => PlaylistDestinationReadBindings.BindAsync(db, link, account, incoming, ct, confirmedEntries, acknowledged,
            spotifyAliasRead: spotifyAliasRead, youtubeRead: youtubeRead);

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
        var ids = items.Where(item => item.ObservationId.HasValue).Select(item => item.ObservationId!.Value).Distinct().ToList();
        if (ids.Count == 0) return items;
        var observations = await db.TrackObservations.AsNoTracking().Where(item => ids.Contains(item.Id))
            .Select(item => new { item.Id, item.SourceType, item.ExternalId }).ToDictionaryAsync(item => item.Id, ct);
        return items.Select(item => item.DestinationBinding is null && item.ReadScope is null
            && item.ObservationId is { } id && observations.TryGetValue(id, out var observation)
            ? item with { ExternalId = observation.ExternalId, Service = observation.SourceType }
            : item).ToList();
    }

    private async Task SaveItemsAsync(Playlist playlist, IReadOnlyList<PlaylistSyncItem> target, CancellationToken ct,
        IReadOnlySet<Guid>? confirmedEntries = null)
    {
        var normalized = PlaylistSyncMerge.Normalize(target, playlist.AllowDuplicateTracks);
        var entries = await db.PlaylistEntries.Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == playlist.Id).OrderBy(item => item.Position).ToListAsync(ct);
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
        var changed = available.Length > 0 || retained.Any(entry => entry is null);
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
            changed |= entry.Position != index || entry.TrackId != item.TrackId
                || entry.TrackObservationId != item.ObservationId;
        }
        if (!changed) return;

        db.PlaylistEntries.RemoveRange(available);
        // PostgreSQL checks the unique (PlaylistId, Position) index for each row update.
        // Move survivors above both the old and final ranges before assigning final positions.
        if (positionsChanged)
        {
            var temporaryPosition = checked(Math.Max(entries.Count == 0 ? -1 : entries.Max(entry => entry.Position), normalized.Count - 1) + 1);
            foreach (var entry in retained)
                if (entry is not null) entry.Position = checked(temporaryPosition++);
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
    }

    private void RecordFailure(ServicePlaylistMapping link, Exception exception)
    {
        if (exception is Spotify.SpotifyCatalogContinuationRequired continuation && continuation.MappingId == link.Id)
        {
            ScheduleSpotifyCatalogContinuation(link);
            return;
        }
        if (exception is PlatformReconnectRequiredException)
        {
            link.LastSyncStatus = "reconnect_required";
            link.LastError = exception.Message;
            link.NextAttemptAt ??= clock.GetUtcNow();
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
            logger.LogWarning(exception, "Playlist link {MappingId} was deferred after a provider 429 response", link.Id);
            return;
        }
        var failure = MusicSyncFailureClassifier.Classify(exception);
        link.LastSyncStatus = "error";
        link.LastError = failure.Message;
        link.AttemptCount++;
        var retryable = failure.Retryable || failure.Code is "remote_changed" or "sync_in_progress";
        var delay = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, link.AttemptCount)));
        if (exception is PlatformApiException { RetryAfter: { } providerDelay } && providerDelay > delay) delay = providerDelay;
        link.NextAttemptAt = retryable && link.AttemptCount < 5
            ? clock.GetUtcNow().Add(delay) : null;
        // A bare 404 may mean lost access. Retain the identity and ask the user; never cascade deletion.
        if (exception is PlatformApiException { StatusCode: 404 })
        {
            link.ArtworkUrl = null;
            link.State = "missing";
            link.LastError = "The linked playlist is missing or inaccessible. Check the platform before removing this link.";
            link.NextAttemptAt = null;
        }
        logger.LogWarning(exception, "Playlist link {MappingId} could not sync", link.Id);
    }

    private static bool IsSpotifyQuotaExceeded(PlatformApiException exception)
        => exception.Code == "spotify_quota_exceeded"
            || exception.InnerException is PlatformApiException { Code: "spotify_quota_exceeded" };

    private void ScheduleSpotifyCatalogContinuation(ServicePlaylistMapping link)
    {
        link.LastSyncStatus = "pending";
        link.LastError = null;
        link.NextAttemptAt = clock.GetUtcNow() + Spotify.SpotifyPlaylistCatalogRefresh.ContinuationDelay;
        link.AttemptCount = 0;
    }
}
