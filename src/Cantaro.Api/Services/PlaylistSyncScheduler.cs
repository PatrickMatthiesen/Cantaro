using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>Uses persisted due times for playlist sync and bounded per-link retries.</summary>
public sealed class PlaylistSyncScheduler(IServiceScopeFactory scopes, IConfiguration configuration,
    TimeProvider clock, ILogger<PlaylistSyncScheduler> logger, PlaylistSyncWakeup? wakeup = null) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    // Link retry times are enforced independently when reading a scheduled playlist.
    internal static void ScheduleAfterChange(Playlist playlist, DateTimeOffset now, DateTimeOffset? notBefore = null)
    {
        if (!playlist.SyncEnabled) return;
        var due = now.AddSeconds(30);
        if (notBefore > due) due = notBefore.Value;
        if (playlist.NextSyncAt is null || playlist.NextSyncAt > due)
            playlist.NextSyncAt = due;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
        => Task.WhenAll(RunWorkerAsync(stoppingToken), RunWorkerAsync(stoppingToken));

    private async Task RunWorkerAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = PollInterval;
            // Capture before querying so a request saved during the query cannot lose its wakeup.
            var signal = wakeup?.Capture();
            try
            {
                var (processed, nextAttemptAt) = await ProcessOrFindNextAsync(stoppingToken);
                if (processed) continue;
                if (nextAttemptAt is { } due)
                {
                    var remaining = due - clock.GetUtcNow();
                    if (remaining <= TimeSpan.Zero) continue;
                    if (remaining < delay) delay = remaining;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Playlist scheduling could not complete a run");
                signal = null;
            }

            try
            {
                if (signal is null) await Task.Delay(delay, clock, stoppingToken);
                else await signal.WaitAsync(delay, clock, stoppingToken);
            }
            catch (TimeoutException) { }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task<bool> ProcessNextAsync(CancellationToken ct)
        => (await ProcessOrFindNextAsync(ct)).Processed;

    internal async Task<(bool Processed, DateTimeOffset? NextAttemptAt)> ProcessOrFindNextAsync(CancellationToken ct)
    {
        if (!configuration.GetValue("MusicPlaylistSync:Enabled", true)) return (false, null);
        var automaticEnabled = configuration.GetValue("MusicPlaylistSync:AutomaticEnabled", true);
        var contended = new List<Guid>();
        while (true)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow();
            var nextPoll = now + PollInterval;
            var playlists = db.Playlists.AsNoTracking().Where(playlist =>
                (playlist.SyncLeaseExpiresAt == null || playlist.SyncLeaseExpiresAt <= now)
                && !contended.Contains(playlist.Id));
            var playlistIds = playlists.Select(playlist => playlist.Id);
            var availableLinks = AvailableLinks(db.ServicePlaylistMappings.AsNoTracking());
            // Look ahead in the existing query so a short retry can wake the worker
            // on time. Only work already due gets manual priority.
            var nextLink = await availableLinks.Where(link => playlistIds.Contains(link.PlaylistId)
                && ((link.State == "active" && link.NextAttemptAt != null && link.NextAttemptAt <= nextPoll
                        && (!link.AutomaticAttempt || automaticEnabled && link.Playlist!.SyncEnabled))
                    || (link.State == "paused" && link.InitialMode != null
                        && link.LastSyncStatus != "initialization_pending"
                        && (link.NextAttemptAt == null || link.NextAttemptAt <= nextPoll))
                    || (automaticEnabled && link.Playlist!.SyncEnabled && link.State == "creation_failed"
                        && link.AttemptCount < 5 && link.ServicePlaylistId.StartsWith("pending:")
                        && link.BaselineJson == null && link.PendingWriteJson == null && link.MatchingProgressJson == null
                        && link.NextAttemptAt != null && link.NextAttemptAt <= nextPoll)))
                .OrderBy(link => link.NextAttemptAt != null && link.NextAttemptAt > now)
                .ThenByDescending(link => link.NextAttemptAt <= now && link.State == "active" && !link.AutomaticAttempt)
                .ThenBy(link => link.NextAttemptAt).ThenBy(link => link.Id)
                .Select(link => new { link.Id, link.UserId, link.PlaylistId, link.NextAttemptAt })
                .FirstOrDefaultAsync(ct);
            Guid playlistId = default;
            try
            {
                if (nextLink is not null && (nextLink.NextAttemptAt is null || nextLink.NextAttemptAt <= now))
                {
                    playlistId = nextLink.PlaylistId;
                    await scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>()
                        .RunScheduledLinkAsync(nextLink.UserId, playlistId, nextLink.Id, automaticEnabled, ct);
                    return (true, null);
                }

                if (!automaticEnabled) return (false, nextLink?.NextAttemptAt);
                var playlist = await DueAutomaticPlaylists(playlists, availableLinks, now)
                    .OrderBy(item => item.NextSyncAt).ThenBy(item => item.Id)
                    .Select(item => new { item.Id, item.UserId }).FirstOrDefaultAsync(ct);
                if (playlist is null) return (false, nextLink?.NextAttemptAt);
                playlistId = playlist.Id;
                await scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>()
                    .RunScheduledPlaylistAsync(playlist.UserId, playlistId, ct);
                return (true, null);
            }
            catch (PlatformApiException ex) when (ex.Code is "sync_in_progress" or "playlist_not_found")
            {
                // A competing worker or API request can claim the lease after selection.
                contended.Add(playlistId);
            }
        }
    }

    internal static IQueryable<ServicePlaylistMapping> AvailableLinks(IQueryable<ServicePlaylistMapping> links)
        => links.Where(link => link.ConnectedServiceAccount!.ConnectionState == "connected"
            && (link.ConnectedServiceAccount.ExternalAccountId == link.ExternalAccountId
                || link.State == "active" && link.ExternalAccountId == ""));

    internal static IQueryable<Playlist> DueAutomaticPlaylists(IQueryable<Playlist> playlists,
        IQueryable<ServicePlaylistMapping> availableLinks, DateTimeOffset now)
        => playlists.Where(playlist => playlist.SyncEnabled && playlist.NextSyncAt != null && playlist.NextSyncAt <= now
            // Let the next short matching batch run first. Otherwise a ready
            // peer can consume the whole playlist's deadline on its own.
            && !availableLinks.Any(link => link.PlaylistId == playlist.Id && link.State == "active"
                && link.LastSyncStatus == "pending" && link.NextAttemptAt > now && link.NextAttemptAt <= now + PollInterval)
            && (!playlist.ServiceMappings.Any(link => link.State == "active")
                || availableLinks.Any(link => link.PlaylistId == playlist.Id && link.State == "active"
                    && (link.NextAttemptAt == null || link.NextAttemptAt <= now))));
}
