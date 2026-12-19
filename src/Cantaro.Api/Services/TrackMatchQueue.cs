using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services;

public sealed record ClaimedTrackMatch(Guid ObservationId, Guid LeaseId, int RetryCount);

public sealed class TrackMatchQueue(ApplicationDbContext dbContext, TimeProvider timeProvider)
{
    internal TrackMatchQueue ForContext(ApplicationDbContext context) => new(context, timeProvider);

    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(10);
    private static TaskCompletionSource _wakeSignal = CreateWakeSignal();

    private static TaskCompletionSource CreateWakeSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static Task CaptureWakeTask() => Volatile.Read(ref _wakeSignal).Task;

    internal static void SignalWorkAvailable()
    {
        var previous = Interlocked.Exchange(ref _wakeSignal, CreateWakeSignal());
        previous.TrySetResult();
    }

    internal static async Task WaitForWorkOrDelayAsync(
        Task wakeTask,
        TimeSpan delay,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        if (delay <= TimeSpan.Zero || wakeTask.IsCompleted) return;
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(delay, timeProvider, delayCts.Token);
        await Task.WhenAny(wakeTask, delayTask);
        await delayCts.CancelAsync();
        try { await delayTask; } catch (OperationCanceledException) { }
        cancellationToken.ThrowIfCancellationRequested();
    }

    public async Task EnqueueAsync(
        Guid observationId,
        CancellationToken cancellationToken,
        DateTimeOffset? nextAttemptAt = null)
    {
        if (await EnqueueManyAsync([observationId], cancellationToken, nextAttemptAt)
            && dbContext.Database.CurrentTransaction is null)
            SignalWorkAvailable();
    }

    // The batch caller signals after it commits the ingestion transaction.
    internal Task<bool> EnqueueManyAsync(
        IReadOnlyCollection<Guid> observationIds,
        CancellationToken ct,
        DateTimeOffset? nextAttemptAt = null)
        => EnqueueEligibleAsync(observationIds, ct, nextAttemptAt, maximumAttempts: null);

    internal Task<bool> EnqueueNewlyUsableAsync(IReadOnlyCollection<Guid> observationIds, int maximumAttempts, CancellationToken ct)
        => EnqueueEligibleAsync(observationIds, ct, nextAttemptAt: null, maximumAttempts);

    private async Task<bool> EnqueueEligibleAsync(
        IReadOnlyCollection<Guid> observationIds, CancellationToken ct, DateTimeOffset? nextAttemptAt, int? maximumAttempts)
    {
        if (observationIds.Count == 0) return false;
        var now = timeProvider.GetUtcNow();
        var eligible = new Dictionary<Guid, int>(observationIds.Count);
        foreach (var chunk in observationIds.Distinct().Chunk(256))
        {
            var rows = ObservationInput.Eligible(dbContext.TrackObservations.AsNoTracking(), now)
                .Where(item => chunk.Contains(item.Id));
            if (maximumAttempts is { } limit)
                rows = rows.Where(item => item.TrackId == null && item.MatchStatus == TrackMatchingStatuses.Pending
                    && item.MatchAttemptCount < limit);
            foreach (var row in await rows.Select(item => new { item.Id, item.MatchAttemptCount }).ToListAsync(ct))
                eligible.Add(row.Id, maximumAttempts is not null ? row.MatchAttemptCount : 0);
        }
        // A newly usable observation needs a job only when one does not exist.
        // An existing job keeps its retry schedule and lease.
        await UpsertAsync([.. eligible.Keys], (nextAttemptAt ?? now).UtcDateTime, keepExisting: maximumAttempts is not null,
            ct, initialRetryCounts: maximumAttempts is not null ? eligible : null);
        return eligible.Count > 0;
    }

