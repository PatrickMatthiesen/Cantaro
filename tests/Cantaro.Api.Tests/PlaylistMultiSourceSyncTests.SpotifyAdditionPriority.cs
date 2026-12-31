using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [Theory]
    [InlineData(false, 2, false, false)]
    [InlineData(false, 2, true, false)]
    [InlineData(true, 2, false, false)]
    [InlineData(true, 2, false, true)]
    [InlineData(true, 108, false, false)]
    public async Task SpotifySync_ConfirmsNewSongsBeforeReorderingSurvivors(
        bool heldRecordings, int reversedEntries, bool loseResponse, bool repeatAddition)
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true, cleanMembership: !heldRecordings);
        var spotify = Assert.IsType<SlotSource>(scenario.Spotify);
        await scenario.RunAsync("spotify");
        var before = spotify.Remote;
        var addition = await scenario.AddSongAsync(OriginalCount, repeatAddition ? "spotify" : "youtube", addLocally: true);
        var addedId = ExternalId("spotify", OriginalCount);
        var firstCopy = Assert.Single(await scenario.EntriesAsync(), entry => entry.ObservationId == addition.Id);
        await using (var db = scenario.Scope.NewContext())
        {
            // Move the affected rows out of the way of the unique position index.
            await db.PlaylistEntries.Where(entry => entry.Position < reversedEntries)
                .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Position, entry => entry.Position + OriginalCount + 1));
            await db.PlaylistEntries.Where(entry => entry.Position > OriginalCount)
                .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Position,
                    entry => OriginalCount + reversedEntries - entry.Position));
            if (repeatAddition)
            {
                (await db.Playlists.SingleAsync()).AllowDuplicateTracks = true;
                db.PlaylistEntries.Add(new PlaylistEntry
                {
                    Id = Guid.NewGuid(), PlaylistId = firstCopy.PlaylistId, OwnerUserId = firstCopy.OwnerUserId,
                    TrackId = firstCopy.TrackId, TrackObservationId = addition.Id, SourceService = "spotify",
                    Position = OriginalCount + 1
                });
                await db.SaveChangesAsync();
            }
            await db.Playlists.ExecuteUpdateAsync(setters => setters.SetProperty(playlist => playlist.SyncRevision,
                playlist => playlist.SyncRevision + 1));
        }
        spotify.LoseNextAppendResponse = loseResponse;

        await scenario.RunAsync("spotify");

        AssertAppend(spotify, before, addition);
        Assert.Empty(spotify.Edits);
        var appended = spotify.Remote;
        var link = await scenario.MappingAsync(spotify);
        if (loseResponse)
            Assert.NotNull(link.PendingWriteJson);
        else
        {
            Assert.Equal("pending", link.LastSyncStatus);
            Assert.NotNull(link.NextAttemptAt);
            Assert.Null(link.PendingWriteJson);
            await scenario.AssertExportAsync(spotify, addition, firstCopy.Id);
        }

        // The large reversal exercises prioritization when Spotify's move batch is full.
        if (reversedEntries > 2) return;

        await scenario.RunAsync("spotify");

        Assert.Single(spotify.Appends);
        Assert.Single(spotify.Edits);
        Assert.Equal(appended.Revision, Assert.Single(spotify.EditInputs).Revision);
        Assert.Equal(before.Tracks.Take(2).Reverse().Concat(before.Tracks.Skip(2)).Select(slot => slot.ExternalId)
            .Append(addedId), spotify.Remote.Tracks.Select(slot => slot.ExternalId));
        link = await scenario.MappingAsync(spotify);
        Assert.Null(link.PendingWriteJson);
        Assert.Null(link.NextAttemptAt);
        Assert.Equal(heldRecordings ? "partial" : "success", link.LastSyncStatus);
        if (repeatAddition)
            Assert.Equal(2, (await scenario.EntriesAsync()).Count(entry => entry.TrackId == addition.TrackId));
        if (heldRecordings)
            await scenario.AssertSourceAsync(spotify, scenario.SpotifyOriginal.Take(2).Reverse()
                .Concat(scenario.SpotifyOriginal.Skip(2)), scenario.SpotifyHolds());
    }
}
