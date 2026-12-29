using System.Collections.Concurrent;
using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistConcurrentCaptureTests
{
    private const int UserId = 24;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [PostgresFact]
    public async Task ScheduledCapturesOverlapAndMaterializeInServiceOrderAfterBothPublish()
    {
        var publication = new PublicationSignal();
        await using var schema = await PostgresTestSchema.CreateAsync(interceptor: publication);
        var fixture = await Fixture.SeedAsync(schema);
        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services);
        using var timeout = new CancellationTokenSource(Timeout);
        var run = scheduler.ProcessNextAsync(timeout.Token);
        try
        {
            await AssertConcurrentCapturesAsync(fixture, schema.Db, timeout.Token);

            var published = publication.WatchNextCommit();
            fixture.YouTube.Release.TrySetResult();
            await published.WaitAsync(timeout.Token);
            var first = Assert.Single(await schema.Db.PlaylistSourceSnapshots.AsNoTracking().ToListAsync(timeout.Token));
            Assert.Equal(fixture.YouTube.MappingId, first.MappingId);
            Assert.False(first.IsClassified);
            Assert.Empty(fixture.Materialized);
        }
        finally
        {
            fixture.ReleaseCaptures();
            await run;
        }

        Assert.True(await run);
        Assert.Collection(fixture.Materialized,
            spotify =>
            {
                Assert.Equal(fixture.Spotify.MappingId, spotify.MappingId);
                Assert.Equal(2, spotify.Published.Count);
                Assert.All(spotify.Published.Values, classified => Assert.False(classified));
            },
            youtube =>
            {
                Assert.Equal(fixture.YouTube.MappingId, youtube.MappingId);
                Assert.True(youtube.Published[fixture.Spotify.MappingId]);
                Assert.False(youtube.Published[fixture.YouTube.MappingId]);
            });
        await AssertImportedAsync(fixture, schema.Db, fixture.Spotify, fixture.YouTube);
        await AssertReleasedAsync(fixture, schema.Db, services, scheduler);
    }

    [PostgresTheory]
    [InlineData(503, "error")]
    [InlineData(429, "rate_limited")]
    public async Task FailedConcurrentCapturePreservesItsRetryAndTheHealthyImport(int statusCode, string expectedStatus)
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var fixture = await Fixture.SeedAsync(schema);
        fixture.Spotify.Failure = new PlatformApiException("provider_failure", "Spotify capture failed.", statusCode,
            retryAfter: TimeSpan.FromMinutes(5));
        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services);
        using var timeout = new CancellationTokenSource(Timeout);
        var run = scheduler.ProcessNextAsync(timeout.Token);
        try
        {
            await AssertConcurrentCapturesAsync(fixture, schema.Db, timeout.Token);
        }
        finally
        {
            fixture.ReleaseCaptures();
            await run;
        }

        Assert.True(await run);
        Assert.Equal(fixture.YouTube.MappingId, Assert.Single(fixture.Materialized).MappingId);
        var failed = await schema.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(link => link.Service == "spotify");
        Assert.Equal(expectedStatus, failed.LastSyncStatus);
        Assert.Equal(fixture.Clock.GetUtcNow().AddMinutes(5), failed.NextAttemptAt);
        Assert.Null(failed.LastSyncedAt);
        await AssertImportedAsync(fixture, schema.Db, fixture.YouTube);
        await AssertReleasedAsync(fixture, schema.Db, services, scheduler);
    }

    [PostgresFact]
    public async Task ScheduledRunSkipsProviderInCooldownAndImportsTheReadyCopy()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var fixture = await Fixture.SeedAsync(schema, spotifyOnCooldown: true);
        await using var services = fixture.CreateServices();
        using var scheduler = fixture.CreateScheduler(services);
        using var timeout = new CancellationTokenSource(Timeout);
        fixture.ReleaseCaptures();

        Assert.True(await scheduler.ProcessNextAsync(timeout.Token));

        Assert.False(fixture.Spotify.Started.Task.IsCompleted);
        Assert.True(fixture.YouTube.Started.Task.IsCompletedSuccessfully);
        Assert.Equal(fixture.YouTube.MappingId, Assert.Single(fixture.Materialized).MappingId);
        var deferred = await schema.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(link => link.Service == "spotify");
        Assert.Equal("rate_limited", deferred.LastSyncStatus);
        Assert.Equal(fixture.Clock.GetUtcNow().AddMinutes(5), deferred.NextAttemptAt);
        await AssertImportedAsync(fixture, schema.Db, fixture.YouTube);
        await AssertReleasedAsync(fixture, schema.Db, services, scheduler);
    }

    private static async Task AssertConcurrentCapturesAsync(Fixture fixture, ApplicationDbContext db, CancellationToken ct)
    {
        var captures = await Task.WhenAll(fixture.Spotify.Started.Task, fixture.YouTube.Started.Task).WaitAsync(ct);
        var contexts = fixture.Contexts.ToArray();
        Assert.Equal(3, contexts.Length);
        Assert.NotSame(captures[0].Db, captures[1].Db);
        Assert.All(captures, capture => Assert.NotSame(contexts[0], capture.Db));

        var playlist = await db.Playlists.AsNoTracking().SingleAsync(ct);
        var lease = Assert.IsType<Guid>(playlist.SyncLeaseId);
        Assert.All(captures, capture => Assert.Equal(lease, capture.LeaseId));
        Assert.Empty(fixture.Materialized);
        Assert.Empty(await db.PlaylistSourceSnapshots.AsNoTracking().ToListAsync(ct));
    }

    private static async Task AssertImportedAsync(Fixture fixture, ApplicationDbContext db, params Remote[] expected)
    {
        var snapshots = await db.PlaylistSourceSnapshots.AsNoTracking().ToListAsync();
        Assert.Equal(expected.Length, snapshots.Count);
        var occurrences = await db.PlaylistSourceOccurrences.AsNoTracking().ToListAsync();
        Assert.Equal(expected.Length, occurrences.Count);
        var links = await db.ServicePlaylistMappings.AsNoTracking().ToListAsync();
        var entries = await db.PlaylistEntries.AsNoTracking().ToListAsync();
        Assert.Equal(expected.Select(remote => (Guid?)remote.TrackId).Order(), entries.Select(entry => entry.TrackId).Order());
        foreach (var remote in expected)
        {
            var link = links.Single(item => item.Id == remote.MappingId);
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Equal(fixture.Clock.GetUtcNow(), link.LastSyncedAt);
            Assert.Null(link.NextAttemptAt);
            var snapshot = snapshots.Single(item => item.MappingId == remote.MappingId);
            Assert.True(snapshot.IsClassified);
            Assert.Equal((fixture.PlaylistId, UserId, remote.Service, remote.AccountId, remote.Owner, remote.PlaylistId),
                (snapshot.PlaylistId, snapshot.UserId, snapshot.Service, snapshot.ConnectedServiceAccountId,
                    snapshot.ExternalAccountId, snapshot.ServicePlaylistId));
            var occurrence = occurrences.Single(item => item.MappingId == remote.MappingId);
            Assert.Equal(remote.TrackExternalId, occurrence.ExternalId);
        }
    }

    private static async Task AssertReleasedAsync(Fixture fixture, ApplicationDbContext db, ServiceProvider services,
        PlaylistSyncScheduler scheduler)
    {
        Assert.All(fixture.Contexts, context => Assert.Throws<ObjectDisposedException>(() => context.ChangeTracker));
        var playlist = await db.Playlists.AsNoTracking().SingleAsync();
        Assert.Null(playlist.SyncLeaseId);
        Assert.Null(playlist.SyncLeaseExpiresAt);
        Assert.False(await scheduler.ProcessNextAsync(default));
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PlaylistSyncCoordinator>()
            .WithPlaylistLeaseAsync(UserId, fixture.PlaylistId, _ => Task.CompletedTask, default);
    }

    private sealed class Fixture(DbContextOptions<ApplicationDbContext> options)
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        public Guid PlaylistId { get; } = Guid.NewGuid();
        public Remote Spotify { get; } = new("spotify", 1);
        public Remote YouTube { get; } = new("youtube", 2);
        public ConcurrentQueue<ApplicationDbContext> Contexts { get; } = new();
        public ConcurrentQueue<Materialization> Materialized { get; } = new();

        public static async Task<Fixture> SeedAsync(PostgresTestSchema schema, bool spotifyOnCooldown = false)
        {
            var fixture = new Fixture(schema.Options);
            var db = schema.Db;
            var now = fixture.Clock.GetUtcNow();
            db.Users.Add(TestUserFactory.Create(UserId, "parallel-capture@example.test"));
            db.Playlists.Add(new Playlist
            {
                Id = fixture.PlaylistId, UserId = UserId, Name = "Playlist", SyncEnabled = true, NextSyncAt = now
            });
            foreach (var remote in new[] { fixture.Spotify, fixture.YouTube })
            {
                var deferred = spotifyOnCooldown && remote == fixture.Spotify;
                db.Tracks.Add(new Track { Id = remote.TrackId });
                db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
                {
                    Id = remote.MappingId, PlaylistId = fixture.PlaylistId, UserId = UserId, Service = remote.Service,
                    ServicePlaylistId = remote.PlaylistId, ExternalAccountId = remote.Owner, SyncMode = "import_only",
                    LastSyncStatus = deferred ? "rate_limited" : null,
                    NextAttemptAt = deferred ? now.AddMinutes(5) : null,
                    AutomaticAttempt = deferred,
                    ConnectedServiceAccount = new ConnectedServiceAccount
                    {
                        Id = remote.AccountId, UserId = UserId, Service = remote.Service, ExternalAccountId = remote.Owner
                    }
                });
            }
            await db.SaveChangesAsync();
            return fixture;
        }

        public ServiceProvider CreateServices()
            => new ServiceCollection()
                .AddLogging()
                .AddSingleton<TimeProvider>(Clock)
                .AddScoped(_ =>
                {
                    var context = new ApplicationDbContext(options);
                    Contexts.Enqueue(context);
                    return context;
                })
                .AddScoped<IPlaylistSyncProvider>(scope => new Provider(Spotify, scope.GetRequiredService<ApplicationDbContext>(), this))
                .AddScoped<IPlaylistSyncProvider>(scope => new Provider(YouTube, scope.GetRequiredService<ApplicationDbContext>(), this))
                .AddScoped<PlaylistSyncCoordinator>()
                .BuildServiceProvider(validateScopes: true);

        public PlaylistSyncScheduler CreateScheduler(IServiceProvider services)
            => new(services.GetRequiredService<IServiceScopeFactory>(), new ConfigurationManager(),
                Clock, NullLogger<PlaylistSyncScheduler>.Instance);

        public void ReleaseCaptures()
        {
            Spotify.Release.TrySetResult();
            YouTube.Release.TrySetResult();
        }
    }

    private sealed class Remote(string service, int accountId)
    {
        public string Service { get; } = service;
        public int AccountId { get; } = accountId;
        public string Owner => $"{Service}-owner";
        public string PlaylistId => $"{Service}-playlist";
        public string TrackExternalId => $"{Service}-song";
        public Guid MappingId { get; } = Guid.NewGuid();
        public Guid TrackId { get; } = Guid.NewGuid();
        public TaskCompletionSource<(ApplicationDbContext Db, Guid? LeaseId)> Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PlatformApiException? Failure { get; set; }
    }

    private sealed record Materialization(Guid MappingId, Dictionary<Guid, bool> Published);

    private sealed class Provider(Remote remote, ApplicationDbContext db, Fixture fixture)
        : IPlaylistSyncProvider, IPlaylistSnapshotSource
    {
        public string PlatformId => remote.Service;

        public async Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            var read = await PlaylistReadAccount.CaptureAsync(db, account, PlatformId, ct);
            var lease = await db.Playlists.AsNoTracking().Select(playlist => playlist.SyncLeaseId).SingleAsync(ct);
            remote.Started.SetResult((db, lease));
            await remote.Release.Task.WaitAsync(ct);
            if (remote.Failure is { } failure) throw failure;

            var slot = new PlaylistRemoteTrack(remote.TrackExternalId, null, null, remote.TrackExternalId, 0,
                RemoteItemId: PlatformId == "youtube" ? "youtube-item" : null);
            var membership = new PlaylistRemoteSnapshot(playlistId, "Remote copy", [slot], Revision: "revision");
            return new(read, membership, async (mappingId, token) =>
            {
                await read.ValidateAsync(db, token);
                Assert.Equal(remote.MappingId, mappingId);
                var published = await db.PlaylistSourceSnapshots.AsNoTracking()
                    .ToDictionaryAsync(snapshot => snapshot.MappingId, snapshot => snapshot.IsClassified, token);
                fixture.Materialized.Enqueue(new(remote.MappingId, published));
                return membership with { Tracks = [slot with { TrackId = remote.TrackId }] };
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

    private sealed class PublicationSignal : DbTransactionInterceptor
    {
        private readonly TaskCompletionSource _committed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _watching;

        public Task WatchNextCommit()
        {
            Volatile.Write(ref _watching, 1);
            return _committed.Task;
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _watching) == 1) _committed.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
