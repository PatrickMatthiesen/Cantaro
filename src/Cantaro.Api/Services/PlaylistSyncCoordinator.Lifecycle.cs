using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    internal Task WithLifecycleLeaseAsync(int userId, Guid playlistId,
        Func<Playlist, CancellationToken, Task> operation, CancellationToken ct)
        => WithLeaseAsync(userId, playlistId, operation, ct);

    internal async Task<T> WithLifecycleLeaseAsync<T>(int userId, Guid playlistId,
        Func<Playlist, CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        T result = default!;
        await WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            result = await operation(playlist, token);
        }, ct);
        return result;
    }

    internal async Task RequestLinkSyncAsync(int userId, Guid playlistId, string? service, CancellationToken ct)
    {
        await WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            var links = await db.ServicePlaylistMappings.Where(link =>
                link.PlaylistId == playlistId && link.State == "active"
                && (service == null || link.Service == service)).ToListAsync(token);
            if (links.Count == 0)
                throw new PlatformApiException("link_not_found", "Attach or create a platform playlist first.", 404);

            if (service is not null)
            {
                RequireNoLinkBackoff(links);
                if (playlist.ManualSyncRequestedAt is not null && !await HasManualAttemptsAsync(playlistId, token))
                    playlist.ManualSyncRequestedAt = null;
                await QueueAsync(userId, playlistId, service, token);
                return;
            }

            var now = clock.GetUtcNow();
            playlist.ManualSyncRequestedAt = now;
            foreach (var link in links)
            {
                link.AutomaticAttempt = false;
                if (link.NextAttemptAt > now && (IsProviderCooldown(link.LastSyncStatus)
                    || link.LastSyncStatus is "error" or "reconnect_required")) continue;

                link.NextAttemptAt = now;
                link.AttemptCount = 0;
                if (link.LastSyncStatus is "order_conflict" or "reconnect_required") continue;
                link.LastSyncStatus = "pending";
                link.LastError = null;
                link.LastSyncIssueCode = null;
            }
            await db.SaveChangesAsync(token);
        }, ct);
        wakeup?.Signal();
    }

    internal async Task RecheckMissingLinkAsync(int userId, Guid playlistId, Guid mappingId, CancellationToken ct)
    {
        await WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            var link = await db.ServicePlaylistMappings.SingleOrDefaultAsync(item => item.Id == mappingId
                && item.PlaylistId == playlistId && item.UserId == userId, token);
            if (link is not { State: "missing", InitialMode: null } || string.IsNullOrWhiteSpace(link.ExternalAccountId)
                || string.IsNullOrWhiteSpace(link.ServicePlaylistId) || link.ServicePlaylistId.StartsWith("pending:", StringComparison.Ordinal))
                throw new PlatformApiException("link_not_found", "Refresh the playlist to check its current links.", 409);

            RequireNoLinkBackoff([link]);
            var account = await RequireAccountAsync(playlist, link, token, bind: false);
            var pinned = await PlaylistReadAccount.CaptureAsync(db, account, link.Service, token);
            try
            {
                // Verify only the saved ID. A same-name playlist cannot restore this link.
                if (link.SyncMode == "import_only")
                {
                    var provider = Provider(link.Service);
                    var remote = provider is IPlaylistSnapshotSource source
                        ? (await source.CaptureAsync(account, link.ServicePlaylistId, token)).Membership
                        : await provider.ReadAsync(account, link.ServicePlaylistId, token);
                    if (remote.Id != link.ServicePlaylistId || !remote.IsComplete)
                        throw PlaylistWritePreflight.RemoteChanged();
                }
                else await Writer(link.Service).ValidateDestinationAsync(account, link.ServicePlaylistId, token);
            }
            catch (PlatformApiException ex) when (ex.StatusCode == 404)
            {
                throw new PlatformApiException("playlist_unavailable",
                    "Cantaro still can't open this playlist. Check that the connected account can open it before trying again.", 409);
            }
            catch (PlatformApiException ex) when (ex.StatusCode == 429)
            {
                RecordFailure(link, ex);
                await db.SaveChangesAsync(token);
                throw;
            }

            // The check grants no write permission. Keep the existing receipts, choices
            // and interrupted writes for the normal read and merge under the next lease.
            await PersistAtomicallyAsync(async () =>
            {
                await pinned.ValidateAsync(db, token, lockUntilCommit: true);
                link.State = "active";
                link.AutomaticAttempt = false;
                link.NextAttemptAt = clock.GetUtcNow();
                link.AttemptCount = 0;
                link.LastSyncStatus = "pending";
                link.LastError = null;
                link.LastSyncIssueCode = null;
                await db.SaveChangesAsync(token);
            }, token);
        }, ct);
        wakeup?.Signal();
    }

    private Task<bool> HasManualAttemptsAsync(Guid playlistId, CancellationToken ct)
        => db.ServicePlaylistMappings.AnyAsync(link => link.PlaylistId == playlistId && link.State == "active"
            && !link.AutomaticAttempt && link.NextAttemptAt != null, ct);

    internal async Task<IReadOnlyDictionary<Guid, PlaylistRemoteSnapshot>> ReadLinkedPlaylistsUnderLeaseAsync(
        Playlist playlist, CancellationToken ct)
    {
        var links = await db.ServicePlaylistMappings.AsNoTracking()
            .Where(link => link.PlaylistId == playlist.Id && link.State == "active").ToListAsync(ct);
        RequireNoLinkBackoff(links);
        var reads = await RunCoreAsync(playlist, null, readOnly: true, ct);
        if (reads.Any(read => read.AmbiguousWrite))
            throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);
        return reads.ToDictionary(read => read.Link.Id, read => read.Snapshot);
    }

    internal void RequireNoLinkBackoff(IEnumerable<ServicePlaylistMapping> links)
    {
        var now = clock.GetUtcNow();
        var deferredUntil = links.Where(link => IsProviderCooldown(link.LastSyncStatus) || link.LastSyncStatus == "error")
            .Select(link => link.NextAttemptAt).Max();
        if (deferredUntil is { } retryAt && retryAt > now)
            throw new PlatformApiException("playlist_sync_backoff",
                "Playlist sync is waiting to retry after a provider failure.", 429, retryAt - now);
    }

    internal void RecordInitializationFailure(ServicePlaylistMapping link, Exception exception)
    {
        if (exception is PlatformReconnectRequiredException or PlatformApiException { StatusCode: 429 })
        {
            RecordFailure(link, exception);
            return;
        }
        RequireInitializationReview(link);
    }

    private static void RequireInitializationReview(ServicePlaylistMapping link)
    {
        link.LastSyncStatus = "initialization_pending";
        link.LastError = "Review the current playlist contents before retrying initialization.";
        link.NextAttemptAt = null;
    }

    internal Task RunScheduledLinkAsync(int userId, Guid playlistId, Guid mappingId,
        bool automaticEnabled, CancellationToken ct)
        => WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            var link = await PlaylistSyncScheduler.AvailableLinks(db.ServicePlaylistMappings)
                .SingleOrDefaultAsync(item => item.Id == mappingId && item.PlaylistId == playlistId, token);
            if (link is null || link.NextAttemptAt > clock.GetUtcNow()) return;

            if (link is { State: "paused", InitialMode: not null } && link.LastSyncStatus != "initialization_pending")
            {
                // No persisted approval identifies the snapshots after a delayed retry.
                RequireInitializationReview(link);
                await db.SaveChangesAsync(token);
                return;
            }
            if (link.NextAttemptAt is null) return;
            if (link.AutomaticAttempt && (!automaticEnabled || !playlist.SyncEnabled)) return;
            if (link.State == "active" && await RunScheduledManualPlaylistUnderLeaseAsync(playlist, token, ct))
                return;
            if (link.State == "active" && link.AutomaticAttempt && automaticEnabled
                && await IsScheduledPlaylistDueAsync(playlist, token))
            {
                await RunScheduledPlaylistUnderLeaseAsync(playlist, token, ct);
                return;
            }
            try
            {
                if (link.State == "active")
                    await RunCoreAsync(playlist, link.Service, readOnly: false, token, automatic: link.AutomaticAttempt);
                else if (automaticEnabled && playlist.SyncEnabled && IsUnwrittenCreation(link) && link.AttemptCount < 5)
                    await RetryCreationUnderLeaseAsync(playlist, link, token);
                else
                    return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                db.ChangeTracker.Clear();
                var failed = await db.ServicePlaylistMappings.FindAsync([mappingId], ct);
                if (failed is null)
                {
                    logger.LogWarning(ex, "Playlist link {MappingId} was removed while processing a retry", mappingId);
                    return;
                }
                if (ex is not PlatformReconnectRequiredException || failed.LastSyncStatus != "reconnect_required")
                    RecordFailure(failed, ex);
                link = failed;
            }
            // A provider can report failed authorization before the account state changes.
            DeferReconnectRetry(link, clock.GetUtcNow());
            await db.SaveChangesAsync(ct);
        }, ct);

    private async Task RetryCreationUnderLeaseAsync(Playlist playlist, ServicePlaylistMapping marker, CancellationToken ct)
    {
        var reads = new List<LinkRead>();
        await CreateMissingLinksAsync(playlist, reads, ct, marker.Service,
            expectedAccount: new(playlist.UserId, marker.ConnectedServiceAccountId, marker.ExternalAccountId), automatic: true);
        if (db.Entry(marker).State != EntityState.Detached)
        {
            // An existing copy with the same name can block creation until review.
            marker.NextAttemptAt = clock.GetUtcNow().AddDays(1);
        }
        foreach (var read in reads)
        {
            read.Link.LastSyncStatus = "pending";
            read.Link.NextAttemptAt = clock.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
    }

    internal Task RunScheduledPlaylistAsync(int userId, Guid playlistId, CancellationToken ct)
        => WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            if (await RunScheduledManualPlaylistUnderLeaseAsync(playlist, token, ct)) return;
            if (await IsScheduledPlaylistDueAsync(playlist, token))
                await RunScheduledPlaylistUnderLeaseAsync(playlist, token, ct);
        }, ct);

    private async Task<bool> RunScheduledManualPlaylistUnderLeaseAsync(Playlist playlist, CancellationToken token,
        CancellationToken ct)
    {
        if (playlist.ManualSyncRequestedAt is null) return false;
        var now = clock.GetUtcNow();
        var dueIds = await PlaylistSyncScheduler.AvailableLinks(db.ServicePlaylistMappings.AsNoTracking())
            .Where(link => link.PlaylistId == playlist.Id && link.State == "active" && !link.AutomaticAttempt
                && link.NextAttemptAt != null && link.NextAttemptAt <= now)
            .Select(link => link.Id).ToArrayAsync(token);
        if (dueIds.Length == 0) return false;

        try
        {
            await RunCoreAsync(playlist, null, readOnly: false, token, createMissingLinks: false, requestedLinks: dueIds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Manual sync failed for playlist {PlaylistId}", playlist.Id);
            db.ChangeTracker.Clear();
            playlist = await RequirePlaylistAsync(playlist.UserId, playlist.Id, ct);
            var failed = await db.ServicePlaylistMappings.Where(link => dueIds.Contains(link.Id)
                && link.State == "active" && link.NextAttemptAt != null && link.NextAttemptAt <= now).ToListAsync(ct);
            foreach (var link in failed)
                if (ex is not PlatformReconnectRequiredException || link.LastSyncStatus != "reconnect_required")
                    RecordFailure(link, ex);
        }

        var finishedAt = clock.GetUtcNow();
        var reconnecting = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlist.Id
            && link.State == "active" && !link.AutomaticAttempt && link.LastSyncStatus == "reconnect_required"
            && link.NextAttemptAt != null && link.NextAttemptAt <= finishedAt).ToListAsync(ct);
        foreach (var link in reconnecting) DeferReconnectRetry(link, finishedAt);
        if (!playlist.SyncEnabled) playlist.NextSyncAt = null;
        await db.SaveChangesAsync(ct);
        // A restart or reconnect can resume the same request using its remaining link attempts.
        if (!await HasManualAttemptsAsync(playlist.Id, ct))
        {
            playlist.ManualSyncRequestedAt = null;
            await db.SaveChangesAsync(ct);
        }
        return true;
    }

    private static void DeferReconnectRetry(ServicePlaylistMapping link, DateTimeOffset now)
    {
        if (link.LastSyncStatus == "reconnect_required" && link.NextAttemptAt <= now)
            link.NextAttemptAt = now.AddMinutes(1);
    }

    private Task<bool> IsScheduledPlaylistDueAsync(Playlist playlist, CancellationToken ct)
        => PlaylistSyncScheduler.DueAutomaticPlaylists(db.Playlists.AsNoTracking().Where(item => item.Id == playlist.Id),
            PlaylistSyncScheduler.AvailableLinks(db.ServicePlaylistMappings.AsNoTracking()), clock.GetUtcNow()).AnyAsync(ct);

    private async Task RunScheduledPlaylistUnderLeaseAsync(Playlist playlist, CancellationToken token, CancellationToken ct)
    {
        try
        {
            await RunCoreAsync(playlist, null, readOnly: false, token, automatic: true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Daily sync failed for playlist {PlaylistId}", playlist.Id);
            db.ChangeTracker.Clear();
            var failed = await RequirePlaylistAsync(playlist.UserId, playlist.Id, ct);
            var failure = MusicSyncFailureClassifier.Classify(ex);
            var delay = failure.Retryable ? TimeSpan.FromMinutes(2) : TimeSpan.FromDays(1);
            if (ex is PlatformApiException { RetryAfter: { } retryAfter } && retryAfter > delay)
                delay = retryAfter;
            var next = clock.GetUtcNow().Add(delay);
            if (failed.NextSyncAt is null || failed.NextSyncAt < next) failed.NextSyncAt = next;
            await db.SaveChangesAsync(ct);
        }
    }
}
