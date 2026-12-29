using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    private const string SpotifyPreviousRevision = "before-write";
    private static readonly string[] SpotifyConfirmationTarget = ["A", "B", "C", "D", "E", "F", "G", "H"];

    [Fact]
    public async Task SpotifyFullBatch_SyncAllVerifiesOnlySpotifyAfterAnAdditionOnYouTube()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A", "B"], clock);
        scenario.Link("spotify", ["A", "B"]);
        scenario.Link("youtube", ["A", "B"]);
        var spotify = scenario.Provider("spotify");
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("spotify");
        spotify.Revision = SpotifyPreviousRevision;
        youtube.Items.Add("C");
        await scenario.SaveAsync();
        string? successor = null;
        spotify.BeforeRead = (_, _) =>
        {
            if (writer.SpotifyAppliedOffsets.Count == 0) return Task.CompletedTask;
            successor = spotify.Revision;
            spotify.Revision = SpotifyPreviousRevision;
            return Task.CompletedTask;
        };
        using var services = SchedulerServices(scenario);
        using var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        await QueueAllAsync();

        AssertSpotifyConfirmationPending(scenario.Mapping("spotify"), clock.GetUtcNow().AddSeconds(1));
        Assert.Equal("success", scenario.Mapping("youtube").LastSyncStatus);
        Assert.Equal(["A", "B", "C"], await scenario.CanonicalIdsAsync());
        var entries = await ConfirmationEntriesAsync(scenario);
        var youtubeReads = youtube.ReadCount;
        Assert.NotNull(successor);
        spotify.Revision = successor;
        spotify.BeforeRead = null;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.Null(scenario.Playlist.ManualSyncRequestedAt);
        Assert.Null(scenario.Mapping("spotify").PendingWriteJson);
        Assert.Equal(youtubeReads, youtube.ReadCount);

        // A second manual sync with no further changes must be read-only.
        await QueueAllAsync();
        Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
        Assert.Equal(["A", "B", "C"], spotify.Items);
        Assert.Equal(youtube.Items, spotify.Items);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.All(await scenario.Db.ServicePlaylistMappings.AsNoTracking().ToListAsync(), link =>
        {
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Null(link.LastSyncIssueCode);
            Assert.Null(link.NextAttemptAt);
        });

        async Task QueueAllAsync()
        {
            await scenario.Coordinator.RequestLinkSyncAsync(scenario.Playlist.UserId, scenario.Playlist.Id, null, default);
            Assert.True(await scheduler.ProcessNextAsync(default));
        }
    }

    [Theory]
    [InlineData("target at the previous revision")]
    [InlineData("old playlist")]
    [InlineData("old playlist at the successor revision")]
    [InlineData("incomplete playlist")]
    public async Task SpotifyFullBatch_ConfirmsAfterTheAcknowledgedWriteBecomesVisible(string firstView)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateSpotifyConfirmationScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        using var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        var local = await ConfirmationEntriesAsync(scenario);
        string? baseline = null;
        string? acceptedRevision = null;
        writer.OnReconcile = () => baseline = scenario.Mapping("spotify").BaselineJson;
        spotify.BeforeRead = (_, _) =>
        {
            if (writer.SpotifyAppliedOffsets.Count == 0) return Task.CompletedTask;
            Assert.Equal(SpotifyConfirmationTarget, spotify.Items);
            acceptedRevision = spotify.Revision;
            if (firstView != "old playlist at the successor revision") spotify.Revision = SpotifyPreviousRevision;
            if (firstView is "old playlist" or "old playlist at the successor revision")
                spotify.Items = [.. SpotifyConfirmationTarget[..^1]];
            if (firstView == "incomplete playlist") throw IncompleteConfirmationPlaylist();
            return Task.CompletedTask;
        };

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        Assert.NotNull(acceptedRevision);
        Assert.NotEqual(SpotifyPreviousRevision, acceptedRevision);
        Assert.Equal(SpotifyPreviousRevision, writer.Expected!.Revision);
        Assert.Equal(SpotifyConfirmationTarget, writer.Requested);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal([0], writer.SpotifyAppliedOffsets);
        var pending = await ReadConfirmationLinkAsync(scenario);
        AssertSpotifyConfirmationPending(pending, clock.GetUtcNow().AddSeconds(1));
        Assert.Null(pending.LastSyncedAt);
        Assert.NotNull(baseline);
        Assert.Equal(baseline, pending.BaselineJson);
        await AssertSpotifyConfirmationReceiptAsync(scenario, pending, SpotifyPreviousRevision, SpotifyConfirmationTarget[..^1]);
        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(pending.PendingWriteJson));
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        Assert.Equal(SpotifyPreviousRevision, intent.ProviderRevision);
        Assert.Equal(clock.GetUtcNow(), write.SpotifyAcceptedAt);
        Assert.False(write.Completed);
        Assert.Equal(SpotifyConfirmationTarget[..^1], write.Before);
        Assert.Equal(SpotifyConfirmationTarget, write.Target);
        var checkpoint = Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint);
        Assert.Equal(SpotifyConfirmationTarget.Length, checkpoint.Offset);
        Assert.Equal(acceptedRevision, checkpoint.Revision);
        Assert.Equal(pending.Id, checkpoint.MappingId);
        Assert.Equal(pending.ServicePlaylistId, checkpoint.PlaylistId);
        Assert.Equal(new PlatformAccountContext(pending.UserId, pending.ConnectedServiceAccountId, pending.ExternalAccountId),
            checkpoint.Account);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
        Assert.False(await scheduler.ProcessNextAsync(default));

        spotify.BeforeRead = null;
        spotify.Items = [.. SpotifyConfirmationTarget];
        spotify.Revision = acceptedRevision;
        var reads = spotify.ReadCount;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.Equal(reads + 1, spotify.ReadCount);

        var synced = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal(clock.GetUtcNow(), synced.LastSyncedAt);
        await AssertSyncedAsync(synced);
        Assert.False(await scheduler.ProcessNextAsync(default));

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        await AssertSyncedAsync(await ReadConfirmationLinkAsync(scenario));

        async Task AssertSyncedAsync(ServicePlaylistMapping link)
        {
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Null(link.LastSyncIssueCode);
            Assert.Null(link.LastError);
            Assert.Null(link.PendingWriteJson);
            Assert.Null(link.NextAttemptAt);
            await AssertSpotifyConfirmationReceiptAsync(scenario, link, acceptedRevision!, SpotifyConfirmationTarget);
            Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
            Assert.Equal(SpotifyConfirmationTarget, spotify.Items);
            Assert.Equal(1, writer.ReconcileCount);
            Assert.Equal([0], writer.SpotifyAppliedOffsets);
        }
    }

    [Fact]
    public async Task SpotifyFullBatch_StopsAfterFourStaleRetriesWithoutReplayingOnDailySync()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateSpotifyConfirmationScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        using var retryScheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        var local = await ConfirmationEntriesAsync(scenario);
        spotify.BeforeRead = (_, _) =>
        {
            if (writer.SpotifyAppliedOffsets.Count > 0) spotify.Revision = SpotifyPreviousRevision;
            return Task.CompletedTask;
        };

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var pending = await ReadConfirmationLinkAsync(scenario);
        var baseline = pending.BaselineJson;
        var evidence = pending.PendingWriteJson;
        Assert.NotNull(evidence);
        var readsAfterWrite = spotify.ReadCount;
        foreach (var seconds in new[] { 1, 5, 15, 30 })
        {
            AssertSpotifyConfirmationPending(pending, clock.GetUtcNow().AddSeconds(seconds));
            Assert.Equal(baseline, pending.BaselineJson);
            Assert.Equal(evidence, pending.PendingWriteJson);
            Assert.Equal(1, writer.ReconcileCount);
            Assert.False(await retryScheduler.ProcessNextAsync(default));
            clock.Advance(TimeSpan.FromSeconds(seconds));
            Assert.True(await retryScheduler.ProcessNextAsync(default));
            pending = await ReadConfirmationLinkAsync(scenario);
        }

        Assert.Equal(readsAfterWrite + 4, spotify.ReadCount);
        Assert.Equal("error", pending.LastSyncStatus);
        Assert.Equal("write_uncertain", pending.LastSyncIssueCode);
        Assert.Null(pending.NextAttemptAt);
        Assert.Equal(baseline, pending.BaselineJson);
        Assert.Equal(evidence, pending.PendingWriteJson);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(SpotifyConfirmationTarget, spotify.Items);
        Assert.False(await retryScheduler.ProcessNextAsync(default));

        spotify.Items = [.. SpotifyConfirmationTarget[..^1]];
        clock.Advance(TimeSpan.FromDays(1));
        using var dailyScheduler = Scheduler(services, enabled: true, automaticEnabled: true, clock: clock);
        Assert.True(await dailyScheduler.ProcessNextAsync(default));

        var afterDaily = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("error", afterDaily.LastSyncStatus);
        Assert.Equal("write_uncertain", afterDaily.LastSyncIssueCode);
        Assert.Null(afterDaily.NextAttemptAt);
        Assert.Equal(baseline, afterDaily.BaselineJson);
        Assert.Equal(evidence, afterDaily.PendingWriteJson);
        await AssertSpotifyConfirmationReceiptAsync(scenario, afterDaily, SpotifyPreviousRevision, SpotifyConfirmationTarget[..^1]);
        Assert.Equal(SpotifyConfirmationTarget[..^1], spotify.Items);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal([0], writer.SpotifyAppliedOffsets);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("track order")]
    [InlineData("account")]
    [InlineData("mapping")]
    [InlineData("playlist")]
    public async Task SpotifyFullBatch_MismatchedEvidenceStopsConfirmationWithoutReplaying(string mismatch)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateSpotifyConfirmationScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        using var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        var local = await ConfirmationEntriesAsync(scenario);
        spotify.BeforeRead = (_, _) =>
        {
            if (writer.SpotifyAppliedOffsets.Count > 0) spotify.Revision = SpotifyPreviousRevision;
            return Task.CompletedTask;
        };

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var link = scenario.Mapping("spotify");
        AssertSpotifyConfirmationPending(link, clock.GetUtcNow().AddSeconds(1));
        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(link.PendingWriteJson));
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        var checkpoint = Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint);
        spotify.BeforeRead = null;
        switch (mismatch)
        {
            case "revision":
                spotify.Revision = "independent-edit";
                break;
            case "track order":
                (spotify.Items[0], spotify.Items[1]) = (spotify.Items[1], spotify.Items[0]);
                break;
            default:
                var invalidCheckpoint = mismatch switch
                {
                    "account" => checkpoint with { Account = checkpoint.Account with { ExpectedExternalAccountId = "other-owner" } },
                    "mapping" => checkpoint with { MappingId = Guid.NewGuid() },
                    "playlist" => checkpoint with { PlaylistId = "other-playlist" },
                    _ => throw new ArgumentOutOfRangeException(nameof(mismatch))
                };
                link.PendingWriteJson = (intent with { TrackWrite = write with { SpotifyCheckpoint = invalidCheckpoint } }).Serialize();
                await scenario.SaveAsync();
                break;
        }
        var evidence = link.PendingWriteJson;
        var baseline = link.BaselineJson;
        var remote = spotify.Items.ToArray();
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await scheduler.ProcessNextAsync(default));

        var failed = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("error", failed.LastSyncStatus);
        Assert.Equal("write_uncertain", failed.LastSyncIssueCode);
        Assert.Null(failed.NextAttemptAt);
        Assert.Equal(evidence, failed.PendingWriteJson);
        Assert.Equal(baseline, failed.BaselineJson);
        Assert.Equal(remote, spotify.Items);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal([0], writer.SpotifyAppliedOffsets);
        Assert.False(await scheduler.ProcessNextAsync(default));
    }

    [Fact]
    public async Task SpotifyFullBatch_LostFinalResponseLeavesOnlyThePreviouslyAcknowledgedPrefix()
    {
        var target = SpotifyBatchTarget();
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.FailSpotifyBatchAtOffset = 200;
        writer.ApplyFailedSpotifyBatch = true;

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var failed = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("error", failed.LastSyncStatus);
        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(failed.PendingWriteJson));
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        Assert.Null(write.SpotifyAcceptedAt);
        Assert.Equal(200, Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint).Offset);
        Assert.Equal(target, spotify.Items);
        spotify.Revision = intent.ProviderRevision;
        writer.FailSpotifyBatchAtOffset = null;

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var afterRead = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("error", afterRead.LastSyncStatus);
        Assert.Equal("write_uncertain", afterRead.LastSyncIssueCode);
        Assert.Equal(failed.PendingWriteJson, afterRead.PendingWriteJson);
        Assert.Equal(failed.BaselineJson, afterRead.BaselineJson);
        Assert.Equal(target, spotify.Items);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal([0, 100, 200], writer.SpotifyAppliedOffsets);
    }

    [Theory]
    [InlineData(100, false, false)]
    [InlineData(200, true, false)]
    [InlineData(200, false, true)]
    public async Task SpotifyFullBatch_StalePrefixCannotAuthorizeReplayingAnUncertainSuffix(
        int offset, bool resume, bool legacy)
    {
        var target = SpotifyBatchTarget();
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        writer.FailSpotifyBatchAtOffset = offset;
        if (resume)
            await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);
        writer.ApplyFailedSpotifyBatch = true;

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(scenario.Mapping("spotify").PendingWriteJson));
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        var checkpoint = Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint);
        Assert.Equal(offset, checkpoint.Offset);
        Assert.True(write.SpotifyBatchInFlight);
        var applied = spotify.Items.ToArray();
        var writes = writer.ReconcileCount;
        Assert.Equal(target.Take(offset + 100), applied);
        if (legacy)
        {
            scenario.Mapping("spotify").PendingWriteJson = (intent with
                { TrackWrite = write with { SpotifyBatchInFlight = null, SpotifyAppendInFlight = null } }).Serialize();
            await scenario.SaveAsync();
        }
        var failed = await ReadConfirmationLinkAsync(scenario);
        var entries = await ConfirmationEntriesAsync(scenario);
        var actualRevision = spotify.Revision;
        spotify.BeforeRead = (_, _) =>
        {
            spotify.Items = [.. target.Take(offset)];
            spotify.Revision = checkpoint.Revision;
            return Task.CompletedTask;
        };
        writer.FailSpotifyBatchAtOffset = null;
        scenario.Db.ChangeTracker.Clear();

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var blocked = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("write_uncertain", blocked.LastSyncIssueCode);
        Assert.Equal(failed.PendingWriteJson, blocked.PendingWriteJson);
        Assert.Equal(failed.BaselineJson, blocked.BaselineJson);
        Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
        Assert.Equal(writes, writer.ReconcileCount);

        spotify.BeforeRead = null;
        spotify.Items = [.. applied];
        spotify.Revision = actualRevision;
        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        Assert.Equal("write_uncertain", (await ReadConfirmationLinkAsync(scenario)).LastSyncIssueCode);
        Assert.Equal(writes, writer.ReconcileCount);
        Assert.Equal(applied, spotify.Items);
        Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
    }

    [Theory]
    [InlineData("previous snapshot", false)]
    [InlineData("previous items", false)]
    [InlineData("both", true)]
    public async Task SpotifyFullBatch_ConfirmsAfterTheImmediatelyPrecedingBatchStopsShowing(
        string staleView, bool resume)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var target = SpotifyBatchTarget();
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        var coordinator = new PlaylistSyncCoordinator(scenario.Db, [spotify], [writer], clock,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        if (resume)
        {
            writer.FailSpotifyBatchAtOffset = 200;
            await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);
            writer.FailSpotifyBatchAtOffset = null;
        }
        var entries = await ConfirmationEntriesAsync(scenario);
        const string precedingRevision = "write-2";
        const string finalRevision = "write-3";
        spotify.BeforeRead = (_, _) =>
        {
            if (writer.SpotifyAppliedOffsets.Count == 3)
            {
                if (staleView != "previous items") spotify.Revision = precedingRevision;
                if (staleView != "previous snapshot") spotify.Items = [.. target.Take(200)];
            }
            return Task.CompletedTask;
        };

        await coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var pending = await ReadConfirmationLinkAsync(scenario);
        var write = PlaylistSyncBaseline.Parse(pending.PendingWriteJson)?.TrackWrite;
        Assert.NotNull(write);
        Assert.False(write.SpotifyBatchInFlight);
        Assert.Equal(finalRevision, write.SpotifyCheckpoint?.Revision);
        Assert.Equal(new SpotifyPlaylistBatchView(precedingRevision, 200, null), write.SpotifyCheckpoint?.BeforeFinalBatch);
        AssertSpotifyConfirmationPending(pending, clock.GetUtcNow().AddSeconds(1));
        Assert.Equal([0, 100, 200], writer.SpotifyAppliedOffsets);
        var writes = writer.ReconcileCount;

        spotify.BeforeRead = null;
        spotify.Items = [.. target];
        spotify.Revision = finalRevision;
        scenario.Db.ChangeTracker.Clear();
        clock.Advance(TimeSpan.FromSeconds(1));
        await coordinator.RunScheduledLinkAsync(scenario.Playlist.UserId, scenario.Playlist.Id, pending.Id, automaticEnabled: true, default);

        var settled = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("success", settled.LastSyncStatus);
        Assert.Null(settled.PendingWriteJson);
        Assert.Equal(entries, await ConfirmationEntriesAsync(scenario));
        await AssertSpotifyConfirmationReceiptAsync(scenario, settled, finalRevision, target);
        Assert.Equal(writes, writer.ReconcileCount);
        Assert.Equal([0, 100, 200], writer.SpotifyAppliedOffsets);
    }

    [Fact]
    public async Task SpotifyFullBatch_ConfirmsAnExactLegacyFinalCheckpointWithoutAnAcceptanceTime()
    {
        var target = SpotifyBatchTarget();
        await using var scenario = await CreateSpotifyBatchScenarioAsync(target);
        var spotify = scenario.Provider("spotify");
        var writer = scenario.Writer("spotify");
        spotify.BeforeRead = (_, _) =>
        {
            if (writer.SpotifyAppliedOffsets.Count == 3) spotify.Revision = "before";
            return Task.CompletedTask;
        };
        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var link = scenario.Mapping("spotify");
        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(link.PendingWriteJson));
        var write = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        var final = Assert.IsType<SpotifyPlaylistWriteCheckpoint>(write.SpotifyCheckpoint);
        link.PendingWriteJson = (intent with
        {
            TrackWrite = write with
            {
                SpotifyAcceptedAt = null,
                SpotifyBatchInFlight = null,
                SpotifyCheckpoint = final with { BeforeFinalBatch = null }
            }
        }).Serialize();
        await scenario.SaveAsync();
        scenario.Db.ChangeTracker.Clear();
        spotify.BeforeRead = null;
        spotify.Revision = final.Revision;

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "spotify", default);

        var settled = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("success", settled.LastSyncStatus);
        Assert.Null(settled.PendingWriteJson);
        Assert.Equal(target, spotify.Items);
        Assert.Equal(1, writer.ReconcileCount);
        await AssertSpotifyConfirmationReceiptAsync(scenario, settled, final.Revision, target);
    }

    private static async Task<Scenario> CreateSpotifyConfirmationScenarioAsync(FakeTimeProvider clock)
    {
        var scenario = await Scenario.CreateAsync(SpotifyConfirmationTarget[..3], clock);
        for (var position = 3; position < SpotifyConfirmationTarget.Length; position++)
        {
            scenario.Db.PlaylistEntries.Add(new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, PlaylistId = scenario.Playlist.Id,
                TrackId = scenario.AddTrack(SpotifyConfirmationTarget[position]), Position = position
            });
        }
        var before = SpotifyConfirmationTarget[..^1];
        scenario.Link("spotify", before);
        var spotify = scenario.Provider("spotify");
        spotify.Revision = SpotifyPreviousRevision;
        var youtube = await scenario.Db.ConnectedServiceAccounts.SingleAsync(account => account.Service == "youtube");
        youtube.ConnectionState = "disconnected";
        await PlaylistReceiptStore.StageAsync(scenario.Db, scenario.Mapping("spotify"),
            new PlaylistSyncBaseline(before.Select(spotify.SyncItem).ToList(), SpotifyPreviousRevision), default);
        await scenario.SaveAsync();
        return scenario;
    }

    private static void AssertSpotifyConfirmationPending(ServicePlaylistMapping link, DateTimeOffset due)
    {
        Assert.Equal("active", link.State);
        Assert.Equal("pending", link.LastSyncStatus);
        Assert.Equal("verifying_changes", link.LastSyncIssueCode);
        Assert.Null(link.LastError);
        Assert.Equal(due, link.NextAttemptAt);
    }

    private static async Task AssertSpotifyConfirmationReceiptAsync(Scenario scenario, ServicePlaylistMapping link,
        string revision, string[] ids)
    {
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, link, default);
        Assert.NotNull(receipt);
        Assert.Equal(revision, receipt.ProviderRevision);
        Assert.Equal(ids, receipt.Items.Select(item => item.ExternalId));
    }
}
