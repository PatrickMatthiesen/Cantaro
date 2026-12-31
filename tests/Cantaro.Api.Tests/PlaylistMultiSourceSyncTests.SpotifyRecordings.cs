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
}
