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

    [Fact]
    public async Task PrivateBatchMatchesDescriptionHypothesesAndReadsLargeOwnerLibraryOnce()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commands = new ObservationReads();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(commands).Options);
        await db.Database.EnsureCreatedAsync();
        db.Users.AddRange(TestUserFactory.Create(42, "description-owner@example.test"),
            TestUserFactory.Create(84, "description-other@example.test"));

        var observations = new List<TrackObservation>();
        for (var i = 0; i < 250; i++)
        {
            var unrelated = new Track { Id = Guid.NewGuid() };
            var observation = PrivateObservation(42, $"unrelated-{i}", $"Zebra Quartet Opus {i}", unrelated.Id);
            observations.Add(observation);
            db.AddRange(unrelated, observation);
        }
        var target = new Track { Id = Guid.NewGuid() };
        var ytTrack = new Track { Id = Guid.NewGuid() };
        var otherTrack = new Track { Id = Guid.NewGuid() };
        var targetObservation = PrivateObservation(42, "target-spotify", "Everything Goes On", target.Id);
        var ytObservation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = 42, SourceType = "youtube", ExternalId = "yt-desc",
            InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Matched,
            Title = "MORTALS FUNK REMIX // Victory Royale B**ch!", Artist = "MrMoMMusic", TrackId = ytTrack.Id, DurationSeconds = 146,
            PrivateInputJson = """{"OriginalTitle":"MORTALS FUNK REMIX // Victory Royale B**ch!","ChannelTitle":"MrMoMMusic","Description":"LXNGVX, Warriyo - Mortals Funk Remix"}"""
        };
        var otherObservation = PrivateObservation(84, "other-spotify", "Mortals Funk Remix", otherTrack.Id);
        otherObservation.Artist = "LXNGVX, Warriyo";
        otherObservation.DurationSeconds = 146;
        observations.AddRange([targetObservation, ytObservation, otherObservation]);
        db.AddRange(target, ytTrack, otherTrack, targetObservation, ytObservation, otherObservation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var resolver = new TrackIdentityResolver(db);
        var batch = resolver.CreateOwnerBatch(42);

        await AssertMatchesExhaustiveScoringAsync(db, resolver, batch,
            new TrackIdentityQuery("youtube", "new-yt-1", "Everything Goes On", "Porter Robinson", 180, OwnerUserId: 42),
            observations, targetObservation);

        await AssertMatchesExhaustiveScoringAsync(db, resolver, batch,
            new TrackIdentityQuery("spotify", "new-sp-2", "Mortals Funk Remix", "LXNGVX, Warriyo", 146, OwnerUserId: 42),
            observations, ytObservation);

        await AssertMatchesExhaustiveScoringAsync(db, resolver, batch,
            new TrackIdentityQuery("spotify", "new-sp-3", "Completely Distinct Melody", "Unknown Artist", 200, OwnerUserId: 42),
            observations, null);
        Assert.Equal(1, commands.LibraryReads);
    }

    [Theory]
    [InlineData(null, TrackMatchingStatuses.NoMatch)]
    [InlineData("recording-a", TrackMatchingStatuses.Matched)]
    public async Task PrivateBatchRanksRecordingConfirmationAndDifferentTitleConsensus(
        string? queryRecordingId, string expectedStatus)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var exactTrack = new Track { Id = Guid.NewGuid() };
        var aliasTrack = new Track { Id = Guid.NewGuid() };
        var exact = PrivateObservation(42, "exact", "Golden Horizon", exactTrack.Id);
        exact.PrivateInputJson = """{"MbidRecording":"recording-a"}""";
        var spotifyAlias = PrivateObservation(42, "spotify-alias", "Zebra Quartz", aliasTrack.Id);
        spotifyAlias.PrivateInputJson = """{"Isrc":"USABC1234567","MbidRecording":"recording-a"}""";
        var youtubeAlias = PrivateObservation(42, "youtube-alias", "Velvet Nymph", aliasTrack.Id);
        youtubeAlias.SourceType = "youtube";
        youtubeAlias.PrivateInputJson = """{"Isrc":"US-ABC-12-34567","MbidRecording":"recording-a"}""";
        db.AddRange(TestUserFactory.Create(42, "consensus-owner@example.test"), exactTrack, aliasTrack,
            exact, spotifyAlias, youtubeAlias);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var resolver = new TrackIdentityResolver(db);
        var query = new TrackIdentityQuery("spotify", "new", "Golden Horizon", "Porter Robinson", 180,
            MusicBrainzRecordingId: queryRecordingId, OwnerUserId: 42);
        var assessment = await AssertMatchesExhaustiveScoringAsync(db, resolver, resolver.CreateOwnerBatch(42),
            query, [exact, spotifyAlias, youtubeAlias], queryRecordingId is null ? null : exact);
        Assert.Equal(expectedStatus, assessment.Decision.MatchStatus);
        Assert.Equal(queryRecordingId is not null, assessment.Ranked[0].HasConfirmedRecordingIdentity);
        Assert.All(assessment.Ranked.Skip(1), result =>
        {
            Assert.Equal(0.45m, result.Score);
            Assert.True(result.IsAutoMatchEligible);
            Assert.False(result.HasConfirmedRecordingIdentity);
        });
        Assert.Equal(3, assessment.Ranked.Count);
    }

    [Fact]
    public async Task PrivateBatchUsesEarlyRefreshAndReevaluatesConsensusAfterStatusChanges()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var commands = new ObservationReads();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).AddInterceptors(commands).Options);
        await db.Database.EnsureCreatedAsync();
        var track = new Track { Id = Guid.NewGuid() };
        var exact = PrivateObservation(42, "exact", "Golden Horizon", track.Id);
        exact.PrivateInputJson = """{"Isrc":"USABC1234567"}""";
        var near = PrivateObservation(42, "near", "Golden Horizon Theme", track.Id);
        var alias = PrivateObservation(42, "alias", "Zebra Quartz", track.Id);
        alias.SourceType = "youtube";
        alias.PrivateInputJson = exact.PrivateInputJson;
        db.AddRange(TestUserFactory.Create(42, "refresh-owner@example.test"), track, exact, near, alias);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var resolver = new TrackIdentityResolver(db);
        var batch = resolver.CreateOwnerBatch(42);
        var query = new TrackIdentityQuery("spotify", "new", "Golden Horizon", "Porter Robinson", 180, OwnerUserId: 42);
        TrackObservation[] observations = [exact, near, alias];
        db.Attach(alias);
        alias.MatchStatus = TrackMatchingStatuses.NotMusic;
        batch.Refresh(alias);
        var ambiguous = await AssertMatchesExhaustiveScoringAsync(db, resolver, batch, query, observations, null);
        Assert.Equal(TrackMatchingStatuses.Ambiguous, ambiguous.Decision.MatchStatus);

        alias.MatchStatus = TrackMatchingStatuses.Matched;
        batch.Refresh(alias);
        var matched = await AssertMatchesExhaustiveScoringAsync(db, resolver, batch, query, observations, exact);
        Assert.Equal(TrackMatchingStatuses.Matched, matched.Decision.MatchStatus);

        alias.MatchStatus = TrackMatchingStatuses.Pending;
        batch.Refresh(alias);
        await AssertMatchesExhaustiveScoringAsync(db, resolver, batch, query, observations, exact);

        ObservationInput.RecordMatch(alias, new(ObservationMatchKind.Invalidated));
        batch.Refresh(alias);
        var invalidated = await AssertMatchesExhaustiveScoringAsync(db, resolver, batch, query, observations, null);
        Assert.Equal(TrackMatchingStatuses.Ambiguous, invalidated.Decision.MatchStatus);

        db.Attach(near);
        near.MatchStatus = TrackMatchingStatuses.NotMusic;
        batch.Refresh(near);
        await AssertMatchesExhaustiveScoringAsync(db, resolver, batch, query, observations, exact);
        Assert.Equal(1, commands.LibraryReads);
    }

    [Fact]
    public async Task MatchingWorkerWakesPromptlyWhenWorkIsEnqueued()
    {
        var connectionString = $"Data Source=wake-test-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        var wakeProbe = new WakeProbe();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString).AddInterceptors(wakeProbe))
            .AddSingleton(TimeProvider.System)
            .AddScoped<TrackMatchQueue>()
            .BuildServiceProvider();
        await using (var scope = services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(TestUserFactory.Create(42, "wake-owner@example.test"));
            await db.SaveChangesAsync();
        }

        // Use real TimeProvider.System (15s EmptyQueueDelay) so only the wake signal can finish quickly.
        using var worker = new TrackMatchingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            new MusicBrainzRequestGate(TimeProvider.System), TimeProvider.System,
            Options.Create(new TrackMatchingOptions()), NullLogger<TrackMatchingWorker>.Instance);
        await worker.StartAsync(default);
        try
        {
            await wakeProbe.FirstIdlePoll.Task.WaitAsync(TimeSpan.FromSeconds(5));
            wakeProbe.ArmAfterIdle();

            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var obs = new TrackObservation
                {
                    Id = Guid.NewGuid(), OwnerUserId = 42, SourceType = "youtube", ExternalId = "wake-video",
                    InputKind = ObservationInputKind.Private, MatchStatus = TrackMatchingStatuses.Pending,
                    Title = "Wake Song", Artist = "Wake Artist"
                };
                db.TrackObservations.Add(obs);
                await db.SaveChangesAsync();
                await scope.ServiceProvider.GetRequiredService<TrackMatchQueue>().EnqueueAsync(obs.Id, default);
                await db.SaveChangesAsync();
            }

            // Must wake far faster than the 15s EmptyQueueDelay.
            await wakeProbe.WokeAfterEnqueue.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            await worker.StopAsync(default);
        }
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

    private static async Task<TrackMatchAssessment> AssertMatchesExhaustiveScoringAsync(
        ApplicationDbContext db, TrackIdentityResolver resolver, TrackIdentityResolver.OwnerObservationBatch batch,
        TrackIdentityQuery query, IEnumerable<TrackObservation> observations, TrackObservation? expected)
    {
        var ownerId = query.OwnerUserId!.Value;
        var queryInput = new ObservationInput
        {
            SourceType = query.SourceType, ExternalId = query.ExternalId, Title = query.Title,
            Artist = query.Artist, DurationSeconds = query.DurationSeconds,
            Metadata = new() { Isrc = query.Isrc, MbidRecording = query.MusicBrainzRecordingId }
        };
        var reuse = new ProviderRecordingAssociations(db);
        var candidates = new List<TrackMatchSearchCandidate>();
        foreach (var observation in observations)
        {
            if (await reuse.CanReuseObservationResultAsync(observation, ownerId, default)
                && ObservationInput.Read(observation, ownerId, DateTimeOffset.UtcNow) is { } input)
                candidates.Add(TrackIdentityResolver.ToSearchCandidate(input));
        }

        var exhaustive = TrackMatchDecisionEngine.Evaluate(queryInput, candidates, new TrackMatchingOptions());
        Assert.Equal(expected?.ExternalId, exhaustive.Decision.AcceptedCandidate?.Candidate.ExternalId);
        var actual = await resolver.ResolveExistingAsync(query, default, batch);
        Assert.Equal(expected?.TrackId, actual?.Track.Id);
        Assert.Equal(expected?.Id, actual?.SupportingObservationId);
        return exhaustive;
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

    private sealed class WakeProbe : DbCommandInterceptor
    {
        private volatile bool _armed;
        public TaskCompletionSource FirstIdlePoll { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WokeAfterEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ArmAfterIdle() => _armed = true;

        public override InterceptionResult DataReaderDisposing(
            DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
        {
            if (command.CommandText.Contains("FROM \"TrackMatchQueueItems\"", StringComparison.Ordinal)
                && command.CommandText.Contains("ORDER BY", StringComparison.Ordinal))
            {
                if (_armed) WokeAfterEnqueue.TrySetResult();
                else FirstIdlePoll.TrySetResult();
            }
            return result;
        }
    }
}
