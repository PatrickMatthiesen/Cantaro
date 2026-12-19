using System.Net.Http.Headers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services.Spotify;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyCooldownTests
{
    [PostgresFact]
    public async Task AcquireAsync_IndicatesWhenSuccessfulRequestMustResetSharedHistory()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var services = new ServiceCollection()
            .AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(schema.Db.Database.GetConnectionString()))
            .BuildServiceProvider();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var first = new SpotifyCooldown(services.GetRequiredService<IServiceScopeFactory>(), time,
            Options.Create(new SpotifyRequestGateOptions()));
        var second = new SpotifyCooldown(services.GetRequiredService<IServiceScopeFactory>(), time,
            Options.Create(new SpotifyRequestGateOptions()));

        Assert.False(await first.AcquireAsync(default));
        var limit = await first.RecordAsync(null, "RATE_LIMITED", default);
        Assert.True(limit.Persisted);
        await Assert.ThrowsAsync<Cantaro.Api.Services.PlatformApiException>(() => second.AcquireAsync(default));

        time.Advance(limit.RetryAfter);
        Assert.True(await second.AcquireAsync(default));
        await second.RecordSuccessAsync(default);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await first.AcquireAsync(default));
    }

    [Fact]
    public async Task RecordAsync_PersistsExplicitCooldownAcrossInstances_AndAcquireFailsFast()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var first = fixture.CreateGate();
        var expectedDeadline = DateTimeOffset.UtcNow.AddHours(3);

        var result = await first.RecordAsync(
            new RetryConditionHeaderValue(expectedDeadline),
            "RATE_LIMITED",
            CancellationToken.None);

        Assert.True(Math.Abs((result.NotBefore - expectedDeadline).TotalSeconds) < 1);
        Assert.InRange(result.RetryAfter, TimeSpan.FromHours(3) - TimeSpan.FromSeconds(1), TimeSpan.FromHours(3));

        var second = fixture.CreateGate();
        Assert.Equal(result.NotBefore, await second.GetNotBeforeAsync(CancellationToken.None));
        var exception = await Assert.ThrowsAsync<Cantaro.Api.Services.PlatformApiException>(
            () => second.AcquireAsync(CancellationToken.None));
        Assert.Equal("spotify_rate_limited", exception.Code);
        Assert.Equal(429, exception.StatusCode);
        Assert.True(exception.RetryAfter > TimeSpan.FromHours(2));
    }

    [Fact]
    public async Task RecordAsync_StorageFailureStillBlocksThisInstanceForKnownRetryAfter()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var gate = new SpotifyCooldown(
            provider.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            Options.Create(new SpotifyRequestGateOptions()));

        var result = await gate.RecordAsync(
            new RetryConditionHeaderValue(TimeSpan.FromHours(3)),
            "RATE_LIMITED",
            CancellationToken.None);

        Assert.False(result.Persisted);
        Assert.True(result.RetryAfter > TimeSpan.FromHours(2));
        var exception = await Assert.ThrowsAsync<Cantaro.Api.Services.PlatformApiException>(
            () => gate.AcquireAsync(CancellationToken.None));
        Assert.Equal("spotify_rate_limited", exception.Code);
        Assert.True(exception.RetryAfter > TimeSpan.FromHours(2));
    }

    [Fact]
    public async Task RecordAsync_UsesIncreasingFallbackForMissingZeroAndPastRetryAfter()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var gate = fixture.CreateGate();

        var missing = await gate.RecordAsync(null, "RATE_LIMITED", CancellationToken.None);
        var zero = await gate.RecordAsync(new RetryConditionHeaderValue(TimeSpan.Zero), "RATE_LIMITED", CancellationToken.None);
        var past = await gate.RecordAsync(
            new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-2)),
            "RATE_LIMITED",
            CancellationToken.None);

        Assert.InRange(missing.RetryAfter, TimeSpan.FromSeconds(30) - TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30));
        Assert.Equal(1, missing.FallbackCount);
        Assert.Equal(2, zero.FallbackCount);
        Assert.InRange(zero.RetryAfter, TimeSpan.FromMinutes(1) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Assert.Equal(3, past.FallbackCount);
        Assert.InRange(past.RetryAfter, TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task RecordAsync_UsesSeparateQuotaFallbackAndNeverShortensExistingDeadline()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var gate = fixture.CreateGate();

        var ordinary = await gate.RecordAsync(
            new RetryConditionHeaderValue(TimeSpan.FromHours(2)), "RATE_LIMITED", CancellationToken.None);
        var quota = await gate.RecordAsync(null, "QUOTA_EXCEEDED", CancellationToken.None);

        Assert.Equal(1, quota.FallbackCount);
        Assert.False(quota.IsQuotaExceeded); // The ordinary two-hour deadline remains the active one.
        Assert.Equal(ordinary.NotBefore, quota.NotBefore);
        Assert.InRange(quota.RetryAfter, TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1), TimeSpan.FromHours(2));
    }

    [Fact]
    public async Task RecordAsync_CapsFallbackAtOneHourButHonorsLongerExplicitRetryAfter()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        var gate = fixture.CreateGate(new SpotifyRequestGateOptions(), clock);
        SpotifyCooldownResult? result = null;

        for (var i = 0; i < 9; i++)
            result = await gate.RecordAsync(null, "RATE_LIMITED", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(9, result.FallbackCount);
        Assert.Equal(TimeSpan.FromHours(1), result.RetryAfter);

        var explicitDelay = await gate.RecordAsync(
            new RetryConditionHeaderValue(TimeSpan.FromHours(3)),
            "RATE_LIMITED",
            CancellationToken.None);

        Assert.Equal(TimeSpan.FromHours(3), explicitDelay.RetryAfter);
    }

    [Fact]
    public async Task RecordSuccess_ResetsNormalFallbackAfterCooldownButPreservesQuotaUntilQuietPeriod()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        var gate = fixture.CreateGate(new SpotifyRequestGateOptions(), clock);
        await gate.RecordAsync(null, "RATE_LIMITED", CancellationToken.None);
        await gate.RecordAsync(null, "QUOTA_EXCEEDED", CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(6));

        await gate.RecordSuccessAsync(CancellationToken.None);
        await using (var scope = fixture.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var state = await db.SpotifyApiGateStates.SingleAsync();
            Assert.Equal(0, state.NormalMissingRetryAfterCount);
            Assert.Null(state.NormalLastRateLimitAt);
            Assert.Equal(1, state.QuotaMissingRetryAfterCount);
            Assert.NotNull(state.QuotaLastRateLimitAt);
        }

        var nextNormal = await gate.RecordAsync(null, "RATE_LIMITED", CancellationToken.None);
        var nextQuota = await gate.RecordAsync(null, "QUOTA_EXCEEDED", CancellationToken.None);
        Assert.Equal(1, nextNormal.FallbackCount);
        Assert.Equal(2, nextQuota.FallbackCount);

        clock.Advance(TimeSpan.FromHours(24));
        var afterQuietPeriod = await gate.RecordAsync(null, "QUOTA_EXCEEDED", CancellationToken.None);
        Assert.Equal(1, afterQuietPeriod.FallbackCount);
    }

    [Fact]
    public async Task RecordSuccess_DoesNotClearAnActiveCooldownOrQuotaFallbackHistory()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var gate = fixture.CreateGate();
        await gate.RecordAsync(null, "QUOTA_EXCEEDED", CancellationToken.None);

        await gate.RecordSuccessAsync(CancellationToken.None);

        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var state = await db.SpotifyApiGateStates.SingleAsync();
        Assert.Equal(1, state.QuotaMissingRetryAfterCount);
        Assert.True(state.NotBefore > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task AcquireAsync_PacesConcurrentInstancesUsingTheSharedDatabase()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var options = new SpotifyRequestGateOptions { RequestInterval = TimeSpan.FromMilliseconds(50) };
        var clock = new PacingClock();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = fixture.CreateGate(options, clock);
        var second = fixture.CreateGate(options, clock);

        await first.AcquireAsync(timeout.Token);
        var secondRequest = second.AcquireAsync(timeout.Token);
        Assert.Equal(options.RequestInterval, await clock.TimerScheduled.Task.WaitAsync(timeout.Token));
        Assert.False(secondRequest.IsCompleted);

        clock.Advance(options.RequestInterval);
        await secondRequest.WaitAsync(timeout.Token);
        await using var scope = fixture.Services.CreateAsyncScope();
        var state = await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SpotifyApiGateStates.SingleAsync();
        Assert.Equal(clock.GetUtcNow() + options.RequestInterval, state.NextRequestAt);
    }

    [Fact]
    public async Task AcquireAsync_RechecksCooldownAfterWaitingForPacingSlot()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var options = new SpotifyRequestGateOptions { RequestInterval = TimeSpan.FromSeconds(1) };
        var clock = new PacingClock();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = fixture.CreateGate(options, clock);
        var queued = fixture.CreateGate(options, clock);
        var rateLimited = fixture.CreateGate(options, clock);
        await first.AcquireAsync(timeout.Token);

        var queuedRequest = queued.AcquireAsync(timeout.Token);
        var delay = await clock.TimerScheduled.Task.WaitAsync(timeout.Token);
        await rateLimited.RecordAsync(
            new RetryConditionHeaderValue(TimeSpan.FromMinutes(10)),
            "RATE_LIMITED",
            timeout.Token);
        clock.Advance(delay);
        var exception = await Assert.ThrowsAsync<Cantaro.Api.Services.PlatformApiException>(
            () => queuedRequest.WaitAsync(timeout.Token));
        Assert.Equal("spotify_rate_limited", exception.Code);
        Assert.True(exception.RetryAfter > TimeSpan.FromMinutes(9));
    }

    [Fact]
    public async Task AcquireRecordAndRecordSuccess_EachUseSingleServiceScopePerAttempt()
    {
        await using var fixture = await GateFixture.CreateAsync();
        var countingScopes = new CountingScopeFactory(fixture.Services.GetRequiredService<IServiceScopeFactory>());
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
        var gate = new SpotifyCooldown(countingScopes, clock, Options.Create(new SpotifyRequestGateOptions
        {
            RequestInterval = TimeSpan.FromSeconds(1)
        }));

        var needsSuccess = await gate.AcquireAsync(CancellationToken.None);
        Assert.False(needsSuccess);
        Assert.Equal(1, countingScopes.ScopeCount);

        countingScopes.Reset();
        await gate.RecordAsync(null, "RATE_LIMITED", CancellationToken.None);
        Assert.Equal(1, countingScopes.ScopeCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        countingScopes.Reset();
        Assert.True(await gate.AcquireAsync(CancellationToken.None));
        Assert.Equal(1, countingScopes.ScopeCount);

        countingScopes.Reset();
        await gate.RecordSuccessAsync(CancellationToken.None);
        Assert.Equal(1, countingScopes.ScopeCount);
    }

    private sealed class CountingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _scopeCount;
        public int ScopeCount => Volatile.Read(ref _scopeCount);
        public void Reset() => Interlocked.Exchange(ref _scopeCount, 0);
        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _scopeCount);
            return inner.CreateScope();
        }
    }

    private sealed class PacingClock : FakeTimeProvider
    {
        public TaskCompletionSource<TimeSpan> TimerScheduled { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            TimerScheduled.TrySetResult(dueTime);
            return timer;
        }
    }

    private sealed class GateFixture(SqliteConnection keeper, ServiceProvider services) : IAsyncDisposable
    {
        public ServiceProvider Services { get; } = services;

        public SpotifyCooldown CreateGate(
            SpotifyRequestGateOptions? options = null,
            TimeProvider? timeProvider = null)
            => new(
                Services.GetRequiredService<IServiceScopeFactory>(),
                timeProvider ?? TimeProvider.System,
                Options.Create(options ?? new SpotifyRequestGateOptions()));

        public static async Task<GateFixture> CreateAsync()
        {
            var connectionString = $"Data Source=cantaro-spotify-gate-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
            var keeper = new SqliteConnection(connectionString);
            var provider = new ServiceCollection()
                .AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString))
                .BuildServiceProvider();
            var fixture = new GateFixture(keeper, provider);
            try
            {
                await keeper.OpenAsync();
                await using var scope = provider.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            await keeper.DisposeAsync();
        }
    }

}
