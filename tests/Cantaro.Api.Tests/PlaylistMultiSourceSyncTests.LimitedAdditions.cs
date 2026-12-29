using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [Fact]
    public async Task Sync_DefersAnIntentionalYouTubeRepeatWhileApplyingIndependentAdds()
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true, cleanMembership: true);
        var youtube = Assert.IsType<SlotSource>(scenario.YouTube);
        var original = scenario.OriginalEntries[0];
        var videoId = ExternalId("youtube", original.Position);
        await HoldSpotifyRecordingAsync(scenario);
        var before = youtube.Remote;
        var synchronized = await scenario.MappingAsync(youtube);
        Assert.Equal("success", synchronized.LastSyncStatus);

        await using (var db = scenario.Scope.NewContext())
        {
            (await db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
            await db.SaveChangesAsync();
            Assert.True(await new MusicLibraryQueryService(db).AddCanonicalSongToPlaylistAsync(original.TrackId!.Value,
                scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));
        }
        var copy = Assert.Single(await scenario.EntriesAsync(), entry => entry.TrackId == original.TrackId && entry.Id != original.Id);
        var song = await scenario.AddSongAsync(OriginalCount, "spotify", addLocally: true);
        var revision = await scenario.LocalRevisionAsync();

        await scenario.RunAsync("youtube");

        AssertAppend(youtube, before, song);
        Assert.Empty(youtube.Edits);
        var partial = await scenario.MappingAsync(youtube);
        Assert.Equal(("partial", PlaylistSyncIssue.LinkedRecordingConflict, synchronized.CanonicalRevision),
            (partial.LastSyncStatus, partial.LastSyncIssueCode, partial.CanonicalRevision));
        Assert.Null(partial.NextAttemptAt);
        Assert.Null(partial.PendingWriteJson);
        var receipt = Assert.Single((await scenario.ReceiptAsync(partial)).Items, item => item.ExternalId == videoId);
        Assert.Equal((original.Id, before.Tracks[0].RemoteItemId), (receipt.DestinationBinding!.EntryId, receipt.RemoteItemId));
        Assert.Contains(await scenario.EntriesAsync(), entry => entry == copy);

        await using (var db = scenario.Scope.NewContext())
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(copy.Id,
                scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));
        Assert.True(await scenario.LocalRevisionAsync() > revision);

        await scenario.RunAsync("youtube");

        var complete = await scenario.MappingAsync(youtube);
        Assert.Equal(("success", null, await scenario.LocalRevisionAsync()),
            (complete.LastSyncStatus, complete.LastSyncIssueCode, complete.CanonicalRevision));
        Assert.Single(youtube.Appends);
        Assert.Empty(youtube.Edits);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SyncNow_ContinuesAfterALimitedYouTubeAppendOnlyWhenPlacementIsNeeded(bool interior, bool privateVideo)
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true, cleanMembership: true);
        var youtube = Assert.IsType<SlotSource>(scenario.YouTube);
        await HoldSpotifyRecordingAsync(scenario);
        await SetPlaylistSyncEnabledAsync(scenario, enabled: false);
        if (privateVideo)
        {
            var first = youtube.Remote.Tracks[0];
            youtube.SetSlotAvailability(first.RemoteItemId!, first.ExternalId, isAvailable: false);
        }
        var synchronized = await scenario.MappingAsync(youtube);
        var before = youtube.Remote;
        var originalIds = before.Tracks.Select(slot => slot.ExternalId).ToList();
        var song = await scenario.AddSongAsync(OriginalCount, "spotify");
        scenario.Spotify.AddFromProvider(song);
        var position = interior ? 10 : OriginalCount;
        if (interior) scenario.Spotify.MoveFromProvider(song.ExternalId, position);
        await scenario.RunAsync("spotify");
        var imported = Assert.Single(await scenario.EntriesAsync(), entry => entry.TrackId == song.TrackId);
        Assert.Equal(position, imported.Position);

        await using (var db = scenario.Scope.NewContext())
            await scenario.Coordinator(db).RequestLinkSyncAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id, "youtube", default);
        await using var services = CreateSchedulerServices(scenario);
        using var scheduler = CreateScheduler(services, automaticEnabled: false);
        Assert.True(await scheduler.ProcessNextAsync(default));

        AssertAppend(youtube, before, song);
        Assert.Empty(youtube.Edits);
        var afterAppend = await scenario.MappingAsync(youtube);
        Assert.False(afterAppend.AutomaticAttempt);
        if (interior)
        {
            Assert.Equal(("pending", synchronized.CanonicalRevision), (afterAppend.LastSyncStatus, afterAppend.CanonicalRevision));
            Assert.NotNull(afterAppend.NextAttemptAt);
            await SetYouTubeAttemptTimeAsync(scenario, DateTimeOffset.UtcNow.AddMinutes(-1));
            Assert.True(await scheduler.ProcessNextAsync(default));
            var edit = Assert.Single(youtube.Edits);
            Assert.Equal((ExternalId("youtube", OriginalCount), (int?)position), (edit.Target.ExternalId, edit.MoveTo));
        }
        Assert.False(await scheduler.ProcessNextAsync(default));

        originalIds.Insert(position, ExternalId("youtube", OriginalCount));
        Assert.Equal(originalIds, youtube.Remote.Tracks.Select(slot => slot.ExternalId));
        Assert.Equal(before.Tracks[0].RemoteItemId, youtube.Remote.Tracks[0].RemoteItemId);
        var complete = await scenario.MappingAsync(youtube);
        Assert.Equal(("success", null, await scenario.LocalRevisionAsync()),
            (complete.LastSyncStatus, complete.LastSyncIssueCode, complete.CanonicalRevision));
        Assert.Null(complete.NextAttemptAt);
        Assert.Single(youtube.Appends);
        Assert.Empty(youtube.UnexpectedOperations);
    }

    private static async Task HoldSpotifyRecordingAsync(Scenario scenario)
    {
        var held = scenario.OriginalEntries[1];
        var candidate = scenario.OriginalEntries[2];
        await using (var db = scenario.Scope.NewContext())
        {
            var externalId = ExternalId("spotify", held.Position);
            var catalog = await db.ProviderCatalogItems.SingleAsync(item => item.SourceType == "spotify" && item.ExternalId == externalId);
            CatalogFixture.Associate(catalog, candidate.TrackId);
            await db.SaveChangesAsync();
        }
        await scenario.RunAsync();
        var hold = Assert.Single(await scenario.OccurrencesAsync(scenario.Spotify), slot => slot.IssueCode is not null);
        Assert.Equal((PlaylistSyncIssue.RecordingConflict, (Guid?)held.Id, candidate.TrackId),
            (hold.IssueCode, hold.EntryId, hold.CandidateTrackId));
    }
}
