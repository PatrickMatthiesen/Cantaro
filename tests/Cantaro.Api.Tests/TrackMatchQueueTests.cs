using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class TrackMatchQueueTests
{
    [PostgresFact]
    public async Task EnqueueAsync_IsIdempotentAndBringsScheduleForward()
    {
        await using var fixture = await QueueFixture.CreateAsync();
        var observation = fixture.AddPendingObservation();
        await fixture.Db.SaveChangesAsync();

        await fixture.Queue.EnqueueAsync(observation.Id, CancellationToken.None, fixture.Now.AddMinutes(10));
        await fixture.Queue.EnqueueAsync(observation.Id, CancellationToken.None, fixture.Now.AddMinutes(2));
        await fixture.Db.SaveChangesAsync();

        var item = Assert.Single(await fixture.Db.TrackMatchQueueItems.ToListAsync());
        Assert.Equal(fixture.Now.AddMinutes(2).UtcDateTime, item.NextAttemptAt);
    }

    [PostgresFact]
    public async Task EnqueueAndRecovery_IgnoreIdentityOnlyReference()
    {
        await using var fixture = await QueueFixture.CreateAsync();
        var observation = fixture.AddPendingObservation();
        observation.Title = null;
        observation.InputKind = ObservationInputKind.Reference;
        await fixture.Db.SaveChangesAsync();

        await fixture.Queue.EnqueueAsync(observation.Id, CancellationToken.None);
        await fixture.Queue.RecoverPendingAsync(maximumAttempts: 5, CancellationToken.None);

        Assert.Empty(await fixture.Db.TrackMatchQueueItems.ToListAsync());
        Assert.Null(await fixture.Queue.TryClaimNextAsync(CancellationToken.None));
    }

    [PostgresFact]
    public async Task Claim_RespectsScheduleAndLeaseToken()
    {
        await using var fixture = await QueueFixture.CreateAsync();
        var observation = fixture.AddPendingObservation();
        await fixture.Db.SaveChangesAsync();
        await fixture.Queue.EnqueueAsync(observation.Id, CancellationToken.None, fixture.Now.AddMinutes(1));
        await fixture.Db.SaveChangesAsync();

        Assert.Null(await fixture.Queue.TryClaimNextAsync(CancellationToken.None));
        fixture.Advance(TimeSpan.FromMinutes(1));
        var firstClaim = Assert.IsType<ClaimedTrackMatch>(await fixture.Queue.TryClaimNextAsync(CancellationToken.None));
        Assert.Null(await fixture.Queue.TryClaimNextAsync(CancellationToken.None));

        fixture.Advance(TimeSpan.FromMinutes(11));
        var reclaimed = Assert.IsType<ClaimedTrackMatch>(await fixture.Queue.TryClaimNextAsync(CancellationToken.None));
        Assert.NotEqual(firstClaim.LeaseId, reclaimed.LeaseId);

        await fixture.Queue.CompleteAsync(firstClaim, CancellationToken.None);
        Assert.Single(await fixture.Db.TrackMatchQueueItems.AsNoTracking().ToListAsync());
        await fixture.Queue.CompleteAsync(reclaimed, CancellationToken.None);
        Assert.Empty(await fixture.Db.TrackMatchQueueItems.AsNoTracking().ToListAsync());
    }

    [PostgresFact]
    public async Task RecoverPendingAsync_QueuesOnlyEligibleObservations()
    {
        await using var fixture = await QueueFixture.CreateAsync();
        var eligible = fixture.AddPendingObservation();
        fixture.AddPendingObservation(attemptCount: 5);
        fixture.AddPendingObservation(status: TrackMatchingStatuses.Ambiguous);
        await fixture.Db.SaveChangesAsync();

        await fixture.Queue.RecoverPendingAsync(maximumAttempts: 5, CancellationToken.None);

        var item = Assert.Single(await fixture.Db.TrackMatchQueueItems.AsNoTracking().ToListAsync());
        Assert.Equal(eligible.Id, item.TrackObservationId);
    }

    [PostgresFact]
    public async Task DeferAsync_DoesNotConsumeRetryAttempt()
    {
        await using var fixture = await QueueFixture.CreateAsync();
        var observation = fixture.AddPendingObservation();
        await fixture.Db.SaveChangesAsync();
        await fixture.Queue.EnqueueAsync(observation.Id, CancellationToken.None);
        await fixture.Db.SaveChangesAsync();
        var claim = Assert.IsType<ClaimedTrackMatch>(await fixture.Queue.TryClaimNextAsync(CancellationToken.None));

        await fixture.Queue.DeferAsync(claim, fixture.Now.AddMinutes(5), CancellationToken.None);

        var item = Assert.Single(await fixture.Db.TrackMatchQueueItems.AsNoTracking().ToListAsync());
        Assert.Equal(0, item.RetryCount);
        Assert.Null(item.LeaseId);
        Assert.Equal(fixture.Now.AddMinutes(5).UtcDateTime, item.NextAttemptAt);
    }

    [PostgresFact]
    public async Task SavedPublicReferenceWithNullPrivateTitleCanBeEnqueuedAndClaimed()
    {
        await using var fixture = await QueueFixture.CreateAsync();
        var observation = fixture.AddPendingObservation();
        observation.InputKind = ObservationInputKind.Reference;
        observation.Title = null;
        await fixture.Db.SaveChangesAsync();
        await fixture.Queue.EnqueueAsync(observation.Id, default);
        Assert.Empty(fixture.Db.TrackMatchQueueItems.Local);
        var item = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = observation.SourceType, ExternalId = observation.ExternalId,
            FactsJson = "{\"Title\":\"Public song\"}", Revision = 1,
            VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.YouTubePublicVideo,
            VerifiedAt = fixture.Now, RevalidateAfter = fixture.Now.AddHours(1)
        };
        fixture.Db.ProviderCatalogItems.Add(item);
        ObservationInput.SetPublic(observation, item);
        await fixture.Db.SaveChangesAsync();
        await fixture.Queue.EnqueueAsync(observation.Id, default);
        await fixture.Db.SaveChangesAsync();
        Assert.Equal(observation.Id, (await fixture.Queue.TryClaimNextAsync(default))!.ObservationId);
    }

    private sealed class QueueFixture : IAsyncDisposable
    {
        private readonly PostgresTestSchema _schema;
        private readonly FakeTimeProvider _timeProvider;

        private QueueFixture(PostgresTestSchema schema, ApplicationDbContext db, FakeTimeProvider timeProvider)
        {
            _schema = schema;
            Db = db;
            _timeProvider = timeProvider;
            Queue = new TrackMatchQueue(db, timeProvider);
        }

        public ApplicationDbContext Db { get; }
        public TrackMatchQueue Queue { get; }
        public DateTimeOffset Now => _timeProvider.GetUtcNow();

        public static async Task<QueueFixture> CreateAsync()
        {
            var schema = await PostgresTestSchema.CreateAsync();
            var db = schema.Db;
            db.Users.Add(TestUserFactory.Create(77, "queue-owner@example.test"));
            await db.SaveChangesAsync();
            return new QueueFixture(
                schema,
                db,
                new FakeTimeProvider(new DateTimeOffset(2026, 8, 30, 18, 0, 0, TimeSpan.Zero)));
        }

        public TrackObservation AddPendingObservation(
            int attemptCount = 0,
            string status = TrackMatchingStatuses.Pending)
        {
            var observation = new TrackObservation
            {
            InputKind = ObservationInputKind.Private,
                OwnerUserId = 77,
                Id = Guid.NewGuid(),
                SourceType = "youtube",
                ExternalId = Guid.NewGuid().ToString("N"),
                Title = "Queue test",
                MatchStatus = status,
                MatchAttemptCount = attemptCount,
                CreatedAt = Now,
                UpdatedAt = Now
            };
            Db.TrackObservations.Add(observation);
            return observation;
        }

        public void Advance(TimeSpan duration) => _timeProvider.Advance(duration);

        public ValueTask DisposeAsync() => _schema.DisposeAsync();
    }

}
