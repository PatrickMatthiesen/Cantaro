using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [PostgresFact]
    public async Task Sync_ReconcilesTwelveReassignedRecordingsAndLeavesOneVersionForReview()
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, cleanMembership: true, slotWriters: true);
        var spotify = scenario.Spotify.Remote;
        var youtube = scenario.YouTube.Remote;
        var (peers, _, _) = await SeedReassignedRecordingsAsync(scenario);
        var last = DisagreementPositions[^1];
        var expected = scenario.OriginalEntries.Select(entry => peers.GetValueOrDefault(entry.Id, entry.Id)).ToList();
        expected[last] = scenario.OriginalEntries[last].Id;
        expected.Add(peers[expected[last]]);

        // Spotify's retry runs alone. YouTube already finished this Sync all.
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var due = clock.GetUtcNow();
        await using (var db = scenario.Scope.NewContext())
        {
            var playlist = await db.Playlists.SingleAsync();
            playlist.SyncEnabled = true;
            playlist.ManualSyncRequestedAt = due.AddMinutes(-5);
            playlist.NextSyncAt = due.AddDays(1);
            var spotifyLink = await db.ServicePlaylistMappings.SingleAsync(m => m.Service == "spotify");
            spotifyLink.LastSyncStatus = "quota_limited";
            spotifyLink.AutomaticAttempt = false;
            spotifyLink.NextAttemptAt = due;
            // The old writer hit quota before confirming any moves. The
            // complete Spotify read still shows the original order.
            var before = spotify.Tracks.Select(slot => slot.ExternalId).ToArray();
            var target = before.ToArray();
            var moves = DisagreementPositions.Select(i => new PlaylistSlotEdit(i + 2, i + 1)).ToArray();
            foreach (var i in DisagreementPositions)
                (target[i + 1], target[i + 2]) = (target[i + 2], target[i + 1]);
            spotifyLink.PendingWriteJson = new PlaylistSyncBaseline([], spotify.Revision)
            {
                TrackWrite = new(before, target, [])
                {
                    Edit = new(scenario.Spotify.Account, spotifyLink.Id, spotifyLink.ServicePlaylistId,
                        spotify.Tracks.Select(slot => slot.RemoteItemId).ToArray(), [], moves)
                }
            }.Serialize();
            var youtubeLink = await db.ServicePlaylistMappings.SingleAsync(m => m.Service == "youtube");
            youtubeLink.LastSyncStatus = "success";
            youtubeLink.NextAttemptAt = null;
            await db.SaveChangesAsync();
        }
        await using (var db = scenario.Scope.NewContext())
            await scenario.Coordinator(db, clock).RunScheduledLinkAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id,
                scenario.Spotify.Link.Id, automaticEnabled: true, default);
        Assert.Equal(0, scenario.YouTube.Captures);
        Assert.Null((await scenario.MappingAsync(scenario.Spotify)).PendingWriteJson);
        Assert.Equal(OriginalCount + DisagreementPositions.Length, (await scenario.EntriesAsync()).Length);
        Assert.Equal(due.AddSeconds(30), await scenario.NextSyncAtAsync());
        // A remaining Spotify matching batch resumes the same manual request.
        // It must neither read YouTube early nor postpone the joint check.
        await using (var db = scenario.Scope.NewContext())
        {
            var playlist = await db.Playlists.SingleAsync();
            playlist.ManualSyncRequestedAt = due;
            var link = await db.ServicePlaylistMappings.SingleAsync(m => m.Service == "spotify");
            link.LastSyncStatus = "pending";
            link.AutomaticAttempt = false;
            link.NextAttemptAt = due.AddSeconds(31);
            await db.SaveChangesAsync();
        }
        // The joint deadline passes just before Spotify's next batch.
        clock.Advance(TimeSpan.FromSeconds(30));
        await using (var db = scenario.Scope.NewContext())
            await scenario.Coordinator(db, clock).RunScheduledPlaylistAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id, default);
        Assert.Equal(0, scenario.YouTube.Captures);
        Assert.Equal(due.AddSeconds(30), await scenario.NextSyncAtAsync());
        clock.Advance(TimeSpan.FromSeconds(1));
        await using (var db = scenario.Scope.NewContext())
            await scenario.Coordinator(db, clock).RunScheduledLinkAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id,
                scenario.Spotify.Link.Id, automaticEnabled: true, default);
        Assert.Equal(0, scenario.YouTube.Captures);
        Assert.Equal(due.AddSeconds(30), await scenario.NextSyncAtAsync());

        for (var pass = 0; pass < 2; pass++)
        {
            if (pass == 0)
            {
                await using var run = scenario.Scope.NewContext();
                await scenario.Coordinator(run, clock).RunScheduledPlaylistAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id, default);
            }
            else await scenario.RunAsync();
            Assert.Equal(expected, (await scenario.EntriesAsync()).Select(e => e.Id));
            AssertNoWrites(scenario.Spotify, spotify);
            AssertNoWrites(scenario.YouTube, youtube);
            await using var db = scenario.Scope.NewContext();
            var held = Assert.Single(await db.PlaylistSourceOccurrences.Where(s => s.IssueCode != null).ToArrayAsync());
            Assert.Equal(PlaylistSyncIssue.RecordingConflict, held.IssueCode);
            Assert.Equal(scenario.OriginalEntries[last].Id, held.EntryId);
            var links = await db.ServicePlaylistMappings.Include(m => m.ConnectedServiceAccount).ToArrayAsync();
            var statuses = await PlaylistHeldSongs.LoadAsync(db, scenario.Scope.UserId, scenario.Scope.Playlist.Id, links, default);
            var comparison = Assert.Single(statuses[scenario.Spotify.Link.Id].HeldSongs!);
            Assert.Equal("No version tag", comparison.VersionLabel);
            Assert.Equal("Remix", comparison.OtherVersionLabel);
            var slots = await db.PlaylistSourceOccurrences.Where(s => s.MappingId == scenario.Spotify.Link.Id)
                .OrderBy(s => s.Position).Select(s => s.EntryId).ToArrayAsync();
            Assert.Equal(expected.Take(OriginalCount).Cast<Guid?>(), slots);
        }
    }

    [PostgresTheory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Sync_ReconcilesOnlyIndependentSpotifyRecordingsDuringProtectedYouTubeRecovery(
        bool hasLocalOrder, bool protectedRecordingMatchesPeer)
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, cleanMembership: true, slotWriters: true);
        var (spotify, youtube) = (scenario.Spotify, scenario.YouTube);
        var protectedVideo = ExternalId("youtube", ProtectedOmittedPosition);
        youtube.RemoveFromProvider(protectedVideo);
        var swapVideo = ExternalId("youtube", FirstSwappedYouTubeSlot + 1);
        youtube.MoveFromProvider(swapVideo, FirstSwappedYouTubeSlot);
        var unavailable = UnavailableSongNumbers.Select(number => ExternalId("youtube", number)).ToArray();
        int[] separatelyAcknowledged = hasLocalOrder ? [] : DisagreementPositions[..3];
        var (peers, protectedEntry, acceptedCandidates) = await SeedReassignedRecordingsAsync(scenario, protectedVideo,
            hasLocalOrder, protectedRecordingMatchesPeer, hasLocalOrder ? [] : unavailable, separatelyAcknowledged);
        var spotifyBefore = spotify.Remote;
        var youtubeRemote = youtube.Remote;
        var youtubeBefore = youtubeRemote with
        {
            Tracks = youtubeRemote.Tracks.Select(slot => slot with { IsAvailable = !unavailable.Contains(slot.ExternalId) }).ToArray(),
            UnavailableItemCount = unavailable.Length
        };
        youtube.DelayedSnapshot = youtubeBefore;
        var omitted = Assert.IsType<PlaylistEntry>(protectedEntry);
        var remix = scenario.OriginalEntries[DisagreementPositions[^1]].Id;
        var first = scenario.OriginalEntries[DisagreementPositions[0]].Id;
        var heldEntries = separatelyAcknowledged.Select(index => scenario.OriginalEntries[index].Id).ToList();
        if (protectedRecordingMatchesPeer) heldEntries.Add(first);
        heldEntries.Add(remix);
        var spotifyEntries = scenario.OriginalEntries.Select(entry => heldEntries.Contains(entry.Id)
            ? entry.Id : peers.GetValueOrDefault(entry.Id, entry.Id)).ToArray();
        var expected = spotifyEntries.Concat([omitted.Id]).Concat(heldEntries.Select(id => peers[id])).ToArray();
        var youtubeVideos = youtubeBefore.Tracks.Select(slot => slot.ExternalId).ToArray();

        await scenario.RunAsync("spotify");
        Assert.Equal(0, youtube.Captures);
        var spotifyLink = await scenario.MappingAsync(spotify);
        Assert.Null(spotifyLink.PendingWriteJson);
        Assert.Null(spotifyLink.NextAttemptAt);
        var initialSpotifySlots = await scenario.OccurrencesAsync(spotify);
        Assert.Equal(peers.Keys.Order(), initialSpotifySlots.Where(slot => slot.IssueCode == PlaylistSyncIssue.RecordingConflict)
            .Select(slot => slot.EntryId!.Value).Order());
        var initialYouTube = await scenario.ReceiptAsync(await scenario.MappingAsync(youtube));
        Assert.False(initialYouTube.OrderConflict);
        Assert.Equal(YouTubeRecoveryMode.KeepOrder, initialYouTube.YouTubeRecovery);
        Assert.Equal(omitted.TrackObservationId!.Value, Assert.Single(initialYouTube.ProtectedYouTubeObservations!));
        var videoByEntry = initialYouTube.Items.Where(item => item.DestinationBinding is not null)
            .ToDictionary(item => item.DestinationBinding!.EntryId, item => item.ExternalId!);
        foreach (var index in DisagreementPositions)
            videoByEntry[peers[scenario.OriginalEntries[index].Id]] = ExternalId("youtube", index);
        var localVideos = expected.Where(videoByEntry.ContainsKey).Select(id => videoByEntry[id]).ToArray();
        var separateReceipts = separatelyAcknowledged
            .Select(index => initialYouTube.Items.Single(item => item.ExternalId == ExtraYouTubeVideo(index))).ToArray();
        Assert.Equal(separatelyAcknowledged.Select(index => scenario.OriginalEntries[index].Id),
            separateReceipts.Select(item => item.DestinationBinding!.EntryId));
        if (hasLocalOrder) Assert.False(youtubeVideos.SequenceEqual(Assert.IsType<string[]>(initialYouTube.YouTubeLocalOrder)));
        else Assert.Null(initialYouTube.YouTubeLocalOrder);
        Assert.False(youtubeVideos.SequenceEqual(localVideos));

        var folded = peers.Where(pair => !heldEntries.Contains(pair.Key)).Select(pair => videoByEntry[pair.Value]).ToHashSet();
        var prior = (initialYouTube.YouTubeLocalOrder ?? youtubeVideos).Where(id => !folded.Contains(id)).ToArray();
        long? reconciledRevision = null;
        for (var pass = 0; pass < 2; pass++)
        {
            if (pass == 1 && hasLocalOrder) youtube.DelayedSnapshot = null;
            await scenario.RunAsync();
            var entries = await scenario.EntriesAsync();
            Assert.Equal(expected, entries.Select(entry => entry.Id));
            var revision = await scenario.LocalRevisionAsync();
            reconciledRevision ??= revision;
            Assert.Equal(reconciledRevision, revision);
            var omission = Assert.Single(entries, row => row.Id == omitted.Id);
            Assert.Equal(omitted.TrackObservationId, omission.ObservationId);
            Assert.Null(omission.TrackId);
            var observation = Assert.Single(await scenario.ObservationsAsync(), row => row.Id == omitted.TrackObservationId);
            Assert.Equal((omitted.TrackObservation!.MatchStatus, omitted.TrackObservation.TrackId), (observation.Status, observation.TrackId));
            AssertNoWrites(spotify, spotifyBefore);
            AssertNoWrites(youtube, youtubeRemote);
            Assert.Empty(Assert.IsType<SlotSource>(spotify).Edits);
            Assert.Empty(Assert.IsType<SlotSource>(youtube).Edits);

            var spotifySlots = await scenario.OccurrencesAsync(spotify);
            Assert.Equal(spotifyBefore.Tracks.Select(SlotIdentity), spotifySlots.Select(slot => slot.Identity));
            Assert.Equal(spotifyEntries.Cast<Guid?>(), spotifySlots.Select(slot => slot.EntryId));
            Assert.Equal(heldEntries.Select(id => ((Guid?)id, PlaylistSyncIssue.RecordingConflict)),
                spotifySlots.Where(slot => slot.IssueCode is not null).Select(slot => (slot.EntryId, slot.IssueCode!)));
            var youtubeSlots = await scenario.OccurrencesAsync(youtube);
            Assert.Equal((youtube.DelayedSnapshot ?? youtubeRemote).Tracks.Select(SlotIdentity), youtubeSlots.Select(slot => slot.Identity));
            Assert.DoesNotContain(youtubeSlots, slot => slot.EntryId == omitted.Id || slot.IssueCode is not null);

            var receipt = await scenario.ReceiptAsync(await scenario.MappingAsync(youtube));
            Assert.False(receipt.OrderConflict);
            Assert.Equal(YouTubeRecoveryMode.KeepOrder, receipt.YouTubeRecovery);
            Assert.Equal(omitted.TrackObservationId.Value, Assert.Single(receipt.ProtectedYouTubeObservations!));
            Assert.Equal(youtubeVideos, receipt.Items.Select(item => item.ExternalId));
            foreach (var separate in separateReceipts) Assert.Contains(separate, receipt.Items);
            var order = Assert.IsType<string[]>(receipt.YouTubeLocalOrder);
            Assert.Equal(localVideos.Except(unavailable), order.Except(unavailable));
            var untouched = order.Where(id => !folded.Contains(id)).ToArray();
            Assert.Equal(unavailable.Select(id => Array.IndexOf(prior, id)),
                unavailable.Select(id => Array.IndexOf(untouched, id)));
            if (hasLocalOrder) Assert.Equal(localVideos, order);

            await using var db = scenario.Scope.NewContext();
            if (acceptedCandidates.Length > 0) await AssertAcceptedSpotifyCandidatesAsync(db, acceptedCandidates);
            var links = await db.ServicePlaylistMappings.Include(link => link.ConnectedServiceAccount).ToArrayAsync();
            Assert.All(links, link =>
            {
                Assert.NotEqual("error", link.LastSyncStatus);
                Assert.Null(link.PendingWriteJson);
            });
            var status = await PlaylistHeldSongs.LoadAsync(db, scenario.Scope.UserId, scenario.Scope.Playlist.Id, links, default);
            var comparisons = status[spotify.Link.Id].HeldSongs!;
            Assert.Equal(heldEntries, comparisons.Select(song => song.EntryId));
            var comparison = Assert.Single(comparisons, song => song.EntryId == remix);
            Assert.Equal("No version tag", comparison.VersionLabel);
            Assert.Equal("Remix", comparison.OtherVersionLabel);
        }
    }

    [PostgresFact]
    public async Task Sync_RejectsManualStaleAndUnrelatedSpotifyCandidates()
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, cleanMembership: true, slotWriters: true);
        var omitted = ExternalId("youtube", ProtectedOmittedPosition);
        scenario.YouTube.RemoveFromProvider(omitted);
        var (_, _, candidates) = await SeedReassignedRecordingsAsync(scenario, omitted, hasLocalOrder: false);
        var youtube = scenario.YouTube.Remote;
        var unrelated = await scenario.AddSongAsync(OriginalCount, "spotify");
        scenario.Spotify.AddFromProvider(unrelated);
        var spotify = scenario.Spotify.Remote;
        await using (var db = scenario.Scope.NewContext())
        {
            var manual = await db.TrackObservations.SingleAsync(o => o.Id == candidates[0].TrackObservationId);
            ObservationInput.RecordMatch(manual, new(ObservationMatchKind.Manual));
            var stale = await db.TrackResolutionCandidates.SingleAsync(c => c.Id == candidates[1].Id);
            stale.ProviderCatalogRevision++;
            var other = await db.TrackResolutionCandidates.SingleAsync(c => c.Id == candidates[2].Id);
            other.ProviderCatalogItemId = candidates[3].ProviderCatalogItemId;
            other.ProviderCatalogRevision = candidates[3].ProviderCatalogRevision;
            other.ExternalId = candidates[3].ExternalId;
            await db.SaveChangesAsync();
        }

        await scenario.RunAsync();

        var slots = await scenario.OccurrencesAsync(scenario.Spotify);
        Assert.Equal(DisagreementPositions.Take(3).Append(DisagreementPositions[^1]),
            slots.Where(slot => slot.IssueCode == PlaylistSyncIssue.RecordingConflict).Select(slot => slot.Identity.Position));
        AssertNoWrites(scenario.Spotify, spotify);
        // A second local row resolves to the omitted video. Only the unrelated addition may be sent.
        AssertAppend(scenario.YouTube, youtube, unrelated);
        Assert.Null((await scenario.MappingAsync(scenario.YouTube)).PendingWriteJson);
    }

    private static async Task<(Dictionary<Guid, Guid> Peers, PlaylistEntry? ProtectedEntry, TrackResolutionCandidate[] AcceptedCandidates)>
        SeedReassignedRecordingsAsync(Scenario scenario, string? protectedVideo = null, bool hasLocalOrder = true,
            bool protectedRecordingMatchesPeer = false, string[]? unavailableReceipts = null, int[]? separatelyAcknowledged = null)
    {
        await using var db = scenario.Scope.NewContext();
        var entries = await db.PlaylistEntries.Include(entry => entry.TrackObservation)
            .Include(entry => entry.Track).ThenInclude(track => track!.ProviderItems)
            .OrderBy(entry => entry.Position).ToArrayAsync();
        var mapping = await db.ServicePlaylistMappings.SingleAsync(link => link.Service == "youtube");
        var videos = scenario.YouTubeOriginal.ToDictionary(item => item.ExternalId!);
        var peers = new Dictionary<Guid, Guid>();
        var accepted = new List<(TrackObservation Observation, TrackResolutionCandidate Candidate)>();
        var position = entries.Length;
        PlaylistEntry? omitted = null;
        if (protectedVideo is not null)
        {
            var pending = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = mapping.UserId, SourceType = "youtube", ExternalId = protectedVideo,
                InputKind = ObservationInputKind.Reference, MatchStatus = TrackMatchingStatuses.Pending
            };
            omitted = new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = mapping.UserId, PlaylistId = mapping.PlaylistId,
                TrackObservation = pending, SourceService = "youtube", Position = position++
            };
            db.Add(omitted);
        }

        foreach (var index in DisagreementPositions)
        {
            var entry = entries[index];
            var old = entry.Track!;
            var isrc = $"USABC24{index:D5}";
            old.Isrc = isrc;
            var recording = new Track { Id = Guid.NewGuid(), Isrc = isrc };
            if (index == DisagreementPositions[^1]) recording.VersionFlags = TrackVersionFlags.Remix;
            if (protectedRecordingMatchesPeer && index == DisagreementPositions[0])
            {
                omitted!.TrackObservation!.TrackId = recording.Id;
                omitted.TrackObservation.MatchStatus = TrackMatchingStatuses.Matched;
            }
            var sources = old.ProviderItems.ToArray();
            var video = sources.Single(item => item.SourceType == "youtube");
            foreach (var source in sources)
            {
                source.TrackId = recording.Id;
                source.AssociationRevision++;
            }
            var observation = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = mapping.UserId, SourceType = "youtube", ExternalId = video.ExternalId,
                MatchStatus = TrackMatchingStatuses.Matched, TrackId = recording.Id
            };
            ObservationInput.SetPublic(observation, video);
            if (!hasLocalOrder)
            {
                var spotify = sources.Single(item => item.SourceType == "spotify");
                var candidate = new TrackResolutionCandidate
                {
                    Id = Guid.NewGuid(), TrackObservationId = observation.Id, IsAccepted = true,
                    CandidateSource = spotify.SourceType, ExternalId = spotify.ExternalId,
                    ProviderCatalogItemId = spotify.Id, ProviderCatalogRevision = spotify.Revision
                };
                ObservationInput.RecordMatch(observation, new(ObservationMatchKind.Candidate));
                accepted.Add((observation, candidate));
                db.Add(candidate);
            }
            var peer = new PlaylistEntry
            {
                Id = Guid.NewGuid(), OwnerUserId = mapping.UserId, PlaylistId = mapping.PlaylistId,
                TrackId = recording.Id, TrackObservationId = observation.Id, TrackObservation = observation,
                SourceService = "youtube", Position = position++
            };
            db.AddRange(recording, observation, peer);
            videos[video.ExternalId] = videos[video.ExternalId] with
            {
                TrackId = recording.Id, ObservationId = observation.Id, DestinationBinding = PlaylistDestinationBinding.From(mapping, peer)
            };
            peers.Add(entry.Id, peer.Id);

            if (separatelyAcknowledged?.Contains(index) != true) continue;
            // Only a scoped YouTube receipt links the extra video to the old recording.
            var extra = ExtraYouTubeVideo(index);
            scenario.YouTube.AddFromProvider(new TrackObservation
            {
                SourceType = "youtube", ExternalId = extra, MatchStatus = TrackMatchingStatuses.Pending
            });
            var slot = scenario.YouTube.Remote.Tracks.Single(item => item.ExternalId == extra);
            videos.Add(extra, new(entry.TrackId, entry.TrackObservationId, extra, "youtube",
                PlaylistDestinationBinding.From(mapping, entry)) { RemoteItemId = slot.RemoteItemId });
        }

        var youtube = scenario.YouTube.Remote;
        var receipts = youtube.Tracks.Select(slot => videos[slot.ExternalId])
            .Select(item => unavailableReceipts?.Contains(item.ExternalId!) == true ? item with { RemoteItemId = null } : item)
            .ToList();
        var byEntry = receipts.ToDictionary(item => item.DestinationBinding!.EntryId, item => item.ExternalId!);
        var localOrder = entries.Select(entry => entry.Id).Concat(peers.Values)
            .Where(byEntry.ContainsKey).Select(id => byEntry[id]).ToArray();
        if (!hasLocalOrder)
        {
            // Five legacy video receipts have the exact occurrence and observation, but no destination binding.
            var unbound = peers.Values.TakeLast(5).ToHashSet();
            receipts = receipts.Select(item => unbound.Contains(item.DestinationBinding!.EntryId)
                ? item with { DestinationBinding = null } : item).ToList();
        }
        mapping.BaselineJson = (new PlaylistSyncBaseline(receipts, youtube.Revision)
        {
            YouTubeLocalOrder = hasLocalOrder ? localOrder : null,
            YouTubeRecovery = omitted is null ? YouTubeRecoveryMode.None : YouTubeRecoveryMode.KeepOrder,
            ProtectedYouTubeObservations = omitted is null ? null : [omitted.TrackObservationId!.Value]
        }).Serialize();
        await db.SaveChangesAsync();
        if (accepted.Count > 0)
        {
            // The observation and its candidate must exist before adding the reverse reference.
            foreach (var (observation, candidate) in accepted) observation.AcceptedCandidateId = candidate.Id;
            await db.SaveChangesAsync();
        }
        return (peers, omitted, accepted.Select(pair => pair.Candidate).ToArray());
    }

    private static string ExtraYouTubeVideo(int index) => ExternalId("youtube", OriginalCount + index);

    private static async Task AssertAcceptedSpotifyCandidatesAsync(ApplicationDbContext db,
        TrackResolutionCandidate[] expected)
    {
        var ids = expected.Select(candidate => candidate.Id).ToArray();
        var retained = await db.TrackResolutionCandidates.Include(candidate => candidate.TrackObservation)
            .Where(candidate => ids.Contains(candidate.Id)).ToDictionaryAsync(candidate => candidate.Id);
        Assert.Equal(DisagreementPositions.Length, retained.Count);
        foreach (var candidate in expected)
        {
            var stored = retained[candidate.Id];
            Assert.Equal((candidate.TrackObservationId, candidate.CandidateSource, candidate.ExternalId,
                    candidate.ProviderCatalogItemId, candidate.ProviderCatalogRevision, true),
                (stored.TrackObservationId, stored.CandidateSource, stored.ExternalId,
                    stored.ProviderCatalogItemId, stored.ProviderCatalogRevision, stored.IsAccepted));
            Assert.Equal(stored.Id, stored.TrackObservation!.AcceptedCandidateId);
            Assert.Equal(ObservationMatchKind.Candidate, ObservationInput.ReadMatchProvenance(stored.TrackObservation)!.Kind);
        }
    }
}
