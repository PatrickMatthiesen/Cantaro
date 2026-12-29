using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Sync_RemovesTheExactYouTubeCopyWithAnUnrelatedSpotifyHold(bool removeFirstCopy, bool unavailableDuringRemoval)
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true, cleanMembership: true);
        var youtube = Assert.IsType<SlotSource>(scenario.YouTube);
        var firstCopy = scenario.OriginalEntries[0];
        var held = scenario.OriginalEntries[1];
        var heldCandidate = scenario.OriginalEntries[2];
        var duplicate = new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = firstCopy.OwnerUserId, PlaylistId = scenario.Scope.Playlist.Id,
            TrackId = firstCopy.TrackId, TrackObservationId = firstCopy.ObservationId, Position = OriginalCount
        };
        var videoId = ExternalId("youtube", 0);
        youtube.AddFromProvider(new TrackObservation
        {
            SourceType = "youtube", ExternalId = videoId, MatchStatus = TrackMatchingStatuses.Matched
        });
        var duplicateSlot = youtube.Remote.Tracks[^1];
        await using (var db = scenario.Scope.NewContext())
        {
            (await db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
            db.PlaylistEntries.Add(duplicate);
            var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == youtube.Link.Id);
            var baseline = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, link, default));
            baseline.Items.Add(scenario.YouTubeOriginal[0] with
            {
                RemoteItemId = duplicateSlot.RemoteItemId,
                DestinationBinding = scenario.YouTubeOriginal[0].DestinationBinding! with { EntryId = duplicate.Id }
            });
            await PlaylistReceiptStore.StageAsync(db, link, baseline with { ProviderRevision = youtube.Remote.Revision }, default);
            await db.SaveChangesAsync();
        }

        await scenario.RunAsync("youtube");
        var synchronized = await scenario.MappingAsync(youtube);
        Assert.Equal("success", synchronized.LastSyncStatus);
        Assert.Equal([firstCopy.Id, duplicate.Id], (await scenario.ReceiptAsync(synchronized)).Items
            .Where(item => item.ExternalId == videoId).Select(item => item.DestinationBinding!.EntryId));
        Assert.Empty(youtube.Edits);

        await using (var db = scenario.Scope.NewContext())
        {
            var externalId = ExternalId("spotify", held.Position);
            var catalog = await db.ProviderCatalogItems.SingleAsync(item => item.SourceType == "spotify" && item.ExternalId == externalId);
            CatalogFixture.Associate(catalog, heldCandidate.TrackId);
            await db.SaveChangesAsync();
        }
        await scenario.RunAsync();
        var hold = Assert.Single(await scenario.OccurrencesAsync(scenario.Spotify), slot => slot.IssueCode is not null);
        Assert.Equal((PlaylistSyncIssue.RecordingConflict, (Guid?)held.Id, heldCandidate.TrackId),
            (hold.IssueCode, hold.EntryId, hold.CandidateTrackId));
        var noChange = await scenario.MappingAsync(youtube);
        Assert.Equal(("success", null), (noChange.LastSyncStatus, noChange.LastSyncIssueCode));
        Assert.Empty(youtube.Edits);

        var removedEntry = removeFirstCopy ? firstCopy.Id : duplicate.Id;
        var retainedEntry = removeFirstCopy ? duplicate.Id : firstCopy.Id;
        var removedSlot = removeFirstCopy ? youtube.Remote.Tracks[0] : duplicateSlot;
        var retainedSlot = removeFirstCopy ? duplicateSlot : youtube.Remote.Tracks[0];
        await using (var db = scenario.Scope.NewContext())
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(removedEntry,
                scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));

        if (unavailableDuringRemoval)
        {
            youtube.SetSlotAvailability(removedSlot.RemoteItemId!, videoId, isAvailable: false);

            await scenario.RunAsync("youtube");

            var deferred = await scenario.MappingAsync(youtube);
            Assert.Equal(("partial", PlaylistSyncIssue.LinkedRecordingConflict, noChange.CanonicalRevision),
                (deferred.LastSyncStatus, deferred.LastSyncIssueCode, deferred.CanonicalRevision));
            Assert.Null(deferred.PendingWriteJson);
            Assert.Empty(youtube.Edits);
            var evidence = Assert.Single((await scenario.ReceiptAsync(deferred)).Items,
                item => item.RemoteItemId == removedSlot.RemoteItemId);
            Assert.Equal(removedEntry, evidence.DestinationBinding!.EntryId);
            youtube.SetSlotAvailability(removedSlot.RemoteItemId!, videoId, isAvailable: true);
        }

        await scenario.RunAsync("youtube");

        var saved = await scenario.MappingAsync(youtube);
        var revision = await scenario.LocalRevisionAsync();
        Assert.True(youtube.Edits.Count == 1,
            $"Expected one YouTube edit, got {youtube.Edits.Count}. Link status was '{saved.LastSyncStatus}' "
            + $"at canonical revision {saved.CanonicalRevision} of {revision}. {saved.LastError}");
        Assert.Equal(new SlotSource.AppliedEdit(SlotIdentity(removedSlot), null), Assert.Single(youtube.Edits));
        Assert.Equal(retainedSlot.RemoteItemId, Assert.Single(youtube.Remote.Tracks, slot => slot.ExternalId == videoId).RemoteItemId);
        Assert.Equal(retainedEntry, Assert.Single(await scenario.EntriesAsync(), entry => entry.TrackId == firstCopy.TrackId).Id);
        Assert.Equal(("success", null, revision), (saved.LastSyncStatus, saved.LastSyncIssueCode, saved.CanonicalRevision));
        Assert.Null(saved.PendingWriteJson);
        var receipt = Assert.Single((await scenario.ReceiptAsync(saved)).Items, item => item.ExternalId == videoId);
        Assert.Equal((retainedEntry, retainedSlot.RemoteItemId), (receipt.DestinationBinding!.EntryId, receipt.RemoteItemId));
        Assert.Empty(youtube.Appends);
        Assert.Empty(youtube.UnexpectedOperations);
    }
}
