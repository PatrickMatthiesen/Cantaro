using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [PostgresFact]
    public async Task RecordingChoicesClearOnlyThoseWarningsAndSurviveTheNextSyncUntilUndo()
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, slotWriters: true);
        var scope = scenario.Scope;
        var spotify = scenario.Spotify.Remote;
        var youtube = scenario.YouTube.Remote;
        await scenario.RunAsync();

        var status = await StatusAsync();
        var spotifyMatches = status.Links.Single(link => link.Service == "spotify").HeldSongs!;
        var youtubeMatch = Assert.Single(status.Links.Single(link => link.Service == "youtube").HeldSongs!);
        Assert.Equal(DisagreementPositions.Length, spotifyMatches.Count);
        foreach (var song in spotifyMatches)
        {
            status = await DecideAsync("spotify", song, "keep");
            var current = status.Links.Single(link => link.Service == "spotify");
            if (current.HeldSongs!.Any(item => item.Decision is null))
                Assert.Equal(PlaylistSyncIssue.RecordingConflict, current.IssueCode);
        }
        Assert.Null(status.Links.Single(link => link.Service == "spotify").IssueCode);
        Assert.Equal(PlaylistSyncIssue.DuplicateMatch, status.Links.Single(link => link.Service == "youtube").IssueCode);
        await DecideAsync("youtube", youtubeMatch, "keep");
        for (var pass = 0; pass < 2; pass++)
        {
            await scenario.RunAsync();
            status = await StatusAsync();
            foreach (var source in new[] { scenario.Spotify, scenario.YouTube })
            {
                var persisted = await scenario.MappingAsync(source);
                Assert.Null(persisted.LastSyncIssueCode);
                Assert.Null(persisted.LastError);
                Assert.Equal(persisted.UnresolvedCount == 0 ? "success" : "partial", persisted.LastSyncStatus);
                Assert.Equal(await scenario.LocalRevisionAsync(), persisted.CanonicalRevision);
                var reported = status.Links.Single(link => link.Service == source.PlatformId);
                Assert.Null(reported.IssueCode);
                Assert.Equal(persisted.LastSyncStatus, reported.LastSyncStatus);
                Assert.All(reported.HeldSongs!, song => Assert.Equal("keep", song.Decision));
            }
        }

        var kept = Assert.Single(status.Links.Single(link => link.Service == "youtube").HeldSongs!);
        var afterUndo = await DecideAsync("youtube", kept, "undo");
        Assert.Equal(PlaylistSyncIssue.DuplicateMatch, afterUndo.Links.Single(link => link.Service == "youtube").IssueCode);
        await scenario.RunAsync();
        Assert.Equal(PlaylistSyncIssue.DuplicateMatch, (await scenario.MappingAsync(scenario.YouTube)).LastSyncIssueCode);
        Assert.Null((await scenario.MappingAsync(scenario.Spotify)).LastSyncIssueCode);
        Assert.Equal(scenario.OriginalEntries, await scenario.EntriesAsync());
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
        AssertNoWrites(scenario.Spotify, spotify);
        AssertNoWrites(scenario.YouTube, youtube);

        async Task<PlaylistSyncStatus> StatusAsync()
        {
            await using var db = scope.NewContext();
            var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, scenario.YouTube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            return await lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default);
        }

        async Task<PlaylistSyncStatus> DecideAsync(string service, PlaylistHeldSong song, string choice)
        {
            var link = service == "spotify" ? scenario.Spotify.Link : scenario.YouTube.Link;
            await using var db = scope.NewContext();
            var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, scenario.YouTube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            return await lifecycle.DecideRecordingAsync(scope.UserId, scope.Playlist.Id, link.Id, song.EntryId,
                Assert.IsType<string>(song.PreviewToken), choice, default);
        }
    }
}
