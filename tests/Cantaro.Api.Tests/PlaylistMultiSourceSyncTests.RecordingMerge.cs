using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(false, true, true)]
    public async Task SyncAfterYouTubeRecordingMergePreservesBothCopiesAndOrderReview(
        bool recovery, bool allowDuplicates, bool repeatBeforeSurvivor = false)
    {
        await using var scenario = await Scenario.CreateAsync(youtubeRecovery: recovery, slotWriters: true);
        var (scope, youtube, spotify) = (scenario.Scope, scenario.YouTube, scenario.Spotify);
        var held = scenario.OriginalEntries[DuplicatePosition];
        var survivor = scenario.OriginalEntries[DuplicateCandidatePosition];
        var otherVideo = ExternalId("youtube", DuplicateCandidatePosition);
        // Only the held video belongs to YouTube. The surviving row already belongs to Spotify.
        youtube.RemoveFromProvider(otherVideo);
        await using (var db = scope.NewContext())
        {
            (await db.Playlists.SingleAsync()).AllowDuplicateTracks = allowDuplicates;
            var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == youtube.Link.Id);
            var baseline = PlaylistReceiptStore.Header(link)!;
            link.BaselineJson = (baseline with
            {
                ProviderRevision = youtube.Remote.Revision,
                Items = baseline.Items.Where(item => item.ExternalId != otherVideo).ToList(),
                YouTubeLocalOrder = baseline.YouTubeLocalOrder?.Where(video => video != otherVideo).ToArray()
            }).Serialize();
            await db.SaveChangesAsync();
        }

        if (!recovery)
        {
            // The later copy of an earlier video must not shift the merge position.
            youtube.AddFromProvider(new()
            {
                SourceType = "youtube", ExternalId = ExternalId("youtube", DuplicatePosition - 4),
                MatchStatus = TrackMatchingStatuses.Pending
            }, repeatBeforeSurvivor ? DuplicatePosition - 3 : null);
        }

        var youtubeBefore = youtube.Remote;
        var spotifyBefore = spotify.Remote;
        await scenario.RunAsync();
        AssertNoWrites(youtube, youtubeBefore);
        var beforeMerge = await scenario.EntriesAsync();
        if (allowDuplicates)
        {
            var index = repeatBeforeSurvivor ? DuplicatePosition - 3 : beforeMerge.Length - 1;
            Assert.Equal(scenario.OriginalEntries[DuplicatePosition - 4].TrackId, beforeMerge[index].TrackId);
            Assert.Equal(scenario.OriginalEntries, beforeMerge.Where((_, i) => i != index)
                .Select((entry, position) => entry with { Position = position }));
        }
        else Assert.Equal(scenario.OriginalEntries, beforeMerge);
        if (!recovery)
        {
            // A song imported independently between the two entries has
            // recording identity but no outbound destination binding.
            await using var db = scope.NewContext();
            var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == youtube.Link.Id);
            var saved = (await PlaylistReceiptStore.ReadAsync(db, link, default))!;
            var baseline = saved with { Items = [.. saved.Items] };
            var index = baseline.Items.FindIndex(item => item.ExternalId == ExternalId("youtube", DuplicatePosition + 1));
            baseline.Items[index] = baseline.Items[index] with { DestinationBinding = null };
            await PlaylistReceiptStore.StageAsync(db, link, baseline, default);
            await db.SaveChangesAsync();
        }
        var spotifyReceipts = (await scenario.ReceiptAsync(await scenario.MappingAsync(spotify))).Items;
        var orderBefore = (await scenario.ReceiptAsync(await scenario.MappingAsync(youtube))).YouTubeLocalOrder;
        await using (var db = scope.NewContext())
        {
            var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [spotify, youtube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            var status = await lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default);
            var link = Assert.Single(status.Links, item => item.Service == "youtube");
            var song = Assert.Single(link.HeldSongs!);
            Assert.Equal(held.Id, song.EntryId);
            Assert.Equal(survivor.Id, song.OtherEntryId);
            Assert.True(song.CanMerge);
            var result = await lifecycle.DecideRecordingAsync(scope.UserId, scope.Playlist.Id, youtube.Link.Id,
                song.EntryId, Assert.IsType<string>(song.PreviewToken), "merge", default);
            var resolved = Assert.Single(result.Links, item => item.Service == "youtube");
            Assert.Null(resolved.HeldSongs);
            Assert.Equal(recovery, resolved.OrderComparison is not null);
        }

        await scenario.RunAsync();

        AssertNoWrites(youtube, youtubeBefore);
        AssertNoWrites(spotify, spotifyBefore);
        Assert.Empty(Assert.IsType<SlotSource>(youtube).Edits);
        Assert.Empty(Assert.IsType<SlotSource>(spotify).Edits);
        var entries = await scenario.EntriesAsync();
        Assert.Equal(beforeMerge.Where(entry => entry.Id != held.Id)
            .Select((entry, position) => entry with { Position = position }), entries);
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
        var savedSpotify = await scenario.ReceiptAsync(await scenario.MappingAsync(spotify));
        Assert.Equal(spotifyReceipts, savedSpotify.Items);
        var savedYouTube = await scenario.ReceiptAsync(await scenario.MappingAsync(youtube));
        var receipt = Assert.Single(savedYouTube.Items, item => item.ExternalId == ExternalId("youtube", DuplicatePosition));
        Assert.Equal((survivor.Id, survivor.TrackId, survivor.ObservationId),
            (receipt.DestinationBinding!.EntryId, receipt.TrackId, receipt.ObservationId));
        Assert.Equal(youtubeBefore.Tracks.Select(slot => slot.RemoteItemId), savedYouTube.Items.Select(item => item.RemoteItemId));
        Assert.Equal(recovery, savedYouTube.OrderConflict);
        if (!recovery) return;
        Assert.Equal(YouTubeRecoveryMode.KeepOrder, savedYouTube.YouTubeRecovery);
        Assert.Equal(orderBefore, savedYouTube.YouTubeLocalOrder);
        Assert.Contains(scenario.OriginalEntries[ProtectedOmittedPosition].ObservationId!.Value, savedYouTube.ProtectedYouTubeObservations!);
    }
}
