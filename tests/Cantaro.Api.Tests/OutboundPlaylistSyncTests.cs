using System.Text.Json;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class OutboundPlaylistSyncTests
{
    private static readonly PlatformAccountContext Account = new(42, 99, "original-account");

    [Theory]
    [InlineData(null, 0, "review")]
    [InlineData(PlaylistSyncIssue.UnavailableItems, 0, "unavailable on Spotify")]
    [InlineData(PlaylistSyncIssue.VerificationPending, 2, "verify some Spotify songs")]
    [InlineData(PlaylistSyncIssue.RecordingConflict, 0, "possible song matches")]
    [InlineData(PlaylistSyncIssue.DuplicateMatch, 1, "possible song matches")]
    [InlineData(PlaylistSyncIssue.LinkedRecordingConflict, 0, "possible song matches")]
    [InlineData(PlaylistSyncIssue.RepeatedItems, 0, "Allow duplicate tracks")]
    [InlineData(PlaylistSyncIssue.LinkedReadIncomplete, 0, "Sync all")]
    [InlineData(PlaylistSyncIssue.LinkedWriteUncertain, 0, "Sync all")]
    public void JobResult_ExplainsProtectedChangesWithoutInventingUnmatchedSongs(string? issue, int count, string action)
    {
        var link = new ServicePlaylistMapping
        {
            Service = "spotify", ServicePlaylistId = "linked", SyncMode = "bidirectional", LastSyncStatus = "partial",
            LastSyncIssueCode = issue, UnresolvedCount = count
        };
        var error = Assert.Throws<PlatformApiException>(() => OutboundPlaylistSyncService.RequireSyncSuccess(link));
        Assert.Equal("playlist_review_required", error.Code);
        Assert.Contains(action, error.Message);
        Assert.DoesNotContain("unmatched", error.Message);
        Assert.False(MusicSyncFailureClassifier.Classify(error).Retryable);
    }

    [Theory]
    [InlineData("missing", "The linked playlist is missing or inaccessible.", "Check and sync")]
    [InlineData("active", "The playlist binding changed during its read. Cantaro will refresh before syncing.", "verify which songs")]
    public void JobResult_UsesLinkGuidanceForLegacyFailures(string state, string legacy, string guidance)
    {
        var link = new ServicePlaylistMapping
        {
            Service = "youtube", ServicePlaylistId = "linked", SyncMode = "bidirectional",
            State = state, LastSyncStatus = "error", LastError = legacy
        };
        var error = Assert.Throws<PlatformApiException>(() => OutboundPlaylistSyncService.RequireSyncSuccess(link));
        Assert.Contains(guidance, error.Message);
        Assert.DoesNotContain(legacy, error.Message);
        Assert.Equal(legacy, link.LastError);
    }

    [Fact]
    public async Task Sync_UsesCanonicalDestinationIdsInPlaylistOrderAndPersistsMapping()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        AddTrack(db, playlist, 1, "second", "youtube");
        AddTrack(db, playlist, 0, "first", "youtube");
        await db.SaveChangesAsync();
        var (service, provider, writer) = await CreateCoordinatorServiceAsync(db);

        var id = await service.SyncAsync(Account, "youtube", playlist.Id, null, default);

        Assert.Equal(playlist.Id, id);
        Assert.Equal(["first", "second"], Assert.Single(writer.Writes));
        var mapping = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("bidirectional", mapping.SyncMode);
        Assert.Equal("success", mapping.LastSyncStatus);
        Assert.Equal(99, mapping.ConnectedServiceAccountId);
        Assert.Equal("created-destination", mapping.ServicePlaylistId);
        Assert.Equal(1, writer.Creations);
        Assert.Equal(["first", "second"], provider.RemoteIds);
        Assert.NotNull(mapping.LastSyncedAt);
    }

    [Theory]
    [InlineData(43, 99)]
    [InlineData(42, 100)]
    public async Task Sync_RejectsOtherUsersAndReplacementAccounts(int userId, int accountId)
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        await Assert.ThrowsAsync<PlatformApiException>(() => service
            .SyncAsync(new(userId, accountId, "original-account"), "youtube", playlist.Id, null, default));

        Assert.Equal(0, writer.Validations);
        Assert.Equal(0, writer.Creations);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task Sync_SameAccountReconnectPreservesTypedOutcome()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        (await db.ConnectedServiceAccounts.SingleAsync()).ConnectionState = "reconnect_required";
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        await Assert.ThrowsAsync<PlatformReconnectRequiredException>(() => service.SyncAsync(
            Account, "youtube", playlist.Id, null, default));
        var changed = await Assert.ThrowsAsync<PlatformApiException>(() => service.SyncAsync(
            new(42, 99, "previous-account"), "youtube", playlist.Id, null, default));
        Assert.Equal("account_changed", changed.Code);
        Assert.Empty(writer.Writes);
        Assert.Equal(0, writer.Validations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sync_RejectsUnlinkedOrImportOnlyMappings(bool otherPlaylist)
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(),
            PlaylistId = otherPlaylist ? Guid.NewGuid() : playlist.Id,
            UserId = 42,
            ConnectedServiceAccountId = 99,
            ExternalAccountId = "original-account",
            Service = "youtube",
            ServicePlaylistId = otherPlaylist ? "destination" : "another-destination",
            SyncMode = "import_only",
            State = "active"
        });
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => service
            .SyncAsync(Account, "youtube", playlist.Id, "destination", default));

        Assert.Equal(otherPlaylist ? "unlinked_destination" : "import_only_source", error.Code);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task Sync_RecordsProviderCooldownAndBlocksRetryUntilDeadline()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        AddTrack(db, playlist, 0, "first", "youtube");
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);
        writer.Failure = new PlatformApiException("rate_limited", "Try later", 429, TimeSpan.FromMinutes(10));

        await Assert.ThrowsAsync<PlatformApiException>(() => service.SyncAsync(Account, "youtube", playlist.Id, null, default));
        var mapping = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("rate_limited", mapping.LastSyncStatus);
        Assert.Null(mapping.LastError);
        Assert.True(mapping.NextAttemptAt > DateTimeOffset.UtcNow.AddMinutes(9));

        var validationsBeforeRetry = writer.Validations;
        var cooldown = await Assert.ThrowsAsync<PlatformApiException>(() => service.SyncAsync(Account, "youtube", playlist.Id, null, default));
        Assert.Equal("youtube_rate_limited", cooldown.Code);
        Assert.Equal(validationsBeforeRetry, writer.Validations);
        Assert.Single(writer.Writes);

        mapping.NextAttemptAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        writer.Failure = null;
        await service.SyncAsync(Account, "youtube", playlist.Id, null, default);

        var synced = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("success", synced.LastSyncStatus);
        Assert.Equal(1, writer.Creations);
        Assert.Null(synced.NextAttemptAt);
        Assert.Equal(["first"], writer.Writes.Last());
    }

    [Fact]
    public async Task Sync_ExistingOutboundMappingReusesItsDestination()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        AddTrack(db, playlist, 0, "first", "youtube");
        db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(),
            PlaylistId = playlist.Id,
            UserId = 42,
            ConnectedServiceAccountId = 99,
            ExternalAccountId = "original-account",
            Service = "youtube",
            ServicePlaylistId = "linked",
            SyncMode = "from_cantaro",
            State = "active",
            BaselineJson = new PlaylistSyncBaseline([]).Serialize()
        });
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        await service.SyncAsync(Account, "youtube", playlist.Id, null, default);

        Assert.Equal(0, writer.Creations);
        Assert.Equal("linked", Assert.Single(writer.WriteDestinations));

        db.PlaylistEntries.RemoveRange(await db.PlaylistEntries.Where(entry => entry.PlaylistId == playlist.Id).ToListAsync());
        await db.SaveChangesAsync();
        await service.SyncAsync(Account, "youtube", playlist.Id, null, default);

        Assert.Equal(0, writer.Creations);
        Assert.Equal(new[] { "linked", "linked" }, writer.WriteDestinations);
        Assert.Empty(writer.Writes.Last());
    }

    [Fact]
    public async Task Sync_ImportedSourceCannotBeOverwrittenEvenWithoutMapping()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        playlist.ImportedFromService = "youtube";
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            service.SyncAsync(Account, "youtube", playlist.Id, null, default));

        Assert.Equal("import_only_source", error.Code);
        Assert.Equal(0, writer.Creations);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task Processor_ReportsCreatedDestinationAfterSuccessfulExport()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        var job = new MusicSyncJob
        {
            Id = Guid.NewGuid(), UserId = 42, ConnectedServiceAccountId = 99, Service = "youtube",
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = 0,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist(string.Empty, playlist.Name, 0, playlist.Id, "original-account")
            })
        };
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();
        var provider = new CoordinatorPlatform();
        var writer = new RecordingWriter { OnReconcile = ids => provider.RemoteIds = ids.ToList() };
        var processor = CreateProcessor(db, provider, writer);

        Assert.True(await processor.ProcessNextAsync(default));

        var response = SyncJobsController.ToResponse(await db.MusicSyncJobs.SingleAsync());
        Assert.Equal("completed", response.Status);
        Assert.Equal("created-destination", Assert.Single(response.Results).ServicePlaylistId);
        Assert.Equal(1, writer.Creations);
    }

    [Fact]
    public async Task Processor_ExportsWithoutImportingAndReturnsDirectionAndSourceForRetry()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        AddTrack(db, playlist, 0, "no-youtube-match", "spotify");
        var job = new MusicSyncJob
        {
            Id = Guid.NewGuid(), UserId = 42, ConnectedServiceAccountId = 99, Service = "youtube",
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = 1,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist("destination", playlist.Name, 1, playlist.Id, "original-account")
            })
        };
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();
        var provider = new CoordinatorPlatform();
        var writer = new RecordingWriter();
        var processor = CreateProcessor(db, provider, writer);

        Assert.True(await processor.ProcessNextAsync(default));
        var response = SyncJobsController.ToResponse(await db.MusicSyncJobs.SingleAsync());
        Assert.Equal("export", response.Direction);
        Assert.Equal(playlist.Id.ToString(), response.CantaroPlaylistId);
        Assert.Equal("failed", response.Status);
        var result = Assert.Single(response.Results);
        Assert.Equal("unlinked_destination", result.ErrorCode);
        Assert.False(result.Retryable);
        Assert.Equal(playlist.Id.ToString(), result.CantaroPlaylistId);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task CoordinatorAdapter_RejectsUnlinkedLegacyDestinationWithoutWriting()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            service.SyncAsync(Account, "youtube", playlist.Id, "unrelated-playlist", default));

        Assert.Equal("unlinked_destination", error.Code);
        Assert.Empty(writer.Writes);
        Assert.Equal(0, writer.Creations);
    }

    [Fact]
    public async Task CoordinatorAdapter_ReportsPartialLinkedSyncAfterWritingMatchedTracks()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        AddTrack(db, playlist, 0, "matched", "youtube");
        AddTrack(db, playlist, 1, "missing", "spotify");
        db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = 42,
            ConnectedServiceAccountId = 99, ExternalAccountId = "original-account",
            Service = "youtube", ServicePlaylistId = "linked", SyncMode = "bidirectional",
            State = "active", BaselineJson = new PlaylistSyncBaseline([]).Serialize()
        });
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            service.SyncAsync(Account, "youtube", playlist.Id, "linked", default));

        Assert.Equal("unmatched_tracks", error.Code);
        Assert.Contains("One song needs a match", error.Message);
        Assert.True(MusicSyncFailureClassifier.Classify(error).Retryable);
        Assert.Equal(["matched"], Assert.Single(writer.Writes));
        var mapping = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("partial", mapping.LastSyncStatus);
        Assert.Equal(1, mapping.UnresolvedCount);
    }

    [Fact]
    public async Task CoordinatorAdapter_ReportsFailedProviderWriteInsteadOfCompletedJob()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db);
        AddTrack(db, playlist, 0, "matched", "youtube");
        db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = 42,
            ConnectedServiceAccountId = 99, ExternalAccountId = "original-account",
            Service = "youtube", ServicePlaylistId = "linked", SyncMode = "bidirectional",
            State = "active", BaselineJson = new PlaylistSyncBaseline([]).Serialize()
        });
        db.MusicSyncJobs.Add(new MusicSyncJob
        {
            Id = Guid.NewGuid(), UserId = 42, ConnectedServiceAccountId = 99, Service = "youtube",
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = 1,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist("linked", playlist.Name, 1, playlist.Id, "original-account")
            })
        });
        await db.SaveChangesAsync();
        var provider = new CoordinatorPlatform();
        var writer = new RecordingWriter
        {
            Failure = new PlatformApiException("provider_rejected", "The provider rejected the change.", 409)
        };
        var processor = CreateProcessor(db, provider, writer);

        Assert.True(await processor.ProcessNextAsync(default));

        var response = SyncJobsController.ToResponse(await db.MusicSyncJobs.SingleAsync());
        Assert.Equal("failed", response.Status);
        Assert.Equal("playlist_sync_failed", Assert.Single(response.Results).ErrorCode);
        Assert.Equal("error", (await db.ServicePlaylistMappings.SingleAsync()).LastSyncStatus);
        Assert.Single(writer.Writes);
    }

    [Fact]
    public async Task CoordinatorAdapter_ForwardsSpotifyQuotaCooldownInsteadOfGenericConflict()
    {
        await using var db = CreateDb();
        var playlist = await SeedAsync(db, "spotify");
        AddTrack(db, playlist, 0, "matched", "spotify");
        db.ServicePlaylistMappings.Add(new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = 42,
            ConnectedServiceAccountId = 99, ExternalAccountId = "original-account",
            Service = "spotify", ServicePlaylistId = "linked", SyncMode = "bidirectional",
            State = "active", BaselineJson = new PlaylistSyncBaseline([]).Serialize()
        });
        await db.SaveChangesAsync();
        var (service, _, writer) = await CreateCoordinatorServiceAsync(db, "spotify");
        writer.Failure = new PlatformApiException("spotify_quota_exceeded", "Spotify quota reached.", 429,
            TimeSpan.FromHours(3));

        var error = await Assert.ThrowsAsync<PlatformApiException>(() =>
            service.SyncAsync(Account, "spotify", playlist.Id, "linked", default));

        Assert.Equal("spotify_quota_exceeded", error.Code);
        Assert.Equal(429, error.StatusCode);
        Assert.InRange(error.RetryAfter!.Value, TimeSpan.FromHours(2), TimeSpan.FromHours(3));
        var mapping = await db.ServicePlaylistMappings.SingleAsync();
        Assert.Equal("quota_limited", mapping.LastSyncStatus);
        Assert.Null(mapping.LastError);
        Assert.InRange(mapping.NextAttemptAt!.Value - DateTimeOffset.UtcNow,
            TimeSpan.FromHours(2), TimeSpan.FromHours(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedImport_UsesPersistedRefreshResult(bool rejectRead)
    {
        await using var db = CreateDb();
        var (playlist, link, job) = await SeedLinkedJobAsync(db, export: false);
        var provider = new CoordinatorPlatform
        {
            ReadFailure = rejectRead ? new PlatformApiException("provider_rejected", "Refresh rejected.", 403) : null
        };
        var processor = CreateProcessor(db, provider, new RecordingWriter());

        Assert.True(await processor.ProcessNextAsync(default));

        var persisted = await db.MusicSyncJobs.FindAsync(job.Id);
        var result = Assert.Single(SyncJobsController.ToResponse(persisted!).Results);
        Assert.Equal(!rejectRead, result.Success);
        Assert.Equal(playlist.Id.ToString(), result.CantaroPlaylistId);
        Assert.Equal(link.ServicePlaylistId, result.ServicePlaylistId);
        Assert.Equal(1, provider.Reads);
        Assert.Equal(rejectRead ? "playlist_sync_failed" : null, result.ErrorCode);
    }

    [Fact]
    public async Task ExportJob_WaitsForMatchingBatchesAndRecordsOnlyTheFinalResult()
    {
        await using var db = CreateDb();
        var (playlist, link, job) = await SeedLinkedJobAsync(db, export: true, trackCount: 26);
        var provider = new CoordinatorPlatform();
        var writer = new RecordingWriter();
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        var processor = CreateProcessor(db, provider, writer, coordinator);

        Assert.True(await processor.ProcessNextAsync(default));
        var pendingJob = await db.MusicSyncJobs.AsNoTracking().SingleAsync();
        var pendingLink = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(job.Id, pendingJob.Id);
        Assert.Equal(MusicSyncJobStatuses.Queued, pendingJob.Status);
        Assert.Equal(0, pendingJob.ProcessedPlaylistCount);
        Assert.Null(pendingJob.ResultsJson);
        Assert.Equal("pending", pendingLink.LastSyncStatus);
        Assert.NotNull(pendingLink.NextAttemptAt);
        Assert.Equal(25, provider.Resolutions);

        Assert.False(await CreateProcessor(db, provider, writer, coordinator).ProcessNextAsync(default));
        Assert.Equal(25, provider.Resolutions);
        Assert.Empty(writer.Writes);

        // The scheduler invokes RunAsync for due links.
        await coordinator.RunAsync(playlist.UserId, playlist.Id, link.Service, default);
        Assert.Equal(26, provider.Resolutions);
        Assert.True(await CreateProcessor(db, provider, writer, coordinator).ProcessNextAsync(default));
        var completed = await db.MusicSyncJobs.AsNoTracking().SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Failed, completed.Status);
        Assert.Equal(1, completed.ProcessedPlaylistCount);
        Assert.Equal("unmatched_tracks", Assert.Single(SyncJobsController.ToResponse(completed).Results).ErrorCode);
        Assert.Equal(26, provider.Resolutions);
    }

    [Fact]
    public async Task ExportJob_ResumesAutomaticMatchingWithAutomaticSyncDisabled()
    {
        await using var db = CreateDb();
        var (playlist, link, _) = await SeedLinkedJobAsync(db, export: true, trackCount: 26);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CoordinatorPlatform();
        var peerProvider = new CoordinatorPlatform { Service = "spotify" };
        var writer = new RecordingWriter();
        var peerWriter = new RecordingWriter { PlatformId = "spotify" };
        var coordinator = new PlaylistSyncCoordinator(db, [provider, peerProvider], [writer, peerWriter], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        playlist.SyncEnabled = true;
        playlist.NextSyncAt = clock.GetUtcNow();
        await db.SaveChangesAsync();

        await coordinator.RunScheduledPlaylistAsync(playlist.UserId, playlist.Id, default);
        Assert.True(link.AutomaticAttempt);
        Assert.Equal("pending", link.LastSyncStatus);
        Assert.NotNull(link.MatchingProgressJson);
        Assert.Equal(25, provider.Resolutions);

        clock.Advance(TimeSpan.FromMinutes(1));
        playlist.SyncEnabled = false;
        var peer = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = playlist.UserId,
            ConnectedServiceAccountId = 100, ExternalAccountId = "spotify-account", Service = "spotify",
            ServicePlaylistId = "peer", SyncMode = "bidirectional", LastSyncStatus = "pending",
            NextAttemptAt = clock.GetUtcNow(), AutomaticAttempt = true
        };
        db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = peer.ConnectedServiceAccountId, UserId = peer.UserId, Service = peer.Service,
            ExternalAccountId = peer.ExternalAccountId
        });
        db.ServicePlaylistMappings.Add(peer);
        await db.SaveChangesAsync();
        var reads = provider.Reads;
        await coordinator.RunScheduledLinkAsync(playlist.UserId, playlist.Id, link.Id, automaticEnabled: false, default);
        Assert.Equal(reads, provider.Reads);

        Assert.True(await CreateProcessor(db, provider, writer, coordinator).ProcessNextAsync(default));

        var completed = await db.MusicSyncJobs.AsNoTracking().SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Failed, completed.Status);
        Assert.Equal(1, completed.ProcessedPlaylistCount);
        Assert.Equal("unmatched_tracks", Assert.Single(SyncJobsController.ToResponse(completed).Results).ErrorCode);
        Assert.Equal(26, provider.Resolutions);
        Assert.False((await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == link.Id)).AutomaticAttempt);
        Assert.True((await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(item => item.Id == peer.Id)).AutomaticAttempt);
        Assert.Equal(0, peerProvider.Reads);
        Assert.Empty(peerWriter.Writes);
    }

    [Theory]
    [InlineData("pending", false, true)]
    [InlineData("error", true, true)]
    [InlineData("rate_limited", false, true)]
    [InlineData("quota_limited", true, true)]
    [InlineData("pending", false, false)]
    [InlineData("quota_limited", true, false)]
    public async Task LinkedJob_TakesOverDeferredAutomaticAttemptWithEvidenceAndDeadlineIntact(
        string status, bool checkpointed, bool export)
    {
        await using var db = CreateDb();
        var (_, link, job) = await SeedLinkedJobAsync(db, export);
        var retryAt = DateTimeOffset.UtcNow.AddHours(1);
        link.AutomaticAttempt = true;
        link.NextAttemptAt = retryAt;
        link.LastSyncStatus = status;
        link.LastSyncIssueCode = PlaylistSyncIssue.VerifyingChanges;
        link.LastError = "Previous attempt";
        link.AttemptCount = 3;
        link.PendingWriteJson = new PlaylistSyncBaseline([]).Serialize();
        link.MatchingProgressJson = "[]";
        link.MatchingProcessedCount = 25;
        link.MatchingTotalCount = 26;
        if (checkpointed)
        {
            // The previous worker saved its mapping checkpoint, but left the attempt automatic.
            var playlist = Assert.Single(JsonSerializer.Deserialize<MusicSyncJobPlaylist[]>(job.PlaylistsJson)!);
            job.PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new { playlist.Id, playlist.Name, playlist.SongCount, playlist.CantaroPlaylistId,
                    playlist.ExternalAccountId, MappingId = link.Id, RetryAt = DateTimeOffset.UtcNow.AddMinutes(-1) }
            });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var provider = new CoordinatorPlatform();
        var writer = new RecordingWriter();

        Assert.True(await CreateProcessor(db, provider, writer).ProcessNextAsync(default));
        Assert.False(await CreateProcessor(db, provider, writer).ProcessNextAsync(default));

        var queued = await db.MusicSyncJobs.AsNoTracking().SingleAsync();
        Assert.Equal(MusicSyncJobStatuses.Queued, queued.Status);
        Assert.Equal(0, queued.ProcessedPlaylistCount);
        Assert.Null(queued.ResultsJson);
        using var checkpoint = JsonDocument.Parse(queued.PlaylistsJson);
        Assert.Equal(link.Id, checkpoint.RootElement[0].GetProperty("MappingId").GetGuid());
        if (checkpointed) Assert.Equal(job.PlaylistsJson, queued.PlaylistsJson);
        var resumed = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.False(resumed.AutomaticAttempt);
        Assert.Equal(retryAt, resumed.NextAttemptAt);
        Assert.Equal(status, resumed.LastSyncStatus);
        Assert.Equal(link.AttemptCount, resumed.AttemptCount);
        Assert.Equal(link.LastSyncIssueCode, resumed.LastSyncIssueCode);
        Assert.Equal(link.LastError, resumed.LastError);
        Assert.Equal(link.BaselineJson, resumed.BaselineJson);
        Assert.Equal(link.PendingWriteJson, resumed.PendingWriteJson);
        Assert.Equal(link.MatchingProgressJson, resumed.MatchingProgressJson);
        Assert.Equal(link.MatchingProcessedCount, resumed.MatchingProcessedCount);
        Assert.Equal(link.MatchingTotalCount, resumed.MatchingTotalCount);
        Assert.Equal(0, provider.Reads);
        Assert.Empty(writer.Writes);
    }

    [Fact]
    public async Task LinkedJob_CooldownDoesNotBlockAnotherJobOrRestartProviderWork()
    {
        await using var db = CreateDb();
        var (_, link, job) = await SeedLinkedJobAsync(db, export: true);
        var retryAt = DateTimeOffset.UtcNow.AddHours(1);
        link.LastSyncStatus = "rate_limited";
        link.NextAttemptAt = retryAt;
        var healthy = new MusicSyncJob
        {
            Id = Guid.NewGuid(), UserId = 43, ConnectedServiceAccountId = 100, Service = "test",
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1,
            PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist("healthy", "Healthy", 0, ExternalAccountId: "healthy-account")
            }),
            CreatedAt = job.CreatedAt.AddSeconds(1), UpdatedAt = job.CreatedAt.AddSeconds(1)
        };
        db.MusicSyncJobs.Add(healthy);
        await db.SaveChangesAsync();
        var provider = new CoordinatorPlatform();
        var writer = new RecordingWriter();
        var processor = CreateProcessor(db, provider, writer);

        Assert.True(await processor.ProcessNextAsync(default));
        Assert.True(await processor.ProcessNextAsync(default));
        Assert.False(await processor.ProcessNextAsync(default));

        Assert.Equal(0, provider.Reads);
        Assert.Equal(retryAt, (await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(m => m.Id == link.Id)).NextAttemptAt);
        var jobs = await db.MusicSyncJobs.AsNoTracking().ToDictionaryAsync(item => item.Id);
        Assert.Equal(MusicSyncJobStatuses.Queued, jobs[job.Id].Status);
        Assert.Equal(MusicSyncJobStatuses.Completed, jobs[healthy.Id].Status);
    }

    private static async Task<(OutboundPlaylistSyncService Service, CoordinatorPlatform Provider, RecordingWriter Writer)>
        CreateCoordinatorServiceAsync(ApplicationDbContext db, string service = "youtube")
    {
        var provider = new CoordinatorPlatform { Service = service };
        foreach (var item in await db.ProviderCatalogItems.AsNoTracking()
            .Where(source => source.SourceType == service && source.TrackId != null)
            .ToListAsync())
        {
            provider.KnownTrackIds[item.ExternalId] = item.TrackId!.Value;
        }
        var writer = new RecordingWriter
        {
            PlatformId = service,
            OnReconcile = ids => provider.RemoteIds = ids.ToList()
        };
        var coordinator = new PlaylistSyncCoordinator(db, [provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        return (new OutboundPlaylistSyncService(db, [writer], coordinator), provider, writer);
    }

    private static async Task<(Playlist Playlist, ServicePlaylistMapping Link, MusicSyncJob Job)> SeedLinkedJobAsync(
        ApplicationDbContext db, bool export, int trackCount = 0)
    {
        var playlist = await SeedAsync(db);
        for (var index = 0; index < trackCount; index++)
            AddTrack(db, playlist, index, $"track-{index}", "spotify");

        var link = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = playlist.UserId,
            ConnectedServiceAccountId = 99, ExternalAccountId = "original-account",
            Service = "youtube", ServicePlaylistId = "linked",
            SyncMode = export ? "from_cantaro" : "import_only",
            LastSyncStatus = "success", LastSyncedAt = DateTimeOffset.UtcNow.AddDays(-1),
            BaselineJson = new PlaylistSyncBaseline([]).Serialize()
        };
        var job = new MusicSyncJob
        {
            Id = Guid.NewGuid(), UserId = playlist.UserId, ConnectedServiceAccountId = 99, Service = "youtube",
            Status = MusicSyncJobStatuses.Queued, PlaylistCount = 1, SongCount = trackCount,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            PlaylistsJson = JsonSerializer.Serialize(new[]
            {
                new MusicSyncJobPlaylist("linked", playlist.Name, trackCount, export ? playlist.Id : null, "original-account")
            })
        };
        db.ServicePlaylistMappings.Add(link);
        db.MusicSyncJobs.Add(job);
        await db.SaveChangesAsync();
        return (playlist, link, job);
    }

    private static MusicSyncJobProcessor CreateProcessor(ApplicationDbContext db, CoordinatorPlatform provider,
        RecordingWriter writer, PlaylistSyncCoordinator? coordinator = null)
    {
        coordinator ??= new PlaylistSyncCoordinator(db, [provider], [writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        return new MusicSyncJobProcessor(db,
            new PlatformRegistry([new NoImportPlatform(), new MusicSyncJobProcessorTests.StubPlatformService("test", db)]),
            new MusicSyncThrottleService(), NullLogger<MusicSyncJobProcessor>.Instance,
            new OutboundPlaylistSyncService(db, [writer], coordinator));
    }

    private static ApplicationDbContext CreateDb() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static async Task<Playlist> SeedAsync(ApplicationDbContext db, string service = "youtube")
    {
        var playlist = new Playlist { Id = Guid.NewGuid(), UserId = 42, Name = "Local songs" };
        db.Playlists.Add(playlist);
        db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = 99, UserId = 42, Service = service, ExternalAccountId = "original-account"
        });
        await db.SaveChangesAsync();
        return playlist;
    }

    private static void AddTrack(ApplicationDbContext db, Playlist playlist, int position, string id, string service)
    {
        var track = new Track { Id = Guid.NewGuid() };
        var observation = new TrackObservation
        {
            OwnerUserId = 42,
            InputKind = ObservationInputKind.Private,
            Id = Guid.NewGuid(),
            TrackId = track.Id,
            SourceType = service,
            ExternalId = id,
            Title = id,
            MatchStatus = TrackMatchingStatuses.Matched
        };
        track.ProviderItems.Add(new ProviderCatalogItem { Id = Guid.NewGuid(), TrackId = track.Id, SourceType = service, ExternalId = id, FactsJson = "{}" });
        db.PlaylistEntries.Add(new PlaylistEntry
        {
            OwnerUserId = playlist.UserId,
            Id = Guid.NewGuid(),
            PlaylistId = playlist.Id,
            Position = position,
            Track = track,
            TrackId = track.Id,
            TrackObservation = observation,
            TrackObservationId = observation.Id
        });
    }

    private sealed class RecordingWriter : IPlaylistWriter
    {
        public string PlatformId { get; init; } = "youtube";
        public int Validations { get; private set; }
        public int Creations { get; private set; }
        public Exception? Failure { get; set; }
        public Exception? CreationFailure { get; set; }
        public List<string[]> Writes { get; } = [];
        public List<string> WriteDestinations { get; } = [];
        public List<string> DestinationValidations { get; } = [];
        public Action<IReadOnlyList<string>>? OnReconcile { get; set; }

        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken cancellationToken)
        {
            Validations++;
            return Task.CompletedTask;
        }

        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken cancellationToken)
        {
            Creations++;
            if (CreationFailure is not null) throw CreationFailure;
            return Task.FromResult("created-destination");
        }

        public Task ValidateDestinationAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        {
            Validations++;
            DestinationValidations.Add(playlistId);
            return Task.CompletedTask;
        }

        public Task ReconcileAsync(
            PlatformAccountContext account,
            string playlistId,
            IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected,
            CancellationToken cancellationToken)
        {
            Writes.Add(trackIds.ToArray());
            WriteDestinations.Add(playlistId);
            if (Failure is not null) throw Failure;
            OnReconcile?.Invoke(trackIds);
            return Task.CompletedTask;
        }
    }

    private sealed class CoordinatorPlatform : IPlaylistSyncProvider
    {
        public string Service { get; init; } = "youtube";
        public string PlatformId => Service;

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
            PlatformAccountContext account, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<PlaylistRemoteCatalogItem>>([]);

        public List<string> RemoteIds { get; set; } = [];
        public Dictionary<string, Guid> KnownTrackIds { get; } = [];
        public PlatformApiException? ReadFailure { get; init; }
        public int Reads { get; private set; }
        public int Resolutions { get; private set; }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId,
            CancellationToken cancellationToken)
        {
            Reads++;
            if (ReadFailure is not null) throw ReadFailure;
            return Task.FromResult(new PlaylistRemoteSnapshot(playlistId, "Local songs",
                RemoteIds.Select((id, index) => new PlaylistRemoteTrack(id,
                    KnownTrackIds.TryGetValue(id, out var trackId) ? trackId : null, null, id, index)).ToList()));
        }

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry,
            CancellationToken cancellationToken)
        {
            Resolutions++;
            return Task.FromResult(entry.Track?.ProviderItems.FirstOrDefault(source => source.SourceType == Service)?.ExternalId);
        }

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteAsync(PlatformAccountContext account, string playlistId,
            CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoImportPlatform : IPlatformService
    {
        public string PlatformId => "youtube";
        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string code, string redirectUri) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformPlaylistDto>> GetPlaylistsAsync(int userId) => throw new NotSupportedException();
        public Task<IReadOnlyList<PlatformSongDto>> GetPlaylistSongsAsync(int userId, string playlistId) => throw new NotSupportedException();
        public Task<Guid> SyncPlaylistAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
            => throw new InvalidOperationException("An outbound job must never import.");
        public bool TryValidatePlaylistId(string playlistId, out string? error) { error = null; return true; }
    }
}
