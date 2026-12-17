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
    OutboundPlaylistSyncService outboundSync)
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
        var ids = await candidates
            .OrderBy(item => item.CreatedAt)
            .ThenBy(item => item.Id)
            .Select(item => item.Id).ToListAsync(cancellationToken);
        if (ids.Count == 0) return false;

        // A dedicated session keeps the claim across EF transactions and provider calls.
        // PostgreSQL releases the lock when the session ends, including on process exit.
        await using var claim = await OpenClaimConnectionAsync(cancellationToken);
        foreach (var id in ids)
        {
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

    private async Task<NpgsqlConnection?> OpenClaimConnectionAsync(CancellationToken cancellationToken)
    {
        if (!_dbContext.Database.IsNpgsql()) return null;
        var source = (NpgsqlConnection)_dbContext.Database.GetDbConnection();
        var settings = new NpgsqlConnectionStringBuilder(source.ConnectionString)
        {
            Pooling = false,
            Multiplexing = false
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
                if (playlist.MappingId is { } mappingId)
                {
                    link = await outboundSync.FindJobLinkAsync(dispatchAccount, job.Service,
                        mappingId, playlist.CantaroPlaylistId, DestinationId(playlist), cancellationToken);
                    if (playlist.CantaroPlaylistId.HasValue ? link?.SyncMode == "import_only" : link?.SyncMode == "from_cantaro")
                        link = null;
                    if (OutboundPlaylistSyncService.IsAwaitingSync(link)) return didWork;
                }

                var lastPersistedSongCount = -1;
                string? lastPersistedSongName = null;
                var lastProgressWriteAt = DateTimeOffset.MinValue;
                if (!didWork)
                {
                    job.Status = MusicSyncJobStatuses.Running;
                    job.StartedAt ??= DateTimeOffset.UtcNow;
                    job.UpdatedAt = DateTimeOffset.UtcNow;
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
                didWork = true;
                job.CurrentPlaylistName = playlist.Name;
                job.CurrentSongName = null;
                job.UpdatedAt = DateTimeOffset.UtcNow;
                await _dbContext.SaveChangesAsync(cancellationToken);

                BatchSyncResult result;
                try
                {
                    Guid cantaroPlaylistId;
                    var servicePlaylistId = playlist.Id;
                    if (outboundSync.UsesCoordinator && job.Service is ("youtube" or "spotify"))
                    {
                        if (playlist.MappingId is null)
                            link = await DispatchLinkedAsync(platform, dispatchAccount, job, playlist, recordedId =>
                            {
                                playlists[index] = playlist with { MappingId = recordedId, RetryAt = null };
                                job.PlaylistsJson = JsonSerializer.Serialize(playlists);
                            }, cancellationToken);

                        if (OutboundPlaylistSyncService.IsAwaitingSync(link))
                        {
                            await PauseJobAsync(jobId, cancellationToken);
                            return true;
                        }
                        link = OutboundPlaylistSyncService.RequireSyncSuccess(link);
                        cantaroPlaylistId = link.PlaylistId;
                        servicePlaylistId = link.ServicePlaylistId;
                    }
                    else if (playlist.CantaroPlaylistId is { } sourcePlaylistId)
                    {
                        cantaroPlaylistId = await outboundSync.SyncAsync(
                            dispatchAccount,
                            job.Service,
                            sourcePlaylistId,
                            DestinationId(playlist),
                            cancellationToken);
                        servicePlaylistId = await _dbContext.ServicePlaylistMappings.AsNoTracking()
                            .Where(mapping => mapping.PlaylistId == sourcePlaylistId
                                && mapping.ConnectedServiceAccountId == connectedServiceAccountId
                                && mapping.Service == job.Service && mapping.State == "active"
                                && mapping.ExternalAccountId == dispatchAccount.ExpectedExternalAccountId
                                && mapping.SyncMode != "import_only")
                            .Select(mapping => mapping.ServicePlaylistId)
                            .SingleAsync(cancellationToken);
                    }
                    else
                    {
                        cantaroPlaylistId = await platform.SyncPlaylistAsync(
                            dispatchAccount,
                            playlist.Id,
                            async (progress, progressCancellationToken) =>
                            {
                                var boundedCount = Math.Clamp(progress.ProcessedSongCount, 0, playlist.SongCount);
                                if (boundedCount == lastPersistedSongCount
                                    && string.Equals(
                                        progress.CurrentSongName,
                                        lastPersistedSongName,
                                        StringComparison.Ordinal))
                                {
                                    return;
                                }

                                var now = DateTimeOffset.UtcNow;
                                var isFinalUpdate = boundedCount == playlist.SongCount
                                    && progress.CurrentSongName == null;
                                if (!isFinalUpdate && now - lastProgressWriteAt < TimeSpan.FromSeconds(1))
                                {
                                    return;
                                }

                                job.ProcessedSongCount = Math.Min(
                                    job.SongCount,
                                    processedBeforePlaylist + boundedCount);
                                job.CurrentSongName = progress.CurrentSongName;
                                job.UpdatedAt = now;
                                lastPersistedSongCount = boundedCount;
                                lastPersistedSongName = progress.CurrentSongName;
                                lastProgressWriteAt = now;
                                await _dbContext.SaveChangesAsync(progressCancellationToken);
                            },
                            cancellationToken);
                    }
                    result = new BatchSyncResult
                    {
                        ServicePlaylistId = servicePlaylistId,
                        PlaylistName = playlist.Name,
                        Success = true,
                        CantaroPlaylistId = cantaroPlaylistId.ToString()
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
                    await PauseJobAsync(job, cancellationToken);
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
                            ? "Playlist could not be exported. Check the server logs for details."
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
                await _dbContext.SaveChangesAsync(cancellationToken);
            }

            job.StartedAt ??= DateTimeOffset.UtcNow;
            job.Status = job.FailureCount == 0 ? MusicSyncJobStatuses.Completed : MusicSyncJobStatuses.Failed;
            job.ErrorMessage = job.FailureCount == 0 ? null : $"{job.FailureCount} playlist sync failed.";
            job.CurrentPlaylistName = null;
            job.CurrentSongName = null;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = job.CompletedAt.Value;
            _throttleService.AddUsage(job.UserId, job.Service, job.EstimatedNewSongCount, job.CompletedAt.Value);
            await _dbContext.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Music sync job {JobId} completed: {SuccessCount} succeeded, {FailureCount} failed",
                jobId,
                job.SuccessCount,
                job.FailureCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            job = await ReloadJobAsync(jobId, CancellationToken.None);
            job.Status = MusicSyncJobStatuses.Queued;
            job.CurrentPlaylistName = null;
            job.CurrentSongName = null;
            job.UpdatedAt = DateTimeOffset.UtcNow;
            await _dbContext.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        catch (PlatformReconnectRequiredException)
        {
            await PauseJobAsync(jobId, cancellationToken);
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
            await _dbContext.SaveChangesAsync(CancellationToken.None);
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

    private async Task PauseJobAsync(Guid jobId, CancellationToken cancellationToken)
        => await PauseJobAsync(await ReloadJobAsync(jobId, cancellationToken), cancellationToken);

    private async Task PauseJobAsync(MusicSyncJob job, CancellationToken cancellationToken)
    {
        job.Status = MusicSyncJobStatuses.Queued;
        job.CurrentSongName = null;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task<MusicSyncJob> ReloadJobAsync(Guid jobId, CancellationToken cancellationToken)
    {
        _dbContext.ChangeTracker.Clear();
        return await _dbContext.MusicSyncJobs.SingleAsync(item => item.Id == jobId, cancellationToken);
    }
}
