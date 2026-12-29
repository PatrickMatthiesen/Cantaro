using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.Extensions.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyArtistEnrichmentTests
{
    private const string Details = """{"id":"playlist","name":"Songs","snapshot_id":"revision","owner":{"id":"owner"},"public":false}""";
    private static readonly object[] Credits = [
        new { id = "first", name = "First credited name", external_urls = new { spotify = "https://open.spotify.com/artist/first" } },
        new { id = "second", name = "Second credited name", external_urls = new { spotify = "https://open.spotify.com/artist/second" } }
    ];

    [Fact]
    public async Task Search_EnrichesFromFullArtistEndpointOncePerIdAfterTrackRead()
    {
        var handler = new RoutingHandler((request, _) => Task.FromResult(
            SearchResults(request.RequestUri!) ?? Artist(request.RequestUri!.Segments.Last())));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var api = CreateApi(http);

        var tracks = await api.SearchTracksAsync("token", "Song", 10, default);

        Assert.Equal(2, tracks.Count);
        Assert.Equal(["/v1/search", "/v1/artists/first", "/v1/artists/second"],
            handler.Requests.Select(request => request.Path));
        Assert.All(handler.Requests, request => Assert.Equal("Bearer token", request.Authorization));
        Assert.All(tracks, track =>
        {
            Assert.Equal(["First credited name", "Second credited name"], track.ArtistNames);
            Assert.Equal("First credited name, Second credited name", track.Artist);
            Assert.Equal(["first", "second"], track.ArtistIdentities.Select(credit => credit.ExternalId));
            Assert.Equal(track.ArtistNames, track.ArtistIdentities.Select(credit => credit.Name));
            Assert.All(track.ArtistIdentities, credit =>
            {
                Assert.Equal("spotify", credit.Provider);
                Assert.Equal($"https://images/{credit.ExternalId}", credit.ArtworkUrl);
                Assert.Equal($"https://open.spotify.com/artist/{credit.ExternalId}", credit.ProfileUrl);
                using var raw = JsonDocument.Parse(credit.RawMetadata!);
                Assert.Equal(credit.ExternalId, raw.RootElement.GetProperty("artist").GetProperty("id").GetString());
                Assert.Contains(credit.Name, raw.RootElement.GetProperty("credit").GetString());
            });
            Assert.Equal("https://images/album", track.ImageUrl);
        });
    }

    [Fact]
    public async Task SyncAccountSnapshotsDoNotPromotePlaylistCreditsToPublicCatalog()
    {
        var handler = new RoutingHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/v1/playlists/playlist" => Json(Details),
            "/v1/playlists/playlist/items" => Page([Track("track1", Credits), Track("track2", Credits)], null, 2),
            _ => throw new InvalidOperationException($"Unexpected sync request: {request.RequestUri}")
        }));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var api = CreateApi(http);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var resolver = new SpotifyTrackResolver(db);
        for (var iteration = 0; iteration < 2; iteration++)
        {
            var snapshot = await api.GetPlaylistSyncReadSnapshotAsync("token", "playlist", CancellationToken.None);
            Assert.True(snapshot.IsComplete);
            Assert.Equal(2, snapshot.Items.Count);
            foreach (var item in snapshot.Items)
            {
                Assert.Equal(["First credited name", "Second credited name"], item.Track!.ArtistNames);
                Assert.Equal(["first", "second"], item.Track.ArtistIdentities.Select(credit => credit.ExternalId));
                await resolver.ResolveAsync(item.Track, DateTimeOffset.UtcNow, CancellationToken.None, ownerUserId: 42);
            }
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }

        Assert.Empty(await db.ProviderCatalogItems.ToArrayAsync());
        Assert.Empty(await db.ArtistProviderLinks.ToArrayAsync());
        Assert.Empty(await db.TrackArtistCredits.ToArrayAsync());
        Assert.Empty(await db.Artists.ToArrayAsync());
        var resolvedTracks = await db.Tracks.Include(track => track.ProviderItems).ToArrayAsync();
        Assert.NotEmpty(resolvedTracks);
        Assert.All(resolvedTracks, track =>
        {
            Assert.Null(CatalogFixture.FactsJson(track));
            Assert.Null(ProviderCatalogPolicy.SharedSource(track, DateTimeOffset.UtcNow)?.Id);
            Assert.Null(track.Isrc);
        });
    }

    [Fact]
    public async Task Enrichment_PreservesRoleJoinPhraseAndDifferentCreditedNamesForOneId()
    {
        var handler = new RoutingHandler((request, _) => Task.FromResult(Artist(request.RequestUri!.Segments.Last())));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        ArtistCreditMetadata[] credits = [
            new() { Provider = "spotify", ExternalId = "first", Name = "Alias", Role = TrackArtistRole.Primary, JoinPhrase = " feat. ", RawMetadata = "original credit" },
            new() { Provider = "spotify", ExternalId = "first", Name = "Guest alias", Role = TrackArtistRole.Featured }
        ];
        var track = new SpotifyTrackSnapshot("track", "Song", "Alias feat. Guest alias", ["Alias", "Guest alias"],
            null, null, "https://open.spotify.com/track/track", null, null, 180, null, 0) { ArtistIdentities = credits };

        var enriched = Assert.Single(await CreateApi(http).EnrichArtistMetadataAsync("token", [track], CancellationToken.None));

        Assert.Single(handler.ArtistIds);
        Assert.Equal(track.Artist, enriched.Artist);
        Assert.Equal(credits.Select(credit => credit.Name), enriched.ArtistIdentities.Select(credit => credit.Name));
        Assert.Equal(credits.Select(credit => credit.Role), enriched.ArtistIdentities.Select(credit => credit.Role));
        Assert.Equal(" feat. ", enriched.ArtistIdentities[0].JoinPhrase);
        Assert.Contains("original credit", enriched.ArtistIdentities[0].RawMetadata);
    }

    [Theory]
    [InlineData(401, 1)]
    [InlineData(403, 1)]
    [InlineData(404, 2)]
    [InlineData(429, 1)]
    [InlineData(503, 1)]
    public async Task OptionalHttpFailures_PreserveSearchResultsAndCreditsWithoutRepeatedRequests(int status, int lookups)
    {
        var cooldown = new SpotifyCooldown(TimeProvider.System);
        var handler = new RoutingHandler((request, _) =>
        {
            var response = SearchResults(request.RequestUri!) ?? Json("""{"error":{"message":"Unavailable"}}""", (HttpStatusCode)status);
            if ((int)response.StatusCode == 429)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return Task.FromResult(response);
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var api = CreateApi(http, cooldown);

        var result = await api.SearchTracksAsync("token", "Song", 10, default);

        Assert.Equal([0, 1], result.Select(track => track.Position));
        Assert.Equal(lookups, handler.ArtistIds.Count());
        Assert.All(result, track => Assert.All(track.ArtistIdentities, credit =>
        {
            Assert.Null(credit.ArtworkUrl);
            Assert.Equal($"https://open.spotify.com/artist/{credit.ExternalId}", credit.ProfileUrl);
        }));
        if (status == 429)
        {
            var requestCount = handler.Requests.Count;
            var failure = await Assert.ThrowsAsync<PlatformApiException>(() => api.SearchTracksAsync("other-token", "Song", 10, CancellationToken.None));
            Assert.Equal("spotify_rate_limited", failure.Code);
            var syncFailure = await Assert.ThrowsAsync<PlatformApiException>(() =>
                api.GetPlaylistSyncReadSnapshotAsync("token", "playlist", default));
            Assert.Equal("spotify_rate_limited", syncFailure.Code);
            Assert.Equal(requestCount, handler.Requests.Count);
            Assert.True(cooldown.NotBefore > DateTimeOffset.UtcNow.AddMinutes(59));
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("null-images")]
    [InlineData("null-image")]
    [InlineData("wrong-id")]
    [InlineData("malformed")]
    [InlineData("transport")]
    [InlineData("timeout")]
    public async Task OptionalMetadataProblems_DoNotFailSearchOrUseAlbumArtwork(string problem)
    {
        var handler = new RoutingHandler((request, _) =>
        {
            if (SearchResults(request.RequestUri!) is { } read) return Task.FromResult(read);
            return problem switch
            {
                "missing" => Task.FromResult(Json($$"""{"id":"{{request.RequestUri!.Segments.Last()}}","images":[]}""")),
                "null-images" => Task.FromResult(Json($$"""{"id":"{{request.RequestUri!.Segments.Last()}}","images":null}""")),
                "null-image" => Task.FromResult(Json($$"""{"id":"{{request.RequestUri!.Segments.Last()}}","images":[null]}""")),
                "wrong-id" => Task.FromResult(Artist("unrelated")),
                "malformed" => Task.FromResult(Json("not json")),
                "transport" => Task.FromException<HttpResponseMessage>(new HttpRequestException("Connection failed")),
                _ => Task.FromException<HttpResponseMessage>(new TaskCanceledException("HTTP timeout"))
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };

        var tracks = await CreateApi(http).SearchTracksAsync("token", "Song", 10, default);

        Assert.Equal(2, tracks.Count);
        Assert.All(tracks, track => Assert.All(track.ArtistIdentities, credit => Assert.Null(credit.ArtworkUrl)));
        Assert.Equal(problem is "malformed" or "transport" or "timeout" ? 1 : 2, handler.ArtistIds.Count());
    }

    [Fact]
    public async Task CallerCancellationDuringSearchEnrichment_Propagates()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new RoutingHandler((request, ct) =>
        {
            if (SearchResults(request.RequestUri!) is { } response) return Task.FromResult(response);
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Artist("first"));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateApi(http).SearchTracksAsync("token", "Song", 10, cancellation.Token));

        Assert.Single(handler.ArtistIds);
    }

    [Fact]
    public async Task PlaylistReadUsesCreditsAcrossAllPagesWithoutCallingArtistEndpoints()
    {
        var tracks = Enumerable.Range(0, 60).Select(index => Track($"track{index}",
            [new { id = $"artist{index}", name = $"Artist {index}" }])).ToArray();
        var handler = new RoutingHandler((request, _) => Task.FromResult(request.RequestUri!.PathAndQuery switch
        {
            "/v1/playlists/playlist/items?limit=50&offset=0" => Page(tracks[..50], "next", tracks.Length),
            "/v1/playlists/playlist/items?limit=50&offset=50" => Page(tracks[50..], null, tracks.Length),
            _ => throw new InvalidOperationException("The playlist read sent an unexpected request.")
        }));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };

        var result = await CreateApi(http).GetPlaylistItemsAsync("token", "playlist", CancellationToken.None);

        Assert.Equal(60, result.Count);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(result, (track, index) =>
        {
            Assert.Equal(index, track.Position);
            Assert.Equal($"Artist {index}", track.Artist);
            var credit = Assert.Single(track.ArtistIdentities);
            Assert.Equal($"artist{index}", credit.ExternalId);
            Assert.Equal(track.Artist, credit.Name);
            Assert.Null(credit.ArtworkUrl);
        });
    }

    [Fact]
    public async Task PlaylistReadStopsWhenCallerCancelsDuringPagination()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new RoutingHandler((request, ct) =>
        {
            Assert.Equal("/v1/playlists/playlist/items", request.RequestUri!.AbsolutePath);
            if (request.RequestUri.Query == "?limit=50&offset=0")
                return Task.FromResult(Page([Track("track1", Credits)], "next", 3));

            Assert.Equal("?limit=50&offset=50", request.RequestUri.Query);
            cancellation.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The playlist request did not receive caller cancellation.");
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateApi(http).GetPlaylistItemsAsync("token", "playlist", cancellation.Token));

        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData(8)]
    [InlineData(51)]
    public async Task SyncReadUsesPlaylistCreditsWithoutCallingArtistEndpoints(int count)
    {
        var tracks = Enumerable.Range(0, count).Select(index => Track($"track{index}",
        [
            new { id = $"artist{index}", name = $"Artist {index}" },
            new { id = $"guest{index}", name = $"Guest {index}", external_urls = new { spotify = $"https://open.spotify.com/artist/guest{index}" } }
        ])).ToArray();
        var handler = new RoutingHandler((request, _) => Task.FromResult(request.RequestUri!.PathAndQuery switch
        {
            "/v1/playlists/playlist" => Json(Details),
            "/v1/playlists/playlist/items?limit=50&offset=0&additional_types=episode"
                => Page(tracks.Take(50).ToArray(), count > 50 ? "next" : null, count),
            "/v1/playlists/playlist/items?limit=50&offset=50&additional_types=episode"
                => Page(tracks[50..], null, count),
            _ => throw new InvalidOperationException($"Unexpected sync request: {request.RequestUri}")
        }));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };

        var snapshot = await CreateApi(http).GetPlaylistSyncReadSnapshotAsync("token", "playlist", default);

        Assert.True(snapshot.IsComplete);
        Assert.Equal("revision", snapshot.SnapshotId);
        Assert.Equal(count, snapshot.Items.Count);
        Assert.All(snapshot.Items, (item, index) =>
        {
            Assert.Equal(index, item.Position);
            var track = Assert.IsType<SpotifyTrackSnapshot>(item.Track);
            Assert.Equal($"track{index}", track.Id);
            Assert.Equal($"Artist {index}, Guest {index}", track.Artist);
            Assert.Equal([$"Artist {index}", $"Guest {index}"], track.ArtistNames);
            Assert.Equal(track.ArtistNames, track.ArtistIdentities.Select(credit => credit.Name));
            Assert.Equal([$"artist{index}", $"guest{index}"], track.ArtistIdentities.Select(credit => credit.ExternalId));
            Assert.All(track.ArtistIdentities, credit =>
            {
                Assert.Equal("spotify", credit.Provider);
                Assert.Null(credit.ArtworkUrl);
            });
            Assert.Equal($"https://open.spotify.com/artist/guest{index}", track.ArtistIdentities[1].ProfileUrl);
            Assert.Equal("https://images/album", track.ImageUrl);
        });
        Assert.Equal(count > 50 ? 4 : 3, handler.Requests.Count);
        Assert.Empty(handler.ArtistIds);
    }

    [Fact]
    public async Task SyncReadPropagatesCancellationDuringClosingRevisionRead()
    {
        using var cancellation = new CancellationTokenSource();
        var metadataReads = 0;
        var handler = new RoutingHandler((request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath == "/v1/playlists/playlist/items")
                return Task.FromResult(Page([Track("track1", Credits)], null, 1));
            Assert.Equal("/v1/playlists/playlist", request.RequestUri.AbsolutePath);
            if (++metadataReads == 2)
            {
                cancellation.Cancel();
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The closing revision request did not receive caller cancellation.");
            }
            return Task.FromResult(Json(Details));
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateApi(http).GetPlaylistSyncReadSnapshotAsync("token", "playlist", cancellation.Token));

        Assert.Equal(2, metadataReads);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task SearchEnrichment_KeepsAuthorizationResultsWithinEachOperation()
    {
        var handler = new RoutingHandler((request, _) => Task.FromResult(SearchResults(request.RequestUri!)
            ?? (request.Headers.Authorization!.Parameter == "token" ? Json("{}", HttpStatusCode.Forbidden)
                : Artist(request.RequestUri!.Segments.Last()))));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var api = CreateApi(http);

        var first = await api.SearchTracksAsync("token", "Song", 10, CancellationToken.None);
        var second = await api.SearchTracksAsync("other-token", "Song", 10, CancellationToken.None);
        var third = await api.SearchTracksAsync("token", "Song", 10, CancellationToken.None);

        Assert.All(first, track => Assert.All(track.ArtistIdentities, credit => Assert.Null(credit.ArtworkUrl)));
        Assert.All(second, track => Assert.All(track.ArtistIdentities, credit => Assert.NotNull(credit.ArtworkUrl)));
        Assert.All(third, track => Assert.All(track.ArtistIdentities, credit => Assert.Null(credit.ArtworkUrl)));
        Assert.Equal(["first", "first", "second", "first"], handler.ArtistIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingSearch_EnrichesAfterAllQueriesAndDeduplicatesAcrossResults(bool rateLimited)
    {
        var searches = 0;
        var handler = new RoutingHandler((request, _) => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/token" => Json("""{"access_token":"token","expires_in":3600}"""),
            "/v1/search" => Json(JsonSerializer.Serialize(new { tracks = new { items = new[] {
                Track($"track{++searches}", Credits, searches == 1 ? "GBABC2400001" : "USABC2400001") } } })),
            _ => rateLimited ? Json("""{"error":{"message":"Wait"}}""", HttpStatusCode.TooManyRequests)
                : Artist(request.RequestUri.Segments.Last())
        }));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
        var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
        var api = CreateApi(http);
        var provider = new SpotifySearchProvider(api,
            new SpotifyCatalogTokenProvider(api, options, TimeProvider.System, new SpotifyCatalogTokenCache()));
        var observation = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
            SourceType = "youtube", ExternalId = "video", Title = "Song", Artist = "First credited name, Second credited name", MatchStatus = "pending",
            PrivateInputJson = JsonSerializer.Serialize(new TrackObservationMetadata { Isrc = "USABC2400001" })
         };

        var candidates = await provider.SearchAsync(ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow)!, CancellationToken.None);

        Assert.Equal(2, searches);
        Assert.NotEmpty(candidates);
        Assert.Equal(rateLimited ? new[] { "first" } : ["first", "second"], handler.ArtistIds);
        Assert.All(candidates, candidate =>
        {
            Assert.Equal(["First credited name", "Second credited name"], candidate.ArtistCredits);
            Assert.Equal(candidate.ArtistCredits, candidate.ArtistIdentities.Select(credit => credit.Name));
            Assert.All(candidate.ArtistIdentities, credit => Assert.Equal(rateLimited ? null : $"https://images/{credit.ExternalId}", credit.ArtworkUrl));
        });
        var lastSearch = handler.Requests.FindLastIndex(request => request.Path == "/v1/search");
        var firstArtist = handler.Requests.FindIndex(request => request.Path.StartsWith("/v1/artists/"));
        Assert.True(firstArtist > lastSearch);
    }

    private static SpotifyApiClient CreateApi(HttpClient http, SpotifyCooldown? cooldown = null)
        => new(http, Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" }),
            new NoDelay(), cooldown ?? new SpotifyCooldown(TimeProvider.System));

    private static HttpResponseMessage? SearchResults(Uri uri)
        => uri.AbsolutePath == "/v1/search"
            ? Json(JsonSerializer.Serialize(new { tracks = new { items = new[] { Track("track1", Credits), Track("track2", Credits) } } }))
            : null;

    // Track artists deliberately contain only the SimplifiedArtistObject fields.
    private static object Track(string id, object[] artists, string isrc = "USABC2400001") => new
    {
        type = "track", id, name = "Song", artists, duration_ms = 180000,
        external_ids = new { isrc }, album = new { name = "Album", images = new[] { new { url = "https://images/album" } } }
    };

    private static HttpResponseMessage Page(object[] tracks, string? next, int total)
        => Json(JsonSerializer.Serialize(new { items = tracks.Select(item => new { is_local = false, item }), next, total }));

    private static HttpResponseMessage Artist(string id) => Json(JsonSerializer.Serialize(new
    {
        id, name = "Different canonical name", images = new[] { new { url = $"https://images/{id}" } },
        external_urls = new { spotify = $"https://open.spotify.com/artist/{id}" }
    }));

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class RoutingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public List<(string Path, string? Authorization)> Requests { get; } = [];
        public IEnumerable<string> ArtistIds => Requests.Where(request => request.Path.StartsWith("/v1/artists/"))
            .Select(request => request.Path.Split('/').Last());
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString()));
            return respond(request, cancellationToken);
        }
    }

    private sealed class NoDelay : ISpotifyRetryDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
