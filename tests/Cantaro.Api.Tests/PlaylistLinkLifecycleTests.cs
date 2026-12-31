using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class PlaylistLinkLifecycleTests
{
    [Fact]
    public async Task Attach_RejectsChangedPreviewBeforeCreatingMapping()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);
        scope.Provider.Name = "Renamed outside Cantaro";

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.AttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist",
            "bidirectional", "combine", preview.PreviewToken, default));

        Assert.Equal("stale_preview", error.Code);
        Assert.Empty(await scope.Db.ServicePlaylistMappings.ToListAsync());
        Assert.Equal(0, scope.Writer.Creates);
        Assert.Equal(0, scope.Writer.Writes);
    }

    [Fact]
    public async Task Attach_RejectsChangeOnExactInitializationRead()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);
        scope.Provider.OnRead = () =>
        {
            if (scope.Provider.Reads == 2) scope.Provider.Name = "Edited during attach";
        };

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.AttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist",
            "bidirectional", "platform", preview.PreviewToken, default));

        Assert.Equal("stale_preview", error.Code);
        var pending = await scope.Db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("paused", pending.State);
        Assert.Equal("initialization_pending", pending.LastSyncStatus);
        Assert.Null(pending.BaselineJson);
        Assert.Equal(0, scope.Writer.Writes);
    }

    [Fact]
    public async Task CreatePreview_ShowsSameNameOverlapAndLinksOwnedByOtherCanonicalPlaylist()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.Playlist.Name = "  Café songs ";
        scope.Provider.Name = "Café songs";
        scope.Provider.Playlists = [new PlatformPlaylistDto
        {
            Id = "remote-playlist", Title = "CAFÉ SONGS", ItemCount = 2
        }];
        var observation = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private, Id = Guid.NewGuid(), SourceType = "youtube",
            ExternalId = "song-1", Title = "Song", MatchStatus = TrackMatchingStatuses.Pending  };
        scope.Db.TrackObservations.Add(observation);
        scope.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scope.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id,
            TrackObservationId = observation.Id, Position = 0
        });
        var other = new Playlist { Id = Guid.NewGuid(), UserId = scope.UserId,
            Name = "Other", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        scope.Db.Playlists.Add(other);
        var linked = scope.AddMapping();
        linked.PlaylistId = other.Id;
        await scope.Db.SaveChangesAsync();
        scope.Provider.SnapshotOverride = new PlaylistRemoteSnapshot("remote-playlist", "Café songs",
            [new PlaylistRemoteTrack("song-1", null, observation.Id, "Song", 0)]);

        var preview = await scope.Lifecycle.PreviewCreateAsync(scope.UserId,
            scope.Playlist.Id, "youtube", default);

        var candidate = Assert.Single(preview.Candidates);
        Assert.Equal(other.Id, candidate.LinkedPlaylistId);
        Assert.Equal(1, candidate.SharedTrackCount);
        Assert.Equal(1, candidate.RemoteTrackCount);
        Assert.Null(candidate.ComparisonError);
        Assert.Equal(0, scope.Writer.Creates);
    }

    [Fact]
    public async Task Create_RequiresReviewForSameNameAndRejectsStaleAccount()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.Provider.Playlists = [new PlatformPlaylistDto
        {
            Id = "remote-playlist", Title = scope.Playlist.Name, ItemCount = 0
        }];
        var missingReview = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.CreateLinkAsync(scope.UserId, scope.Playlist.Id, "youtube", null, default));
        Assert.Equal("create_preview_required", missingReview.Code);
        var preview = await scope.Lifecycle.PreviewCreateAsync(scope.UserId,
            scope.Playlist.Id, "youtube", default);
        scope.Account.ExternalAccountId = "changed-account";
        await scope.Db.SaveChangesAsync();

        var stale = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.CreateLinkAsync(scope.UserId, scope.Playlist.Id,
                "youtube", preview.PreviewToken, default));
        Assert.Equal("stale_preview", stale.Code);
        Assert.Equal(0, scope.Writer.Creates);
    }

    [Fact]
    public async Task CreatePreview_KeepsSameNameCandidateWhenTrackComparisonFails()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.Provider.Playlists = [new PlatformPlaylistDto
        {
            Id = "remote-playlist", Title = scope.Playlist.Name, ItemCount = 3
        }];
        scope.Provider.FailReadNumber = 1;

        var preview = await scope.Lifecycle.PreviewCreateAsync(scope.UserId,
            scope.Playlist.Id, "youtube", default);

        var candidate = Assert.Single(preview.Candidates);
        Assert.Equal(3, candidate.RemoteTrackCount);
        Assert.Null(candidate.SharedTrackCount);
        Assert.NotNull(candidate.ComparisonError);
        Assert.Equal(0, scope.Writer.Creates);
    }

    [Fact]
    public async Task Create_QueuesFirstSyncAndDoesNotCreateAgainForActiveLink()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var observation = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private, Id = Guid.NewGuid(), SourceType = "youtube",
            ExternalId = "song-1", Title = "Song", MatchStatus = TrackMatchingStatuses.Pending  };
        scope.Db.TrackObservations.Add(observation);
        scope.Db.PlaylistEntries.Add(new PlaylistEntry { OwnerUserId = scope.Playlist.UserId,
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id,
            TrackObservationId = observation.Id, Position = 0
        });
        await scope.Db.SaveChangesAsync();
        scope.Provider.ResolvedId = "song-1";
        scope.Writer.OnReconcile = ids => scope.Provider.SnapshotOverride = new PlaylistRemoteSnapshot(
            "created-playlist", scope.Provider.Name,
            ids.Select((id, position) => new PlaylistRemoteTrack(id, null,
                observation.Id, "Song", position)).ToList());
        var preview = await scope.Lifecycle.PreviewCreateAsync(scope.UserId,
            scope.Playlist.Id, "youtube", default);

        var first = await scope.Lifecycle.CreateLinkAsync(scope.UserId,
            scope.Playlist.Id, "youtube", preview.PreviewToken, default);
        var link = Assert.Single(first.Links);
        Assert.Equal("active", link.State);
        Assert.Equal("pending", link.LastSyncStatus);
        Assert.NotNull(link.NextAttemptAt);
        Assert.Null(link.LastSyncedAt);
        Assert.Equal(1, scope.Writer.Creates);
        Assert.Equal(0, scope.Writer.Writes);

        using var services = new ServiceCollection()
            .AddSingleton(scope.Db)
            .AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), TimeProvider.System,
            NullLogger<PlaylistSyncScheduler>.Instance);
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.Equal("success", (await scope.Db.ServicePlaylistMappings.SingleAsync()).LastSyncStatus);
        Assert.Equal(1, scope.Writer.Writes);
        Assert.Equal(new[] { "song-1" }, scope.Writer.LastWrittenIds);

        await scope.Lifecycle.CreateLinkAsync(scope.UserId, scope.Playlist.Id,
            "youtube", null, default);
        Assert.Equal(1, scope.Writer.Creates);
        Assert.Equal(1, scope.Writer.Writes);
        Assert.Single(await scope.Db.ServicePlaylistMappings.ToListAsync());
    }

    [Fact]
    public async Task Run_QueuesSyncWithoutWaitingForProviderRead()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        await scope.Db.SaveChangesAsync();

        var status = await scope.Lifecycle.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

        Assert.Equal(0, scope.Provider.Reads);
        Assert.NotNull(mapping.NextAttemptAt);
        Assert.Equal(mapping.NextAttemptAt, Assert.Single(status.Links).NextAttemptAt);
    }

    [Fact]
    public async Task FullRun_SyncsConnectedLinksWithAutomaticSchedulingDisabled()
    {
        await using var scope = await Scope.CreateAsync("youtube", configuration: new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MusicPlaylistSync:AutomaticEnabled"] = "false" })
            .Build());
        var mapping = scope.AddMapping();
        mapping.SyncMode = "import_only";
        scope.Playlist.SyncEnabled = false;
        await scope.Db.SaveChangesAsync();

        var status = await scope.Lifecycle.RunAsync(scope.UserId, scope.Playlist.Id, null, default);

        Assert.Equal("pending", Assert.Single(status.Links).LastSyncStatus);
        Assert.Equal(0, scope.Provider.Reads);
        Assert.Null(status.NextSyncAt);
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        using var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationManager { ["MusicPlaylistSync:AutomaticEnabled"] = "false" },
            TimeProvider.System, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal("success", (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).LastSyncStatus);
        Assert.Equal(1, scope.Provider.Reads);
        Assert.Null((await scope.Db.Playlists.AsNoTracking().SingleAsync()).NextSyncAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FullRun_QueuesForTheCooldownExpiryWhenEnabled(bool enabled)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["MusicPlaylistSync:Enabled"] = enabled.ToString() })
            .Build();
        await using var scope = await Scope.CreateAsync("youtube", clock, configuration);
        var mapping = scope.AddMapping();
        mapping.SyncMode = "import_only";
        mapping.LastSyncStatus = "quota_limited";
        var due = clock.GetUtcNow().AddMinutes(2);
        mapping.NextAttemptAt = due;
        await scope.Db.SaveChangesAsync();

        if (!enabled)
        {
            var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scope.Lifecycle.RunAsync(scope.UserId, scope.Playlist.Id, null, default));
            Assert.Equal("playlist_sync_disabled", error.Code);
            Assert.Null(scope.Playlist.ManualSyncRequestedAt);
            Assert.Equal(0, scope.Provider.Reads);
            return;
        }

        var status = await scope.Lifecycle.RunAsync(scope.UserId, scope.Playlist.Id, null, default);
        var link = Assert.Single(status.Links);
        Assert.Equal("quota_limited", link.LastSyncStatus);
        Assert.Equal(due, link.NextAttemptAt);
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        using var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            configuration, clock, NullLogger<PlaylistSyncScheduler>.Instance);
        clock.Advance(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(0, scope.Provider.Reads);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(1, scope.Provider.Reads);
    }

    [Fact]
    public async Task ProviderRateLimit_DoesNotConsumeFailureAttempts()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.AttemptCount = 4;
        scope.Provider.ReadFailure = new PlatformApiException("rate_limited", "Try later.", 429,
            TimeSpan.FromMinutes(12));
        await scope.Db.SaveChangesAsync();
        var before = DateTimeOffset.UtcNow;

        await scope.Coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

        Assert.Equal("rate_limited", mapping.LastSyncStatus);
        Assert.Null(mapping.LastError);
        Assert.Equal(4, mapping.AttemptCount);
        Assert.True(mapping.NextAttemptAt >= before.AddMinutes(12));
    }

    [Fact]
    public async Task FirstAttach_ReconnectRequiresFreshApprovalAfterRecovery()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);
        scope.Provider.ReadFailureNumber = 3;
        scope.Provider.ReadFailureAtNumber = new PlatformReconnectRequiredException("Reconnect YouTube to continue.");
        scope.Provider.OnRead = () =>
        {
            if (scope.Provider.Reads != 2) return;
            scope.Account.ConnectionState = "reconnect_required";
            scope.Db.SaveChanges();
        };

        await Assert.ThrowsAsync<PlatformReconnectRequiredException>(() => scope.Lifecycle.AttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist",
            "import_only", "platform", preview.PreviewToken, default));

        var mapping = await scope.Db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("paused", mapping.State);
        Assert.Equal("platform", mapping.InitialMode);
        Assert.Equal("reconnect_required", mapping.LastSyncStatus);
        Assert.NotNull(mapping.NextAttemptAt);
        var readsAtFailure = scope.Provider.Reads;
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["MusicPlaylistSync:AutomaticEnabled"] = "false" }).Build(),
            TimeProvider.System, NullLogger<PlaylistSyncScheduler>.Instance);
        Assert.False(await scheduler.ProcessNextAsync(default));
        var account = await scope.Db.ConnectedServiceAccounts.SingleAsync();
        Assert.Equal("remote-account", account.ExternalAccountId);
        account.ConnectionState = "connected";
        await scope.Db.SaveChangesAsync();
        scope.Provider.OnRead = null;
        scope.Provider.Name = "Edited while disconnected";

        Assert.True(await scheduler.ProcessNextAsync(default));
        var pending = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(mapping.Id, pending.Id);
        Assert.Equal("paused", pending.State);
        Assert.Equal("platform", pending.InitialMode);
        Assert.Equal("initialization_pending", pending.LastSyncStatus);
        Assert.Equal(readsAtFailure, scope.Provider.Reads);
        Assert.False(await scheduler.ProcessNextAsync(default));

        var stale = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.RetryPendingInitializationAsync(
            scope.UserId, scope.Playlist.Id, mapping.Id, preview.PreviewToken, default));
        Assert.Equal("stale_preview", stale.Code);
        var fresh = await scope.Lifecycle.PreviewPendingInitializationAsync(scope.UserId, scope.Playlist.Id, mapping.Id, default);
        var resumed = await scope.Lifecycle.RetryPendingInitializationAsync(
            scope.UserId, scope.Playlist.Id, mapping.Id, fresh.PreviewToken, default);
        Assert.Equal("active", Assert.Single(resumed.Links).State);
    }

    [Fact]
    public async Task AttachQuotaLimit_PreservesChoicesAndRequiresReviewAfterCooldown()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "spotify", "remote-playlist", default);
        scope.Provider.ReadFailureNumber = 3;
        scope.Provider.ReadFailureAtNumber = new PlatformApiException("spotify_quota_exceeded", "Quota reached", 429,
            TimeSpan.FromHours(3));

        await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.AttachAsync(
            scope.UserId, scope.Playlist.Id, "spotify", "remote-playlist",
            "import_only", "platform", preview.PreviewToken, default));

        var mapping = await scope.Db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("paused", mapping.State);
        Assert.Equal("import_only", mapping.SyncMode);
        Assert.Equal("platform", mapping.InitialMode);
        Assert.Equal("quota_limited", mapping.LastSyncStatus);
        Assert.Null(mapping.LastError);
        Assert.True(mapping.NextAttemptAt > DateTimeOffset.UtcNow.AddHours(2));

        mapping.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await scope.Db.SaveChangesAsync();
        using var services = new ServiceCollection()
            .AddSingleton(scope.Db)
            .AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), TimeProvider.System,
            NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));

        Assert.Equal("paused", mapping.State);
        Assert.Equal("import_only", mapping.SyncMode);
        Assert.Equal("platform", mapping.InitialMode);
        Assert.Equal("initialization_pending", mapping.LastSyncStatus);
        Assert.Null(mapping.NextAttemptAt);
        Assert.Equal(3, scope.Provider.Reads);
    }

    [Fact]
    public async Task Scheduler_DoesNotResumePausedLinksWithoutPendingInitialization()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.State = "paused";
        mapping.LastSyncStatus = "quota_limited";
        mapping.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await scope.Db.SaveChangesAsync();
        using var services = new ServiceCollection()
            .AddSingleton(scope.Db)
            .AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), TimeProvider.System,
            NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal("paused", mapping.State);
        Assert.Equal(0, scope.Provider.Reads);
    }

    [Fact]
    public async Task Scheduler_RecoversLegacyPausedErrorAsPendingReview()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.State = "paused";
        mapping.InitialMode = "cantaro";
        mapping.LastSyncStatus = "error";
        await scope.Db.SaveChangesAsync();
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal("initialization_pending", mapping.LastSyncStatus);
        Assert.Equal("paused", mapping.State);
        Assert.Equal(0, scope.Provider.Reads);
    }

    [Theory]
    [InlineData("creation_failed", "pending:rejected", true)]
    [InlineData("creation_failed", "existing-remote", false)]
    [InlineData("creation_uncertain", "pending:uncertain", false)]
    [InlineData("creating", "pending:interrupted", false)]
    public async Task Scheduler_RetriesOnlyDefiniteFailedCreation(string state, string remoteId, bool shouldRetry)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var marker = scope.AddMapping();
        marker.State = state;
        marker.ServicePlaylistId = remoteId;
        marker.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        scope.Playlist.SyncEnabled = true;
        await scope.Db.SaveChangesAsync();
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), TimeProvider.System, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.Equal(shouldRetry, await scheduler.ProcessNextAsync(default));
        var link = await scope.Db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(shouldRetry ? "created-playlist" : remoteId, link.ServicePlaylistId);
        Assert.Equal(shouldRetry ? 1 : 0, scope.Writer.Creates);
        if (shouldRetry) Assert.Equal("pending", link.LastSyncStatus);
    }

    [Fact]
    public async Task Scheduler_RetriesEachFailedCopyAtItsOwnBackoff()
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(start);
        await using var scope = await Scope.CreateAsync("youtube", clock);
        scope.Playlist.SyncEnabled = true;
        scope.Playlist.NextSyncAt = start;
        var firstLink = scope.AddMapping();
        firstLink.SyncMode = "import_only";
        scope.Provider.ReadFailure = new PlatformApiException("provider_unavailable", "Try again.", 503);
        var secondAccount = new ConnectedServiceAccount
        {
            Id = 302, UserId = scope.UserId, Service = "spotify", ExternalAccountId = "second-account",
            ConnectionState = "connected"
        };
        scope.Db.Add(secondAccount);
        var secondProvider = new FakePlatform(scope.Db, secondAccount)
        {
            ReadFailure = new PlatformApiException("rate_limited", "Try later.", 429, TimeSpan.FromMinutes(5))
        };
        scope.Db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, UserId = scope.UserId,
            ConnectedServiceAccountId = secondAccount.Id, ExternalAccountId = secondAccount.ExternalAccountId,
            Service = secondAccount.Service, ServicePlaylistId = "second-remote", SyncMode = "import_only"
        });
        await scope.Db.SaveChangesAsync();
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scope.Provider, secondProvider], [], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(coordinator).BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), clock, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));
        var attempts = await scope.Db.ServicePlaylistMappings.AsNoTracking()
            .ToDictionaryAsync(link => link.Service, link => link.NextAttemptAt);
        Assert.Equal(start.AddMinutes(2), attempts["youtube"]);
        Assert.Equal(start.AddMinutes(5), attempts["spotify"]);

        scope.Provider.ReadFailure = null;
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(2, scope.Provider.Reads);
        Assert.Equal(1, secondProvider.Reads);
        Assert.Equal("success", (await scope.Db.ServicePlaylistMappings.AsNoTracking()
            .SingleAsync(link => link.Id == firstLink.Id)).LastSyncStatus);

        secondProvider.ReadFailure = null;
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(2, secondProvider.Reads);
        Assert.All(await scope.Db.ServicePlaylistMappings.ToListAsync(),
            link => Assert.Equal("success", link.LastSyncStatus));
    }

    [Fact]
    public async Task Scheduler_DefersThrownFullFailureFromTheFailureTime()
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(start);
        await using var scope = await Scope.CreateAsync("youtube", clock);
        scope.Playlist.SyncEnabled = true;
        scope.Playlist.NextSyncAt = start;
        await scope.Db.SaveChangesAsync();
        var writers = new[] { scope.Writer }.Select<FakeWriter, IPlaylistWriter>(_ =>
        {
            clock.Advance(TimeSpan.FromMinutes(20));
            throw new PlatformApiException("provider_unavailable", "Try later.", 503, TimeSpan.FromMinutes(12));
        });
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scope.Provider], writers, clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        using var services = new ServiceCollection().AddSingleton(scope.Db).AddSingleton(coordinator).BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), clock, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));
        var saved = await scope.Db.Playlists.AsNoTracking().SingleAsync();
        Assert.Equal(start.AddMinutes(32), saved.NextSyncAt);
    }

    [Fact]
    public async Task Scheduler_RateLimitRetryStartsAtFailureTime()
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(start);
        await using var scope = await Scope.CreateAsync("youtube", clock);
        var mapping = scope.AddMapping();
        mapping.NextAttemptAt = start.AddMinutes(-1);
        mapping.AttemptCount = 4;
        scope.Provider.OnRead = () => clock.Advance(TimeSpan.FromMinutes(20));
        scope.Provider.ReadFailure = new PlatformApiException("rate_limited", "Try later.", 429,
            TimeSpan.FromMinutes(12));
        await scope.Db.SaveChangesAsync();
        using var services = new ServiceCollection()
            .AddSingleton(scope.Db)
            .AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), clock, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));

        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("rate_limited", saved.LastSyncStatus);
        Assert.Null(saved.LastError);
        Assert.Equal(4, saved.AttemptCount);
        Assert.Equal(start.AddMinutes(32), saved.NextAttemptAt);
    }

    [Fact]
    public async Task Scheduler_TransientRetryStartsAtFailureTime()
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(start);
        await using var scope = await Scope.CreateAsync("youtube", clock);
        var mapping = scope.AddMapping();
        mapping.NextAttemptAt = start.AddMinutes(-1);
        scope.Provider.OnRead = () => clock.Advance(TimeSpan.FromMinutes(20));
        scope.Provider.ReadFailure = new PlatformApiException("provider_unavailable", "Try again.", 503);
        await scope.Db.SaveChangesAsync();
        using var services = new ServiceCollection()
            .AddSingleton(scope.Db)
            .AddSingleton(scope.Coordinator)
            .BuildServiceProvider();
        var scheduler = new PlaylistSyncScheduler(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(), clock, NullLogger<PlaylistSyncScheduler>.Instance);

        Assert.True(await scheduler.ProcessNextAsync(default));

        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("error", saved.LastSyncStatus);
        Assert.Equal(1, saved.AttemptCount);
        Assert.Equal(start.AddMinutes(22), saved.NextAttemptAt);
    }

    [Fact]
    public async Task Create_WithSameNameReviewExplicitlyCreatesAnotherCopy()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.Provider.Playlists = [new PlatformPlaylistDto
        {
            Id = "remote-playlist", Title = scope.Playlist.Name
        }];
        var preview = await scope.Lifecycle.PreviewCreateAsync(scope.UserId,
            scope.Playlist.Id, "youtube", default);
        Assert.Single(preview.Candidates);

        var status = await scope.Lifecycle.CreateLinkAsync(scope.UserId,
            scope.Playlist.Id, "youtube", preview.PreviewToken, default);

        Assert.Equal("active", Assert.Single(status.Links).State);
        Assert.Equal(1, scope.Writer.Creates);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task AutomaticFanout_OnlyCreatesWhenNoSameNameCopyExists(
        bool sameName, int expectedCreates)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.Playlist.SyncEnabled = true;
        scope.Provider.Playlists = [new PlatformPlaylistDto
        {
            Id = "another-playlist", Title = sameName ? scope.Playlist.Name : "Different name"
        }];
        await scope.Db.SaveChangesAsync();
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scope.Provider], [scope.Writer],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, null, default);

        Assert.Equal(expectedCreates, scope.Writer.Creates);
        Assert.Equal(expectedCreates, await scope.Db.ServicePlaylistMappings.CountAsync());
    }

    [Fact]
    public async Task Status_PersistsTrackVerificationThroughBackoffAndClearsItAfterRecovery()
    {
        var start = DateTimeOffset.UtcNow;
        var clock = new ManualTimeProvider(start);
        await using var scope = await Scope.CreateAsync("youtube", clock);
        var mapping = scope.AddMapping();
        mapping.NextAttemptAt = start;
        scope.Provider.ReadFailure = new PlatformApiException("remote_changed", "Internal verification details", 409)
        {
            DiagnosticReason = "binding.ambiguous"
        };
        await scope.Db.SaveChangesAsync();

        await scope.Coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id,
            mapping.Id, automaticEnabled: false, default);

        var failed = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);
        Assert.Equal("error", status.LastSyncStatus);
        Assert.Equal("track_verification", failed.LastSyncIssueCode);
        Assert.Equal(failed.LastSyncIssueCode, status.IssueCode);
        Assert.Equal("Cantaro couldn't verify which songs match this playlist.", status.LastError);
        Assert.Equal(1, failed.AttemptCount);
        Assert.Equal(start.AddMinutes(2), status.NextAttemptAt);
        Assert.Equal(failed.NextAttemptAt, status.NextAttemptAt);

        scope.Provider.ReadFailure = null;
        var blocked = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.RunAsync(
            scope.UserId, scope.Playlist.Id, "youtube", default));
        Assert.Equal("playlist_sync_backoff", blocked.Code);
        Assert.Equal(TimeSpan.FromMinutes(2), blocked.RetryAfter);
        Assert.Equal(1, scope.Provider.Reads);

        clock.Advance(TimeSpan.FromMinutes(2));
        await scope.Coordinator.RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id,
            mapping.Id, automaticEnabled: false, default);

        var recovered = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);
        Assert.Equal("success", status.LastSyncStatus);
        Assert.Null(status.IssueCode);
        Assert.Null(status.LastError);
        Assert.Null(status.NextAttemptAt);
        Assert.Null(recovered.LastSyncIssueCode);
        Assert.Equal(0, recovered.AttemptCount);
    }

    [Theory]
    [InlineData("remote_changed", "playlist_changed", "The playlist changed during sync.")]
    [InlineData("interrupted_playlist_write", "write_uncertain",
        "Cantaro paused updates to avoid sending the same change twice. Check the linked playlist, then retry sync to verify it.")]
    [InlineData("spotify_api_error", "sync_failed", "Cantaro couldn't sync this playlist.")]
    [InlineData("youtube_manual_sort_required", "sync_failed",
        "Set the YouTube playlist order to Manual, then retry synchronization.")]
    public async Task Status_ReplacesPreviousIssueWithCurrentFailure(string failureCode, string issueCode, string message)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.LastSyncStatus = "error";
        mapping.LastSyncIssueCode = "track_verification";
        scope.Provider.ReadFailure = new PlatformApiException(failureCode, "Raw provider details", 409);
        await scope.Db.SaveChangesAsync();

        await scope.Coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

        var persisted = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);
        Assert.Equal("error", status.LastSyncStatus);
        Assert.Equal(issueCode, persisted.LastSyncIssueCode);
        Assert.Equal(issueCode, status.IssueCode);
        Assert.Equal(message, status.LastError);
    }

    [Theory]
    [InlineData("The playlist binding changed during its read. Cantaro will refresh before syncing.",
        "track_verification", "Cantaro couldn't verify which songs match this playlist.")]
    [InlineData("The playlist binding changed during its read. Cantaro will refresh before syncing. Internal details.",
        "sync_failed", "Cantaro couldn't sync this playlist.")]
    [InlineData("Cantaro could not verify an interrupted write. Review the platform playlist, then unlink and reattach it to resume sync.",
        "write_uncertain", "Cantaro paused updates to avoid sending the same change twice. Check the linked playlist, then retry sync to verify it.")]
    public async Task Status_ClassifiesLegacyErrorsWithoutChangingRetry(string lastError, string issueCode, string message)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.LastSyncStatus = "error";
        mapping.LastError = lastError;
        mapping.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(4);
        await scope.Db.SaveChangesAsync();

        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.Equal("error", status.LastSyncStatus);
        Assert.Equal(issueCode, status.IssueCode);
        Assert.Equal(message, status.LastError);
        Assert.Equal(mapping.NextAttemptAt, status.NextAttemptAt);
        Assert.Null((await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).LastSyncIssueCode);
    }

    [Theory]
    [InlineData("active", "running", "pending")]
    [InlineData("active", "partial", "partial")]
    [InlineData("active", "order_conflict", "order_conflict")]
    [InlineData("active", "rate_limited", "rate_limited")]
    [InlineData("active", "reconnect_required", "reconnect_required")]
    [InlineData("missing", "error", "error")]
    public async Task Status_OmitsIssueOutsideActiveError(string state, string lastStatus, string displayedStatus)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.State = state;
        mapping.LastSyncStatus = lastStatus;
        mapping.LastSyncIssueCode = "track_verification";
        mapping.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(4);
        await scope.Db.SaveChangesAsync();

        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.Equal(displayedStatus, status.LastSyncStatus);
        Assert.Equal(mapping.NextAttemptAt, status.NextAttemptAt);
        Assert.Null(status.IssueCode);
    }

    [Fact]
    public async Task Status_CountsSongsSeparatelyFromNonMusicSlots()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.AddMapping();
        foreach (var status in new[] { TrackMatchingStatuses.Pending, TrackMatchingStatuses.NotMusic })
        {
            scope.Db.PlaylistEntries.Add(new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = scope.UserId, PlaylistId = scope.Playlist.Id,
                Position = scope.Db.PlaylistEntries.Local.Count,
                TrackObservation = new TrackObservation
                {
                    Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube", ExternalId = status,
                    InputKind = ObservationInputKind.Private, MatchStatus = status
                }
            });
        }
        await scope.Db.SaveChangesAsync();
        var result = await scope.Lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default);
        Assert.Equal(1, result.SongCount);
        Assert.Equal(2, Assert.Single(result.Links).TotalCount);
    }

    [Theory]
    [InlineData("pending", null, PlaylistSyncIssue.SyncInterrupted)]
    [InlineData("running", null, PlaylistSyncIssue.SyncInterrupted)]
    [InlineData("running", "pending-intent", PlaylistSyncIssue.WriteUncertain)]
    public async Task Status_InterruptedRequestCanBeRetriedWithoutDiscardingTheWrite(
        string previous, string? pendingWrite, string expected)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.LastSyncStatus = previous;
        link.PendingWriteJson = pendingWrite;
        scope.Playlist.SyncLeaseId = Guid.NewGuid();
        scope.Playlist.SyncLeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        scope.Playlist.SyncEnabled = false;
        await scope.Db.SaveChangesAsync();

        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default)).Links);
        Assert.Equal(("error", expected), (status.LastSyncStatus, status.IssueCode));
        Assert.Null(status.NextAttemptAt);
        Assert.Contains("retry sync", status.LastError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(previous, link.LastSyncStatus);

        var queued = Assert.Single((await scope.Lifecycle.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default)).Links);
        Assert.Equal("pending", queued.LastSyncStatus);
        Assert.NotNull(queued.NextAttemptAt);
        Assert.Equal(pendingWrite, link.PendingWriteJson);
    }

    [Fact]
    public async Task Status_ActiveRequestWithNoDueTimeIsStillRunning()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.LastSyncStatus = "running";
        scope.Playlist.SyncLeaseId = Guid.NewGuid();
        scope.Playlist.SyncLeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2);
        await scope.Db.SaveChangesAsync();

        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default)).Links);
        Assert.Equal("running", status.LastSyncStatus);
        Assert.Null(status.IssueCode);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Status_PausedAutomaticContinuationAcceptsManualWorkButKeepsCooldown(
        bool serverAutomatic, bool playlistAutomatic)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["MusicPlaylistSync:AutomaticEnabled"] = serverAutomatic.ToString() }).Build();
        await using var scope = await Scope.CreateAsync("youtube", configuration: config);
        var link = scope.AddMapping();
        link.LastSyncStatus = "pending";
        link.AutomaticAttempt = true;
        link.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        scope.Playlist.SyncEnabled = playlistAutomatic;
        await scope.Db.SaveChangesAsync();
        var status = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default)).Links);
        Assert.Equal(("partial", PlaylistSyncIssue.AutomaticPaused), (status.LastSyncStatus, status.IssueCode));
        Assert.Null(status.NextAttemptAt);
        Assert.NotNull(link.NextAttemptAt);
        link.LastSyncStatus = "rate_limited";
        link.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(2);
        await scope.Db.SaveChangesAsync();
        var cooldown = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default)).Links);
        Assert.Equal(link.NextAttemptAt, cooldown.NextAttemptAt);
        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default));
        Assert.Equal("playlist_sync_backoff", failure.Code);
        link.NextAttemptAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await scope.Db.SaveChangesAsync();
        var after = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default)).Links);
        Assert.Equal(("partial", PlaylistSyncIssue.AutomaticPaused), (after.LastSyncStatus, after.IssueCode));
        Assert.Null(after.NextAttemptAt);
    }

    [Fact]
    public async Task OrderChoice_RequiresAReviewedSnapshotEvenForAnExistingConflict()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.LastSyncStatus = "order_conflict";
        await scope.Db.SaveChangesAsync();
        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.ResolveOrderAsync(
            scope.UserId, scope.Playlist.Id, link.Id, "platform", default, null));
        Assert.Equal("order_preview_required", failure.Code);
        Assert.Equal("order_conflict", link.LastSyncStatus);
    }

    [Fact]
    public async Task Status_DoesNotClaimLegacySuccessBeforeFirstBaseline()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.LastSyncStatus = "success";
        mapping.LastSyncedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await scope.Db.SaveChangesAsync();

        var link = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.Equal("awaiting_first_sync", link.LastSyncStatus);
        Assert.Null(link.IssueCode);
        Assert.Null(link.LastSyncedAt);
        Assert.Equal(0, link.ResolvedCount);
    }

    [Theory]
    [InlineData("playlist-read-private")]
    [InlineData("playlist-modify-private")]
    [InlineData("")]
    public async Task Status_RequiresReconnectForFailedSpotifyCreationWhenPrivateScopesAreMissing(string scopes)
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Account.Scopes = scopes;
        var mapping = scope.AddMapping();
        mapping.State = "creation_failed";
        mapping.ServicePlaylistId = "pending:creation";
        mapping.LastError = "Reconnect Spotify and grant playlist-read-private and playlist-modify-private.";
        await scope.Db.SaveChangesAsync();

        var before = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var link = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.True(link.ReconnectRequired);
        Assert.Equal(before.LastError, link.LastError);
        Assert.Equal(before.State, (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task Status_DoesNotInferReconnectFromPersistentErrorWhenSpotifyScopesArePresent()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Account.Scopes = "playlist-read-private playlist-modify-private";
        var mapping = scope.AddMapping();
        mapping.State = "creation_failed";
        mapping.ServicePlaylistId = "pending:creation";
        mapping.LastError = "Reconnect Spotify and grant playlist-read-private and playlist-modify-private.";
        await scope.Db.SaveChangesAsync();

        var link = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.False(link.ReconnectRequired);
        Assert.NotNull(link.LastError);
    }

    [Fact]
    public async Task Status_DoesNotRequirePrivateWriteScopesForImportOnlySpotifyLink()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        scope.Account.Scopes = "playlist-read-private";
        var mapping = scope.AddMapping();
        mapping.SyncMode = "import_only";
        mapping.LastError = "A prior write failed.";
        await scope.Db.SaveChangesAsync();

        var link = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.False(link.ReconnectRequired);
    }

    [Theory]
    [InlineData("disconnected", "remote-account", "active")]
    [InlineData("connected", "another-account", "active")]
    [InlineData("connected", "remote-account", "reconnect_required")]
    public async Task Status_RequiresReconnectForUnavailableOrMismatchedAccount(
        string accountState, string accountId, string linkState)
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var mapping = scope.AddMapping();
        scope.Account.ConnectionState = accountState;
        scope.Account.ExternalAccountId = accountId;
        mapping.State = linkState;
        await scope.Db.SaveChangesAsync();

        var link = Assert.Single((await scope.Lifecycle.GetStatusAsync(scope.UserId,
            scope.Playlist.Id, default)).Links);

        Assert.True(link.ReconnectRequired);
    }

    [Fact]
    public async Task Attach_InitializesExistingProviderCopyOnCanonicalPlaylist()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);

        var status = await scope.Lifecycle.AttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", "bidirectional", "combine", preview.PreviewToken, default);

        var link = Assert.Single(status.Links);
        Assert.Equal(scope.Playlist.Id, status.PlaylistId);
        Assert.Equal("active", link.State);
        Assert.Equal("remote-playlist", link.ServicePlaylistId);
        var stored = await scope.Db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal(scope.Playlist.Id, stored.PlaylistId);
        Assert.Equal(scope.Account.ExternalAccountId, stored.ExternalAccountId);
        Assert.Null(stored.InitialMode);
        Assert.NotNull(stored.BaselineJson);
        Assert.Equal(0, scope.Writer.Creates);
        Assert.Equal(0, scope.Writer.Writes);
    }

    [Fact]
    public async Task Attach_UnavailableVideoDoesNotBlockReadableTracks()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var observation = new TrackObservation { OwnerUserId = 1,  InputKind = ObservationInputKind.Private, Id = Guid.NewGuid(), SourceType = "youtube",
            ExternalId = "readable", Title = "Song", MatchStatus = TrackMatchingStatuses.Pending  };
        scope.Db.TrackObservations.Add(observation);
        await scope.Db.SaveChangesAsync();
        scope.Provider.SnapshotOverride = new PlaylistRemoteSnapshot("remote-playlist", "Remote songs",
            [new PlaylistRemoteTrack("unavailable-video", null, null, "Unavailable item", 0, IsAvailable: false),
             new PlaylistRemoteTrack("readable", null, observation.Id, "Song", 1)],
            UnavailableItemCount: 1);

        var preview = await scope.Lifecycle.PreviewAttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist", default);
        Assert.Equal(1, preview.UnavailableItemCount);
        Assert.Equal(1, preview.Additions);
        await scope.Lifecycle.AttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", "bidirectional", "combine", preview.PreviewToken, default);

        Assert.Equal(observation.Id, (await scope.Db.PlaylistEntries.SingleAsync()).TrackObservationId);
        Assert.Equal("active", (await scope.Db.ServicePlaylistMappings.SingleAsync()).State);
        Assert.Equal(0, scope.Writer.Writes);
    }

    [Fact]
    public async Task PreviewAttach_StillRejectsPartialReadsWithoutUnavailableItems()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.Provider.SnapshotOverride = new PlaylistRemoteSnapshot("remote-playlist", "Remote songs",
            [], IsComplete: false);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.PreviewAttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist", default));

        Assert.Equal("incomplete_playlist", error.Code);
        Assert.Contains("Refresh", error.Message);
    }

    [Fact]
    public async Task Attach_ReusesOwnUnlinkedCopyAndRetainsDifferentOldTombstone()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var old = scope.AddMapping();
        old.State = "unlinked";
        old.ServicePlaylistId = "old-copy";
        var same = scope.AddMapping();
        same.State = "unlinked";
        await scope.Db.SaveChangesAsync();

        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);
        var status = await scope.Lifecycle.AttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", "bidirectional", "combine", preview.PreviewToken, default);

        Assert.Equal(same.Id, Assert.Single(status.Links).MappingId);
        Assert.Equal("active", (await scope.Db.ServicePlaylistMappings.SingleAsync(link => link.Id == same.Id)).State);
        Assert.Equal("unlinked", (await scope.Db.ServicePlaylistMappings.SingleAsync(link => link.Id == old.Id)).State);
        Assert.Equal(0, scope.Writer.Creates);
    }

    [Fact]
    public async Task Attach_AllowsPreviouslyUnlinkedCopyToBelongToAnotherCanonicalPlaylist()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var other = new Playlist
        {
            Id = Guid.NewGuid(), UserId = scope.UserId, Name = "Old collection",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        scope.Db.Playlists.Add(other);
        var obsolete = scope.AddMapping();
        obsolete.PlaylistId = other.Id;
        obsolete.State = "unlinked";
        await scope.Db.SaveChangesAsync();

        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);
        var status = await scope.Lifecycle.AttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", "bidirectional", "combine", preview.PreviewToken, default);

        Assert.Equal(scope.Playlist.Id, status.PlaylistId);
        Assert.Equal(2, await scope.Db.ServicePlaylistMappings.CountAsync());
        Assert.Equal(other.Id, obsolete.PlaylistId);
        Assert.Equal("unlinked", obsolete.State);
    }

    [Fact]
    public async Task Attach_FailedInitializationCanRetryWithFreshPreviewWithoutNewMapping()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);
        scope.Provider.FailReadNumber = 3;

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Lifecycle.AttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist",
            "bidirectional", "combine", preview.PreviewToken, default));
        var pending = Assert.Single(await scope.Db.ServicePlaylistMappings.ToListAsync());
        Assert.Equal("initialization_pending", pending.LastSyncStatus);
        Assert.Equal("paused", pending.State);

        var retry = await scope.Lifecycle.PreviewPendingInitializationAsync(scope.UserId,
            scope.Playlist.Id, pending.Id, default);
        var status = await scope.Lifecycle.RetryPendingInitializationAsync(scope.UserId,
            scope.Playlist.Id, pending.Id, retry.PreviewToken, default);

        Assert.Equal(pending.Id, Assert.Single(status.Links).MappingId);
        Assert.Equal("active", (await scope.Db.ServicePlaylistMappings.SingleAsync()).State);
        Assert.Single(await scope.Db.ServicePlaylistMappings.ToListAsync());
        Assert.Equal(0, scope.Writer.Creates);
    }

    [Fact]
    public async Task Attach_ClaimsUncertainCreationAfterPreviewButNotActiveCreationLease()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var marker = scope.AddMapping();
        marker.ServicePlaylistId = "pending:lost-response";
        marker.State = "creation_uncertain";
        await scope.Db.SaveChangesAsync();
        var preview = await scope.Lifecycle.PreviewAttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", default);

        scope.Playlist.SyncLeaseExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10);
        marker.State = "creating";
        await scope.Db.SaveChangesAsync();
        var busy = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.AttachAsync(
            scope.UserId, scope.Playlist.Id, "youtube", "remote-playlist",
            "bidirectional", "combine", preview.PreviewToken, default));
        Assert.Equal("sync_in_progress", busy.Code);

        scope.Playlist.SyncLeaseExpiresAt = null;
        marker.State = "creation_uncertain";
        await scope.Db.SaveChangesAsync();
        var status = await scope.Lifecycle.AttachAsync(scope.UserId, scope.Playlist.Id,
            "youtube", "remote-playlist", "bidirectional", "combine", preview.PreviewToken, default);
        Assert.Equal(marker.Id, Assert.Single(status.Links).MappingId);
        Assert.Equal("remote-playlist", marker.ServicePlaylistId);
        Assert.Equal("active", marker.State);
        Assert.Single(await scope.Db.ServicePlaylistMappings.ToListAsync());
        Assert.Equal(0, scope.Writer.Creates);
    }

    [Fact]
    public async Task Unlink_RejectsUnsupportedRemoteDeleteBeforeChangingMapping()
    {
        await using var scope = await Scope.CreateAsync("spotify");
        var mapping = scope.AddMapping();
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.UnlinkAsync(
            scope.UserId, scope.Playlist.Id, mapping.Id, deleteRemote: true,
            deleteCanonicalIfLast: false, default));

        Assert.Equal("remote_delete_unsupported", error.Code);
        Assert.Equal("active", (await scope.Db.ServicePlaylistMappings.SingleAsync()).State);
        Assert.Equal(0, scope.Provider.Deletes);
    }

    [Fact]
    public async Task RemoteDeletion_RejectsAccountChangedInPlaceBeforeProviderCall()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        await scope.Db.SaveChangesAsync();
        scope.Account.ExternalAccountId = "another-account";
        await scope.Db.SaveChangesAsync();

        var preview = await scope.Lifecycle.PreviewDisconnectAsync(scope.UserId, "youtube", default);
        Assert.False(Assert.Single(preview.Links).CanDeleteRemote);
        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.UnlinkAsync(
            scope.UserId, scope.Playlist.Id, mapping.Id, deleteRemote: true,
            deleteCanonicalIfLast: false, default));
        Assert.Equal("account_changed", error.Code);
        Assert.Equal("active", mapping.State);
        Assert.Equal(0, scope.Provider.Deletes);
    }

    [Theory]
    [InlineData("creation_uncertain", "connected")]
    [InlineData("paused", "reconnect_required")]
    public async Task Unlink_CannotDeleteCanonicalWhileAnotherAccountRetainsMapping(
        string otherState, string otherConnectionState)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        scope.Db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = 302, UserId = scope.UserId, Service = "spotify", ExternalAccountId = "spotify-account",
            ConnectionState = otherConnectionState
        });
        scope.Db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, UserId = scope.UserId,
            ConnectedServiceAccountId = 302, ExternalAccountId = "spotify-account",
            Service = "spotify", ServicePlaylistId = "pending:maybe-created",
            SyncMode = "bidirectional", State = otherState
        });
        await scope.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.UnlinkAsync(
            scope.UserId, scope.Playlist.Id, mapping.Id, deleteRemote: false,
            deleteCanonicalIfLast: true, default));
        Assert.Equal("other_platforms_remain", error.Code);
        Assert.True(await scope.Db.Playlists.AnyAsync(item => item.Id == scope.Playlist.Id));
        Assert.Equal("active", mapping.State);
    }

    [Fact]
    public async Task Disconnect_RequiresReviewOfEveryLinkAndPreservesCanonicalByDefault()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        await scope.Db.SaveChangesAsync();
        var preview = await scope.Lifecycle.PreviewDisconnectAsync(scope.UserId, "youtube", default);
        Assert.Equal(mapping.Id, Assert.Single(preview.Links).MappingId);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.DisconnectAsync(scope.UserId, "youtube", [], default));
        Assert.Equal("disconnect_review_stale", error.Code);
        Assert.Equal("connected", (await scope.Db.ConnectedServiceAccounts.SingleAsync()).ConnectionState);

        await scope.Lifecycle.DisconnectAsync(scope.UserId, "youtube",
            [new(mapping.Id, DeleteRemote: false, DeleteCanonicalIfLast: false)], default);
        Assert.True(await scope.Db.Playlists.AnyAsync(item => item.Id == scope.Playlist.Id));
        Assert.Equal("paused", (await scope.Db.ServicePlaylistMappings.SingleAsync()).State);
        Assert.Equal("disconnected", (await scope.Db.ConnectedServiceAccounts.SingleAsync()).ConnectionState);
        Assert.Equal(0, scope.Provider.Deletes);
    }

    [Fact]
    public async Task Rename_RejectsProviderChangeAfterPreview()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        scope.AddMapping();
        await scope.Db.SaveChangesAsync();
        var preview = await scope.Lifecycle.PreviewRenameAsync(scope.UserId, scope.Playlist.Id,
            "New title", default);
        scope.Provider.Name = "Changed after preview";

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Lifecycle.ConfirmRenameAsync(
            scope.UserId, scope.Playlist.Id, "New title", preview.PreviewToken, default));

        Assert.Equal("stale_preview", error.Code);
        Assert.Equal("Local songs", (await scope.Db.Playlists.SingleAsync()).Name);
        Assert.Null((await scope.Db.ServicePlaylistMappings.SingleAsync()).DesiredName);
    }

    [Fact]
    public async Task Rename_ConfirmsTheReviewedRemoteNameBeforeQueueingTheWrite()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.BaselineName = scope.Playlist.Name;
        scope.Provider.Name = "Edited on YouTube";
        await scope.Db.SaveChangesAsync();

        var preview = await scope.Lifecycle.PreviewRenameAsync(scope.UserId, scope.Playlist.Id, "Approved name", default);
        await scope.Lifecycle.ConfirmRenameAsync(
            scope.UserId, scope.Playlist.Id, "Approved name", preview.PreviewToken, default);

        Assert.Equal("Edited on YouTube", link.BaselineName);
        Assert.Equal("Approved name", link.DesiredName);
        await scope.Coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
        Assert.Equal("Approved name", scope.Provider.Name);
        Assert.Null(link.PendingName);
    }

    [Fact]
    public async Task SettingAndRenameMutationsRequireThePlaylistLease()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var preview = await scope.Lifecycle.PreviewRenameAsync(scope.UserId, scope.Playlist.Id, "New name", default);

        await scope.Coordinator.WithPlaylistLeaseAsync(scope.UserId, scope.Playlist.Id, async ct =>
        {
            var enable = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scope.Lifecycle.SetEnabledAsync(scope.UserId, scope.Playlist.Id, true, ct));
            var duplicates = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scope.Lifecycle.SetDuplicatesAsync(scope.UserId, scope.Playlist.Id, true, ct));
            var rename = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scope.Lifecycle.ConfirmRenameAsync(scope.UserId, scope.Playlist.Id, "New name", preview.PreviewToken, ct));
            Assert.Equal("sync_in_progress", enable.Code);
            Assert.Equal("sync_in_progress", duplicates.Code);
            Assert.Equal("sync_in_progress", rename.Code);
        }, default);

        var renamed = await scope.Lifecycle.ConfirmRenameAsync(
            scope.UserId, scope.Playlist.Id, "New name", preview.PreviewToken, default);
        Assert.Equal("New name", renamed.Name);
    }

    [Theory]
    [InlineData("paused")]
    [InlineData("missing")]
    [InlineData("creation_uncertain")]
    public async Task Rename_RejectsUnavailableRetainedCopyBeforeReadingProviders(string state)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var mapping = scope.AddMapping();
        mapping.State = state;
        mapping.PendingName = "External rename";
        await scope.Db.SaveChangesAsync();

        var rename = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.PreviewRenameAsync(scope.UserId, scope.Playlist.Id, "New title", default));
        var proposal = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.PreviewRenameProposalAsync(scope.UserId, scope.Playlist.Id,
                mapping.Id, default));

        Assert.Equal("rename_links_unavailable", rename.Code);
        Assert.Equal("rename_links_unavailable", proposal.Code);
        Assert.Equal(0, scope.Provider.Reads);
        Assert.Equal("Local songs", (await scope.Db.Playlists.SingleAsync()).Name);
    }

    [Theory]
    [InlineData("youtube", "bidirectional")]
    [InlineData("spotify", "from_cantaro")]
    [InlineData("youtube", "import_only")]
    public async Task Recheck_VerifiesSavedCopyThenQueuesNormalSyncWithoutReplacingEvidence(string service, string mode)
    {
        await using var scope = await Scope.CreateAsync(service);
        var link = scope.AddMapping();
        link.State = "missing";
        link.SyncMode = mode;
        link.LastSyncStatus = "error";
        link.LastError = "Unavailable";
        link.AutomaticAttempt = true;
        link.AttemptCount = 5;
        link.BaselineJson = new PlaylistSyncBaseline([], "prior") { OrderConflict = true }.Serialize();
        link.PendingWriteJson = new PlaylistSyncBaseline([], "pending").Serialize();
        link.MatchingProgressJson = "{}";
        var evidence = (link.BaselineJson, link.PendingWriteJson, link.MatchingProgressJson);
        await scope.Db.SaveChangesAsync();

        var result = Assert.Single((await scope.Lifecycle.RecheckAsync(scope.UserId, scope.Playlist.Id, link.Id, default)).Links);

        Assert.Equal(link.Id, result.MappingId);
        Assert.Equal("remote-playlist", result.ServicePlaylistId);
        Assert.Equal("active", result.State);
        Assert.Equal("pending", result.LastSyncStatus);
        Assert.Null(result.LastError);
        Assert.NotNull(result.NextAttemptAt);
        var saved = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.False(saved.AutomaticAttempt);
        Assert.Equal(0, saved.AttemptCount);
        Assert.Equal(evidence, (saved.BaselineJson, saved.PendingWriteJson, saved.MatchingProgressJson));
        if (mode == "import_only")
        {
            Assert.Equal(1, scope.Provider.Reads);
            Assert.Empty(scope.Writer.Checks);
        }
        else
        {
            var check = Assert.Single(scope.Writer.Checks);
            Assert.Equal(new PlatformAccountContext(scope.UserId, scope.Account.Id, link.ExternalAccountId), check.Account);
            Assert.Equal("remote-playlist", check.Id);
        }
        Assert.Equal(0, scope.Writer.Creates);
        Assert.Equal(0, scope.Writer.Writes);
    }

    [Theory]
    [InlineData("unlinked")]
    [InlineData("paused")]
    [InlineData("creation_uncertain")]
    [InlineData("active")]
    [InlineData("missing", true)]
    public async Task Recheck_RejectsWrongStateOrReplacedAccountBeforeContactingProvider(string state, bool replaced = false)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.State = state;
        if (replaced) scope.Account.ExternalAccountId = "other-channel";
        await scope.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.RecheckAsync(scope.UserId, scope.Playlist.Id, link.Id, default));
        Assert.Empty(scope.Writer.Checks);
        Assert.Equal(0, scope.Provider.Reads);
        Assert.Equal(state, (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).State);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(429)]
    public async Task Recheck_LeavesInaccessiblePlaylistsAloneAndHonorsProviderBackoff(int status)
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.State = "missing";
        scope.Writer.OnValidate = () => throw new PlatformApiException("provider_failure", "raw provider error", status,
            status == 429 ? TimeSpan.FromMinutes(3) : null);
        await scope.Db.SaveChangesAsync();
        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.RecheckAsync(scope.UserId, scope.Playlist.Id, link.Id, default));
        if (status == 429)
        {
            var cooldown = await Assert.ThrowsAsync<PlatformApiException>(() =>
                scope.Lifecycle.RecheckAsync(scope.UserId, scope.Playlist.Id, link.Id, default));
            Assert.Equal("playlist_sync_backoff", cooldown.Code);
            Assert.True(cooldown.RetryAfter > TimeSpan.FromMinutes(2));
        }
        else
        {
            Assert.Equal("playlist_unavailable", error.Code);
            Assert.Null(link.NextAttemptAt);
        }
        Assert.Single(scope.Writer.Checks);
        Assert.Equal(0, scope.Writer.Creates);
        Assert.Equal(0, scope.Writer.Writes);
        Assert.Equal("missing", (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task Recheck_RejectsAccountChangeDuringValidation()
    {
        await using var scope = await Scope.CreateAsync("youtube");
        var link = scope.AddMapping();
        link.State = "missing";
        await scope.Db.SaveChangesAsync();
        scope.Writer.OnValidate = () =>
        {
            scope.Account.TokenVersion++;
            scope.Db.SaveChanges();
        };
        var ex = await Assert.ThrowsAsync<PlatformApiException>(() =>
            scope.Lifecycle.RecheckAsync(scope.UserId, scope.Playlist.Id, link.Id, default));
        Assert.Equal("youtube_account_changed", ex.Code);
        Assert.Equal("missing", (await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync()).State);
    }

    private sealed class Scope : IAsyncDisposable
    {
        private Scope(ApplicationDbContext db, Playlist playlist, ConnectedServiceAccount account,
            FakePlatform platform, FakeWriter writer, PlaylistLinkLifecycleService lifecycle)
        {
            Db = db;
            Playlist = playlist;
            Account = account;
            Provider = platform;
            Writer = writer;
            Lifecycle = lifecycle;
        }

        public int UserId => 700;
        public ApplicationDbContext Db { get; }
        public Playlist Playlist { get; }
        public ConnectedServiceAccount Account { get; }
        public FakePlatform Provider { get; }
        public FakeWriter Writer { get; }
        public PlaylistLinkLifecycleService Lifecycle { get; }
        public PlaylistSyncCoordinator Coordinator { get; private set; } = null!;

        public static async Task<Scope> CreateAsync(string service, TimeProvider? clock = null,
            IConfiguration? configuration = null)
        {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var playlist = new Playlist
            {
                Id = Guid.NewGuid(), UserId = 700, Name = "Local songs",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            };
            var account = new ConnectedServiceAccount
            {
                Id = 301, UserId = 700, Service = service, ExternalAccountId = "remote-account",
                ConnectionState = "connected"
            };
            db.Playlists.Add(playlist);
            db.ConnectedServiceAccounts.Add(account);
            await db.SaveChangesAsync();
            var platform = new FakePlatform(db, account);
            var writer = new FakeWriter(service);
            var registry = new PlatformRegistry([platform]);
            var coordinator = new PlaylistSyncCoordinator(db, [platform], [writer], clock ?? TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance);
            var lifecycle = new PlaylistLinkLifecycleService(db, registry, [platform], coordinator,
                new EphemeralDataProtectionProvider(), configuration ?? new ConfigurationBuilder().Build());
            return new Scope(db, playlist, account, platform, writer, lifecycle)
            {
                Coordinator = coordinator
            };
        }

        public ServicePlaylistMapping AddMapping()
        {
            var mapping = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = Playlist.Id, UserId = UserId,
                ConnectedServiceAccountId = Account.Id, ExternalAccountId = Account.ExternalAccountId,
                Service = Account.Service, ServicePlaylistId = "remote-playlist",
                State = "active", SyncMode = "bidirectional"
            };
            Db.ServicePlaylistMappings.Add(mapping);
            return mapping;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class FakePlatform(ApplicationDbContext db, ConnectedServiceAccount account)
        : IPlatformService, IPlaylistSyncProvider
    {
        public string PlatformId => account.Service;
        public string Name { get; set; } = "Remote songs";
        public IReadOnlyList<PlatformPlaylistDto> Playlists { get; set; } = [];
        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
            PlatformAccountContext context, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<PlaylistRemoteCatalogItem>>(
                Playlists.Select(item => new PlaylistRemoteCatalogItem(item.Id, item.Title)).ToList());
        public PlaylistRemoteSnapshot? SnapshotOverride { get; set; }
        public string? ResolvedId { get; set; }
        public int? FailReadNumber { get; set; }
        public int? ReadFailureNumber { get; set; }
        public Exception? ReadFailureAtNumber { get; set; }
        public Exception? ReadFailure { get; set; }
        public Action? OnRead { get; set; }
        private int _readCount;
        public int Reads => _readCount;
        public int Deletes { get; private set; }
        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext context, string playlistId, CancellationToken ct)
        {
            OnRead?.Invoke();
            var readNumber = ++_readCount;
            if (ReadFailure is { } failure) throw failure;
            if (readNumber == FailReadNumber) throw new InvalidOperationException("Provider read failed.");
            if (readNumber == ReadFailureNumber && ReadFailureAtNumber is { } numberedFailure)
                throw numberedFailure;
            return Task.FromResult(SnapshotOverride is null
                ? new PlaylistRemoteSnapshot(playlistId, Name, [])
                : SnapshotOverride with { Id = playlistId, Name = Name });
        }
        public Task<string?> ResolveAsync(PlatformAccountContext context, PlaylistEntry entry, CancellationToken ct)
            => Task.FromResult(ResolvedId);
        public Task RenameAsync(PlatformAccountContext context, string playlistId, string name, CancellationToken ct)
        {
            Name = name;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(PlatformAccountContext context, string playlistId, CancellationToken ct)
        {
            Deletes++;
            return Task.CompletedTask;
        }
        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId)
            => Task.FromResult<ConnectedServiceAccount?>(account);
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string code, string redirectUri)
            => throw new NotSupportedException();
        public async Task DisconnectAsync(int userId)
        {
            account.ConnectionState = "disconnected";
            foreach (var mapping in await db.ServicePlaylistMappings.Where(item => item.ConnectedServiceAccountId == account.Id).ToListAsync())
                if (mapping.State == "active") mapping.State = "paused";
            await db.SaveChangesAsync();
        }
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId)
            => Task.FromResult(Playlists);
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string playlistId)
            => throw new NotSupportedException();
        public Task<Guid> SyncPlaylistAsync(PlatformAccountContext context, string playlistId, CancellationToken ct)
            => throw new NotSupportedException();
        public bool TryValidatePlaylistId(string playlistId, out string? error)
        {
            error = string.IsNullOrWhiteSpace(playlistId) ? "Playlist ID required." : null;
            return error is null;
        }
    }

    private sealed class FakeWriter(string platformId) : IPlaylistWriter
    {
        public string PlatformId => platformId;
        public List<(PlatformAccountContext Account, string Id)> Checks { get; } = [];
        public Action? OnValidate { get; set; }
        public int Creates { get; private set; }
        public int Writes { get; private set; }
        public IReadOnlyList<string> LastWrittenIds { get; private set; } = [];
        public Action<IReadOnlyList<string>>? OnReconcile { get; set; }
        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct) => Task.CompletedTask;
        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct)
        {
            Creates++;
            return Task.FromResult("created-playlist");
        }
        public Task ValidateDestinationAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            Checks.Add((account, playlistId));
            OnValidate?.Invoke();
            return Task.CompletedTask;
        }
        public Task ReconcileAsync(PlatformAccountContext account, string playlistId, IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected, CancellationToken ct)
        {
            Writes++;
            LastWrittenIds = trackIds.ToArray();
            OnReconcile?.Invoke(trackIds);
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
        public void Advance(TimeSpan duration) => Now = Now.Add(duration);
    }
}
