using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [PostgresTheory]
    [InlineData("spotify", false)]
    [InlineData("youtube", false)]
    [InlineData("spotify", true)]
    [InlineData("youtube", true)]
    public async Task Sync_CombinedTargetedEditsAndVerifiedAppend(string service, bool loseResponse)
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, slotWriters: true);
        var spotify = service == "spotify";
        var source = Assert.IsType<SlotSource>(spotify ? scenario.Spotify : scenario.YouTube);
        var other = Assert.IsType<SlotSource>(spotify ? scenario.YouTube : scenario.Spotify);
        var originalReceipts = spotify ? scenario.SpotifyOriginal : scenario.YouTubeOriginal;
        var holds = spotify ? scenario.SpotifyHolds() : scenario.YouTubeHolds();
        await scenario.RunAsync();
        await scenario.AssertSourceAsync(source, originalReceipts, holds);
        var before = source.Remote;
        var capturesBefore = source.Captures;
        var otherBefore = other.Remote;
        var otherCaptures = other.Captures;

        const int removal = 23;
        const int swap = 15;
        await using (var db = scenario.Scope.NewContext())
        {
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(
                scenario.OriginalEntries[removal].Id, scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));
        }
        await using (var db = scenario.Scope.NewContext())
        {
            var first = await db.PlaylistEntries.SingleAsync(entry => entry.Id == scenario.OriginalEntries[swap].Id);
            var second = await db.PlaylistEntries.SingleAsync(entry => entry.Id == scenario.OriginalEntries[swap + 1].Id);
            first.Position = OriginalCount;
            await db.SaveChangesAsync();
            second.Position = swap;
            await db.SaveChangesAsync();
            first.Position = swap + 1;
            (await db.Playlists.SingleAsync()).SyncRevision++;
            await db.SaveChangesAsync();
        }
        var song = await scenario.AddSongAsync(OriginalCount, other.PlatformId, addLocally: true);
        var addedId = ExternalId(service, OriginalCount);
        var local = await scenario.EntriesAsync();
        var addedEntry = AssertImported(scenario, local, song);
        var expectedEntries = scenario.OriginalEntries.Where(entry => entry.Position != removal).Append(addedEntry).ToArray();
        (expectedEntries[swap], expectedEntries[swap + 1]) = (expectedEntries[swap + 1], expectedEntries[swap]);
        Assert.Equal(expectedEntries.Select((entry, position) => entry with { Position = position }), local);

        var removedSlots = before.Tracks.Where(slot => slot.Position != removal)
            .Select((slot, position) => slot with { Position = position }).ToArray();
        var editedSlots = removedSlots.ToArray();
        (editedSlots[swap], editedSlots[swap + 1]) = (editedSlots[swap + 1], editedSlots[swap]);
        editedSlots = editedSlots.Select((slot, position) => slot with { Position = position }).ToArray();
        var slotsBeforeAppend = spotify ? removedSlots : editedSlots;
        var receiptsById = originalReceipts.ToDictionary(item => item.ExternalId!);
        var retained = editedSlots.Select(slot => receiptsById[slot.ExternalId]).ToArray();
        PlaylistRemoteSnapshot? afterEdits = null;
        source.AfterEdit = _ =>
        {
            afterEdits = source.Remote;
            return Task.CompletedTask;
        };
        source.LoseNextAppendResponse = loseResponse;

        await scenario.RunAsync(service);

        var firstRun = await scenario.MappingAsync(source);
        Assert.True(source.Appends.Count == 1,
            $"Expected one {service} append following the edits. Sync was '{firstRun.LastSyncStatus}'. {firstRun.LastError}");
        Assert.Equal(spotify ? 1 : 2, source.Edits.Count);
        Assert.Equal(before.Revision, Assert.Single(source.EditInputs).Revision);
        Assert.NotNull(afterEdits);
        Assert.Equal(slotsBeforeAppend.Select(SlotIdentity), afterEdits.Tracks.Select(SlotIdentity));
        AssertAppend(source, afterEdits, song);
        Assert.Equal(spotify ? 0 : 1, source.EditConfirmations);
        Assert.Equal(local, await scenario.EntriesAsync());

        var addedSlot = source.Remote.Tracks[^1];
        var expectedRemote = editedSlots.Append(addedSlot).Select(SlotIdentity).ToArray();
        var expectedLocal = local;
        string? revisionBeforeMove = null;
        if (loseResponse)
        {
            Assert.Equal("error", firstRun.LastSyncStatus);
            Assert.NotNull(firstRun.NextAttemptAt);
            var pending = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(firstRun.PendingWriteJson));
            var write = Assert.IsType<PlaylistTrackWrite>(pending.TrackWrite);
            var append = Assert.IsType<PlaylistAppendCheckpoint>(write.Append);
            Assert.Null(append.Confirmation);
            Assert.Equal(afterEdits.Revision, pending.ProviderRevision);
            Assert.Equal(slotsBeforeAppend.Select(slot => slot.ExternalId), write.Before);
            Assert.Equal(slotsBeforeAppend.Select(slot => slot.RemoteItemId), append.SlotIds);
            Assert.Equal(slotsBeforeAppend.Select(slot => slot.ExternalId).Append(addedId), write.Target);
            Assert.Equal(spotify ? 1 : 2, append.PriorEdits?.Edit.Steps.Length);

            var capturesBeforeRecovery = source.Captures;
            var phone = await scenario.AddSongAsync(OriginalCount + 1, service);
            source.AddFromProvider(phone);
            expectedRemote = [.. expectedRemote, SlotIdentity(source.Remote.Tracks[^1])];
            revisionBeforeMove = source.Remote.Revision;
            await SetLinkAttemptTimeAsync(scenario, source, DateTimeOffset.UtcNow.AddMinutes(-1));

            await scenario.RunAsync(service);

            Assert.Equal(capturesBeforeRecovery + (spotify ? 2 : 1), source.Captures);
            var recoveredEntries = await scenario.EntriesAsync();
            var phoneEntry = AssertImported(scenario, recoveredEntries, phone);
            Assert.Equal(phoneEntry, recoveredEntries[^1]);
            Assert.Equal(local, recoveredEntries[..^1]);
            expectedLocal = recoveredEntries;
            Assert.Equal(phoneEntry.Id, (await scenario.OccurrencesAsync(source))[^1].EntryId);
        }
        else
        {
            Assert.Equal(capturesBefore + 2, source.Captures);
            if (spotify)
            {
                Assert.Equal("pending", firstRun.LastSyncStatus);
                Assert.NotNull(firstRun.NextAttemptAt);
                Assert.Null(firstRun.PendingWriteJson);
                revisionBeforeMove = source.Remote.Revision;
                await scenario.RunAsync(service);
            }
        }

        await AssertCombinedResultAsync();
        var verified = source.Remote;
        var revision = await scenario.LocalRevisionAsync();
        var capturesBeforeRepeat = source.Captures;

        await scenario.RunAsync(service);

        Assert.Equal(capturesBeforeRepeat + 1, source.Captures);
        Assert.Equal(verified, source.Remote);
        Assert.Equal(revision, await scenario.LocalRevisionAsync());
        await AssertCombinedResultAsync();
        Assert.Equal(otherCaptures, other.Captures);
        Assert.Empty(other.Edits);
        AssertNoWrites(other, otherBefore);

        async Task AssertCombinedResultAsync()
        {
            Assert.Equal(spotify ? 2 : 1, source.EditInputs.Count);
            if (spotify) Assert.Equal(revisionBeforeMove, source.EditInputs[1].Revision);
            Assert.Collection(source.Edits,
                edit => Assert.Equal(new SlotSource.AppliedEdit(SlotIdentity(before.Tracks[removal]), null), edit),
                edit => Assert.Equal(new SlotSource.AppliedEdit(SlotIdentity(before.Tracks[swap + 1]), swap), edit));
            Assert.Single(source.Appends);
            Assert.Empty(source.UnexpectedOperations);
            Assert.Equal(expectedRemote, source.Remote.Tracks.Select(SlotIdentity));
            Assert.Equal(expectedLocal, await scenario.EntriesAsync());
            Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
            await scenario.AssertSourceAsync(source, retained, holds);
            var link = await scenario.MappingAsync(source);
            Assert.Null(link.NextAttemptAt);
            var receipt = await scenario.ReceiptAsync(link);
            var added = Assert.Single(receipt.Items, item => item.ExternalId == addedId);
            Assert.Equal((song.TrackId, (Guid?)song.Id, addedSlot.RemoteItemId, addedEntry.Id),
                (added.TrackId, added.ObservationId, added.RemoteItemId, added.DestinationBinding!.EntryId));
            Assert.Equal(addedEntry.Id, (await scenario.OccurrencesAsync(source))[addedSlot.Position].EntryId);
        }
    }
}
