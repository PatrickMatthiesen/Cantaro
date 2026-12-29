using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Sync_YouTubeSlotRemovalReaddedAtSamePositionKeepsTheNewItem(bool staleFirst, bool bothVisible)
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true, cleanMembership: true);
        var youtube = Assert.IsType<SlotSource>(scenario.YouTube);
        var last = scenario.OriginalEntries[^1];
        var before = youtube.Remote;
        var removed = before.Tracks[^1];
        await using (var db = scenario.Scope.NewContext())
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(last.Id,
                scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));
        youtube.AfterEdit = _ =>
        {
            youtube.AddFromProvider(new TrackObservation
            {
                SourceType = "youtube", ExternalId = removed.ExternalId, MatchStatus = TrackMatchingStatuses.Matched
            });
            if (staleFirst)
                youtube.DelayedSnapshot = !bothVisible ? before : before with
                {
                    Tracks = [.. before.Tracks, youtube.Remote.Tracks[^1] with { Position = before.Tracks.Count }]
                };
            return Task.CompletedTask;
        };

        await scenario.RunAsync("youtube");

        Assert.Equal(SlotIdentity(removed), Assert.Single(youtube.Edits).Target);
        var replacement = youtube.Remote.Tracks[^1];
        Assert.NotEqual(removed.RemoteItemId, replacement.RemoteItemId);
        var pending = await scenario.MappingAsync(youtube);
        Assert.Equal("pending", pending.LastSyncStatus);
        if (staleFirst)
        {
            Assert.Equal("verifying_changes", pending.LastSyncIssueCode);
            Assert.NotNull(PlaylistSyncBaseline.Parse(pending.PendingWriteJson)?.TrackWrite?.Edit);
            youtube.DelayedSnapshot = null;
        }
        else
        {
            Assert.Null(pending.LastSyncIssueCode);
            Assert.Null(pending.PendingWriteJson);
        }
        youtube.AfterEdit = null;

        await scenario.RunAsync("youtube");

        var confirmed = await scenario.MappingAsync(youtube);
        Assert.True(confirmed.LastSyncStatus == "success", confirmed.LastSyncIssueCode ?? confirmed.LastError);
        Assert.Null(confirmed.PendingWriteJson);
        Assert.Equal(replacement.RemoteItemId, (await scenario.ReceiptAsync(confirmed)).Items[^1].RemoteItemId);
        var merged = await scenario.EntriesAsync();
        Assert.Equal(scenario.OriginalEntries[..^1], merged[..^1]);
        Assert.Equal(last.TrackId, merged[^1].TrackId);
        await scenario.RunAsync("youtube");
        Assert.Equal(merged, await scenario.EntriesAsync());
        Assert.Single(youtube.Edits);
        Assert.Empty(youtube.Appends);
        Assert.Empty(youtube.UnexpectedOperations);
    }

    [PostgresTheory]
    [InlineData("spotify", true, false)]
    [InlineData("youtube", true, false)]
    [InlineData("spotify", false, false)]
    [InlineData("youtube", false, false)]
    [InlineData("spotify", true, true)]
    [InlineData("youtube", true, true)]
    public async Task Sync_InterruptedTargetedEditsResumeFromFreshMembership(
        string service, bool removeFirst, bool failAfterCheckpoint)
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, slotWriters: true);
        var source = Assert.IsType<SlotSource>(service == "spotify" ? scenario.Spotify : scenario.YouTube);
        var other = Assert.IsType<SlotSource>(service == "spotify" ? scenario.YouTube : scenario.Spotify);
        var originalReceipts = service == "spotify" ? scenario.SpotifyOriginal : scenario.YouTubeOriginal;
        var holds = service == "spotify" ? scenario.SpotifyHolds() : scenario.YouTubeHolds();
        await scenario.RunAsync();
        await scenario.AssertSourceAsync(source, originalReceipts, holds);
        var before = source.Remote;
        var otherBefore = other.Remote;
        var otherCaptures = other.Captures;
        var baselineBefore = (await scenario.MappingAsync(source)).BaselineJson;

        const int removal = 23;
        const int firstSwap = 15;
        const int secondSwap = 30;
        var local = scenario.OriginalEntries.ToList();
        if (removeFirst)
        {
            await using var db = scenario.Scope.NewContext();
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(local[removal].Id,
                scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));
            local.RemoveAt(removal);
        }

        var adjustedSecondSwap = secondSwap - (removeFirst ? 1 : 0);
        await using (var db = scenario.Scope.NewContext())
        {
            foreach (var position in new[] { firstSwap, adjustedSecondSwap })
            {
                var first = await db.PlaylistEntries.SingleAsync(entry => entry.Id == local[position].Id);
                var second = await db.PlaylistEntries.SingleAsync(entry => entry.Id == local[position + 1].Id);
                first.Position = OriginalCount;
                await db.SaveChangesAsync();
                second.Position = position;
                await db.SaveChangesAsync();
                first.Position = position + 1;
                await db.SaveChangesAsync();
                (local[position], local[position + 1]) = (local[position + 1], local[position]);
            }
            (await db.Playlists.SingleAsync()).SyncRevision++;
            await db.SaveChangesAsync();
        }
        var expectedEntries = local.Select((entry, position) => entry with { Position = position }).ToArray();
        Assert.Equal(expectedEntries, await scenario.EntriesAsync());

        PlaylistSlotEdit[] expectedSteps =
        [
            .. (removeFirst ? new[] { new PlaylistSlotEdit(removal, null) } : []),
            new(adjustedSecondSwap + 1, adjustedSecondSwap),
            new(firstSwap + 1, firstSwap)
        ];
        var expectedSlots = before.Tracks.Where(slot => !removeFirst || slot.Position != removal).ToArray();
        (expectedSlots[firstSwap], expectedSlots[firstSwap + 1]) = (expectedSlots[firstSwap + 1], expectedSlots[firstSwap]);
        (expectedSlots[adjustedSecondSwap], expectedSlots[adjustedSecondSwap + 1]) =
            (expectedSlots[adjustedSecondSwap + 1], expectedSlots[adjustedSecondSwap]);

        string? initialIntent = null;
        string? checkpointBeforeFailure = null;
        source.BeforeEdit = async index =>
        {
            if (index == 0) initialIntent = (await scenario.MappingAsync(source)).PendingWriteJson;
            if (index == 1 && failAfterCheckpoint)
            {
                checkpointBeforeFailure = (await scenario.MappingAsync(source)).PendingWriteJson;
                throw new HttpRequestException("The second edit failed before the provider applied it.");
            }
        };
        source.AfterEdit = index => index == 0 && !failAfterCheckpoint
            ? throw new HttpRequestException("The provider applied the first edit before its response was lost.")
            : Task.CompletedTask;

        await scenario.RunAsync(service);

        AssertIntent(initialIntent, before, expectedSlots, expectedSteps, 0, null);
        var interrupted = await scenario.MappingAsync(source);
        Assert.Equal("error", interrupted.LastSyncStatus);
        Assert.Equal(PlaylistSyncIssue.WriteUncertain, interrupted.LastSyncIssueCode);
        Assert.Equal(PlaylistSyncIssue.UnverifiedChangeMessage, interrupted.LastError);
        Assert.NotNull(interrupted.NextAttemptAt);
        Assert.Equal(baselineBefore, interrupted.BaselineJson);
        var completed = failAfterCheckpoint ? 1 : 0;
        var partial = source.Remote;
        var firstStep = expectedSteps[0];
        var firstTarget = before.Tracks[firstStep.Position];
        var partialSlots = before.Tracks.ToList();
        partialSlots.RemoveAt(firstStep.Position);
        if (firstStep.MoveTo is { } destination) partialSlots.Insert(destination, firstTarget);
        Assert.Equal(Positioned(partialSlots), partial.Tracks.Select(SlotIdentity));
        Assert.Equal(new SlotSource.AppliedEdit(SlotIdentity(firstTarget), firstStep.MoveTo), Assert.Single(source.Edits));
        Assert.Single(source.EditInputs);
        Assert.Equal(expectedEntries, await scenario.EntriesAsync());
        var lastRevision = failAfterCheckpoint && service == "spotify" ? partial.Revision : null;
        AssertIntent(interrupted.PendingWriteJson, before, expectedSlots, expectedSteps, completed, lastRevision);
        Assert.Equal(failAfterCheckpoint ? checkpointBeforeFailure : initialIntent, interrupted.PendingWriteJson);

        // A provider-side addition arrives while the failed link is waiting to retry.
        TrackObservation? independent = null;
        if (failAfterCheckpoint)
        {
            independent = await scenario.AddSongAsync(OriginalCount, service);
            source.AddFromProvider(independent);
        }
        var retryInput = source.Remote;
        PlaylistRemoteTrack[] intendedRetrySlots = independent is null ? expectedSlots : [.. expectedSlots, retryInput.Tracks[^1]];
        string? retryIntent = null;
        source.BeforeEdit = async index =>
        {
            if (index == 0) retryIntent = (await scenario.MappingAsync(source)).PendingWriteJson;
        };
        source.AfterEdit = null;
        await SetLinkAttemptTimeAsync(scenario, source, DateTimeOffset.UtcNow.AddMinutes(-1));

        await scenario.RunAsync(service);

        var saved = await scenario.MappingAsync(source);
        Assert.True(source.EditInputs.Count == 2,
            $"Expected a fresh {service} edit request, got {source.EditInputs.Count}. Sync was '{saved.LastSyncStatus}'. {saved.LastError}");
        Assert.Equal(retryInput.Revision, source.EditInputs[1].Revision);
        Assert.Equal(retryInput.Tracks.Select(SlotIdentity), source.EditInputs[1].Tracks.Select(SlotIdentity));
        AssertIntent(retryIntent, retryInput, intendedRetrySlots, expectedSteps[1..], 0, null);
        Assert.Equal(Positioned(intendedRetrySlots), source.Remote.Tracks.Select(SlotIdentity));

        var expectedTargets = removeFirst ? new[] { removal, secondSwap + 1, firstSwap + 1 } : [secondSwap + 1, firstSwap + 1];
        Assert.Equal(expectedTargets.Select(number => ExternalId(service, number)), source.Edits.Select(edit => edit.Target.ExternalId));
        Assert.Equal(expectedSteps.Select(step => step.MoveTo), source.Edits.Select(edit => edit.MoveTo));
        var receiptsById = originalReceipts.ToDictionary(item => item.ExternalId!);
        var retained = expectedSlots.Select(slot => receiptsById[slot.ExternalId]).ToArray();
        await scenario.AssertSourceAsync(source, retained, holds);
        var entries = await scenario.EntriesAsync();
        if (independent is not null)
            Assert.Equal(AssertImported(scenario, entries, independent), entries[^1]);
        Assert.Equal(expectedEntries, independent is null ? entries : entries[..^1]);

        var verified = source.Remote;
        var localRevision = await scenario.LocalRevisionAsync();
        await scenario.RunAsync(service);

        Assert.Equal(verified, source.Remote);
        Assert.Equal(2, source.EditInputs.Count);
        Assert.Equal(expectedSteps.Length, source.Edits.Count);
        Assert.Empty(source.Appends);
        Assert.Empty(source.UnexpectedOperations);
        Assert.Equal(entries, await scenario.EntriesAsync());
        Assert.Equal(localRevision, await scenario.LocalRevisionAsync());
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
        await scenario.AssertSourceAsync(source, retained, holds);
        Assert.Equal(otherCaptures, other.Captures);
        Assert.Empty(other.Edits);
        AssertNoWrites(other, otherBefore);

        void AssertIntent(string? json, PlaylistRemoteSnapshot input, IReadOnlyList<PlaylistRemoteTrack> target,
            PlaylistSlotEdit[] steps, int checkpoint, string? revision)
        {
            var pending = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(json));
            var write = Assert.IsType<PlaylistTrackWrite>(pending.TrackWrite);
            var edit = Assert.IsType<PlaylistEditCheckpoint>(write.Edit);
            Assert.Equal(input.Revision, pending.ProviderRevision);
            Assert.Equal((source.Account, source.Link.Id, input.Id), (edit.Account, edit.MappingId, edit.PlaylistId));
            Assert.Equal(input.Tracks.Select(slot => slot.ExternalId), write.Before);
            Assert.Equal(target.Select(slot => slot.ExternalId), write.Target);
            Assert.Equal(input.Tracks.Where(slot => !slot.IsAvailable).Select(slot => slot.ExternalId), write.Unavailable);
            Assert.Equal(input.Tracks.Select(slot => slot.RemoteItemId), edit.SlotIds);
            Assert.Equal(input.Tracks.Where(slot => !slot.IsAvailable).Select(slot => slot.Position), edit.UnavailablePositions);
            Assert.Equal(steps, edit.Steps);
            Assert.Equal((checkpoint, revision), (edit.Completed, edit.LastRevision));
        }

        static IEnumerable<SlotState> Positioned(IEnumerable<PlaylistRemoteTrack> slots)
            => slots.Select((slot, position) => SlotIdentity(slot with { Position = position }));
    }
}
