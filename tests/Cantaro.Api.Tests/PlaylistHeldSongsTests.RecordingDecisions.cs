using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistHeldSongsTests
{
    [Theory]
    [InlineData("spotify")]
    [InlineData("youtube")]
    public async Task AcceptsAndUndoesExactRecordingWhileKeepingBothEntriesProtected(string service)
    {
        await using var fixture = await Fixture.CreateAsync(service);
        await AssertKeepAndUndoAsync(fixture);
    }

    [PostgresFact]
    public async Task PostgresPersistsAndUndoesRecordingChoice()
    {
        await using var fixture = await Fixture.CreateAsync("spotify", postgres: true);
        await AssertKeepAndUndoAsync(fixture);
    }

    private static async Task AssertKeepAndUndoAsync(Fixture fixture)
    {
        var (entry, companion, candidate, _) = await AddReviewAsync(fixture);
        fixture.Link.LastSyncStatus = "error";
        fixture.Link.LastError = "One recording needs review.";
        await fixture.Db.SaveChangesAsync();
        var link = await fixture.GetLinkAsync();
        var generation = await fixture.Db.PlaylistSourceSnapshots.Select(snapshot => snapshot.Generation).SingleAsync();
        var song = Assert.Single(link.HeldSongs!);
        Assert.NotNull(song.PreviewToken);
        Assert.Null(song.Decision);
        Assert.Equal(song.Reason, link.IssueCode);
        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, generation, default));
        var keptStatus = Assert.Single((await DecideAsync(fixture, song, "keep")).Links);
        var kept = Assert.Single(keptStatus.HeldSongs!);
        Assert.Equal("keep", kept.Decision);
        Assert.NotNull(kept.PreviewToken);
        Assert.NotEqual(song.PreviewToken, kept.PreviewToken);
        Assert.Null(keptStatus.IssueCode);
        Assert.Null(keptStatus.LastError);
        Assert.Equal(link.UnresolvedCount, keptStatus.UnresolvedCount);
        Assert.Equal(entry.Id, Assert.Single(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, generation, default)));
        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, Guid.NewGuid(), default));

        var (_, protection) = await PlaylistRecordingProtection.LoadAsync(fixture.Db, UserId, fixture.Playlist.Id, default);
        Assert.True(protection.Includes(entry.Id, entry.TrackId));
        Assert.True(protection.Includes(companion.Id, candidate.Id));
        Assert.Equal(2, await fixture.Db.PlaylistEntries.CountAsync());
        Assert.Equal("{}", await fixture.Db.ServicePlaylistMappings.Select(item => item.BaselineJson).SingleAsync());
        Assert.Equal(song.Reason, await fixture.Db.PlaylistSourceOccurrences.Select(slot => slot.IssueCode).SingleAsync());

        await AssertStaleAsync(DecideAsync(fixture, song, "keep"));
        var reverted = Assert.Single(Assert.Single((await DecideAsync(fixture, kept, "undo")).Links).HeldSongs!);
        Assert.Null(reverted.Decision);
        Assert.NotNull(reverted.PreviewToken);
        Assert.NotEqual(song.PreviewToken, reverted.PreviewToken);
        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, generation, default));
        await AssertStaleAsync(DecideAsync(fixture, song, "keep"));
        await AssertStaleAsync(DecideAsync(fixture, kept, "undo"));
    }

    [Fact]
    public async Task RefreshesPreviewOnNewReadAndOnlyPersistsChoiceForSameRecordingAndOccurrence()
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var (entry, companion, candidate, slot) = await AddReviewAsync(fixture);
        var first = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        await DecideAsync(fixture, first, "keep");
        var oldUndo = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        var initialGeneration = await fixture.Db.PlaylistSourceSnapshots.Select(snapshot => snapshot.Generation).SingleAsync();

        fixture.Account.TokenVersion++;
        entry.Position = 2;
        await fixture.Db.SaveChangesAsync();
        Assert.Null((await fixture.GetLinkAsync()).HeldSongs);
        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, initialGeneration, default));

        var movedGeneration = await ClassifyReadAsync(fixture, entry, candidate.Id, slot.RemoteItemId!, heldPosition: 1);
        var moved = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        Assert.Equal(1, moved.Position);
        Assert.Equal(2, moved.LocalPosition);
        Assert.Equal("keep", moved.Decision);
        Assert.Equal(companion.Id, moved.OtherEntryId);
        Assert.Equal(entry.Id, Assert.Single(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, movedGeneration, default)));
        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, initialGeneration, default));
        Assert.NotEqual(oldUndo.PreviewToken, moved.PreviewToken);
        await AssertStaleAsync(DecideAsync(fixture, oldUndo, "undo"));

        var replacedGeneration = await ClassifyReadAsync(fixture, entry, candidate.Id, "replacement-playlist-item", heldPosition: 1);
        var replaced = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        Assert.Null(replaced.Decision);
        Assert.NotNull(replaced.PreviewToken);
        Assert.Empty(await fixture.Db.PlaylistRecordingDecisions.AsNoTracking().ToArrayAsync());
        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, replacedGeneration, default));
        await AssertStaleAsync(DecideAsync(fixture, moved, "undo"));

        await ClassifyReadAsync(fixture, entry, candidate.Id, slot.RemoteItemId!, heldPosition: 0);
        Assert.Null(Assert.Single((await fixture.GetLinkAsync()).HeldSongs!).Decision);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("catalog")]
    [InlineData("candidate")]
    [InlineData("companion")]
    [InlineData("new copy")]
    [InlineData("unclassified generation")]
    public async Task RejectsAcceptedDecisionWhenCurrentScopeOrEvidenceChanges(string change)
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var (entry, companion, _, slot) = await AddReviewAsync(fixture);
        var song = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        var kept = Assert.Single(Assert.Single((await DecideAsync(fixture, song, "keep")).Links).HeldSongs!);
        var snapshot = await fixture.Db.PlaylistSourceSnapshots.SingleAsync();
        Assert.Equal(entry.Id, Assert.Single(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, snapshot.Generation, default)));

        switch (change)
        {
            case "account":
                fixture.Account.ExternalAccountId = snapshot.ExternalAccountId = fixture.Link.ExternalAccountId = "new-account";
                break;
            case "catalog":
                var newlyAssigned = fixture.AddTrackWithPublicFacts("Another recording", "Artist", service: "youtube");
                var catalog = await fixture.Db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == YouTubeVideoId);
                catalog.TrackId = newlyAssigned.Id;
                break;
            case "candidate":
                var otherCandidate = fixture.AddTrackWithPublicFacts("Different recording", "Artist", service: "youtube");
                slot.CandidateTrackId = otherCandidate.Id;
                fixture.Db.TrackObservations.Local.Single().TrackId = otherCandidate.Id;
                companion.TrackId = otherCandidate.Id;
                break;
            case "companion":
                fixture.Db.PlaylistEntries.Remove(companion);
                var recording = await fixture.Db.Tracks.SingleAsync(track => track.Id == slot.CandidateTrackId);
                fixture.AddEntry(fixture.Playlist, 2, recording);
                break;
            case "new copy":
                snapshot.OccurrenceCount++;
                var copy = fixture.AddOccurrence(1, null, YouTubeVideoId, issue: null);
                copy.RemoteItemId = "new-playlist-item";
                break;
            case "unclassified generation":
                snapshot.IsClassified = false;
                break;
        }
        await fixture.Db.SaveChangesAsync();

        Assert.Empty(await PlaylistHeldSongs.AcceptedAsync(fixture.Db, fixture.Link, snapshot.Generation, default));
        Assert.Null(Assert.Single((await fixture.GetLinkAsync()).HeldSongs!).Decision);
        await AssertStaleAsync(DecideAsync(fixture, kept, "undo"));
    }

    [Fact]
    public async Task RejectsAStaleCandidateAndNeverBindsAnotherOwnersEntry()
    {
        await using var fixture = await Fixture.CreateAsync("spotify");
        var (entry, _, _, slot) = await AddReviewAsync(fixture);
        var song = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        var foreign = fixture.AddEntry(fixture.AddPlaylist(OtherUserId), 0);
        await fixture.Db.SaveChangesAsync();

        var denied = await Assert.ThrowsAsync<PlatformApiException>(() => fixture.Lifecycle.DecideRecordingAsync(
            OtherUserId, fixture.Playlist.Id, fixture.Link.Id, entry.Id, song.PreviewToken!, "keep", default));
        Assert.Equal(404, denied.StatusCode);
        await AssertStaleAsync(DecideAsync(fixture, song with { EntryId = foreign.Id }, "keep"));

        var different = fixture.AddTrackWithPublicFacts("Different recording", "Different artist");
        var catalog = await fixture.Db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == SpotifyTrackId);
        catalog.TrackId = different.Id;
        await fixture.Db.SaveChangesAsync();
        Assert.Null(Assert.Single((await fixture.GetLinkAsync()).HeldSongs!).PreviewToken);
        await AssertStaleAsync(DecideAsync(fixture, song, "keep"));

        slot.CandidateTrackId = different.Id;
        await fixture.Db.SaveChangesAsync();
        var current = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        Assert.NotNull(current.PreviewToken);
        await AssertStaleAsync(DecideAsync(fixture, song, "keep"));
        Assert.Empty(await fixture.Db.PlaylistRecordingDecisions.ToArrayAsync());
    }

    [Fact]
    public async Task SuppressesReviewForUnclassifiedReadOrAmbiguousCompanion()
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var (_, _, candidate, _) = await AddReviewAsync(fixture);
        var first = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        var snapshot = await fixture.Db.PlaylistSourceSnapshots.SingleAsync();
        snapshot.IsClassified = false;
        await fixture.Db.SaveChangesAsync();

        Assert.Null(Assert.Single((await fixture.GetLinkAsync()).HeldSongs!).PreviewToken);
        await AssertStaleAsync(DecideAsync(fixture, first, "keep"));

        snapshot.IsClassified = true;
        fixture.AddEntry(fixture.Playlist, 2, candidate);
        await fixture.Db.SaveChangesAsync();
        Assert.Null(Assert.Single((await fixture.GetLinkAsync()).HeldSongs!).PreviewToken);
        await AssertStaleAsync(DecideAsync(fixture, first, "keep"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetiringAndReattachingSameMappingClearsChoiceAndInvalidatesPreviousButtons(bool sqlite)
    {
        await using var fixture = await Fixture.CreateAsync("youtube", sqlite);
        var (entry, _, candidate, slot) = await AddReviewAsync(fixture);
        var before = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        var kept = Assert.Single(Assert.Single((await DecideAsync(fixture, before, "keep")).Links).HeldSongs!);

        await fixture.Lifecycle.UnlinkAsync(UserId, fixture.Playlist.Id, fixture.Link.Id, false, false, default);
        Assert.Empty(await fixture.Db.PlaylistRecordingDecisions.AsNoTracking().ToArrayAsync());
        fixture.Db.ChangeTracker.Clear();
        var mapping = await fixture.Db.ServicePlaylistMappings.SingleAsync();
        mapping.State = "active";
        await fixture.Db.SaveChangesAsync();
        await ClassifyReadAsync(fixture, entry, candidate.Id, slot.RemoteItemId!, heldPosition: 0);

        var reattached = Assert.Single((await fixture.GetLinkAsync()).HeldSongs!);
        Assert.Null(reattached.Decision);
        Assert.NotNull(reattached.PreviewToken);
        await AssertStaleAsync(DecideAsync(fixture, kept, "undo"));
        await AssertStaleAsync(DecideAsync(fixture, before, "keep"));
    }

    private static Task<PlaylistSyncStatus> DecideAsync(Fixture fixture, PlaylistHeldSong song, string decision)
        => fixture.Lifecycle.DecideRecordingAsync(UserId, fixture.Playlist.Id, fixture.Link.Id,
            song.EntryId, song.PreviewToken!, decision, default);

    private static async Task AssertStaleAsync(Task<PlaylistSyncStatus> request)
    {
        var ex = await Assert.ThrowsAsync<PlatformApiException>(() => request);
        Assert.Equal(("recording_preview_changed", 409), (ex.Code, ex.StatusCode));
        Assert.Contains("Refresh", ex.Message);
    }

    private static async Task<(PlaylistEntry Entry, PlaylistEntry Companion, Track Candidate, PlaylistSourceOccurrence Slot)> AddReviewAsync(Fixture fixture)
    {
        var service = fixture.Link.Service;
        var spotify = service == "spotify";
        var reason = spotify ? PlaylistSyncIssue.RecordingConflict : PlaylistSyncIssue.DuplicateMatch;
        var externalId = spotify ? SpotifyTrackId : YouTubeVideoId;
        var saved = spotify ? fixture.AddTrackWithPublicFacts("Saved recording", "Artist") : null;
        var candidate = fixture.AddTrackWithPublicFacts("Candidate recording", "Artist", service: service, externalId: externalId);
        var entry = fixture.AddEntry(fixture.Playlist, 0, saved, privateTitle: "Video", externalId: externalId);
        var companion = fixture.AddEntry(fixture.Playlist, 1, candidate);
        var observation = fixture.Db.TrackObservations.Local.Single();
        observation.MatchStatus = TrackMatchingStatuses.Matched;
        observation.TrackId = (saved ?? candidate).Id;
        if (spotify) ObservationInput.SetPublic(observation,
            fixture.Db.ProviderCatalogItems.Local.Single(item => item.ExternalId == externalId));
        fixture.Link.LastSyncStatus = "partial";
        fixture.Link.LastSyncIssueCode = reason;
        fixture.AddSnapshot(1);
        var slot = fixture.AddOccurrence(0, entry, externalId, reason, candidate);
        if (!spotify) slot.RemoteItemId = "exact-playlist-item";
        await fixture.Db.SaveChangesAsync();
        return (entry, companion, candidate, slot);
    }

    private static async Task<Guid> ClassifyReadAsync(Fixture fixture, PlaylistEntry entry, Guid candidate, string remoteId, int heldPosition)
    {
        var link = await fixture.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        var account = new PlaylistReadAccount(new(UserId, fixture.Account.Id, link.ExternalAccountId), link.Service,
            link.ExternalAccountId, fixture.Account.TokenVersion);
        var receipt = new PlaylistSyncItem(null, entry.TrackObservationId, YouTubeVideoId, link.Service,
            PlaylistDestinationBinding.From(link, entry) with { ObservationTrackId = null }) { RemoteItemId = remoteId };
        var scope = new PlaylistReadScope(UserId, fixture.Account.Id, link.ExternalAccountId, link.Service, link.ServicePlaylistId, null)
        {
            Held = new(receipt, PlaylistSyncIssue.DuplicateMatch, candidate)
        };
        var otherPosition = heldPosition == 0 ? 1 : 0;
        var held = new PlaylistRemoteTrack(YouTubeVideoId, null, entry.TrackObservationId, "Video", heldPosition,
            ReadScope: scope, RemoteItemId: remoteId);
        var other = new PlaylistRemoteTrack("123456789AB", candidate, null, "Candidate", otherPosition,
            RemoteItemId: "another-playlist-item");
        var snapshot = new PlaylistRemoteSnapshot(link.ServicePlaylistId, "Playlist", heldPosition == 0 ? [held, other] : [other, held]);
        var generation = await PlaylistMembershipStore.PublishAsync(fixture.Db, link, account, snapshot, DateTimeOffset.UtcNow, default);
        await PlaylistMembershipStore.ClassifyAsync(fixture.Db, link, account, generation, snapshot, default);
        return generation;
    }
}
