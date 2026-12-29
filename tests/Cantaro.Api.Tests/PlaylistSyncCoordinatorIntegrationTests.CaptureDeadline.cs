using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task CombinedCaptureDeadline_PreservesHealthyReadsAndCallerCancellation(
        bool scoped, bool readOnly, bool cancelCaller)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync([], clock);
        scenario.Link("spotify", []);
        scenario.Link("youtube", []);
        var spotify = scenario.Mapping("spotify");
        var youtube = scenario.Mapping("youtube");
        spotify.SyncMode = youtube.SyncMode = "import_only";
        youtube.LastSyncStatus = "success";
        await scenario.SaveAsync();

        var probe = new CaptureDeadlineProbe(youtube.Id);
        var options = new DbContextOptionsBuilder<ApplicationDbContext>(
                (DbContextOptions<ApplicationDbContext>)scenario.Db.GetService<IDbContextOptions>())
            .AddInterceptors(probe).Options;
        var trackId = scenario.TrackId("B");
        await using var services = new ServiceCollection()
            .AddScoped(_ => new ApplicationDbContext(options))
            .AddScoped(scope => CreateCoordinator(scope.GetRequiredService<ApplicationDbContext>(),
                scope.GetRequiredService<IServiceScopeFactory>()))
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var coordinator = scoped ? scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>() : CreateCoordinator(db, null);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(guard.Token);
        var run = coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, null, caller.Token, readOnly);
        try
        {
            var (captureDb, captureToken) = await probe.Started.Task.WaitAsync(guard.Token);
            if (scoped)
            {
                Assert.NotSame(db, captureDb);
                await probe.HealthyPublished.Task.WaitAsync(guard.Token);
            }
            else Assert.Same(db, captureDb);

            var budget = scoped ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(150);
            clock.Advance(budget - TimeSpan.FromSeconds(1));
            Assert.False(captureToken.IsCancellationRequested);
            if (cancelCaller) caller.Cancel();
            else clock.Advance(TimeSpan.FromSeconds(1));

            await probe.Cancelling.Task.WaitAsync(guard.Token);
            Assert.False(guard.IsCancellationRequested);
            Assert.False(run.IsCompleted);
            Assert.NotNull(captureDb.ChangeTracker);
            probe.FinishCancellation.TrySetResult();

            if (cancelCaller)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            else if (readOnly)
            {
                var failure = await Assert.ThrowsAsync<PlatformApiException>(() => run);
                Assert.Equal(504, failure.StatusCode);
            }
            else await run.WaitAsync(guard.Token);

            var links = await scenario.Db.ServicePlaylistMappings.AsNoTracking().ToDictionaryAsync(link => link.Service);
            Assert.Equal(cancelCaller ? "pending" : "error", links["spotify"].LastSyncStatus);
            Assert.Equal(cancelCaller ? 0 : 1, links["spotify"].AttemptCount);
            Assert.Equal(cancelCaller ? null : clock.GetUtcNow().AddMinutes(2), links["spotify"].NextAttemptAt);
            Assert.Null(links["spotify"].LastSyncedAt);
            Assert.Equal(cancelCaller ? "pending" : "success", links["youtube"].LastSyncStatus);
            Assert.Null(links["youtube"].NextAttemptAt);
            Assert.Equal(readOnly || cancelCaller ? [] : ["B"], await scenario.CanonicalIdsAsync());
            var snapshot = Assert.Single(await scenario.Db.PlaylistSourceSnapshots.AsNoTracking().ToListAsync());
            Assert.Equal(youtube.Id, snapshot.MappingId);
            Assert.Equal(!readOnly && !cancelCaller, snapshot.IsClassified);
            if (scoped) Assert.Throws<ObjectDisposedException>(() => captureDb.ChangeTracker);
        }
        finally
        {
            caller.Cancel();
            probe.FinishCancellation.TrySetResult();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        PlaylistSyncCoordinator CreateCoordinator(ApplicationDbContext context, IServiceScopeFactory? scopeFactory)
            => new(context, [new DeadlineSnapshotProvider("spotify", context, trackId, probe.WaitForCancellationAsync),
                    new DeadlineSnapshotProvider("youtube", context, trackId)],
                [], clock, NullLogger<PlaylistSyncCoordinator>.Instance, scopeFactory: scopeFactory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("spotify")]
    public async Task SingleSelectedCapture_KeepsTheLeaseDeadline(string? service)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync([], clock);
        scenario.Link("spotify", []);
        await scenario.SaveAsync();
        var probe = new CaptureDeadlineProbe(Guid.Empty);
        var provider = new DeadlineSnapshotProvider("spotify", scenario.Db, scenario.TrackId("B"), probe.WaitForCancellationAsync);
        var coordinator = new PlaylistSyncCoordinator(scenario.Db, [provider], [], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, service, caller.Token);
        try
        {
            var (_, captureToken) = await probe.Started.Task.WaitAsync(caller.Token);
            clock.Advance(TimeSpan.FromMinutes(6));
            Assert.False(captureToken.IsCancellationRequested);
            caller.Cancel();
            await probe.Cancelling.Task;
            probe.FinishCancellation.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            Assert.Equal(0, scenario.Mapping("spotify").AttemptCount);
        }
        finally
        {
            caller.Cancel();
            probe.FinishCancellation.TrySetResult();
            await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    private sealed class CaptureDeadlineProbe(Guid healthyMappingId) : SaveChangesInterceptor
    {
        public TaskCompletionSource<(ApplicationDbContext Db, CancellationToken Token)> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource HealthyPublished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelling { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishCancellation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task WaitForCancellationAsync(ApplicationDbContext db, CancellationToken ct)
        {
            Started.SetResult((db, ct));
            try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
            finally
            {
                Cancelling.SetResult();
                await FinishCancellation.Task;
            }
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<PlaylistSourceSnapshot>()
                .Any(entry => entry.Entity.MappingId == healthyMappingId) == true)
                HealthyPublished.TrySetResult();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class DeadlineSnapshotProvider(string service, ApplicationDbContext db, Guid trackId,
        Func<ApplicationDbContext, CancellationToken, Task>? wait = null) : IPlaylistSyncProvider, IPlaylistSnapshotSource
    {
        public string PlatformId => service;

        public async Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            var read = await PlaylistReadAccount.CaptureAsync(db, account, service, ct);
            if (wait is not null) await wait(db, ct);
            var slot = new PlaylistRemoteTrack("song", null, null, "Song", 0, RemoteItemId: "playlist-item");
            var snapshot = new PlaylistRemoteSnapshot(playlistId, "Road songs", [slot], Revision: "revision");
            return new(read, snapshot, (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult(snapshot with { Tracks = [slot with { TrackId = trackId }] });
            });
        }

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected playlist listing.");
        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new InvalidOperationException("Expected a split snapshot read.");
        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected track lookup.");
        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected playlist rename.");
        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => throw new InvalidOperationException("Unexpected playlist deletion.");
    }
}
