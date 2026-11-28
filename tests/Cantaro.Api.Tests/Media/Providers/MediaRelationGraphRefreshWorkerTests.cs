using System.Threading.Channels;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MediaRelationGraphRefreshWorkerTests
{
    [Fact]
    public async Task Worker_RefreshesFreshSnapshotWhenQueuedRoutineIsUpgraded()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = Channel.CreateUnbounded<string>();
        await using var services = CreateServices((id, token) => requests.Writer.WriteAsync(id, token).AsTask());
        var snapshot = await RecordSnapshotAsync(services, timeout.Token);
        var queue = new MediaRelationGraphRefreshQueue();
        queue.Enqueue(42, "anilist", "100");
        queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: snapshot);
        queue.Enqueue(42, "anilist", "200");

        using var worker = CreateWorker(queue, services);
        await worker.StartAsync(timeout.Token);
        try
        {
            Assert.Equal("100", await requests.Reader.ReadAsync(timeout.Token));
            Assert.Equal("200", await requests.Reader.ReadAsync(timeout.Token));

            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var refreshed = await db.MediaProviderLinks.SingleAsync(link => link.ExternalId == "100", timeout.Token);
            Assert.NotNull(refreshed.RelationsSnapshotId);
            Assert.NotEqual(snapshot, refreshed.RelationsSnapshotId);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_RechecksSnapshotOnRetryAndProcessesPendingRepair()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = Channel.CreateUnbounded<string>();
        var failFirstRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCount = 0;
        await using var services = CreateServices(async (id, token) =>
        {
            var isFirstRequest = Interlocked.Increment(ref requestCount) == 1;
            await requests.Writer.WriteAsync(id, token);
            if (isFirstRequest)
            {
                await failFirstRequest.Task.WaitAsync(token);
                throw new InvalidOperationException("Simulated relation graph provider failure.");
            }
        });
        var previous = await RecordSnapshotAsync(services, timeout.Token);
        var queue = new MediaRelationGraphRefreshQueue();
        queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: previous);

        using var worker = CreateWorker(queue, services);
        await worker.StartAsync(timeout.Token);
        try
        {
            Assert.Equal("100", await requests.Reader.ReadAsync(timeout.Token));
            var current = await RecordSnapshotAsync(services, timeout.Token);
            queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: current);
            queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: Guid.NewGuid());
            queue.Enqueue(42, "anilist", "200");
            failFirstRequest.SetResult();

            Assert.Equal("200", await requests.Reader.ReadAsync(timeout.Token));
            Assert.Equal("100", await requests.Reader.ReadAsync(timeout.Token));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private static ServiceProvider CreateServices(Func<string, CancellationToken, Task> onRequest)
    {
        var databaseName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(databaseName));
        services.AddSingleton<ILogger<MediaTitleRelationSyncService>>(NullLogger<MediaTitleRelationSyncService>.Instance);
        services.AddScoped<MediaTitleRelationSyncService>();
        services.AddSingleton<IMediaProviderRegistry>(new MediaProviderRegistry([new StubRelationGraphProvider(onRequest)]));
        return services.BuildServiceProvider();
    }

    private static MediaRelationGraphRefreshWorker CreateWorker(MediaRelationGraphRefreshQueue queue, ServiceProvider services)
        => new(queue, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<MediaRelationGraphRefreshWorker>.Instance);

    private static async Task<Guid?> RecordSnapshotAsync(ServiceProvider services, CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<MediaTitleRelationSyncService>();
        await sync.PersistAsync(CreateSnapshot("100"), cancellationToken);

        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return (await db.MediaProviderLinks.SingleAsync(cancellationToken)).RelationsSnapshotId;
    }

    private static MediaProviderRelationGraphSnapshot CreateSnapshot(string id) => new()
    {
        ProviderId = "anilist",
        RootProviderMediaId = id,
        Nodes = [new MediaProviderRelationGraphNode { ProviderMediaId = id, Title = "Example", MediaKind = MediaKinds.Anime }],
        Edges = [],
        RefreshedProviderMediaIds = [id],
        IsComplete = true
    };

    private sealed class StubRelationGraphProvider(Func<string, CancellationToken, Task> onRequest)
        : IMediaProvider, IMediaRelationGraphProvider
    {
        public string ProviderId => "anilist";

        public async Task<MediaProviderRelationGraphSnapshot> GetRelationGraphAsync(
            int userId, string providerMediaId, CancellationToken cancellationToken)
        {
            await onRequest(providerMediaId, cancellationToken);
            return CreateSnapshot(providerMediaId);
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state, string codeChallenge)
            => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode, string redirectUri,
            string codeVerifier, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderLibraryImportResult> ImportLibraryAsync(int userId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaProviderSearchResult>> SearchAsync(int userId, MediaCatalogSearchRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderTitleDetails?> GetTitleDetailsAsync(int userId, string providerMediaId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderMutationResult> UpdateProgressAsync(int userId, MediaProgressUpdateRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderMutationResult> UpdateStatusAsync(int userId, MediaStatusUpdateRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderMutationResult> UpdateScoreAsync(int userId, MediaScoreUpdateRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaReleaseMetadata?> GetReleaseMetadataAsync(int userId, string providerMediaId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
