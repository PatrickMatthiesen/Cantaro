using Cantaro.Api.Data;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    [Fact]
    public async Task Scheduler_HostedWorkerReadsYouTubeConfirmationAtFiveSecondRetry()
    {
        var clock = new ConfirmationWakeClock();
        await using var scenario = await Scenario.CreateAsync(["A", "B"], clock);
        scenario.Link("youtube", ["A"]);
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        await PlaylistReceiptStore.StageAsync(scenario.Db, link,
            new PlaylistSyncBaseline([youtube.SyncItem("A")], "before"), default);
        await scenario.SaveAsync();
        youtube.BeforeRead = (_, _) => writer.ReconcileCount == 0
            ? Task.CompletedTask : throw IncompleteConfirmationPlaylist();

        var options = (DbContextOptions<ApplicationDbContext>)scenario.Db.GetService<IDbContextOptions>();
        await using var services = new ServiceCollection()
            .AddScoped(_ => new ApplicationDbContext(options))
            .AddScoped(scope => new PlaylistSyncCoordinator(scope.GetRequiredService<ApplicationDbContext>(),
                [youtube], [writer], clock, NullLogger<PlaylistSyncCoordinator>.Instance))
            .BuildServiceProvider(validateScopes: true);
        using var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        clock.Advance(TimeSpan.FromSeconds(1));
        var due = clock.GetUtcNow().AddSeconds(5);
        var retryReads = 0;
        var confirmationRead = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        youtube.BeforeRead = (_, _) =>
        {
            if (Interlocked.Increment(ref retryReads) == 1) throw IncompleteConfirmationPlaylist();
            confirmationRead.TrySetResult(clock.GetUtcNow());
            return Task.CompletedTask;
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await scheduler.StartAsync(default);
        try
        {
            await clock.RetryWaitArmed.Task.WaitAsync(timeout.Token);
            var pending = await ReadConfirmationLinkAsync(scenario);
            Assert.Equal("verifying_changes", pending.LastSyncIssueCode);
            Assert.Equal(due, pending.NextAttemptAt);
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            Assert.False(confirmationRead.Task.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            Assert.Equal(due, await confirmationRead.Task.WaitAsync(timeout.Token));
        }
        finally
        {
            await scheduler.StopAsync(default);
        }
    }

    [Theory]
    [InlineData(false, true, null)]
    [InlineData(true, false, 5)]
    [InlineData(true, true, 2)]
    public async Task Scheduler_ReportsEarliestEligibleFutureLink(bool enabled, bool automaticEnabled, int? seconds)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A"], clock);
        scenario.Link("youtube", ["A"]);
        scenario.Link("spotify", ["A"]);
        scenario.Playlist.NextSyncAt = null;
        scenario.Mapping("youtube").NextAttemptAt = clock.GetUtcNow().AddSeconds(5);
        var automatic = scenario.Mapping("spotify");
        automatic.AutomaticAttempt = true;
        automatic.NextAttemptAt = clock.GetUtcNow().AddSeconds(2);
        await scenario.SaveAsync();
        using var services = SchedulerServices(scenario);
        using var scheduler = Scheduler(services, enabled, automaticEnabled, clock);
        DateTimeOffset? expected = seconds is { } delay ? clock.GetUtcNow().AddSeconds(delay) : null;

        Assert.Equal((false, expected), await scheduler.ProcessOrFindNextAsync(default));
        Assert.Equal(0, scenario.Provider("youtube").ReadCount);
        Assert.Equal(0, scenario.Provider("spotify").ReadCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scheduler_ProcessesDueAutomaticWorkBeforeFutureManualLink(bool dailySync)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A"], clock);
        scenario.Link("youtube", ["A"]);
        scenario.Link("spotify", ["A"]);
        var now = clock.GetUtcNow();
        var manualDue = now.AddSeconds(5);
        scenario.Mapping("youtube").NextAttemptAt = manualDue;
        scenario.Playlist.NextSyncAt = dailySync ? now : null;
        if (!dailySync)
        {
            var automatic = scenario.Mapping("spotify");
            automatic.AutomaticAttempt = true;
            automatic.NextAttemptAt = now;
        }
        await scenario.SaveAsync();
        using var services = SchedulerServices(scenario);
        using var scheduler = Scheduler(services, enabled: true, automaticEnabled: true, clock: clock);

        Assert.Equal((true, (DateTimeOffset?)null), await scheduler.ProcessOrFindNextAsync(default));
        Assert.True(scenario.Provider("spotify").ReadCount > 0);
        Assert.Equal(0, scenario.Provider("youtube").ReadCount);
        Assert.Equal((false, (DateTimeOffset?)manualDue), await scheduler.ProcessOrFindNextAsync(default));
    }

    private sealed class ConfirmationWakeClock : FakeTimeProvider
    {
        public TaskCompletionSource RetryWaitArmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime == TimeSpan.FromSeconds(5)) RetryWaitArmed.TrySetResult();
            return timer;
        }
    }
}
