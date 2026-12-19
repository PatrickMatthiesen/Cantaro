using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

public sealed class MediaLibraryImportWorker(
    MediaLibraryImportQueue importQueue,
    MediaRelationGraphRefreshQueue relationGraphRefreshQueue,
    IServiceScopeFactory serviceScopeFactory,
    ILogger<MediaLibraryImportWorker> logger) : BackgroundService
{
    private readonly MediaLibraryImportQueue _importQueue = importQueue;
    private readonly MediaRelationGraphRefreshQueue _relationGraphRefreshQueue = relationGraphRefreshQueue;
    private readonly IServiceScopeFactory _serviceScopeFactory = serviceScopeFactory;
    private readonly ILogger<MediaLibraryImportWorker> _logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var workItem in _importQueue.ReadAllAsync(stoppingToken))
        {
            var reconnectVersion = _importQueue.GetReconnectVersion(workItem);
            var paused = false;
            try
            {
                await ProcessAsync(workItem, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (PlatformReconnectRequiredException)
            {
                paused = true;
                _importQueue.Pause(workItem, reconnectVersion);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Media library import worker failed for {ProviderId} import {ImportId}.", workItem.ProviderId, workItem.ImportId);
                PublishFailure(workItem, ex.Message);
            }
            finally
            {
                if (!paused) _importQueue.Complete(workItem);
            }
        }
    }

    private async Task ProcessAsync(MediaLibraryImportWorkItem workItem, CancellationToken cancellationToken)
    {
        using var scope = _serviceScopeFactory.CreateScope();
        var registry = scope.ServiceProvider.GetRequiredService<IMediaProviderRegistry>();
        var importService = scope.ServiceProvider.GetRequiredService<MediaLibraryImportService>();
        var availabilitySyncService = scope.ServiceProvider.GetRequiredService<AnimeScheduleAvailabilitySyncService>();

        var provider = registry.GetRequired(workItem.ProviderId);
        var account = await provider.GetConnectedAccountAsync(workItem.UserId, cancellationToken)
            ?? throw new InvalidOperationException($"{provider.ProviderId} is not connected.");

        workItem.AccountId ??= account.Id;
        workItem.ExternalAccountId ??= account.ExternalAccountId;
        if (workItem.AccountId != account.Id || workItem.ExternalAccountId != account.ExternalAccountId)
            throw new PlatformApiException("platform_account_changed", "The connected account changed. Start a new import for this account.", 409);
        ProviderReconnectState.RequireUsable(account);
        Publish(workItem, "running");
        MediaProviderLibraryImportResult importResult;
        MediaLibraryImportPersistenceResult persisted;
        if (provider is SimklMediaProvider simkl)
        {
            var expected = MediaProviderWriteAccount.From(account);
            importResult = await simkl.ImportLibraryAsync(expected, cancellationToken);
            persisted = await importService.ImportAsync(workItem.UserId, expected, importResult, cancellationToken);
        }
        else
        {
            importResult = await provider.ImportLibraryAsync(workItem.UserId, cancellationToken);
            persisted = await importService.ImportAsync(workItem.UserId, account, importResult, cancellationToken);
        }

        if (provider is IMediaRelationGraphProvider relationProvider)
        {
            var animeProviderMediaIds = importResult.Items
                .Where(item => item.MediaKind == MediaKinds.Anime)
                .Select(item => item.ProviderMediaId)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var providerMediaId in animeProviderMediaIds)
            {
                _relationGraphRefreshQueue.Enqueue(
                    workItem.UserId,
                    relationProvider.ProviderId,
                    providerMediaId);
            }
        }

        try
        {
            await availabilitySyncService.SyncUserLibraryAsync(workItem.UserId, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                exception,
                "AnimeSchedule availability refresh failed after {ProviderId} import for user {UserId}.",
                workItem.ProviderId,
                workItem.UserId);
        }

        Publish(workItem, "completed", new MediaLibraryImportEventDto
        {
            ProviderId = persisted.ProviderId,
            ImportId = workItem.ImportId,
            Status = "completed",
            ImportedCount = persisted.ImportedCount,
            CreatedTitles = persisted.CreatedTitles,
            CreatedEntries = persisted.CreatedEntries,
            UpdatedEntries = persisted.UpdatedEntries,
            LibraryChanged = persisted.CreatedTitles > 0 || persisted.CreatedEntries > 0 || persisted.UpdatedEntries > 0,
            OccurredAt = persisted.ImportedAt
        });
    }

    private void PublishFailure(MediaLibraryImportWorkItem workItem, string errorMessage)
    {
        Publish(workItem, "failed", new MediaLibraryImportEventDto
        {
            ProviderId = workItem.ProviderId,
            ImportId = workItem.ImportId,
            Status = "failed",
            ErrorMessage = errorMessage,
            OccurredAt = DateTimeOffset.UtcNow
        });
    }

    private void Publish(MediaLibraryImportWorkItem workItem, string status, MediaLibraryImportEventDto? importEvent = null)
    {
        _importQueue.Publish(workItem.UserId, importEvent ?? new MediaLibraryImportEventDto
        {
            ProviderId = workItem.ProviderId,
            ImportId = workItem.ImportId,
            Status = status,
            OccurredAt = DateTimeOffset.UtcNow
        });
    }
}
