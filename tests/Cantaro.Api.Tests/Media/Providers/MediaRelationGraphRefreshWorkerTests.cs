using System.Data.Common;
using System.Threading.Channels;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MediaRelationGraphRefreshWorkerTests
{
    [PostgresFact]
    public async Task SyncWaitsForMappingLockAfterFetchingProviderSnapshot()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var schema = await PostgresTestSchema.CreateAsync();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lockAttempt = new MappingLockInterceptor();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(schema.Db.Database.GetConnectionString()).AddInterceptors(lockAttempt).Options;
        await using var writer = new ApplicationDbContext(options);
        var hold = MediaProviderSeasonMappingService.WithWriteAsync(schema.Db, async () =>
        {
            held.SetResult();
            await release.Task.WaitAsync(token);
            return true;
        }, token);
        await held.Task.WaitAsync(token);
        var fetched = false;
        var provider = new StubRelationGraphProvider((_, _) =>
        {
            fetched = true;
            return Task.CompletedTask;
        });
        var sync = new MediaTitleRelationSyncService(writer, NullLogger<MediaTitleRelationSyncService>.Instance);
        var refresh = sync.SyncAsync(42, provider, "100", token);
        try
        {
            Assert.Same(lockAttempt.Started.Task, await Task.WhenAny(refresh, lockAttempt.Started.Task).WaitAsync(token));
            Assert.True(fetched);
            Assert.False(refresh.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await hold;
        }
        Assert.True((await refresh).IsComplete);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncAsync_DiscardsSnapshotWhenAnotherRootRefreshesSharedNode(bool sharedNodeIsOnlyTarget)
    {
        const string firstRootId = "100";
        const string secondRootId = "200";
        const string sharedNodeId = "300";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var schema = await PostgresTestSchema.CreateAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(schema.Db.Database.GetConnectionString()).Options;
        await using var firstWriter = new ApplicationDbContext(options);
        var firstSync = new MediaTitleRelationSyncService(firstWriter, NullLogger<MediaTitleRelationSyncService>.Instance);
        var secondSync = new MediaTitleRelationSyncService(schema.Db, NullLogger<MediaTitleRelationSyncService>.Instance);

        await secondSync.PersistAsync(CreateSnapshot(firstRootId), token);
        var firstRoot = schema.Db.MediaProviderLinks.AsNoTracking().Where(link => link.ExternalId == firstRootId)
            .Select(link => new { link.RelationsSnapshotId, link.RelationsLastVerifiedAt, link.MediaTitle!.CanonicalTitle });
        var originalRoot = await firstRoot.SingleAsync(token);

        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstProvider = new StubRelationGraphProvider(async (_, cancellationToken) =>
        {
            fetchStarted.SetResult();
            await releaseFetch.Task.WaitAsync(cancellationToken);
        }, CreateOverlappingSnapshot(firstRootId, sharedNodeId, "Older", sharedNodeIsOnlyTarget));
        var secondProvider = new StubRelationGraphProvider((_, _) => Task.CompletedTask,
            CreateOverlappingSnapshot(secondRootId, sharedNodeId, "Newer"));

        var staleRefresh = firstSync.SyncAsync(42, firstProvider, firstRootId, token);
        try
        {
            await fetchStarted.Task.WaitAsync(token);
            Assert.True((await secondSync.SyncAsync(42, secondProvider, secondRootId, token)).IsComplete);
        }
        finally
        {
            releaseFetch.TrySetResult();
            await staleRefresh;
        }

        Assert.False((await staleRefresh).IsComplete);
        Assert.Equal(originalRoot, await firstRoot.SingleAsync(token));
        var secondRoot = await schema.Db.MediaProviderLinks.AsNoTracking()
            .SingleAsync(link => link.ExternalId == secondRootId, token);
        var sharedNode = await schema.Db.MediaProviderLinks.AsNoTracking().Include(link => link.MediaTitle)
            .SingleAsync(link => link.ExternalId == sharedNodeId, token);
        Assert.NotNull(secondRoot.RelationsSnapshotId);
        Assert.Equal(secondRoot.RelationsSnapshotId, sharedNode.RelationsSnapshotId);
        Assert.Equal(secondRoot.RelationsLastVerifiedAt, sharedNode.RelationsLastVerifiedAt);
        Assert.Equal("Newer shared title", sharedNode.MediaTitle!.CanonicalTitle);
        var edge = Assert.Single(await schema.Db.MediaTitleRelations.AsNoTracking().ToListAsync(token));
        Assert.Equal((sharedNode.MediaTitleId, secondRoot.MediaTitleId, MediaRelationTypes.Sequel),
            (edge.MediaTitleId, edge.RelatedMediaTitleId, edge.RelationType));
    }

    [PostgresFact]
    public async Task SyncAsync_RetriesWhenConcurrentCatalogWriteInsertsNodeLink()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var schema = await PostgresTestSchema.CreateAsync();
        var baseOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(schema.Db.Database.GetConnectionString()).Options;
        var rootTitle = new MediaTitle
        {
            Id = Guid.NewGuid(), CanonicalTitle = "Root", MediaKind = MediaKinds.Anime,
            SupportsEpisodeProgress = true, PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode
        };
        schema.Db.AddRange(rootTitle, new MediaProviderLink
        {
            Id = Guid.NewGuid(), MediaTitleId = rootTitle.Id, Provider = "anilist", ExternalId = "100",
            LinkSource = MediaMappingSources.Imported, LastVerifiedAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        await schema.Db.SaveChangesAsync(token);

        var interceptor = new FirstSaveInterceptor(async ct =>
        {
            await using var contender = new ApplicationDbContext(baseOptions);
            var concurrentTitle = new MediaTitle
            {
                Id = Guid.NewGuid(), CanonicalTitle = "Concurrent Sequel", MediaKind = MediaKinds.Anime,
                SupportsEpisodeProgress = true, PrimaryProgressDimension = MediaProgressDimensions.Episode,
                ReleaseStatusDimension = MediaProgressDimensions.Episode
            };
            contender.AddRange(concurrentTitle, new MediaProviderLink
            {
                Id = Guid.NewGuid(), MediaTitleId = concurrentTitle.Id, Provider = "anilist", ExternalId = "300",
                LinkSource = MediaMappingSources.Automatic, LastVerifiedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
            });
            await contender.SaveChangesAsync(ct);
        });
        var writerOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(schema.Db.Database.GetConnectionString()).AddInterceptors(interceptor).Options;
        await using var writer = new ApplicationDbContext(writerOptions);
        var sync = new MediaTitleRelationSyncService(writer, NullLogger<MediaTitleRelationSyncService>.Instance);
        var provider = new StubRelationGraphProvider((_, _) => Task.CompletedTask,
            CreateOverlappingSnapshot("100", "300", "Synced"));

        var result = await sync.SyncAsync(42, provider, "100", token);

        Assert.Equal(1, interceptor.InterceptCount);
        Assert.True(result.IsComplete);
        Assert.Equal(2, await schema.Db.MediaTitles.AsNoTracking().CountAsync(token));
        Assert.Equal(2, await schema.Db.MediaProviderLinks.AsNoTracking().CountAsync(token));
        Assert.Single(await schema.Db.MediaTitleRelations.AsNoTracking().ToListAsync(token));
    }

    [PostgresFact]
    public async Task SyncAsync_RetriesWhenConcurrentMetadataWriteUpdatesTitle()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        await using var schema = await PostgresTestSchema.CreateAsync();
        var baseOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(schema.Db.Database.GetConnectionString()).Options;
        var rootTitle = new MediaTitle
        {
            Id = Guid.NewGuid(), CanonicalTitle = "Root", Synonyms = ["Old Alias"], MediaKind = MediaKinds.Anime,
            SupportsEpisodeProgress = true, PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode
        };
        schema.Db.AddRange(rootTitle, new MediaProviderLink
        {
            Id = Guid.NewGuid(), MediaTitleId = rootTitle.Id, Provider = "anilist", ExternalId = "100",
            LinkSource = MediaMappingSources.Imported, LastVerifiedAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        await schema.Db.SaveChangesAsync(token);

        var interceptor = new FirstSaveInterceptor(async ct =>
        {
            await using var contender = new ApplicationDbContext(baseOptions);
            var existing = await contender.MediaTitles.SingleAsync(title => title.Id == rootTitle.Id, ct);
            existing.Synonyms = ["Concurrent Alias"];
            await contender.SaveChangesAsync(ct);
        });
        var writerOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(schema.Db.Database.GetConnectionString()).AddInterceptors(interceptor).Options;
        await using var writer = new ApplicationDbContext(writerOptions);
        var sync = new MediaTitleRelationSyncService(writer, NullLogger<MediaTitleRelationSyncService>.Instance);
        var snapshot = CreateSnapshot("100");
        snapshot.Nodes[0].Title = "Updated Root";
        snapshot.Nodes[0].Synonyms = ["Synced Alias"];
        var provider = new StubRelationGraphProvider((_, _) => Task.CompletedTask, snapshot);

        var result = await sync.SyncAsync(42, provider, "100", token);

        Assert.Equal(1, interceptor.InterceptCount);
        Assert.True(result.IsComplete);
        var updated = await schema.Db.MediaTitles.AsNoTracking().SingleAsync(title => title.Id == rootTitle.Id, token);
        Assert.Equal("Updated Root", updated.CanonicalTitle);
        Assert.Equal(["Synced Alias"], updated.Synonyms);
    }

    private sealed class FirstSaveInterceptor(Func<CancellationToken, Task> onFirstSave) : SaveChangesInterceptor
    {
        public int InterceptCount { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (InterceptCount == 0)
            {
                InterceptCount++;
                await onFirstSave(cancellationToken);
            }
            return result;
        }
    }

    private sealed class MappingLockInterceptor : DbCommandInterceptor
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
            {
                Started.TrySetResult();
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Worker_RefreshesFreshSnapshotWhenQueuedRoutineIsUpgraded()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = Channel.CreateUnbounded<string>();
        await using var services = CreateServices((id, token) => requests.Writer.WriteAsync(id, token).AsTask());
        var snapshot = await RecordSnapshotAsync(services, timeout.Token);
        await RecordSnapshotAsync(services, timeout.Token, "200", verified: false);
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
        await RecordSnapshotAsync(services, timeout.Token, "200", verified: false);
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

    [Fact]
    public async Task Worker_DiscardsRepairWhenSnapshotChangesDuringFetch()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = Channel.CreateUnbounded<string>();
        var finishRepair = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var services = CreateServices(async (id, token) =>
        {
            await requests.Writer.WriteAsync(id, token);
            if (id == "100")
            {
                await finishRepair.Task.WaitAsync(token);
            }
        });
        var previous = await RecordSnapshotAsync(services, timeout.Token);
        await RecordSnapshotAsync(services, timeout.Token, "200", verified: false);
        var queue = new MediaRelationGraphRefreshQueue();
        queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: previous);
        queue.Enqueue(42, "anilist", "200");

        using var worker = CreateWorker(queue, services);
        await worker.StartAsync(timeout.Token);
        try
        {
            Assert.Equal("100", await requests.Reader.ReadAsync(timeout.Token));
            var newer = await RecordSnapshotAsync(services, timeout.Token);
            Assert.NotEqual(previous, newer);
            finishRepair.SetResult();

            Assert.Equal("200", await requests.Reader.ReadAsync(timeout.Token));
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var current = await db.MediaProviderLinks.SingleAsync(link => link.ExternalId == "100", timeout.Token);
            Assert.Equal(newer, current.RelationsSnapshotId);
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

    private static async Task<Guid?> RecordSnapshotAsync(
        ServiceProvider services, CancellationToken cancellationToken, string mediaId = "100", bool verified = true)
    {
        using var scope = services.CreateScope();
        var sync = scope.ServiceProvider.GetRequiredService<MediaTitleRelationSyncService>();
        var snapshot = CreateSnapshot(mediaId);
        if (!verified)
        {
            snapshot.RefreshedProviderMediaIds = [];
        }
        await sync.PersistAsync(snapshot, cancellationToken);

        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return (await db.MediaProviderLinks.SingleAsync(link => link.ExternalId == mediaId, cancellationToken))
            .RelationsSnapshotId;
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

    private static MediaProviderRelationGraphSnapshot CreateOverlappingSnapshot(
        string rootId, string sharedNodeId, string version, bool sharedNodeIsOnlyTarget = false)
    {
        var snapshot = CreateSnapshot(rootId);
        snapshot.Nodes[0].Title = $"{version} root title";
        snapshot.Nodes = [snapshot.Nodes[0], new MediaProviderRelationGraphNode
        {
            ProviderMediaId = sharedNodeId, Title = $"{version} shared title", MediaKind = MediaKinds.Anime
        }];
        snapshot.Edges = [new MediaProviderRelationGraphEdge
        {
            MediaProviderMediaId = sharedNodeIsOnlyTarget ? rootId : sharedNodeId,
            RelatedProviderMediaId = sharedNodeIsOnlyTarget ? sharedNodeId : rootId,
            RelationType = MediaRelationTypes.Sequel
        }];
        snapshot.RefreshedProviderMediaIds = sharedNodeIsOnlyTarget ? [rootId] : [rootId, sharedNodeId];
        return snapshot;
    }

    private sealed class StubRelationGraphProvider(
        Func<string, CancellationToken, Task> onRequest, MediaProviderRelationGraphSnapshot? snapshot = null)
        : IMediaProvider, IMediaRelationGraphProvider
    {
        public string ProviderId => "anilist";

        public async Task<MediaProviderRelationGraphSnapshot> GetRelationGraphAsync(
            int userId, string providerMediaId, CancellationToken cancellationToken)
        {
            await onRequest(providerMediaId, cancellationToken);
            return snapshot ?? CreateSnapshot(providerMediaId);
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
