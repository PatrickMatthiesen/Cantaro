using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MusicSyncJobProcessorTests
{
    [PostgresFact]
    public async Task ProcessNextAsync_ClaimsJobsAcrossContextsAndSkipsTheClaimedJob()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var (oldest, next) = await SeedClaimJobsAsync(db);
        var blocking = new BlockingPlatformService(db);
        var firstWorker = CreateProcessor(db, blocking);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var firstRun = firstWorker.ProcessNextAsync(cancellation.Token);
        try
        {
            await blocking.SyncStarted.Task.WaitAsync(cancellation.Token);
            await using var secondDb = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(db.Database.GetConnectionString()).Options);
            var otherPlatform = new StubPlatformService("test", secondDb);
            var secondWorker = CreateProcessor(secondDb, otherPlatform);
            Assert.True(await secondWorker.ProcessNextAsync(cancellation.Token));
            Assert.False(await secondWorker.ProcessNextAsync(cancellation.Token));
            Assert.Equal(["second"], otherPlatform.SyncedPlaylistIds);
            Assert.Equal(MusicSyncJobStatuses.Running, (await secondDb.MusicSyncJobs.FindAsync(oldest))!.Status);
            Assert.Equal(MusicSyncJobStatuses.Completed, (await secondDb.MusicSyncJobs.FindAsync(next))!.Status);
        }
        finally
        {
            blocking.AllowCompletion.TrySetResult();
            await firstRun;
        }
        Assert.True(await firstRun);
        Assert.Equal(MusicSyncJobStatuses.Completed, (await db.MusicSyncJobs.FindAsync(oldest))!.Status);
    }

    [PostgresFact]
    public async Task ProcessNextAsync_RecoversRunningJobAfterClaimSessionEnds()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var (oldest, _) = await SeedClaimJobsAsync(db);
        var settings = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()) { Pooling = false };
        await using var stoppedWorker = new NpgsqlConnection(settings.ConnectionString);
        await stoppedWorker.OpenAsync();
        await using var command = stoppedWorker.CreateCommand();
        command.CommandText = "SELECT pg_try_advisory_lock(hashtextextended('cantaro:music-job:' || CAST(@id AS text), 0))";
        command.Parameters.AddWithValue("id", oldest);
        Assert.Equal(true, await command.ExecuteScalarAsync());
        var platform = new StubPlatformService("test", db);
        var processor = CreateProcessor(db, platform);

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.False(await processor.ProcessNextAsync(default));
        Assert.Equal(["second"], platform.SyncedPlaylistIds);

        await stoppedWorker.CloseAsync();
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(["second", "first"], platform.SyncedPlaylistIds);
        Assert.Equal(MusicSyncJobStatuses.Completed, (await db.MusicSyncJobs.FindAsync(oldest))!.Status);
    }

    private static async Task<(Guid Oldest, Guid Next)> SeedClaimJobsAsync(ApplicationDbContext db)
    {
        db.Users.AddRange(TestUserFactory.Create(741, "claim-first@example.test"),
            TestUserFactory.Create(742, "claim-second@example.test"));
        var firstAccount = new ConnectedServiceAccount { UserId = 741, Service = "test", ExternalAccountId = "first" };
        var secondAccount = new ConnectedServiceAccount { UserId = 742, Service = "test", ExternalAccountId = "second" };
        db.ConnectedServiceAccounts.AddRange(firstAccount, secondAccount);
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        static MusicSyncJob CreateJob(ConnectedServiceAccount account, string status, DateTimeOffset createdAt) => new()
        {
            Id = Guid.NewGuid(), UserId = account.UserId, ConnectedServiceAccountId = account.Id, Service = account.Service,
            Status = status, PlaylistCount = 1, SongCount = 3,
            PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist(account.ExternalAccountId, account.ExternalAccountId, 3,
                    ExternalAccountId: account.ExternalAccountId)
            }),
            CreatedAt = createdAt, UpdatedAt = createdAt
        };
        var oldest = CreateJob(firstAccount, MusicSyncJobStatuses.Running, now.AddMinutes(-1));
        var next = CreateJob(secondAccount, MusicSyncJobStatuses.Queued, now);
        db.MusicSyncJobs.AddRange(oldest, next);
        await db.SaveChangesAsync();
        return (oldest.Id, next.Id);
    }

    private static MusicSyncJobProcessor CreateProcessor(
        ApplicationDbContext db, IPlatformService platform, MusicSyncThrottleService? throttle = null,
        MusicSyncJobWakeup? wakeup = null)
    {
        var coordinator = new PlaylistSyncCoordinator(db, [], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        return new(db, new PlatformRegistry([platform]), throttle ?? new MusicSyncThrottleService(),
            NullLogger<MusicSyncJobProcessor>.Instance, new OutboundPlaylistSyncService(db, [], coordinator),
            wakeup: wakeup);
    }

    [PostgresTheory]
    [InlineData("spotify", MusicSyncJobStatuses.Queued)]
    [InlineData("youtube", MusicSyncJobStatuses.Running)]
    public async Task DisconnectedAccount_FailsOldestJobWithoutBlockingAnotherUser(string service, string status)
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        db.Users.AddRange(TestUserFactory.Create(705, "disconnected@example.test"),
            TestUserFactory.Create(706, "another-user@example.test"));
        var disconnected = new ConnectedServiceAccount
        {
            UserId = 705, Service = service, ExternalAccountId = "original", ConnectionState = "disconnected"
        };
        var healthy = new ConnectedServiceAccount { UserId = 706, Service = service, ExternalAccountId = "other" };
        db.ConnectedServiceAccounts.AddRange(disconnected, healthy);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        MusicSyncJob CreateJob(ConnectedServiceAccount account, string playlistId, DateTimeOffset createdAt) => new()
        {
            Id = Guid.NewGuid(), UserId = account.UserId, ConnectedServiceAccountId = account.Id, Service = service,
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = 1,
            PlaylistsJson = JsonSerializer.Serialize(new[] { new MusicSyncJobPlaylist(playlistId, playlistId, 1,
                ExternalAccountId: account.ExternalAccountId) }),
            CreatedAt = createdAt, UpdatedAt = createdAt
        };
        var oldest = CreateJob(disconnected, "disconnected-playlist", now.AddMinutes(-1));
        oldest.Status = status;
        var next = CreateJob(healthy, "healthy-playlist", now);
        db.MusicSyncJobs.AddRange(oldest, next);
        await db.SaveChangesAsync();

        var platform = new StubPlatformService(service, db);
        var processor = CreateProcessor(db, platform);

        Assert.True(await processor.ProcessNextAsync(default));
        var failed = await db.MusicSyncJobs.AsNoTracking().SingleAsync(item => item.Id == oldest.Id);
        Assert.Equal(MusicSyncJobStatuses.Failed, failed.Status);
        Assert.NotNull(failed.CompletedAt);
        Assert.Contains("start a new sync", failed.ErrorMessage);
        Assert.Equal(0, failed.ProcessedPlaylistCount);
        Assert.Empty(platform.SyncedPlaylistIds);

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(MusicSyncJobStatuses.Completed,
            await db.MusicSyncJobs.Where(item => item.Id == next.Id).Select(item => item.Status).SingleAsync());
        Assert.Equal(new[] { "healthy-playlist" }, platform.SyncedPlaylistIds);
        Assert.False(await processor.ProcessNextAsync(default));
    }

    [PostgresTheory]
    [InlineData("original", "replacement", false, false)]
    [InlineData(null, "replacement", false, false)]
    [InlineData(null, "replacement", true, false)]
    [InlineData("original", "original", false, true)]
    public async Task InboundJob_UsesOriginalAccountOrStopsWithoutConsumingPlaylist(
        string? selectedExternalId, string currentExternalId, bool hasReplacementMapping, bool succeeds)
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        db.Users.Add(TestUserFactory.Create(704, "account-pinning@example.test"));
        var account = new ConnectedServiceAccount { UserId = 704, Service = "youtube", ExternalAccountId = currentExternalId };
        db.ConnectedServiceAccounts.Add(account);
        await db.SaveChangesAsync();
        var job = new MusicSyncJob
        {
            Id = Guid.NewGuid(), UserId = 704, ConnectedServiceAccountId = account.Id, Service = "youtube",
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = 1,
            PlaylistsJson = JsonSerializer.Serialize(new[] { new MusicSyncJobPlaylist("selected", "Selected", 1,
                ExternalAccountId: selectedExternalId) }), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.MusicSyncJobs.Add(job);
        if (hasReplacementMapping)
        {
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 704, Name = "Replacement account playlist" };
            db.Playlists.Add(playlist);
            db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), UserId = 704, PlaylistId = playlist.Id,
                ConnectedServiceAccountId = account.Id, ExternalAccountId = currentExternalId,
                Service = "youtube", ServicePlaylistId = "selected", State = "active", SyncMode = "bidirectional"
            });
        }
        await db.SaveChangesAsync();
        var platform = new StubPlatformService("youtube", db);
        var processor = CreateProcessor(db, platform);
        await processor.ProcessNextAsync(default);
        var saved = await db.MusicSyncJobs.AsNoTracking().SingleAsync();
        Assert.Equal(succeeds ? 1 : 0, saved.ProcessedPlaylistCount);
        Assert.Equal(succeeds ? MusicSyncJobStatuses.Completed : MusicSyncJobStatuses.Failed, saved.Status);
        Assert.Equal(job.PlaylistsJson, saved.PlaylistsJson);
        Assert.Equal(succeeds ? new[] { "original" } : Array.Empty<string?>(), platform.ExpectedAccountIds);
        Assert.Equal(succeeds ? 1 : 0, platform.SyncedPlaylistIds.Count);
        if (selectedExternalId is null)
            Assert.Contains("original account", saved.ErrorMessage);
    }

    [PostgresFact]
    public async Task BlockedAccount_DoesNotStarveHealthyJobAndResumesWithProgressPreserved()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        db.Users.Add(TestUserFactory.Create(702, "queue@example.test"));
        var account = new ConnectedServiceAccount { UserId = 702, Service = "test", ExternalAccountId = "same",
            ConnectionState = "reconnect_required", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.ConnectedServiceAccounts.Add(account);
        await db.SaveChangesAsync();
        MusicSyncJob Job(int? accountId, string id, string externalAccountId) => new()
        {
            Id = Guid.NewGuid(), UserId = 702, ConnectedServiceAccountId = accountId, Service = "test",
            Status = MusicSyncJobStatuses.Queued, PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist(id, id, 1, ExternalAccountId: externalAccountId)
            }),
            PlaylistCount = 1, SongCount = 1, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        var blocked = Job(account.Id, "blocked", account.ExternalAccountId);
        db.Users.Add(TestUserFactory.Create(703, "healthy@example.test"));
        var healthy = Job(null, "healthy", "healthy");
        healthy.UserId = 703;
        // The stub requires a binding but does not read it. A second connected account provides one.
        var second = new ConnectedServiceAccount { UserId = 703, Service = "other", ExternalAccountId = "healthy",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.ConnectedServiceAccounts.Add(second);
        await db.SaveChangesAsync();
        healthy.ConnectedServiceAccountId = second.Id;
        db.MusicSyncJobs.AddRange(blocked, healthy);
        await db.SaveChangesAsync();
        var platform = new StubPlatformService("test", db);
        var processor = CreateProcessor(db, platform);
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(new[] { "healthy" }, platform.SyncedPlaylistIds);
        Assert.False(await processor.ProcessNextAsync(default));
        var pending = await db.MusicSyncJobs.AsNoTracking().SingleAsync(item => item.Id == blocked.Id);
        Assert.Equal(MusicSyncJobStatuses.Queued, pending.Status);
        Assert.Equal(0, pending.ProcessedPlaylistCount);
        Assert.Equal(blocked.PlaylistsJson, pending.PlaylistsJson);
        await db.ConnectedServiceAccounts.Where(item => item.Id == account.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(item => item.ConnectionState, "connected"));
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.Equal(new[] { "healthy", "blocked" }, platform.SyncedPlaylistIds);
    }

    [Fact]
    public async Task ProcessNextAsync_PersistsProgressAndCompletion()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        var playlists = new[]
        {
            new MusicSyncJobPlaylist("one", "First", 3, ExternalAccountId: "test-account"),
            new MusicSyncJobPlaylist("two", "Second", 5, ExternalAccountId: "test-account")
        };
        var job = new MusicSyncJob
        {
            Id = Guid.NewGuid(),
            UserId = 42,
            ConnectedServiceAccountId = 99,
            Service = "test",
            PlaylistsJson = JsonSerializer.Serialize(playlists),
            Status = MusicSyncJobStatuses.Queued,
            PlaylistCount = playlists.Length,
            SongCount = 8,
            EstimatedNewSongCount = 8,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        dbContext.MusicSyncJobs.Add(job);
        await dbContext.SaveChangesAsync();

        var platform = new StubPlatformService("test", dbContext);
        var throttle = new MusicSyncThrottleService();
        var processor = CreateProcessor(dbContext, platform, throttle);

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));

        var persisted = await dbContext.MusicSyncJobs.SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Completed, persisted.Status);
        Assert.Equal(2, persisted.ProcessedPlaylistCount);
        Assert.Equal(8, persisted.ProcessedSongCount);
        Assert.Equal(2, persisted.SuccessCount);
        Assert.Equal(0, persisted.FailureCount);
        Assert.NotNull(persisted.CompletedAt);
        Assert.Equal(["one", "two"], platform.SyncedPlaylistIds);
        Assert.Equal(8, throttle.GetStatus(42, "test", DateTimeOffset.UtcNow).Usage);
    }

    [Fact]
    public async Task ProcessNextAsync_CompletesWhileImportedTrackStillAwaitsMatching()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        dbContext.MusicSyncJobs.Add(new MusicSyncJob
        {
            Id = Guid.NewGuid(),
            UserId = 42,
            ConnectedServiceAccountId = 99,
            Service = "test",
            PlaylistsJson = JsonSerializer.Serialize(
                new[] { new MusicSyncJobPlaylist("one", "First", 1, ExternalAccountId: "test-account") }),
            Status = MusicSyncJobStatuses.Queued,
            PlaylistCount = 1,
            SongCount = 1,
            EstimatedNewSongCount = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();

        var platform = new PendingMatchPlatformService(dbContext);
        var processor = CreateProcessor(dbContext, platform);

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));

        var completedJob = await dbContext.MusicSyncJobs.AsNoTracking().SingleAsync();
        var observation = await dbContext.TrackObservations.AsNoTracking().SingleAsync();
        var queueItem = await dbContext.TrackMatchQueueItems.AsNoTracking().SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Completed, completedJob.Status);
        Assert.Equal(TrackMatchingStatuses.Pending, observation.MatchStatus);
        Assert.Equal(observation.Id, queueItem.TrackObservationId);
    }

    [Fact]
    public async Task ProcessNextAsync_PersistsRunningStateWhilePlaylistIsStillSyncing()
    {
        var databaseName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        dbContext.MusicSyncJobs.Add(new MusicSyncJob
        {
            Id = Guid.NewGuid(),
            UserId = 42,
            ConnectedServiceAccountId = 99,
            Service = "test",
            PlaylistsJson = JsonSerializer.Serialize(
                new[] { new MusicSyncJobPlaylist("one", "First", 3, ExternalAccountId: "test-account") }),
            Status = MusicSyncJobStatuses.Queued,
            PlaylistCount = 1,
            SongCount = 3,
            EstimatedNewSongCount = 3,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();

        var platform = new BlockingPlatformService(dbContext);
        var processor = CreateProcessor(dbContext, platform);

        var processing = processor.ProcessNextAsync(CancellationToken.None);
        await platform.SyncStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using (var observer = new ApplicationDbContext(options))
        {
            var running = await observer.MusicSyncJobs.AsNoTracking().SingleAsync();
            Assert.Equal(MusicSyncJobStatuses.Running, running.Status);
            Assert.Equal(0, running.ProcessedPlaylistCount);
            Assert.Equal("First", running.CurrentPlaylistName);
        }

        platform.AllowCompletion.TrySetResult();
        Assert.True(await processing);
        var completed = await dbContext.MusicSyncJobs.SingleAsync();
        Assert.Equal(3, completed.ProcessedSongCount);
        Assert.Null(completed.CurrentPlaylistName);
        Assert.Null(completed.CurrentSongName);
    }

    [Fact]
    public async Task ProcessNextAsync_CancellationSignalsAfterRequeuing()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new ApplicationDbContext(options);
        var job = CreateQueuedJob(42, "test", DateTimeOffset.UtcNow);
        job.ConnectedServiceAccountId = 99;
        job.PlaylistsJson = JsonSerializer.Serialize(new[] { new MusicSyncJobPlaylist("one", "First", 1) });
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();

        var platform = new BlockingPlatformService(db);
        var wakeup = new MusicSyncJobWakeup();
        var signal = wakeup.Capture();
        var processor = CreateProcessor(db, platform, wakeup: wakeup);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var processing = processor.ProcessNextAsync(cancellation.Token);
        await platform.SyncStarted.Task.WaitAsync(cancellation.Token);
        Assert.False(signal.IsCompleted);

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);

        Assert.True(signal.IsCompletedSuccessfully);
        var requeued = await db.MusicSyncJobs.AsNoTracking().SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Queued, requeued.Status);
        Assert.Null(requeued.CurrentPlaylistName);
    }

    [Fact]
    public void ThrottleService_ExpiresOldUsageAndReportsRemainingCapacity()
    {
        var throttle = new MusicSyncThrottleService();
        var now = DateTimeOffset.UtcNow;

        throttle.AddUsage(7, "youtube", 125, now);

        var current = throttle.GetStatus(7, "youtube", now);
        Assert.Equal(125, current.Usage);
        Assert.Equal(MusicSyncThrottleService.SongSyncLimitPerWindow - 125, current.Remaining);
        Assert.Equal(0, throttle.GetStatus(7, "youtube", now.AddMinutes(11)).Usage);
    }

    [Fact]
    public async Task ProcessNextAsync_DiscardsTrackedPlatformChangesAfterFailure()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        var playlists = new[]
        {
            new MusicSyncJobPlaylist("fails", "Fails", 1, ExternalAccountId: "test-account"),
            new MusicSyncJobPlaylist("succeeds", "Succeeds", 1, ExternalAccountId: "test-account")
        };
        dbContext.MusicSyncJobs.Add(new MusicSyncJob
        {
            Id = Guid.NewGuid(),
            UserId = 42,
            ConnectedServiceAccountId = 99,
            Service = "test",
            PlaylistsJson = JsonSerializer.Serialize(playlists),
            Status = MusicSyncJobStatuses.Queued,
            PlaylistCount = playlists.Length,
            SongCount = 2,
            EstimatedNewSongCount = 2,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await dbContext.SaveChangesAsync();

        var platform = new RollbackPoisonPlatformService(dbContext);
        var processor = CreateProcessor(dbContext, platform);

        Assert.True(await processor.ProcessNextAsync(CancellationToken.None));

        var job = await dbContext.MusicSyncJobs.SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Failed, job.Status);
        Assert.Equal(1, job.FailureCount);
        Assert.Equal(1, job.SuccessCount);
        Assert.DoesNotContain(await dbContext.Playlists.ToListAsync(), p => p.Name == "Must not be persisted");
    }

    [Fact]
    public async Task ActiveJobIndex_RejectsConcurrentJobsForSameUserAndService()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .Options;
        await using var dbContext = new ApplicationDbContext(options);
        await dbContext.Database.EnsureCreatedAsync();
        dbContext.Users.Add(TestUserFactory.Create(42, "sync-jobs@example.com"));
        var now = DateTimeOffset.UtcNow;
        dbContext.MusicSyncJobs.AddRange(
            CreateQueuedJob(42, "youtube", now),
            CreateQueuedJob(42, "youtube", now.AddMilliseconds(1)));

        await Assert.ThrowsAsync<DbUpdateException>(() => dbContext.SaveChangesAsync());
    }

    private static MusicSyncJob CreateQueuedJob(int userId, string service, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        UserId = userId,
        Service = service,
        PlaylistsJson = "[]",
        Status = MusicSyncJobStatuses.Queued,
        CreatedAt = now,
        UpdatedAt = now
    };

    private static async Task<Guid> RecordImportedLinkAsync(
        ApplicationDbContext db, string service, PlatformAccountContext account, string playlistId,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var importedId = Guid.NewGuid();
        db.Playlists.Add(new Playlist
        {
            Id = importedId,
            UserId = account.UserId,
            Name = playlistId,
            CreatedAt = now,
            UpdatedAt = now
        });
        db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(),
            PlaylistId = importedId,
            UserId = account.UserId,
            ConnectedServiceAccountId = account.ConnectedServiceAccountId,
            ExternalAccountId = account.ExpectedExternalAccountId ?? string.Empty,
            Service = service,
            ServicePlaylistId = playlistId,
            SyncMode = "import_only",
            State = "active",
            LastSyncStatus = "success",
            LastSyncedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        return importedId;
    }

    internal sealed class StubPlatformService(string service = "test", ApplicationDbContext? db = null) : IPlatformService
    {
        public string PlatformId => service;
        public List<string> SyncedPlaylistIds { get; } = [];
        public List<string?> ExpectedAccountIds { get; } = [];

        public async Task<Guid> SyncPlaylistAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        {
            SyncedPlaylistIds.Add(playlistId);
            ExpectedAccountIds.Add(account.ExpectedExternalAccountId);
            return db is not null
                ? await RecordImportedLinkAsync(db, service, account, playlistId, cancellationToken)
                : Guid.NewGuid();
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode, string redirectUri) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string playlistId) => throw new NotSupportedException();
        public bool TryValidatePlaylistId(string playlistId, out string? error)
        {
            error = null;
            return true;
        }
    }

    private sealed class RollbackPoisonPlatformService(ApplicationDbContext dbContext) : IPlatformService
    {
        public string PlatformId => "test";

        public async Task<Guid> SyncPlaylistAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        {
            if (playlistId == "fails")
            {
                dbContext.Playlists.Add(new Playlist
                {
                    Id = Guid.NewGuid(),
                    UserId = account.UserId,
                    Name = "Must not be persisted",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                throw new InvalidOperationException("Simulated rolled-back platform work");
            }

            return await RecordImportedLinkAsync(dbContext, PlatformId, account, playlistId, cancellationToken);
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode, string redirectUri) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string playlistId) => throw new NotSupportedException();
        public bool TryValidatePlaylistId(string playlistId, out string? error)
        {
            error = null;
            return true;
        }
    }

    private sealed class PendingMatchPlatformService(ApplicationDbContext dbContext) : IPlatformService
    {
        public string PlatformId => "test";

        public async Task<Guid> SyncPlaylistAsync(
            PlatformAccountContext account,
            string playlistId,
            CancellationToken cancellationToken)
        {
            var observationId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            dbContext.TrackObservations.Add(new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private,
                Id = observationId,
                SourceType = "youtube",
                ExternalId = "pending-video",
                Title = "Pending song",
                MatchStatus = TrackMatchingStatuses.Pending,
                CreatedAt = now,
                UpdatedAt = now
             });
            dbContext.TrackMatchQueueItems.Add(new TrackMatchQueueItem
            {
                TrackObservationId = observationId,
                NextAttemptAt = now.UtcDateTime
            });
            return await RecordImportedLinkAsync(dbContext, PlatformId, account, playlistId, cancellationToken);
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode, string redirectUri) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string playlistId) => throw new NotSupportedException();
        public bool TryValidatePlaylistId(string playlistId, out string? error)
        {
            error = null;
            return true;
        }
    }

    private sealed class BlockingPlatformService(ApplicationDbContext dbContext) : IPlatformService
    {
        public string PlatformId => "test";
        public TaskCompletionSource SyncStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowCompletion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<Guid> SyncPlaylistAsync(
            PlatformAccountContext account,
            string playlistId,
            CancellationToken cancellationToken)
        {
            SyncStarted.TrySetResult();
            await AllowCompletion.Task.WaitAsync(cancellationToken);
            return await RecordImportedLinkAsync(dbContext, PlatformId, account, playlistId, cancellationToken);
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode, string redirectUri) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string playlistId) => throw new NotSupportedException();
        public bool TryValidatePlaylistId(string playlistId, out string? error)
        {
            error = null;
            return true;
        }
    }
}
