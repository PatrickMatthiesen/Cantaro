using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistMetadataRecoveryTests
{
    [Theory]
    [InlineData("same recording", true)]
    [InlineData("recovery without local order", true)]
    [InlineData("different version", false)]
    [InlineData("manual destination", false)]
    [InlineData("verified old source", false)]
    [InlineData("replaced occurrence", false)]
    public async Task Sync_ResolvesOnlyUnambiguousSpotifyRecordingConflictsWithYouTube(string evidence, bool resolves)
    {
        const string isrc = "USABC2400001";
        const string videoId = "candidate-video";
        await using var scenario = await Scenario.CreateAsync(3);
        var (scope, spotify) = (scenario.Scope, scenario.Handler);
        var db = scope.Db;
        var priorSpotify = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(scope.Link.BaselineJson));
        var heldReceipt = priorSpotify.Items[1];
        var before = await db.PlaylistEntries.Include(entry => entry.Track).Include(entry => entry.TrackObservation)
            .OrderBy(entry => entry.Position).ToArrayAsync();
        var old = before[1];
        var peer = scope.AddEntry("Provider song", videoId);
        peer.SourceService = "youtube";
        peer.Position = before.Length;
        old.Track!.Isrc = isrc;
        peer.Track!.Isrc = isrc;

        var spotifyCatalog = await db.ProviderCatalogItems.OrderBy(item => item.ExternalId).ToArrayAsync();
        for (var position = 0; position < spotifyCatalog.Length; position++)
        {
            var item = spotifyCatalog[position];
            item.TrackId = before[position].TrackId;
            CatalogFixture.Verify(item, new ProviderCatalogFacts
            {
                Title = $"Public track {position}", Artist = "Public artist", DurationSeconds = 180,
                Isrc = position == old.Position ? isrc : null
            });
            ObservationInput.RecordMatch(before[position].TrackObservation!,
                new(ObservationMatchKind.ExactProvider, item.Id, CatalogRevision: item.Revision));
        }

        var account = new ConnectedServiceAccount
        {
            Id = 52, UserId = scope.UserId, Service = "youtube", ExternalAccountId = "youtube-account",
            ConnectionState = "connected", TokenExpiresAt = DateTime.UtcNow.AddHours(1)
        };
        var youtubeLink = new ServicePlaylistMapping
        {
            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, UserId = scope.UserId, Service = "youtube",
            ConnectedServiceAccount = account, ExternalAccountId = account.ExternalAccountId,
            ServicePlaylistId = "youtube-playlist", SyncMode = "bidirectional", State = "active",
            BaselineName = scope.Playlist.Name
        };
        db.ServicePlaylistMappings.Add(youtubeLink);
        var videos = new[] { "first-video", "middle-video", videoId };
        var videoEntries = new[] { before[0], before[2], peer };
        var legacyOrder = evidence == "recovery without local order";
        if (legacyOrder)
        {
            // The first two videos already differed. Folding the final pair
            // also moves the third video locally. Neither change may be sent.
            Array.Reverse(videos, 0, 2);
            Array.Reverse(videoEntries, 0, 2);
        }
        using var youtube = new ProductionYouTubeReadHandler(scope.Playlist.Name) { RemoteIds = [.. videos] };
        var youtubeReceipts = new List<PlaylistSyncItem>();
        foreach (var (entry, id) in videoEntries.Zip(videos))
        {
            var catalog = AddVerifiedSource("youtube", id, entry.TrackId);
            if (entry == peer)
            {
                ObservationInput.SetPublic(peer.TrackObservation!, catalog);
                ObservationInput.RecordMatch(peer.TrackObservation!,
                    new(ObservationMatchKind.ExactProvider, catalog.Id, CatalogRevision: catalog.Revision));
            }
            youtubeReceipts.Add(new(entry.TrackId, entry.TrackObservationId, id, "youtube",
                PlaylistDestinationBinding.From(youtubeLink, entry)) { RemoteItemId = $"item-{youtubeReceipts.Count}" });
        }
        var replaced = evidence == "replaced occurrence";
        var previous = replaced
            ? youtubeReceipts.Select(item => item.ExternalId == videoId ? item with { RemoteItemId = "old-item" } : item).ToList()
            : youtubeReceipts;
        youtubeLink.BaselineJson = (new PlaylistSyncBaseline(previous, youtube.Revision)
        {
            YouTubeRecovery = replaced || legacyOrder ? YouTubeRecoveryMode.KeepOrder : YouTubeRecoveryMode.None,
            YouTubeLocalOrder = legacyOrder ? null : videos
        }).Serialize();
        await db.SaveChangesAsync();
        var originalEntries = await ReadEntryState(db).ToArrayAsync();
        var movedSource = spotifyCatalog[old.Position];
        var previousAssociationRevision = movedSource.AssociationRevision;
        CatalogFixture.Associate(movedSource, peer.TrackId);
        movedSource.AssociationRevision = previousAssociationRevision + 1;
        await db.SaveChangesAsync();

        var youtubeWriter = new ConflictWriteRecorder("youtube");
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider, CreateYouTubeReadProvider(db, youtube)],
            [scenario.Writer, youtubeWriter], TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        // Establish the exact held receipt without running a joint reconciliation.
        await RunAsync("spotify");
        await AssertHeldAsync();
        Assert.Equal(0, youtube.VideoReads);
        Assert.Equal(originalEntries, await ReadEntryState(db).ToArrayAsync());

        db.ChangeTracker.Clear();
        switch (evidence)
        {
            case "different version":
                (await db.Tracks.SingleAsync(track => track.Id == old.TrackId)).VersionFlags = TrackVersionFlags.Live;
                break;
            case "manual destination":
                var savedEntry = await db.PlaylistEntries.Include(entry => entry.Track).ThenInclude(track => track!.ProviderItems)
                    .Include(entry => entry.TrackObservation).ThenInclude(source => source!.ProviderCatalogItem)
                    .SingleAsync(entry => entry.Id == old.Id);
                var link = await db.ServicePlaylistMappings.SingleAsync(link => link.Id == scope.Link.Id);
                link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(new()
                {
                    [old.Id] = PlaylistMatchingProgress.Create(link, savedEntry, heldReceipt.ExternalId, manualConfirmation: true)
                });
                break;
            case "verified old source":
                AddVerifiedSource("spotify", "anotherSpotifyId", old.TrackId);
                break;
        }
        await db.SaveChangesAsync();

        var mergedEntries = new[] { originalEntries[0], originalEntries[3] with { Position = old.Position }, originalEntries[2] };
        long? reconciledRevision = null;
        // A replaced occurrence needs another independent read before it can qualify.
        for (var pass = 1; pass <= 2; pass++)
        {
            await RunAsync();

            Assert.Equal(spotify.Ids, spotify.RemoteIds);
            Assert.Equal(videos, youtube.RemoteIds);
            Assert.Empty(spotify.PlaylistWrites);
            Assert.Equal(0, youtubeWriter.Writes);
            Assert.Empty(youtubeWriter.Appends);
            Assert.Equal(pass, youtube.VideoReads);
            var links = await db.ServicePlaylistMappings.AsNoTracking().OrderBy(link => link.Service).ToArrayAsync();
            var (savedSpotify, savedYouTube) = (links[0], links[1]);
            Assert.All(links, link => Assert.Null(link.PendingWriteJson));
            var spotifyBaseline = await ReadBaselineAsync(savedSpotify);
            var youtubeBaseline = await ReadBaselineAsync(savedYouTube);
            Assert.Equal(spotify.Ids, spotifyBaseline.Items.Select(item => item.ExternalId));
            Assert.Equal(videos, youtubeBaseline.Items.Select(item => item.ExternalId));
            Assert.Equal(youtubeReceipts.Select(item => item.RemoteItemId), youtubeBaseline.Items.Select(item => item.RemoteItemId));
            Assert.False(spotifyBaseline.OrderConflict);
            Assert.False(youtubeBaseline.OrderConflict);
            var merged = resolves || replaced && pass == 2;
            Assert.Equal(merged ? mergedEntries : originalEntries, await ReadEntryState(db).ToArrayAsync());

            if (merged)
            {
                Assert.All(links, link =>
                {
                    Assert.True(link.LastSyncStatus == "success", $"{link.Service}: {link.LastSyncStatus}. {link.LastError}");
                    Assert.Null(link.LastSyncIssueCode);
                });
                Assert.Null(spotifyBaseline.HeldRecordings);
                Assert.Equal(peer.Id, spotifyBaseline.Items[1].DestinationBinding?.EntryId);
                Assert.Equal(peer.TrackId, spotifyBaseline.Items[1].TrackId);
                Assert.Equal(youtubeReceipts[2], youtubeBaseline.Items[2]);
                Assert.Equal(peer.TrackObservationId, spotifyBaseline.Items[1].ObservationId);
                Assert.Empty(await db.PlaylistSourceOccurrences.AsNoTracking().Where(slot => slot.IssueCode != null).ToArrayAsync());
                var revision = await db.Playlists.Select(playlist => playlist.SyncRevision).SingleAsync();
                reconciledRevision ??= revision;
                Assert.Equal(reconciledRevision, revision);
            }
            else
            {
                Assert.True(savedYouTube.LastSyncStatus is "success" or "partial",
                    $"YouTube: {savedYouTube.LastSyncStatus}. {savedYouTube.LastError}");
                await AssertHeldAsync();
            }
        }

        Task RunAsync(string? service = null)
        {
            db.ChangeTracker.Clear();
            return coordinator.RunAsync(scope.UserId, scope.Playlist.Id, service, default);
        }

        async Task<PlaylistSyncBaseline> ReadBaselineAsync(ServicePlaylistMapping link)
            => Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, link, default));

        async Task AssertHeldAsync()
        {
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(link => link.Id == scope.Link.Id);
            Assert.True(link.LastSyncStatus == "partial", $"Spotify: {link.LastSyncStatus}. {link.LastError}");
            Assert.Equal(PlaylistSyncIssue.RecordingConflict, link.LastSyncIssueCode);
            var baseline = await ReadBaselineAsync(link);
            Assert.Equal(heldReceipt, baseline.Items[1]);
            Assert.Equal(peer.TrackId, baseline.HeldRecordings?[old.Id]);
            var slot = await db.PlaylistSourceOccurrences.AsNoTracking()
                .SingleAsync(slot => slot.MappingId == link.Id && slot.Position == 1);
            Assert.Equal((heldReceipt.ExternalId, (Guid?)old.Id, PlaylistSyncIssue.RecordingConflict, peer.TrackId),
                (slot.ExternalId, slot.EntryId, slot.IssueCode, slot.CandidateTrackId));
        }

        ProviderCatalogItem AddVerifiedSource(string service, string externalId, Guid? trackId)
        {
            var item = new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), SourceType = service, ExternalId = externalId, TrackId = trackId, FactsJson = "{}"
            };
            CatalogFixture.Verify(item, new ProviderCatalogFacts { Title = "Provider song", Artist = "Provider artist", DurationSeconds = 160 });
            db.ProviderCatalogItems.Add(item);
            return item;
        }
    }
}
