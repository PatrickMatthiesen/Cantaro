using System.Net;
using System.Text;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class AioStreamsAnimeEnricherTests
{
    [Fact]
    public async Task ConcurrentColdLookupsShareARequestWhenOneWaiterCancels()
    {
        using var handler = new BlockingHandler();
        var enricher = CreateEnricher(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var first = enricher.LookupKitsuAsync(6448, timeout.Token);
        await handler.Entered.Task.WaitAsync(timeout.Token);
        var waiting = enricher.LookupKitsuAsync(6448, cancelled.Token);
        var survivor = enricher.LookupKitsuAsync(6448, timeout.Token);
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        handler.Release.TrySetResult();
        var results = await Task.WhenAll(first, survivor);
        Assert.All(results, result => Assert.Equal(6448, result.Entry?.Mappings?.KitsuId));
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task EnrichAsync_AddsIndependentKitsuAndMappedImdbTargets()
    {
        var handler = new QueueHandler(Response("""
            {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448,"imdbId":"tt2098220"},"imdb":{"id":"tt2098220","seasonNumber":2,"fromEpisode":13},"episodeMappings":[{"start":1,"end":24,"tvdbSeason":9,"offset":99}]}}
            """));
        var details = CreateDetails();

        await CreateEnricher(handler).EnrichAsync(details, CancellationToken.None);

        Assert.Equal("https://aio.example/api/v1/anime?idType=simklId&idValue=40398", handler.RequestUris.Single().AbsoluteUri);
        var kitsu = Assert.Single(details.StremioTargets, target => target.Id == "kitsu:6448");
        Assert.Equal("series", kitsu.Type);
        Assert.Null(kitsu.EpisodeMapping!.SeasonNumber);
        Assert.Equal(0, kitsu.EpisodeMapping.EpisodeOffset);
        var imdb = Assert.Single(details.StremioTargets, target => target.Id == "tt2098220");
        Assert.Equal(2, imdb.EpisodeMapping!.SeasonNumber);
        Assert.Equal(12, imdb.EpisodeMapping.EpisodeOffset);
    }

    [Theory]
    [InlineData("anime:1883416")]
    [InlineData(" anime:01771537 ")]
    public async Task HeldSimklIdentitySkipsEnrichmentAndLinkedLookup(string rawId)
    {
        var handler = new QueueHandler(Response("{}"));
        var details = CreateDetails("simkl", rawId);
        var enricher = CreateEnricher(handler);

        await enricher.EnrichAsync(details, CancellationToken.None);
        var (entry, unavailable) = await enricher.LookupLinkedAnimeAsync("simkl", rawId, CancellationToken.None);

        Assert.Empty(handler.RequestUris);
        Assert.Empty(details.StremioTargets);
        Assert.Null(entry);
        Assert.False(unavailable);
    }

    [Fact]
    public async Task EnrichAsync_UsesValidTargetsIndependently()
    {
        var kitsuOnly = new QueueHandler(Response("""
            {"success":true,"data":{"mappings":{"anilistId":11061,"simklId":1883416,"kitsuId":6448}}}
            """));
        var aniListDetails = CreateDetails("anilist", "11061");
        await CreateEnricher(kitsuOnly).EnrichAsync(aniListDetails, CancellationToken.None);
        Assert.Equal("kitsu:6448", Assert.Single(aniListDetails.StremioTargets).Id);

        var imdbOnly = new QueueHandler(Response("""
            {"success":true,"data":{"mappings":{"malId":9253,"simklId":1771537,"imdbId":"tt2098220"},"imdb":{"id":"tt2098220"}}}
            """));
        var malDetails = CreateDetails("myanimelist", "anime:9253");
        await CreateEnricher(imdbOnly).EnrichAsync(malDetails, CancellationToken.None);
        var imdb = Assert.Single(malDetails.StremioTargets);
        Assert.Equal("tt2098220", imdb.Id);
        Assert.Null(imdb.EpisodeMapping);
    }

    [Fact]
    public async Task EnrichAsync_DisabledStillAnnotatesKnownKitsuWithoutHttp()
    {
        var handler = new QueueHandler(Response("{}"));
        var details = CreateDetails();
        details.StremioTarget = new MediaProviderStremioTarget { Type = "series", Id = "kitsu:6448" };

        await CreateEnricher(handler, baseUrl: string.Empty).EnrichAsync(details, CancellationToken.None);

        Assert.Empty(handler.RequestUris);
        Assert.False(details.AioStreamsIdentityConflict);
        var target = Assert.Single(details.StremioTargets);
        Assert.Null(target.EpisodeMapping!.SeasonNumber);
        Assert.Equal(0, target.EpisodeMapping.EpisodeOffset);
    }

    [Theory]
    [InlineData("{\"success\":true,\"data\":{\"mappings\":{\"simklId\":999,\"kitsuId\":6448}}}")]
    [InlineData("{\"success\":true,\"data\":{\"mappings\":{\"simklId\":40398,\"kitsuId\":0}}}")]
    [InlineData("not-json")]
    public async Task EnrichAsync_MismatchedOrMalformedResponsePreservesTargets(string body)
    {
        var handler = new QueueHandler(Response(body));
        var original = new MediaProviderStremioTarget { Type = "series", Id = "kitsu:7000" };
        var details = CreateDetails();
        details.StremioTargets = [original];

        await CreateEnricher(handler).EnrichAsync(details, CancellationToken.None);

        var retained = Assert.Single(details.StremioTargets);
        Assert.False(details.AioStreamsIdentityConflict);
        Assert.Equal("kitsu:7000", retained.Id);
        Assert.Equal(0, retained.EpisodeMapping!.EpisodeOffset);
    }

    [Theory]
    [InlineData("tt2098220")]
    [InlineData("tt9999999")]
    public async Task EnrichAsync_ConflictingExistingIdentityRejectsWholeResponse(string hintedImdbId)
    {
        var handler = new QueueHandler(Response($$$$"""
            {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448,"imdbId":"tt2098220"},"imdb":{"id":"{{{{hintedImdbId}}}}","seasonNumber":1,"fromEpisode":1}}}
            """));
        var details = CreateDetails();
        details.StremioTargets =
        [
            new MediaProviderStremioTarget { Type = "series", Id = "kitsu:7000" }
        ];

        await CreateEnricher(handler).EnrichAsync(details, CancellationToken.None);

        Assert.True(details.AioStreamsIdentityConflict);
        var fallback = Assert.Single(details.StremioTargets);
        Assert.Equal("kitsu:7000", fallback.Id);
        Assert.Equal(0, fallback.EpisodeMapping!.EpisodeOffset);
    }

    [Fact]
    public async Task EnrichAsync_FlagsConflictingImdbCoordinatesEvenWhenKitsuAgrees()
    {
        var handler = new QueueHandler(Response("""
            {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448,"imdbId":"tt2098220"},"imdb":{"id":"tt2098220","seasonNumber":2,"fromEpisode":13}}}
            """));
        var details = CreateDetails();
        details.StremioTargets =
        [
            new MediaProviderStremioTarget { Type = "series", Id = "kitsu:6448" },
            new MediaProviderStremioTarget
            {
                Type = "series", Id = "tt2098220",
                EpisodeMapping = new MediaProviderStremioEpisodeMapping { SeasonNumber = 2, EpisodeOffset = 8 }
            }
        ];

        await CreateEnricher(handler).EnrichAsync(details, CancellationToken.None);

        Assert.True(details.AioStreamsIdentityConflict);
        Assert.Equal(8, details.StremioTargets.Single(target => target.Id == "tt2098220").EpisodeMapping!.EpisodeOffset);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task EnrichAsync_PreservesImdbIdentityWithoutInvalidEpisodeCoordinates(int season, int fromEpisode)
    {
        var handler = new QueueHandler(Response($$$$"""
            {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448,"imdbId":"tt2098220"},"imdb":{"id":"tt2098220","seasonNumber":{{{{season}}}},"fromEpisode":{{{{fromEpisode}}}}}}}
            """));
        var details = CreateDetails();
        details.StremioTargets = [new MediaProviderStremioTarget { Type = "series", Id = "kitsu:6448" }];

        await CreateEnricher(handler).EnrichAsync(details, CancellationToken.None);

        Assert.Null(details.StremioTargets.Single(target => target.Id == "tt2098220").EpisodeMapping);
        Assert.Equal(0, details.StremioTargets.Single(target => target.Id == "kitsu:6448").EpisodeMapping!.EpisodeOffset);
    }

    [Theory]
    [InlineData("SPECIAL")]
    [InlineData("MOVIE")]
    public async Task EnrichAsync_BlocksAioStreamsEpisodeLaunchForStandaloneAnime(string providerType)
    {
        var handler = new QueueHandler(Response($$$$"""
            {"success":true,"data":{"type":"{{{{providerType}}}}","mappings":{"simklId":40398,"kitsuId":6448}}}
            """));
        var details = CreateDetails();

        await CreateEnricher(handler).EnrichAsync(details, CancellationToken.None);

        Assert.True(details.AioStreamsIdentityConflict);
        Assert.Equal("kitsu:6448", Assert.Single(details.StremioTargets).Id);
    }

    [Fact]
    public async Task EnrichAsync_CachesOneSourceAcrossCallers()
    {
        var handler = new QueueHandler(Response("""
            {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448}}}
            """));
        var enricher = CreateEnricher(handler);
        var first = CreateDetails();
        var second = CreateDetails();

        await enricher.EnrichAsync(first, CancellationToken.None);
        await enricher.EnrichAsync(second, CancellationToken.None);

        Assert.Single(handler.RequestUris);
        Assert.Equal("kitsu:6448", Assert.Single(first.StremioTargets).Id);
        Assert.Equal("kitsu:6448", Assert.Single(second.StremioTargets).Id);
    }

    [Fact]
    public async Task EnrichAsync_UsesStaleSuccessDuringOutageAndAppliesFailureCooldown()
    {
        var handler = new QueueHandler(
            Response("""
                {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448}}}
                """),
            Response("{}", HttpStatusCode.ServiceUnavailable));
        var clock = new TestTimeProvider();
        var enricher = CreateEnricher(handler, clock: clock);
        await enricher.EnrichAsync(CreateDetails(), CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(25));

        var duringOutage = CreateDetails();
        await enricher.EnrichAsync(duringOutage, CancellationToken.None);
        var duringCooldown = CreateDetails();
        await enricher.EnrichAsync(duringCooldown, CancellationToken.None);

        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal("kitsu:6448", Assert.Single(duringOutage.StremioTargets).Id);
        Assert.Equal("kitsu:6448", Assert.Single(duringCooldown.StremioTargets).Id);
    }

    [Fact]
    public async Task EnrichAsync_OutageWithoutCacheDoesNotAddTargets()
    {
        var handler = new QueueHandler(Response("{}", HttpStatusCode.ServiceUnavailable));
        var enricher = CreateEnricher(handler);
        var first = CreateDetails();
        var second = CreateDetails();

        await enricher.EnrichAsync(first, CancellationToken.None);
        await enricher.EnrichAsync(second, CancellationToken.None);

        Assert.Single(handler.RequestUris);
        Assert.Empty(first.StremioTargets);
        Assert.Empty(second.StremioTargets);
    }

    [Fact]
    public async Task EnrichAsync_DoesNotUseSuccessOlderThanSevenDaysDuringOutage()
    {
        var handler = new QueueHandler(
            Response("""
                {"success":true,"data":{"mappings":{"simklId":40398,"kitsuId":6448}}}
                """),
            Response("{}", HttpStatusCode.ServiceUnavailable));
        var clock = new TestTimeProvider();
        var enricher = CreateEnricher(handler, clock: clock);
        await enricher.EnrichAsync(CreateDetails(), CancellationToken.None);
        clock.Advance(TimeSpan.FromDays(8));

        var details = CreateDetails();
        await enricher.EnrichAsync(details, CancellationToken.None);

        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Empty(details.StremioTargets);
    }

    [Fact]
    public async Task EnrichAsync_PropagatesCallerCancellation()
    {
        var handler = new CancelHandler();
        var enricher = CreateEnricher(handler);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => enricher.EnrichAsync(CreateDetails(), cancellation.Token));
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public void Options_RequireServerConfiguredHttpsUrl()
    {
        Assert.True(AioStreamsOptions.HasValidBaseUrl(new AioStreamsOptions()));
        Assert.True(AioStreamsOptions.HasValidBaseUrl(new AioStreamsOptions { BaseUrl = "https://aio.example/base" }));
        Assert.False(AioStreamsOptions.HasValidBaseUrl(new AioStreamsOptions { BaseUrl = "http://aio.example" }));
        Assert.False(AioStreamsOptions.HasValidBaseUrl(new AioStreamsOptions { BaseUrl = "https://user:secret@aio.example" }));
        Assert.False(AioStreamsOptions.HasValidBaseUrl(new AioStreamsOptions { BaseUrl = "https://aio.example?token=secret" }));
    }

    private static AioStreamsAnimeEnricher CreateEnricher(
        HttpMessageHandler handler,
        string baseUrl = "https://aio.example",
        TimeProvider? clock = null)
        => new(
            new HttpClientFactory(handler),
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new AioStreamsOptions { BaseUrl = baseUrl }),
            clock ?? TimeProvider.System);

    private static MediaProviderTitleDetails CreateDetails(
        string providerId = "simkl",
        string providerMediaId = "anime:40398")
        => new()
        {
            ProviderId = providerId,
            ProviderMediaId = providerMediaId,
            Title = "Steins;Gate",
            MediaKind = MediaKinds.Anime,
            Format = MediaFormats.Tv,
            PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode
        };

    private static HttpResponseMessage Response(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class HttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        private readonly HttpClient _client = new(handler);

        public HttpClient CreateClient(string name) => _client;
    }

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<Uri> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _callCount);
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return Response("""{"success":true,"data":{"mappings":{"kitsuId":6448}}}""");
        }
    }

    private sealed class CancelHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    private sealed class TestTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }
}