    private async Task UpsertAsync(Guid[] ids, DateTime requestedAt, bool keepExisting, CancellationToken ct,
        IReadOnlyDictionary<Guid, int>? initialRetryCounts = null)
    {
        if (ids.Length == 0) return;
        if (dbContext.Database.IsNpgsql())
        {
            // Overlapping transactions must acquire row locks in the same order across batches.
            foreach (var chunk in ids.Order().Chunk(500))
            {
                if (keepExisting)
                {
                    var retryCounts = chunk.Select(id => initialRetryCounts?.GetValueOrDefault(id) ?? 0).ToArray();
                    await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "TrackMatchQueueItems" ("TrackObservationId", "NextAttemptAt", "RetryCount")
                        SELECT id, {requestedAt}, retries FROM unnest({chunk}, {retryCounts}) AS pending(id, retries) ORDER BY id
                        ON CONFLICT ("TrackObservationId") DO NOTHING;
                        """, ct);
                }
                else
                    await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "TrackMatchQueueItems" ("TrackObservationId", "NextAttemptAt")
                        SELECT id, {requestedAt} FROM unnest({chunk}) AS pending(id) ORDER BY id
                        ON CONFLICT ("TrackObservationId") DO UPDATE
                        SET "NextAttemptAt" = LEAST("TrackMatchQueueItems"."NextAttemptAt", EXCLUDED."NextAttemptAt");
                        """, ct);
            }
            return;
        }

        var existing = new Dictionary<Guid, TrackMatchQueueItem>();
        foreach (var chunk in ids.Chunk(256))
        {
            var rows = await dbContext.TrackMatchQueueItems.Where(item => chunk.Contains(item.TrackObservationId))
                .ToListAsync(ct);
            foreach (var row in rows) existing[row.TrackObservationId] = row;
        }
        foreach (var local in dbContext.TrackMatchQueueItems.Local)
            existing[local.TrackObservationId] = local;
        foreach (var id in ids)
            if (existing.TryGetValue(id, out var tracked))
            {
                if (!keepExisting && requestedAt < tracked.NextAttemptAt)
                    tracked.NextAttemptAt = requestedAt;
            }
            else
            {
                dbContext.TrackMatchQueueItems.Add(new TrackMatchQueueItem
                {
                    TrackObservationId = id,
                    NextAttemptAt = requestedAt,
                    RetryCount = initialRetryCounts?.GetValueOrDefault(id) ?? 0
                });
            }
    }

