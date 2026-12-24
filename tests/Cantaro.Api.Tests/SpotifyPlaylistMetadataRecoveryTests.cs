using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyPlaylistMetadataRecoveryTests : PlaylistUnmatchedReviewTestBase
{
    [Fact]
    public async Task Read_RenewsOwnerDisplayInputWithoutChangingTheRecordingOrReceipt()
    {
        await using var scenario = await Scenario.CreateAsync(1);
        var db = scenario.Scope.Db;
        var library = new MusicLibraryQueryService(db);
        var before = await db.TrackObservations.AsNoTracking().Include(source => source.ProviderCatalogItem).SingleAsync();
        Assert.Equal("Unavailable source", Assert.Single((await library.GetLibraryAsync(scenario.Account.UserId, default)).Songs).Title);

        var track = Assert.Single((await scenario.ReadAsync()).Tracks);

        Assert.Equal([before.ExternalId], scenario.Handler.CatalogRequests);
        Assert.Equal(before.TrackId, track.TrackId);
        Assert.Equal(before.Id, track.ObservationId);
        Assert.NotNull(track.ReadScope);
        Assert.Null(track.ReadScope.DeferredSpotify);
        var after = await db.TrackObservations.AsNoTracking().Include(source => source.ProviderCatalogItem).SingleAsync();
        Assert.Equal(before.TrackId, after.TrackId);
        Assert.Equal(before.ProviderCatalogItemId, after.ProviderCatalogItemId);
        Assert.Equal(TrackMatchingStatuses.Matched, after.MatchStatus);
        Assert.Equal(ObservationInputKind.Public, after.InputKind);
        Assert.Null(after.MatchProvenanceJson);
        Assert.Null(after.PrivateInputJson);
        Assert.Null(after.Title);
        Assert.Null(after.ProviderCatalogItem!.TrackId);
        Assert.Equal(RecordingAssociationState.Unknown, after.ProviderCatalogItem.AssociationState);
        Assert.Null(after.ProviderCatalogItem.AssociationFactsRevision);
        var song = Assert.Single((await library.GetLibraryAsync(scenario.Account.UserId, default)).Songs);
        Assert.Equal("Public track 0", song.Title);
        Assert.Equal("Public artist", song.Artist);
        Assert.Null(ObservationInput.Read(after, scenario.Account.UserId + 1, DateTimeOffset.UtcNow));
        Assert.Equal(scenario.Scope.Link.BaselineJson,
            await db.ServicePlaylistMappings.Select(link => link.BaselineJson).SingleAsync());
    }

    [Fact]
    public async Task Sync_ContinuesBoundedMetadataRefreshEvenWithAnUnreadableYouTubeLink()
    {
        var count = SpotifyPlaylistCatalogRefresh.MaxLookups * 2 + 1;
        await using var scenario = await Scenario.CreateAsync(count);
        var db = scenario.Scope.Db;
        var scope = scenario.Scope;
        var account = new ConnectedServiceAccount
        {
            UserId = scope.UserId, Service = "youtube", ExternalAccountId = "youtube-account", ConnectionState = "connected"
        };
        var youtubeLink = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, UserId = scope.UserId, Service = "youtube",
            ConnectedServiceAccount = account, ExternalAccountId = account.ExternalAccountId,
            ServicePlaylistId = "youtube-playlist", SyncMode = "bidirectional"
        };
        db.ServicePlaylistMappings.Add(youtubeLink);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var youtube = new UnreadableYouTube();
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider, youtube], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);

        for (var pass = 1; pass <= 2; pass++)
        {
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, null, default);

            Assert.Equal(pass * SpotifyPlaylistCatalogRefresh.MaxLookups, scenario.Handler.CatalogRequests.Count);
            Assert.Equal(0, youtube.Reads);
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == scope.Link.Id);
            Assert.Equal("pending", link.LastSyncStatus);
            Assert.NotNull(link.NextAttemptAt);
            Assert.Equal(0, link.AttemptCount);
        }

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, null, default);

        Assert.Equal(scenario.Handler.Ids, scenario.Handler.CatalogRequests);
        Assert.Equal(1, youtube.Reads);
        Assert.Equal("error", await db.ServicePlaylistMappings.Where(link => link.Id == youtubeLink.Id)
            .Select(link => link.LastSyncStatus).SingleAsync());
        var observations = await db.TrackObservations.AsNoTracking().Include(source => source.ProviderCatalogItem).ToListAsync();
        Assert.Equal(count, observations.Count);
        Assert.All(observations, source =>
        {
            Assert.NotNull(ObservationInput.Read(source, scenario.Account.UserId, DateTimeOffset.UtcNow));
            Assert.Null(source.ProviderCatalogItem!.TrackId);
        });
        Assert.Equal(count, await db.PlaylistEntries.CountAsync());
    }

    [Fact]
    public async Task Read_DoesNotRecoverMetadataFromAnExportWithAnInvalidReceipt()
    {
        await using var scenario = await Scenario.CreateAsync(1);
        var scope = scenario.Scope;
        var baseline = PlaylistSyncBaseline.Parse(scope.Link.BaselineJson)!;
        var receipt = baseline.Items[0];
        baseline.Items[0] = receipt with { DestinationBinding = receipt.DestinationBinding! with { MappingId = Guid.NewGuid() } };
        scope.Link.BaselineJson = baseline.Serialize();
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.ReadAsync());

        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scenario.Handler.CatalogRequests);
        var item = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync();
        Assert.Null(ProviderCatalogPolicy.ReadFacts(item, DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, CatalogVisibility.Public)]
    [InlineData(HttpStatusCode.NotFound, CatalogVisibility.Withdrawn)]
    public async Task Read_KeepsMetadataHiddenWhenSpotifyCannotVerifyTheItem(HttpStatusCode status, CatalogVisibility visibility)
    {
        await using var scenario = await Scenario.CreateAsync(1);
        scenario.Handler.CatalogFailure = status;

        if (visibility == CatalogVisibility.Withdrawn)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.ReadAsync());
            Assert.Equal("remote_changed", error.Code);
        }
        else
        {
            var track = Assert.Single((await scenario.ReadAsync()).Tracks);
            Assert.NotNull(track.ReadScope);
        }

        Assert.Single(scenario.Handler.CatalogRequests);
        var source = await scenario.Scope.Db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem).SingleAsync();
        Assert.Equal(visibility, source.ProviderCatalogItem!.VisibilityState);
        Assert.Null(ObservationInput.Read(source, scenario.Account.UserId, DateTimeOffset.UtcNow));
        Assert.Null(source.PrivateInputJson);
    }

    private sealed class Scenario(Scope scope, HttpClient http, SpotifyHandler handler, SpotifyPlaylistSyncProvider provider,
        PlatformAccountContext account) : IAsyncDisposable
    {
        public Scope Scope => scope;
        public SpotifyHandler Handler => handler;
        public SpotifyPlaylistSyncProvider Provider => provider;
        public PlatformAccountContext Account => account;

        public Task<PlaylistRemoteSnapshot> ReadAsync() => provider.ReadAsync(account, scope.Link.ServicePlaylistId, default);

        public static async Task<Scenario> CreateAsync(int count)
        {
            var scope = await Scope.CreateAsync("spotify", relational: true);
            var db = scope.Db;
            var linked = await db.ConnectedServiceAccounts.SingleAsync();
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            linked.EncryptedAccessToken = encryption.Encrypt("account-read-token");
            var account = new PlatformAccountContext(scope.UserId, linked.Id, linked.ExternalAccountId);
            var now = DateTimeOffset.UtcNow;
            var ids = Enumerable.Range(0, count).Select(index => $"track{index}").ToArray();
            var receipts = new List<PlaylistSyncItem>(count);
            for (var index = 0; index < count; index++)
            {
                var id = ids[index];
                var entry = index == 0 ? scope.Entry : scope.AddEntry("Unused", id);
                var source = entry.TrackObservation ?? db.TrackObservations.Local.Single(item => item.Id == entry.TrackObservationId);
                var catalogItem = new ProviderCatalogItem
                {
                    Id = Guid.NewGuid(), SourceType = "spotify", ExternalId = id,
                    FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = $"Expired title {index}" }),
                    VisibilityState = CatalogVisibility.Public, VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
                    VerifiedAt = now.AddDays(-31), RevalidateAfter = now.AddDays(-1), Revision = 1
                };
                source.SourceType = "spotify";
                source.ExternalId = id;
                ObservationInput.SetPublic(source, catalogItem);
                entry.SourceService = "spotify";
                entry.Position = index;
                db.Add(catalogItem);
                db.Add(new PlaylistExportAttempt
                {
                    UserId = scope.UserId, Service = "spotify", ExternalAccountId = linked.ExternalAccountId,
                    ServicePlaylistId = scope.Link.ServicePlaylistId, ExternalTrackId = id
                });
                receipts.Add(new(entry.TrackId, source.Id, id, "spotify", PlaylistDestinationBinding.From(scope.Link, entry)));
            }
            scope.Link.BaselineName = scope.Playlist.Name;
            scope.Link.BaselineJson = new PlaylistSyncBaseline(receipts, "snapshot").Serialize();
            await db.SaveChangesAsync();

            var handler = new SpotifyHandler(scope.Link.ServicePlaylistId, scope.Playlist.Name, ids);
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
            var options = Options.Create(new SpotifyOptions { ClientId = "client", ClientSecret = "secret" });
            var api = new SpotifyApiClient(http, options, new NoDelay(), new SpotifyCooldown(TimeProvider.System));
            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(db.Database.GetConnectionString()).Options;
            var scopes = new SpotifyTestServiceScopeFactory(dbOptions);
            var tokens = new SpotifyTokenManager(db, api, encryption, TimeProvider.System, scopes);
            var catalogTokens = new SpotifyCatalogTokenProvider(api, options, TimeProvider.System, new SpotifyCatalogTokenCache());
            var catalog = new ProviderCatalogAcquisition(new ProviderCatalogStore(scopes, TimeProvider.System),
                api, catalogTokens, TimeProvider.System);
            var provider = new SpotifyPlaylistSyncProvider(db, api, tokens, [],
                new TrackMatchingService(db, [], NullLogger<TrackMatchingService>.Instance),
                new PlaylistCanonicalReconciliationService(db), Options.Create(new TrackMatchingOptions()), catalog);
            return new(scope, http, handler, provider, account);
        }

        public async ValueTask DisposeAsync()
        {
            http.Dispose();
            await scope.DisposeAsync();
        }
    }

    private sealed class SpotifyHandler(string playlistId, string name, string[] ids) : HttpMessageHandler
    {
        public IReadOnlyList<string> Ids => ids;
        public List<string> CatalogRequests { get; } = [];
        public HttpStatusCode? CatalogFailure { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/token")
                return Reply(new { access_token = "application-token", expires_in = 3600, token_type = "Bearer" });
            if (path.StartsWith("/v1/tracks/", StringComparison.Ordinal))
            {
                Assert.Equal("application-token", request.Headers.Authorization?.Parameter);
                var id = path["/v1/tracks/".Length..];
                CatalogRequests.Add(id);
                if (CatalogFailure is { } status)
                    return Task.FromResult(new HttpResponseMessage(status)
                    {
                        Content = JsonContent.Create(new { error = new { status = (int)status } })
                    });
                return Reply(Track(id, $"Public track {Array.IndexOf(ids, id)}"));
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("account-read-token", request.Headers.Authorization?.Parameter);
            return path switch
            {
                "/v1/me" => Reply(new { id = "account" }),
                _ when path == $"/v1/playlists/{playlistId}" => Reply(new { id = playlistId, name, snapshot_id = "snapshot" }),
                _ when path == $"/v1/playlists/{playlistId}/items" => Reply(new
                {
                    items = ids.Select(id => new { is_local = false, item = Track(id, "Private playlist title") }),
                    total = ids.Length
                }),
                _ => throw new InvalidOperationException($"Unexpected Spotify request {path}")
            };
        }

        private static object Track(string id, string name) => new
        {
            id, name, type = "track", duration_ms = 180000,
            artists = new[] { new { name = "Public artist" } }
        };

        private static Task<HttpResponseMessage> Reply(object body) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) });
    }

    private sealed class UnreadableYouTube : IPlaylistSyncProvider
    {
        public string PlatformId => "youtube";
        public int Reads { get; private set; }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            Reads++;
            throw new PlatformApiException("remote_changed", "YouTube occurrence could not be verified.", 409);
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account,
            CancellationToken ct) => throw new InvalidOperationException();
        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new InvalidOperationException();
    }
}
