using System.Collections.Concurrent;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistSyncSchedulerTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private const int UserId = 24;

    [Fact]
    public async Task ManualAllSurvivesSchedulerRestartAndReadsBothCopiesUnderOneLease()
    {
        using var fixture = new Fixture();
        var playlistId = await fixture.AddPlaylistAsync("spotify", "youtube");
        await using (var requests = fixture.CreateServices())
        {
            await RequestAsync(requests, playlistId, null);
            Assert.Empty(fixture.Reads);
            await using var db = fixture.NewContext();
            var playlist = await db.Playlists.SingleAsync();
            Assert.Equal(fixture.Clock.GetUtcNow(), playlist.ManualSyncRequestedAt);
            Assert.Null(playlist.SyncLeaseId);
            Assert.All(await db.ServicePlaylistMappings.ToListAsync(), link =>
            {
                Assert.Equal("pending", link.LastSyncStatus);
                Assert.False(link.AutomaticAttempt);
                Assert.Equal(fixture.Clock.GetUtcNow(), link.NextAttemptAt);
            });
        }

        await using var restarted = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(restarted, automaticEnabled: false);
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));

        Assert.Equal(2, fixture.Reads.Count);
        Assert.Equal(new[] { "spotify", "youtube" }, fixture.Reads.Select(read => read.Service).Order());
        Assert.Single(fixture.Reads.Select(read => read.LeaseId).Distinct());
        await using var reloaded = fixture.NewContext();
        var complete = await reloaded.Playlists.SingleAsync();
        Assert.Null(complete.ManualSyncRequestedAt);
        Assert.Null(complete.SyncLeaseId);
        Assert.Null(complete.NextSyncAt);
        Assert.All(await reloaded.ServicePlaylistMappings.ToListAsync(), link => Assert.Equal("success", link.LastSyncStatus));
    }

    [Theory]
    [InlineData("spotify")]
    [InlineData(null)]
    public async Task ManualRequestDoesNotCreateAnUnlinkedCopyEvenWhenAutomaticSyncIsDue(string? service)
    {
        using var fixture = new Fixture();
        var playlistId = await fixture.AddPlaylistAsync("spotify");
        await using (var db = fixture.NewContext())
        {
            var playlist = await db.Playlists.SingleAsync();
            playlist.SyncEnabled = true;
            playlist.NextSyncAt = fixture.Clock.GetUtcNow();
            await db.SaveChangesAsync();
        }

        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services, automaticEnabled: true);
        await RequestAsync(services, playlistId, service);
        Assert.True(await scheduler.ProcessNextAsync(default));

        Assert.Equal("spotify", Assert.Single(fixture.Reads).Service);
        Assert.Empty(fixture.CatalogRequests);
        await using var saved = fixture.NewContext();
        Assert.Equal("spotify", (await saved.ServicePlaylistMappings.SingleAsync()).Service);
    }

    [Theory]
    [InlineData("quota_limited")]
    [InlineData("error")]
    [InlineData("disconnected")]
    public async Task ManualAllProcessesTheReadyCopyAndRetainsDeferredWork(string siblingStatus)
    {
        using var fixture = new Fixture();
        var playlistId = await fixture.AddPlaylistAsync("spotify", "youtube");
        var due = fixture.Clock.GetUtcNow().AddMinutes(5);
        await using (var db = fixture.NewContext())
        {
            var link = await db.ServicePlaylistMappings.Include(link => link.ConnectedServiceAccount)
                .SingleAsync(link => link.Service == "youtube");
            if (siblingStatus == "disconnected")
                link.ConnectedServiceAccount!.ConnectionState = "disconnected";
            else
            {
                link.LastSyncStatus = siblingStatus;
                link.NextAttemptAt = due;
                link.AutomaticAttempt = true;
            }
            await db.SaveChangesAsync();
        }

        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services, automaticEnabled: false);
        await RequestAsync(services, playlistId, null);
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal("spotify", Assert.Single(fixture.Reads).Service);

        await using (var db = fixture.NewContext())
        {
            Assert.NotNull((await db.Playlists.SingleAsync()).ManualSyncRequestedAt);
            var deferred = await db.ServicePlaylistMappings.Include(link => link.ConnectedServiceAccount)
                .SingleAsync(link => link.Service == "youtube");
            Assert.False(deferred.AutomaticAttempt);
            if (siblingStatus == "disconnected")
                deferred.ConnectedServiceAccount!.ConnectionState = "connected";
            else
            {
                Assert.Equal(siblingStatus, deferred.LastSyncStatus);
                Assert.Equal(due, deferred.NextAttemptAt);
                fixture.Clock.Advance(due - fixture.Clock.GetUtcNow());
            }
            await db.SaveChangesAsync();
        }

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(1, fixture.Reads.Count(read => read.Service == "spotify"));
        Assert.Equal("youtube", fixture.Reads.Last().Service);
        Assert.Equal(1, fixture.Reads.Count(read => read.Service == "youtube"));
    }

    [Theory]
    [InlineData("youtube")]
    [InlineData(null)]
    public async Task ManualRequestWakesAnIdleWorkerWithoutWaitingForPoll(string? service)
    {
        using var fixture = new Fixture();
        var playlistId = await fixture.AddPlaylistAsync("youtube");
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.OnReadAsync = (_, _) =>
        {
            readStarted.TrySetResult();
            return Task.CompletedTask;
        };
        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services, automaticEnabled: false);
        await scheduler.StartAsync(default);
        try
        {
            // Fake time stays frozen after both workers arm their poll timers.
            await fixture.Clock.WorkersWaiting.Task.WaitAsync(TestTimeout);
            await RequestAsync(services, playlistId, service);
            await readStarted.Task.WaitAsync(TestTimeout);
            Assert.Equal(playlistId, Assert.Single(fixture.Reads).PlaylistId);
        }
        finally
        {
            await scheduler.StopAsync(default);
        }
    }

    [Fact]
    public async Task HostedWorkerPicksUpShortContinuationsWithoutSkippingTheProviderDelay()
    {
        using var fixture = new Fixture();
        var playlistId = await fixture.AddPlaylistAsync("youtube");
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        fixture.OnReadAsync = (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw new PlatformApiException("rate_limited", "Wait for YouTube.", 429, TimeSpan.FromSeconds(1));
            second.TrySetResult();
            return Task.CompletedTask;
        };
        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services, automaticEnabled: false);
        await scheduler.StartAsync(default);
        try
        {
            await fixture.Clock.WorkersWaiting.Task.WaitAsync(TestTimeout);
            await RequestAsync(services, playlistId, "youtube");
            await fixture.Clock.ShortWait.Task.WaitAsync(TestTimeout);
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(999));
            Assert.Single(fixture.Reads);
            fixture.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await second.Task.WaitAsync(TestTimeout);
            Assert.Equal(2, fixture.Reads.Count);
        }
        finally
        {
            await scheduler.StopAsync(default);
        }
    }

    [Fact]
    public async Task HostedSchedulerLimitsConcurrentPlaylistsAndRetainsExclusiveLeases()
    {
        using var fixture = new Fixture();
        var playlists = new[]
        {
            await fixture.AddPlaylistAsync("youtube"),
            await fixture.AddPlaylistAsync("youtube"),
            await fixture.AddPlaylistAsync("youtube")
        };
        var firstTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        fixture.OnReadAsync = (_, ct) =>
        {
            switch (Interlocked.Increment(ref entered))
            {
                case 2: firstTwo.TrySetResult(); break;
                case 3: third.TrySetResult(); break;
            }
            return release.Task.WaitAsync(ct);
        };

        await using var services = fixture.CreateServices();
        foreach (var playlistId in playlists)
            await RequestAsync(services, playlistId, "youtube");
        using var scheduler = fixture.CreateScheduler(services, automaticEnabled: false);
        await scheduler.StartAsync(default);
        try
        {
            await firstTwo.Task.WaitAsync(TestTimeout);
            Assert.False(third.Task.IsCompleted);
            await using var db = fixture.NewContext();
            var running = await db.Playlists.Where(playlist => playlist.SyncLeaseId != null).ToListAsync();
            Assert.Equal(2, running.Count);
            Assert.Equal(2, running.Select(playlist => playlist.SyncLeaseId).Distinct().Count());
            Assert.Equal(running.Select(playlist => playlist.Id).Order(), fixture.Reads.Select(read => read.PlaylistId).Order());

            var leased = running[0];
            var busy = await Assert.ThrowsAsync<PlatformApiException>(() => RequestAsync(services, leased.Id, null));
            Assert.Equal("sync_in_progress", busy.Code);
            Assert.False(third.Task.IsCompleted);

            release.TrySetResult();
            await third.Task.WaitAsync(TestTimeout);
            Assert.Equal(playlists.Order(), fixture.Reads.Select(read => read.PlaylistId).Order());
        }
        finally
        {
            release.TrySetResult();
            await scheduler.StopAsync(default);
        }
    }

    private static async Task RequestAsync(IServiceProvider services, Guid playlistId, string? service)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>()
            .RequestLinkSyncAsync(UserId, playlistId, service, default);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cantaro-playlist-scheduler-");
        public PollClock Clock { get; } = new();
        public ConcurrentQueue<Read> Reads { get; } = new();
        public ConcurrentQueue<string> CatalogRequests { get; } = new();
        public Func<Guid, CancellationToken, Task> OnReadAsync { get; set; } = (_, _) => Task.CompletedTask;

        public ApplicationDbContext NewContext()
            => new SchedulerDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={Path.Combine(_directory.FullName, "scheduler.db")};Pooling=False").Options);

        public async Task<Guid> AddPlaylistAsync(params string[] services)
        {
            await using var db = NewContext();
            if (await db.Database.EnsureCreatedAsync())
            {
                db.Users.Add(TestUserFactory.Create(UserId, "playlist-scheduler@example.test"));
                db.ConnectedServiceAccounts.AddRange(
                    new ConnectedServiceAccount { Id = 1, UserId = UserId, Service = "spotify", ExternalAccountId = "spotify-owner" },
                    new ConnectedServiceAccount { Id = 2, UserId = UserId, Service = "youtube", ExternalAccountId = "youtube-owner" });
                await db.SaveChangesAsync();
            }
            var playlist = new Playlist { Id = Guid.NewGuid(), UserId = UserId, Name = "Playlist" };
            db.Playlists.Add(playlist);
            foreach (var account in await db.ConnectedServiceAccounts.Where(account => services.Contains(account.Service)).ToListAsync())
                db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
                {
                    Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = UserId, Service = account.Service,
                    ConnectedServiceAccountId = account.Id, ExternalAccountId = account.ExternalAccountId,
                    ServicePlaylistId = playlist.Id.ToString(), SyncMode = "import_only"
                });
            await db.SaveChangesAsync();
            return playlist.Id;
        }

        public ServiceProvider CreateServices()
            => new ServiceCollection()
                .AddLogging()
                .AddSingleton<TimeProvider>(Clock)
                .AddSingleton<PlaylistSyncWakeup>()
                .AddScoped(_ => NewContext())
                .AddScoped<IPlaylistSyncProvider>(scope => new Provider("spotify", scope.GetRequiredService<ApplicationDbContext>(), this))
                .AddScoped<IPlaylistSyncProvider>(scope => new Provider("youtube", scope.GetRequiredService<ApplicationDbContext>(), this))
                .AddScoped<PlaylistSyncCoordinator>()
                .BuildServiceProvider(validateScopes: true);

        public PlaylistSyncScheduler CreateScheduler(IServiceProvider services, bool automaticEnabled)
            => new(services.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationManager { ["MusicPlaylistSync:AutomaticEnabled"] = automaticEnabled.ToString() },
                Clock, NullLogger<PlaylistSyncScheduler>.Instance, services.GetRequiredService<PlaylistSyncWakeup>());

        public void Dispose() => _directory.Delete(recursive: true);
    }

    private sealed class SchedulerDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            // SQLite needs an ordered storage type for due and lease timestamps.
            builder.Entity<Playlist>().Property(playlist => playlist.SyncLeaseExpiresAt).HasConversion<long>();
            builder.Entity<Playlist>().Property(playlist => playlist.NextSyncAt).HasConversion<long>();
            builder.Entity<ServicePlaylistMapping>().Property(link => link.NextAttemptAt).HasConversion<long>();
        }
    }

    private sealed class PollClock : FakeTimeProvider
    {
        private int _pollCount;
        public TaskCompletionSource WorkersWaiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ShortWait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(1)) ShortWait.TrySetResult();
            if (Interlocked.Increment(ref _pollCount) == 2) WorkersWaiting.TrySetResult();
            return timer;
        }
    }

    private sealed record Read(Guid PlaylistId, string Service, Guid LeaseId);

    private sealed class Provider(string service, ApplicationDbContext db, Fixture fixture) : IPlaylistSyncProvider
    {
        public string PlatformId => service;

        public async Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            var id = Guid.Parse(playlistId);
            var lease = await db.Playlists.AsNoTracking().Where(playlist => playlist.Id == id)
                .Select(playlist => playlist.SyncLeaseId).SingleAsync(ct);
            fixture.Reads.Enqueue(new Read(id, service, Assert.IsType<Guid>(lease)));
            await fixture.OnReadAsync(id, ct);
            return new PlaylistRemoteSnapshot(playlistId, "Remote copy", []);
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
        {
            fixture.CatalogRequests.Enqueue(service);
            return Task.FromResult<IReadOnlyList<PlaylistRemoteCatalogItem>>([]);
        }

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new NotSupportedException();

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => throw new NotSupportedException();

        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
