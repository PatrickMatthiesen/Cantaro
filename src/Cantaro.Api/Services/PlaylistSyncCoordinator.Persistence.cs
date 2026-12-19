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

    private async Task<List<PlaylistSyncItem>> ReadItemsAsync(Guid playlistId, CancellationToken ct)
    {
        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == playlistId).OrderBy(item => item.Position).ToListAsync(ct);
        return await NormalizeIdentitiesAsync(entries.Select(entry => PlaylistSyncItem.From(entry) with { LocalEntryId = entry.Id }), ct);
    }

    private Task<List<PlaylistSyncItem>> BindDestinationChoicesAsync(ServicePlaylistMapping link,
        PlatformAccountContext account, List<PlaylistSyncItem> incoming, CancellationToken ct,
        HashSet<Guid>? confirmedEntries = null, IReadOnlyList<PlaylistSyncItem>? acknowledged = null,
        PlaylistRemoteSnapshot? spotifyAliasRead = null, PlaylistRemoteSnapshot? youtubeRead = null)
        => PlaylistDestinationReadBindings.BindAsync(db, link, account, incoming, ct, confirmedEntries, acknowledged,
            spotifyAliasRead: spotifyAliasRead, youtubeRead: youtubeRead);

    private async Task<List<PlaylistSyncItem>> ConfirmYouTubeOccurrencesAsync(ServicePlaylistMapping link,
        IReadOnlyList<PlaylistSyncItem> previous, List<PlaylistSyncItem> exactUnavailable, List<PlaylistSyncItem> incoming,
        HashSet<Guid> confirmedEntries, CancellationToken ct)
    {
        var byBinding = previous.ToLookup(item => item.DestinationBinding?.EntryId);
        var opaqueIdentities = exactUnavailable.Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
        var priorReceipts = previous.ToHashSet();
        var candidates = exactUnavailable.Concat(incoming.Where(item => item.RemoteItemId is not null
                && opaqueIdentities.Contains(item.Identity) && priorReceipts.Contains(item)))
            .Where(item => item.DestinationBinding is { } binding
            && byBinding[binding.EntryId].Count() == 1).ToList();
        if (candidates.Count == 0) return [];

        var ids = candidates.Select(item => item.DestinationBinding!.EntryId).ToArray();
        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == link.PlaylistId && item.OwnerUserId == link.UserId && ids.Contains(item.Id))
            .ToDictionaryAsync(item => item.Id, ct);
        var confirmed = new List<PlaylistSyncItem>();
        foreach (var item in candidates)
        {
            var binding = item.DestinationBinding!;
            if (!entries.TryGetValue(binding.EntryId, out var entry) || entry.TrackId != item.TrackId
                || entry.TrackObservationId != item.ObservationId || binding != PlaylistDestinationBinding.From(link, entry))
                continue;
            if (item.TrackId is null && (item.ObservationId is null
                || entry.TrackObservation is not { TrackId: null, SourceType: "youtube", MatchStatus: TrackMatchingStatuses.Pending } source
                || source.OwnerUserId != link.UserId || source.ExternalId != item.ExternalId))
                continue;
            confirmedEntries.Add(entry.Id);
            confirmed.Add(item);
        }
        return confirmed;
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
