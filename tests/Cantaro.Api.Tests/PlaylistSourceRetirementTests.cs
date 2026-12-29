using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Cantaro.Api.Services.Spotify;
using Google.Apis.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistSourceRetirementTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnlinkRetiresOnlyThatMappingsSource(bool relational)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational);
        var link = await scope.AddLinkAsync("youtube");
        var other = await scope.AddLinkAsync("spotify");

        await scope.Lifecycle.UnlinkAsync(scope.UserId, link.PlaylistId, link.Id, false, false, default);

        await scope.AssertRetiredAsync(link, "unlinked");
        await scope.AssertSourceRetainedAsync(other);
    }

    [Fact]
    public async Task UnlinkRollsBackWhenSourceDeletionFails()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = await scope.AddLinkAsync("youtube");
        await scope.Db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_source_deletion BEFORE DELETE ON PlaylistSourceSnapshots
            BEGIN SELECT RAISE(ABORT, 'Source deletion failed'); END;
            """);

        await Assert.ThrowsAsync<SqliteException>(() => scope.Lifecycle.UnlinkAsync(scope.UserId,
            link.PlaylistId, link.Id, false, false, default));

        Assert.Equal("active", await scope.Db.ServicePlaylistMappings.Select(item => item.State).SingleAsync());
        await scope.AssertSourceRetainedAsync(link);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusingAMappingRetiresItsPreviousSourceBeforeInitialization(bool sameBinding)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var oldId = sameBinding ? "remote-playlist" : "pending:original";
        var oldState = sameBinding ? "unlinked" : "creation_uncertain";
        var link = await scope.AddLinkAsync("youtube", oldState, oldId);
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, link.PlaylistId,
            "youtube", "remote-playlist", default);
        scope.Platform.FailedRead = 3;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Lifecycle.AttachAsync(scope.UserId,
            link.PlaylistId, "youtube", "remote-playlist", "bidirectional", "combine", preview.PreviewToken, default));

        Assert.Equal("Initialization read failed.", error.Message);
        await scope.AssertRetiredAsync(link, "paused", retainDecisions: sameBinding);
        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("remote-playlist", saved.ServicePlaylistId);
        Assert.Equal("combine", saved.InitialMode);
    }

    [Theory]
    [InlineData("spotify", "youtube")]
    [InlineData("youtube", "spotify")]
    public async Task DisconnectRetiresSourcesForAllOfTheAccountsMappings(string service, string otherService)
    {
        await using var scope = await Scope.CreateAsync(service);
        var active = await scope.AddLinkAsync(service);
        var unlinked = await scope.AddLinkAsync(service, "unlinked", "old-copy");
        var other = await scope.AddLinkAsync(otherService);

        await scope.Lifecycle.DisconnectAsync(scope.UserId, service, [new(active.Id, false, false)], default);

        Assert.Equal("disconnected", await scope.Db.ConnectedServiceAccounts.AsNoTracking()
            .Where(item => item.Service == service).Select(item => item.ConnectionState).SingleAsync());
        await scope.AssertRetiredAsync(active, "paused");
        await scope.AssertRetiredAsync(unlinked, "unlinked");
        await scope.AssertSourceRetainedAsync(other);
    }

    [Fact]
    public async Task RemoteDeletionRetiresUnlinkedSourceEvenIfDisconnectFailsLater()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = await scope.AddLinkAsync("youtube");
        scope.Platform.Disconnect = () => throw new InvalidOperationException("Disconnect failed.");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Lifecycle.DisconnectAsync(
            scope.UserId, "youtube", [new(link.Id, true, false)], default));

        Assert.Equal("Disconnect failed.", error.Message);
        Assert.Equal(1, scope.Platform.Deletes);
        await scope.AssertRetiredAsync(link, "unlinked");
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task AuthorizationPreservesTheCurrentBindingAndRetiresAReplacedAccount(string service)
    {
        await using var scope = await Scope.CreateAsync(service);
        var link = await scope.AddLinkAsync(service);

        var same = await scope.AuthorizeAsync(service, link.ExternalAccountId);

        Assert.True(same.TokenVersion > 1);
        await scope.AssertSourceRetainedAsync(link);

        await scope.AuthorizeAsync(service, "replacement");

        await scope.AssertRetiredAsync(link, "paused");

        await scope.AuthorizeAsync(service, link.ExternalAccountId);

        await scope.AssertRetiredAsync(link, "active");
    }

    [PostgresFact]
    public Task PublicationThenUnlinkRetiresThePublishedGeneration()
        => AssertPublicationRaceAsync("spotify", Retirement.Unlink, publicationFirst: true);

    [PostgresFact]
    public Task UnlinkThenPublicationRejectsTheObsoleteCapture()
        => AssertPublicationRaceAsync("spotify", Retirement.Unlink, publicationFirst: false);

    [PostgresFact]
    public Task PublicationThenSpotifyDisconnectRetiresThePublishedGeneration()
        => AssertPublicationRaceAsync("spotify", Retirement.Disconnect, publicationFirst: true);

    [PostgresFact]
    public Task SpotifyDisconnectThenPublicationRejectsTheObsoleteCapture()
        => AssertPublicationRaceAsync("spotify", Retirement.Disconnect, publicationFirst: false);

    [PostgresFact]
    public Task PublicationThenYouTubeDisconnectRetiresThePublishedGeneration()
        => AssertPublicationRaceAsync("youtube", Retirement.Disconnect, publicationFirst: true);

    [PostgresFact]
    public Task YouTubeDisconnectThenPublicationRejectsTheObsoleteCapture()
        => AssertPublicationRaceAsync("youtube", Retirement.Disconnect, publicationFirst: false);

    [PostgresFact]
    public Task PublicationThenSpotifyReplacementRetiresThePublishedGeneration()
        => AssertPublicationRaceAsync("spotify", Retirement.Replace, publicationFirst: true);

    [PostgresFact]
    public Task SpotifyReplacementThenPublicationRejectsTheObsoleteCapture()
        => AssertPublicationRaceAsync("spotify", Retirement.Replace, publicationFirst: false);

    [PostgresFact]
    public Task PublicationThenYouTubeReplacementRetiresThePublishedGeneration()
        => AssertPublicationRaceAsync("youtube", Retirement.Replace, publicationFirst: true);

    [PostgresFact]
    public Task YouTubeReplacementThenPublicationRejectsTheObsoleteCapture()
        => AssertPublicationRaceAsync("youtube", Retirement.Replace, publicationFirst: false);

    private enum Retirement { Unlink, Disconnect, Replace }

    private static async Task AssertPublicationRaceAsync(string service, Retirement retirement, bool publicationFirst)
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        await using var seed = new Scope(new ApplicationDbContext(schema.Options), null, service);
        var db = seed.Db;
        db.Users.Add(new User { Id = seed.UserId, UserName = "source-retirement" });
        await db.SaveChangesAsync();
        var link = await seed.AddLinkAsync(service);
        var unrelated = await seed.AddLinkAsync(service == "spotify" ? "youtube" : "spotify");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        var account = await PlaylistReadAccount.CaptureAsync(db,
            new(link.UserId, link.ConnectedServiceAccountId, link.ExternalAccountId), service, ct);
        var entry = await db.PlaylistEntries.AsNoTracking().SingleAsync(item => item.PlaylistId == link.PlaylistId, ct);
        var slot = new PlaylistRemoteTrack("track", null, null, "Held song", 0,
            RemoteItemId: service == "youtube" ? "playlist-item" : null);
        var raw = new PlaylistRemoteSnapshot(link.ServicePlaylistId, "Remote playlist", [slot], "revision");
        var receipt = new PlaylistSyncItem(entry.TrackId, entry.TrackObservationId, slot.ExternalId, service,
            PlaylistDestinationBinding.From(link, entry)) { RemoteItemId = slot.RemoteItemId };
        var issue = service == "spotify" ? PlaylistSyncIssue.RecordingConflict : PlaylistSyncIssue.DuplicateMatch;
        var readScope = new PlaylistReadScope(link.UserId, link.ConnectedServiceAccountId, link.ExternalAccountId,
            service, link.ServicePlaylistId, null) { Held = new(receipt, issue, null) };
        var materialized = raw with { Tracks = [slot with { ReadScope = readScope }] };
        link.BaselineJson = new PlaylistSyncBaseline([receipt], raw.Revision).Serialize();
        var pendingItem = new PlaylistSyncItem(null, null, "pending-track", service);
        link.PendingWriteJson = new PlaylistSyncBaseline([receipt, pendingItem], raw.Revision)
        {
            TrackWrite = new([slot.ExternalId], [slot.ExternalId, pendingItem.ExternalId!], [])
        }.Serialize();
        await db.ServicePlaylistMappings.Where(item => item.Id == link.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.BaselineJson, link.BaselineJson)
            .SetProperty(item => item.PendingWriteJson, link.PendingWriteJson), ct);

        var capturedAt = DateTimeOffset.UtcNow;
        var generation = await PlaylistMembershipStore.PublishAsync(db, link, account, raw, capturedAt, ct);
        await PlaylistMembershipStore.ClassifyAsync(db, link, account, generation, materialized, ct);
        var held = await db.PlaylistSourceOccurrences.AsNoTracking().SingleAsync(item => item.MappingId == link.Id, ct);
        Assert.Equal((entry.Id, issue), (held.EntryId, held.IssueCode));

        var gate = new CommitGate(ct);
        var waitingName = $"playlist-retirement-{Guid.NewGuid():N}";
        var waitingConnection = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString())
        {
            ApplicationName = waitingName,
            Pooling = false
        };
        await using var first = new Scope(new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(schema.Options)
            .AddInterceptors(gate).Options), null, service);
        await using var second = new Scope(new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>(schema.Options)
            .UseNpgsql(waitingConnection.ConnectionString).Options), null, service);

        var firstPublication = publicationFirst ? PublishAsync(first) : null;
        var firstOperation = firstPublication ?? RetireAsync(first);
        Task? secondOperation = null;
        try
        {
            if (await Task.WhenAny(gate.AtCommit.Task, firstOperation).WaitAsync(ct) == firstOperation)
            {
                await firstOperation;
                Assert.Fail("The first operation finished without opening a retirement or publication transaction.");
            }

            var holderPid = await gate.AtCommit.Task;
            secondOperation = publicationFirst ? RetireAsync(second) : AssertObsoletePublicationAsync();
            using var checks = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            while (!secondOperation.IsCompleted && !await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT FROM pg_stat_activity
                    WHERE application_name = {waitingName} AND {holderPid} = ANY(pg_blocking_pids(pid))
                ) AS "Value"
                """).SingleAsync(ct))
            {
                await checks.WaitForNextTickAsync(ct);
            }
            Assert.False(secondOperation.IsCompleted, "The second operation must wait on the first transaction.");
        }
        finally
        {
            gate.Release.TrySetResult();
            await Task.WhenAll(firstOperation, secondOperation ?? Task.CompletedTask);
        }

        var savedAccount = await db.ConnectedServiceAccounts.AsNoTracking()
            .SingleAsync(item => item.Id == link.ConnectedServiceAccountId, ct);
        var expectedState = retirement == Retirement.Unlink ? "unlinked" : "paused";
        var originalAccountChanged = retirement != Retirement.Unlink;
        var expectedRejection = originalAccountChanged ? service + "_account_changed" : "remote_changed";
        Assert.Equal(retirement == Retirement.Disconnect ? "disconnected" : "connected", savedAccount.ConnectionState);
        Assert.Equal(retirement == Retirement.Replace ? "replacement" : link.ExternalAccountId, savedAccount.ExternalAccountId);
        Assert.Equal(account.TokenVersion + (originalAccountChanged ? 1 : 0), savedAccount.TokenVersion);
        var staleGeneration = firstPublication is null ? generation : await firstPublication;
        if (publicationFirst) Assert.NotEqual(generation, staleGeneration);
        var staleClassification = await AssertClassificationRejectedAsync(account, staleGeneration, expectedRejection);
        if (retirement == Retirement.Unlink)
            Assert.Equal("membership.mapping_changed", staleClassification.DiagnosticReason);
        await seed.AssertRetiredAsync(link, expectedState);
        await seed.AssertSourceRetainedAsync(unrelated);

        if (originalAccountChanged)
        {
            await seed.AuthorizeAsync(service, link.ExternalAccountId);
            var restored = await PlaylistReadAccount.CaptureAsync(db, account.Context, service, ct);
            var rejected = await AssertClassificationRejectedAsync(restored, staleGeneration, "remote_changed");
            Assert.Equal("membership.generation_changed", rejected.DiagnosticReason);
            await seed.AssertRetiredAsync(link, "active");
        }

        Task<Guid> PublishAsync(Scope scope)
            => PlaylistMembershipStore.PublishAsync(scope.Db, link, account, raw, capturedAt.AddSeconds(1), ct);

        async Task AssertObsoletePublicationAsync()
        {
            var rejected = await Assert.ThrowsAsync<PlatformApiException>(() => PublishAsync(second));
            // A publisher that began before the retirement commit may reach either fence.
            if (retirement == Retirement.Unlink || rejected.Code == "remote_changed")
            {
                Assert.Equal("remote_changed", rejected.Code);
                Assert.Equal("membership.mapping_changed", rejected.DiagnosticReason);
            }
            else
                Assert.Equal(service + "_account_changed", rejected.Code);
        }

        async Task RetireAsync(Scope scope)
        {
            switch (retirement)
            {
                case Retirement.Unlink:
                    await scope.Lifecycle.UnlinkAsync(link.UserId, link.PlaylistId, link.Id, false, false, ct);
                    break;
                case Retirement.Disconnect:
                    await scope.DisconnectAsync(service);
                    break;
                case Retirement.Replace:
                    await scope.AuthorizeAsync(service, "replacement");
                    break;
            }
        }

        async Task<PlatformApiException> AssertClassificationRejectedAsync(PlaylistReadAccount readAccount,
            Guid staleGeneration, string code)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
                PlaylistMembershipStore.ClassifyAsync(db, link, readAccount, staleGeneration, materialized, ct));
            Assert.Equal(code, error.Code);
            return error;
        }
    }

    private sealed class CommitGate(CancellationToken timeout) : DbTransactionInterceptor
    {
        public TaskCompletionSource<int> AtCommit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            AtCommit.TrySetResult(((NpgsqlConnection)transaction.Connection!).ProcessID);
            await Release.Task.WaitAsync(timeout);
            return result;
        }
    }

    private sealed class Scope(ApplicationDbContext db, SqliteConnection? connection, string service) : IAsyncDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();
        private readonly EphemeralDataProtectionProvider _protection = new();
        private string _authorizingAccount = "";

        public int UserId => 415;
        public ApplicationDbContext Db => db;
        public FakePlatform Platform { get; } = new(service);
        public PlaylistLinkLifecycleService Lifecycle => new(db, new PlatformRegistry([Platform]), [Platform],
            new PlaylistSyncCoordinator(db, [Platform], [], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance),
            _protection);

        public static async Task<Scope> CreateAsync(string service, bool relational = true)
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>();
            SqliteConnection? connection = null;
            if (relational)
            {
                connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
                await connection.OpenAsync();
                options.UseSqlite(connection);
            }
            else
            {
                options.UseInMemoryDatabase(Guid.NewGuid().ToString());
            }

            var db = relational ? new SqliteLeaseDbContext(options.Options) : new ApplicationDbContext(options.Options);
            await db.Database.EnsureCreatedAsync();
            var result = new Scope(db, connection, service);
            db.Users.Add(new User { Id = result.UserId, UserName = "source-retirement" });
            await db.SaveChangesAsync();
            result.Platform.Disconnect = () => result.DisconnectAsync(service);
            return result;
        }

        public async Task<ServicePlaylistMapping> AddLinkAsync(string platform, string state = "active",
            string remoteId = "remote-playlist")
        {
            var account = await db.ConnectedServiceAccounts.SingleOrDefaultAsync(item => item.Service == platform);
            if (account is null)
            {
                account = new ConnectedServiceAccount
                {
                    UserId = UserId, Service = platform, ExternalAccountId = platform + "-account", TokenVersion = 1,
                    ConnectionState = "connected"
                };
                db.ConnectedServiceAccounts.Add(account);
                await db.SaveChangesAsync();
            }
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = UserId, Name = "Local playlist" };
            var entry = new PlaylistEntry { Id = Guid.NewGuid(), PlaylistId = playlist.Id, OwnerUserId = UserId };
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = UserId, ConnectedServiceAccountId = account.Id,
                ExternalAccountId = account.ExternalAccountId, Service = platform, ServicePlaylistId = remoteId,
                State = state, SyncMode = "bidirectional", BaselineJson = "{}", PendingWriteJson = "{}",
                MatchingProgressJson = "{}"
            };
            db.AddRange(playlist, entry, link,
                new PlaylistSourceSnapshot
                {
                    MappingId = link.Id, Generation = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = UserId,
                    ConnectedServiceAccountId = account.Id, ExternalAccountId = account.ExternalAccountId,
                    Service = platform, ServicePlaylistId = remoteId,
                    TokenVersion = account.TokenVersion, CompletedAt = DateTimeOffset.UtcNow, OccurrenceCount = 1
                },
                new PlaylistSourceOccurrence
                {
                    MappingId = link.Id, Position = 0, ExternalId = "track", IsAvailable = true, EntryId = entry.Id,
                    RemoteItemId = "raw-item", IssueCode = PlaylistSyncIssue.DuplicateMatch, CandidateTrackId = Guid.NewGuid(),
                    HasReceipt = true, AcceptedExternalId = "accepted-track", AcceptedEntryId = entry.Id,
                    AcceptedService = platform, AcceptedRemoteItemId = "accepted-item"
                },
                new PlaylistRecordingDecision
                {
                    MappingId = link.Id, EntryId = entry.Id, EvidenceFingerprint = "evidence", Keep = true
                },
                new PlaylistExportAttempt
                {
                    UserId = UserId, Service = platform, ExternalAccountId = account.ExternalAccountId,
                    ServicePlaylistId = remoteId, ExternalTrackId = "track"
                });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return link;
        }

        public async Task AssertRetiredAsync(ServicePlaylistMapping link, string state, bool retainDecisions = true)
        {
            Assert.False(await db.PlaylistSourceOccurrences.AnyAsync(item => item.MappingId == link.Id));
            Assert.False(await db.PlaylistSourceSnapshots.AnyAsync(item => item.MappingId == link.Id));
            Assert.False(await db.PlaylistRecordingDecisions.AnyAsync(item => item.MappingId == link.Id));
            if (!retainDecisions)
                Assert.False(await db.PlaylistSourceOccurrences.IgnoreQueryFilters().AnyAsync(row => row.MappingId == link.Id));
            else
            {
                var parked = await db.PlaylistSourceOccurrences.IgnoreQueryFilters().AsNoTracking()
                    .SingleAsync(item => item.MappingId == link.Id);
                Assert.True(parked.ReceiptOnly);
                Assert.True(parked.HasReceipt);
                Assert.Equal((0, "accepted-track", link.Service, "accepted-item"),
                    (parked.Position, parked.AcceptedExternalId, parked.AcceptedService, parked.AcceptedRemoteItemId));
                Assert.Equal(await db.PlaylistEntries.Where(entry => entry.PlaylistId == link.PlaylistId)
                    .Select(entry => entry.Id).SingleAsync(), parked.AcceptedEntryId);
                Assert.Null(parked.ExternalId);
                Assert.Null(parked.RemoteItemId);
                Assert.False(parked.IsAvailable);
                Assert.Null(parked.EntryId);
                Assert.Null(parked.IssueCode);
                Assert.Null(parked.CandidateTrackId);
            }
            var saved = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == link.Id);
            Assert.Equal(state, saved.State);
            var expected = retainDecisions ? (link.BaselineJson, link.PendingWriteJson, link.MatchingProgressJson)
                : (null, null, null);
            Assert.Equal(expected,
                (saved.BaselineJson, saved.PendingWriteJson, saved.MatchingProgressJson));
            Assert.True(await db.PlaylistEntries.AnyAsync(entry => entry.PlaylistId == link.PlaylistId));
            Assert.True(await db.PlaylistExportAttempts.AnyAsync(item => item.UserId == link.UserId && item.Service == link.Service
                && item.ExternalAccountId == link.ExternalAccountId && item.ServicePlaylistId == link.ServicePlaylistId
                && item.ExternalTrackId == "track"));
        }

        public async Task AssertSourceRetainedAsync(ServicePlaylistMapping link)
        {
            Assert.Equal(1, await db.PlaylistSourceSnapshots.Where(item => item.MappingId == link.Id)
                .Select(item => item.TokenVersion).SingleAsync());
            Assert.Equal(PlaylistSyncIssue.DuplicateMatch, await db.PlaylistSourceOccurrences
                .Where(item => item.MappingId == link.Id).Select(item => item.IssueCode).SingleAsync());
            Assert.True(await db.PlaylistRecordingDecisions.AnyAsync(item => item.MappingId == link.Id));
        }

        public async Task<ConnectedServiceAccount> AuthorizeAsync(string platform, string externalId)
        {
            _authorizingAccount = externalId;
            const string redirect = "https://cantaro.example/callback";
            using var client = CreateSpotifyClient();
            return platform == "spotify"
                ? await CreateSpotifyService(client).ExchangeCodeAndSaveAsync(UserId, "code", redirect, default)
                : await CreateYouTubeService().ExchangeCodeAndSaveAsync(UserId, "code", redirect);
        }

        public async Task DisconnectAsync(string platform)
        {
            if (platform == "spotify")
            {
                using var client = CreateSpotifyClient();
                await CreateSpotifyService(client).DisconnectAsync(UserId, default);
            }
            else
            {
                await CreateYouTubeService().DisconnectAsync(UserId);
            }
        }

        private HttpClient CreateSpotifyClient() => new(new Wire(Respond))
            { BaseAddress = new Uri("https://api.spotify.com") };

        private SpotifyService CreateSpotifyService(HttpClient client)
        {
            var options = Options.Create(new SpotifyOptions { ClientId = "test", ClientSecret = "test" });
            var api = new SpotifyApiClient(client, options, new SpotifyRetryDelay());
            var encryption = new TokenEncryptionService(_protection);
            var tokens = new SpotifyTokenManager(db, api, encryption, TimeProvider.System,
                _services.GetRequiredService<IServiceScopeFactory>());
            return new SpotifyService(db, api, tokens, encryption, options, TimeProvider.System);
        }

        private YouTubeService CreateYouTubeService() => new(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["YouTube:ClientId"] = "test", ["YouTube:ClientSecret"] = "test" }).Build(),
            db, new TokenEncryptionService(_protection), NullLogger<YouTubeService>.Instance,
            new GoogleWire(Respond), TimeProvider.System);

        private object Respond(HttpRequestMessage request) => request.RequestUri!.Segments[^1] switch
        {
            "token" => new { access_token = "fake-access", refresh_token = "fake-refresh", token_type = "Bearer", expires_in = 3600 },
            "me" => new { account_id = _authorizingAccount, display_name = "Spotify account" },
            "channels" => new { items = new[] { new { id = _authorizingAccount, snippet = new { title = "YouTube account" } } } },
            _ => throw new InvalidOperationException("Unexpected provider request.")
        };

        public async ValueTask DisposeAsync()
        {
            await _services.DisposeAsync();
            await db.DisposeAsync();
            if (connection is not null) await connection.DisposeAsync();
        }
    }

    private sealed class SqliteLeaseDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            // SQLite needs a numeric value for the lease expiry comparison.
            builder.Entity<Playlist>().Property(item => item.SyncLeaseExpiresAt)
                .HasConversion(value => value.HasValue ? (long?)value.Value.UtcTicks : null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
        }
    }

    private sealed class GoogleWire(Func<HttpRequestMessage, object> respond) : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new Wire(respond);
    }

    private sealed class Wire(Func<HttpRequestMessage, object> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(respond(request)) });
    }

    private sealed class FakePlatform(string service) : IPlatformService, IPlaylistSyncProvider
    {
        private int _reads;
        public string PlatformId => service;
        public int FailedRead { get; set; }
        public int Deletes { get; private set; }
        public Func<Task> Disconnect { get; set; } = () => throw new NotSupportedException();

        public Task DisconnectAsync(int userId) => Disconnect();
        public bool TryValidatePlaylistId(string id, out string? error) { error = null; return true; }
        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string id, CancellationToken ct)
            => ++_reads == FailedRead ? throw new InvalidOperationException("Initialization read failed.")
                : Task.FromResult(new PlaylistRemoteSnapshot(id, "Remote playlist", []));
        public Task DeleteAsync(PlatformAccountContext account, string id, CancellationToken ct)
        {
            Deletes++;
            return Task.CompletedTask;
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string code, string redirectUri)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string id) => throw new NotSupportedException();
        public Task<Guid> SyncPlaylistAsync(PlatformAccountContext account, string id, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new NotSupportedException();
        public Task RenameAsync(PlatformAccountContext account, string id, string name, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
