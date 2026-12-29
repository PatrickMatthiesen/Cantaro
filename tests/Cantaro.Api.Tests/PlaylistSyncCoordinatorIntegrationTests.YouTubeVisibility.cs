using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistSyncCoordinatorIntegrationTests
{
    private const string CreatedYouTubePlaylistId = "youtube-created";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatedYouTubePlaylist_FirstReadMissPersistsEmptyBaselineAndScheduledRetryPopulatesOnce(
        bool automatic)
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateYouTubeVisibilityScenarioAsync(clock, automatic);
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: automatic, clock: clock);
        var youtube = scenario.Provider("youtube");
        var writer = scenario.Writer("youtube");
        var reads = new List<(PlatformAccountContext Account, string PlaylistId)>();
        ServicePlaylistMapping? savedAtFirstRead = null;
        youtube.BeforeRead = async (account, playlistId) =>
        {
            reads.Add((account, playlistId));
            if (reads.Count != 1) return;
            savedAtFirstRead = await ReadOnlyYouTubeLinkAsync(scenario);
            throw YouTubePlaylistUnavailable();
        };

        if (automatic)
            Assert.True(await scheduler.ProcessNextAsync(default));
        else
            await scenario.Coordinator.CreateLinkAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        Assert.NotNull(savedAtFirstRead);
        Assert.Equal("active", savedAtFirstRead.State);
        Assert.Equal(CreatedYouTubePlaylistId, savedAtFirstRead.ServicePlaylistId);
        Assert.Equal(scenario.Playlist.Name, savedAtFirstRead.BaselineName);
        Assert.Empty(PlaylistSyncBaseline.Parse(savedAtFirstRead.BaselineJson)!.Items);

        var pending = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.Equal(savedAtFirstRead.Id, pending.Id);
        AssertAwaitingYouTubePlaylist(pending);
        Assert.Equal(savedAtFirstRead.BaselineJson, pending.BaselineJson);
        Assert.Equal(clock.GetUtcNow().AddSeconds(1), pending.NextAttemptAt);
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Single(reads);
        Assert.Equal(1, writer.CreateCount);
        Assert.Equal(0, writer.ReconcileCount);
        Assert.Empty(youtube.Items);
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync());

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await scheduler.ProcessNextAsync(default));

        var synced = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.Equal(pending.Id, synced.Id);
        Assert.Equal(CreatedYouTubePlaylistId, synced.ServicePlaylistId);
        Assert.Equal("active", synced.State);
        Assert.Equal("success", synced.LastSyncStatus);
        Assert.Null(synced.LastSyncIssueCode);
        Assert.Null(synced.LastError);
        Assert.Null(synced.NextAttemptAt);
        Assert.Null(synced.PendingWriteJson);
        Assert.Equal(["A", "B"], (await PlaylistReceiptStore.ReadAsync(scenario.Db, synced, default))!
            .Items.Select(item => item.ExternalId));

        Assert.False(await scheduler.ProcessNextAsync(default));
        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        var destination = (new PlatformAccountContext(scenario.Playlist.UserId, 7, "youtube-owner"), CreatedYouTubePlaylistId);
        Assert.All(reads, read => Assert.Equal(destination, read));
        Assert.NotNull(writer.ReconcileDestination);
        Assert.Equal(destination, writer.ReconcileDestination.Value);
        Assert.Equal(1, writer.CreateCount);
        Assert.Equal(1, writer.ReconcileCount);
        Assert.Equal(0, youtube.RenameCount);
        Assert.Equal(["A", "B"], youtube.Items);
        Assert.Equal(["A", "B"], await scenario.CanonicalIdsAsync());
    }

    [Fact]
    public async Task CreatedYouTubePlaylist_PersistentReadMissBecomesMissingOnFifthFailedRead()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateYouTubeVisibilityScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var youtube = scenario.Provider("youtube");
        youtube.BeforeRead = (_, _) => throw YouTubePlaylistUnavailable();
        var expiresAt = clock.GetUtcNow().AddMinutes(2);

        await scenario.Coordinator.CreateLinkAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        var pending = await ReadOnlyYouTubeLinkAsync(scenario);
        for (var failedReads = 1; failedReads < 5; failedReads++)
        {
            Assert.Equal(failedReads, youtube.ReadCount);
            AssertAwaitingYouTubePlaylist(pending);
            var due = pending.NextAttemptAt!.Value;
            Assert.True(due > clock.GetUtcNow());
            Assert.True(due < expiresAt);
            clock.SetUtcNow(due);
            Assert.True(await scheduler.ProcessNextAsync(default));
            pending = await ReadOnlyYouTubeLinkAsync(scenario);
        }

        Assert.Equal(5, youtube.ReadCount);
        AssertMissingYouTubePlaylist(pending, CreatedYouTubePlaylistId);
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Empty(youtube.Items);
        Assert.Equal(["A", "B"], await scenario.CanonicalIdsAsync());
    }

    [Fact]
    public async Task CreatedYouTubePlaylist_PersistentReadMissBecomesMissingAtTwoMinutes()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateYouTubeVisibilityScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var youtube = scenario.Provider("youtube");
        youtube.BeforeRead = (_, _) => throw YouTubePlaylistUnavailable();

        await scenario.Coordinator.CreateLinkAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        AssertAwaitingYouTubePlaylist(await ReadOnlyYouTubeLinkAsync(scenario));
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(await scheduler.ProcessNextAsync(default));

        AssertMissingYouTubePlaylist(await ReadOnlyYouTubeLinkAsync(scenario), CreatedYouTubePlaylistId);
        Assert.InRange(youtube.ReadCount, 1, 2);
        Assert.False(await scheduler.ProcessNextAsync(default));
        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Empty(youtube.Items);
    }

    [Fact]
    public async Task CreatedYouTubePlaylist_ScheduledRetrySkipsReplacementAccount()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateYouTubeVisibilityScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var youtube = scenario.Provider("youtube");
        youtube.BeforeRead = (_, _) => throw YouTubePlaylistUnavailable();

        await scenario.Coordinator.CreateLinkAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        var pending = await ReadOnlyYouTubeLinkAsync(scenario);
        AssertAwaitingYouTubePlaylist(pending);
        var account = await scenario.Db.ConnectedServiceAccounts.SingleAsync(item => item.Service == "youtube");
        account.ExternalAccountId = "different-youtube-owner";
        await scenario.SaveAsync();
        youtube.BeforeRead = null;

        clock.SetUtcNow(pending.NextAttemptAt!.Value);
        Assert.False(await scheduler.ProcessNextAsync(default));

        var saved = await ReadOnlyYouTubeLinkAsync(scenario);
        Assert.Equal(pending.Id, saved.Id);
        Assert.Equal("youtube-owner", saved.ExternalAccountId);
        Assert.Equal(CreatedYouTubePlaylistId, saved.ServicePlaylistId);
        Assert.Equal(1, youtube.ReadCount);
        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Empty(youtube.Items);
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync());
    }

    [Fact]
    public async Task CreatedYouTubePlaylist_ScheduledRetryRequiresExactPlaylistAtWritePreflight()
    {
        var clock = new FakeTimeProvider();
        await using var scenario = await CreateYouTubeVisibilityScenarioAsync(clock);
        using var services = SchedulerServices(scenario);
        var scheduler = Scheduler(services, enabled: true, automaticEnabled: false, clock: clock);
        var youtube = scenario.Provider("youtube");
        youtube.BeforeRead = (_, _) => throw YouTubePlaylistUnavailable();

        await scenario.Coordinator.CreateLinkAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);
        var pending = await ReadOnlyYouTubeLinkAsync(scenario);
        AssertAwaitingYouTubePlaylist(pending);

        // The due read finds the playlist, but preflight metadata has no exact ID.
        youtube.BeforeRead = (_, _) => youtube.ReadCount == 2 ? Task.CompletedTask : throw YouTubePlaylistUnavailable();
        clock.SetUtcNow(pending.NextAttemptAt!.Value);
        Assert.True(await scheduler.ProcessNextAsync(default));

        Assert.Equal(3, youtube.ReadCount);
        AssertMissingYouTubePlaylist(await ReadOnlyYouTubeLinkAsync(scenario), CreatedYouTubePlaylistId);
        Assert.Equal(1, scenario.Writer("youtube").CreateCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Empty(youtube.Items);
        Assert.False(await scenario.Db.PlaylistExportAttempts.AnyAsync());
        Assert.Equal(["A", "B"], await scenario.CanonicalIdsAsync());
    }

    [Fact]
    public async Task ExistingYouTubePlaylist_SameReadMissBecomesMissingImmediately()
    {
        await using var scenario = await Scenario.CreateAsync(["A"]);
        scenario.Link("youtube", ["A"]);
        await scenario.SaveAsync();
        var youtube = scenario.Provider("youtube");
        youtube.BeforeRead = (_, _) => throw YouTubePlaylistUnavailable();

        await scenario.Coordinator.RunAsync(scenario.Playlist.UserId, scenario.Playlist.Id, "youtube", default);

        AssertMissingYouTubePlaylist(await ReadOnlyYouTubeLinkAsync(scenario), "youtube-playlist");
        Assert.Equal(1, youtube.ReadCount);
        Assert.Equal(0, scenario.Writer("youtube").CreateCount);
        Assert.Equal(0, scenario.Writer("youtube").ReconcileCount);
        Assert.Equal(["A"], youtube.Items);
        Assert.Equal(["A"], await scenario.CanonicalIdsAsync());
    }

    private static async Task<Scenario> CreateYouTubeVisibilityScenarioAsync(FakeTimeProvider clock, bool automatic = false)
    {
        var scenario = await Scenario.CreateAsync(["A", "B"], clock);
        scenario.Playlist.SyncEnabled = automatic;
        if (!automatic) scenario.Playlist.NextSyncAt = null;
        var spotify = await scenario.Db.ConnectedServiceAccounts.SingleAsync(item => item.Service == "spotify");
        spotify.ConnectionState = "disconnected";
        await scenario.SaveAsync();
        return scenario;
    }

    private static Task<ServicePlaylistMapping> ReadOnlyYouTubeLinkAsync(Scenario scenario)
        => scenario.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();

    private static void AssertAwaitingYouTubePlaylist(ServicePlaylistMapping link)
    {
        Assert.Equal("active", link.State);
        Assert.Equal("pending", link.LastSyncStatus);
        Assert.Equal("awaiting_playlist", link.LastSyncIssueCode);
        Assert.Null(link.LastError);
        Assert.NotNull(link.NextAttemptAt);
    }

    private static void AssertMissingYouTubePlaylist(ServicePlaylistMapping link, string playlistId)
    {
        Assert.Equal(playlistId, link.ServicePlaylistId);
        Assert.Equal("missing", link.State);
        Assert.NotEqual("awaiting_playlist", link.LastSyncIssueCode);
        Assert.Null(link.NextAttemptAt);
    }

    private static PlatformApiException YouTubePlaylistUnavailable()
        => new("youtube_playlist_unavailable", "YouTube could not find the requested playlist or item.", 404);
}
