using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task YouTubeFullWrite_ConfirmsAfterAnIncompleteOrStaleRead(bool incomplete)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A", "B", "C"], clock);
        var unmatched = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, InputKind = ObservationInputKind.Private,
            SourceType = "spotify", ExternalId = "unmatched", Title = "Unmatched song",
            MatchStatus = TrackMatchingStatuses.Pending
        };
        scenario.Db.PlaylistEntries.AddRange(
            new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, PlaylistId = scenario.Playlist.Id,
                TrackObservation = unmatched, TrackObservationId = unmatched.Id, Position = 3
            },
            new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = scenario.Playlist.UserId, PlaylistId = scenario.Playlist.Id,
                TrackId = scenario.AddTrack("D"), Position = 4
            });
        scenario.Link("youtube", []);
        var link = scenario.Mapping("youtube");
        await PlaylistReceiptStore.StageAsync(scenario.Db, link, new PlaylistSyncBaseline([], "empty"), default);
        await scenario.SaveAsync();
        string? baseline = null;
        var local = await ConfirmationEntriesAsync(scenario);
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var youtube = scenario.Provider("youtube");
        youtube.GetRemoteItemId = id => $"slot-{id}";
        var writer = scenario.Writer("youtube");
        // The merge saves a fresh receipt before handing the changes to the writer.
        writer.OnReconcile = () => baseline = scenario.Mapping("youtube").BaselineJson;
        List<string>? applied = null;
        youtube.BeforeRead = (_, _) =>
        {
            if (writer.ReconcileCount == 0 || applied is not null) return Task.CompletedTask;
            applied = youtube.Items;
            if (incomplete) throw IncompleteConfirmationPlaylist();
            youtube.Items = [];
            return Task.CompletedTask;
        };

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        Assert.Equal(["A", "B", "C", "D"], applied);
        Assert.Equal(["A", "B", "C", "D"], writer.Requested);
        Assert.Empty(writer.Expected!.Tracks);
        Assert.Equal(1, writer.ReconcileCount);
        var pending = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("active", pending.State);
        Assert.Equal("pending", pending.LastSyncStatus);
        Assert.Equal("verifying_changes", pending.LastSyncIssueCode);
        Assert.Null(pending.LastError);
        Assert.Equal(clock.GetUtcNow().AddSeconds(1), pending.NextAttemptAt);
        Assert.NotNull(baseline);
        Assert.Equal(baseline, pending.BaselineJson);
        var write = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(pending.PendingWriteJson)?.TrackWrite);
        Assert.Equal(clock.GetUtcNow(), write.YouTubeAcceptedAt);
        Assert.Empty(write.Before);
        Assert.Equal(["A", "B", "C", "D"], write.Target);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
        Assert.False(await scheduler.ProcessNextAsync(default));

        youtube.Items = applied!;
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await scheduler.ProcessNextAsync(default));

        var synced = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("partial", synced.LastSyncStatus);
        Assert.Equal(1, synced.UnresolvedCount);
        Assert.Null(synced.LastSyncIssueCode);
        Assert.Null(synced.LastError);
        Assert.Null(synced.PendingWriteJson);
        Assert.Null(synced.NextAttemptAt);
        Assert.Equal(clock.GetUtcNow(), synced.LastSyncedAt);
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, synced, default);
        Assert.Equal(["A", "B", "C", "D"], receipt!.Items.Select(item => item.ExternalId));
        Assert.Equal(["slot-A", "slot-B", "slot-C", "slot-D"], receipt.Items.Select(item => item.RemoteItemId));
        Assert.Equal(["A", "B", "C", "unmatched", "D"], await scenario.CanonicalIdsAsync());
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
        Assert.Equal(["A", "B", "C", "D"], youtube.Items);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.False(await scheduler.ProcessNextAsync(default));

        // A later search can fill the gap without replacing an earlier selection.
        // In particular, a new ranking rule should never rematch the other four.
        var searches = new List<Guid>();
        youtube.Observations["official"] = unmatched.Id;
        youtube.OnResolve = (entry, _) =>
        {
            searches.Add(entry.Id);
            return Task.FromResult<string?>(entry.TrackObservationId == unmatched.Id ? "official" : "different");
        };
        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        Assert.Equal([local[3].Id], searches);
        Assert.Equal(["A", "B", "C", "official", "D"], youtube.Items);
        Assert.Equal("success", (await ReadConfirmationLinkAsync(scenario)).LastSyncStatus);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        Assert.Single(searches);
        Assert.Equal(2, writer.ReconcileCount);
        Assert.Equal(["A", "B", "C", "official", "D"], youtube.Items);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
    }

    [Fact]
    public async Task YouTubeFullWrite_StopsAfterFourUnconfirmedRetriesWithoutReplayingOnDailySync()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A", "B"], clock);
        scenario.Link("youtube", ["A"]);
        var spotify = await scenario.Db.ConnectedServiceAccounts.SingleAsync(account => account.Service == "spotify");
        spotify.ConnectionState = "disconnected";
        var link = scenario.Mapping("youtube");
        var youtube = scenario.Provider("youtube");
        await PlaylistReceiptStore.StageAsync(scenario.Db, link, new PlaylistSyncBaseline([youtube.SyncItem("A")], "before"), default);
        await scenario.SaveAsync();
        string? baseline = null;
        var local = await ConfirmationEntriesAsync(scenario);
        using var services = SchedulerServices(scenario);
        var retryScheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var writer = scenario.Writer("youtube");
        writer.OnReconcile = () => baseline = scenario.Mapping("youtube").BaselineJson;
        youtube.BeforeRead = (_, _) => writer.ReconcileCount == 0
            ? Task.CompletedTask : throw IncompleteConfirmationPlaylist();

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        var pending = await ReadConfirmationLinkAsync(scenario);
        Assert.NotNull(baseline);
        var readsAfterWrite = youtube.ReadCount;
        for (var retry = 0; retry < 4; retry++)
        {
            Assert.Equal("pending", pending.LastSyncStatus);
            Assert.Equal("verifying_changes", pending.LastSyncIssueCode);
            Assert.Equal(baseline, pending.BaselineJson);
            AssertPreservedIntent(pending);
            Assert.Equal(1, writer.ReconcileCount);
            Assert.True(pending.NextAttemptAt > clock.GetUtcNow());
            Assert.False(await retryScheduler.ProcessNextAsync(default));
            clock.SetUtcNow(pending.NextAttemptAt!.Value);
            Assert.True(await retryScheduler.ProcessNextAsync(default));
            pending = await ReadConfirmationLinkAsync(scenario);
        }

        Assert.Equal(readsAfterWrite + 4, youtube.ReadCount);
        Assert.Equal("error", pending.LastSyncStatus);
        Assert.Equal("write_uncertain", pending.LastSyncIssueCode);
        Assert.Null(pending.NextAttemptAt);
        Assert.Equal(baseline, pending.BaselineJson);
        AssertPreservedIntent(pending);
        Assert.Equal(["A", "B"], youtube.Items);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.False(await retryScheduler.ProcessNextAsync(default));

        // A later daily sync can see the old list again. It must not resend the addition.
        youtube.BeforeRead = null;
        youtube.Items = ["A"];
        clock.Advance(TimeSpan.FromDays(1));
        var dailyScheduler = Scheduler(services, enabled: true, automaticEnabled: true, clock: clock);
        await dailyScheduler.ProcessNextAsync(default);

        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(["A"], youtube.Items);
        Assert.Equal(local, await ConfirmationEntriesAsync(scenario));
        var afterDaily = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal(baseline, afterDaily.BaselineJson);
        var receipt = await PlaylistReceiptStore.ReadAsync(scenario.Db, afterDaily, default);
        Assert.Equal("A", Assert.Single(receipt!.Items).ExternalId);
        AssertPreservedIntent(afterDaily);
        Assert.Null(afterDaily.NextAttemptAt);

        static void AssertPreservedIntent(ServicePlaylistMapping mapping)
        {
            var write = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(mapping.PendingWriteJson)?.TrackWrite);
            Assert.Equal(["A"], write.Before);
            Assert.Equal(["A", "B"], write.Target);
        }
    }

    [Theory]
    [InlineData("youtube", 1, 0)]
    [InlineData("youtube", 2, 0)]
    [InlineData("spotify", 3, 1)]
    public async Task FullWrite_IncompleteReadKeepsNormalFailureOutsideYouTubeConfirmation(
        string service, int failedRead, int expectedWrites)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A", "B"], clock);
        scenario.Link(service, []);
        await scenario.SaveAsync();
        var provider = scenario.Provider(service);
        provider.BeforeRead = (_, _) => provider.ReadCount == failedRead
            ? throw IncompleteConfirmationPlaylist() : Task.CompletedTask;

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, service, default);

        var failed = await ReadConfirmationLinkAsync(scenario);
        AssertOrdinaryIncompleteFailure(failed, clock, TimeSpan.FromMinutes(2));
        Assert.Equal(failedRead, provider.ReadCount);
        Assert.Equal(expectedWrites, scenario.Writer(service).ReconcileCount);
        Assert.Equal(expectedWrites > 0, failed.PendingWriteJson is not null);
        Assert.Equal(["A", "B"], await scenario.CanonicalIdsAsync());
    }

    [Fact]
    public async Task YouTubeFullWrite_FailureWithAnExistingUnconfirmedIntentKeepsNormalRecovery()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await Scenario.CreateAsync(["A", "B"], clock);
        scenario.Link("youtube", ["A"]);
        await scenario.SaveAsync();
        var writer = scenario.Writer("youtube");
        writer.OnReconcile = () => throw new PlatformApiException("provider_unavailable", "The write was interrupted.", 503);

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        var pending = await ReadConfirmationLinkAsync(scenario);
        Assert.NotNull(pending.PendingWriteJson);
        Assert.Equal("error", pending.LastSyncStatus);
        var youtube = scenario.Provider("youtube");
        Assert.Equal(["A"], youtube.Items);
        writer.OnReconcile = null;
        youtube.BeforeRead = (_, _) => throw IncompleteConfirmationPlaylist();
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        clock.SetUtcNow(pending.NextAttemptAt!.Value);

        Assert.True(await scheduler.ProcessNextAsync(default));

        var failed = await ReadConfirmationLinkAsync(scenario);
        AssertOrdinaryIncompleteFailure(failed, clock, TimeSpan.FromMinutes(4));
        Assert.Equal(pending.PendingWriteJson, failed.PendingWriteJson);
        Assert.Equal(pending.BaselineJson, failed.BaselineJson);
        Assert.Equal(1, writer.ReconcileCount);

        youtube.BeforeRead = null;
        clock.SetUtcNow(failed.NextAttemptAt!.Value);
        Assert.True(await scheduler.ProcessNextAsync(default));

        var recovered = await ReadConfirmationLinkAsync(scenario);
        Assert.Equal("success", recovered.LastSyncStatus);
        Assert.Null(recovered.PendingWriteJson);
        Assert.Equal(["A", "B"], youtube.Items);
        Assert.Equal(2, writer.ReconcileCount);
    }

    private static void AssertOrdinaryIncompleteFailure(ServicePlaylistMapping link, FakeTimeProvider clock, TimeSpan backoff)
    {
        Assert.Equal("error", link.LastSyncStatus);
        Assert.Equal("sync_failed", link.LastSyncIssueCode);
        Assert.Contains("incomplete playlist", link.LastError);
        Assert.Equal(clock.GetUtcNow() + backoff, link.NextAttemptAt);
    }

    private static Task<ServicePlaylistMapping> ReadConfirmationLinkAsync(Scenario scenario)
        => scenario.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();

    private static Task<List<(Guid Id, Guid? Track, Guid? Observation, int Position)>> ConfirmationEntriesAsync(Scenario scenario)
        => scenario.Db.PlaylistEntries.AsNoTracking().Where(entry => entry.PlaylistId == scenario.Playlist.Id)
            .OrderBy(entry => entry.Position).Select(entry => new ValueTuple<Guid, Guid?, Guid?, int>(
                entry.Id, entry.TrackId, entry.TrackObservationId, entry.Position)).ToListAsync();

    private static PlatformApiException IncompleteConfirmationPlaylist()
        => new("incomplete_playlist", "The provider returned an incomplete playlist.", 503);
}
