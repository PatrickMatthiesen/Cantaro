using System.Text.Json;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cantaro.Api.Services;

public sealed class MusicSyncJobProcessor(
    ApplicationDbContext dbContext,
    IPlatformRegistry platformRegistry,
    MusicSyncThrottleService throttleService,
    ILogger<MusicSyncJobProcessor> logger,
    OutboundPlaylistSyncService outboundSync,
    MusicSyncJobEvents? events = null,
    MusicSyncJobWakeup? wakeup = null)
{
    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly IPlatformRegistry _platformRegistry = platformRegistry;
    private readonly MusicSyncThrottleService _throttleService = throttleService;
    private readonly ILogger<MusicSyncJobProcessor> _logger = logger;

    // The existing playlist JSON also holds the worker checkpoint. API readers use
    // MusicSyncJobPlaylist and ignore the two worker-only properties.
    private sealed record JobPlaylist(
        string Id, string Name, int SongCount, Guid? CantaroPlaylistId = null, string? ExternalAccountId = null,
        Guid? MappingId = null, DateTimeOffset? RetryAt = null);

    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var candidates = _dbContext.MusicSyncJobs.AsNoTracking()
            .Where(item => item.Status == MusicSyncJobStatuses.Queued || item.Status == MusicSyncJobStatuses.Running)
            .Where(item => !_dbContext.ConnectedServiceAccounts.Any(account =>
                account.Id == item.ConnectedServiceAccountId && account.ConnectionState == "reconnect_required"));
        var checkpoints = await candidates
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .Select(item => new
            {
                item.Id, item.UserId, item.Service, item.ConnectedServiceAccountId,
                item.ProcessedPlaylistCount, item.PlaylistsJson,
                CurrentExternalAccountId = _dbContext.ConnectedServiceAccounts
                    .Where(account => account.Id == item.ConnectedServiceAccountId
                        && account.UserId == item.UserId && account.Service == item.Service
                        && account.ConnectionState == "connected")
                    .Select(account => account.ExternalAccountId).FirstOrDefault()
            }).ToListAsync(cancellationToken);

        NpgsqlConnection? claim = null;
        try
        {
            foreach (var checkpoint in checkpoints)
            {
                // Revalidate after taking the claim. Another worker may have changed the checkpoint.
                var next = ReadNextPlaylist(checkpoint.PlaylistsJson, checkpoint.ProcessedPlaylistCount);
                if (next?.RetryAt > DateTimeOffset.UtcNow) continue;
                if (next?.MappingId is { } mappingId && checkpoint.ConnectedServiceAccountId is { } accountId
                    && !string.IsNullOrWhiteSpace(next.ExternalAccountId)
                    && next.ExternalAccountId == checkpoint.CurrentExternalAccountId
                    && await outboundSync.IsJobWaitingForSchedulerAsync(
                        new(checkpoint.UserId, accountId, next.ExternalAccountId), checkpoint.Service, mappingId,
                        next.CantaroPlaylistId, DestinationId(next), IncompatibleMode(next), cancellationToken))
                    continue;

                var id = checkpoint.Id;
                // A dedicated session keeps the claim across EF transactions and provider calls.
                claim ??= await OpenClaimConnectionAsync(cancellationToken);
                if (claim is not null && !await SetClaimAsync(claim, id, acquire: true, cancellationToken))
                    continue;
                try
                {
                    var job = await candidates.SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
                    if (job is null) continue;
                    _dbContext.ChangeTracker.Clear();
                    _dbContext.Attach(job);
                    if (await ProcessAsync(job, cancellationToken)) return true;
                }
                finally
                {
                    if (claim is not null) await SetClaimAsync(claim, id, acquire: false, CancellationToken.None);
                }
            }
            return false;
        }
        finally
        {
            if (claim is not null) await claim.DisposeAsync();
        }
    }

    private static JobPlaylist? ReadNextPlaylist(string json, int index)
    {
        try
        {
            return JsonSerializer.Deserialize<List<JobPlaylist>>(json)?.ElementAtOrDefault(index);
        }
        catch (JsonException)
        {
            // Let the claimed job report the invalid checkpoint as a failure.
            return null;
        }
    }

    private async Task<NpgsqlConnection?> OpenClaimConnectionAsync(CancellationToken cancellationToken)
    {
        if (!_dbContext.Database.IsNpgsql()) return null;
        var source = (NpgsqlConnection)_dbContext.Database.GetDbConnection();
        var settings = new NpgsqlConnectionStringBuilder(source.ConnectionString)
        {
            Multiplexing = false,
            NoResetOnClose = false
        };
        var connection = await source.CloneWithAsync(settings.ConnectionString, cancellationToken);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> SetClaimAsync(
        NpgsqlConnection connection, Guid jobId, bool acquire, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = acquire
            ? "SELECT pg_try_advisory_lock(hashtextextended('cantaro:music-job:' || CAST(@id AS text), 0))"
            : "SELECT pg_advisory_unlock(hashtextextended('cantaro:music-job:' || CAST(@id AS text), 0))";
        command.Parameters.AddWithValue("id", jobId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<bool> ProcessAsync(MusicSyncJob job, CancellationToken cancellationToken)
    {
        var jobId = job.Id;
        try
        {
            var playlists = JsonSerializer.Deserialize<List<JobPlaylist>>(job.PlaylistsJson) ?? [];
            var results = string.IsNullOrWhiteSpace(job.ResultsJson)
                ? []
                : JsonSerializer.Deserialize<List<BatchSyncResult>>(job.ResultsJson) ?? [];
            var platform = _platformRegistry.GetRequired(job.Service);
            if (job.ConnectedServiceAccountId is not { } connectedServiceAccountId)
            {
                throw new InvalidOperationException("Music sync job has no connected account target.");
            }
            var account = new PlatformAccountContext(job.UserId, connectedServiceAccountId);
            var didWork = false;
            var processedBeforePlaylist = playlists.Take(job.ProcessedPlaylistCount).Sum(playlist => playlist.SongCount);
            for (var index = job.ProcessedPlaylistCount; index < playlists.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var playlist = playlists[index];
                if (playlist.RetryAt > DateTimeOffset.UtcNow) return didWork;

                var dispatchAccount = account with { ExpectedExternalAccountId = playlist.ExternalAccountId };
                if (job.Service is "youtube" or "spotify")
                {
                    var expected = playlist.ExternalAccountId;
                    // A current mapping cannot prove which account selected a legacy job.
                    if (string.IsNullOrWhiteSpace(expected))
                        throw new PlatformApiException("sync_account_unverified",
                            "The original account for this queued sync cannot be verified. Start a new sync from the current account.", 409);
                    var current = await _dbContext.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
                        item.Id == connectedServiceAccountId && item.UserId == job.UserId && item.Service == job.Service,
                        cancellationToken);
                    if (current is null || current.ExternalAccountId != expected)
                        throw new PlatformApiException("platform_account_changed",
                            "The connected account changed. Start a new sync from the current account.", 409);
                    if (current.ConnectionState == "disconnected")
                        throw new PlatformApiException("account_not_connected",
                            $"Connect {job.Service} and start a new sync.", 409);
                    ProviderReconnectState.RequireUsable(current);
                    dispatchAccount = account with { ExpectedExternalAccountId = expected };
                }
                ServicePlaylistMapping? link = null;
                if (playlist.MappingId is not null)
                {
                    link = await FindCheckpointLinkAsync(dispatchAccount, job.Service, playlist, cancellationToken);
                    if (link is { AutomaticAttempt: false } && OutboundPlaylistSyncService.IsAwaitingSync(link)) return didWork;
                }

                if (!didWork)
                {
                    job.Status = MusicSyncJobStatuses.Running;
                    job.StartedAt ??= DateTimeOffset.UtcNow;
                }
                didWork = true;
                job.CurrentPlaylistName = playlist.Name;
                job.CurrentSongName = null;
                job.UpdatedAt = DateTimeOffset.UtcNow;
                await SaveProgressAsync(job, cancellationToken);

                BatchSyncResult result;
                try
                {
                    if (playlist.MappingId is null)
                        link = await DispatchLinkedAsync(platform, dispatchAccount, job, playlist, recordedId =>
                        {
                            playlists[index] = playlist with { MappingId = recordedId, RetryAt = null };
                            job.PlaylistsJson = JsonSerializer.Serialize(playlists);
                        }, cancellationToken);
                    else if (link is { AutomaticAttempt: true } && OutboundPlaylistSyncService.IsAwaitingSync(link))
                    {
                        await outboundSync.StartLinkedJobAsync(link, recordLink: null,
                            cancellationToken, continuationOnly: true);
                        link = await FindCheckpointLinkAsync(dispatchAccount, job.Service, playlist, cancellationToken);
                    }

                    if (OutboundPlaylistSyncService.IsAwaitingSync(link))
                    {
                        await RequeueJobAsync(jobId, cancellationToken);
                        return true;
                    }
                    link = OutboundPlaylistSyncService.RequireSyncSuccess(link);
                    result = new BatchSyncResult
                    {
                        ServicePlaylistId = link.ServicePlaylistId,
                        PlaylistName = playlist.Name,
                        Success = true,
                        CantaroPlaylistId = link.PlaylistId.ToString()
                    };
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (PlatformReconnectRequiredException) { throw; }
                catch (PlatformApiException ex) when (ex.StatusCode == 429 || ex.Code == "sync_in_progress")
                {
                    job = await ReloadJobAsync(jobId, cancellationToken);
                    var retryDelay = ex.RetryAfter is { } delay && delay > TimeSpan.Zero
                        ? delay : TimeSpan.FromMinutes(1);
                    playlists[index] = playlists[index] with { RetryAt = DateTimeOffset.UtcNow.Add(retryDelay) };
                    job.PlaylistsJson = JsonSerializer.Serialize(playlists);
                    await RequeueJobAsync(job, cancellationToken);
                    return true;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Music sync job {JobId} failed playlist {PlaylistId}", jobId, playlist.Id);
                    var failure = MusicSyncFailureClassifier.Classify(ex);
                    result = new BatchSyncResult
                    {
                        ServicePlaylistId = link?.ServicePlaylistId ?? playlist.Id,
                        PlaylistName = playlist.Name,
                        Success = false,
                        Error = playlist.CantaroPlaylistId.HasValue && failure.Code == "sync_failed"
                            ? MusicSyncFailureClassifier.ExportFailedMessage
                            : failure.Message,
                        ErrorCode = failure.Code,
                        Retryable = failure.Retryable,
                        CantaroPlaylistId = (link?.PlaylistId ?? playlist.CantaroPlaylistId)?.ToString()
                    };
                }

                // Platform sync uses this scoped DbContext and may roll back its own
                // transaction. Clear all tracked platform entities before persisting
                // job progress so rolled-back state cannot leak into the next playlist.
                job = await ReloadJobAsync(jobId, cancellationToken);
                results.Add(result);
                if (result.Success)
                {
                    job.SuccessCount++;
                }
                else
                {
                    job.FailureCount++;
                }
                job.ProcessedPlaylistCount++;
                processedBeforePlaylist += playlist.SongCount;
                job.ProcessedSongCount = Math.Min(
                    job.SongCount,
                    Math.Max(job.ProcessedSongCount, processedBeforePlaylist));
                job.CurrentSongName = null;
                job.ResultsJson = JsonSerializer.Serialize(results);
                job.UpdatedAt = DateTimeOffset.UtcNow;
                await SaveProgressAsync(job, cancellationToken);
            }

            job.StartedAt ??= DateTimeOffset.UtcNow;
            job.Status = job.FailureCount == 0 ? MusicSyncJobStatuses.Completed : MusicSyncJobStatuses.Failed;
            job.ErrorMessage = job.FailureCount == 0 ? null : $"{job.FailureCount} playlist sync failed.";
            job.CurrentPlaylistName = null;
            job.CurrentSongName = null;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = job.CompletedAt.Value;
            _throttleService.AddUsage(job.UserId, job.Service, job.EstimatedNewSongCount, job.CompletedAt.Value);
            await SaveProgressAsync(job, cancellationToken);

            _logger.LogInformation(
                "Music sync job {JobId} completed: {SuccessCount} succeeded, {FailureCount} failed",
                jobId,
                job.SuccessCount,
                job.FailureCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            job = await ReloadJobAsync(jobId, CancellationToken.None);
            job.CurrentPlaylistName = null;
            await RequeueJobAsync(job, CancellationToken.None);
            throw;
        }
        catch (PlatformReconnectRequiredException)
        {
            await RequeueJobAsync(jobId, cancellationToken);
        }
        catch (Exception ex)
        {
            job = await ReloadJobAsync(jobId, CancellationToken.None);
            job.Status = MusicSyncJobStatuses.Failed;
            job.ErrorMessage = MusicSyncFailureClassifier.Classify(ex).Message;
            job.CurrentPlaylistName = null;
            job.CurrentSongName = null;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = job.CompletedAt.Value;
            await SaveProgressAsync(job, CancellationToken.None);
            _logger.LogError(ex, "Music sync job {JobId} failed", jobId);
        }
        return true;
    }

    private async Task<ServicePlaylistMapping?> DispatchLinkedAsync(
        IPlatformService platform, PlatformAccountContext account, MusicSyncJob job, JobPlaylist playlist,
        Action<Guid> recordLink, CancellationToken ct)
    {
        ServicePlaylistMapping? link;
        if (playlist.CantaroPlaylistId is { } sourceId)
        {
            link = await outboundSync.PrepareJobExportAsync(account, job.Service, sourceId, DestinationId(playlist), ct);
        }
        else
        {
            link = await outboundSync.FindJobLinkAsync(account, job.Service, null, null, playlist.Id, ct);
            if (link?.SyncMode == "from_cantaro")
                throw new PlatformApiException("import_only_source", "Sync this outbound destination from the Cantaro playlist.", 409);
            if (link is null)
            {
                var importedId = await platform.SyncPlaylistAsync(account, playlist.Id, ct);
                link = await outboundSync.FindJobLinkAsync(account, job.Service, null, importedId, playlist.Id, ct);
                if (link is null || !OutboundPlaylistSyncService.IsAwaitingSync(link)) return link;
            }
        }

        await outboundSync.StartLinkedJobAsync(link, () => recordLink(link.Id), ct);
        return await outboundSync.FindJobLinkAsync(account, job.Service, link.Id, playlist.CantaroPlaylistId,
            DestinationId(playlist), ct);
    }

    private static string? DestinationId(JobPlaylist playlist)
        => string.IsNullOrWhiteSpace(playlist.Id) ? null : playlist.Id;

    private async Task<ServicePlaylistMapping?> FindCheckpointLinkAsync(
        PlatformAccountContext account, string service, JobPlaylist playlist, CancellationToken ct)
    {
        var link = await outboundSync.FindJobLinkAsync(account, service, playlist.MappingId,
            playlist.CantaroPlaylistId, DestinationId(playlist), ct);
        return link?.SyncMode == IncompatibleMode(playlist) ? null : link;
    }

    private static string IncompatibleMode(JobPlaylist playlist)
        => playlist.CantaroPlaylistId.HasValue ? "import_only" : "from_cantaro";

    private async Task RequeueJobAsync(Guid jobId, CancellationToken cancellationToken)
        => await RequeueJobAsync(await ReloadJobAsync(jobId, cancellationToken), cancellationToken);

    private async Task RequeueJobAsync(MusicSyncJob job, CancellationToken cancellationToken)
    {
        job.Status = MusicSyncJobStatuses.Queued;
        job.CurrentSongName = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveProgressAsync(job, cancellationToken);
        wakeup?.Signal();
    }

    private async Task SaveProgressAsync(MusicSyncJob job, CancellationToken cancellationToken)
    {
        await _dbContext.SaveChangesAsync(cancellationToken);
        events?.Publish(job.Id);
    }

    private async Task<MusicSyncJob> ReloadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        _dbContext.ChangeTracker.Clear();
        return await _dbContext.MusicSyncJobs.SingleAsync(item => item.Id == jobId, cancellationToken);
    }
}
