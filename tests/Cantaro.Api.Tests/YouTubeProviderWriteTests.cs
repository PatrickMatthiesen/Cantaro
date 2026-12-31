using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Google.Apis.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class YouTubeProviderWriteTests
{
    [Theory]
    [InlineData("name")]
    [InlineData("revision")]
    [InlineData("order")]
    [InlineData("availability")]
    [InlineData("concurrent-name")]
    public async Task GuardedWriteRejectsEditsObservedDuringPreflight(string edit)
    {
        await using var scope = await Scope.CreateAsync();
        scope.Wire.Items.Add(("item-b", "b", true));
        var expected = Snapshot("a", "b");
        switch (edit)
        {
            case "name": scope.Wire.Name = "Edited"; break;
            case "revision": scope.Wire.Revision = "edited"; break;
            case "order": scope.Wire.Items.Reverse(); break;
            case "availability": scope.Wire.Items[1] = ("item-b", "b", false); break;
            case "concurrent-name": scope.Wire.OnItemRead = () => scope.Wire.Name = "Edited"; break;
        }

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["c"], expected, default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Equal(0, scope.Wire.Writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("!missing-playlist-item:0")]
    public async Task GuardedWriteReadsItemsOnceAndReusesAuthorizationAcrossMutations(string? remoteItemId)
    {
        await using var scope = await Scope.CreateAsync();
        var expected = new PlaylistRemoteSnapshot("owned", "Songs",
            [new PlaylistRemoteTrack("a", null, null, "a", 0, RemoteItemId: remoteItemId)], "revision");

        await scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b", "c"], expected, default);

        Assert.Equal(["a", "b", "c"], scope.Wire.Items.Select(item => item.VideoId));
        Assert.Equal(1, scope.Wire.ItemReads);
        Assert.Equal(2, scope.Wire.Writes);
        Assert.Equal(1, scope.Wire.Refreshes);
        Assert.All(scope.Wire.ApiTokens, token => Assert.Equal("access-1", token));
        Assert.Equal(scope.Wire.CreatedClients, scope.Wire.DisposedClients);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppendOmitsPositionForAutomaticallySortedPlaylists(bool batch)
    {
        await using var scope = await Scope.CreateAsync();
        scope.Wire.AutomaticallySorted = true;
        var expected = new PlaylistRemoteSnapshot("owned", "Songs",
            [new PlaylistRemoteTrack("a", null, null, "a", 0, RemoteItemId: "item-a")], "revision");
        IYouTubeAppendBatchWriter writer = scope.Writer;

        if (batch)
        {
            var receipts = new List<string>();
            await writer.AppendBatchAsync(scope.Account, "owned", ["b", "c"], expected, _ => Task.CompletedTask,
                (_, itemId, _) =>
                {
                    receipts.Add(itemId);
                    return Task.CompletedTask;
                }, default);

            Assert.Equal(["inserted-1", "inserted-2"], receipts);
            Assert.Equal(2, scope.Wire.Writes);
        }
        else
        {
            Assert.Equal("inserted-1", await writer.AppendAsync(scope.Account, "owned", ["b"], expected, default));
            Assert.Equal(1, scope.Wire.Writes);
        }
    }

    [Fact]
    public async Task FailedInsertIsNotReplayedAndTheNextGuardRejectsTheOldSnapshot()
    {
        await using var scope = await Scope.CreateAsync();
        scope.Wire.InsertFailure = (503, "backendError");

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b", "c"], Snapshot("a"), default));
        var stale = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b", "c"], Snapshot("a"), default));

        Assert.Equal("youtube_unavailable", failure.Code);
        Assert.Equal("remote_changed", stale.Code);
        Assert.Equal(1, scope.Wire.Writes);
        Assert.Equal(["a", "b"], scope.Wire.Items.Select(item => item.VideoId));
    }

    [Fact]
    public async Task ScopedAccessTokenRefreshesAfterExpiryAndReconnect()
    {
        await using var scope = await Scope.CreateAsync();
        for (var call = 0; call < 2; call++)
            await scope.Writer.ValidateDestinationAsync(scope.Account, "owned", default);
        Assert.Equal(1, scope.Wire.Refreshes);

        scope.Clock.Now += TimeSpan.FromMinutes(60);
        await scope.Writer.ValidateDestinationAsync(scope.Account, "owned", default);
        Assert.Equal(2, scope.Wire.Refreshes);

        await scope.Db.ConnectedServiceAccounts.ExecuteUpdateAsync(setters => setters
            .SetProperty(account => account.EncryptedRefreshToken, scope.Encryption.Encrypt("new-refresh"))
            .SetProperty(account => account.TokenVersion, account => account.TokenVersion + 1));
        await scope.Writer.ValidateDestinationAsync(scope.Account, "owned", default);

        Assert.Equal(3, scope.Wire.Refreshes);
        Assert.Equal(["access-1", "access-1", "access-2", "access-3"], scope.Wire.ApiTokens);
        Assert.Equal(scope.Wire.CreatedClients, scope.Wire.DisposedClients);
    }

    [Theory]
    [InlineData("playlistNotFound", "youtube_playlist_unavailable", 404)]
    [InlineData("videoNotFound", "youtube_item_unavailable", 422)]
    [InlineData("playlistItemNotFound", "youtube_item_unavailable", 422)]
    public async Task WriteDistinguishesMissingPlaylistFromMissingItems(string reason, string code, int status)
    {
        await using var scope = await Scope.CreateAsync();
        scope.Wire.InsertFailure = (404, reason);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b"], Snapshot("a"), default));

        Assert.Equal(code, failure.Code);
        Assert.Equal(status, failure.StatusCode);
        Assert.Equal(1, scope.Wire.Writes);
    }

    [Theory]
    [InlineData("2026-07-12T06:00:00Z")]
    [InlineData("2026-12-12T07:00:00Z")]
    public void DailyQuotaResetsAtMidnightPacificInBothSeasons(string timestamp)
        => Assert.Equal(TimeSpan.FromHours(1), YouTubeApiErrors.UntilQuotaReset(DateTimeOffset.Parse(timestamp)));

    [Fact]
    public async Task DailyQuotaOnReadsAndCreationRetainsRetryAfter()
    {
        await using var scope = await Scope.CreateAsync();
        scope.Wire.ReadFailure = (403, "quotaExceeded");

        var read = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Service.GetSyncReadSnapshotAsync(scope.Account, "owned", default));
        var create = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.CreatePlaylistAsync(scope.Account, "Songs", default));

        Assert.Equal("youtube_rate_limited", read.Code);
        Assert.Equal("youtube_playlist_creation_rejected", create.Code);
        Assert.Equal(429, read.StatusCode);
        Assert.Equal(429, create.StatusCode);
        Assert.InRange(read.RetryAfter!.Value, TimeSpan.Zero, TimeSpan.FromHours(25));
        Assert.InRange(create.RetryAfter!.Value, TimeSpan.Zero, TimeSpan.FromHours(25));
        Assert.Equal(0, scope.Wire.Writes);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("rename")]
    [InlineData("delete")]
    public async Task DailyQuotaIsNormalizedInSearchRenameAndDelete(string operation)
    {
        await using var scope = await Scope.CreateAsync();
        scope.Wire.ReadFailure = (403, "dailyLimitExceeded");
        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => operation switch
        {
            "search" => scope.Service.SearchVideoCandidatesAsync(scope.Account,
                new ObservationInput { SourceType = "spotify", ExternalId = "id", Title = "Song" }, default),
            "rename" => scope.Service.RenamePlaylistForSyncAsync(scope.Account, "owned", "New title", default),
            _ => scope.Service.DeletePlaylistForSyncAsync(scope.Account, "owned", default)
        });

        Assert.Equal("youtube_rate_limited", failure.Code);
        Assert.Equal(429, failure.StatusCode);
        Assert.InRange(failure.RetryAfter!.Value, TimeSpan.Zero, TimeSpan.FromHours(25));
        Assert.Equal(0, scope.Wire.Writes);
    }

    [Theory]
    [InlineData("Songs", true)]
    [InlineData("Old title", false)]
    public async Task GuardedRenameChecksTheCurrentTitleBeforeMutation(string expectedName, bool writes)
    {
        await using var scope = await Scope.CreateAsync();

        var failure = await Record.ExceptionAsync(() =>
            scope.Service.RenamePlaylistForSyncAsync(scope.Account, "owned", "New title", default, expectedName));

        if (writes)
            Assert.Null(failure);
        else
            Assert.Equal("remote_changed", Assert.IsType<PlatformApiException>(failure).Code);
        Assert.Equal(writes ? 1 : 0, scope.Wire.Writes);
        Assert.Equal(0, scope.Wire.ItemReads);
    }

    [Fact]
    public async Task GuardedWriteWithRemoteItemIdsReadsFreshStateAndReusesWriteSession()
    {
        await using var scope = await Scope.CreateAsync();
        var expected = new PlaylistRemoteSnapshot("owned", "Songs",
            [new PlaylistRemoteTrack("a", null, null, "a", 0, RemoteItemId: "item-a")], "revision");

        await scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b", "c", "d", "e", "f"], expected, default);

        Assert.Equal(["a", "b", "c", "d", "e", "f"], scope.Wire.Items.Select(item => item.VideoId));
        Assert.Equal(2, scope.Wire.PlaylistReads);
        Assert.Equal(1, scope.Wire.ItemReads);
        Assert.Equal(1, scope.Wire.VideoReads);
        Assert.Equal(5, scope.Wire.Writes);
        Assert.Equal(1, scope.Wire.Refreshes);
        // One client each for token refresh, preflight reads, and all five inserts.
        Assert.Equal(3, scope.Wire.CreatedClients);
        Assert.Equal(scope.Wire.CreatedClients, scope.Wire.DisposedClients);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task GuardedWriteWithRemoteItemIdsRejectsChangedRevision(bool duringItemRead, int itemReads)
    {
        await using var scope = await Scope.CreateAsync();
        if (duringItemRead)
            scope.Wire.OnItemRead = () => scope.Wire.Revision = "edited-revision";
        else
            scope.Wire.Revision = "edited-revision";
        var expected = new PlaylistRemoteSnapshot("owned", "Songs",
            [new PlaylistRemoteTrack("a", null, null, "a", 0, RemoteItemId: "item-a")], "revision");

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b"], expected, default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Equal(itemReads, scope.Wire.ItemReads);
        Assert.Equal(0, scope.Wire.Writes);
    }

    [Fact]
    public async Task GuardedWriteRejectsChangedVideoAvailabilityWithUnchangedPlaylistMetadata()
    {
        await using var scope = await Scope.CreateAsync();
        var expected = new PlaylistRemoteSnapshot("owned", "Songs",
            [new PlaylistRemoteTrack("a", null, null, "a", 0, RemoteItemId: "item-a")], "revision");
        scope.Wire.UnavailableVideoId = "a";

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b"], expected, default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Equal(1, scope.Wire.VideoReads);
        Assert.Equal(0, scope.Wire.Writes);
    }

    [Fact]
    public async Task GuardedWriteRejectsReplacedItemForSameVideoWithUnchangedPlaylistMetadata()
    {
        await using var scope = await Scope.CreateAsync();
        var expected = new PlaylistRemoteSnapshot("owned", "Songs",
            [new PlaylistRemoteTrack("a", null, null, "a", 0, RemoteItemId: "item-a")], "revision");
        scope.Wire.Items[0] = ("replacement-a", "a", true);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Writer.ReconcileAsync(scope.Account, "owned", ["a", "b"], expected, default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Equal(1, scope.Wire.ItemReads);
        Assert.Equal(0, scope.Wire.Writes);
    }

    [Fact]
    public async Task CredentialRaceReportsDisconnectedAccountInsteadOfStaleRetryError()
    {
        await using var scope = await Scope.CreateAsync();
        var stale = await scope.Db.ConnectedServiceAccounts.AsNoTracking().SingleAsync();
        stale.EncryptedRefreshToken = null;
        await scope.Db.ConnectedServiceAccounts.ExecuteUpdateAsync(setters => setters
            .SetProperty(account => account.ConnectionState, "disconnected")
            .SetProperty(account => account.EncryptedRefreshToken, (string?)null)
            .SetProperty(account => account.TokenVersion, account => account.TokenVersion + 1));

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Service.CreateYouTubeServiceAsync(stale));

        Assert.Equal("account_not_connected", error.Code);
        Assert.Equal(409, error.StatusCode);
    }

    [Fact]
    public async Task SearchVideoCandidatesAsync_BatchesPublicUpsertAndWithdrawalsInOneScope()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var clock = new Clock();
        var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
        db.Users.Add(TestUserFactory.Create(7, "search-batch@example.test"));
        var account = new ConnectedServiceAccount
        {
            UserId = 7, Service = "youtube", ExternalAccountId = "channel", ConnectionState = "connected",
            EncryptedRefreshToken = encryption.Encrypt("refresh"), TokenVersion = 1,
            Scopes = "https://www.googleapis.com/auth/youtube.force-ssl",
            CreatedAt = clock.Now.UtcDateTime, UpdatedAt = clock.Now.UtcDateTime
        };
        db.ConnectedServiceAccounts.Add(account);
        await db.SaveChangesAsync();

        var scopeCount = 0;
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddScoped(_ => new ApplicationDbContext(options))
            .BuildServiceProvider();
        await using var _ = services;
        var countingScopes = new CountingScopeFactory(
            services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            () => Interlocked.Increment(ref scopeCount));
        var catalogStore = new ProviderCatalogStore(countingScopes, clock);
        var wire = new Wire
        {
            SearchVideoResults =
            [
                ("vid-1", "Track One", "Artist A", "public"),
                ("vid-2", "Track Two", "Artist B", "public"),
                ("vid-3", "Track Three", "Artist C", "public"),
                ("vid-priv", "Private Video", "Artist D", "private")
            ]
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["YouTube:ClientId"] = "client",
            ["YouTube:ClientSecret"] = "secret"
        }).Build();
        var youtube = new YouTubeService(config, db, encryption, NullLogger<YouTubeService>.Instance,
            (_, _) => Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(new Google.Apis.Services.BaseClientService.Initializer
            {
                HttpClientFactory = wire,
                ApplicationName = "Cantaro.Test"
            })), catalogStore);

        var candidates = await youtube.SearchVideoCandidatesAsync(
            new PlatformAccountContext(7, account.Id, "channel"),
            new ObservationInput { SourceType = "spotify", ExternalId = "sp-1", Title = "Track One", Artist = "Artist A" },
            default);

        Assert.Equal(3, candidates.Count);
        Assert.All(candidates, c => Assert.NotNull(c.ProviderCatalogItemId));
        Assert.Equal(1, scopeCount);
    }

    private sealed class CountingScopeFactory(
        Microsoft.Extensions.DependencyInjection.IServiceScopeFactory inner,
        Action onCreate) : Microsoft.Extensions.DependencyInjection.IServiceScopeFactory
    {
        public Microsoft.Extensions.DependencyInjection.IServiceScope CreateScope()
        {
            onCreate();
            return inner.CreateScope();
        }
    }

    private static PlaylistRemoteSnapshot Snapshot(params string[] ids)
        => new("owned", "Songs", ids.Select((id, position) => new PlaylistRemoteTrack(id, null, null, id, position)).ToArray(), "revision");

    private sealed class Scope(SqliteConnection connection, ApplicationDbContext db, Wire wire,
        Clock clock, TokenEncryptionService encryption, YouTubeService service, PlatformAccountContext account) : IAsyncDisposable
    {
        public ApplicationDbContext Db => db;
        public Wire Wire => wire;
        public Clock Clock => clock;
        public TokenEncryptionService Encryption => encryption;
        public YouTubeService Service => service;
        public PlatformAccountContext Account => account;
        public YouTubePlaylistWriter Writer { get; } = new(service);

        public static async Task<Scope> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            var clock = new Clock();
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            const int user = 7;
            db.Users.Add(TestUserFactory.Create(user, "youtube-writer@example.test"));
            var account = new ConnectedServiceAccount
            {
                UserId = user, Service = "youtube", ExternalAccountId = "channel", ConnectionState = "connected",
                EncryptedRefreshToken = encryption.Encrypt("refresh"), TokenVersion = 1,
                Scopes = "https://www.googleapis.com/auth/youtube.force-ssl",
                CreatedAt = clock.Now.UtcDateTime, UpdatedAt = clock.Now.UtcDateTime
            };
            db.ConnectedServiceAccounts.Add(account);
            await db.SaveChangesAsync();
            var wire = new Wire();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["YouTube:ClientId"] = "client",
                ["YouTube:ClientSecret"] = "secret"
            }).Build();
            return new Scope(connection, db, wire, clock, encryption, new YouTubeService(config, db, encryption,
                NullLogger<YouTubeService>.Instance, wire, clock), new PlatformAccountContext(user, account.Id, "channel"));
        }

        public async ValueTask DisposeAsync()
        {
            await db.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Wire : Google.Apis.Http.IHttpClientFactory
    {
        public List<(string ItemId, string VideoId, bool Available)> Items { get; } = [("item-a", "a", true)];
        public List<(string VideoId, string Title, string Channel, string Privacy)>? SearchVideoResults { get; init; }
        public string Name { get; set; } = "Songs";
        public string Revision { get; set; } = "revision";
        public string? UnavailableVideoId { get; set; }
        public Action? OnItemRead { get; set; }
        public (int Status, string Reason)? ReadFailure { get; set; }
        public (int Status, string Reason)? InsertFailure { get; set; }
        public bool AutomaticallySorted { get; set; }
        public int Refreshes { get; private set; }
        public int PlaylistReads { get; private set; }
        public int ItemReads { get; private set; }
        public int VideoReads { get; private set; }
        public int Writes { get; private set; }
        public int CreatedClients { get; private set; }
        public int DisposedClients { get; private set; }
        public List<string?> ApiTokens { get; } = [];

        public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
        {
            CreatedClients++;
            var client = new ConfigurableHttpClient(new ConfigurableMessageHandler(new Handler(this)));
            foreach (var initializer in args.Initializers) initializer.Initialize(client);
            return client;
        }

        private sealed class Handler(Wire wire) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var endpoint = request.RequestUri!.Segments[^1];
                if (endpoint == "token")
                    return Json(new { access_token = $"access-{++wire.Refreshes}", expires_in = 3600, token_type = "Bearer" });
                wire.ApiTokens.Add(request.Headers.Authorization?.Parameter);
                if (wire.ReadFailure is { } readError && request.Method == HttpMethod.Get)
                    return Error(readError);
                if (endpoint == "playlists" && request.Method == HttpMethod.Get)
                {
                    wire.PlaylistReads++;
                    return Json(new
                    {
                        items = new[] { new { id = "owned", etag = wire.Revision,
                            snippet = new { title = wire.Name, channelId = "channel" },
                            contentDetails = new { itemCount = wire.Items.Count } } }
                    });
                }
                if (endpoint == "playlistItems" && request.Method == HttpMethod.Get)
                {
                    wire.ItemReads++;
                    wire.OnItemRead?.Invoke();
                    return Json(new
                    {
                        items = wire.Items.Select((item, position) => new { id = item.ItemId,
                            snippet = new { title = item.VideoId, position }, contentDetails = new { videoId = item.VideoId },
                            status = new { privacyStatus = item.Available ? "public" : "private" } })
                    });
                }
                if (endpoint == "search" && request.Method == HttpMethod.Get && wire.SearchVideoResults is not null)
                    return Json(new
                    {
                        items = wire.SearchVideoResults.Select(v => new { id = new { videoId = v.VideoId } })
                    });
                if (endpoint == "videos" && request.Method == HttpMethod.Get)
                {
                    wire.VideoReads++;
                    if (wire.SearchVideoResults is not null)
                        return Json(new
                        {
                            items = wire.SearchVideoResults.Select(v => new
                            {
                                id = v.VideoId,
                                snippet = new { title = v.Title, channelTitle = v.Channel },
                                status = new { privacyStatus = v.Privacy }
                            })
                        });
                    return Json(new { items = wire.Items.Where(item => item.Available && item.VideoId != wire.UnavailableVideoId)
                        .Select(item => new { id = item.VideoId, status = new { privacyStatus = "public" } }) });
                }
                if (endpoint == "playlists" && request.Method == HttpMethod.Put)
                {
                    wire.Writes++;
                    return Json(new { id = "owned" });
                }
                if (endpoint == "playlistItems" && request.Method == HttpMethod.Post)
                {
                    var itemId = $"inserted-{++wire.Writes}";
                    using var content = await request.Content!.ReadAsStreamAsync(cancellationToken);
                    using var gzip = request.Content.Headers.ContentEncoding.Contains("gzip")
                        ? new GZipStream(content, CompressionMode.Decompress, leaveOpen: true)
                        : null;
                    using var body = await JsonDocument.ParseAsync(gzip ?? content, cancellationToken: cancellationToken);
                    var snippet = body.RootElement.GetProperty("snippet");
                    var videoId = snippet.GetProperty("resourceId").GetProperty("videoId").GetString()!;
                    var hasPosition = snippet.TryGetProperty("position", out var position);
                    if (wire.AutomaticallySorted && hasPosition)
                        return Error((400, "manualSortRequired"));
                    if (wire.InsertFailure is not { Status: 404 })
                        wire.Items.Insert(hasPosition ? position.GetInt32() : wire.Items.Count, (itemId, videoId, true));
                    return wire.InsertFailure is { } failure ? Error(failure) : Json(new { id = itemId });
                }
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}.");
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) wire.DisposedClients++;
                base.Dispose(disposing);
            }

            private static HttpResponseMessage Error((int Status, string Reason) error)
                => Json(new { error = new { code = error.Status, message = error.Reason,
                    errors = new[] { new { reason = error.Reason, message = error.Reason } } } }, error.Status);

            private static HttpResponseMessage Json(object payload, int status = 200) =>
                new((HttpStatusCode)status)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
        }
    }
}
