using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistHeldSongsTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeYouTubeRecordingKeepsBothMembershipsAndRecoveryState(bool sqlite)
    {
        await using var fixture = await Fixture.CreateAsync("youtube", sqlite);
        await AssertYouTubeMergeAsync(fixture);
    }

    [PostgresFact]
    public async Task PostgresMergeYouTubeRecordingKeepsBothMembershipsAndRecoveryState()
    {
        await using var fixture = await Fixture.CreateAsync("youtube", postgres: true);
        await AssertYouTubeMergeAsync(fixture);
    }

    private static async Task AssertYouTubeMergeAsync(Fixture fixture)
    {
        var (entry, survivor, slot, spotify, baseline) = await SeedMergeAsync(fixture);
        var revision = fixture.Playlist.SyncRevision;
        var before = await fixture.Db.PlaylistSourceSnapshots.AsNoTracking().SingleAsync();
        var spotifyJson = spotify.BaselineJson;
        var shown = Assert.Single((await YouTubeLinkAsync(fixture)).HeldSongs!);
        Assert.True(shown.CanMerge);
        Assert.Equal(survivor.Id, shown.OtherEntryId);
        Assert.False(string.IsNullOrEmpty(shown.PreviewToken));

        var status = await DecideAsync(fixture, shown, "merge");
        var youtube = Assert.Single(status.Links, link => link.Service == "youtube");
        Assert.Null(youtube.HeldSongs);
        Assert.Null(youtube.IssueCode);
        Assert.Equal("order_conflict", youtube.LastSyncStatus);
        Assert.Equal("Choose an order.", youtube.LastError);
        Assert.Equal(revision + 1, await fixture.Db.Playlists.Select(item => item.SyncRevision).SingleAsync());

        var entries = await fixture.Db.PlaylistEntries.AsNoTracking().OrderBy(item => item.Position).ToArrayAsync();
        Assert.Equal(2, entries.Length);
        Assert.Equal((survivor.Id, survivor.TrackId, survivor.TrackObservationId, 0),
            (entries[0].Id, entries[0].TrackId, entries[0].TrackObservationId, entries[0].Position));
        Assert.Equal(1, entries[1].Position);
        Assert.True(await fixture.Db.TrackObservations.AnyAsync(item => item.Id == entry.TrackObservationId));

        var after = await fixture.Db.PlaylistSourceSnapshots.AsNoTracking().SingleAsync();
        Assert.Equal((before.Generation, before.ProviderRevision, before.CompletedAt, before.OccurrenceCount, before.IsClassified),
            (after.Generation, after.ProviderRevision, after.CompletedAt, after.OccurrenceCount, after.IsClassified));
        var occurrence = await fixture.Db.PlaylistSourceOccurrences.AsNoTracking().SingleAsync();
        Assert.Equal((slot.Position, slot.ExternalId, slot.RemoteItemId, true, survivor.Id, survivor.TrackId, survivor.TrackObservationId),
            (occurrence.Position, occurrence.ExternalId, occurrence.RemoteItemId, occurrence.HasReceipt,
                occurrence.EntryId!.Value, occurrence.AcceptedTrackId, occurrence.AcceptedObservationId));
        Assert.Equal(survivor.Id, occurrence.AcceptedEntryId);
        Assert.Equal(survivor.TrackId, occurrence.AcceptedObservationTrackId);
        Assert.Null(occurrence.IssueCode);
        Assert.Null(occurrence.CandidateTrackId);

        var savedLink = await fixture.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(link => link.Id == fixture.Link.Id);
        var saved = Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(fixture.Db, savedLink, default));
        Assert.Equal(baseline.ProviderRevision, saved.ProviderRevision);
        Assert.Equal(baseline.OrderConflict, saved.OrderConflict);
        Assert.Equal(baseline.YouTubeRecovery, saved.YouTubeRecovery);
        Assert.Equal(baseline.YouTubeLocalOrder, saved.YouTubeLocalOrder);
        Assert.Equal(baseline.ProtectedYouTubeObservations, saved.ProtectedYouTubeObservations);
        Assert.Equal(baseline.DeferredRemovals, saved.DeferredRemovals);
        Assert.Null(saved.HeldRecordings);
        Assert.Equal(fixture.Link.MatchingProgressJson, savedLink.MatchingProgressJson);
        var receipt = Assert.Single(saved.Items);
        Assert.Equal((slot.ExternalId, slot.RemoteItemId, survivor.TrackId, survivor.TrackObservationId),
            (receipt.ExternalId, receipt.RemoteItemId, receipt.TrackId, receipt.ObservationId));
        Assert.Equal(PlaylistDestinationBinding.From(savedLink, survivor), receipt.DestinationBinding);
        Assert.Equal(spotifyJson, await fixture.Db.ServicePlaylistMappings.Where(link => link.Id == spotify.Id)
            .Select(link => link.BaselineJson).SingleAsync());
        await AssertStaleAsync(DecideAsync(fixture, shown, "merge"));
        await AssertStaleAsync(DecideAsync(fixture, shown, "keep"));
    }

    [Theory]
    [InlineData("pending YouTube write")]
    [InlineData("pending Spotify write")]
    [InlineData("changed generation")]
    [InlineData("changed order choice")]
    [InlineData("changed account token")]
    [InlineData("unavailable video")]
    [InlineData("ambiguous receipt")]
    [InlineData("ambiguous item ID")]
    [InlineData("ambiguous survivor")]
    [InlineData("protected survivor")]
    [InlineData("another verified video")]
    [InlineData("conflicting catalog")]
    [InlineData("conflicting manual YouTube choice")]
    public async Task MergeRejectsStaleOrUnsafeYouTubeDecisions(string change)
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        var (entry, survivor, slot, spotify, baseline) = await SeedMergeAsync(fixture, indexed: false);
        var shown = Assert.Single((await YouTubeLinkAsync(fixture)).HeldSongs!);
        Assert.True(shown.CanMerge);
        var snapshot = await fixture.Db.PlaylistSourceSnapshots.SingleAsync();

        switch (change)
        {
            case "pending YouTube write": fixture.Link.PendingWriteJson = baseline.Serialize(); break;
            case "pending Spotify write": spotify.PendingWriteJson = spotify.BaselineJson; break;
            case "changed generation": snapshot.Generation = Guid.NewGuid(); break;
            case "changed order choice": fixture.Link.BaselineJson = (baseline with { YouTubeRecovery = YouTubeRecoveryMode.AllowReorder }).Serialize(); break;
            case "changed account token": fixture.Account.TokenVersion++; break;
            case "unavailable video": slot.IsAvailable = false; break;
            case "ambiguous receipt": fixture.Link.BaselineJson = (baseline with { Items = [.. baseline.Items, .. baseline.Items] }).Serialize(); break;
            case "ambiguous item ID":
                fixture.AddOccurrence(1, null, "123456789AB", null).RemoteItemId = slot.RemoteItemId;
                snapshot.OccurrenceCount++;
                break;
            case "ambiguous survivor":
                fixture.AddEntry(fixture.Playlist, 3, await fixture.Db.Tracks.SingleAsync(track => track.Id == survivor.TrackId));
                break;
            case "protected survivor":
                fixture.Link.BaselineJson = (baseline with { ProtectedYouTubeObservations = [survivor.TrackObservationId!.Value] }).Serialize();
                break;
            case "another verified video":
                var otherTrack = fixture.AddTrackWithPublicFacts("Other video", "Artist", service: "youtube", externalId: "123456789AB");
                fixture.Db.ProviderCatalogItems.Local.Single(item => item.TrackId == otherTrack.Id).TrackId = survivor.TrackId;
                fixture.Link.MatchingProgressJson = null;
                fixture.AddOccurrence(1, null, "123456789AB", null).RemoteItemId = "other-playlist-item";
                snapshot.OccurrenceCount++;
                break;
            case "conflicting catalog":
                (await fixture.Db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == slot.ExternalId)).AssociationState = RecordingAssociationState.Conflicted;
                break;
            case "conflicting manual YouTube choice":
                fixture.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
                {
                    [survivor.Id] = PlaylistMatchingProgress.Create(fixture.Link, survivor, "123456789AB", manualConfirmation: true)
                });
                break;
        }
        await fixture.Db.SaveChangesAsync();

        var fresh = (await YouTubeLinkAsync(fixture)).HeldSongs?.SingleOrDefault();
        if (change is "changed generation" or "changed order choice") Assert.True(fresh?.CanMerge);
        else Assert.False(fresh?.CanMerge ?? false);
        await AssertStaleAsync(DecideAsync(fixture, shown, "merge"));
        Assert.True(await fixture.Db.PlaylistEntries.AnyAsync(item => item.Id == entry.Id));
        Assert.True(await fixture.Db.PlaylistEntries.AnyAsync(item => item.Id == survivor.Id));
        Assert.Equal(PlaylistSyncIssue.DuplicateMatch, await fixture.Db.PlaylistSourceOccurrences
            .Where(item => item.Position == 0).Select(item => item.IssueCode).SingleAsync());
    }

    [Fact]
    public async Task UndoKeepAllowsOnlyTheFreshMergePreview()
    {
        await using var fixture = await Fixture.CreateAsync("youtube");
        await SeedMergeAsync(fixture);
        var before = Assert.Single((await YouTubeLinkAsync(fixture)).HeldSongs!);
        await DecideAsync(fixture, before, "keep");
        var kept = Assert.Single((await YouTubeLinkAsync(fixture)).HeldSongs!);
        Assert.Equal("keep", kept.Decision);
        Assert.False(kept.CanMerge);
        await AssertStaleAsync(DecideAsync(fixture, kept, "merge"));
        await DecideAsync(fixture, kept, "undo");
        var after = Assert.Single((await YouTubeLinkAsync(fixture)).HeldSongs!);
        Assert.True(after.CanMerge);
        await AssertStaleAsync(DecideAsync(fixture, before, "merge"));
        await DecideAsync(fixture, after, "merge");
        Assert.Empty(await fixture.Db.PlaylistRecordingDecisions.AsNoTracking().ToArrayAsync());
    }

    private static async Task<PlaylistLinkStatus> YouTubeLinkAsync(Fixture fixture)
        => Assert.Single((await fixture.Lifecycle.GetStatusAsync(UserId, fixture.Playlist.Id, default)).Links,
            link => link.Service == "youtube");

    private static async Task<(PlaylistEntry Entry, PlaylistEntry Survivor, PlaylistSourceOccurrence Slot,
        ServicePlaylistMapping Spotify, PlaylistSyncBaseline Baseline)> SeedMergeAsync(Fixture fixture, bool indexed = true)
    {
        var (entry, survivor, candidate, slot) = await AddReviewAsync(fixture);
        survivor.TrackObservation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = UserId, SourceType = "spotify", ExternalId = SpotifyTrackId,
            TrackId = candidate.Id, MatchStatus = TrackMatchingStatuses.Matched, InputKind = ObservationInputKind.Reference
        };
        var protectedEntry = fixture.AddEntry(fixture.Playlist, 2, privateTitle: "Protected video", externalId: "123456789AB");
        var spotifyAccount = new ConnectedServiceAccount { Id = 301, UserId = UserId, Service = "spotify", ExternalAccountId = "spotify-account" };
        var spotify = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = fixture.Playlist.Id, UserId = UserId, Service = "spotify",
            ConnectedServiceAccount = spotifyAccount, ExternalAccountId = spotifyAccount.ExternalAccountId,
            ServicePlaylistId = "spotify-playlist", SyncMode = "bidirectional", LastSyncStatus = "error", LastError = "Legacy sync error."
        };
        fixture.Db.ServicePlaylistMappings.Add(spotify);
        await fixture.Db.SaveChangesAsync();

        var receipt = new PlaylistSyncItem(null, entry.TrackObservationId, slot.ExternalId, "youtube",
            PlaylistDestinationBinding.From(fixture.Link, entry) with { ObservationTrackId = null }) { RemoteItemId = slot.RemoteItemId };
        var baseline = new PlaylistSyncBaseline([receipt], "youtube-baseline")
        {
            OrderConflict = true, YouTubeRecovery = YouTubeRecoveryMode.KeepOrder,
            YouTubeLocalOrder = [slot.ExternalId!], ProtectedYouTubeObservations = [protectedEntry.TrackObservationId!.Value],
            HeldRecordings = new() { [entry.Id] = candidate.Id },
            DeferredRemovals = [new(protectedEntry.Id, null, protectedEntry.TrackObservationId,
                new(null, protectedEntry.TrackObservationId, "123456789AB", "youtube", PlaylistDestinationBinding.From(fixture.Link, protectedEntry)))]
        };
        var spotifyReceipt = new PlaylistSyncItem(survivor.TrackId, survivor.TrackObservationId, SpotifyTrackId, "spotify",
            PlaylistDestinationBinding.From(spotify, survivor));
        spotify.BaselineJson = new PlaylistSyncBaseline([spotifyReceipt], "spotify-baseline").Serialize();
        if (indexed) await PlaylistReceiptStore.StageAsync(fixture.Db, fixture.Link, baseline, default);
        else fixture.Link.BaselineJson = baseline.Serialize();
        fixture.Link.LastSyncStatus = "order_conflict";
        fixture.Link.LastError = "Choose an order.";
        fixture.Link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
        {
            [survivor.Id] = PlaylistMatchingProgress.Create(fixture.Link, survivor, "123456789AB")
        });
        await fixture.Db.SaveChangesAsync();
        return (entry, survivor, slot, spotify, baseline);
    }
}
