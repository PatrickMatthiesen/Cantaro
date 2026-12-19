using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifySearchProviderTests
{
    [Fact]
    public async Task SearchAsync_UsesApplicationTokenAndReturnsTrackCandidate()
    {
        var handler = new QueueHandler(
        [
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "track-1", "name": "Beautiful Now", "duration_ms": 225000, "artists": [{ "name": "Zedd" }, { "name": "Jon Bellion" }], "external_ids": { "isrc": "USUM71504549" } }] } }""")
        ]);
        var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var apiClient = new SpotifyApiClient(httpClient, options, new NoDelay());
        var tokenProvider = new SpotifyCatalogTokenProvider(apiClient, options, TimeProvider.System, new SpotifyCatalogTokenCache());
        var provider = new SpotifySearchProvider(apiClient, tokenProvider);
        var observation = new ObservationInput {
             SourceType = "youtube", ExternalId = "video-1",
            Title = "Zedd - Beautiful Now ft. Jon Bellion (Official Music Video)",
            Artist = "Zedd, Jon Bellion",
         };

        var candidates = await provider.SearchAsync(observation, CancellationToken.None);

        var candidate = Assert.Single(candidates);
        Assert.Equal("spotify", candidate.CandidateSource);
        Assert.Equal("track-1", candidate.ExternalId);
        Assert.Equal("USUM71504549", candidate.Isrc);
        Assert.Equal(["Zedd", "Jon Bellion"], candidate.ArtistCredits);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/api/token", handler.Requests[0].PathAndQuery);
        Assert.Contains("/v1/search?type=track&limit=10&q=", handler.Requests[1].PathAndQuery, StringComparison.Ordinal);
        Assert.Contains("artist%3A%22Zedd%22", handler.Requests[1].PathAndQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null, "q=track%3A%22Song%22%20artist%3A%22First%20Artist%22")]
    [InlineData("us-um7-15-04549", "q=isrc%3AUSUM71504549")]
    public async Task SearchForPlaylistAsync_ReturnsArtistCreditsWithoutFetchingArtistDetails(
        string? isrc, string expectedQuery)
    {
        const string searchResponse = """
            {
                "tracks": { "items": [{
                    "type": "track", "id": "track-1", "name": "Song", "duration_ms": 180000,
                    "artists": [
                        { "id": "first", "name": "First Artist" },
                        { "id": "second", "name": "Second Artist" }
                    ],
                    "external_ids": { "isrc": "USUM71504549" }
                }] }
            }
            """;
        var handler = new QueueHandler(
        [
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json(searchResponse),
            Json(searchResponse),
            Json("""{ "id": "first", "images": [{ "url": "https://images/first" }] }"""),
            Json("""{ "id": "second", "images": [{ "url": "https://images/second" }] }""")
        ]);
        var provider = CreateProvider(handler);
        var observation = new ObservationInput
        {
            SourceType = "youtube", ExternalId = "video-1",
            Title = "Song", Artist = "First Artist, Second Artist", DurationSeconds = 180,
            Metadata = new TrackObservationMetadata { Isrc = isrc }
        };

        var candidate = Assert.Single(await provider.SearchForPlaylistAsync(observation, CancellationToken.None));

        Assert.Equal("track-1", candidate.ExternalId);
        Assert.Equal("USUM71504549", candidate.Isrc);
        Assert.Equal(["First Artist", "Second Artist"], candidate.ArtistCredits);
        Assert.Equal(["first", "second"], candidate.ArtistIdentities.Select(credit => credit.ExternalId));
        Assert.Equal(candidate.ArtistCredits, candidate.ArtistIdentities.Select(credit => credit.Name));
        Assert.All(candidate.ArtistIdentities, credit =>
        {
            Assert.Equal("spotify", credit.Provider);
            Assert.Null(credit.ArtworkUrl);
        });
        Assert.Equal(["/api/token", "/v1/search"], handler.Requests.Select(request => request.AbsolutePath));
        Assert.Contains(expectedQuery, handler.Requests[1].Query, StringComparison.OrdinalIgnoreCase);

        var enriched = Assert.Single(await provider.SearchAsync(observation, CancellationToken.None));

        Assert.Equal(candidate.ArtistCredits, enriched.ArtistCredits);
        Assert.Equal(["https://images/first", "https://images/second"],
            enriched.ArtistIdentities.Select(credit => credit.ArtworkUrl));
        Assert.Equal(["/v1/search", "/v1/artists/first", "/v1/artists/second"],
            handler.Requests.Skip(2).Select(request => request.AbsolutePath));
    }

    [Fact]
    public async Task SearchAsync_WhenSpotifyIsUnconfigured_DoesNotCallSpotify()
    {
        var handler = new QueueHandler([]);
        var options = Options.Create(new SpotifyOptions());
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var apiClient = new SpotifyApiClient(httpClient, options, new NoDelay());
        var provider = new SpotifySearchProvider(
            apiClient,
            new SpotifyCatalogTokenProvider(apiClient, options, TimeProvider.System, new SpotifyCatalogTokenCache()));

        var candidates = await provider.SearchAsync(new ObservationInput {
             SourceType = "youtube", ExternalId = "video-1",
            Title = "Strangers", Artist = "Sigrid",
         }, CancellationToken.None);

        Assert.Empty(candidates);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task SearchAsync_UsesNormalizedIsrcFirstAndReturnsOnlyExactIsrcMatches()
    {
        var handler = new QueueHandler(
        [
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "wrong-track", "name": "Other Song", "duration_ms": 200000, "artists": [{ "name": "Other Artist" }], "external_ids": { "isrc": "GBAYE0601498" } }, { "type": "track", "id": "right-track", "name": "Song", "duration_ms": 180000, "artists": [{ "name": "Artist" }], "external_ids": { "isrc": "USUM71504549" } }] } }""")
        ]);
        var provider = CreateProvider(handler);
        var observation = new ObservationInput {
             SourceType = "youtube", ExternalId = "video-1",
            Title = "Song", Artist = "Artist",
            Metadata = new TrackObservationMetadata { Isrc = "us-um7-15-04549" }
         };

        var candidates = await provider.SearchAsync(observation, CancellationToken.None);

        var candidate = Assert.Single(candidates);
        Assert.Equal("right-track", candidate.ExternalId);
        Assert.Equal("USUM71504549", candidate.Isrc);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("q=isrc%3AUSUM71504549", handler.Requests[1].PathAndQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SearchAsync_WhenIsrcSearchHasNoExactMatchFallsBackToTitleAndArtist()
    {
        var handler = new QueueHandler(
        [
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "wrong-track", "name": "Other Song", "duration_ms": 200000, "artists": [{ "name": "Other Artist" }], "external_ids": { "isrc": "GBAYE0601498" } }] } }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "title-match", "name": "Song", "duration_ms": 180000, "artists": [{ "name": "Artist" }], "external_ids": { "isrc": "USUM71504549" } }] } }""")
        ]);
        var provider = CreateProvider(handler);
        var observation = new ObservationInput {
             SourceType = "youtube", ExternalId = "video-1",
            Title = "Song", Artist = "Artist",
            Metadata = new TrackObservationMetadata { Isrc = "USUM71504549" }
         };

        var candidates = await provider.SearchAsync(observation, CancellationToken.None);

        Assert.Equal("title-match", Assert.Single(candidates).ExternalId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("q=isrc%3AUSUM71504549", handler.Requests[1].PathAndQuery, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("artist%3A%22Artist%22", handler.Requests[2].PathAndQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SearchForPlaylistAsync_UnusableExactIsrcHitAllowsTitleAndArtistSearch()
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(("live", "Song (Live)", "Artist", "USUM71504549")),
            SearchResults(("studio", "Song", "Artist", "USUM71504549"))
        ]);
        var observation = SearchObservation("USUM71504549");

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        Assert.Equal(["live", "studio"], candidates.Select(candidate => candidate.ExternalId));
        Assert.Equal("studio", TrackMatchDecisionEngine.Evaluate(observation, candidates, new())
            .Decision.AcceptedCandidate?.Candidate.ExternalId);
        Assert.Equal(["/api/token", "/v1/search", "/v1/search"], handler.Requests.Select(request => request.AbsolutePath));
        Assert.Contains("q=isrc%3AUSUM71504549", handler.Requests[1].Query);
        Assert.Contains("q=track%3A%22Song%22%20artist%3A%22Artist%22", handler.Requests[2].Query);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("USUM71504549", false)]
    public async Task SearchForPlaylistAsync_UnusableTitleAndArtistHitAllowsOneTitleOnlySearch(string? sourceIsrc, bool accept)
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            .. sourceIsrc is null ? [] : new[] { SearchResults() },
            SearchResults(("cover", "Song", "Different Artist", null)),
            SearchResults(("studio", "Song", "Artist", "GBAYE0601498"))
        ]);
        var observation = SearchObservation(sourceIsrc);

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        Assert.Equal(["cover", "studio"], candidates.Select(candidate => candidate.ExternalId));
        Assert.Equal(accept ? "studio" : null, TrackMatchDecisionEngine.Evaluate(observation, candidates, new())
            .Decision.AcceptedCandidate?.Candidate.ExternalId);
        Assert.Equal(sourceIsrc is null ? 3 : 4, handler.Requests.Count);
        Assert.All(handler.Requests.Skip(1), request => Assert.Equal("/v1/search", request.AbsolutePath));
        Assert.Contains("q=track%3A%22Song%22%20artist%3A%22Artist%22", handler.Requests[^2].Query);
        Assert.EndsWith("q=track%3A%22Song%22", handler.Requests[^1].Query);
    }

    [Theory]
    [InlineData("Circles", "Audien feat. Ruby Prophet", "Audien", "Ruby Prophet")]
    [InlineData("Miss You", "Seven Lions (feat. Lilly Ahlberg)", "Seven Lions", "Lilly Ahlberg")]
    [InlineData("Song", "Artist ft. Guest", "Artist", "Guest")]
    [InlineData("Song", "Primary (UK) featuring Guest", "Primary (UK)", "Guest")]
    public async Task SearchForPlaylistAsync_OmitsFeaturedArtistsFromQueryAndRequiresTheirCredits(
        string title, string artist, string primaryArtist, string featuredArtist)
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            Json(JsonSerializer.Serialize(new
            {
                tracks = new
                {
                    items = new[]
                    {
                        new
                        {
                            type = "track", id = "missing-credit", name = title, duration_ms = 180000,
                            artists = new[] { new { name = primaryArtist } }
                        },
                        new
                        {
                            type = "track", id = "all-credits", name = title, duration_ms = 180000,
                            artists = new[] { new { name = primaryArtist }, new { name = featuredArtist } }
                        }
                    }
                }
            }))
        ]);
        var observation = SearchObservation() with { Title = title, Artist = artist };

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        var query = $"track:\"{title}\" artist:\"{primaryArtist}\"";
        Assert.Equal(["/api/token", $"/v1/search?type=track&limit=10&q={Uri.EscapeDataString(query)}"],
            handler.Requests.Select(request => request.PathAndQuery));
        var missingCredit = Assert.Single(candidates, candidate => candidate.ExternalId == "missing-credit");
        Assert.False(TrackMatchScorer.Score(observation, missingCredit, new()).IsAutoMatchEligible);
        Assert.Null(TrackMatchDecisionEngine.Evaluate(observation, [missingCredit], new()).Decision.AcceptedCandidate);
        var accepted = TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate;
        Assert.NotNull(accepted);
        Assert.Equal("all-credits", accepted.Candidate.ExternalId);
        Assert.Equal([primaryArtist, featuredArtist], accepted.Candidate.ArtistCredits);
    }

    [Fact]
    public async Task SearchForPlaylistAsync_AmbiguousTitleAndArtistHitsDoNotTriggerTitleOnlySearch()
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(("first", "Song", "Artist", "USUM71504549"), ("second", "Song", "Artist", "GBAYE0601498"))
        ]);
        var observation = SearchObservation();

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        Assert.Equal(["first", "second"], candidates.Select(candidate => candidate.ExternalId));
        Assert.Null(TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("Simple & Sweet (Live From Cove City)", "Simple & Sweet", "Jon Bellion", "Simple & Sweet - Live at Cove City")]
    [InlineData("Out of My Mind [Last Heroes Remix]", "Out of My Mind", "Gryffin", "Out of My Mind - Last Heroes Remix")]
    public async Task SearchForPlaylistAsync_TriesCoreTitleOnceAndPreservesRecordingEvidence(
        string title, string coreTitle, string artist, string catalogTitle)
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(),
            SearchResults(("cover", title, "Different Artist", null)),
            SearchResults(("original", coreTitle, artist, null), ("version", catalogTitle, artist, null))
        ]);
        var observation = SearchObservation() with { Title = title, Artist = artist };

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        Assert.Equal(["cover", "original", "version"], candidates.Select(candidate => candidate.ExternalId));
        Assert.All(candidates.Take(2), candidate =>
            Assert.False(TrackMatchScorer.Score(observation, candidate, new()).IsAutoMatchEligible));
        Assert.Equal("version", TrackMatchDecisionEngine.Evaluate(observation, candidates, new())
            .Decision.AcceptedCandidate?.Candidate.ExternalId);
        Assert.Equal(["/api/token", "/v1/search", "/v1/search", "/v1/search"],
            handler.Requests.Select(request => request.AbsolutePath));
        Assert.Equal([
            $"track:\"{title}\" artist:\"{artist}\"",
            $"track:\"{title}\"",
            $"track:\"{coreTitle}\" artist:\"{artist}\""
        ], handler.Requests.Skip(1).Select(SearchQuery));
    }

    [Theory]
    [InlineData("Refuge (with Norma Jean Martine)", "Refuge", "ILLENIUM", "Norma Jean Martine")]
    [InlineData("Heaven (w/ KC)", "Heaven", "Rival", "KC")]
    [InlineData("Change It (with Liel Kolet)", "Change It", "Primary Artist", "Liel Kolet")]
    [InlineData("Like Flames (\"That Time I Got Reincarnated as a Slime\" Opening Theme Song)", "Like Flames", "MindaRyn", null)]
    public async Task SearchForPlaylistAsync_SearchesCoreTitleWithoutRepeatingAnyQuery(
        string title, string coreTitle, string primaryArtist, string? secondaryArtist)
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(),
            SearchResults(),
            SearchResults()
        ]);
        var observation = SearchObservation() with
        {
            Title = title,
            Artist = secondaryArtist is null ? primaryArtist : $"{primaryArtist}, {secondaryArtist}"
        };

        Assert.Empty(await CreateProvider(handler).SearchForPlaylistAsync(observation, default));

        var searches = handler.Requests.Skip(1).ToArray();
        Assert.All(searches, request => Assert.Equal("/v1/search", request.AbsolutePath));
        var queries = searches.Select(SearchQuery).ToArray();
        Assert.Single(queries, query => query == $"track:\"{coreTitle}\" artist:\"{primaryArtist}\"");
        Assert.Equal(queries.Length, queries.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task SearchForPlaylistAsync_CoreTitleSearchKeepsAllRequiredArtistCredits()
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(),
            SearchResults(),
            SearchResults(("missing-credit", "Song - Artist Remix", "Artist", null))
        ]);
        var observation = SearchObservation() with { Title = "Song (Artist Remix)", Artist = "Artist, Guest" };

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        var candidate = Assert.Single(candidates);
        Assert.Equal("missing-credit", candidate.ExternalId);
        Assert.False(TrackMatchScorer.Score(observation, candidate, new()).IsAutoMatchEligible);
        Assert.Null(TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate);
        Assert.Equal("track:\"Song\" artist:\"Artist\"", SearchQuery(handler.Requests[^1]));
    }

    [Fact]
    public async Task SearchForPlaylistAsync_EligibleTitleOnlyHitsPreventCoreTitleSearchEvenWhenAmbiguous()
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(),
            SearchResults(("first", "Song (Live)", "Artist", "USUM71504549"),
                ("second", "Song (Live)", "Artist", "GBAYE0601498"))
        ]);
        var observation = SearchObservation() with { Title = "Song (Live)" };

        var candidates = await CreateProvider(handler).SearchForPlaylistAsync(observation, default);

        Assert.Equal(["first", "second"], candidates.Select(candidate => candidate.ExternalId));
        Assert.Null(TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate);
        Assert.Equal(["track:\"Song (Live)\" artist:\"Artist\"", "track:\"Song (Live)\""],
            handler.Requests.Skip(1).Select(SearchQuery));
    }

    [Theory]
    [InlineData("Song (Unknown tag)")]
    [InlineData("Song (Mashup) (Live)")]
    [InlineData("Song (Continuous Mix) (Live)")]
    [InlineData("Song (Full Set) [Artist Remix]")]
    public async Task SearchForPlaylistAsync_IneligibleSuffixesKeepTheExistingQueries(string title)
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(),
            SearchResults()
        ]);
        var observation = SearchObservation() with { Title = title };

        Assert.Empty(await CreateProvider(handler).SearchForPlaylistAsync(observation, default));

        Assert.Equal([$"track:\"{title}\" artist:\"Artist\"", $"track:\"{title}\""],
            handler.Requests.Skip(1).Select(SearchQuery));
    }

    [Fact]
    public async Task SearchAsync_EnrichesOnlyTheOriginalResultsWhenNonemptySearchNeedsFallback()
    {
        var handler = new QueueHandler([
            Json("""{"access_token":"app-token","expires_in":3600,"token_type":"Bearer"}"""),
            SearchResults(("cover", "Song", "Different Artist", null)),
            SearchResults(("studio", "Song", "Artist", null)),
            Json("""{"id":"artist-cover","images":[{"url":"https://images.example/cover"}]}""")
        ]);

        var candidates = await CreateProvider(handler).SearchAsync(SearchObservation(), default);

        Assert.Equal(["cover", "studio"], candidates.Select(candidate => candidate.ExternalId));
        Assert.Equal("https://images.example/cover", Assert.Single(candidates[0].ArtistIdentities).ArtworkUrl);
        Assert.Null(Assert.Single(candidates[1].ArtistIdentities).ArtworkUrl);
        Assert.Equal(["/api/token", "/v1/search", "/v1/search", "/v1/artists/artist-cover"],
            handler.Requests.Select(request => request.AbsolutePath));
    }

    [Fact]
    public async Task SearchAsync_WhenTitleAndArtistSearchIsEmptyRetriesWithTitleOnly()
    {
        var handler = new QueueHandler(
        [
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [] } }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "title-only-match", "name": "Strangers", "duration_ms": 210000, "artists": [{ "name": "Sigrid" }] }] } }""")
        ]);
        var provider = CreateProvider(handler);
        var observation = new ObservationInput {
             SourceType = "youtube", ExternalId = "video-1",
            Title = "Strangers", Artist = "Unknown uploader",
         };

        var candidates = await provider.SearchAsync(observation, CancellationToken.None);

        Assert.Equal("title-only-match", Assert.Single(candidates).ExternalId);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("artist%3A%22Unknown%20uploader%22", handler.Requests[1].PathAndQuery, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("q=track%3A%22Strangers%22", handler.Requests[2].PathAndQuery, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("artist%3A", handler.Requests[2].PathAndQuery, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SearchAsync_TriesReversedAttributionAndScoresItWithTheSameEvidence()
    {
        var handler = new QueueHandler([
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [] } }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "correct", "name": "Everything Goes On", "duration_ms": 160000, "artists": [{ "name": "Porter Robinson" }], "external_ids": { "isrc": "USABC2400001" } }] } }""")
        ]);
        var observation = new ObservationInput {
            SourceType = "youtube", ExternalId = "video", Title = "Porter Robinson | Star Guardian 2022",
            Artist = "Everything Goes On", DurationSeconds = 160,
            Metadata = new TrackObservationMetadata
            { OriginalTitle = "Everything Goes On - Porter Robinson (Official Music Video) | Star Guardian 2022" }
         };

        var candidate = Assert.Single(await CreateProvider(handler).SearchAsync(observation, CancellationToken.None));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("track%3A%22Everything%20Goes%20On%22", handler.Requests[2].PathAndQuery);
        Assert.Contains("artist%3A%22Porter%20Robinson%22", handler.Requests[2].PathAndQuery);
        var scored = TrackMatchScorer.Score(observation, candidate, new TrackMatchingOptions());
        Assert.True(scored.IsAutoMatchEligible);
        Assert.Equal(1m, scored.Score);
    }

    [Fact]
    public async Task SearchAsync_AmbiguousRecordingIdentitiesContinueToNextHypothesis()
    {
        var handler = new QueueHandler([
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "recording-a", "name": "Everything Goes On", "duration_ms": 160000, "artists": [{ "name": "Porter Robinson" }], "external_ids": { "isrc": "USABC2400001" } }, { "type": "track", "id": "recording-b", "name": "Everything Goes On", "duration_ms": 160000, "artists": [{ "name": "Porter Robinson" }], "external_ids": { "isrc": "USABC2400002" } }] } }"""),
            Json("""{ "tracks": { "items": [] } }""")
        ]);
        var observation = new ObservationInput {
            SourceType = "youtube", ExternalId = "video", Title = "Porter Robinson | Star Guardian 2022",
            Artist = "Everything Goes On", DurationSeconds = 160,
            Metadata = new TrackObservationMetadata
            { OriginalTitle = "Everything Goes On - Porter Robinson (Official Music Video) | Star Guardian 2022" }
         };

        var candidates = await CreateProvider(handler).SearchAsync(observation, CancellationToken.None);

        Assert.Equal(2, candidates.Count);
        Assert.Null(TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task SearchAsync_ReversedTitleAndArtistInterpretationsBothRemainForReview()
    {
        var handler = new QueueHandler([
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "alpha-artist", "name": "Beta", "duration_ms": 180000, "artists": [{ "name": "Alpha" }] }] } }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "beta-artist", "name": "Alpha", "duration_ms": 180000, "artists": [{ "name": "Beta" }] }] } }""")
        ]);
        var observation = new ObservationInput {
            SourceType = "youtube", ExternalId = "video", Title = "Alpha - Beta",
            DurationSeconds = 180,
         };

        var candidates = await CreateProvider(handler).SearchAsync(observation, CancellationToken.None);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(["alpha-artist", "beta-artist"], candidates.Select(candidate => candidate.ExternalId));
        Assert.All(candidates, candidate => Assert.NotNull(TrackMatchDecisionEngine.Evaluate(observation, [candidate], new()).Decision.AcceptedCandidate));
        Assert.Null(TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate);
    }

    [Fact]
    public async Task SearchAsync_DifferentVersionContinuesUntilCompatibleRecordingIsFound()
    {
        var handler = new QueueHandler([
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "live", "name": "Everything Goes On (Live)", "duration_ms": 160000, "artists": [{ "name": "Porter Robinson" }] }] } }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "studio", "name": "Everything Goes On", "duration_ms": 160000, "artists": [{ "name": "Porter Robinson" }] }] } }""")
        ]);
        var observation = new ObservationInput {
            SourceType = "youtube", ExternalId = "video", Title = "Porter Robinson | Star Guardian 2022",
            Artist = "Everything Goes On", DurationSeconds = 160,
            Metadata = new TrackObservationMetadata
            { OriginalTitle = "Everything Goes On - Porter Robinson (Official Music Video) | Star Guardian 2022" }
         };

        var candidates = await CreateProvider(handler).SearchAsync(observation, CancellationToken.None);

        Assert.Equal(2, candidates.Count);
        Assert.Equal("studio", TrackMatchDecisionEngine.Evaluate(observation, candidates, new())
            .Decision.AcceptedCandidate?.Candidate.ExternalId);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task SearchAsync_WeakPrimaryResultsDoNotPreventAnAlternateSearch()
    {
        var handler = new QueueHandler([
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "wrong", "name": "Addicted - Karaoke", "duration_ms": 153000, "artists": [{ "name": "Karaoke Singer" }] }] } }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "correct", "name": "Addicted", "duration_ms": 153000, "artists": [{ "name": "Zerb" }, { "name": "The Chainsmokers" }, { "name": "Ink" }], "external_ids": { "isrc": "USABC2400001" } }] } }""")
        ]);
        var observation = new ObservationInput {
            SourceType = "youtube", ExternalId = "video", Title = "ADDICTED //// Zerb, The Chainsmokers & Ink",
            Artist = "MrMoMMusic", DurationSeconds = 153,
         };
        var candidates = await CreateProvider(handler).SearchAsync(observation, CancellationToken.None);

        Assert.Equal(2, candidates.Count);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Contains("artist%3A%22Zerb%22", handler.Requests[2].PathAndQuery);
        Assert.False(TrackMatchScorer.Score(observation, candidates[0], new TrackMatchingOptions()).IsAutoMatchEligible);
        Assert.True(TrackMatchScorer.Score(observation, candidates[1], new TrackMatchingOptions()).IsAutoMatchEligible);
    }

    [Fact]
    public async Task SearchAsync_UsesDescriptionCreditsToFindAndAcceptMortalsDespiteUploaderArtist()
    {
        var handler = new QueueHandler([
            Json("""{ "access_token": "app-token", "expires_in": 3600, "token_type": "Bearer" }"""),
            Json("""{ "tracks": { "items": [{ "type": "track", "id": "mortals-normal", "name": "Mortals Funk Remix", "duration_ms": 146000, "artists": [{ "name": "LXNGVX" }, { "name": "Warriyo" }] }] } }"""),
            Json("""{ "tracks": { "items": [] } }""")
        ]);
        var provider = CreateProvider(handler);
        var observation = CreateMortalsObservation();

        var candidates = await provider.SearchAsync(observation, CancellationToken.None);

        Assert.Contains("track%3A%22Mortals%20Funk%20Remix%22", handler.Requests[1].PathAndQuery, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("artist%3A%22LXNGVX%22", handler.Requests[1].PathAndQuery, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("MrMoMMusic", observation.Artist);
        var accepted = TrackMatchDecisionEngine.Evaluate(observation, candidates, new()).Decision.AcceptedCandidate;
        Assert.NotNull(accepted);
        Assert.Equal("mortals-normal", accepted.Candidate.ExternalId);
        Assert.Equal(1m, accepted.Score);
        Assert.Equal(2, handler.Requests.Count);
    }

    private static ObservationInput SearchObservation(string? isrc = null) => new()
    {
        SourceType = "youtube", ExternalId = "video-1", Title = "Song", Artist = "Artist", DurationSeconds = 180,
        Metadata = new TrackObservationMetadata { Isrc = isrc }
    };

    private static string SearchQuery(Uri request) =>
        Uri.UnescapeDataString(request.Query.Split("&q=", 2, StringSplitOptions.None)[1]);

    private static HttpResponseMessage SearchResults(params (string Id, string Title, string Artist, string? Isrc)[] tracks)
        => Json(JsonSerializer.Serialize(new
        {
            tracks = new
            {
                items = tracks.Select(track => new
                {
                    type = "track", id = track.Id, name = track.Title, duration_ms = 180000,
                    artists = new[] { new { id = $"artist-{track.Id}", name = track.Artist } },
                    external_ids = new { isrc = track.Isrc }
                })
            }
        }));

    private static SpotifySearchProvider CreateProvider(QueueHandler handler)
    {
        var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var apiClient = new SpotifyApiClient(httpClient, options, new NoDelay());
        var tokenProvider = new SpotifyCatalogTokenProvider(apiClient, options, TimeProvider.System, new SpotifyCatalogTokenCache());
        return new SpotifySearchProvider(apiClient, tokenProvider);
    }

    private static ObservationInput CreateMortalsObservation()
    {
        const string title = "MORTALS FUNK REMIX // Victory Royale B**ch!";
        var observation = new ObservationInput {
             SourceType = "youtube", ExternalId = "dKmnejGmcjQ",
            Title = title, Artist = "MrMoMMusic", DurationSeconds = 147,
         };
        observation = observation with { Metadata = new TrackObservationMetadata
        {
            OriginalTitle = title, OriginalArtist = "MrMoMMusic", ChannelTitle = "MrMoMMusic",
            Description = "LXNGVX, Warriyo - Mortals Funk Remix\n\nAvailable here: https://open.spotify.com/album/example\n\nFollow Lxngvx"
        } };
        return observation;
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class QueueHandler(IEnumerable<HttpResponseMessage> responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(_responses.Dequeue());
        }
    }

    private sealed class NoDelay : ISpotifyRetryDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
