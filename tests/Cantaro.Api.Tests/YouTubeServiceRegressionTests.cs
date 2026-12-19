using System.Net;
using System.Text;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Google.Apis.Http;
using Google.Apis.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class YouTubeServiceRegressionTests
{
    [Fact]
    public async Task PlaylistSongsReturnAvailableDurationsFromTheExistingVideoLookup()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        var account = await SeedAccountAsync(db);
        var wire = new Wire(request => request.RequestUri!.Segments[^1] switch
        {
            "playlistItems" => """
                {"items":[
                  {"snippet":{"position":0,"title":"Unavailable song"},"contentDetails":{"videoId":"missing"}},
                  {"snippet":{"position":1,"title":"Known duration"},"contentDetails":{"videoId":"known"}},
                  {"snippet":{"position":2,"title":"Unknown duration"},"contentDetails":{"videoId":"unknown"}}
                ]}
                """,
            "videos" => """
                {"items":[{"id":"known","contentDetails":{"duration":"PT3M33S"}},{"id":"unknown"}]}
                """,
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });
        IPlatformService platform = new YouTubePlatformService(CreateService(db, wire), null!);

        var songs = await platform.GetPlaylistSongsAsync(account.UserId, "playlist", CancellationToken.None);

        Assert.Collection(songs,
            song =>
            {
                Assert.Equal("known", song.Id);
                Assert.Equal(0, song.Index);
                Assert.Equal(213, song.DurationSeconds);
            },
            song =>
            {
                Assert.Equal("unknown", song.Id);
                Assert.Equal(1, song.Index);
                Assert.Null(song.DurationSeconds);
            });
        Assert.Equal(2, wire.RequestCount);
    }

    [Fact]
    public async Task PlaylistSongsPropagateRequestCancellationToTheVideoLookup()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        var account = await SeedAccountAsync(db);
        using var cancellation = new CancellationTokenSource();
        var wire = new Wire((request, cancellationToken) =>
        {
            if (request.RequestUri!.Segments[^1] == "playlistItems")
            {
                return """
                    {"nextPageToken":"next","items":[
                      {"snippet":{"position":0,"title":"Song"},"contentDetails":{"videoId":"video"}}
                    ]}
                    """;
            }

            Assert.Equal("videos", request.RequestUri.Segments[^1]);
            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException("The video lookup did not observe request cancellation.");
        });
        IPlatformService platform = new YouTubePlatformService(CreateService(db, wire), null!);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            platform.GetPlaylistSongsAsync(account.UserId, "playlist", cancellation.Token));

        Assert.Equal(2, wire.RequestCount);
    }

    [Theory]
    [InlineData("disconnect", "insert")]
    [InlineData("channel", "move")]
    [InlineData("scope", "delete")]
    [InlineData("version", "insert")]
    [InlineData("refresh token", "delete")]
    [InlineData("removed account", "move")]
    public async Task WriteSessionStopsBeforeNextMutationWhenAccountChanges(string change, string nextMutation)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        var accountContext = await SeedAccountAsync(db);
        var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("playlistItems", request.RequestUri!.Segments[^1]);
            return """{"id":"inserted-item"}""";
        });
        IYouTubePlaylistClient client = CreateService(db, wire);
        await using var session = await client.OpenWriteSessionAsync(accountContext, default);

        Assert.Equal("inserted-item", await session.InsertPlaylistItemAsync("playlist", "video", 0, default));

        await using var updater = new ApplicationDbContext(options);
        var account = await updater.ConnectedServiceAccounts.SingleAsync();
        switch (change)
        {
            case "disconnect": account.ConnectionState = "disconnected"; break;
            case "channel": account.ExternalAccountId = "other-channel"; break;
            case "scope": account.Scopes = "https://www.googleapis.com/auth/youtube.readonly"; break;
            case "version": account.TokenVersion++; break;
            case "refresh token": account.EncryptedRefreshToken = null; break;
            case "removed account": updater.ConnectedServiceAccounts.Remove(account); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        await updater.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => nextMutation switch
        {
            "insert" => session.InsertPlaylistItemAsync("playlist", "next-video", 1, default),
            "move" => session.MovePlaylistItemAsync("playlist", new("inserted-item", "video", 0), 1, default),
            "delete" => session.DeletePlaylistItemAsync("inserted-item", default),
            _ => throw new ArgumentOutOfRangeException(nameof(nextMutation))
        });

        Assert.Equal("youtube_credentials_changed", error.Code);
        Assert.Equal(1, wire.RequestCount);
    }

    [Theory]
    [InlineData(3539, 1)]
    [InlineData(3540, 2)]
    [InlineData(3600, 2)]
    public async Task WriteSessionRenewsAccessTokenOnlyWhenWithinOneMinuteOfExpiry(
        int elapsedSeconds, int expectedRefreshes)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
        var account = await SeedAccountAsync(db, encryption.Encrypt("refresh-token"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["YouTube:ClientId"] = "client",
            ["YouTube:ClientSecret"] = "secret"
        }).Build();
        var clock = new FakeTimeProvider();
        var refreshes = 0;
        var writeTokens = new List<string?>();
        var wire = new Wire(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            if (request.RequestUri!.Segments[^1] == "token")
                return $$"""{"access_token":"access-{{++refreshes}}","expires_in":3600,"token_type":"Bearer"}""";

            Assert.Equal("playlistItems", request.RequestUri.Segments[^1]);
            writeTokens.Add(request.Headers.Authorization?.Parameter);
            return $$"""{"id":"item-{{writeTokens.Count}}"}""";
        });
        IYouTubePlaylistClient client = new YouTubeService(configuration, db, encryption,
            NullLogger<YouTubeService>.Instance, wire, clock);

        await using (var session = await client.OpenWriteSessionAsync(account, default))
        {
            Assert.Equal("item-1", await session.InsertPlaylistItemAsync("playlist", "first", 0, default));
            Assert.Equal(2, wire.CreatedHandlers);
            Assert.Equal(1, wire.DisposedHandlers);

            clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));

            Assert.Equal("item-2", await session.InsertPlaylistItemAsync("playlist", "second", 1, default));
            Assert.Equal(expectedRefreshes * 2, wire.CreatedHandlers);
            Assert.Equal(wire.CreatedHandlers - 1, wire.DisposedHandlers);
        }

        Assert.Equal(expectedRefreshes, refreshes);
        Assert.Equal(["access-1", $"access-{expectedRefreshes}"], writeTokens);
        Assert.Equal(wire.CreatedHandlers, wire.DisposedHandlers);
    }

    [Fact]
    public async Task SearchWithdrawsOnlyRequestedVideosWithExplicitNonpublicStatus()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        var account = await SeedAccountAsync(db);
        await using var services = new ServiceCollection().AddScoped(_ => new ApplicationDbContext(options))
            .BuildServiceProvider();
        var clock = new FakeTimeProvider();
        var catalog = new ProviderCatalogStore(services.GetRequiredService<IServiceScopeFactory>(), clock);
        string[] unchangedIds = ["missing", "untitled", "blank-title", "unknown-status", "unexpected"];
        var saved = await catalog.RecordVerifiedBatchAsync("youtube", CatalogVerificationMethods.YouTubePublicVideo,
            unchangedIds.Concat(["private", "unlisted"])
                .Select(id => (id, new ProviderCatalogFacts { Title = $"Saved {id}" })).ToArray(), [], default);
        clock.Advance(TimeSpan.FromHours(1));
        var wire = new Wire(request => request.RequestUri!.Segments[^1] switch
        {
            "search" => """
                {"items":[{"id":{"videoId":"missing"}},{"id":{"videoId":"untitled"}},
                 {"id":{"videoId":"blank-title"}},{"id":{"videoId":"unknown-status"}},
                 {"id":{"videoId":"private"}},{"id":{"videoId":"unlisted"}},{"id":{"videoId":"new"}}]}
                """,
            "videos" => """
                {"items":[{"id":"untitled","status":{"privacyStatus":"public"}},
                 {"id":"blank-title","snippet":{"title":"  "},"status":{"privacyStatus":"public"}},
                 {"id":"unknown-status","snippet":{"title":"Unknown"}},
                 {"id":"private","status":{"privacyStatus":"private"}},
                 {"id":"unlisted","status":{"privacyStatus":"unlisted"}},
                 {"id":"unexpected","status":{"privacyStatus":"private"}},
                 {"id":"new","snippet":{"title":"New track"},"status":{"privacyStatus":"public"}}]}
                """,
            _ => throw new InvalidOperationException($"Unexpected request: {request.RequestUri}")
        });

        var candidates = await CreateService(db, wire, catalog).SearchVideoCandidatesAsync(account,
            new ObservationInput { SourceType = "spotify", ExternalId = "source", Title = "New track" }, default);

        var rows = await db.ProviderCatalogItems.AsNoTracking().ToDictionaryAsync(item => item.ExternalId);
        var candidate = Assert.Single(candidates);
        Assert.Equal("new", candidate.ExternalId);
        Assert.Equal(rows["new"].Id, candidate.ProviderCatalogItemId);
        Assert.Equal(CatalogVisibility.Public, rows["new"].VisibilityState);
        foreach (var before in saved)
        {
            var after = rows[before.ExternalId];
            if (unchangedIds.Contains(before.ExternalId))
            {
                Assert.Equal(CatalogVisibility.Public, after.VisibilityState);
                Assert.Equal(before.Revision, after.Revision);
                Assert.Equal(before.FactsJson, after.FactsJson);
                Assert.Equal(before.VerifiedAt, after.VerifiedAt);
                Assert.Equal(before.RevalidateAfter, after.RevalidateAfter);
            }
            else
            {
                Assert.Equal(CatalogVisibility.Withdrawn, after.VisibilityState);
                Assert.Equal(before.Revision + 1, after.Revision);
            }
        }
        Assert.Equal(2, wire.RequestCount);
    }

    private static async Task<PlatformAccountContext> SeedAccountAsync(
        ApplicationDbContext db, string encryptedRefreshToken = "fake-token")
    {
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(TestUserFactory.Create(7, "youtube-regression@example.test"));
        var account = new ConnectedServiceAccount
        {
            UserId = 7, Service = "youtube", ExternalAccountId = "channel", ConnectionState = "connected",
            TokenVersion = 1, EncryptedRefreshToken = encryptedRefreshToken, Scopes = "https://www.googleapis.com/auth/youtube.force-ssl"
        };
        db.ConnectedServiceAccounts.Add(account);
        await db.SaveChangesAsync();
        return new PlatformAccountContext(account.UserId, account.Id, account.ExternalAccountId);
    }

    private static YouTubeService CreateService(ApplicationDbContext db, Wire wire, ProviderCatalogStore? catalog = null)
        => new(new ConfigurationBuilder().Build(), db,
            new TokenEncryptionService(new EphemeralDataProtectionProvider()), NullLogger<YouTubeService>.Instance,
            (_, _) => Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(new BaseClientService.Initializer
            {
                HttpClientFactory = wire,
                ApplicationName = "Cantaro.Test"
            })), catalog);

    private sealed class Wire(Func<HttpRequestMessage, CancellationToken, string> respond) : HttpClientFactory
    {
        public Wire(Func<HttpRequestMessage, string> respond) : this((request, _) => respond(request)) { }

        public int RequestCount { get; private set; }
        public int CreatedHandlers { get; private set; }
        public int DisposedHandlers { get; private set; }

        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args)
        {
            CreatedHandlers++;
            return new Handler((request, cancellationToken) =>
            {
                RequestCount++;
                return respond(request, cancellationToken);
            }, () => DisposedHandlers++);
        }

        private sealed class Handler(
            Func<HttpRequestMessage, CancellationToken, string> respond, Action onDispose) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(respond(request, cancellationToken), Encoding.UTF8, "application/json")
                });

            protected override void Dispose(bool disposing)
            {
                if (disposing) onDispose();
                base.Dispose(disposing);
            }
        }
    }
}
