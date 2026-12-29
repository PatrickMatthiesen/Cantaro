using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;
using YouTubeClient = Google.Apis.YouTube.v3.YouTubeService;

namespace Cantaro.Api.Tests;

public sealed partial class BidirectionalPlaylistSyncPostgresTests(ITestOutputHelper output)
{
    private const int UserId = 420043;
    private const string PlaylistName = "Road songs";
    private const string SpotifyPlaylistId = "SpotifyPlaylist";
    private const string YouTubePlaylistId = "YouTubePlaylist";
    private const string SpotifyOwner = "spotify-owner";
    private const string YouTubeOwner = "youtube-owner";
    private const string SpotifyToken = "test-spotify-token";

    [PostgresFact]
    public async Task DailySync_PropagatesMembershipChangesInBothDirectionsAndConverges()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var encryptionProvider = new EphemeralDataProtectionProvider();
        var encryption = new TokenEncryptionService(encryptionProvider);
        var configuration = new ConfigurationBuilder().Build();
        var amber = new Recording("Amber");
        var blue = new Recording("Blue");
        var copper = new Recording("Copper");
        var dusk = new Recording("Dusk");
        Recording[] catalog = [amber, blue, copper, dusk];
        var spotify = new SpotifyTransport([amber, blue], catalog);
        var youtube = new YouTubeTransport([amber, blue], catalog);
        using var spotifyHttp = new HttpClient(spotify) { BaseAddress = new Uri("https://api.spotify.com") };

        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = UserId, Name = PlaylistName, SyncEnabled = true };
        db.Users.Add(new User { Id = UserId, UserName = "bidirectional-sync", NormalizedUserName = "BIDIRECTIONAL-SYNC" });
        db.Playlists.Add(playlist);
        foreach (var recording in catalog)
        {
            db.Tracks.Add(new Track { Id = recording.TrackId });
            SeedCatalogItem(db, recording, "spotify", recording.SpotifyId);
            SeedCatalogItem(db, recording, "youtube", recording.VideoId);
        }
        db.PlaylistEntries.AddRange(
            new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = UserId, PlaylistId = playlist.Id, TrackId = amber.TrackId, Position = 0 },
            new PlaylistEntry { Id = Guid.NewGuid(), OwnerUserId = UserId, PlaylistId = playlist.Id, TrackId = blue.TrackId, Position = 1 });
        db.ServicePlaylistMappings.AddRange(
            NewLink(playlist.Id, 81, "spotify", SpotifyPlaylistId, SpotifyOwner, "playlist-read-private playlist-modify-private"),
            NewLink(playlist.Id, 82, "youtube", YouTubePlaylistId, YouTubeOwner, "https://www.googleapis.com/auth/youtube.force-ssl"));
        await db.SaveChangesAsync();

        var commands = new SyncCommands();
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(db.Database.GetConnectionString(),
            npgsql => npgsql.EnableRetryOnFailure(maxRetryCount: 1)).AddInterceptors(commands));
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(encryption);
        services.AddSingleton(Options.Create(new TrackMatchingOptions()));
        services.AddLogging();
        services.AddSingleton<ILogger<PlaylistSyncCoordinator>>(new CoordinatorLogger(output));
        var spotifyOptions = Options.Create(new SpotifyOptions { ClientId = "test-client", ClientSecret = "test-secret" });
        services.AddSingleton(spotifyOptions);
        services.AddSingleton(new SpotifyApiClient(spotifyHttp, spotifyOptions, new SpotifyRetryDelay()));
        services.AddSingleton<SpotifyCatalogTokenCache>();
        services.AddScoped<SpotifyCatalogTokenProvider>();
        services.AddScoped<ITrackMetadataSearchProvider, SpotifySearchProvider>();
        services.AddScoped<SpotifyTokenManager>();
        services.AddScoped<TrackMatchQueue>();
        services.AddScoped<TrackMatchingService>();
        services.AddScoped<PlaylistCanonicalReconciliationService>();
        services.AddScoped(scope => new YouTubeService(configuration, scope.GetRequiredService<ApplicationDbContext>(),
            encryption, NullLogger<YouTubeService>.Instance, (_, _) => Task.FromResult(new YouTubeClient(
                new BaseClientService.Initializer { ApplicationName = "Cantaro sync tests", HttpClientFactory = youtube }))));
        services.AddScoped<IPlaylistSyncProvider, SpotifyPlaylistSyncProvider>();
        services.AddScoped<IPlaylistSyncProvider, YouTubePlaylistSyncProvider>();
        services.AddScoped<IPlaylistWriter, SpotifyPlaylistWriter>();
        services.AddScoped<IPlaylistWriter, YouTubePlaylistWriter>();
        services.AddScoped<PlaylistSyncCoordinator>();
        await using var serviceProvider = services.BuildServiceProvider();
        using (var scope = serviceProvider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>()
                .RunAsync(UserId, playlist.Id, null, default);
        }
        var initial = await AssertSyncedAsync([amber, blue]);
        Assert.Empty(spotify.Replacements);
        Assert.Empty(youtube.InsertedVideoIds);
        Assert.Empty(youtube.DeletedVideoIds);

        using var scheduler = new PlaylistSyncScheduler(serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            configuration, clock, NullLogger<PlaylistSyncScheduler>.Instance);
        spotify.Edit(amber, copper);
        clock.AdvanceDay();
        Assert.True(await scheduler.ProcessNextAsync(default));
        var afterSpotify = await AssertSyncedAsync([amber, copper]);
        Assert.Equal(initial[0], afterSpotify[0]);
        Assert.Empty(spotify.Replacements);
        Assert.Equal(copper.VideoId, Assert.Single(youtube.InsertedVideoIds));
        Assert.Equal(blue.VideoId, Assert.Single(youtube.DeletedVideoIds));

        youtube.Edit(dusk, copper);
        clock.AdvanceDay();
        Assert.True(await scheduler.ProcessNextAsync(default));
        var afterYouTube = await AssertSyncedAsync([dusk, copper]);
        Assert.Equal(afterSpotify[1], afterYouTube[1]);
        Assert.Empty(spotify.Replacements);
        Assert.Equal(amber.SpotifyId, Assert.Single(spotify.Removed));
        Assert.Equal((0, dusk.SpotifyId), Assert.Single(spotify.Inserted));
        Assert.Single(youtube.InsertedVideoIds);
        Assert.Single(youtube.DeletedVideoIds);

        Assert.False(await scheduler.ProcessNextAsync(default));
        clock.AdvanceDay();
        commands.Start();
        Assert.True(await scheduler.ProcessNextAsync(default));
        var stable = commands.Stop();
        WriteReadCounts("Stable sync", stable);
        Assert.Equal(afterYouTube, await AssertSyncedAsync([dusk, copper]));
        Assert.Empty(spotify.Replacements);
        Assert.Single(spotify.Removed);
        Assert.Single(spotify.Inserted);
        Assert.Single(youtube.InsertedVideoIds);
        Assert.Single(youtube.DeletedVideoIds);
        Assert.False(await scheduler.ProcessNextAsync(default));

        AssertSharedEntryGraph(stable);

        // Two separate insertions should leave both existing Spotify items intact.
        youtube.Edit(amber, dusk, blue, copper);
        clock.AdvanceDay();
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.Equal(new[] { amber.SpotifyId, dusk.SpotifyId, copper.SpotifyId }, spotify.TrackIds);
        var fullRunAt = clock.GetUtcNow();
        clock.AdvanceContinuation();
        Assert.True(await scheduler.ProcessNextAsync(default));
        var expanded = await AssertSyncedAsync([amber, dusk, blue, copper], fullRunAt);
        Assert.Equal(afterYouTube, new[] { expanded[1], expanded[3] });
        Assert.Empty(spotify.Replacements);
        Assert.Equal(new[] { (0, dusk.SpotifyId), (0, amber.SpotifyId), (2, blue.SpotifyId) }, spotify.Inserted);
        Assert.Single(spotify.Removed);
        await AssertCheapStatusAndQueueAsync(serviceProvider, encryptionProvider, configuration, commands, playlist.Id, clock.GetUtcNow());

        ServicePlaylistMapping NewLink(Guid playlistId, int accountId, string service, string externalPlaylistId,
            string owner, string scopes) => new()
        {
            Id = Guid.NewGuid(), PlaylistId = playlistId, UserId = UserId, Service = service,
            ServicePlaylistId = externalPlaylistId, ExternalAccountId = owner, ConnectedServiceAccountId = accountId,
            State = "active", SyncMode = "bidirectional",
            ConnectedServiceAccount = new ConnectedServiceAccount
            {
                Id = accountId, UserId = UserId, Service = service, ExternalAccountId = owner, Scopes = scopes,
                EncryptedAccessToken = encryption.Encrypt(SpotifyToken),
                EncryptedRefreshToken = encryption.Encrypt("test-refresh-token"),
                TokenExpiresAt = clock.GetUtcNow().AddDays(7).UtcDateTime
            }
        };

        async Task<Guid[]> AssertSyncedAsync(Recording[] expected, DateTimeOffset? lastFullRun = null)
        {
            var entries = await db.PlaylistEntries.AsNoTracking().Where(entry => entry.PlaylistId == playlist.Id)
                .OrderBy(entry => entry.Position).ToArrayAsync();
            var links = await db.ServicePlaylistMappings.AsNoTracking().Where(link => link.PlaylistId == playlist.Id)
                .ToDictionaryAsync(link => link.Service);
            Assert.Equal(2, links.Count);
            foreach (var link in links.Values)
            {
                Assert.True(link.LastSyncStatus == "success", $"{link.Service}: {link.LastSyncStatus}. {link.LastError}");
                Assert.Equal(0, link.UnresolvedCount);
                Assert.Null(link.PendingWriteJson);
                Assert.Null(link.NextAttemptAt);
                Assert.Equal(link.Service == "youtube" && lastFullRun is { } earlier ? earlier : clock.GetUtcNow(), link.LastSyncedAt);
            }
            Assert.Equal(expected.Select(recording => (Guid?)recording.TrackId), entries.Select(entry => entry.TrackId));
            Assert.Equal(Enumerable.Range(0, expected.Length), entries.Select(entry => entry.Position));
            Assert.Equal(expected.Select(recording => recording.SpotifyId), spotify.TrackIds);
            Assert.Equal(expected.Select(recording => recording.VideoId), youtube.VideoIds);
            await AssertBaselineAsync(db, links["spotify"], spotify.Revision, spotify.TrackIds);
            await AssertBaselineAsync(db, links["youtube"], youtube.Revision, youtube.VideoIds);
            Assert.Equal((lastFullRun ?? clock.GetUtcNow()).AddDays(1), await db.Playlists.AsNoTracking()
                .Where(item => item.Id == playlist.Id).Select(item => item.NextSyncAt).SingleAsync());
            Assert.Empty(await db.TrackMatchQueueItems.AsNoTracking().ToArrayAsync());
            return entries.Select(entry => entry.Id).ToArray();
        }
    }

    private static async Task AssertBaselineAsync(ApplicationDbContext db, ServicePlaylistMapping link, string revision, IEnumerable<string> ids)
    {
        var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, link, default));
        Assert.Equal(revision, baseline.ProviderRevision);
        Assert.Equal(ids, baseline.Items.Select(item => item.ExternalId));
    }

    private static void SeedCatalogItem(ApplicationDbContext db, Recording recording, string service, string externalId)
    {
        var item = new ProviderCatalogItem
        {
            Id = Guid.NewGuid(), SourceType = service, ExternalId = externalId, TrackId = recording.TrackId, FactsJson = "{}"
        };
        CatalogFixture.Verify(item, new ProviderCatalogFacts
        {
            Title = recording.Title, Artist = "Test artist", DurationSeconds = 160
        });
        item.RevalidateAfter = item.VerifiedAt!.Value.AddDays(7);
        db.ProviderCatalogItems.Add(item);
    }

    private sealed record Recording(string Title)
    {
        public Guid TrackId { get; } = Guid.NewGuid();
        public string SpotifyId => "spotify" + Title;
        public string VideoId => "video" + Title;
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void AdvanceDay() => now = now.AddDays(1);
        public void AdvanceContinuation() => now = now.AddSeconds(2);
    }

    private sealed class CoordinatorLogger(ITestOutputHelper output) : ILogger<PlaylistSyncCoordinator>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) output.WriteLine($"{formatter(state, exception)}{Environment.NewLine}{exception}");
        }
    }

    private sealed class SpotifyTransport(Recording[] initial, Recording[] catalog) : HttpMessageHandler
    {
        private string[] _ids = initial.Select(recording => recording.SpotifyId).ToArray();
        private readonly Dictionary<string, string> _titles = catalog.ToDictionary(recording => recording.SpotifyId, recording => recording.Title);
        private int _revision;

        public IReadOnlyList<string> TrackIds => _ids;
        public string Revision => $"spotify-{_revision}";
        public List<string[]> Replacements { get; } = [];
        public List<string> Removed { get; } = [];
        public List<(int Position, string Id)> Inserted { get; } = [];

        public void Edit(params Recording[] recordings)
        {
            _ids = recordings.Select(recording => recording.SpotifyId).ToArray();
            _revision++;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string playlistPath = "/v1/playlists/" + SpotifyPlaylistId;
            Assert.Equal(SpotifyToken, request.Headers.Authorization?.Parameter);
            switch (request.Method.Method, request.RequestUri!.AbsolutePath)
            {
                case ("GET", "/v1/me"):
                    return Json(new { id = SpotifyOwner });
                case ("GET", playlistPath):
                    return Json(new { id = SpotifyPlaylistId, name = PlaylistName, snapshot_id = Revision,
                        owner = new { id = SpotifyOwner }, @public = false });
                case ("GET", playlistPath + "/items"):
                    return Json(new { total = _ids.Length, items = _ids.Select(id => new
                    {
                        is_local = false, item = new { id, name = _titles[id], type = "track", duration_ms = 160000,
                            artists = new[] { new { name = "Test artist" } } }
                    }) });
                case ("DELETE", playlistPath + "/items"):
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        Assert.Equal(Revision, body.RootElement.GetProperty("snapshot_id").GetString());
                        var item = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
                        var removed = item.GetProperty("uri").GetString()!["spotify:track:".Length..];
                        Assert.Contains(removed, _ids);
                        _ids = _ids.Where(id => id != removed).ToArray();
                        Removed.Add(removed);
                    }
                    _revision++;
                    return Json(new { snapshot_id = Revision });
                case ("POST", playlistPath + "/items"):
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var position = body.RootElement.GetProperty("position").GetInt32();
                        var id = Assert.Single(body.RootElement.GetProperty("uris").EnumerateArray()).GetString()!["spotify:track:".Length..];
                        Inserted.Add((position, id));
                        _ids = [.. _ids[..position], id, .. _ids[position..]];
                    }
                    _revision++;
                    return Json(new { snapshot_id = Revision });
                case ("PUT", playlistPath + "/items"):
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        _ids = body.RootElement.GetProperty("uris").EnumerateArray().Select(uri =>
                        {
                            const string prefix = "spotify:track:";
                            var value = uri.GetString()!;
                            Assert.StartsWith(prefix, value);
                            return value[prefix.Length..];
                        }).ToArray();
                    }
                    Replacements.Add(_ids);
                    _revision++;
                    return Json(new { snapshot_id = Revision });
                default:
                    throw new InvalidOperationException($"Unexpected Spotify request {request.Method} {request.RequestUri}");
            }
        }
    }

    private sealed class YouTubeTransport : Google.Apis.Http.IHttpClientFactory
    {
        private readonly Dictionary<string, string> _titles;
        private readonly List<Item> _items = [];
        private int _nextItem;
        private int _revision;

        public YouTubeTransport(Recording[] initial, Recording[] catalog)
        {
            _titles = catalog.ToDictionary(recording => recording.VideoId, recording => recording.Title);
            Edit(initial);
        }

        public IEnumerable<string> VideoIds => _items.Select(item => item.VideoId);
        public string Revision => $"youtube-{_revision}";
        public List<string> InsertedVideoIds { get; } = [];
        public List<string> DeletedVideoIds { get; } = [];

        public void Edit(params Recording[] recordings)
        {
            var existing = _items.ToDictionary(item => item.VideoId);
            _items.Clear();
            foreach (var recording in recordings)
                _items.Add(existing.GetValueOrDefault(recording.VideoId) ?? NewItem(recording.VideoId));
            _revision++;
        }

        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
            => new(new ConfigurableMessageHandler(new Handler(this)));

        private Item NewItem(string videoId) => new($"item-{++_nextItem}", videoId);

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            switch (request.Method.Method, uri.Segments[^1])
            {
                case ("GET", "playlists"):
                    Assert.True(query["id"] == YouTubePlaylistId || query["mine"] == "true");
                    return Json(new { items = new[] { new { id = YouTubePlaylistId, etag = Revision,
                        snippet = new { title = PlaylistName, channelId = YouTubeOwner },
                        contentDetails = new { itemCount = _items.Count } } } });
                case ("GET", "playlistItems"):
                    var ids = query.TryGetValue("id", out var filter) ? filter.ToString().Split(',') : null;
                    if (ids is null) Assert.Equal(YouTubePlaylistId, query["playlistId"].ToString());
                    else Assert.False(query.ContainsKey("playlistId"));
                    return Json(new { items = _items.Select((item, position) => new
                    {
                        id = item.Id, snippet = new { playlistId = YouTubePlaylistId, title = _titles[item.VideoId],
                            position, resourceId = new { videoId = item.VideoId } },
                        contentDetails = new { videoId = item.VideoId }, status = new { privacyStatus = "public" }
                    }).Where(item => ids is null || ids.Contains(item.id)) });
                case ("GET", "videos"):
                    return Json(new { items = query["id"].ToString().Split(',').Select(id => new
                    {
                        id, snippet = new { title = _titles[id], channelTitle = "Test artist" },
                        contentDetails = new { duration = "PT2M40S" }, status = new { privacyStatus = "public" }
                    }) });
                case ("POST", "playlistItems"):
                    {
                        using var content = await request.Content!.ReadAsStreamAsync(ct);
                        using var gzip = request.Content.Headers.ContentEncoding.Contains("gzip")
                            ? new GZipStream(content, CompressionMode.Decompress, leaveOpen: true)
                            : null;
                        using var body = await JsonDocument.ParseAsync(gzip ?? content, cancellationToken: ct);
                        var snippet = body.RootElement.GetProperty("snippet");
                        Assert.Equal(YouTubePlaylistId, snippet.GetProperty("playlistId").GetString());
                        var inserted = NewItem(snippet.GetProperty("resourceId").GetProperty("videoId").GetString()!);
                        var position = int.Parse(snippet.GetProperty("position").ToString(), CultureInfo.InvariantCulture);
                        _items.Insert(position, inserted);
                        InsertedVideoIds.Add(inserted.VideoId);
                        _revision++;
                        return Json(new { id = inserted.Id });
                    }
                case ("DELETE", "playlistItems"):
                    var removed = _items.Single(item => item.Id == query["id"]);
                    _items.Remove(removed);
                    DeletedVideoIds.Add(removed.VideoId);
                    _revision++;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException($"Unexpected YouTube request {request.Method} {request.RequestUri}");
            }
        }

        private sealed record Item(string Id, string VideoId);

        private sealed class Handler(YouTubeTransport transport) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => transport.SendAsync(request, ct);
        }
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}
