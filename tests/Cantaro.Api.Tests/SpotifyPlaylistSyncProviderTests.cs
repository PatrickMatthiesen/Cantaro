using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SpotifyPlaylistSyncProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task PlaylistOperations_ReuseProfileForSameAccountAndToken()
    {
        await using var scope = await TestScope.CreateAsync();

        Assert.Single(await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None));
        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", CancellationToken.None);
        await scope.Provider.RenameAsync(scope.Account, "playlist1", "Renamed", CancellationToken.None);

        Assert.Equal("playlist1", snapshot.Id);
        Assert.Single(scope.Handler.ProfileRequests);
        Assert.Single(scope.Handler.Requests, request => request.Method == HttpMethod.Put);
    }

    [Theory]
    [InlineData("Playlist", true)]
    [InlineData("Old title", false)]
    public async Task GuardedRenameChecksTheCurrentTitleWithoutReadingTracks(string expectedName, bool writes)
    {
        await using var scope = await TestScope.CreateAsync();

        var failure = await Record.ExceptionAsync(() =>
            scope.Provider.RenameAsync(scope.Account, "playlist1", "New title", expectedName, default));

        if (writes)
            Assert.Null(failure);
        else
            Assert.Equal("remote_changed", Assert.IsType<PlatformApiException>(failure).Code);
        Assert.Equal(writes ? 1 : 0, scope.Handler.Requests.Count(request => request.Method == HttpMethod.Put));
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Path.EndsWith("/items"));
    }

    [Fact]
    public async Task ProfileValidation_RechecksWhenTokenOrLinkedAccountChanges()
    {
        await using var scope = await TestScope.CreateAsync();

        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        await scope.ChangeTokenAsync("second-token", 1);
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        Assert.Equal(["first-token", "second-token"], scope.Handler.ProfileRequests);

        await scope.ChangeExternalAccountIdAsync("new-account");
        scope.Handler.ProfileId = "new-account";
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        Assert.Equal(["first-token", "second-token", "second-token"], scope.Handler.ProfileRequests);

        await scope.ChangeTokenAsync("third-token", 2);
        scope.Handler.ProfileId = "wrong-account";
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None));
        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Equal(4, scope.Handler.ProfileRequests.Count);
        Assert.Equal(3, scope.Handler.Requests.Count(request => request.Path == "/v1/me/playlists"));
    }

    [Fact]
    public async Task ProfileValidation_RechecksWhenProviderInstanceSwitchesAccounts()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);

        var otherAccount = await scope.AddSecondAccountAsync();
        scope.Handler.ProfileId = "other-user";
        await scope.Provider.ListPlaylistsAsync(otherAccount, CancellationToken.None);

        Assert.Equal(2, scope.Handler.ProfileRequests.Count);
        Assert.Equal(["first-token", "first-token"], scope.Handler.ProfileRequests);

        scope.Handler.ProfileId = "spotify-user";
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);
        Assert.Equal(3, scope.Handler.ProfileRequests.Count);
    }

    [Fact]
    public async Task DisconnectedAccount_CannotReuseValidatedProfile()
    {
        await using var scope = await TestScope.CreateAsync();
        await scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None);

        await scope.ChangeConnectionStateAsync("reconnect_required");
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ListPlaylistsAsync(scope.Account, CancellationToken.None));

        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Single(scope.Handler.ProfileRequests);
        Assert.Single(scope.Handler.Requests, request => request.Path == "/v1/me/playlists");
    }

    [Fact]
    public async Task CatalogueResolution_UsesLocalConnectionWithoutProfileRequestPerTrack()
    {
        await using var scope = await TestScope.CreateAsync();
        var entries = await scope.AddUnmatchedEntriesAsync(3);

        foreach (var entry in entries)
            Assert.Null(await scope.Provider.ResolveAsync(scope.Account, entry, CancellationToken.None));

        Assert.Contains(scope.Handler.Requests, request => request.Path == "/v1/search");
        Assert.Empty(scope.Handler.ProfileRequests);
        await scope.ChangeConnectionStateAsync("reconnect_required");
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Provider.ResolveAsync(scope.Account, entries[0], CancellationToken.None));
        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Empty(scope.Handler.ProfileRequests);
    }

    [Fact]
    public async Task ResolveAsync_FindsDestinationWithoutFetchingArtistDetails()
    {
        await using var scope = await TestScope.CreateAsync();
        var entry = Assert.Single(await scope.AddUnmatchedEntriesAsync(1));
        var observation = await scope.Db.TrackObservations.SingleAsync();
        observation.DurationSeconds = 180;
        var track = new Track { Id = Guid.NewGuid(), CreatedAt = Now, UpdatedAt = Now };
        scope.Db.Tracks.Add(track);
        entry.TrackId = track.Id;
        await scope.Db.SaveChangesAsync();
        scope.Handler.SearchTrackTitle = observation.Title;

        var destinationId = await scope.Provider.ResolveAsync(scope.Account, entry, CancellationToken.None);

        Assert.Equal("destination-track", destinationId);
        Assert.Equal([(HttpMethod.Post, "/api/token"), (HttpMethod.Get, "/v1/search")], scope.Handler.Requests);
    }

    [Fact]
    public async Task AccountReadsKeepDifferentOwnersSnapshotsSeparate()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackTitle = "Alice account title";
        var alice = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);
        var bobAccount = await scope.AddSecondAccountAsync();
        scope.Handler.ProfileId = "other-user";
        scope.Handler.TrackTitle = "Bob account title";
        var bob = await scope.Provider.ReadAsync(bobAccount, "playlist1", default);
        var observations = await scope.Db.TrackObservations.AsNoTracking().OrderBy(x => x.OwnerUserId).ToArrayAsync();
        Assert.Equal(2, observations.Length);
        Assert.Equal("Alice account title", observations.Single(x => x.OwnerUserId == scope.Account.UserId).Title);
        Assert.Equal("Bob account title", observations.Single(x => x.OwnerUserId == bobAccount.UserId).Title);
        Assert.NotEqual(alice.Tracks.Single().ObservationId, bob.Tracks.Single().ObservationId);
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToArrayAsync());
    }

    [Fact]
    public async Task AccountReadPreservesNotMusic()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.Tracks = [("rejected", "New provider title")];
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scope.Account.UserId, SourceType = "spotify", ExternalId = "rejected",
            InputKind = ObservationInputKind.Private, Title = "Old provider title", MatchStatus = TrackMatchingStatuses.NotMusic
        };
        scope.Db.Add(observation);
        await scope.Db.SaveChangesAsync();

        var item = Assert.Single((await scope.Provider.ReadAsync(scope.Account, "playlist1", default)).Tracks);
        Assert.Equal(observation.Id, item.ObservationId);
        Assert.Null(item.TrackId);
        var stored = await scope.Db.TrackObservations.AsNoTracking().SingleAsync();
        Assert.Equal(TrackMatchingStatuses.NotMusic, stored.MatchStatus);
        Assert.Null(stored.TrackId);
        Assert.Empty(await scope.Db.Tracks.ToListAsync());
    }

    [Fact]
    public async Task LargeColdPlaylist_UsesBoundedRequestsAndKeepsPrivateObservations()
    {
        await using var scope = await TestScope.CreateAsync();
        var tracks = Enumerable.Range(0, 150).Select(index => (Id: $"track-{index}", Title: $"Song {index}")).ToArray();
        scope.Handler.Tracks = [.. tracks, tracks[0]];

        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);

        Assert.Equal(scope.Handler.Tracks.Select(track => track.Id), snapshot.Tracks.Select(track => track.ExternalId));
        Assert.Equal(snapshot.Tracks[0].ObservationId, snapshot.Tracks[^1].ObservationId);
        Assert.Single(scope.Handler.ProfileRequests);
        Assert.Equal(2, scope.Handler.Requests.Count(request => request.Path == "/v1/playlists/playlist1"));
        Assert.Equal(4, scope.Handler.Requests.Count(request => request.Path == "/v1/playlists/playlist1/items"));
        Assert.InRange(scope.Handler.Requests.Count, 7, 8);
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Path == "/api/token"
            || request.Path.StartsWith("/v1/tracks", StringComparison.Ordinal));
        var observations = await scope.Db.TrackObservations.AsNoTracking().ToArrayAsync();
        Assert.Equal(tracks.Length, observations.Length);
        Assert.All(observations, observation =>
        {
            Assert.Equal(scope.Account.UserId, observation.OwnerUserId);
            Assert.Equal(ObservationInputKind.Private, observation.InputKind);
            Assert.Null(observation.ProviderCatalogItemId);
            Assert.NotNull(observation.TrackId);
        });
        Assert.Empty(await scope.Db.ProviderCatalogItems.ToArrayAsync());
    }

    [Fact]
    public async Task PlaylistRead_UsesIndependentCurrentFactsAndPreservesVerifiedTrackIdentity()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.Tracks = [("current", "Account title"), ("unassociated", "Another account title"), ("expired", "Private title")];
        var now = DateTimeOffset.UtcNow;
        var canonical = new Track { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
        var current = CatalogItem("current", now.AddDays(1));
        var unassociated = CatalogItem("unassociated", now.AddDays(1));
        var expired = CatalogItem("expired", now.AddMinutes(-1));
        scope.Db.Tracks.Add(canonical);
        scope.Db.ProviderCatalogItems.AddRange(current, unassociated, expired);
        Assert.True(await new ProviderRecordingAssociations(scope.Db)
            .TryAssociateAsync(canonical, current, null, providerOrigin: true, default));
        await scope.Db.SaveChangesAsync();

        var snapshot = await scope.Provider.ReadAsync(scope.Account, "playlist1", default);

        Assert.Equal(canonical.Id, snapshot.Tracks[0].TrackId);
        var observations = await scope.Db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
            .ToDictionaryAsync(item => item.ExternalId);
        Assert.Equal(current.Id, observations["current"].ProviderCatalogItemId);
        Assert.Equal(unassociated.Id, observations["unassociated"].ProviderCatalogItemId);
        Assert.All(new[] { observations["current"], observations["unassociated"] }, observation =>
        {
            Assert.Equal(ObservationInputKind.Public, observation.InputKind);
            Assert.Null(observation.Title);
            Assert.Equal($"Catalog title {observation.ExternalId}", ObservationInput.Read(observation, scope.Account.UserId, now)?.Title);
        });
        Assert.Equal(ObservationInputKind.Private, observations["expired"].InputKind);
        Assert.Equal("Private title", observations["expired"].Title);
        Assert.Null(observations["expired"].ProviderCatalogItemId);
        var storedExpired = await scope.Db.ProviderCatalogItems.AsNoTracking().SingleAsync(item => item.Id == expired.Id);
        Assert.Equal(expired.RevalidateAfter, storedExpired.RevalidateAfter);
        Assert.Null(storedExpired.TrackId);
        Assert.DoesNotContain(scope.Handler.Requests, request => request.Path == "/api/token"
            || request.Path.StartsWith("/v1/tracks", StringComparison.Ordinal));

        ProviderCatalogItem CatalogItem(string id, DateTimeOffset revalidateAfter) => new()
        {
            Id = Guid.NewGuid(), SourceType = SpotifyService.ServiceName, ExternalId = id,
            Revision = 1, VisibilityState = CatalogVisibility.Public,
            VerificationMethod = CatalogVerificationMethods.SpotifyApplication,
            VerifiedAt = now.AddDays(-1), RevalidateAfter = revalidateAfter,
            FactsJson = JsonSerializer.Serialize(new ProviderCatalogFacts { Title = $"Catalog title {id}", Artist = "Catalog artist" })
        };
    }

    private sealed class TestScope : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly HttpClient _httpClient;
        private readonly ApplicationDbContext _dbContext;
        private readonly TokenEncryptionService _encryption;

        private TestScope(SqliteConnection connection, HttpClient httpClient,
            ApplicationDbContext dbContext, TokenEncryptionService encryption,
            PlaylistHandler handler, SpotifyPlaylistSyncProvider provider, PlatformAccountContext account)
        {
            _connection = connection;
            _httpClient = httpClient;
            _dbContext = dbContext;
            _encryption = encryption;
            Handler = handler;
            Provider = provider;
            Account = account;
        }

        public ApplicationDbContext Db => _dbContext;
        public PlaylistHandler Handler { get; }
        public SpotifyPlaylistSyncProvider Provider { get; }
        public PlatformAccountContext Account { get; }

        public Task ChangeTokenAsync(string token, long version)
        {
            var encryptedToken = _encryption.Encrypt(token);
            return _dbContext.ConnectedServiceAccounts
                .Where(account => account.Id == Account.ConnectedServiceAccountId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(account => account.EncryptedAccessToken, encryptedToken)
                    .SetProperty(account => account.TokenVersion, version));
        }

        public Task ChangeExternalAccountIdAsync(string externalAccountId)
            => _dbContext.ConnectedServiceAccounts
                .Where(account => account.Id == Account.ConnectedServiceAccountId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(account => account.ExternalAccountId, externalAccountId));

        public Task ChangeConnectionStateAsync(string state)
            => _dbContext.ConnectedServiceAccounts
                .Where(account => account.Id == Account.ConnectedServiceAccountId)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(account => account.ConnectionState, state));

        public async Task<PlatformAccountContext> AddSecondAccountAsync()
        {
            const int userId = 88;
            _dbContext.Users.Add(new User
            {
                Id = userId, UserName = "other-spotify-provider-test",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            });
            var account = new ConnectedServiceAccount
            {
                UserId = userId, Service = SpotifyService.ServiceName,
                ExternalAccountId = "other-user", ConnectionState = "connected",
                EncryptedAccessToken = _encryption.Encrypt("first-token"),
                EncryptedRefreshToken = _encryption.Encrypt("refresh-token"),
                TokenExpiresAt = Now.AddHours(1).UtcDateTime,
                RefreshTokenExpiresAt = Now.AddDays(1).UtcDateTime,
                Scopes = "playlist-read-private playlist-modify-private",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            };
            _dbContext.ConnectedServiceAccounts.Add(account);
            await _dbContext.SaveChangesAsync();
            return new PlatformAccountContext(userId, account.Id);
        }

        public async Task<PlaylistEntry[]> AddUnmatchedEntriesAsync(int count)
        {
            var playlist = new Playlist
            {
                Id = Guid.NewGuid(), UserId = Account.UserId, Name = "Source",
                CreatedAt = Now, UpdatedAt = Now
            };
            _dbContext.Playlists.Add(playlist);
            var entries = Enumerable.Range(0, count).Select(index =>
            {
                var observation = new TrackObservation
                {
            InputKind = ObservationInputKind.Private,
                    Id = Guid.NewGuid(), OwnerUserId = Account.UserId,
                    SourceType = "youtube", ExternalId = $"video-{index}",
                    Title = $"Song {index}", Artist = "Artist", MatchStatus = TrackMatchingStatuses.Pending
                };
                _dbContext.TrackObservations.Add(observation);
                return new PlaylistEntry
                { OwnerUserId = Account.UserId,
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, TrackObservationId = observation.Id,
                    Position = index, AddedAt = Now
                };
            }).ToArray();
            _dbContext.PlaylistEntries.AddRange(entries);
            await _dbContext.SaveChangesAsync();
            return entries;
        }

        public static async Task<TestScope> CreateAsync()
        {
            var connectionString = $"Data Source=spotify-sync-provider-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();
            var dbOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connectionString).Options;
            var dbContext = new ApplicationDbContext(dbOptions);
            await dbContext.Database.EnsureCreatedAsync();
            const int userId = 87;
            dbContext.Users.Add(new User
            {
                Id = userId, UserName = "spotify-provider-test",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            });
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            var account = new ConnectedServiceAccount
            {
                UserId = userId, Service = SpotifyService.ServiceName,
                ExternalAccountId = "spotify-user", ConnectionState = "connected",
                EncryptedAccessToken = encryption.Encrypt("first-token"),
                EncryptedRefreshToken = encryption.Encrypt("refresh-token"),
                TokenExpiresAt = Now.AddHours(1).UtcDateTime,
                RefreshTokenExpiresAt = Now.AddDays(1).UtcDateTime,
                Scopes = "playlist-read-private playlist-modify-private",
                CreatedAt = Now.UtcDateTime, UpdatedAt = Now.UtcDateTime
            };
            dbContext.ConnectedServiceAccounts.Add(account);
            await dbContext.SaveChangesAsync();

            var handler = new PlaylistHandler();
            var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://api.spotify.com") };
            var spotifyOptions = Options.Create(new SpotifyOptions
            {
                ClientId = "client", ClientSecret = "secret"
            });
            var apiClient = new SpotifyApiClient(httpClient, spotifyOptions, new NoDelay());
            var scopeFactory = new SpotifyTestServiceScopeFactory(dbOptions);
            var tokenManager = new SpotifyTokenManager(dbContext, apiClient, encryption,
                new FixedTimeProvider(), scopeFactory);
            var catalogTokens = new SpotifyCatalogTokenProvider(apiClient, spotifyOptions, TimeProvider.System,
                new SpotifyCatalogTokenCache());
            var searchProvider = new SpotifySearchProvider(apiClient, catalogTokens);
            var publicCatalog = new ProviderCatalogAcquisition(new ProviderCatalogStore(scopeFactory, TimeProvider.System),
                apiClient, catalogTokens, TimeProvider.System);
            var provider = new SpotifyPlaylistSyncProvider(dbContext, apiClient, tokenManager,
                [searchProvider], null!, null!,
                Options.Create(new TrackMatchingOptions()), publicCatalog);
            return new TestScope(connection, httpClient, dbContext, encryption, handler, provider,
                new PlatformAccountContext(userId, account.Id));
        }

        public async ValueTask DisposeAsync()
        {
            _httpClient.Dispose();
            await _dbContext.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class PlaylistHandler : HttpMessageHandler
    {
        public string? TrackTitle { get; set; }
        public string? SearchTrackTitle { get; set; }
        public IReadOnlyList<(string Id, string Title)>? Tracks { get; set; }
        public string ProfileId { get; set; } = "spotify-user";
        public List<string> ProfileRequests { get; } = [];
        public List<(HttpMethod Method, string Path)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path));
            if (request.Method == HttpMethod.Get && path == "/v1/me")
            {
                ProfileRequests.Add(request.Headers.Authorization?.Parameter ?? "");
                return Task.FromResult(Json(HttpStatusCode.OK, new { id = ProfileId }));
            }
            if (request.Method == HttpMethod.Post && path == "/api/token")
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { access_token = "catalogue-token", expires_in = 3600, token_type = "Bearer" }));
            if (request.Method == HttpMethod.Get && path == "/v1/search")
            {
                object[] items = SearchTrackTitle is null ? [] :
                [
                    new
                    {
                        id = "destination-track", name = SearchTrackTitle, type = "track", duration_ms = 180000,
                        artists = new[] { new { id = "artist", name = "Artist" } }
                    }
                ];
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { tracks = new { items } }));
            }
            if (request.Method == HttpMethod.Get && path == "/v1/artists/artist")
                return Task.FromResult(Json(HttpStatusCode.OK, new { id = "artist", name = "Artist" }));
            if (request.Method == HttpMethod.Get && path == "/v1/me/playlists")
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { items = new[] { new { id = "playlist1", name = "Playlist" } }, next = (string?)null }));
            if (request.Method == HttpMethod.Get && path == "/v1/playlists/playlist1")
                return Task.FromResult(Json(HttpStatusCode.OK, new
                {
                    id = "playlist1", name = "Playlist", snapshot_id = "snapshot1",
                    owner = new { id = ProfileId }, @public = false
                }));
            if (request.Method == HttpMethod.Get && path == "/v1/playlists/playlist1/items")
            {
                var tracks = Tracks ?? (TrackTitle is null ? [] : [("same-provider-id", TrackTitle)]);
                var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                var offset = int.Parse(query["offset"].ToString());
                var limit = int.Parse(query["limit"].ToString());
                return Task.FromResult(Json(HttpStatusCode.OK,
                    new { items = tracks.Skip(offset).Take(limit).Select(track => new {
                        is_local = false, item = new { id = track.Id, name = track.Title, type = "track", duration_ms = 180000,
                            artists = new[] { new { id = "artist", name = "Artist" } },
                            album = new { name = "Album", images = Array.Empty<object>() },
                            external_urls = new { spotify = $"https://open.spotify.com/track/{track.Id}" } }
                    }), total = tracks.Count, next = offset + limit < tracks.Count ? "next-page" : null }));
            }
            if (request.Method == HttpMethod.Put && path == "/v1/playlists/playlist1")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            throw new InvalidOperationException($"Unexpected Spotify request: {request.Method} {request.RequestUri}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body)
            => new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
    }

    private sealed class NoDelay : ISpotifyRetryDelay
    {
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