    public async Task EnqueueManualRetryAsync(Guid observationId, CancellationToken cancellationToken)
    {
        if (!await IsProcessableAsync(observationId, cancellationToken)) return;
        var requestedAt = timeProvider.GetUtcNow().UtcDateTime;
        if (dbContext.Database.IsNpgsql())
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "TrackMatchQueueItems" ("TrackObservationId", "NextAttemptAt", "RetryCount")
                VALUES ({observationId}, {requestedAt}, 0)
                ON CONFLICT ("TrackObservationId") DO UPDATE
                SET "NextAttemptAt" = EXCLUDED."NextAttemptAt",
                    "RetryCount" = 0,
                    "LeaseId" = NULL,
                    "LeaseExpiresAt" = NULL;
                """, cancellationToken);
            SignalWorkAvailable();
            return;
        }

        var existing = await dbContext.TrackMatchQueueItems
            .FirstOrDefaultAsync(item => item.TrackObservationId == observationId, cancellationToken);
        if (existing is null)
        {
            dbContext.TrackMatchQueueItems.Add(new TrackMatchQueueItem
            {
                TrackObservationId = observationId,
                NextAttemptAt = requestedAt
            });
        }
        else
        {
            existing.NextAttemptAt = requestedAt;
            existing.RetryCount = 0;
            existing.LeaseId = null;
            existing.LeaseExpiresAt = null;
        }
        SignalWorkAvailable();
    }

    public async Task<ClaimedTrackMatch?> TryClaimNextAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var eligibleIds = ObservationInput.Eligible(dbContext.TrackObservations, timeProvider.GetUtcNow()).Select(o => o.Id);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var candidate = await dbContext.TrackMatchQueueItems
                .AsNoTracking()
                .Where(item => item.NextAttemptAt <= now
                    && (item.LeaseExpiresAt == null || item.LeaseExpiresAt <= now)
                    && eligibleIds.Contains(item.TrackObservationId))
                .OrderBy(item => item.NextAttemptAt)
                .ThenBy(item => item.TrackObservationId)
                .Select(item => new { item.TrackObservationId, item.RetryCount })
                .FirstOrDefaultAsync(cancellationToken);
            if (candidate is null) return null;

            var leaseId = Guid.NewGuid();
            var claimed = await dbContext.TrackMatchQueueItems
                .Where(item => item.TrackObservationId == candidate.TrackObservationId
                    && item.NextAttemptAt <= now
                    && (item.LeaseExpiresAt == null || item.LeaseExpiresAt <= now)
                    && eligibleIds.Contains(item.TrackObservationId))
                .ExecuteUpdateAsync(
                    updates => updates
                        .SetProperty(item => item.LeaseId, leaseId)
                        .SetProperty(item => item.LeaseExpiresAt, now + LeaseDuration),
                    cancellationToken);
            if (claimed == 1) return new ClaimedTrackMatch(candidate.TrackObservationId, leaseId, candidate.RetryCount);
        }

        return null;
    }

    public Task CompleteAsync(ClaimedTrackMatch claim, CancellationToken cancellationToken) =>
        dbContext.TrackMatchQueueItems
            .Where(item => item.TrackObservationId == claim.ObservationId && item.LeaseId == claim.LeaseId)
            .ExecuteDeleteAsync(cancellationToken);

    public Task RescheduleAsync(
        ClaimedTrackMatch claim,
        DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken) =>
        dbContext.TrackMatchQueueItems
            .Where(item => item.TrackObservationId == claim.ObservationId && item.LeaseId == claim.LeaseId)
            .ExecuteUpdateAsync(
                updates => updates
                    .SetProperty(item => item.NextAttemptAt, nextAttemptAt.UtcDateTime)
                    .SetProperty(item => item.RetryCount, item => item.RetryCount + 1)
                    .SetProperty(item => item.LeaseId, (Guid?)null)
                    .SetProperty(item => item.LeaseExpiresAt, (DateTime?)null),
                cancellationToken);

    public Task DeferAsync(
        ClaimedTrackMatch claim,
        DateTimeOffset nextAttemptAt,
        CancellationToken cancellationToken) =>
        dbContext.TrackMatchQueueItems
            .Where(item => item.TrackObservationId == claim.ObservationId && item.LeaseId == claim.LeaseId)
            .ExecuteUpdateAsync(
                updates => updates
                    .SetProperty(item => item.NextAttemptAt, nextAttemptAt.UtcDateTime)
                    .SetProperty(item => item.LeaseId, (Guid?)null)
                    .SetProperty(item => item.LeaseExpiresAt, (DateTime?)null),
                cancellationToken);

    public async Task RecoverPendingAsync(int maximumAttempts, CancellationToken cancellationToken)
    {
        var queuedIds = dbContext.TrackMatchQueueItems.Select(item => item.TrackObservationId);
        var now = timeProvider.GetUtcNow();
        var missing = await ObservationInput.Eligible(dbContext.TrackObservations, now)
            .AsNoTracking()
            .Where(observation => observation.TrackId == null
                && observation.MatchStatus == TrackMatchingStatuses.Pending
                && observation.MatchAttemptCount < maximumAttempts
                && !queuedIds.Contains(observation.Id))
            .Select(observation => observation.Id)
            .ToArrayAsync(cancellationToken);
        await UpsertAsync(missing, now.UtcDateTime, keepExisting: true, cancellationToken);
        if (missing.Length > 0)
        {
            await dbContext.SaveChangesAsync(cancellationToken);
            SignalWorkAvailable();
        }
    }

    private Task<bool> IsProcessableAsync(Guid observationId, CancellationToken cancellationToken) =>
        ObservationInput.Eligible(dbContext.TrackObservations.AsNoTracking(), timeProvider.GetUtcNow())
            .AnyAsync(observation => observation.Id == observationId, cancellationToken);
}

public sealed class TrackMatchingWorker(
    IServiceScopeFactory scopeFactory,
    MusicBrainzRequestGate musicBrainzRequestGate,
    TimeProvider timeProvider,
    IOptions<TrackMatchingOptions> options,
    ILogger<TrackMatchingWorker> logger) : BackgroundService
{
    private static readonly TimeSpan EmptyQueueDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FailureDelay = TimeSpan.FromSeconds(10);
    private readonly TrackMatchingOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovered = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.Zero;
            Task? wakeTask = null;
            try
            {
                if (!recovered)
                {
                    await RecoverPendingAsync(stoppingToken);
                    recovered = true;
                }
                var pendingWake = TrackMatchQueue.CaptureWakeTask();
                if (!await ProcessNextAsync(stoppingToken))
                {
                    delay = EmptyQueueDelay;
                    wakeTask = pendingWake;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Track matching queue processing failed. Retrying after a delay.");
                delay = FailureDelay;
            }
            if (delay > TimeSpan.Zero)
            {
                if (wakeTask is not null)
                    await TrackMatchQueue.WaitForWorkOrDelayAsync(wakeTask, delay, timeProvider, stoppingToken);
                else
                    await Task.Delay(delay, timeProvider, stoppingToken);
            }
        }
    }

    private async Task RecoverPendingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TrackMatchQueue>()
            .RecoverPendingAsync(_options.MaximumAutomaticAttempts, cancellationToken);
    }

    private async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var queue = scope.ServiceProvider.GetRequiredService<TrackMatchQueue>();
        var claim = await queue.TryClaimNextAsync(cancellationToken);
        if (claim is null) return false;

        try
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var current = await dbContext.TrackObservations.Include(o => o.ProviderCatalogItem)
                .AsNoTracking()
                .SingleOrDefaultAsync(item => item.Id == claim.ObservationId, cancellationToken);
            if (current is null
                || current.OwnerUserId <= 0
                || ObservationInput.Read(current, current.OwnerUserId, timeProvider.GetUtcNow()) == null
                || current.TrackId != null
                || current.MatchStatus != TrackMatchingStatuses.Pending
                || claim.RetryCount >= _options.MaximumAutomaticAttempts)
            {
                await queue.CompleteAsync(claim, cancellationToken);
                return true;
            }

            var matchingService = scope.ServiceProvider.GetRequiredService<TrackMatchingService>();
            var providerNotBefore = musicBrainzRequestGate.NotBefore;
            if (providerNotBefore > timeProvider.GetUtcNow())
            {
                var locallyResolved = await matchingService.ReevaluateStoredCandidatesAsync(
                    claim.ObservationId,
                    cancellationToken);
                if (locallyResolved?.MatchStatus == TrackMatchingStatuses.Matched)
                {
                    await queue.CompleteAsync(claim, cancellationToken);
                    return true;
                }

                await queue.DeferAsync(claim, providerNotBefore, cancellationToken);
                return true;
            }

            var observation = await matchingService.ProcessObservationAsync(claim.ObservationId, cancellationToken);
            if (observation.MatchStatus != TrackMatchingStatuses.Pending
                || string.IsNullOrWhiteSpace(observation.LastMatchError)
                || claim.RetryCount + 1 >= _options.MaximumAutomaticAttempts)
            {
                await queue.CompleteAsync(claim, cancellationToken);
                return true;
            }

            var nextAttemptAt = timeProvider.GetUtcNow() + GetRetryDelay(observation.MatchAttemptCount);
            providerNotBefore = musicBrainzRequestGate.NotBefore;
            if (providerNotBefore > nextAttemptAt) nextAttemptAt = providerNotBefore;
            await queue.RescheduleAsync(claim, nextAttemptAt, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Background matching failed for track observation {ObservationId}", claim.ObservationId);
            if (claim.RetryCount + 1 >= _options.MaximumAutomaticAttempts)
            {
                await queue.CompleteAsync(claim, cancellationToken);
            }
            else
            {
                await queue.RescheduleAsync(
                    claim,
                    timeProvider.GetUtcNow() + GetRetryDelay(claim.RetryCount + 1),
                    cancellationToken);
            }
        }

        return true;
    }

    private TimeSpan GetRetryDelay(int attemptCount)
    {
        var exponent = Math.Clamp(attemptCount - 1, 0, 20);
        var ticks = _options.RetryBaseDelaySeconds * TimeSpan.TicksPerSecond * (1L << exponent);
        return TimeSpan.FromTicks(Math.Min(ticks, TimeSpan.FromMinutes(_options.RetryMaximumDelayMinutes).Ticks));
    }
}
