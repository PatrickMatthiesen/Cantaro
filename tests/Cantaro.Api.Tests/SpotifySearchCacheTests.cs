using Cantaro.Api.Services;
using Cantaro.Api.Data;
using Cantaro.Api.Configuration;
using Cantaro.Api.Models;
using Cantaro.Api.Services.Spotify;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifySearchCacheTests
{
    [Fact]
    public async Task DifferentMatchingWorkersReuseCatalogueResultsEvenDuringCooldownWithoutTokenRequests()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var services = fixture.NewServices();
        var store = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), fixture.Clock);
        var handler = new CatalogHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var options = Options.Create(new SpotifyOptions { ClientId = "test-client", ClientSecret = "test-secret" });
        async Task<string> SearchWithFreshWorker(bool cooldownActive)
        {
            var cooldown = new SpotifyCooldown(TimeProvider.System);
            if (cooldownActive) cooldown.Record(new RetryConditionHeaderValue(TimeSpan.FromHours(24)));
            var api = new SpotifyApiClient(http, options, new SpotifyRetryDelay(), cooldown);
            var tokens = new SpotifyCatalogTokenProvider(api, options, TimeProvider.System, new SpotifyCatalogTokenCache());
            var provider = new SpotifySearchProvider(api, tokens, searchCache: fixture.Cache(),
                catalogAcquisition: new ProviderCatalogAcquisition(store, api, tokens, fixture.Clock));
            var results = await provider.SearchAsync(new ObservationInput {
                 SourceType = "youtube", ExternalId = Guid.NewGuid().ToString(),
                Title = "Heaven", Artist = "Rival", DurationSeconds = 253,
             }, default);
            return Assert.Single(results).ExternalId;
        }
        Assert.Equal("spotify-id", await SearchWithFreshWorker(false));
        var item = await store.FindAsync("spotify", "spotify-id", default);
        var artist = Assert.Single(ProviderCatalogPolicy.ReadFacts(item, fixture.Clock.Now)!.ArtistCredits);
        Assert.Equal("https://images/rival", artist.ArtworkUrl);
        Assert.Null(artist.RawMetadata);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
        Assert.Equal("spotify-id", await SearchWithFreshWorker(true));
        var cached = await store.FindAsync("spotify", "spotify-id", default);
        Assert.Equal(item!.RevalidateAfter, cached!.RevalidateAfter);
        Assert.Equal(item.Revision, cached.Revision);
        Assert.Equal(1, handler.SearchRequests);
        Assert.Equal(1, handler.TokenRequests);
        Assert.Equal(1, handler.ArtistRequests);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("expired", false)]
    [InlineData("locked", false)]
    [InlineData("missing", true)]
    [InlineData("expired", true)]
    [InlineData("locked", true)]
    public async Task CachedSearch_BoundsPendingOptionalTokenWorkButPropagatesCallerCancellation(
        string tokenState, bool cancelCaller)
    {
        await using var fixture = await Fixture.CreateAsync();
        var tracks = new[] { Tracks[0] with
        {
            ArtistIdentities = [new()
            {
                Provider = "spotify", ExternalId = "rival", Name = "Rival",
                ProfileUrl = "https://open.spotify.com/artist/rival"
            }]
        } };
        await fixture.Cache().GetOrSearchAsync("track:\"Heaven\" artist:\"Rival\"", 10,
            _ => Task.FromResult<IReadOnlyList<SpotifyTrackSnapshot>>(tracks), default);

        var handler = new RateLimitedTokenHandler();
        using var http = new HttpClient(handler);
        var retry = new PendingRetryDelay();
        var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
        var api = new SpotifyApiClient(http, options, retry, new SpotifyCooldown(TimeProvider.System));
        var tokenCache = new SpotifyCatalogTokenCache();
        if (tokenState == "expired")
        {
            tokenCache.AccessToken = "expired-token";
            tokenCache.ExpiresAt = fixture.Clock.Now.AddMinutes(-1);
        }
        var tokens = new SpotifyCatalogTokenProvider(api, options, fixture.Clock, tokenCache);
        var deadline = new ManualDeadlineTimeProvider();
        var provider = new SpotifySearchProvider(api, tokens, searchCache: fixture.Cache(), timeProvider: deadline);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var refreshOwner = new CancellationTokenSource();
        Task<string?>? otherRefresh = null;
        try
        {
            if (tokenState == "locked")
            {
                // Another worker holds the refresh semaphore throughout its retry delay.
                otherRefresh = tokens.GetAccessTokenAsync(refreshOwner.Token);
                Assert.Equal(TimeSpan.FromHours(1), await retry.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            }

            var search = provider.SearchAsync(CachedObservation(), caller.Token);
            await deadline.Scheduled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TimeSpan.FromHours(1), await retry.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(search.IsCompleted);
            Assert.Equal(0, tokenCache.RefreshGate.CurrentCount);
            Assert.False(retry.Pending!.IsCompleted);

            if (cancelCaller)
            {
                caller.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                // Fire the actual configured optional deadline, without advancing
                // the caller's deadline or waiting an hour for Retry-After.
                deadline.Expire();
                var candidate = Assert.Single(await search.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.False(caller.IsCancellationRequested);
                Assert.Equal("spotify-id", candidate.ExternalId);
                Assert.Equal(["Rival"], candidate.ArtistCredits);
                var credit = Assert.Single(candidate.ArtistIdentities);
                Assert.Equal("rival", credit.ExternalId);
                Assert.Equal("https://open.spotify.com/artist/rival", credit.ProfileUrl);
                Assert.Null(credit.ArtworkUrl);
            }

            Assert.Equal(1, handler.Requests);
            if (otherRefresh is not null)
            {
                Assert.False(otherRefresh.IsCompleted);
                Assert.False(retry.Pending.IsCompleted);
                Assert.Equal(0, tokenCache.RefreshGate.CurrentCount);
            }
            else
            {
                Assert.True(retry.Pending.IsCanceled);
                Assert.Equal(1, tokenCache.RefreshGate.CurrentCount);
            }
        }
        finally
        {
            caller.Cancel();
            refreshOwner.Cancel();
            if (otherRefresh is not null)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => otherRefresh);
        }
        Assert.Equal(1, tokenCache.RefreshGate.CurrentCount);
    }

    [Fact]
    public async Task UncachedSearch_RequiredTokenStillWaitsForCallerCancellation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var handler = new RateLimitedTokenHandler();
        using var http = new HttpClient(handler);
        var retry = new PendingRetryDelay();
        var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
        var api = new SpotifyApiClient(http, options, retry, new SpotifyCooldown(TimeProvider.System));
        var tokens = new SpotifyCatalogTokenProvider(api, options, fixture.Clock, new SpotifyCatalogTokenCache());
        var deadline = new ManualDeadlineTimeProvider();
        var provider = new SpotifySearchProvider(api, tokens, searchCache: fixture.Cache(), timeProvider: deadline);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var search = provider.SearchAsync(CachedObservation(), caller.Token);
            Assert.Equal(TimeSpan.FromHours(1), await retry.Started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(search.IsCompleted);
            Assert.False(deadline.Scheduled.Task.IsCompleted);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => search.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, handler.Requests);
        }
        finally { caller.Cancel(); }
    }

    private static ObservationInput CachedObservation() => new()
    {
        SourceType = "youtube", ExternalId = "video", Title = "Heaven", Artist = "Rival",
        DurationSeconds = 253,
    };

    [Fact]
    public async Task CompletedQueriesSurviveServiceRestartAndAreSharedAcrossWorkers()
    {
        await using var fixture = await Fixture.CreateAsync();
        var sends = 0;
        Task<IReadOnlyList<SpotifyTrackSnapshot>> Search(CancellationToken _) { sends++; return Task.FromResult(Tracks); }
        var first = await fixture.Cache().GetOrSearchAsync("track:Heaven artist:Rival", 10, Search, default);
        // A new DI container and cache instance still reuse the database result.
        await using var restarted = fixture.NewServices();
        var cache = new SpotifySearchCache(restarted.GetRequiredService<IServiceScopeFactory>(), fixture.Clock);
        var second = await cache.GetOrSearchAsync("track:Heaven artist:Rival", 10, Search, default);
        Assert.Equal(1, sends);
        Assert.Equal(first.Single().Id, second.Single().Id);
        Assert.Equal(Tracks.Single().ArtistNames, second.Single().ArtistNames);
    }

    [Fact]
    public async Task ConcurrentWorkersSendOneSearch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        async Task<IReadOnlyList<SpotifyTrackSnapshot>> Search(CancellationToken _)
        {
            Interlocked.Increment(ref sends);
            started.TrySetResult();
            await release.Task;
            return Tracks;
        }
        var first = fixture.Cache().GetOrSearchAsync("shared-query", 10, Search, default);
        await started.Task;
        var second = fixture.Cache().GetOrSearchAsync("shared-query", 10, Search, default);
        release.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 7)]
    public async Task SuccessfulResultsExpireWithoutRepeatedRequestsBeforeExpiry(bool empty, int days)
    {
        await using var fixture = await Fixture.CreateAsync();
        var sends = 0;
        Task<IReadOnlyList<SpotifyTrackSnapshot>> Search(CancellationToken _)
        { sends++; return Task.FromResult(empty ? (IReadOnlyList<SpotifyTrackSnapshot>)[] : Tracks); }
        await fixture.Cache().GetOrSearchAsync("query", 10, Search, default);
        fixture.Clock.Now += TimeSpan.FromDays(days) - TimeSpan.FromSeconds(1);
        await fixture.Cache().GetOrSearchAsync("query", 10, Search, default);
        Assert.Equal(1, sends);
        fixture.Clock.Now += TimeSpan.FromSeconds(2);
        await fixture.Cache().GetOrSearchAsync("query", 10, Search, default);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task FailedAndCancelledSearchesAreNotRecordedAsNoMatch()
    {
        await using var fixture = await Fixture.CreateAsync();
        var cache = fixture.Cache();
        await Assert.ThrowsAsync<HttpRequestException>(() => cache.GetOrSearchAsync("query", 10,
            _ => throw new HttpRequestException("429"), default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetOrSearchAsync("query", 10,
            _ => throw new OperationCanceledException(), default));
        var sends = 0;
        var result = await cache.GetOrSearchAsync("query", 10,
            _ => { sends++; return Task.FromResult(Tracks); }, default);
        Assert.Equal(1, sends);
        Assert.Single(result);
    }

    [Fact]
    public async Task CancellationAfterSuccessfulResponseStillRetainsTheCompletedQuery()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Cache().GetOrSearchAsync("query", 10,
            _ => { cancellation.Cancel(); return Task.FromResult(Tracks); }, cancellation.Token));
        var result = await fixture.Cache().GetOrSearchAsync("query", 10,
            _ => throw new InvalidOperationException("Completed search must not repeat"), default);
        Assert.Single(result);
    }

    [Fact]
    public async Task ExpiredUnrelatedQueriesAreRemovedDuringRefresh()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Cache().GetOrSearchAsync("old query", 10, _ => Task.FromResult(Tracks), default);
        fixture.Clock.Now += TimeSpan.FromDays(8);
        await fixture.Cache().GetOrSearchAsync("new query", 10, _ => Task.FromResult(Tracks), default);
        await using var services = fixture.NewServices();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.SpotifySearchCacheEntries.CountAsync());
    }

    [Fact]
    public async Task RestartAfterLaterQueryFailsReusesEarlierCompletedQuery()
    {
        await using var fixture = await Fixture.CreateAsync();
        var sends = 0;
        Task<IReadOnlyList<SpotifyTrackSnapshot>> Empty(CancellationToken _) { sends++; return Task.FromResult<IReadOnlyList<SpotifyTrackSnapshot>>([]); }
        await fixture.Cache().GetOrSearchAsync("first hypothesis", 10, Empty, default);
        await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Cache().GetOrSearchAsync("second hypothesis", 10,
            _ => throw new HttpRequestException("quota"), default));
        await fixture.Cache().GetOrSearchAsync("first hypothesis", 10, Empty, default);
        await fixture.Cache().GetOrSearchAsync("second hypothesis", 10, Empty, default);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task DifferentQueriesAndResultLimitsDoNotShareResults()
    {
        await using var fixture = await Fixture.CreateAsync();
        var sends = 0;
        Task<IReadOnlyList<SpotifyTrackSnapshot>> Search(CancellationToken _) { sends++; return Task.FromResult(Tracks); }
        await fixture.Cache().GetOrSearchAsync("original", 10, Search, default);
        await fixture.Cache().GetOrSearchAsync("remix", 10, Search, default);
        await fixture.Cache().GetOrSearchAsync("original", 20, Search, default);
        Assert.Equal(3, sends);
    }

    private static readonly IReadOnlyList<SpotifyTrackSnapshot> Tracks =
    [new("spotify-id", "Heaven", "Rival", ["Rival"], null, null,
        "https://open.spotify.com/track/spotify-id", null, null, 253, null, 0)];

    private sealed class CatalogHandler : HttpMessageHandler
    {
        public int SearchRequests { get; private set; }
        public int TokenRequests { get; private set; }
        public int ArtistRequests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string json;
            if (request.RequestUri!.AbsolutePath == "/api/token")
            {
                TokenRequests++;
                json = """{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}""";
            }
            else if (request.RequestUri.AbsolutePath == "/v1/artists/rival")
            {
                ArtistRequests++;
                json = """{"id":"rival","name":"Rival","images":[{"url":"https://images/rival"}]}""";
            }
            else
            {
                Assert.Equal("/v1/search", request.RequestUri.AbsolutePath);
                SearchRequests++;
                json = """{"tracks":{"items":[{"type":"track","id":"spotify-id","name":"Heaven","duration_ms":253000,"artists":[{"id":"rival","name":"Rival"}]}]}}""";
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class RateLimitedTokenHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("https://accounts.spotify.com/api/token", request.RequestUri!.AbsoluteUri);
            Requests++;
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return Task.FromResult(response);
        }
    }

    private sealed class PendingRetryDelay : ISpotifyRetryDelay
    {
        public TaskCompletionSource<TimeSpan> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Pending { get; private set; }
        public Task DelayAsync(TimeSpan delay, CancellationToken ct)
        {
            Pending = Task.Delay(delay, ct);
            Started.TrySetResult(delay);
            return Pending;
        }
    }

    // Only the optional deadline uses this clock. Fire its timer once the real
    // token retry or semaphore wait is pending, independently of the caller.
    private sealed class ManualDeadlineTimeProvider : TimeProvider
    {
        public TaskCompletionSource Scheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Action? _expire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(5), dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            _expire = () => callback(state);
            Scheduled.SetResult();
            return new DeadlineTimer(() => _expire = null);
        }
        public void Expire() => Assert.IsType<Action>(_expire)();

        private sealed class DeadlineTimer(Action dispose) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => dispose();
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [PostgresFact]
    public async Task PersistsAndRefreshesOnPostgresEvenIfExpiryCleanupRemovedItsRow()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(schema.Db.Database.GetConnectionString()));
        await using var provider = services.BuildServiceProvider();
        SpotifySearchCache Cache() => new(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        IReadOnlyList<SpotifyTrackSnapshot> tracks = [new("id", "Song", "Artist", ["Artist"], null, null,
            "https://open.spotify.com/track/id", null, null, 180, null, 0)];
        var requests = 0;
        Task<IReadOnlyList<SpotifyTrackSnapshot>> Search(CancellationToken _) { requests++; return Task.FromResult(tracks); }

        await Cache().GetOrSearchAsync("query", 10, Search, default);
        var reused = await Cache().GetOrSearchAsync("query", 10, Search, default);
        Assert.Equal("id", Assert.Single(reused).Id);
        Assert.Equal(1, requests);
        await schema.Db.SpotifySearchCacheEntries.ExecuteUpdateAsync(setters =>
            setters.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddDays(-1)));

        await Cache().GetOrSearchAsync("query", 10, async ct =>
        {
            // Another process prunes the expired row while this query refreshes.
            await schema.Db.SpotifySearchCacheEntries.ExecuteDeleteAsync(ct);
            return await Search(ct);
        }, default);
        Assert.Equal(2, requests);
        Assert.Equal(1, await schema.Db.SpotifySearchCacheEntries.CountAsync());
        await Cache().GetOrSearchAsync("query", 10, Search, default);
        Assert.Equal(2, requests);
    }

    private sealed class Fixture(string connectionString, SqliteConnection sentinel, ServiceProvider services) : IAsyncDisposable
    {
        public Clock Clock { get; } = new();
        public SpotifySearchCache Cache() => new(services.GetRequiredService<IServiceScopeFactory>(), Clock);
        public ServiceProvider NewServices() => CreateServices(connectionString);

        private static ServiceProvider CreateServices(string connectionString)
            => new ServiceCollection().AddDbContext<ApplicationDbContext>(options => options.UseSqlite(connectionString))
                .BuildServiceProvider();

        public static async Task<Fixture> CreateAsync()
        {
            var connectionString = $"Data Source=cantaro-search-cache-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var sentinel = new SqliteConnection(connectionString);
            await sentinel.OpenAsync();
            var services = CreateServices(connectionString);
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
            return new Fixture(connectionString, sentinel, services);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            await sentinel.DisposeAsync();
        }
    }
}
