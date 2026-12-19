using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

// The worker wake signal is shared by every queue in this process.
[CollectionDefinition(nameof(TrackMatchQueueIngestionPostgresTests), DisableParallelization = true)]
public sealed class TrackMatchQueueIngestionCollection;

[Collection(nameof(TrackMatchQueueIngestionPostgresTests))]
public sealed class TrackMatchQueueIngestionPostgresTests
{
    [PostgresFact]
    public async Task CommittedIngestionWakesWorkerAfterEmptyPrecommitPoll()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var account = await SeedAccountAsync(schema.Db);
        var time = new FakeTimeProvider();
        var observation = CreateObservation(account, time);
        await using var workerDb = new ApplicationDbContext(schema.Options);
        await workerDb.Database.OpenConnectionAsync();
        var workerQueue = new TrackMatchQueue(workerDb, time);
        var beforeIngestion = TrackMatchQueue.CaptureWakeTask();
        using var waiting = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task? workerWait = null;

        await PlaylistReadIngestion.RunWithTrackMatchingAsync(schema.Db, account, async readDb =>
        {
            readDb.TrackObservations.Add(observation);
            await readDb.SaveChangesAsync();
            var queued = await new TrackMatchQueue(readDb, time).EnqueueManyAsync([observation.Id], default);
            Assert.True(queued);
            return (observation.Id, queued);
        }, default, async () =>
        {
            var wake = TrackMatchQueue.CaptureWakeTask();
            Assert.Null(await workerQueue.TryClaimNextAsync(default));
            Assert.False(beforeIngestion.IsCompleted);
            workerWait = TrackMatchQueue.WaitForWorkOrDelayAsync(wake, TimeSpan.FromSeconds(15), time, waiting.Token);
            Assert.False(workerWait.IsCompleted);
        });

        await workerWait!;
        var claim = Assert.IsType<ClaimedTrackMatch>(await workerQueue.TryClaimNextAsync(default));
        Assert.Equal(observation.Id, claim.ObservationId);
    }

    [PostgresFact]
    public async Task IngestionWithoutEligibleWorkKeepsWorkerAsleep()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var account = await SeedAccountAsync(schema.Db);
        var wake = TrackMatchQueue.CaptureWakeTask();

        await PlaylistReadIngestion.RunWithTrackMatchingAsync(schema.Db, account, async readDb =>
        {
            var queue = new TrackMatchQueue(readDb, TimeProvider.System);
            Assert.False(await queue.EnqueueManyAsync([], default));
            var queued = await queue.EnqueueManyAsync([Guid.NewGuid()], default);
            return (0, queued);
        }, default);

        Assert.False(wake.IsCompleted);
    }

    [PostgresFact]
    public async Task RejectedIngestionKeepsWorkerAsleepAndStandaloneEnqueueWakesIt()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var account = await SeedAccountAsync(schema.Db);
        var time = new FakeTimeProvider();
        var observation = CreateObservation(account, time);
        schema.Db.TrackObservations.Add(observation);
        await schema.Db.SaveChangesAsync();
        var wake = TrackMatchQueue.CaptureWakeTask();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PlaylistReadIngestion.RunWithTrackMatchingAsync(schema.Db, account, async readDb =>
            {
                var queued = await new TrackMatchQueue(readDb, time).EnqueueManyAsync([observation.Id], default);
                Assert.True(queued);
                return (observation.Id, queued);
            }, default, () => throw new InvalidOperationException("Reject this read before commit.")));

        Assert.False(wake.IsCompleted);
        await using var workerDb = new ApplicationDbContext(schema.Options);
        var workerQueue = new TrackMatchQueue(workerDb, time);
        Assert.Null(await workerQueue.TryClaimNextAsync(default));

        await new TrackMatchQueue(schema.Db, time).EnqueueAsync(observation.Id, default);

        Assert.True(wake.IsCompletedSuccessfully);
        var claim = Assert.IsType<ClaimedTrackMatch>(await workerQueue.TryClaimNextAsync(default));
        Assert.Equal(observation.Id, claim.ObservationId);
    }

    private static async Task<PlaylistReadAccount> SeedAccountAsync(ApplicationDbContext db)
    {
        var user = TestUserFactory.Create(77, "ingestion-owner@example.test");
        db.Users.Add(user);
        var account = new ConnectedServiceAccount
        {
            UserId = user.Id,
            Service = "youtube",
            ExternalAccountId = "queue-ingestion-test",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        db.ConnectedServiceAccounts.Add(account);
        await db.SaveChangesAsync();
        return new(new(user.Id, account.Id), account.Service, account.ExternalAccountId, account.TokenVersion);
    }

    private static TrackObservation CreateObservation(PlaylistReadAccount account, TimeProvider time) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = account.Context.UserId,
        SourceType = account.Service,
        ExternalId = "queue-ingestion-video",
        InputKind = ObservationInputKind.Private,
        Title = "Queue ingestion test",
        MatchStatus = TrackMatchingStatuses.Pending,
        CreatedAt = time.GetUtcNow(),
        UpdatedAt = time.GetUtcNow()
    };
}
