using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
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
        var expected = scenario.OriginalEntries.Select(entry => entry.Id).ToList();
        var last = DisagreementPositions[^1];
        await using (var db = scenario.Scope.NewContext())
        {
            var entries = await db.PlaylistEntries.Include(e => e.Track).ThenInclude(t => t!.ProviderItems)
                .OrderBy(e => e.Position).ToArrayAsync();
            var mapping = await db.ServicePlaylistMappings.SingleAsync(m => m.Service == "youtube");
            var videos = scenario.YouTubeOriginal.ToArray();
            var position = entries.Length;
            foreach (var index in DisagreementPositions)
            {
                var old = entries[index].Track!;
                var isrc = $"USABC24{index:D5}";
                old.Isrc = isrc;
                var recording = new Track { Id = Guid.NewGuid(), Isrc = isrc };
                if (index == last) recording.VersionFlags = TrackVersionFlags.Remix;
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
                var peer = new PlaylistEntry
                {
                    Id = Guid.NewGuid(), OwnerUserId = mapping.UserId, PlaylistId = mapping.PlaylistId,
                    TrackId = recording.Id, TrackObservationId = observation.Id, TrackObservation = observation,
                    SourceService = "youtube", Position = position++
                };
                db.AddRange(recording, observation, peer);
                videos[index] = videos[index] with { TrackId = recording.Id, ObservationId = observation.Id,
                    DestinationBinding = PlaylistDestinationBinding.From(mapping, peer) };
                if (index == last) expected.Add(peer.Id);
                else expected[index] = peer.Id;
            }
            mapping.BaselineJson = (new PlaylistSyncBaseline([.. videos], youtube.Revision)
            {
                YouTubeLocalOrder = videos.Where((_, i) => !DisagreementPositions.Contains(i))
                    .Concat(DisagreementPositions.Select(i => videos[i])).Select(item => item.ExternalId!).ToArray()
            }).Serialize();
            await db.SaveChangesAsync();
        }

        for (var pass = 0; pass < 2; pass++)
        {
            await scenario.RunAsync();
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
}
