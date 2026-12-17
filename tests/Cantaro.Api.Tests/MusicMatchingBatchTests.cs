using System.Data.Common;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MusicMatchingBatchTests
{
    [Fact]
    public async Task PrivateBatchLoadsOwnerLibraryOnceAndPreservesFuzzyAndUnsavedMatches()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commands = new ObservationReads();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(commands).Options);
        await db.Database.EnsureCreatedAsync();
        db.Users.AddRange(TestUserFactory.Create(42, "batch-owner@example.test"),
            TestUserFactory.Create(84, "batch-other@example.test"));
        var existing = new Track { Id = Guid.NewGuid() };
        var otherOwner = new Track { Id = Guid.NewGuid() };
        db.AddRange(existing, otherOwner,
            PrivateObservation(42, "stored", "Everything Goes On", existing.Id),
            PrivateObservation(84, "other-owner", "Everything Goes On", otherOwner.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var resolver = new TrackIdentityResolver(db, Options.Create(new TrackMatchingOptions { AutoMatchMargin = 0.01m }));
        var batch = resolver.CreateOwnerBatch(42);
        var query = new TrackIdentityQuery("spotify", "first", "Everything Goes", "Porter Robinson", 180, OwnerUserId: 42);
        Assert.Equal(existing.Id, (await resolver.ResolveExistingAsync(query, default, batch))?.Track.Id);
        var added = new Track { Id = Guid.NewGuid() };
        var observation = PrivateObservation(42, "new", "Shelter", added.Id);
        db.AddRange(added, observation);
        batch.Refresh(observation);
        Assert.Equal(added.Id, (await resolver.ResolveExistingAsync(query with { ExternalId = "second", Title = "Shelter" },
            default, batch))?.Track.Id);
        Assert.Equal(existing.Id, (await resolver.ResolveExistingAsync(query with { ExternalId = "third" }, default, batch))?.Track.Id);
        Assert.Equal(1, commands.LibraryReads);
    }

    [PostgresFact]
    public async Task CatalogBatchReturnsPersistedRowsAndWithdrawsWithoutChangingOtherKeys()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var services = new ServiceCollection()
            .AddScoped(_ => new ApplicationDbContext(schema.Options)).BuildServiceProvider();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var facts = new ProviderCatalogFacts { Title = "Original", Artist = "Artist" };
        var original = await store.RecordVerifiedBatchAsync("youtube", CatalogVerificationMethods.YouTubePublicVideo,
            [("edited", facts), ("withdrawn", facts), ("unchanged", facts)], [], default);
        var refreshed = await store.RecordVerifiedBatchAsync("youtube", CatalogVerificationMethods.YouTubePublicVideo,
            [("edited", new ProviderCatalogFacts { Title = "New title", Artist = "Artist" }), ("unchanged", facts)], ["withdrawn", "missing"], default);
        var byKey = original.ToDictionary(row => row.ExternalId);
        Assert.All(refreshed, row => Assert.Equal(byKey[row.ExternalId].Id, row.Id));
        Assert.Equal(byKey["edited"].Revision + 1, refreshed.Single(row => row.ExternalId == "edited").Revision);
        Assert.Equal(byKey["unchanged"].Revision, refreshed.Single(row => row.ExternalId == "unchanged").Revision);
        var withdrawn = await store.FindAsync("youtube", "withdrawn", default);
        Assert.NotNull(withdrawn);
        Assert.Equal(CatalogVisibility.Withdrawn, withdrawn.VisibilityState);
        Assert.Null(await store.FindAsync("youtube", "missing", default));
    }

    [Fact]
    public async Task YouTubeCredentialRaceReadsNewGenerationWhenSameAccountIsTracked()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var account = new ConnectedServiceAccount
        {
            UserId = 42, Service = "youtube", ExternalAccountId = "channel", ConnectionState = "connected", TokenVersion = 2
        };
        db.AddRange(TestUserFactory.Create(42, "batch-credentials@example.test"), account);
        await db.SaveChangesAsync();
        var stale = new ConnectedServiceAccount
        {
            Id = account.Id, UserId = 42, Service = "youtube", ExternalAccountId = "channel",
            ConnectionState = "connected", TokenVersion = 1
        };
        var service = new YouTubeService(new ConfigurationBuilder().Build(), db,
            new TokenEncryptionService(new EphemeralDataProtectionProvider()), NullLogger<YouTubeService>.Instance);

        await Assert.ThrowsAsync<PlatformReconnectRequiredException>(async () =>
            await service.CreateYouTubeServiceAsync(stale));
        Assert.Equal(1, stale.TokenVersion);
        Assert.Equal(2, account.TokenVersion);
        var fresh = await db.ConnectedServiceAccounts.AsNoTracking().SingleAsync();
        Assert.Equal("reconnect_required", fresh.ConnectionState);
        Assert.Equal(3, fresh.TokenVersion);
    }

    [Fact]
    public async Task MatchingWorkerRetriesStartupRecoveryAndPollingFailures()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var failure = new QueueFailures();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connection).AddInterceptors(failure))
            .AddSingleton(TimeProvider.System)
            .AddScoped<TrackMatchQueue>()
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
        using var worker = new TrackMatchingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            new MusicBrainzRequestGate(TimeProvider.System), new FastClock(),
            Options.Create(new TrackMatchingOptions()), NullLogger<TrackMatchingWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await failure.ReachedSuccessfulPoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(worker.ExecuteTask!.IsCompleted);
            Assert.Equal(2, failure.RecoveryAttempts);
            Assert.True(failure.PollAttempts >= 2);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private static TrackObservation PrivateObservation(int ownerId, string id, string title, Guid trackId)
        => new()
        {
            Id = Guid.NewGuid(), OwnerUserId = ownerId, SourceType = "spotify", ExternalId = id,
            InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Matched,
            Title = title, Artist = "Porter Robinson", TrackId = trackId, DurationSeconds = 180
        };

    private sealed class ObservationReads : DbCommandInterceptor
    {
        public int LibraryReads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FROM \"TrackObservations\"", StringComparison.Ordinal)
                && command.CommandText.Contains("ORDER BY", StringComparison.Ordinal))
                LibraryReads++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed class QueueFailures : DbCommandInterceptor
    {
        public int RecoveryAttempts { get; private set; }
        public int PollAttempts { get; private set; }
        public TaskCompletionSource ReachedSuccessfulPoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FROM \"TrackObservations\"", StringComparison.Ordinal)
                && !command.CommandText.Contains("ORDER BY", StringComparison.Ordinal)
                && ++RecoveryAttempts == 1)
                throw new InvalidOperationException("Simulated recovery failure.");
            if (command.CommandText.Contains("ORDER BY", StringComparison.Ordinal)
                && command.CommandText.Contains("FROM \"TrackMatchQueueItems\"", StringComparison.Ordinal))
            {
                if (++PollAttempts == 1) throw new InvalidOperationException("Simulated poll failure.");
                ReachedSuccessfulPoll.TrySetResult();
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FastClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => TimeProvider.System.CreateTimer(callback, state, TimeSpan.FromMilliseconds(10), period);
    }
}
