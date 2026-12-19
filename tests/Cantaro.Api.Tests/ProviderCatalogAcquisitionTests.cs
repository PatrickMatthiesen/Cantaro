using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Google.Apis.Http;
using Google.Apis.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class ProviderCatalogAcquisitionTests
{
    [Fact]
    public async Task SpotifyAppSearchAndExactResponsesCreateReusablePublicCatalogRecords()
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = fixture.SpotifyProvider();
        var candidates = await provider.SearchAsync(new ObservationInput
        {
            SourceType = "youtube", ExternalId = "source-video",
            Title = "Song (Live)", Artist = "Artist", }, default);
        var candidate = Assert.Single(candidates);
        Assert.NotNull(candidate.ProviderCatalogItemId);
        Assert.NotNull(candidate.ProviderCatalogRevision);
        var item = await fixture.Store.FindAsync("spotify", "spotify-id", default);
        Assert.Equal(candidate.ProviderCatalogItemId, item!.Id);
        var facts = ProviderCatalogPolicy.ReadFacts(item, DateTimeOffset.UtcNow);
        Assert.Equal("Song (Live)", facts!.Title);
        Assert.Equal(TrackVersionFlags.Live, facts.VersionFlags);
        Assert.Equal(TimeSpan.FromDays(30), item.RevalidateAfter - item.VerifiedAt);
        Assert.Empty(await fixture.ReadSourcesAsync());

        var exact = await fixture.Acquisition.EnsureSpotifyAsync("exact-id", default);
        Assert.NotNull(exact);
        Assert.Equal("exact-id", exact.ExternalId);
        Assert.Equal(CatalogVisibility.Public, exact.VisibilityState);
        Assert.Equal(TrackVersionFlags.Remix,
            ProviderCatalogPolicy.ReadFacts(exact, DateTimeOffset.UtcNow)!.VersionFlags);
        Assert.Empty(await fixture.ReadSourcesAsync());
    }

    [Theory]
    [InlineData("day", 1)]
    [InlineData("month", 7)]
    [InlineData("year", 7)]
    public async Task SpotifyExactResponseUsesAlbumReleaseDateOnlyAtDayPrecision(string precision, int intervalDays)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.AlbumReleaseDate = DateTimeOffset.UtcNow.AddDays(-2).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        fixture.Handler.AlbumReleaseDatePrecision = precision;

        var item = await fixture.Acquisition.EnsureSpotifyAsync("exact-id", default);

        Assert.NotNull(item);
        Assert.Equal(TimeSpan.FromDays(intervalDays), item.RevalidateAfter - item.VerifiedAt);
        Assert.DoesNotContain(fixture.Handler.AlbumReleaseDate, item.FactsJson);
    }

    [Theory]
    [InlineData("1970-06-18", 365)]
    [InlineData("1970-06", 7)]
    [InlineData("1970", 7)]
    [InlineData(null, 7)]
    public async Task MusicBrainzRecordingResponseUsesOnlyFullFirstReleaseDates(string? date, int intervalDays)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.MusicBrainzFirstReleaseDate = date;
        using var http = new HttpClient(fixture.Handler, disposeHandler: false);
        var query = new MusicBrainzQueryClient(http, new MusicBrainzRequestGate(TimeProvider.System));

        var match = Assert.Single(await query.FindRecordingsAsync("recording:Example", 1, default));
        var item = await fixture.Acquisition.RecordMusicBrainzResponseAsync(match, default);

        Assert.Equal(TimeSpan.FromDays(intervalDays), item.RevalidateAfter - item.VerifiedAt);
        Assert.DoesNotContain("FirstReleaseDate", item.FactsJson);
    }

    [Fact]
    public async Task LegacySpotifyCachePayloadCannotMintProofOrRenewExpiredCatalogLease()
    {
        await using var fixture = await Fixture.CreateAsync();
        var oldTime = DateTimeOffset.UtcNow.AddDays(-60);
        var oldItem = new ProviderCatalogItem
        {
            SourceType = "spotify", ExternalId = "legacy-id",
            FactsJson = "{\"Title\":\"Old private-looking cache value\"}",
            VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = oldTime, RevalidateAfter = oldTime.AddDays(30),
            VisibilityState = CatalogVisibility.Public, Revision = 2
        };
        await fixture.AddCatalogItemAsync(oldItem);
        var query = "track:\"Legacy\" artist:\"Artist\"";
        var oldKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"catalog-v1\n10\n{query}")));
        await fixture.AddSearchCacheAsync(oldKey, JsonSerializer.Serialize(new[]
        {
            new SpotifyTrackSnapshot("legacy-id", "Legacy", "Artist", ["Artist"], null, null,
                "https://open.spotify.com/track/legacy-id", null, null, 100, null, 0)
        }));
        fixture.Handler.EmptySearchResults = true;

        var result = await fixture.SpotifyProvider().SearchAsync(new ObservationInput
        {
            SourceType = "youtube", ExternalId = "source-video",
            Title = "Legacy", Artist = "Artist", }, default);

        Assert.Empty(result);
        Assert.Equal(2, fixture.Handler.SearchRequests);
        var legacyPayload = JsonSerializer.Deserialize<SpotifyTrackSnapshot[]>(
            (await fixture.ReadSearchCacheAsync(oldKey))!.ResultsJson)!;
        Assert.Null(Assert.Single(legacyPayload).ProviderCatalogItemId);
        var after = await fixture.Store.FindAsync("spotify", "legacy-id", default);
        Assert.Equal(oldTime, after!.VerifiedAt);
        Assert.Equal(oldTime.AddDays(30), after.RevalidateAfter);
        Assert.Equal(2, after.Revision);
    }

    [Fact]
    public async Task SpotifySearchCacheDropsReferencesAfterCatalogWithdrawal()
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = fixture.SpotifyProvider();
        var observation = new ObservationInput
        {
            SourceType = "youtube", ExternalId = "source-video",
            Title = "Song (Live)", Artist = "Artist", };
        var first = Assert.Single(await provider.SearchAsync(observation, default));
        const string exactQuery = "track:\"Song (Live)\" artist:\"Artist\"";
        Assert.Equal([exactQuery], fixture.Handler.SearchQueries);
        var before = await fixture.Store.FindAsync("spotify", first.ExternalId, default);
        Assert.NotNull(before);
        Assert.Equal(before.Id, first.ProviderCatalogItemId);

        await fixture.Store.MarkWithdrawnAsync("spotify", first.ExternalId, default);
        fixture.Handler.EmptySearchResults = true;
        var after = await provider.SearchAsync(observation, default);

        Assert.Empty(after);
        Assert.Equal(
            [exactQuery, "track:\"Song (Live)\"", "track:\"Song\" artist:\"Artist\""],
            fixture.Handler.SearchQueries);
        var withdrawn = await fixture.Store.FindAsync("spotify", first.ExternalId, default);
        Assert.Equal(CatalogVisibility.Withdrawn, withdrawn!.VisibilityState);
        Assert.True(withdrawn.Revision > before.Revision);
        Assert.Equal(before.VerifiedAt, withdrawn.VerifiedAt);
        Assert.Null(ProviderCatalogPolicy.ReadFacts(withdrawn, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task SpotifyFallbackSearchPreservesWithdrawalUntilDirectVerification()
    {
        await using var fixture = await Fixture.CreateAsync();
        await AssertSpotifyFallbackPreservesWithdrawalAsync(fixture);
    }

    [PostgresFact]
    public async Task SpotifyFallbackSearchPreservesWithdrawalUntilDirectVerificationOnPostgres()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var fixture = Fixture.ForPostgres(schema);
        await AssertSpotifyFallbackPreservesWithdrawalAsync(fixture);
    }

    private static async Task AssertSpotifyFallbackPreservesWithdrawalAsync(Fixture fixture)
    {
        var provider = fixture.SpotifyProvider();
        var observation = new ObservationInput
        {
            SourceType = "youtube", ExternalId = "source-video",
            Title = "Song (Live)", Artist = "Artist", DurationSeconds = 123
        };
        var first = Assert.Single(await provider.SearchForPlaylistAsync(observation, default));
        const string exactQuery = "track:\"Song (Live)\" artist:\"Artist\"";
        const string fallbackQuery = "track:\"Song\" artist:\"Artist\"";
        Assert.Equal([exactQuery], fixture.Handler.SearchQueries);

        await fixture.Store.MarkWithdrawnAsync("spotify", first.ExternalId, default);
        var withdrawn = (await fixture.Store.FindAsync("spotify", first.ExternalId, default))!;
        fixture.Clock.Advance(TimeSpan.FromHours(1));
        fixture.Handler.SearchResultsQuery = fallbackQuery;
        fixture.Handler.SearchResultsJson = """
            {"tracks":{"items":[
                {"type":"track","id":"spotify-id","name":"Song (Live)","duration_ms":123000,"artists":[{"name":"Artist"}]},
                {"type":"track","id":"other-id","name":"Song (Live)","duration_ms":123000,"artists":[{"name":"Artist"}]}
            ]}}
            """;

        var result = Assert.Single(await provider.SearchForPlaylistAsync(observation, default));

        Assert.Equal("other-id", result.ExternalId);
        Assert.NotNull(result.ProviderCatalogItemId);
        Assert.Equal([exactQuery, "track:\"Song (Live)\"", fallbackQuery], fixture.Handler.SearchQueries);
        Assert.Equal(0, fixture.Handler.TrackRequests);
        var afterSearch = (await fixture.Store.FindAsync("spotify", first.ExternalId, default))!;
        Assert.Equal(CatalogVisibility.Withdrawn, afterSearch.VisibilityState);
        Assert.Equal(withdrawn.Revision, afterSearch.Revision);
        Assert.Equal(withdrawn.VerifiedAt, afterSearch.VerifiedAt);
        Assert.Equal(withdrawn.RevalidateAfter, afterSearch.RevalidateAfter);
        Assert.Equal(withdrawn.FactsJson, afterSearch.FactsJson);

        var restored = await fixture.Acquisition.EnsureSpotifyAsync(first.ExternalId, default);

        Assert.Equal(1, fixture.Handler.TrackRequests);
        Assert.NotNull(restored);
        Assert.Equal(withdrawn.Id, restored.Id);
        Assert.Equal(CatalogVisibility.Public, restored.VisibilityState);
        Assert.Equal(withdrawn.Revision + 1, restored.Revision);
        Assert.True(restored.VerifiedAt > withdrawn.VerifiedAt);
    }

    [Fact]
    public async Task CachedSearchUsesRefreshedPublicFactsWithoutSearchingOrRenewingTheLease()
    {
        await using var fixture = await Fixture.CreateAsync();
        var provider = fixture.SpotifyProvider();
        var observation = new ObservationInput { SourceType = "youtube", ExternalId = "source-video",
            Title = "Song (Live)", Artist = "Artist", };
        var first = Assert.Single(await provider.SearchAsync(observation, default));
        var original = (await fixture.Store.FindAsync("spotify", first.ExternalId, default))!;
        var facts = ProviderCatalogPolicy.ReadFacts(original, DateTimeOffset.UtcNow)!;
        var refreshed = await fixture.Store.RecordVerifiedAsync("spotify", first.ExternalId,
            CatalogVerificationMethods.SpotifyApplication, new ProviderCatalogFacts
            {
                Title = facts.Title, Artist = facts.Artist, Isrc = facts.Isrc, DurationSeconds = facts.DurationSeconds,
                ArtistCredits = facts.ArtistCredits, VersionFlags = facts.VersionFlags, ThumbnailUrl = "https://public.example/new-art.jpg"
            }, default);
        var requests = fixture.Handler.SearchRequests;
        fixture.Handler.EmptySearchResults = true;

        var current = Assert.Single(await provider.SearchAsync(observation, default));

        Assert.Equal(requests, fixture.Handler.SearchRequests);
        Assert.Equal(refreshed.Revision, current.ProviderCatalogRevision);
        var stored = (await fixture.Store.FindAsync("spotify", first.ExternalId, default))!;
        Assert.Equal(refreshed.VerifiedAt, stored.VerifiedAt);
        Assert.Equal(refreshed.RevalidateAfter, stored.RevalidateAfter);
        Assert.Equal("https://public.example/new-art.jpg", ProviderCatalogPolicy.ReadFacts(stored, DateTimeOffset.UtcNow)!.ThumbnailUrl);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedSearchRefreshesExpiredPublicFactsOnceAcrossWorkers(bool mixedResults)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.SearchResultsJson = SearchResults(fixture.Clock.GetUtcNow(), mixedResults);
        var observation = SpotifySearchObservation();
        var provider = fixture.SpotifyProvider();
        var original = await provider.SearchForPlaylistAsync(observation, default);
        Assert.Equal(mixedResults ? 3 : 1, original.Count);
        var recent = (await fixture.Store.FindAsync("spotify", "recent", default))!;
        Assert.Equal(TimeSpan.FromDays(1), recent.RevalidateAfter - recent.VerifiedAt);
        if (mixedResults)
            await fixture.Store.MarkWithdrawnAsync("spotify", "withdrawn", default);

        fixture.Clock.Advance(TimeSpan.FromDays(1));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handler.BeforeSearchResponse = async ct =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
        };
        var first = provider.SearchForPlaylistAsync(observation, deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        var second = fixture.SpotifyProvider().SearchForPlaylistAsync(observation, deadline.Token);
        release.SetResult();

        string[] expectedIds = mixedResults ? ["recent", "current"] : ["recent"];
        foreach (var candidates in await Task.WhenAll(first, second))
            Assert.Equal(expectedIds, candidates.Select(candidate => candidate.ExternalId));
        Assert.Equal(2, fixture.Handler.SearchRequests);
        var refreshed = (await fixture.Store.FindAsync("spotify", "recent", default))!;
        Assert.Equal(recent.Revision, refreshed.Revision);
        Assert.True(refreshed.RevalidateAfter > fixture.Clock.GetUtcNow());
        if (mixedResults)
        {
            var withdrawn = await fixture.Store.FindAsync("spotify", "withdrawn", default);
            Assert.Equal(CatalogVisibility.Withdrawn, withdrawn!.VisibilityState);
        }
    }

    [Fact]
    public async Task FailedCachedSearchRefreshLeavesTheQueryRetryable()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Handler.SearchResultsJson = SearchResults(fixture.Clock.GetUtcNow(), mixedResults: false);
        var observation = SpotifySearchObservation();
        var provider = fixture.SpotifyProvider();
        Assert.Single(await provider.SearchForPlaylistAsync(observation, default));
        var key = Convert.ToHexString(SHA256.HashData("catalog-v2\n10\ntrack:\"Song\" artist:\"Artist\""u8));
        var original = await fixture.ReadSearchCacheAsync(key);
        Assert.NotNull(original);
        fixture.Clock.Advance(TimeSpan.FromDays(1));

        fixture.Handler.SearchStatus = HttpStatusCode.ServiceUnavailable;
        await Assert.ThrowsAsync<PlatformApiException>(() => provider.SearchForPlaylistAsync(observation, default));
        var afterFailure = await fixture.ReadSearchCacheAsync(key);
        Assert.NotNull(afterFailure);
        Assert.Equal(original.ResultsJson, afterFailure.ResultsJson);
        Assert.Equal(original.ExpiresAt, afterFailure.ExpiresAt);
        fixture.Handler.SearchStatus = HttpStatusCode.OK;

        Assert.Equal("recent", Assert.Single(await provider.SearchForPlaylistAsync(observation, default)).ExternalId);
        Assert.Equal(3, fixture.Handler.SearchRequests);
    }

    private static ObservationInput SpotifySearchObservation() => new()
    {
        SourceType = "youtube", ExternalId = "source-video", Title = "Song", Artist = "Artist", DurationSeconds = 123
    };

    private static string SearchResults(DateTimeOffset today, bool mixedResults)
    {
        var tracks = new[] { Track("recent", today), Track("current", today.AddYears(-1)), Track("withdrawn", today) };
        return JsonSerializer.Serialize(new { tracks = new { items = tracks.Take(mixedResults ? 3 : 1) } });

        static object Track(string id, DateTimeOffset released) => new
        {
            type = "track", id, name = "Song", duration_ms = 123000, artists = new[] { new { id = "artist", name = "Artist" } },
            album = new { release_date = released.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), release_date_precision = "day" }
        };
    }

    [Theory]
    [InlineData("unlisted")]
    [InlineData("private")]
    [InlineData("absent")]
    public async Task YouTubeExactCheckWithdrawsPublicRecordWhenStatusIsNotExplicitlyPublic(string nextStatus)
    {
        await using var fixture = await Fixture.CreateAsync();
        var account = await fixture.AddYouTubeAccountAsync();
        var handler = new YouTubeVideosHandler("public");
        using var serviceScope = fixture.OpenScope();
        var service = fixture.YouTubeService(
            serviceScope.ServiceProvider.GetRequiredService<ApplicationDbContext>(), handler);

        var first = await service.GetPublicCatalogItemAsync(account, "youtube-id", default);
        Assert.NotNull(first);
        Assert.Equal(CatalogVisibility.Public, first.VisibilityState);
        Assert.Equal("https://www.youtube.com/watch?v=youtube-id",
            ProviderCatalogPolicy.ReadFacts(first, DateTimeOffset.UtcNow)!.ProviderUrl);

        handler.Status = nextStatus;
        var result = await service.GetPublicCatalogItemAsync(account, "youtube-id", default);

        Assert.Null(result);
        var withdrawn = await fixture.Store.FindAsync("youtube", "youtube-id", default);
        Assert.Equal(CatalogVisibility.Withdrawn, withdrawn!.VisibilityState);
        Assert.True(withdrawn.Revision > first.Revision);
        Assert.False(ProviderCatalogPolicy.IsUsable(withdrawn, DateTimeOffset.UtcNow));
        Assert.Equal("A song (Live)", JsonSerializer.Deserialize<ProviderCatalogFacts>(withdrawn.FactsJson)!.Title);
    }

    private sealed class Fixture(SqliteConnection? sentinel, ServiceProvider services, CatalogHandler handler) : IAsyncDisposable
    {
        public CatalogHandler Handler { get; } = handler;
        public FakeTimeProvider Clock => (FakeTimeProvider)services.GetRequiredService<TimeProvider>();
        public ProviderCatalogStore Store => services.GetRequiredService<ProviderCatalogStore>();
        public ProviderCatalogAcquisition Acquisition => services.GetRequiredService<ProviderCatalogAcquisition>();

        public SpotifySearchProvider SpotifyProvider()
        {
            var api = services.GetRequiredService<SpotifyApiClient>();
            return new SpotifySearchProvider(api, services.GetRequiredService<SpotifyCatalogTokenProvider>(),
                searchCache: services.GetRequiredService<SpotifySearchCache>(),
                catalogAcquisition: Acquisition);
        }

        public async Task AddCatalogItemAsync(ProviderCatalogItem item)
        {
            await using var scope = services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ProviderCatalogItems.Add(item);
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().SaveChangesAsync();
        }

        public async Task AddSearchCacheAsync(string key, string json)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.SpotifySearchCacheEntries.Add(new SpotifySearchCacheEntry
            { Key = key, ResultsJson = json, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });
            await db.SaveChangesAsync();
        }

        public async Task<SpotifySearchCacheEntry?> ReadSearchCacheAsync(string key)
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>()
                .SpotifySearchCacheEntries.AsNoTracking().SingleOrDefaultAsync(item => item.Key == key);
        }

        public IServiceScope OpenScope() => services.CreateScope();

        public async Task<ProviderCatalogItem[]> ReadSourcesAsync()
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ProviderCatalogItems.Where(item => item.TrackId != null).ToArrayAsync();
        }

        public async Task<PlatformAccountContext> AddYouTubeAccountAsync(int userId = 8901, int accountId = 89)
        {
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var user = TestUserFactory.Create(userId, $"catalog-youtube-{userId}@example.test");
            var account = new ConnectedServiceAccount
            {
                Id = accountId, UserId = user.Id, Service = "youtube", ExternalAccountId = "channel",
                ConnectionState = "connected"
            };
            db.AddRange(user, account);
            await db.SaveChangesAsync();
            return new PlatformAccountContext(user.Id, account.Id, account.ExternalAccountId);
        }

        public YouTubeService YouTubeService(ApplicationDbContext db, Google.Apis.Http.IHttpClientFactory youtubeHandler)
        {
            return new YouTubeService(new ConfigurationBuilder().Build(), db,
                new TokenEncryptionService(new EphemeralDataProtectionProvider()), NullLogger<YouTubeService>.Instance,
                (_, _) => Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(new BaseClientService.Initializer
                { ApplicationName = "Catalog acquisition tests", HttpClientFactory = youtubeHandler })), Store);
        }

        public static async Task<Fixture> CreateAsync()
        {
            var connectionString = $"Data Source=cantaro-catalog-acquisition-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var sentinel = new SqliteConnection(connectionString);
            await sentinel.OpenAsync();
            var fixture = Create(builder => builder.UseSqlite(connectionString), sentinel);
            using (var scope = fixture.OpenScope())
                await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
            return fixture;
        }

        public static Fixture ForPostgres(PostgresTestSchema schema)
            => Create(builder => builder.UseNpgsql(schema.Db.Database.GetConnectionString()));

        private static Fixture Create(Action<DbContextOptionsBuilder> configure, SqliteConnection? sentinel = null)
        {
            var handler = new CatalogHandler();
            var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
            var services = new ServiceCollection()
                .AddDbContext<ApplicationDbContext>(configure)
                .AddSingleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow))
                .AddSingleton<ISpotifyRetryDelay, SpotifyRetryDelay>()
                .AddSingleton(new SpotifyCooldown(TimeProvider.System))
                .AddSingleton(new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") })
                .AddSingleton(options)
                .AddSingleton(options.Value)
                .AddSingleton(Options.Create(new TrackMatchingOptions()))
                .AddSingleton<SpotifyCatalogTokenCache>()
                .AddSingleton<SpotifySearchCache>()
                .AddSingleton<SpotifyApiClient>(provider => new SpotifyApiClient(
                    provider.GetRequiredService<HttpClient>(), options,
                    provider.GetRequiredService<ISpotifyRetryDelay>(), provider.GetRequiredService<SpotifyCooldown>()))
                .AddScoped<SpotifyCatalogTokenProvider>()
                .AddScoped<ProviderCatalogStore>()
                .AddScoped<ProviderCatalogAcquisition>()
                .BuildServiceProvider();
            return new Fixture(sentinel, services, handler);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
            if (sentinel is not null) await sentinel.DisposeAsync();
        }
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<string> _searchQueries = new();

        public string[] SearchQueries => _searchQueries.ToArray();
        public int SearchRequests => _searchQueries.Count;
        public int TrackRequests { get; private set; }
        public bool EmptySearchResults { get; set; }
        public string? SearchResultsQuery { get; set; }
        public string? SearchResultsJson { get; set; }
        public HttpStatusCode SearchStatus { get; set; } = HttpStatusCode.OK;
        public Func<CancellationToken, Task>? BeforeSearchResponse { get; set; }
        public string? AlbumReleaseDate { get; set; }
        public string? AlbumReleaseDatePrecision { get; set; }
        public string? MusicBrainzFirstReleaseDate { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            string json;
            if (path == "/api/token")
                json = """{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}""";
            else if (path == "/v1/search")
            {
                var query = QueryHelpers.ParseQuery(uri.Query)["q"].ToString();
                _searchQueries.Enqueue(query);
                if (BeforeSearchResponse is { } beforeSearch) await beforeSearch(ct);
                if (SearchStatus != HttpStatusCode.OK) return new HttpResponseMessage(SearchStatus);
                json = EmptySearchResults || (SearchResultsQuery is not null && SearchResultsQuery != query)
                    ? """{"tracks":{"items":[]}}"""
                    : SearchResultsJson ?? """{"tracks":{"items":[{"type":"track","id":"spotify-id","name":"Song (Live)","duration_ms":123000,"artists":[{"name":"Artist"}],"album":{"name":"Album","release_date":"1970-06-18","release_date_precision":"day","images":[{"url":"https://image.invalid/cover"}]},"external_urls":{"spotify":"https://open.spotify.com/track/spotify-id"}}]}}""";
            }
            else if (path is "/v1/tracks/exact-id" or "/v1/tracks/spotify-id")
            {
                TrackRequests++;
                var id = path["/v1/tracks/".Length..];
                json = JsonSerializer.Serialize(new
                {
                    type = "track", id, name = id == "exact-id" ? "Song (Remix)" : "Song (Live)", duration_ms = 123000,
                    artists = new[] { new { name = "Artist" } },
                    album = new { release_date = AlbumReleaseDate, release_date_precision = AlbumReleaseDatePrecision }
                });
            }
            else if (path.TrimEnd('/') == "/ws/2/recording")
            {
                var date = MusicBrainzFirstReleaseDate is null
                    ? string.Empty : $""","first-release-date":{JsonSerializer.Serialize(MusicBrainzFirstReleaseDate)}""";
                json = """
                    {"created":"2026-10-22T00:00:00Z","count":1,"offset":0,"recordings":[
                    {"id":"77488138-e059-415d-993c-ecba1af789e0","title":"Example","score":100,"artist-credit":[
                    {"name":"Artist","joinphrase":"","artist":{"id":"67101edd-c9b3-4805-8901-fbe4f3f218c8","name":"Artist","sort-name":"Artist"}}]
                    """
                    + date + "}]}";
            }
            else if (path.StartsWith("/v1/artists/", StringComparison.Ordinal))
                json = """{"id":"artist","name":"Artist"}""";
            else
                throw new InvalidOperationException($"Unexpected catalog request: {request.RequestUri}");
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class YouTubeVideosHandler(string status) : HttpMessageHandler, Google.Apis.Http.IHttpClientFactory
    {
        public string Status { get; set; } = status;
        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
            => new(new ConfigurableMessageHandler(this));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.EndsWith("/videos", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            var items = Status == "absent" ? Array.Empty<object>() : new object[]
            {
                new
                {
                    id = "youtube-id",
                    snippet = new { title = "Artist - A song (Live)", channelTitle = "Artist", description = "Must not persist" },
                    contentDetails = new { duration = "PT2M" },
                    status = new { privacyStatus = Status }
                }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(new { items }), Encoding.UTF8, "application/json") });
        }
    }
}
