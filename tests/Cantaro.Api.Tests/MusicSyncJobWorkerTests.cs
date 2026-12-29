using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MusicSyncJobWorkerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleWorkerDispatchesOnLocalSignalOrPeriodicPoll(bool signalLocally)
    {
        var clock = new PollClock();
        var wakeup = new MusicSyncJobWakeup();
        var databaseName = Guid.NewGuid().ToString();
        await using var services = new ServiceCollection()
            .AddLogging()
            .AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(databaseName))
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<MusicSyncThrottleService>()
            .AddSingleton(wakeup)
            .AddScoped<IPlatformService>(scope => new MusicSyncJobProcessorTests.StubPlatformService(
                "test", scope.GetRequiredService<ApplicationDbContext>()))
            .AddScoped<IPlatformRegistry, PlatformRegistry>()
            .AddScoped<PlaylistSyncCoordinator>()
            .AddScoped<OutboundPlaylistSyncService>()
            .AddScoped<MusicSyncJobProcessor>()
            .BuildServiceProvider(validateScopes: true);

        var options = new MusicSyncJobWorkerOptions();
        using var worker = new MusicSyncJobWorker(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(options), new ConfigurationManager(), clock, wakeup,
            NullLogger<MusicSyncJobWorker>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await worker.StartAsync(default);
        try
        {
            await clock.FirstWait.Task.WaitAsync(timeout.Token);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = clock.GetUtcNow();
            db.MusicSyncJobs.Add(new MusicSyncJob
            {
                Id = Guid.NewGuid(), UserId = 42, ConnectedServiceAccountId = 99, Service = "test",
                Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = 3,
                PlaylistsJson = JsonSerializer.Serialize(new[]
                {
                    new MusicSyncJobPlaylist("remote", "Remote songs", 3, ExternalAccountId: "test-account")
                }),
                CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync(timeout.Token);

            if (signalLocally) wakeup.Signal();
            else clock.Advance(options.IdleDelay);

            await clock.SecondWait.Task.WaitAsync(timeout.Token);
            var job = await db.MusicSyncJobs.AsNoTracking().SingleAsync(timeout.Token);
            Assert.Equal(MusicSyncJobStatuses.Completed, job.Status);
            Assert.Equal(1, job.SuccessCount);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private sealed class PollClock : FakeTimeProvider
    {
        private int _waits;
        public TaskCompletionSource FirstWait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource SecondWait { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            switch (Interlocked.Increment(ref _waits))
            {
                case 1: FirstWait.SetResult(); break;
                case 2: SecondWait.SetResult(); break;
            }
            return timer;
        }
    }
}
