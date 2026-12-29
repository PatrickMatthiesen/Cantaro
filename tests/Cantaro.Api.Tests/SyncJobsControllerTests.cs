using System.Security.Claims;
using System.Text.Json;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SyncJobsControllerTests
{
    [Fact]
    public async Task List_IsUserScopedAndCursorPaged()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"sync-job-history-{Guid.NewGuid()}")
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        using var userManager = CreateUserManager(db);
        var user = TestUserFactory.Create(801, "sync-history@example.com");
        var otherUser = TestUserFactory.Create(802, "other-history@example.com");
        db.Users.AddRange(user, otherUser);

        var createdAt = DateTimeOffset.UtcNow;
        var newest = CreateJob(user.Id, Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), createdAt);
        var older = CreateJob(user.Id, Guid.Parse("11111111-1111-1111-1111-111111111111"), createdAt);
        db.MusicSyncJobs.AddRange(newest, older, CreateJob(otherUser.Id, Guid.NewGuid(), createdAt.AddMinutes(1)));
        await db.SaveChangesAsync();

        var services = new ServiceCollection().BuildServiceProvider();
        var coordinator = new PlaylistSyncCoordinator(db, [], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var controller = new SyncJobsController(
            db,
            userManager,
            new PlatformRegistry([]),
            new MusicSyncThrottleService(),
            services.GetRequiredService<IServiceScopeFactory>(), new OutboundPlaylistSyncService(db, [], coordinator),
            new MusicSyncJobEvents(), new MusicSyncJobWakeup())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())],
                        "test"))
                }
            }
        };

        var firstResult = await controller.List(null, null, null, 1, CancellationToken.None);
        var firstPage = Assert.IsType<MusicSyncJobPageResponse>(Assert.IsType<OkObjectResult>(firstResult.Result).Value);
        Assert.Equal(newest.Id, Assert.Single(firstPage.Items).Id);
        Assert.NotNull(firstPage.NextCursor);

        var secondResult = await controller.List(null, null, firstPage.NextCursor, 1, CancellationToken.None);
        var secondPage = Assert.IsType<MusicSyncJobPageResponse>(Assert.IsType<OkObjectResult>(secondResult.Result).Value);
        Assert.Equal(older.Id, Assert.Single(secondPage.Items).Id);
        Assert.Null(secondPage.NextCursor);
    }

    [Fact]
    public async Task StreamEvents_PublishesSavedProgressAndClosesAtCompletion()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"sync-job-events-{Guid.NewGuid()}").Options;
        await using var services = new ServiceCollection()
            .AddSingleton(options)
            .AddScoped<ApplicationDbContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        using var userManager = CreateUserManager(db);
        var job = CreateJob(801, Guid.NewGuid(), DateTimeOffset.UtcNow);
        job.Status = MusicSyncJobStatuses.Queued;
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();

        var events = new MusicSyncJobEvents();
        var coordinator = new PlaylistSyncCoordinator(db, [], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var controller = new SyncJobsController(db, userManager, new PlatformRegistry([]), new MusicSyncThrottleService(),
            services.GetRequiredService<IServiceScopeFactory>(), new OutboundPlaylistSyncService(db, [], coordinator),
            events, new MusicSyncJobWakeup());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var denied = controller.StreamEvents(job.Id, 802, timeout.Token).GetAsyncEnumerator();
        Assert.False(await denied.MoveNextAsync());

        await using var stream = controller.StreamEvents(job.Id, 801, timeout.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        Assert.Equal(MusicSyncJobStatuses.Queued, stream.Current.Data.Status);
        var next = stream.MoveNextAsync().AsTask();

        // A notification for a different job does not change this stream.
        events.Publish(Guid.NewGuid());
        Assert.False(next.IsCompleted);
        job.Status = MusicSyncJobStatuses.Completed;
        job.UpdatedAt = job.CreatedAt.AddSeconds(1);
        await db.SaveChangesAsync();
        events.Publish(job.Id);

        Assert.True(await next);
        Assert.Equal(MusicSyncJobStatuses.Completed, stream.Current.Data.Status);
        Assert.False(await stream.MoveNextAsync());
    }

    [Fact]
    public void ToResponse_SanitizesLegacyStoredExceptions()
    {
        var job = CreateJob(801, Guid.NewGuid(), DateTimeOffset.UtcNow);
        job.ResultsJson = JsonSerializer.Serialize(new[]
        {
            new BatchSyncResult
            {
                ServicePlaylistId = "playlist-1",
                PlaylistName = "Road songs",
                Success = false,
                Error = "Npgsql.PostgresException: secret details"
            }
        });

        var result = Assert.Single(SyncJobsController.ToResponse(job).Results);

        Assert.Equal("sync_failed", result.ErrorCode);
        Assert.Equal("Cantaro couldn't finish syncing. Check your library and the platform playlist before trying again.", result.ErrorMessage);
        Assert.DoesNotContain("Postgres", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Playlist could not be synced. Check the server logs for details.", "Check your library")]
    [InlineData("Playlist could not be exported. Check the server logs for details.", "Check the destination playlist")]
    public void ToResponse_ProvidesNextStepsForStoredFailuresWithoutEnablingRetry(string previous, string action)
    {
        var job = CreateJob(801, Guid.NewGuid(), DateTimeOffset.UtcNow);
        job.ErrorMessage = previous;
        job.ResultsJson = JsonSerializer.Serialize(new[]
        {
            new BatchSyncResult
            {
                ServicePlaylistId = "playlist-1", PlaylistName = "Road songs",
                Success = false, ErrorCode = "sync_failed", Error = previous
            }
        });

        var response = SyncJobsController.ToResponse(job);
        var result = Assert.Single(response.Results);
        Assert.Contains(action, response.ErrorMessage);
        Assert.Equal(response.ErrorMessage, result.ErrorMessage);
        Assert.DoesNotContain("server logs", result.ErrorMessage);
        Assert.False(result.Retryable);
        Assert.Equal(previous, job.ErrorMessage);
    }

    [Fact]
    public async Task ListGetAndEvents_DoNotLookupUserInUserStoreOffline()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"sync-job-claims-{Guid.NewGuid()}")
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var user = TestUserFactory.Create(812, "claims-offline@example.test");
        var job = CreateJob(user.Id, Guid.NewGuid(), DateTimeOffset.UtcNow);
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();

        var throwingStore = new ThrowingFindUserStore(db);
        using var userManager = new UserManager<User>(
            throwingStore,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<User>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<User>>.Instance);

        await using var services = new ServiceCollection().BuildServiceProvider();
        var coordinator = new PlaylistSyncCoordinator(db, [], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var controller = new SyncJobsController(
            db, userManager, new PlatformRegistry([]), new MusicSyncThrottleService(),
            services.GetRequiredService<IServiceScopeFactory>(),
            new OutboundPlaylistSyncService(db, [], coordinator), new MusicSyncJobEvents(), new MusicSyncJobWakeup())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"))
                }
            }
        };

        var list = await controller.List(null, null, null, 1, CancellationToken.None);
        var get = await controller.Get(job.Id, CancellationToken.None);
        var eventsResult = await controller.Events(job.Id, CancellationToken.None);

        var page = Assert.IsType<MusicSyncJobPageResponse>(Assert.IsType<OkObjectResult>(list.Result).Value);
        Assert.Equal(job.Id, Assert.Single(page.Items).Id);
        Assert.IsType<OkObjectResult>(get.Result);
        Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ServerSentEventsResult<MusicSyncJobResponse>>(eventsResult);
    }

    private sealed class ThrowingFindUserStore(ApplicationDbContext db)
        : UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db)
    {
        public override Task<User?> FindByIdAsync(string userId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("SyncJobsController should read the user id from claims instead of querying AspNetUsers.");
    }

    [PostgresFact]
    public async Task ListGetAndEvents_ReadUserIdFromClaimsWithoutQueryingAspNetUsers()
    {
        var userQueries = 0;
        var interceptor = new UserQueryCounter(() => userQueries++);
        await using var schema = await PostgresTestSchema.CreateAsync(interceptor: interceptor);
        var db = schema.Db;
        using var userManager = CreateUserManager(db);
        var user = TestUserFactory.Create(811, "claims-only@example.test");
        db.Users.Add(user);
        var job = CreateJob(user.Id, Guid.NewGuid(), DateTimeOffset.UtcNow);
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();
        userQueries = 0;

        await using var services = new ServiceCollection().BuildServiceProvider();
        var coordinator = new PlaylistSyncCoordinator(db, [], [], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var controller = new SyncJobsController(
            db, userManager, new PlatformRegistry([]), new MusicSyncThrottleService(),
            services.GetRequiredService<IServiceScopeFactory>(),
            new OutboundPlaylistSyncService(db, [], coordinator), new MusicSyncJobEvents(), new MusicSyncJobWakeup())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())], "test"))
                }
            }
        };

        var list = await controller.List(null, null, null, 1, CancellationToken.None);
        var get = await controller.Get(job.Id, CancellationToken.None);
        var eventsResult = await controller.Events(job.Id, CancellationToken.None);

        var page = Assert.IsType<MusicSyncJobPageResponse>(Assert.IsType<OkObjectResult>(list.Result).Value);
        Assert.Equal(job.Id, Assert.Single(page.Items).Id);
        Assert.IsType<OkObjectResult>(get.Result);
        Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ServerSentEventsResult<MusicSyncJobResponse>>(eventsResult);
        Assert.Equal(0, userQueries);
    }

    private sealed class UserQueryCounter(Action onUserQuery) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("AspNetUsers", StringComparison.Ordinal))
                onUserQuery();
            return ValueTask.FromResult(result);
        }
    }

    private static MusicSyncJob CreateJob(int userId, Guid id, DateTimeOffset createdAt) => new()
    {
        Id = id,
        UserId = userId,
        Service = "youtube",
        PlaylistsJson = "[]",
        Status = MusicSyncJobStatuses.Completed,
        CreatedAt = createdAt,
        UpdatedAt = createdAt
    };

    private static UserManager<User> CreateUserManager(ApplicationDbContext db)
    {
        var store = new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db);
        return new UserManager<User>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<User>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            null!,
            NullLogger<UserManager<User>>.Instance);
    }
}
