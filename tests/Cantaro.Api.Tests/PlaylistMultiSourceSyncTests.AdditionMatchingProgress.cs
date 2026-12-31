using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SpotifySync_CheckpointsCurrentAdditionMatchingProgress(bool quotaLimited)
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true, cleanMembership: true);
        var spotify = Assert.IsType<SlotSource>(scenario.Spotify);
        await HoldSpotifyRecordingAsync(scenario);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var first = await AddUnverifiedSongAsync(OriginalCount);
        await AddUnverifiedSongAsync(OriginalCount + 1);
        await using (var db = scenario.Scope.NewContext())
        {
            var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == spotify.Link.Id);
            link.MatchingProcessedCount = 100;
            link.MatchingTotalCount = 200;
            await db.SaveChangesAsync();
        }

        var lookups = 0;
        (Guid? Observation, string? Status, int Processed, int Total) initial = default;
        await RunAsync(async entry =>
        {
            if (lookups++ == 0)
            {
                var matching = await scenario.MappingAsync(spotify);
                initial = (entry.TrackObservationId, matching.LastSyncStatus,
                    matching.MatchingProcessedCount, matching.MatchingTotalCount);
                if (!quotaLimited) clock.Advance(TimeSpan.FromMinutes(2));
                return null;
            }
            throw new PlatformApiException("spotify_quota_exceeded", "Simulated search quota.", 429);
        });

        Assert.Equal(((Guid?)first.Id, "running", 0, 2), initial);
        Assert.Equal(quotaLimited ? 2 : 1, lookups);
        var pending = await scenario.MappingAsync(spotify);
        Assert.Equal((quotaLimited ? "quota_limited" : "pending", 1, 2),
            (pending.LastSyncStatus, pending.MatchingProcessedCount, pending.MatchingTotalCount));
        Assert.Null(Assert.Single(PlaylistMatchingProgress.Read(pending.MatchingProgressJson)).Value.ExternalId);

        await AddUnverifiedSongAsync(OriginalCount + 2);
        clock.Advance(TimeSpan.FromMinutes(5));
        if (quotaLimited)
        {
            // A read failure cannot confirm progress against the edited playlist.
            await RunAsync(_ => throw new InvalidOperationException(), failCapture: true);
            var delayed = await scenario.MappingAsync(spotify);
            Assert.Equal(("quota_limited", 0, 0), (delayed.LastSyncStatus, delayed.MatchingProcessedCount, delayed.MatchingTotalCount));
            Assert.Equal(pending.MatchingProgressJson, delayed.MatchingProgressJson);
            clock.Advance(TimeSpan.FromMinutes(5));
        }
        lookups = 0;
        await RunAsync(async entry =>
        {
            Assert.NotEqual(first.Id, entry.TrackObservationId);
            if (lookups++ == 0)
            {
                var matching = await scenario.MappingAsync(spotify);
                Assert.Equal((1, 3), (matching.MatchingProcessedCount, matching.MatchingTotalCount));
            }
            return null;
        });

        Assert.Equal(2, lookups);
        var finished = await scenario.MappingAsync(spotify);
        Assert.Equal(("partial", 0, 0), (finished.LastSyncStatus, finished.MatchingProcessedCount, finished.MatchingTotalCount));
        Assert.Empty(spotify.Appends);
        Assert.Empty(spotify.Edits);

        async Task<TrackObservation> AddUnverifiedSongAsync(int number)
        {
            var song = await scenario.AddSongAsync(number, "youtube", addLocally: true);
            await using var db = scenario.Scope.NewContext();
            var id = ExternalId("spotify", number);
            await db.ProviderCatalogItems.Where(item => item.SourceType == "spotify" && item.ExternalId == id).ExecuteDeleteAsync();
            await db.Playlists.ExecuteUpdateAsync(setters => setters.SetProperty(playlist => playlist.SyncRevision,
                playlist => playlist.SyncRevision + 1));
            return song;
        }

        async Task RunAsync(Func<PlaylistEntry, Task<string?>> resolve, bool failCapture = false)
        {
            await using var db = scenario.Scope.NewContext();
            var provider = new ResolvingSpotifySource(scenario, resolve);
            if (failCapture) provider.ThrowOnNextCapture = new PlatformApiException("spotify_quota_exceeded", "Read quota.", 429);
            var coordinator = new PlaylistSyncCoordinator(db, [provider, scenario.YouTube], [spotify, scenario.YouTube],
                clock, NullLogger<PlaylistSyncCoordinator>.Instance);
            await coordinator.RunAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id, "spotify", default);
        }
    }

    private sealed class ResolvingSpotifySource(Scenario scenario, Func<PlaylistEntry, Task<string?>> resolve)
        : Source(scenario.Scope, scenario.Spotify.Link, scenario.Spotify.TokenVersion, scenario.SpotifyOriginal), IPlaylistSyncProvider
    {
        Task<string?> IPlaylistSyncProvider.ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => resolve(entry);
    }
}
