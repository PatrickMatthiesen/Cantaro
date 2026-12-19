using Cantaro.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>Uses persisted due times for daily runs and bounded per-link retries.</summary>
public sealed class PlaylistSyncScheduler(IServiceScopeFactory scopes, IConfiguration configuration,
    TimeProvider clock, ILogger<PlaylistSyncScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessNextAsync(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Playlist scheduling could not complete a run"); }
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
    }

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        if (!configuration.GetValue("MusicPlaylistSync:Enabled", true)) return false;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var coordinator = scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>();
        var now = clock.GetUtcNow();
        var automaticEnabled = configuration.GetValue("MusicPlaylistSync:AutomaticEnabled", true);
        var fullRetryPlaylistIds = PlaylistSyncCoordinator.FullRetryPlaylistIds(db.ServicePlaylistMappings);
        var dueLink = await db.ServicePlaylistMappings.AsNoTracking().Where(link =>
            ((link.State == "active" && link.NextAttemptAt != null && link.NextAttemptAt <= now
                    && (!automaticEnabled || !link.Playlist!.SyncEnabled
                        || !PlaylistSyncCoordinator.LinkRetryStatuses.Contains(link.LastSyncStatus)
                        || !fullRetryPlaylistIds.Contains(link.PlaylistId)))
                || (link.State == "paused" && link.InitialMode != null
                    && link.LastSyncStatus != "initialization_pending"
                    && (link.NextAttemptAt == null || link.NextAttemptAt <= now))
                || (automaticEnabled && link.Playlist!.SyncEnabled && link.State == "creation_failed"
                    && link.AttemptCount < 5 && link.ServicePlaylistId.StartsWith("pending:")
                    && link.BaselineJson == null && link.PendingWriteJson == null && link.MatchingProgressJson == null
                    && link.NextAttemptAt != null && link.NextAttemptAt <= now))
            && (link.Playlist!.SyncLeaseExpiresAt == null || link.Playlist.SyncLeaseExpiresAt <= now)
            && link.ConnectedServiceAccount!.ConnectionState == "connected"
            && link.ConnectedServiceAccount.ExternalAccountId == link.ExternalAccountId)
            .OrderBy(link => link.NextAttemptAt)
            .Select(link => new { link.Id, link.UserId, link.PlaylistId }).FirstOrDefaultAsync(ct);
        if (dueLink is not null)
        {
            try
            {
                await coordinator.RunScheduledLinkAsync(dueLink.UserId, dueLink.PlaylistId, dueLink.Id, automaticEnabled, ct);
                return true;
            }
            catch (PlatformApiException ex) when (ex.Code == "sync_in_progress") { return false; }
        }
        if (!automaticEnabled) return false;
        var playlist = await db.Playlists.AsNoTracking().Where(item => item.SyncEnabled && item.NextSyncAt != null
            && item.NextSyncAt <= now && (item.SyncLeaseExpiresAt == null || item.SyncLeaseExpiresAt <= now)
            && !item.ServiceMappings.Any(link => link.State == "active" && link.NextAttemptAt > now)
            && !item.ServiceMappings.Any(link => link.State == "active"
                && link.ConnectedServiceAccount!.ConnectionState == "reconnect_required"))
            .OrderBy(item => item.NextSyncAt).Select(item => new { item.Id, item.UserId }).FirstOrDefaultAsync(ct);
        if (playlist is null) return false;
        try
        {
            await coordinator.RunScheduledPlaylistAsync(playlist.UserId, playlist.Id, ct);
            return true;
        }
        catch (PlatformApiException ex) when (ex.Code == "sync_in_progress") { return false; }
    }
}
