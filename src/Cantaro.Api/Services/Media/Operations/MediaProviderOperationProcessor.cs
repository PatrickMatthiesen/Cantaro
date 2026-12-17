using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cantaro.Api.Services;

public enum MediaProviderOperationExecutionOutcome
{
    Succeeded,
    Queued,
    Failed
}

public sealed class MediaProviderOperationExecutionResult
{
    public required MediaProviderOperationExecutionOutcome Outcome { get; init; }

    public string? LastError { get; init; }
}

public class MediaProviderOperationProcessor(
    ApplicationDbContext dbContext,
    IMediaProviderRegistry mediaProviderRegistry,
    ILogger<MediaProviderOperationProcessor> logger)
{
    internal static readonly TimeSpan ProcessingLeaseTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromMinutes(4);
    private static readonly Dictionary<Guid, BindingExecutionGate> BindingExecutionGates = new();
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly IMediaProviderRegistry _mediaProviderRegistry = mediaProviderRegistry;
    private readonly ILogger<MediaProviderOperationProcessor> _logger = logger;

    public async Task<MediaProviderOperation> EnqueueProgressUpdateAsync(
        int userId,
        MediaLibraryProviderBinding binding,
        MediaProgressUpdateRequest request,
        CancellationToken cancellationToken,
        bool deferSave = false)
    {
        return await EnqueueAsync(
            userId,
            binding,
            MediaProviderOperationTypes.UpdateProgress,
            request,
            cancellationToken,
            deferSave);
    }

    public async Task<MediaProviderOperation> EnqueueAutoProgressAsync(
        int userId,
        MediaLibraryProviderBinding binding,
        AutoProgressUpdatePayload payload,
        CancellationToken cancellationToken,
        bool deferSave = false)
    {
        return await EnqueueAsync(
            userId,
            binding,
            MediaProviderOperationTypes.AutoProgressUpdate,
            payload,
            cancellationToken,
            deferSave);
    }

    public async Task<MediaProviderOperation> EnqueueStatusUpdateAsync(
        int userId,
        MediaLibraryProviderBinding binding,
        MediaStatusUpdateRequest request,
        CancellationToken cancellationToken,
        bool deferSave = false)
    {
        return await EnqueueAsync(
            userId,
            binding,
            MediaProviderOperationTypes.UpdateStatus,
            request,
            cancellationToken,
            deferSave);
    }

    public async Task<MediaProviderOperation> EnqueueScoreUpdateAsync(
        int userId,
        MediaLibraryProviderBinding binding,
        MediaScoreUpdateRequest request,
        CancellationToken cancellationToken,
        bool deferSave = false)
    {
        return await EnqueueAsync(
            userId,
            binding,
            MediaProviderOperationTypes.UpdateScore,
            request,
            cancellationToken,
            deferSave);
    }

    public async Task<MediaProviderOperation> EnqueueLibraryStateSyncAsync(
        int userId,
        MediaLibraryProviderBinding binding,
        MediaLibraryStateSyncRequest request,
        CancellationToken cancellationToken)
    {
        return await EnqueueAsync(
            userId,
            binding,
            MediaProviderOperationTypes.SyncLibraryState,
            request,
            cancellationToken);
    }

    public async Task<MediaProviderOperationExecutionResult> ProcessOperationAsync(Guid operationId, CancellationToken cancellationToken)
    {
        DetachTrackedOperation(operationId);

        var claimedAt = await TryClaimOperationAsync(operationId, cancellationToken);
        if (claimedAt is null)
        {
            var failed = await _dbContext.MediaProviderOperations.AsNoTracking()
                .Where(item => item.Id == operationId && item.Status == MediaProviderOperationStatuses.Failed)
                .Select(item => new MediaProviderOperationExecutionResult
                {
                    Outcome = MediaProviderOperationExecutionOutcome.Failed,
                    LastError = item.LastError
                })
                .SingleOrDefaultAsync(cancellationToken);
            return failed ?? Queued();
        }

        var claim = OwnedClaim(operationId, claimedAt.Value);
        try
        {
            var operation = await ActiveClaim(operationId, claimedAt.Value)
                .Include(item => item.MediaLibraryProviderBinding)
                    .ThenInclude(binding => binding!.MediaLibraryEntry)
                .Include(item => item.MediaLibraryProviderBinding)
                    .ThenInclude(binding => binding!.MediaProviderLink)
                .SingleOrDefaultAsync(cancellationToken);
            if (operation is null)
            {
                return Queued();
            }

            AutoProgressUpdatePayload? autoProgress;
            DispatchedMutation? mutation;
            try
            {
                autoProgress = operation.OperationType == MediaProviderOperationTypes.AutoProgressUpdate
                    ? DeserializePayload<AutoProgressUpdatePayload>(operation.PayloadJson) : null;
                using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var remaining = claimedAt.Value + ExecutionTimeout - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TimeoutException("The media provider operation execution deadline elapsed.");
                }
                execution.CancelAfter(remaining);
                mutation = await DispatchAsync(operation, autoProgress, execution.Token);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                ApplyMutationFailure(operation, ex);
                var affected = await ActiveClaim(operationId, claimedAt.Value).ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, operation.Status)
                    .SetProperty(item => item.AttemptCount, operation.AttemptCount)
                    .SetProperty(item => item.NextAttemptAt, operation.NextAttemptAt)
                    .SetProperty(item => item.LastError, operation.LastError)
                    .SetProperty(item => item.UpdatedAt, operation.UpdatedAt), cancellationToken);
                return affected == 0 ? Queued() : new MediaProviderOperationExecutionResult
                {
                    Outcome = operation.Status == MediaProviderOperationStatuses.Failed
                        ? MediaProviderOperationExecutionOutcome.Failed
                        : MediaProviderOperationExecutionOutcome.Queued,
                    LastError = operation.LastError
                };
            }

            if (mutation is null)
            {
                return CompletionResult(await ActiveClaim(operation).ExecuteDeleteAsync(cancellationToken) == 1);
            }

            return CompletionResult(await CompleteMutationAsync(operation, autoProgress, mutation, cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await claim.ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, MediaProviderOperationStatuses.Retrying)
                .SetProperty(item => item.AttemptCount, item => item.AttemptCount - 1)
                .SetProperty(item => item.NextAttemptAt, (DateTimeOffset?)null)
                .SetProperty(item => item.UpdatedAt, DateTimeOffset.UtcNow), CancellationToken.None);
            throw;
        }
        finally
        {
            DetachTrackedOperation(operationId);
        }
    }

    private static MediaProviderOperationExecutionResult Queued() =>
        new() { Outcome = MediaProviderOperationExecutionOutcome.Queued };

    private sealed class BindingExecutionGate
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References { get; set; }
    }

    private sealed class BindingExecutionLease : IDisposable
    {
        private readonly Guid _bindingId;
        private readonly BindingExecutionGate _gate;
        private bool _entered;

        public BindingExecutionLease(Guid bindingId)
        {
            _bindingId = bindingId;
            lock (BindingExecutionGates)
            {
                if (!BindingExecutionGates.TryGetValue(bindingId, out var gate))
                {
                    gate = new BindingExecutionGate();
                    BindingExecutionGates.Add(bindingId, gate);
                }
                _gate = gate;
                _gate.References++;
            }
        }

        public async Task EnterAsync(CancellationToken cancellationToken)
        {
            await _gate.Semaphore.WaitAsync(cancellationToken);
            _entered = true;
        }

        public void Dispose()
        {
            if (_entered)
            {
                _gate.Semaphore.Release();
            }
            lock (BindingExecutionGates)
            {
                if (--_gate.References == 0)
                {
                    BindingExecutionGates.Remove(_bindingId);
                    _gate.Semaphore.Dispose();
                }
            }
        }
    }

    private static MediaProviderOperationExecutionResult CompletionResult(bool completed) =>
        new()
        {
            Outcome = completed ? MediaProviderOperationExecutionOutcome.Succeeded
                : MediaProviderOperationExecutionOutcome.Queued
        };

    private IQueryable<MediaProviderOperation> OwnedClaim(Guid operationId, DateTimeOffset claimedAt) =>
        _dbContext.MediaProviderOperations.Where(item => item.Id == operationId
            && item.Status == MediaProviderOperationStatuses.Processing && item.UpdatedAt == claimedAt);

    private IQueryable<MediaProviderOperation> ActiveClaim(MediaProviderOperation operation) =>
        ActiveClaim(operation.Id, operation.UpdatedAt);

    private IQueryable<MediaProviderOperation> ActiveClaim(Guid operationId, DateTimeOffset claimedAt)
    {
        var cutoff = DateTimeOffset.UtcNow - ProcessingLeaseTimeout;
        return OwnedClaim(operationId, claimedAt).Where(item => item.UpdatedAt > cutoff);
    }

    private IQueryable<MediaProviderOperation> EligibleOperations(DateTimeOffset now)
    {
        var cutoff = now - ProcessingLeaseTimeout;
        return _dbContext.MediaProviderOperations.Where(item =>
                ((item.Status == MediaProviderOperationStatuses.Pending || item.Status == MediaProviderOperationStatuses.Retrying)
                    && (item.NextAttemptAt == null || item.NextAttemptAt <= now))
                || (item.Status == MediaProviderOperationStatuses.Processing && item.UpdatedAt <= cutoff))
            .Where(item => item.MediaLibraryProviderBinding!.ConnectedServiceAccount == null
                || item.MediaLibraryProviderBinding.ConnectedServiceAccount.ConnectionState != "reconnect_required"
                || item.MediaLibraryProviderBinding.ConnectedServiceAccount.ExternalAccountId != item.MediaLibraryProviderBinding.ProviderAccountId
                || item.MediaLibraryProviderBinding.ConnectedServiceAccount.UserId != item.MediaLibraryProviderBinding.MediaLibraryEntry!.UserId
                || item.MediaLibraryProviderBinding.ConnectedServiceAccount.Service != item.MediaLibraryProviderBinding.MediaProviderLink!.Provider)
            .Where(item => !_dbContext.MediaProviderOperations.Any(other =>
                other.MediaLibraryProviderBindingId == item.MediaLibraryProviderBindingId
                && other.Status == MediaProviderOperationStatuses.Processing && other.UpdatedAt > cutoff));
    }

    public async Task<int> ProcessDueOperationsAsync(CancellationToken cancellationToken)
    {
        var dueOperationIds = await EligibleOperations(DateTimeOffset.UtcNow)
            .OrderBy(operation => operation.CreatedAt)
            .Select(operation => operation.Id)
            .Take(10)
            .ToListAsync(cancellationToken);

        foreach (var operationId in dueOperationIds)
        {
            await ProcessOperationAsync(operationId, cancellationToken);
        }

        return dueOperationIds.Count;
    }

    private void DetachTrackedOperation(Guid operationId)
    {
        var trackedEntry = _dbContext.ChangeTracker
            .Entries<MediaProviderOperation>()
            .FirstOrDefault(entry => entry.Entity.Id == operationId);
        if (trackedEntry is not null)
        {
            trackedEntry.State = EntityState.Detached;
        }
    }

    private Task<DateTimeOffset?> TryClaimOperationAsync(Guid operationId, CancellationToken cancellationToken)
    {
        // SQLite serializes writers for the single UPDATE. PostgreSQL needs a binding lock
        // before the UPDATE takes its statement snapshot, since claims can update different rows.
        return _dbContext.Database.IsNpgsql()
            ? _dbContext.Database.CreateExecutionStrategy().ExecuteAsync(ClaimOnPostgresAsync, cancellationToken)
            : ClaimAsync(cancellationToken);

        async Task<DateTimeOffset?> ClaimOnPostgresAsync(CancellationToken token)
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(token);
            var bindingId = await _dbContext.MediaProviderOperations.Where(item => item.Id == operationId)
                .Select(item => (Guid?)item.MediaLibraryProviderBindingId).SingleOrDefaultAsync(token);
            if (bindingId is null)
            {
                return null;
            }

            await LockBindingClaimsAsync(bindingId.Value, token);
            var claimedAt = await ClaimAsync(token);
            // Once the claim was written, finish the commit so the caller can release it on cancellation.
            await transaction.CommitAsync(CancellationToken.None);
            return claimedAt;
        }

        async Task<DateTimeOffset?> ClaimAsync(CancellationToken token)
        {
            // PostgreSQL stores microseconds. Keep an exact token and require it to
            // advance even when a cancelled attempt has restored the attempt count.
            var now = DateTimeOffset.UtcNow;
            var claimedAt = TruncateToMicroseconds(now);
            var count = await EligibleOperations(now)
                .Where(item => item.Id == operationId && (item.LastAttemptAt == null || item.LastAttemptAt < claimedAt))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.Status, MediaProviderOperationStatuses.Processing)
                    .SetProperty(item => item.LastAttemptAt, claimedAt)
                    .SetProperty(item => item.AttemptCount, item => item.AttemptCount + 1)
                    .SetProperty(item => item.UpdatedAt, claimedAt), token);
            return count == 1 ? claimedAt : null;
        }
    }

    private Task LockBindingClaimsAsync(Guid bindingId, CancellationToken cancellationToken)
    {
        var lockKey = $"media-provider-operation:{bindingId}";
        return _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
    }

    private async Task<MediaProviderOperation> EnqueueAsync<TRequest>(
        int userId,
        MediaLibraryProviderBinding binding,
        string operationType,
        TRequest request,
        CancellationToken cancellationToken,
        bool deferSave = false)
    {
        var operation = new MediaProviderOperation
        {
            Id = Guid.NewGuid(),
            MediaLibraryProviderBindingId = binding.Id,
            OperationType = operationType,
            PayloadJson = JsonSerializer.Serialize(request, SerializerOptions),
            Status = MediaProviderOperationStatuses.Pending,
            AttemptCount = 0,
            NextAttemptAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _dbContext.MediaProviderOperations.Add(operation);
        if (!deferSave)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
        }
        return operation;
    }

    private sealed record DispatchedMutation(MediaProviderMutationResult Result, MediaLibraryProviderBinding Target);

    private async Task<DispatchedMutation?> DispatchAsync(
        MediaProviderOperation operation, AutoProgressUpdatePayload? autoProgress, CancellationToken cancellationToken)
    {
        using var bindingGate = new BindingExecutionLease(operation.MediaLibraryProviderBindingId);
        await bindingGate.EnterAsync(cancellationToken);
        var binding = await _dbContext.MediaLibraryProviderBindings.AsNoTracking()
            .Include(item => item.MediaLibraryEntry)
            .Include(item => item.MediaProviderLink)
            .Include(item => item.ConnectedServiceAccount)
            .SingleOrDefaultAsync(item => item.Id == operation.MediaLibraryProviderBindingId, cancellationToken);
        if (!await ActiveClaim(operation).AnyAsync(cancellationToken)
            || DateTimeOffset.UtcNow >= operation.UpdatedAt + ProcessingLeaseTimeout)
        {
            throw new InvalidOperationException("The media provider operation lease was lost.");
        }
        if (DateTimeOffset.UtcNow >= operation.UpdatedAt + ExecutionTimeout)
        {
            throw new TimeoutException("The media provider operation execution deadline elapsed.");
        }
        cancellationToken.ThrowIfCancellationRequested();

        var request = ReadWriteRequest(operation, autoProgress);
        if (binding?.MediaLibraryEntry is not { } entry || binding.MediaProviderLink is not { } link
            || entry.MediaTitleId != link.MediaTitleId || string.IsNullOrWhiteSpace(link.ExternalId)
            || request.ProviderMediaId != link.ExternalId)
        {
            throw new PlatformApiException("platform_sync_conflict", "The queued provider title does not match the current binding.", 409);
        }

        if (MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId))
        {
            throw new PlatformApiException("platform_sync_conflict", MediaProviderIdentitySafety.HoldReason, 409);
        }
        var identity = MediaCatalogIdentity.Create(link.Provider, link.ExternalId);
        if (identity.ProviderId == "simkl")
        {
            var aliasIds = await MediaProviderIdentitySafety.FindSimklAliasIdsAsync(_dbContext, [identity], cancellationToken);
            if (await _dbContext.MediaProviderLinks.AnyAsync(candidate => candidate.Provider == "simkl"
                && candidate.MediaTitleId != link.MediaTitleId
                && (candidate.ExternalId == identity.ProviderMediaId || aliasIds.Contains(candidate.ExternalId)), cancellationToken))
            {
                throw new PlatformApiException("platform_sync_conflict", MediaProviderIdentitySafety.IdentityConflictReason, 409);
            }
        }

        // A detached binding keeps its external ID for explicit relinking. It cannot use the user's current account.
        if (binding.ConnectedServiceAccount is not { } account || account.Id != binding.ConnectedServiceAccountId
            || account.UserId != entry.UserId || account.Service != link.Provider
            || string.IsNullOrWhiteSpace(binding.ProviderAccountId) || account.ExternalAccountId != binding.ProviderAccountId)
        {
            throw MediaProviderWriteAccount.Changed();
        }
        ProviderReconnectState.RequireUsable(account);
        request.WriteAccount = MediaProviderWriteAccount.From(account);

        if (ShouldSkipStaleOperation(operation, entry, request, autoProgress)
            || (autoProgress is not null && IsAutoProgressRemoteVersionStale(autoProgress, binding.LastRemoteUpdateAt)))
        {
            _logger.LogInformation("Skipped stale media provider operation {OperationId} ({OperationType}).",
                operation.Id, operation.OperationType);
            return null;
        }

        var provider = _mediaProviderRegistry.GetRequired(link.Provider);
        if (request is MediaProgressUpdateRequest progress)
        {
            LogProviderProgressUpdateAttempt(operation, progress);
        }
        var result = request switch
        {
            MediaProgressUpdateRequest progressRequest => await provider.UpdateProgressAsync(entry.UserId, progressRequest, cancellationToken),
            MediaStatusUpdateRequest status => await provider.UpdateStatusAsync(entry.UserId, status, cancellationToken),
            MediaScoreUpdateRequest score => await provider.UpdateScoreAsync(entry.UserId, score, cancellationToken),
            MediaLibraryStateSyncRequest sync => await ExecuteLibraryStateSyncAsync(provider, operation, binding, entry, sync, cancellationToken),
            _ => throw new InvalidOperationException($"Provider operation type '{operation.OperationType}' is not supported.")
        };
        return new DispatchedMutation(result, binding);
    }

    private static MediaProviderWriteRequest ReadWriteRequest(MediaProviderOperation operation, AutoProgressUpdatePayload? autoProgress)
    {
        return operation.OperationType switch
        {
            MediaProviderOperationTypes.AutoProgressUpdate when autoProgress is not null => new MediaProgressUpdateRequest
            {
                ProviderMediaId = autoProgress.ProviderMediaId,
                ProgressEpisodes = autoProgress.ProgressEpisodes,
                ProgressChapters = autoProgress.ProgressChapters,
                ProgressVolumes = autoProgress.ProgressVolumes,
                LastKnownRemoteUpdateAt = autoProgress.LastKnownRemoteUpdateAt
            },
            MediaProviderOperationTypes.UpdateProgress or MediaProviderOperationTypes.ImportFanOutProgress
                => DeserializePayload<MediaProgressUpdateRequest>(operation.PayloadJson),
            MediaProviderOperationTypes.UpdateStatus or MediaProviderOperationTypes.ImportFanOutStatus
                => DeserializePayload<MediaStatusUpdateRequest>(operation.PayloadJson),
            MediaProviderOperationTypes.UpdateScore or MediaProviderOperationTypes.ImportFanOutScore
                => DeserializePayload<MediaScoreUpdateRequest>(operation.PayloadJson),
            MediaProviderOperationTypes.SyncLibraryState => DeserializePayload<MediaLibraryStateSyncRequest>(operation.PayloadJson),
            _ => throw new InvalidOperationException($"Provider operation type '{operation.OperationType}' is not supported.")
        };
    }

    private static TRequest DeserializePayload<TRequest>(string payloadJson)
    {
        return JsonSerializer.Deserialize<TRequest>(payloadJson, SerializerOptions)
            ?? throw new InvalidOperationException("Provider operation payload could not be deserialized.");
    }

    private static bool ShouldSkipStaleOperation(MediaProviderOperation operation, MediaLibraryEntry entry,
        MediaProviderWriteRequest request, AutoProgressUpdatePayload? autoProgress)
    {
        var isImportFanOut = operation.OperationType is
            MediaProviderOperationTypes.ImportFanOutStatus or
            MediaProviderOperationTypes.ImportFanOutScore or
            MediaProviderOperationTypes.ImportFanOutProgress;
        var isNewerLocalEdit = entry.LastLocalEditAt > operation.CreatedAt;
        if (autoProgress is not null)
        {
            return (autoProgress.LocalProgressCommitted || isNewerLocalEdit) && AutoProgressDoesNotMatch(entry, autoProgress);
        }

        if (!isImportFanOut && !isNewerLocalEdit
            && operation.OperationType != MediaProviderOperationTypes.SyncLibraryState)
        {
            return false;
        }

        return request switch
        {
            MediaStatusUpdateRequest status => status.Status != entry.Status,
            MediaScoreUpdateRequest score => score.Score != entry.Score,
            MediaProgressUpdateRequest progress => ProgressDoesNotMatch(entry, progress, isImportFanOut),
            MediaLibraryStateSyncRequest sync => operation.BatchId is null || SyncStateDoesNotMatch(entry, sync),
            _ => false
        };
    }

    private static bool AutoProgressDoesNotMatch(MediaLibraryEntry entry, AutoProgressUpdatePayload payload) =>
        (payload.ProgressEpisodes.HasValue && payload.ProgressEpisodes != entry.ProgressEpisodes)
        || (payload.ProgressChapters.HasValue && payload.ProgressChapters != entry.ProgressChapters)
        || (payload.ProgressVolumes.HasValue && payload.ProgressVolumes != entry.ProgressVolumes);

    private static bool IsAutoProgressRemoteVersionStale(AutoProgressUpdatePayload payload, DateTimeOffset? currentRemoteUpdateAt) =>
        (payload.LocalProgressCommitted || payload.LastKnownRemoteUpdateAt.HasValue)
        && currentRemoteUpdateAt.HasValue
        && (payload.LastKnownRemoteUpdateAt is null || currentRemoteUpdateAt > payload.LastKnownRemoteUpdateAt);

    private static bool ProgressDoesNotMatch(
        MediaLibraryEntry entry, MediaProgressUpdateRequest request, bool compareNulls)
        => (compareNulls || request.ProgressEpisodes.HasValue) && request.ProgressEpisodes != entry.ProgressEpisodes
            || (compareNulls || request.ProgressChapters.HasValue) && request.ProgressChapters != entry.ProgressChapters
            || (compareNulls || request.ProgressVolumes.HasValue) && request.ProgressVolumes != entry.ProgressVolumes;

    private static bool SyncStateDoesNotMatch(MediaLibraryEntry entry, MediaLibraryStateSyncRequest request)
        => request.UpdateStatus && request.Status != entry.Status
            || request.UpdateScore && request.Score != entry.Score
            || request.UpdateProgress && (
                request.ProgressEpisodes is { } episodes && episodes != (entry.ProgressEpisodes ?? 0)
                || request.ProgressChapters is { } chapters && chapters != (entry.ProgressChapters ?? 0)
                || request.ProgressVolumes is { } volumes && volumes != (entry.ProgressVolumes ?? 0));

    private async Task<MediaProviderMutationResult> ExecuteLibraryStateSyncAsync(
        IMediaProvider provider, MediaProviderOperation operation, MediaLibraryProviderBinding binding,
        MediaLibraryEntry entry, MediaLibraryStateSyncRequest request, CancellationToken cancellationToken)
    {
        var targetProvider = binding.MediaProviderLink!.Provider;
        var sourceVerified = request.VerifiedSourceBindingId is { } sourceBindingId && request.VerifiedSourceVersion.HasValue
            && await _dbContext.MediaLibraryProviderBindings.AnyAsync(candidate =>
                candidate.Id == sourceBindingId && candidate.MediaLibraryEntryId == binding.MediaLibraryEntryId
                && candidate.MediaProviderLink!.MediaTitleId == entry.MediaTitleId
                && (candidate.MediaProviderLink.Provider == "anilist" || candidate.MediaProviderLink.Provider == "myanimelist")
                && candidate.MediaProviderLink.Provider != targetProvider
                && candidate.ConnectedServiceAccount!.UserId == entry.UserId
                && candidate.ConnectedServiceAccount.Service == candidate.MediaProviderLink.Provider
                && candidate.ConnectedServiceAccount.ExternalAccountId == candidate.ProviderAccountId
                && candidate.ConnectedServiceAccount.ConnectionState == "connected"
                && candidate.LastRemoteUpdateAt == request.VerifiedSourceVersion, cancellationToken);

        request.SaveCheckpointAsync = async token =>
        {
            var payload = JsonSerializer.Serialize(request, SerializerOptions);
            var affected = await ActiveClaim(operation)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.PayloadJson, payload), token);
            if (affected == 0)
            {
                throw new InvalidOperationException("The media provider operation lease was lost.");
            }
            operation.PayloadJson = payload;
            _dbContext.Entry(operation).Property(item => item.PayloadJson).OriginalValue = payload;
        };
        var sourceVersion = request.VerifiedSourceBindingId.HasValue ? null : entry.LastLocalEditAt;
        if (sourceVerified && entry.LastMutationSource == MediaMutationSources.ProviderImport)
        {
            sourceVersion = request.VerifiedSourceVersion;
        }
        if (request.LastKnownRemoteUpdateAt is { } expectedVersion
            ? binding.LastRemoteUpdateAt > expectedVersion
                || !MediaLibraryStateSyncRequest.IsNewerVersion(sourceVersion, expectedVersion)
            : binding.LastRemoteUpdateAt.HasValue || binding.LastSyncedAt.HasValue || !request.ExpectMissingRemote)
        {
            throw new PlatformApiException(
                "platform_sync_conflict", "The provider entry changed. Create a new sync preview.", 409);
        }

        return await provider.SyncLibraryStateAsync(entry.UserId, request, cancellationToken);
    }

    private async Task<bool> CompleteMutationAsync(MediaProviderOperation operation, AutoProgressUpdatePayload? autoProgress,
        DispatchedMutation mutation, CancellationToken cancellationToken)
    {
        var accountId = mutation.Target.ConnectedServiceAccountId!.Value;
        var postgres = _dbContext.Database.IsNpgsql();
        var legacyAutoProgress = autoProgress is { LocalProgressCommitted: false } ? autoProgress : null;
        while (true)
        {
            try
            {
                // Binding row locks serialize writes to the same binding. The shared advisory lock
                // keeps acknowledgements ordered with imports and identity changes.
                return await MediaProviderSeasonMappingService.WithWriteAsync(
                    _dbContext, AcknowledgeAsync, cancellationToken, readOnlyMapping: legacyAutoProgress is null);
            }
            catch (DispatchAccountBusyException)
            {
                // OAuth can already hold the account while it detaches bindings and deletes operations.
                // Wait for it outside the acknowledgement transaction, then retry only the acknowledgement.
                await _dbContext.Database.SqlQuery<int>($"""
                    SELECT "Id" AS "Value" FROM "ConnectedServiceAccounts" WHERE "Id" = {accountId} FOR SHARE
                    """).ToListAsync(cancellationToken);
            }
        }

        async Task<bool> AcknowledgeAsync()
        {
            var binding = operation.MediaLibraryProviderBinding!;
            var entry = binding.MediaLibraryEntry!;
            if (postgres)
            {
                await LockBindingClaimsAsync(binding.Id, cancellationToken);
                if (legacyAutoProgress is not null)
                {
                    await _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                        SELECT "Id" FROM "MediaLibraryEntries" WHERE "Id" = {entry.Id} FOR UPDATE
                        """, cancellationToken);
                }
                await LockBindingRowAsync(binding.Id, cancellationToken);
            }
            if (await ActiveClaim(operation).ExecuteDeleteAsync(cancellationToken) == 0)
            {
                return false;
            }
            if (postgres && !await TryLockDispatchAccountAsync(accountId, cancellationToken))
            {
                return true;
            }
            if (!await IsDispatchTargetCurrentAsync(mutation.Target, cancellationToken))
            {
                return true;
            }

            await _dbContext.Entry(binding).ReloadAsync(cancellationToken);
            if (legacyAutoProgress is not null)
            {
                await _dbContext.Entry(entry).ReloadAsync(cancellationToken);
                if (!(entry.LastLocalEditAt > operation.CreatedAt))
                {
                    ApplyLegacyAutoProgress(entry, legacyAutoProgress);
                }
            }
            var expectedRemoteVersion = autoProgress is null
                ? mutation.Target.LastRemoteUpdateAt : autoProgress.LastKnownRemoteUpdateAt;
            await ApplyMutationSuccessAsync(operation, mutation.Result, expectedRemoteVersion, cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    private sealed class DispatchAccountBusyException : Exception { }

    private async Task<bool> TryLockDispatchAccountAsync(int accountId, CancellationToken cancellationToken)
    {
        try
        {
            var accounts = await _dbContext.Database.SqlQuery<int>($"""
                SELECT "Id" AS "Value" FROM "ConnectedServiceAccounts" WHERE "Id" = {accountId} FOR SHARE NOWAIT
                """).ToListAsync(cancellationToken);
            return accounts.Count != 0;
        }
        catch (Exception exception) when (exception.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            throw new DispatchAccountBusyException();
        }
    }

    private Task<bool> IsDispatchTargetCurrentAsync(MediaLibraryProviderBinding target, CancellationToken cancellationToken) =>
        _dbContext.MediaLibraryProviderBindings.AnyAsync(current =>
            current.Id == target.Id && current.MediaLibraryEntryId == target.MediaLibraryEntryId
            && current.MediaProviderLinkId == target.MediaProviderLinkId
            && current.ConnectedServiceAccountId == target.ConnectedServiceAccountId
            && current.ProviderAccountId == target.ProviderAccountId
            && current.MediaLibraryEntry!.MediaTitleId == target.MediaLibraryEntry!.MediaTitleId
            && current.MediaLibraryEntry.UserId == target.MediaLibraryEntry.UserId
            && current.MediaProviderLink!.MediaTitleId == current.MediaLibraryEntry.MediaTitleId
            && current.MediaProviderLink.Provider == target.MediaProviderLink!.Provider
            && current.MediaProviderLink.ExternalId == target.MediaProviderLink.ExternalId
            && current.ConnectedServiceAccount!.UserId == current.MediaLibraryEntry.UserId
            && current.ConnectedServiceAccount.Service == current.MediaProviderLink.Provider
            && current.ConnectedServiceAccount.ExternalAccountId == current.ProviderAccountId, cancellationToken);

    private Task LockBindingRowAsync(Guid bindingId, CancellationToken cancellationToken) =>
        _dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT "Id" FROM "MediaLibraryProviderBindings" WHERE "Id" = {bindingId} FOR UPDATE
            """, cancellationToken);

    private void LogProviderProgressUpdateAttempt(
        MediaProviderOperation operation,
        MediaProgressUpdateRequest request)
    {
        _logger.LogInformation(
            "Attempting provider progress update for operation {OperationId}: " +
            "provider={Provider}, entry={EntryId}, episodes={Episodes}, chapters={Chapters}, volumes={Volumes}.",
            operation.Id,
            operation.MediaLibraryProviderBinding?.MediaProviderLink?.Provider,
            operation.MediaLibraryProviderBinding?.MediaLibraryEntryId,
            request.ProgressEpisodes,
            request.ProgressChapters,
            request.ProgressVolumes);
    }

    private static void ApplyLegacyAutoProgress(MediaLibraryEntry entry, AutoProgressUpdatePayload payload)
    {
        var current = (entry.ProgressEpisodes, entry.ProgressChapters, entry.ProgressVolumes);
        var advanced = (Advance(current.ProgressEpisodes, payload.ProgressEpisodes),
            Advance(current.ProgressChapters, payload.ProgressChapters),
            Advance(current.ProgressVolumes, payload.ProgressVolumes));
        if (advanced == current)
        {
            return;
        }

        (entry.ProgressEpisodes, entry.ProgressChapters, entry.ProgressVolumes) = advanced;
        entry.LastMutationSource = MediaMutationSources.ObservationAutoProgress;
        entry.LastLocalEditAt = entry.UpdatedAt = DateTimeOffset.UtcNow;

        static int? Advance(int? current, int? requested) => requested > (current ?? 0) ? requested : current;
    }

    private async Task ApplyMutationSuccessAsync(MediaProviderOperation operation, MediaProviderMutationResult result,
        DateTimeOffset? expectedRemoteUpdateAt, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var binding = operation.MediaLibraryProviderBinding
            ?? throw new InvalidOperationException("Provider operation is missing a provider binding.");
        var entry = binding.MediaLibraryEntry
            ?? throw new InvalidOperationException("Provider binding is missing a media library entry.");

        var librarySyncRequest = operation.OperationType == MediaProviderOperationTypes.SyncLibraryState
            ? DeserializePayload<MediaLibraryStateSyncRequest>(operation.PayloadJson)
            : null;
        if (result.AppliedStatus is not null && librarySyncRequest?.UpdateStatus != false)
        {
            binding.LastRequestedStatus = operation.OperationType switch
            {
                MediaProviderOperationTypes.UpdateStatus => DeserializePayload<MediaStatusUpdateRequest>(operation.PayloadJson).Status,
                MediaProviderOperationTypes.ImportFanOutStatus => DeserializePayload<MediaStatusUpdateRequest>(operation.PayloadJson).Status,
                MediaProviderOperationTypes.SyncLibraryState => librarySyncRequest!.Status,
                _ => null
            };
            binding.LastAppliedStatus = result.AppliedStatus;
        }
        binding.LastSyncedAt = now;
        var remoteUpdateAt = RemoteVersionAtStoragePrecision(
            result.LastRemoteUpdateAt ?? (librarySyncRequest is null ? now : null));
        if (remoteUpdateAt.HasValue && (binding.LastRemoteUpdateAt is null || remoteUpdateAt > binding.LastRemoteUpdateAt))
        {
            var previousRemoteUpdateAt = binding.LastRemoteUpdateAt;
            binding.LastRemoteUpdateAt = remoteUpdateAt;
            // Carry this acknowledgement forward only if the binding still has the version this write started from.
            if (previousRemoteUpdateAt == RemoteVersionAtStoragePrecision(expectedRemoteUpdateAt))
            {
                var preservesRemoteProgress = operation.OperationType is
                    MediaProviderOperationTypes.UpdateStatus or MediaProviderOperationTypes.UpdateScore or
                    MediaProviderOperationTypes.ImportFanOutStatus or MediaProviderOperationTypes.ImportFanOutScore
                    || librarySyncRequest?.UpdateProgress == false;
                var leaseCutoff = now - ProcessingLeaseTimeout;
                var queued = await _dbContext.MediaProviderOperations.Where(item =>
                    item.Id != operation.Id && item.MediaLibraryProviderBindingId == binding.Id &&
                    item.OperationType == MediaProviderOperationTypes.AutoProgressUpdate &&
                    (item.Status == MediaProviderOperationStatuses.Pending ||
                        item.Status == MediaProviderOperationStatuses.Retrying ||
                        (item.Status == MediaProviderOperationStatuses.Processing && item.UpdatedAt <= leaseCutoff)))
                    .ToListAsync(cancellationToken);
                if (preservesRemoteProgress && queued.Count > 0)
                {
                    await _dbContext.Entry(entry).ReloadAsync(cancellationToken);
                }

                foreach (var next in queued.Where(item => preservesRemoteProgress || item.CreatedAt > operation.CreatedAt))
                {
                    var nextPayload = DeserializePayload<AutoProgressUpdatePayload>(next.PayloadJson);
                    if (nextPayload.LocalProgressCommitted
                        && RemoteVersionAtStoragePrecision(nextPayload.LastKnownRemoteUpdateAt) == previousRemoteUpdateAt
                        && (!preservesRemoteProgress || !AutoProgressDoesNotMatch(entry, nextPayload)))
                    {
                        nextPayload.LastKnownRemoteUpdateAt = remoteUpdateAt;
                        next.PayloadJson = JsonSerializer.Serialize(nextPayload, SerializerOptions);
                    }
                }
            }
        }
        binding.UpdatedAt = now;
        _logger.LogInformation(
            "Media provider operation {OperationId} ({OperationType}) succeeded for user {UserId} on provider {Provider}.",
            operation.Id,
            operation.OperationType,
            entry.UserId,
            binding.MediaProviderLink?.Provider);
    }

    // A queued JSON payload can retain the original tick precision of a tracked binding.
    private DateTimeOffset? RemoteVersionAtStoragePrecision(DateTimeOffset? version) =>
        version is { } timestamp && _dbContext.Database.IsNpgsql() ? TruncateToMicroseconds(timestamp) : version;

    private static DateTimeOffset TruncateToMicroseconds(DateTimeOffset timestamp) =>
        timestamp.AddTicks(-(timestamp.Ticks % 10));

    private void ApplyMutationFailure(MediaProviderOperation operation, Exception exception)
    {
        var now = DateTimeOffset.UtcNow;
        if (exception is PlatformReconnectRequiredException)
        {
            operation.Status = MediaProviderOperationStatuses.Retrying;
            operation.AttemptCount = Math.Max(0, operation.AttemptCount - 1);
            operation.NextAttemptAt = null;
            operation.LastError = "Reconnect the provider to resume.";
            operation.UpdatedAt = now;
            return;
        }
        var maxAttempts = 4;
        var shouldRetry = operation.AttemptCount < maxAttempts
            && exception is not PlatformApiException { Code: "platform_sync_conflict" or "platform_account_changed" };

        operation.Status = shouldRetry
            ? MediaProviderOperationStatuses.Retrying
            : MediaProviderOperationStatuses.Failed;
        operation.NextAttemptAt = shouldRetry
            ? now.Add(GetRetryDelay(operation.AttemptCount, exception))
            : null;
        operation.LastError = exception.Message;
        operation.UpdatedAt = now;

        _logger.LogWarning(
            exception,
            "Media provider operation {OperationId} failed on attempt {AttemptCount}. Next status: {Status}",
            operation.Id,
            operation.AttemptCount,
            operation.Status);
    }

    private static TimeSpan GetRetryDelay(int attemptCount, Exception exception)
    {
        var scheduledDelay = attemptCount switch
        {
            1 => TimeSpan.FromMinutes(1),
            2 => TimeSpan.FromMinutes(5),
            3 => TimeSpan.FromMinutes(15),
            _ => TimeSpan.FromMinutes(30)
        };

        var requestedDelay = exception switch
        {
            AniListRequestException { RetryAfter: { } retryAfter } => retryAfter,
            MyAnimeListRequestException { RetryAfter: { } retryAfter } => retryAfter,
            SimklRequestException { RetryAfter: { } retryAfter } => retryAfter,
            _ => TimeSpan.Zero
        };

        return requestedDelay > scheduledDelay ? requestedDelay : scheduledDelay;
    }
}
