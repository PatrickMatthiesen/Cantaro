using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    internal static readonly string?[] LinkRetryStatuses =
        ["error", "rate_limited", "quota_limited", "reconnect_required"];

    internal static IQueryable<Guid> FullRetryPlaylistIds(IQueryable<ServicePlaylistMapping> links)
        // A failed full read schedules the playlist at the latest selected link retry.
        => links.Where(link => link.State == "active" && link.NextAttemptAt != null
                && link.NextAttemptAt == link.Playlist!.NextSyncAt && LinkRetryStatuses.Contains(link.LastSyncStatus))
            .Select(link => link.PlaylistId);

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

    internal Task RequestLinkSyncAsync(int userId, Guid playlistId, string? service, CancellationToken ct)
        => WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            var links = await db.ServicePlaylistMappings.AsNoTracking().Where(link =>
                link.PlaylistId == playlistId && link.State == "active"
                && (service == null || link.Service == service)).ToListAsync(token);
            if (links.Count == 0)
                throw new PlatformApiException("link_not_found", "Attach or create a platform playlist first.", 404);
            RequireNoLinkBackoff(links);

            if (service is not null)
                await QueueAsync(userId, playlistId, service, token);
            else
            {
                await RunCoreAsync(playlist, null, readOnly: false, token, createMissingLinks: false);
                if (!playlist.SyncEnabled && playlist.NextSyncAt is not null)
                {
                    playlist.NextSyncAt = null;
                    await db.SaveChangesAsync(token);
                }
            }
        }, ct);

    internal async Task<IReadOnlyDictionary<Guid, PlaylistRemoteSnapshot>> ReadLinkedPlaylistsUnderLeaseAsync(
        Playlist playlist, CancellationToken ct)
    {
        var links = await db.ServicePlaylistMappings.AsNoTracking()
            .Where(link => link.PlaylistId == playlist.Id && link.State == "active").ToListAsync(ct);
        RequireNoLinkBackoff(links);
        var reads = await RunCoreAsync(playlist, null, readOnly: true, ct);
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
            var link = await db.ServicePlaylistMappings.SingleOrDefaultAsync(item =>
                item.Id == mappingId && item.PlaylistId == playlistId
                && item.ConnectedServiceAccount!.ConnectionState == "connected"
                && item.ConnectedServiceAccount.ExternalAccountId == item.ExternalAccountId, token);
            if (link is null || link.NextAttemptAt > clock.GetUtcNow()) return;

            if (link is { State: "paused", InitialMode: not null } && link.LastSyncStatus != "initialization_pending")
            {
                // No persisted approval identifies the snapshots after a delayed retry.
                RequireInitializationReview(link);
                await db.SaveChangesAsync(token);
                return;
            }
            if (link.NextAttemptAt is null) return;
            if (link.State == "active" && automaticEnabled && await IsScheduledPlaylistDueAsync(playlist, token))
            {
                await RunScheduledPlaylistUnderLeaseAsync(playlist, token, ct);
                return;
            }
            if (link.State == "active" && automaticEnabled && playlist.SyncEnabled
                && LinkRetryStatuses.Contains(link.LastSyncStatus)
                && await FullRetryPlaylistIds(db.ServicePlaylistMappings).ContainsAsync(playlistId, token))
                return;

            try
            {
                if (link.State == "active")
                    await RunCoreAsync(playlist, link.Service, readOnly: false, token);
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
            if (link.LastSyncStatus == "reconnect_required" && link.NextAttemptAt <= clock.GetUtcNow())
                link.NextAttemptAt = clock.GetUtcNow().AddMinutes(1);
            await db.SaveChangesAsync(ct);
        }, ct);

    private async Task RetryCreationUnderLeaseAsync(Playlist playlist, ServicePlaylistMapping marker, CancellationToken ct)
    {
        var reads = new List<LinkRead>();
        await CreateMissingLinksAsync(playlist, reads, ct, marker.Service,
            expectedAccount: new(playlist.UserId, marker.ConnectedServiceAccountId, marker.ExternalAccountId));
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
            if (await IsScheduledPlaylistDueAsync(playlist, token))
                await RunScheduledPlaylistUnderLeaseAsync(playlist, token, ct);
        }, ct);

    private async Task<bool> IsScheduledPlaylistDueAsync(Playlist playlist, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return playlist.SyncEnabled && playlist.NextSyncAt <= now
            && !await db.ServicePlaylistMappings.AsNoTracking().AnyAsync(link => link.PlaylistId == playlist.Id
                && link.State == "active" && (link.NextAttemptAt > now
                    || link.ConnectedServiceAccount!.ConnectionState == "reconnect_required"), ct);
    }

    private async Task RunScheduledPlaylistUnderLeaseAsync(Playlist playlist, CancellationToken token, CancellationToken ct)
    {
        try
        {
            await RunCoreAsync(playlist, null, readOnly: false, token);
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
