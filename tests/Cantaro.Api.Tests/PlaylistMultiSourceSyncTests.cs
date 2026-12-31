using System.Globalization;
using System.Data.Common;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistMultiSourceSyncTests : PlaylistUnmatchedReviewTestBase
{
    private const int OriginalCount = 445;
    private const int DuplicatePosition = 399;
    private const int DuplicateCandidatePosition = 401;
    private const int ProtectedOmittedPosition = 252;
    private const int FirstSwappedYouTubeSlot = 30;
    private static readonly int[] DisagreementPositions = Enumerable.Range(0, 13).Select(index => 17 + 29 * index).ToArray();
    private static readonly int[] UnavailableSongNumbers = [111, 360];

    [PostgresFact]
    public async Task SyncNow_ImportedSongReachesTheOtherPlatformOnTheNextScheduledRunOnlyOnce()
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true);
        var scope = scenario.Scope;
        var song = await scenario.AddSongAsync(OriginalCount, "spotify");
        scenario.Spotify.AddFromProvider(song);
        var youtubeBefore = scenario.YouTube.Remote;
        var before = DateTimeOffset.UtcNow;
        await using (var db = scope.NewContext())
        {
            var playlist = await db.Playlists.SingleAsync();
            playlist.SyncEnabled = true;
            playlist.NextSyncAt = before.AddDays(1);
            await db.SaveChangesAsync();
            await scenario.Coordinator(db).RequestLinkSyncAsync(scope.UserId, playlist.Id, "spotify", default);
        }
        await using (var db = scope.NewContext())
            await scenario.Coordinator(db).RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id,
                scenario.Spotify.Link.Id, automaticEnabled: true, default);
        AssertImported(scenario, await scenario.EntriesAsync(), song);
        Assert.Equal(0, scenario.YouTube.Captures);
        AssertNoWrites(scenario.YouTube, youtubeBefore);

        await using (var db = scope.NewContext())
        {
            var playlist = await db.Playlists.SingleAsync();
            Assert.InRange(playlist.NextSyncAt!.Value, before.AddSeconds(29), DateTimeOffset.UtcNow.AddSeconds(31));
            playlist.NextSyncAt = before; // Make the scheduled run due without waiting for wall time.
            await db.SaveChangesAsync();
        }
        await using (var db = scope.NewContext())
            await scenario.Coordinator(db).RunScheduledPlaylistAsync(scope.UserId, scope.Playlist.Id, default);
        AssertAppend(scenario.YouTube, youtubeBefore, song);
        var daily = await scenario.NextSyncAtAsync();
        Assert.True(daily > before.AddHours(23));
        await scenario.RunAsync("spotify");
        Assert.Equal(daily, await scenario.NextSyncAtAsync());
        await scenario.RunAsync();
        AssertAppend(scenario.YouTube, youtubeBefore, song);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ScheduledSync_AutomaticYouTubeContinuationWaitsUntilManualRequest(
        bool playlistEnabled, bool automaticEnabled)
    {
        await using var scenario = await Scenario.CreateAsync();
        var scope = scenario.Scope;
        var spotify = scenario.Spotify;
        var youtube = scenario.YouTube;
        var first = await scenario.AddSongAsync(OriginalCount, "spotify", addLocally: true);
        var second = await scenario.AddSongAsync(OriginalCount + 1, "spotify", addLocally: true);
        spotify.AddFromProvider(first);
        spotify.AddFromProvider(second);
        var spotifyBefore = spotify.Remote;
        var youtubeBefore = youtube.Remote;
        await SetPlaylistSyncEnabledAsync(scenario, enabled: true);

        await using var services = CreateSchedulerServices(scenario);
        using (var scheduler = CreateScheduler(services, automaticEnabled: true))
            Assert.True(await scheduler.ProcessNextAsync(default));

        AssertAppend(youtube, youtubeBefore, first);
        var pending = await scenario.MappingAsync(youtube);
        Assert.Equal("pending", pending.LastSyncStatus);
        Assert.True(pending.AutomaticAttempt);
        Assert.NotNull(pending.NextAttemptAt);
        var youtubeAfterFirst = youtube.Remote;
        var spotifyCaptures = spotify.Captures;
        var youtubeCaptures = youtube.Captures;

        if (!playlistEnabled) await SetPlaylistSyncEnabledAsync(scenario, enabled: false);
        await SetYouTubeAttemptTimeAsync(scenario, DateTimeOffset.UtcNow.AddMinutes(-1));
        using var pausedScheduler = CreateScheduler(services, automaticEnabled);
        Assert.False(await pausedScheduler.ProcessNextAsync(default));
        await using (var db = scope.NewContext())
            await scenario.Coordinator(db).RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id,
                youtube.Link.Id, automaticEnabled, default);
        AssertAppend(youtube, youtubeBefore, first);
        Assert.Equal(spotifyCaptures, spotify.Captures);
        Assert.Equal(youtubeCaptures, youtube.Captures);
        Assert.True((await scenario.MappingAsync(youtube)).AutomaticAttempt);

        var passiveUntil = DateTimeOffset.UtcNow.AddHours(1);
        await SetYouTubeAttemptTimeAsync(scenario, passiveUntil);
        await using (var db = scope.NewContext())
            await scenario.Coordinator(db).RequestLinkSyncAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
        var requested = await scenario.MappingAsync(youtube);
        Assert.False(requested.AutomaticAttempt);
        Assert.True(requested.NextAttemptAt < passiveUntil);

        Assert.True(await pausedScheduler.ProcessNextAsync(default));
        Assert.False(await pausedScheduler.ProcessNextAsync(default));

        Assert.Equal(2, youtube.Appends.Count);
        var remainder = youtube.Appends[1];
        var secondVideo = ExternalId("youtube", SongNumber(second.ExternalId));
        Assert.Equal(youtubeAfterFirst.Revision, remainder.Expected.Revision);
        Assert.Equal(youtubeAfterFirst.Tracks.Select(SlotIdentity), remainder.Expected.Tracks.Select(SlotIdentity));
        Assert.Equal(secondVideo, Assert.Single(remainder.ExternalIds));
        Assert.Equal(secondVideo, youtube.Remote.Tracks[^1].ExternalId);
        Assert.Empty(youtube.UnexpectedOperations);
        Assert.Null((await scenario.MappingAsync(youtube)).NextAttemptAt);
        Assert.Equal(spotifyCaptures, spotify.Captures);
        AssertNoWrites(spotify, spotifyBefore);
    }

    [Fact]
    public async Task SyncNow_ManualYouTubeContinuationRunsWithAutomaticSyncDisabled()
    {
        await using var scenario = await Scenario.CreateAsync();
        var scope = scenario.Scope;
        var spotifyBefore = scenario.Spotify.Remote;
        var youtube = scenario.YouTube;
        var youtubeBefore = youtube.Remote;
        var first = await scenario.AddSongAsync(OriginalCount, "spotify", addLocally: true);
        await scenario.AddSongAsync(OriginalCount + 1, "spotify", addLocally: true);
        await SetPlaylistSyncEnabledAsync(scenario, enabled: false);

        await using (var db = scope.NewContext())
            await scenario.Coordinator(db).RequestLinkSyncAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
        await using var services = CreateSchedulerServices(scenario);
        using var scheduler = CreateScheduler(services, automaticEnabled: false);
        Assert.True(await scheduler.ProcessNextAsync(default));

        AssertAppend(youtube, youtubeBefore, first);
        var pending = await scenario.MappingAsync(youtube);
        Assert.Equal("pending", pending.LastSyncStatus);
        Assert.False(pending.AutomaticAttempt);
        Assert.NotNull(pending.NextAttemptAt);
        await SetYouTubeAttemptTimeAsync(scenario, DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.True(await scheduler.ProcessNextAsync(default));
        Assert.False(await scheduler.ProcessNextAsync(default));

        Assert.Equal(2, youtube.Appends.Count);
        Assert.Equal(ExternalId("youtube", OriginalCount + 1), Assert.Single(youtube.Appends[1].ExternalIds));
        Assert.Empty(youtube.UnexpectedOperations);
        Assert.Null((await scenario.MappingAsync(youtube)).NextAttemptAt);
        Assert.Equal(0, scenario.Spotify.Captures);
        AssertNoWrites(scenario.Spotify, spotifyBefore);
    }

    [Theory]
    [InlineData(false, "bidirectional")]
    [InlineData(true, "import_only")]
    [InlineData(true, "bidirectional")]
    public async Task SingleSourceImport_RespectsDisabledSyncDirectionAndCooldown(bool enabled, string otherMode)
    {
        await using var scenario = await Scenario.CreateAsync();
        var song = await scenario.AddSongAsync(OriginalCount, "spotify");
        scenario.Spotify.AddFromProvider(song);
        var before = DateTimeOffset.UtcNow;
        var tomorrow = before.AddDays(1);
        var retry = before.AddHours(1);
        await using (var db = scenario.Scope.NewContext())
        {
            var playlist = await db.Playlists.SingleAsync();
            playlist.SyncEnabled = enabled;
            playlist.NextSyncAt = enabled ? tomorrow : null;
            var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == scenario.YouTube.Link.Id);
            link.SyncMode = otherMode;
            link.LastSyncStatus = "rate_limited";
            link.NextAttemptAt = retry;
            await db.SaveChangesAsync();
        }
        await scenario.RunAsync("spotify");
        AssertImported(scenario, await scenario.EntriesAsync(), song);
        Assert.Equal(0, scenario.YouTube.Captures);
        Assert.Equal(retry, (await scenario.MappingAsync(scenario.YouTube)).NextAttemptAt);
        var next = await scenario.NextSyncAtAsync();
        if (enabled && otherMode == "bidirectional")
            Assert.InRange(next!.Value, before.AddSeconds(30), DateTimeOffset.UtcNow.AddSeconds(30));
        else
            Assert.Equal(enabled ? tomorrow : null, next);
    }

    [Fact]
    public async Task Sync_BothSourcesExchangeIndependentAdditionsAndPreserveHeldAndUnavailableSlots()
    {
        await using var scenario = await Scenario.CreateAsync();
        var spotifySong = await scenario.AddSongAsync(OriginalCount, "spotify");
        var youtubeSong = await scenario.AddSongAsync(OriginalCount + 1, "youtube");
        scenario.Spotify.AddFromProvider(spotifySong);
        scenario.YouTube.AddFromProvider(youtubeSong);
        var spotifyBefore = scenario.Spotify.Remote;
        var youtubeBefore = scenario.YouTube.Remote;

        await scenario.RunAsync();

        await scenario.AssertSourceAsync(scenario.Spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        AssertAppend(scenario.Spotify, spotifyBefore, youtubeSong);
        AssertAppend(scenario.YouTube, youtubeBefore, spotifySong);
        var entries = await scenario.EntriesAsync();
        Assert.Equal(OriginalCount + 2, entries.Length);
        Assert.Equal(scenario.OriginalEntries, entries.Where(entry => entry.ObservationId != spotifySong.Id
            && entry.ObservationId != youtubeSong.Id).Select((entry, position) => entry with { Position = position }));
        var spotifyEntry = AssertImported(scenario, entries, spotifySong);
        var youtubeEntry = AssertImported(scenario, entries, youtubeSong);
        await scenario.AssertExportAsync(scenario.Spotify, youtubeSong, youtubeEntry.Id);
        await scenario.AssertExportAsync(scenario.YouTube, spotifySong, spotifyEntry.Id);

        await scenario.RunAsync();

        Assert.Equal(entries, await scenario.EntriesAsync());
        AssertAppend(scenario.Spotify, spotifyBefore, youtubeSong);
        AssertAppend(scenario.YouTube, youtubeBefore, spotifySong);
        await scenario.AssertSourceAsync(scenario.Spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        await scenario.AssertExportAsync(scenario.Spotify, youtubeSong, youtubeEntry.Id);
        await scenario.AssertExportAsync(scenario.YouTube, spotifySong, spotifyEntry.Id);
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("cooldown")]
    [InlineData("incomplete")]
    public async Task Sync_LocalRemovalAndReorderReachBothPlatformsWithoutEditingPinnedSlots(string youtubeState)
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true);
        var spotify = Assert.IsType<SlotSource>(scenario.Spotify);
        var youtube = Assert.IsType<SlotSource>(scenario.YouTube);
        await scenario.RunAsync();
        await scenario.AssertSourceAsync(spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        await scenario.AssertSourceAsync(youtube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        var spotifyBefore = spotify.Remote;
        var youtubeBefore = youtube.Remote;
        var youtubeCaptures = youtube.Captures;
        var youtubeBaseline = (await scenario.MappingAsync(youtube)).BaselineJson;
        var removed = scenario.OriginalEntries[23];
        var first = scenario.OriginalEntries[15];
        var second = scenario.OriginalEntries[16];
        var expectedEntries = scenario.OriginalEntries.Where(entry => entry.Id != removed.Id).ToArray();
        (expectedEntries[15], expectedEntries[16]) = (expectedEntries[16], expectedEntries[15]);
        expectedEntries = expectedEntries.Select((entry, position) => entry with { Position = position }).ToArray();
        var retry = DateTimeOffset.UtcNow.AddHours(1);

        await using (var db = scenario.Scope.NewContext())
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(removed.Id,
                scenario.Scope.Playlist.Id, scenario.Scope.UserId, default));
        await using (var db = scenario.Scope.NewContext())
        {
            await SwapLocalEntriesAsync(db, first, second);
            if (youtubeState == "cooldown")
            {
                var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == youtube.Link.Id);
                link.LastSyncStatus = "rate_limited";
                link.NextAttemptAt = retry;
            }
            await db.SaveChangesAsync();
        }
        youtube.ReturnIncompleteCapture = youtubeState == "incomplete";

        await scenario.RunAsync();

        await AssertEditedAsync(spotify, spotifyBefore, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        Assert.Equal(expectedEntries, await scenario.EntriesAsync());
        if (youtubeState != "healthy")
        {
            Assert.Empty(youtube.Edits);
            AssertNoWrites(youtube, youtubeBefore);
            var blocked = await scenario.MappingAsync(youtube);
            Assert.Equal(youtubeBaseline, blocked.BaselineJson);
            Assert.Equal(youtubeCaptures + (youtubeState == "incomplete" ? 1 : 0), youtube.Captures);
            Assert.Equal(youtubeState == "cooldown" ? "rate_limited" : "error", blocked.LastSyncStatus);
            Assert.NotNull(blocked.NextAttemptAt);
            if (youtubeState == "cooldown") Assert.Equal(retry, blocked.NextAttemptAt);

            youtube.ReturnIncompleteCapture = false;
            await SetYouTubeAttemptTimeAsync(scenario, DateTimeOffset.UtcNow.AddMinutes(-1));
            await scenario.RunAsync();
        }
        await AssertEditedAsync(youtube, youtubeBefore, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        var verified = (spotify.Remote, youtube.Remote);
        var revision = await scenario.LocalRevisionAsync();

        await scenario.RunAsync();

        Assert.Equal(verified, (spotify.Remote, youtube.Remote));
        Assert.Equal(revision, await scenario.LocalRevisionAsync());
        Assert.Equal(expectedEntries, await scenario.EntriesAsync());
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
        await AssertEditedAsync(spotify, spotifyBefore, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        await AssertEditedAsync(youtube, youtubeBefore, scenario.YouTubeOriginal, scenario.YouTubeHolds());

        async Task AssertEditedAsync(SlotSource source, PlaylistRemoteSnapshot before,
            PlaylistSyncItem[] original, IEnumerable<Hold> holds)
        {
            var link = await scenario.MappingAsync(source);
            Assert.True(source.Edits.Count == 2,
                $"Expected two {source.PlatformId} slot edits, got {source.Edits.Count}. Sync was '{link.LastSyncStatus}'. {link.LastError}");
            var removedId = ExternalId(source.PlatformId, removed.Position);
            var deletion = Assert.Single(source.Edits, edit => edit.MoveTo is null);
            Assert.Equal(removedId, deletion.Target.ExternalId);
            var move = Assert.Single(source.Edits, edit => edit.MoveTo is not null);
            Assert.Contains(move.Target.ExternalId, new[] { ExternalId(source.PlatformId, first.Position),
                ExternalId(source.PlatformId, second.Position) });
            var pinned = DisagreementPositions.Concat([DuplicatePosition, DuplicateCandidatePosition]);
            Assert.All(source.Edits, edit =>
            {
                Assert.True(edit.Target.IsAvailable);
                Assert.DoesNotContain(SongNumber(edit.Target.ExternalId), pinned);
            });
            var expectedSlots = before.Tracks.Where(slot => slot.ExternalId != removedId).ToArray();
            (expectedSlots[15], expectedSlots[16]) = (expectedSlots[16], expectedSlots[15]);
            Assert.Equal(expectedSlots.Select((slot, position) => SlotIdentity(slot with { Position = position })),
                source.Remote.Tracks.Select(SlotIdentity));
            Assert.Empty(source.Appends);
            Assert.Empty(source.UnexpectedOperations);
            var receiptsById = original.ToDictionary(item => item.ExternalId!);
            await scenario.AssertSourceAsync(source,
                expectedSlots.Select(slot => receiptsById[slot.ExternalId]), holds);
        }
    }

    [Fact]
    public async Task Sync_YouTubeAcceptedSlotEditsSurviveIncompleteConfirmationWithoutReplay()
    {
        await using var scenario = await Scenario.CreateAsync(slotWriters: true);
        var scope = scenario.Scope;
        var youtube = Assert.IsType<SlotSource>(scenario.YouTube);
        await scenario.RunAsync();
        await scenario.AssertSourceAsync(youtube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        var before = youtube.Remote;
        var capturesBefore = youtube.Captures;
        var baselineBefore = (await scenario.MappingAsync(youtube)).BaselineJson;
        var removed = scenario.OriginalEntries[23];
        var first = scenario.OriginalEntries[15];
        var second = scenario.OriginalEntries[16];
        await using (var db = scope.NewContext())
        {
            Assert.True(await new MusicLibraryQueryService(db).RemoveEntryFromPlaylistAsync(removed.Id,
                scope.Playlist.Id, scope.UserId, default));
            await SwapLocalEntriesAsync(db, first, second);
            await db.SaveChangesAsync();
        }
        var expectedEntries = await scenario.EntriesAsync();
        var localRevision = await scenario.LocalRevisionAsync();
        var expectedSlots = before.Tracks.Where(slot => slot.Position != removed.Position).ToArray();
        (expectedSlots[first.Position], expectedSlots[second.Position]) =
            (expectedSlots[second.Position], expectedSlots[first.Position]);

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        youtube.BeforeEdit = async index =>
        {
            var link = await scenario.MappingAsync(youtube);
            var write = Assert.IsType<PlaylistTrackWrite>(PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.TrackWrite);
            var edit = Assert.IsType<PlaylistEditCheckpoint>(write.Edit);
            Assert.Equal(index, edit.Completed);
            Assert.Null(write.YouTubeAcceptedAt);
        };
        youtube.AfterEdit = index =>
        {
            if (index == 1) youtube.ThrowOnNextCapture = new PlatformApiException(
                "incomplete_playlist", "The provider returned an incomplete playlist.", 503);
            return Task.CompletedTask;
        };

        await using (var db = scope.NewContext())
            await scenario.Coordinator(db, clock).RunAsync(scope.UserId, scope.Playlist.Id, "youtube", default);

        Assert.Equal(capturesBefore + 2, youtube.Captures);
        Assert.Null(youtube.ThrowOnNextCapture);
        Assert.Single(youtube.EditInputs);
        Assert.Equal(2, youtube.Edits.Count);
        var deletion = Assert.Single(youtube.Edits, edit => edit.MoveTo is null);
        Assert.Equal(SlotIdentity(before.Tracks[removed.Position]), deletion.Target);
        Assert.Single(youtube.Edits, edit => edit.MoveTo is not null);
        var applied = youtube.Remote;
        Assert.Equal(expectedSlots.Select((slot, position) => SlotIdentity(slot with { Position = position })),
            applied.Tracks.Select(SlotIdentity));
        var pending = await scenario.MappingAsync(youtube);
        Assert.Equal(("pending", PlaylistSyncIssue.VerifyingChanges), (pending.LastSyncStatus, pending.LastSyncIssueCode));
        Assert.Null(pending.LastError);
        Assert.Equal(clock.GetUtcNow().AddSeconds(1), pending.NextAttemptAt);
        Assert.Equal(baselineBefore, pending.BaselineJson);
        Assert.Equal(scenario.YouTubeOriginal, (await scenario.ReceiptAsync(pending)).Items);
        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(pending.PendingWriteJson));
        var pendingWrite = Assert.IsType<PlaylistTrackWrite>(intent.TrackWrite);
        var pendingEdit = Assert.IsType<PlaylistEditCheckpoint>(pendingWrite.Edit);
        Assert.Equal(before.Revision, intent.ProviderRevision);
        Assert.False(pendingWrite.Completed);
        Assert.Equal(clock.GetUtcNow(), pendingWrite.YouTubeAcceptedAt);
        Assert.Equal(before.Tracks.Select(slot => slot.ExternalId), pendingWrite.Before);
        Assert.Equal(expectedSlots.Select(slot => slot.ExternalId), pendingWrite.Target);
        Assert.Equal(before.Tracks.Select(slot => slot.RemoteItemId), pendingEdit.SlotIds);
        Assert.Equal(youtube.Edits.Select(edit => new PlaylistSlotEdit(edit.Target.Position, edit.MoveTo)), pendingEdit.Steps);
        Assert.Equal(2, pendingEdit.Completed);
        Assert.Equal(expectedEntries, await scenario.EntriesAsync());

        clock.Advance(TimeSpan.FromSeconds(1));
        await using (var db = scope.NewContext())
            await scenario.Coordinator(db, clock).RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id,
                youtube.Link.Id, automaticEnabled: false, default);

        Assert.Equal(capturesBefore + 3, youtube.Captures);
        Assert.Single(youtube.EditInputs);
        Assert.Equal(2, youtube.Edits.Count);
        Assert.Empty(youtube.Appends);
        Assert.Empty(youtube.UnexpectedOperations);
        Assert.Same(applied, youtube.Remote);
        Assert.Equal(expectedEntries, await scenario.EntriesAsync());
        Assert.Equal(localRevision, await scenario.LocalRevisionAsync());
        Assert.Null((await scenario.MappingAsync(youtube)).NextAttemptAt);
        var receipts = scenario.YouTubeOriginal.ToDictionary(item => item.ExternalId!);
        await scenario.AssertSourceAsync(youtube, expectedSlots.Select(slot => receipts[slot.ExternalId]), scenario.YouTubeHolds());
    }

    [Fact]
    public async Task Sync_PreservesYouTubeRecoveryMembershipUntilOwnerChoosesPlatformOrder()
    {
        await using var scenario = await Scenario.CreateAsync(youtubeRecovery: true);
        var spotifyBefore = scenario.Spotify.Remote;
        var youtubeBefore = scenario.YouTube.Remote;
        var protectedObservation = scenario.OriginalEntries[ProtectedOmittedPosition].ObservationId!.Value;
        PlaylistHeldSong[]? previousComparison = null;
        string? previewToken = null;
        var first = FirstSwappedYouTubeSlot;
        Assert.Equal(445, scenario.OriginalEntries.Length);
        Assert.Equal(423, youtubeBefore.Tracks.Count);
        Assert.Equal(2, youtubeBefore.UnavailableItemCount);

        for (var pass = 0; pass < 2; pass++)
        {
            await SyncAndAssertRecoveryAsync(orderConflict: true);
            Assert.Equal(scenario.OriginalEntries, await scenario.EntriesAsync());
        }

        await using (var db = scenario.Scope.NewContext())
            await scenario.Coordinator(db).ResolveOrderAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id,
                scenario.YouTube.Link.Id, "platform", default, previewToken);

        var expected = scenario.OriginalEntries.ToArray();
        (expected[first], expected[first + 1]) = (expected[first + 1] with { Position = first },
            expected[first] with { Position = first + 1 });
        Assert.Equal(expected, await scenario.EntriesAsync());
        await SyncAndAssertRecoveryAsync(orderConflict: false);
        Assert.Equal(expected, await scenario.EntriesAsync());

        async Task SyncAndAssertRecoveryAsync(bool orderConflict)
        {
            var captures = (scenario.Spotify.Captures, scenario.YouTube.Captures);
            await using (var request = scenario.Scope.NewContext())
            {
                var lifecycle = new PlaylistLinkLifecycleService(request, new PlatformRegistry([]), [scenario.Spotify, scenario.YouTube],
                    scenario.Coordinator(request), new EphemeralDataProtectionProvider());
                await lifecycle.RunAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id, null, default);
                Assert.NotNull(await request.Playlists.Select(playlist => playlist.ManualSyncRequestedAt).SingleAsync());
            }
            Assert.Equal(captures, (scenario.Spotify.Captures, scenario.YouTube.Captures));
            await using (var services = CreateSchedulerServices(scenario))
            using (var scheduler = CreateScheduler(services, automaticEnabled: false))
                Assert.True(await scheduler.ProcessNextAsync(default));
            await using var db = scenario.Scope.NewContext();
            var statusReader = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, scenario.YouTube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            var status = await statusReader.GetStatusAsync(scenario.Scope.UserId, scenario.Scope.Playlist.Id, default);
            var spotifyMatches = status.Links.Single(link => link.Service == "spotify").HeldSongs!;
            var youtube = status.Links.Single(link => link.Service == "youtube");
            var youtubeMatch = Assert.Single(youtube.HeldSongs!);
            if (orderConflict)
            {
                var order = Assert.IsType<PlaylistOrderComparison>(youtube.OrderComparison);
                previewToken ??= order.PreviewToken;
                Assert.Equal(previewToken, order.PreviewToken);
                var a = scenario.OriginalEntries[first].Id;
                var b = scenario.OriginalEntries[first + 1].Id;
                Assert.Equal(new[]
                {
                    new PlaylistOrderDifference(a, first, b, first),
                    new PlaylistOrderDifference(b, first + 1, a, first + 1)
                }, order.Differences);
            }
            else Assert.Null(youtube.OrderComparison);
            Assert.Equal(13, spotifyMatches.Count);
            Assert.Equal((scenario.OriginalEntries[DuplicatePosition].Id, (Guid?)scenario.OriginalEntries[DuplicateCandidatePosition].Id),
                (youtubeMatch.EntryId, youtubeMatch.OtherEntryId));
            PlaylistHeldSong[] comparison = [.. spotifyMatches, youtubeMatch];
            Assert.All(comparison, held => Assert.False(string.IsNullOrWhiteSpace(held.PreviewToken)));
            if (previousComparison is not null)
            {
                Assert.Equal(previousComparison.Select(WithoutToken), comparison.Select(WithoutToken));
                foreach (var (previous, current) in previousComparison.Zip(comparison))
                    Assert.NotEqual(previous.PreviewToken, current.PreviewToken);
            }
            previousComparison = comparison;

            await scenario.AssertSourceAsync(scenario.Spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
            await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds(),
                orderConflict ? "order_conflict" : "partial");
            var link = await scenario.MappingAsync(scenario.YouTube);
            var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
            Assert.Equal(orderConflict, baseline.OrderConflict);
            Assert.Equal(YouTubeRecoveryMode.KeepOrder, baseline.YouTubeRecovery);
            Assert.Equal(protectedObservation, Assert.Single(baseline.ProtectedYouTubeObservations!));
            Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
            AssertNoWrites(scenario.Spotify, spotifyBefore);
            AssertNoWrites(scenario.YouTube, youtubeBefore);
        }

        static PlaylistHeldSong WithoutToken(PlaylistHeldSong held) => held with { PreviewToken = null };
    }

    [PostgresFact]
    public async Task OrderChoice_RechecksConcurrentMatchingEvenWhenKeepingLocalOrder()
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, youtubeRecovery: true);
        var scope = scenario.Scope;
        await scenario.RunAsync();
        var link = await scenario.MappingAsync(scenario.YouTube);
        var before = await scenario.LocalRevisionAsync();
        var race = new MatchingBeforeOrderCommit(scope);
        await using var db = scope.NewContext(race);
        var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, scenario.YouTube],
            scenario.Coordinator(db), new EphemeralDataProtectionProvider());
        var status = await lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default);
        var comparison = Assert.IsType<PlaylistOrderComparison>(status.Links.Single(row => row.Service == "youtube").OrderComparison);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => lifecycle.ResolveOrderAsync(
            scope.UserId, scope.Playlist.Id, link.Id, "cantaro", default, comparison.PreviewToken));

        Assert.True(race.Ran);
        Assert.Equal("order_preview_changed", failure.Code);
        Assert.Equal(before + 1, await scenario.LocalRevisionAsync());
        Assert.Equal(link.BaselineJson, (await scenario.MappingAsync(scenario.YouTube)).BaselineJson);
        Assert.Equal(scenario.OriginalEntries, await scenario.EntriesAsync());
        Assert.Empty(scenario.YouTube.Appends);
        Assert.Empty(scenario.YouTube.UnexpectedOperations);
    }

    private sealed class MatchingBeforeOrderCommit(Scope scope) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Ran || !command.CommandText.Contains("SET \"SyncRevision\"", StringComparison.Ordinal)) return result;
            Ran = true;
            await using var other = scope.NewContext();
            await other.Playlists.Where(row => row.Id == scope.Playlist.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.SyncRevision, row => row.SyncRevision + 1), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task OrderChoice_KeepsHealthyPreviewAndExplicitCantaroOrderAfterSiblingReadFails()
    {
        await using var scenario = await Scenario.CreateAsync(youtubeRecovery: true);
        var scope = scenario.Scope;
        var youtube = scenario.YouTube;
        var before = youtube.Remote;
        await scenario.RunAsync();
        Assert.NotNull(await ComparisonAsync());
        scenario.Spotify.ReturnIncompleteCapture = true;
        await scenario.RunAsync();
        Assert.True((await scenario.SourceSnapshotAsync(youtube)).IsClassified);
        Assert.NotNull(await ComparisonAsync());
        Assert.Equal("order_conflict", (await scenario.MappingAsync(youtube)).LastSyncStatus);

        await scenario.RunAsync("youtube");
        var preview = Assert.IsType<PlaylistOrderComparison>(await ComparisonAsync());
        await using (var db = scope.NewContext())
        {
            var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, youtube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            await lifecycle.ResolveOrderAsync(scope.UserId, scope.Playlist.Id, youtube.Link.Id, "cantaro", default,
                preview.PreviewToken);
        }
        scenario.Spotify.ReturnIncompleteCapture = false;
        for (var pass = 0; pass < 2; pass++)
        {
            await scenario.RunAsync();
            var mapping = await scenario.MappingAsync(youtube);
            var baseline = await scenario.ReceiptAsync(mapping);
            Assert.False(baseline.OrderConflict);
            Assert.Equal(YouTubeRecoveryMode.AllowReorder, baseline.YouTubeRecovery);
            Assert.Equal("partial", mapping.LastSyncStatus);
            Assert.Equal(scenario.OriginalEntries, await scenario.EntriesAsync());
            AssertNoWrites(youtube, before);
        }

        async Task<PlaylistOrderComparison?> ComparisonAsync()
        {
            await using var db = scope.NewContext();
            var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, youtube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            var status = await lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default);
            return status.Links.Single(row => row.Service == "youtube").OrderComparison;
        }
    }

    [PostgresFact]
    public async Task OrderChoice_DoesNotApplyAnOldComparisonAfterEitherPlaylistChanges()
    {
        await using var scenario = await Scenario.CreateAsync(postgres: true, youtubeRecovery: true);
        var scope = scenario.Scope;
        var youtube = scenario.YouTube;
        await scenario.RunAsync();
        var original = await PreviewAsync();
        var baseline = (await scenario.MappingAsync(youtube)).BaselineJson;
        await scenario.AddSongAsync(OriginalCount, "spotify", addLocally: true);
        var entries = await scenario.EntriesAsync();
        await AssertStaleAsync(original, "platform");
        var updated = await PreviewAsync();
        Assert.NotEqual(original, updated);
        youtube.RemoveFromProvider(ExternalId("youtube", 45));
        await AssertStaleAsync(updated, "cantaro");
        var latest = await PreviewAsync();
        Assert.NotEqual(updated, latest);

        await using var queue = scope.NewContext();
        await scenario.Coordinator(queue).RequestLinkSyncAsync(scope.UserId, scope.Playlist.Id, null, default);
        await AssertStaleAsync(latest, "platform");
        Assert.NotNull((await scenario.MappingAsync(youtube)).NextAttemptAt);

        async Task<string> PreviewAsync()
        {
            await using var db = scope.NewContext();
            var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, youtube],
                scenario.Coordinator(db), new EphemeralDataProtectionProvider());
            var status = await lifecycle.GetStatusAsync(scope.UserId, scope.Playlist.Id, default);
            var link = status.Links.Single(item => item.Service == "youtube");
            return Assert.IsType<PlaylistOrderComparison>(link.OrderComparison).PreviewToken;
        }

        async Task AssertStaleAsync(string token, string choice)
        {
            await using var db = scope.NewContext();
            var failure = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.Coordinator(db).ResolveOrderAsync(
                scope.UserId, scope.Playlist.Id, youtube.Link.Id, choice, default, token));
            Assert.Equal("order_preview_changed", failure.Code);
            var link = await scenario.MappingAsync(youtube);
            Assert.Equal(("order_conflict", baseline), (link.LastSyncStatus, link.BaselineJson));
            Assert.Equal(entries, await scenario.EntriesAsync());
            Assert.Empty(youtube.Appends);
            Assert.Empty(youtube.UnexpectedOperations);
        }
    }

    [Fact]
    public async Task Sync_ServiceOnlyRetriesPreserveEntriesHeldByTheOtherSourceAfterRemoteRemoval()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        await scenario.AssertSourceAsync(scenario.Spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        Assert.Empty(scenario.Spotify.Appends);
        Assert.Empty(scenario.YouTube.Appends);

        var removedFromYouTube = ExternalId("youtube", DisagreementPositions[0]);
        var removedFromSpotify = ExternalId("spotify", DuplicateCandidatePosition);
        var local = await scenario.AddSongAsync(OriginalCount, "spotify", addLocally: true);
        var entries = await scenario.EntriesAsync();
        scenario.YouTube.RemoveFromProvider(removedFromYouTube);
        var beforeYouTubeAppend = scenario.YouTube.Remote;
        var spotifyCaptures = scenario.Spotify.Captures;

        await scenario.RunAsync("youtube");

        Assert.Equal(spotifyCaptures, scenario.Spotify.Captures);
        Assert.Equal(entries, await scenario.EntriesAsync());
        AssertAppend(scenario.YouTube, beforeYouTubeAppend, local);
        await scenario.AssertSourceAsync(scenario.YouTube,
            scenario.YouTubeOriginal.Where(receipt => receipt.ExternalId != removedFromYouTube), scenario.YouTubeHolds());

        scenario.Spotify.RemoveFromProvider(removedFromSpotify);
        var beforeSpotifyAppend = scenario.Spotify.Remote;
        var youtubeCaptures = scenario.YouTube.Captures;

        await scenario.RunAsync("spotify");

        Assert.Equal(youtubeCaptures, scenario.YouTube.Captures);
        Assert.Equal(entries, await scenario.EntriesAsync());
        AssertAppend(scenario.Spotify, beforeSpotifyAppend, local);
        await scenario.AssertSourceAsync(scenario.Spotify,
            scenario.SpotifyOriginal.Where(receipt => receipt.ExternalId != removedFromSpotify), scenario.SpotifyHolds());

        await scenario.RunAsync();

        Assert.Equal(entries, await scenario.EntriesAsync());
        AssertAppend(scenario.Spotify, beforeSpotifyAppend, local);
        AssertAppend(scenario.YouTube, beforeYouTubeAppend, local);
        var localEntry = Assert.Single(entries, entry => entry.ObservationId == local.Id);
        await scenario.AssertExportAsync(scenario.Spotify, local, localEntry.Id);
        await scenario.AssertExportAsync(scenario.YouTube, local, localEntry.Id);
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Sync_ResumesDeferredRemovalOnlyIfTheSameEntryIsStillAbsent(bool readded, bool unbound)
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        var position = DisagreementPositions[0];
        var original = scenario.OriginalEntries[position];
        var video = ExternalId("youtube", position);
        if (unbound)
        {
            await using var legacy = scenario.Scope.NewContext();
            var link = await legacy.ServicePlaylistMappings.SingleAsync(item => item.Id == scenario.YouTube.Link.Id);
            var baseline = (await PlaylistReceiptStore.ReadAsync(legacy, link, default))!;
            baseline.Items[position] = baseline.Items[position] with { DestinationBinding = null };
            link.BaselineJson = baseline.Serialize();
            await legacy.SaveChangesAsync();
        }
        scenario.YouTube.RemoveFromProvider(video);
        await scenario.RunAsync("youtube");
        var deferred = PlaylistSyncBaseline.Parse((await scenario.MappingAsync(scenario.YouTube)).BaselineJson);
        Assert.Equal(original.Id, Assert.Single(deferred!.DeferredRemovals!).EntryId);
        Assert.DoesNotContain(deferred.Items, item => item.ExternalId == video);
        Assert.Equal(scenario.OriginalEntries, await scenario.EntriesAsync());
        if (readded)
            scenario.YouTube.AddFromProvider(new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = original.OwnerUserId, SourceType = "youtube", ExternalId = video,
                MatchStatus = TrackMatchingStatuses.Pending
            });

        // Spotify's recording assignment now agrees with the original entry.
        await using (var update = scenario.Scope.NewContext())
        {
            var id = ExternalId("spotify", position);
            CatalogFixture.Associate(await update.ProviderCatalogItems.SingleAsync(item => item.SourceType == "spotify"
                && item.ExternalId == id), original.TrackId);
            await update.SaveChangesAsync();
        }

        for (var pass = 0; pass < 2; pass++)
        {
            await scenario.RunAsync();
            var entries = await scenario.EntriesAsync();
            Assert.Equal(readded, entries.Any(entry => entry.Id == original.Id));
            Assert.Equal(OriginalCount - (readded ? 0 : 1), entries.Length);
            var active = await scenario.MappingAsync(scenario.YouTube);
            Assert.Equal("partial", active.LastSyncStatus);
            Assert.Null(PlaylistSyncBaseline.Parse(active.BaselineJson)!.DeferredRemovals);
            Assert.Empty(scenario.YouTube.Appends);
            Assert.Empty(scenario.Spotify.Appends);
            Assert.Empty(scenario.YouTube.UnexpectedOperations);
            Assert.Empty(scenario.Spotify.UnexpectedOperations);
        }
    }

    [Fact]
    public async Task Sync_ProtectsAcceptedDecisionsDuringRematchingAndOrdinaryMatchReview()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        var owner = scenario.Scope.UserId;
        var playlistId = scenario.Scope.Playlist.Id;
        var duplicate = scenario.OriginalEntries[DuplicatePosition];
        var disputed = scenario.OriginalEntries[DisagreementPositions[0]];
        await using (var worker = scenario.Scope.NewContext())
        {
            var reconcile = new PlaylistCanonicalReconciliationService(worker);
            await reconcile.ReconcileObservationAsync(disputed.ObservationId!.Value, null, default);
            await reconcile.ReconcileObservationAsync(duplicate.ObservationId!.Value,
                scenario.OriginalEntries[DuplicateCandidatePosition].TrackId, default);
            await worker.SaveChangesAsync();
        }
        Assert.Equal(scenario.OriginalEntries, await scenario.EntriesAsync());
        foreach (var source in new[] { scenario.Spotify, scenario.YouTube })
        {
            var unmatched = await scenario.Scope.Review.ListAsync(owner, playlistId, source.Link.Id, default);
            Assert.DoesNotContain(unmatched, entry => entry.EntryId == duplicate.Id || entry.EntryId == disputed.Id);
            var error = await Assert.ThrowsAsync<PlatformApiException>(() => scenario.Scope.Review.SearchAsync(
                owner, playlistId, source.Link.Id, duplicate.Id, null, default));
            Assert.Equal("unmatched_entry_not_found", error.Code);
        }
    }

    [Fact]
    public async Task Sync_IncompleteSecondSourceAllowsHealthyAppendAndUnrelatedRemoval()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        await scenario.AssertSourceAsync(scenario.Spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        var youtubeSnapshot = await scenario.SourceSnapshotAsync(scenario.YouTube);
        var youtubeOccurrences = await scenario.OccurrencesAsync(scenario.YouTube);
        var originalSpotifyLink = await scenario.MappingAsync(scenario.Spotify);
        var originalYouTubeLink = await scenario.MappingAsync(scenario.YouTube);

        var local = await scenario.AddSongAsync(OriginalCount, "youtube", addLocally: true);
        var entries = await scenario.EntriesAsync();
        var revision = await scenario.LocalRevisionAsync();
        var unrelated = scenario.OriginalEntries[23];
        var protectedCompanion = scenario.OriginalEntries[DuplicateCandidatePosition];
        scenario.Spotify.RemoveFromProvider(ExternalId("spotify", unrelated.Position));
        scenario.Spotify.RemoveFromProvider(ExternalId("spotify", protectedCompanion.Position));
        scenario.YouTube.ReturnIncompleteCapture = true;
        var spotifyBefore = scenario.Spotify.Remote;
        var youtubeBefore = scenario.YouTube.Remote;
        var spotifyCaptures = scenario.Spotify.Captures;
        var youtubeCaptures = scenario.YouTube.Captures;

        await scenario.RunAsync();

        Assert.Equal(spotifyCaptures + 2, scenario.Spotify.Captures);
        Assert.Equal(youtubeCaptures + 1, scenario.YouTube.Captures);
        AssertAppend(scenario.Spotify, spotifyBefore, local);
        AssertNoWrites(scenario.YouTube, youtubeBefore);
        Assert.Equal(entries.Where(entry => entry.Id != unrelated.Id)
            .Select((entry, position) => entry with { Position = position }), await scenario.EntriesAsync());
        Assert.Equal(revision + 1, await scenario.LocalRevisionAsync());
        Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
        var spotifyLink = await scenario.MappingAsync(scenario.Spotify);
        var youtubeLink = await scenario.MappingAsync(scenario.YouTube);
        Assert.NotEqual(originalSpotifyLink.BaselineJson, spotifyLink.BaselineJson);
        Assert.Equal(originalYouTubeLink.BaselineJson, youtubeLink.BaselineJson);
        Assert.Null(spotifyLink.PendingWriteJson);
        Assert.Null(youtubeLink.PendingWriteJson);
        Assert.Equal(("partial", PlaylistSyncIssue.RecordingConflict), (spotifyLink.LastSyncStatus, spotifyLink.LastSyncIssueCode));
        Assert.Equal("error", youtubeLink.LastSyncStatus);
        Assert.NotNull(youtubeLink.NextAttemptAt);
        Assert.Equal(youtubeSnapshot.Generation, (await scenario.SourceSnapshotAsync(scenario.YouTube)).Generation);
        Assert.Equal(youtubeOccurrences.Select(slot => slot.EntryId == unrelated.Id ? slot with { EntryId = null } : slot),
            await scenario.OccurrencesAsync(scenario.YouTube));
        var retained = scenario.SpotifyOriginal.Where(item => item.DestinationBinding!.EntryId != unrelated.Id
            && item.DestinationBinding.EntryId != protectedCompanion.Id);
        await scenario.AssertSourceAsync(scenario.Spotify, retained, scenario.SpotifyHolds());
        await scenario.AssertExportAsync(scenario.Spotify, local, AssertImported(scenario, entries, local).Id);
        var acknowledgment = await scenario.ReceiptAsync(spotifyLink);
        Assert.Equal(protectedCompanion.Id, Assert.Single(acknowledgment.DeferredRemovals!).EntryId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sync_UnverifiedAppendAllowsHealthyImportAndOnlyIndependentWrite(bool changedPrefix)
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        var spotify = scenario.Spotify;
        var youtube = scenario.YouTube;
        var pendingSong = await scenario.AddSongAsync(OriginalCount, "youtube", addLocally: true);
        var uncertainSong = await scenario.AddSongAsync(OriginalCount + 1, "youtube");
        var healthySong = await scenario.AddSongAsync(OriginalCount + 2, "spotify");
        var independent = await scenario.AddSongAsync(OriginalCount + 3, "youtube", addLocally: true);
        var originalEntries = await scenario.EntriesAsync();
        string? baselineJson;
        string pendingJson;
        await using (var db = scenario.Scope.NewContext())
        {
            var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == youtube.Link.Id);
            var entry = await db.PlaylistEntries.Include(item => item.TrackObservation)
                .SingleAsync(item => item.TrackObservationId == pendingSong.Id);
            baselineJson = link.BaselineJson;
            var baseline = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(baselineJson));
            var addition = new PlaylistSyncItem(entry.TrackId, entry.TrackObservationId, pendingSong.ExternalId,
                youtube.PlatformId, PlaylistDestinationBinding.From(link, entry));
            var youtubeBeforeAppend = youtube.Remote;
            var pending = PlaylistAppendPlan.Prepare(link, youtube.Account, youtubeBeforeAppend,
                await scenario.LocalRevisionAsync(), [addition]);

            // The append reached YouTube, but Cantaro never received a response.
            youtube.AddFromProvider(pendingSong);
            Assert.NotNull(PlaylistAppendPlan.Verify(link, youtube.Account, baseline, pending, youtube.Remote));
            if (changedPrefix) youtube.ReplaceFromProvider(23, uncertainSong);
            else
            {
                youtube.AddFromProvider(uncertainSong);
                youtube.MoveFromProvider(pendingSong.ExternalId, youtubeBeforeAppend.Tracks.Count - 1);
            }
            Assert.True(youtube.Remote.IsComplete);
            Assert.Null(PlaylistAppendPlan.Verify(link, youtube.Account, baseline, pending, youtube.Remote));
            link.PendingWriteJson = pendingJson = pending.Serialize();
            await db.SaveChangesAsync();
        }

        spotify.AddFromProvider(healthySong);
        var spotifyBefore = spotify.Remote;
        var youtubeBefore = youtube.Remote;
        var spotifyCaptures = spotify.Captures;
        var youtubeCaptures = youtube.Captures;
        EntryState? imported = null;
        for (var pass = 1; pass <= 2; pass++)
        {
            await scenario.RunAsync();

            var entries = await scenario.EntriesAsync();
            var healthyEntry = AssertImported(scenario, entries, healthySong);
            imported ??= healthyEntry;
            Assert.Equal(imported, healthyEntry);
            Assert.Equal(originalEntries, entries.Where(entry => entry.Id != healthyEntry.Id)
                .Select((entry, position) => entry with { Position = position }));
            Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
            Assert.Equal(spotifyCaptures + pass + 1, spotify.Captures);
            Assert.Equal(youtubeCaptures + pass, youtube.Captures);
            AssertAppend(spotify, spotifyBefore, independent);
            AssertNoWrites(youtube, youtubeBefore);

            var blocked = await scenario.MappingAsync(youtube);
            Assert.Equal(("error", PlaylistSyncIssue.WriteUncertain), (blocked.LastSyncStatus, blocked.LastSyncIssueCode));
            Assert.Equal(baselineJson, blocked.BaselineJson);
            Assert.Equal(pendingJson, blocked.PendingWriteJson);
            Assert.Equal(youtubeBefore.Revision, (await scenario.SourceSnapshotAsync(youtube)).ProviderRevision);
            var occurrences = await scenario.OccurrencesAsync(youtube);
            Assert.Equal(youtubeBefore.Tracks.Select(SlotIdentity), occurrences.Select(slot => slot.Identity));
            var uncertain = Assert.Single(occurrences, slot => slot.Identity.ExternalId == uncertainSong.ExternalId);
            Assert.Null(uncertain.EntryId);
            Assert.Null(uncertain.CandidateTrackId);

            var healthy = await scenario.MappingAsync(spotify);
            Assert.Equal(("partial", PlaylistSyncIssue.RecordingConflict), (healthy.LastSyncStatus, healthy.LastSyncIssueCode));
            Assert.Null(healthy.PendingWriteJson);
            var acknowledgment = await scenario.ReceiptAsync(healthy);
            Assert.Equal(spotify.Remote.Revision, acknowledgment.ProviderRevision);
            var receipt = Assert.Single(acknowledgment.Items, item => item.ExternalId == healthySong.ExternalId);
            Assert.Equal(healthySong.TrackId, receipt.TrackId);
            Assert.DoesNotContain(acknowledgment.Items, item => item.ExternalId == ExternalId("spotify", OriginalCount));
            await scenario.AssertExportAsync(spotify, independent, AssertImported(scenario, entries, independent).Id);
        }
    }

    [Theory]
    [InlineData("active", "connected")]
    [InlineData("active", "reconnect_required")]
    [InlineData("missing", "connected")]
    [InlineData("paused", "connected")]
    public async Task SyncNow_YouTubeProtectsOnlyPendingAdditionWhileSpotifyAppendIsUnverified(
        string mappingState, string connectionState)
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        var scope = scenario.Scope;
        var spotify = scenario.Spotify;
        var youtube = scenario.YouTube;
        var pendingSong = await scenario.AddSongAsync(OriginalCount, "youtube");
        youtube.AddFromProvider(pendingSong);
        await scenario.RunAsync("youtube");
        var spotifyBefore = spotify.Remote;
        spotify.LoseNextAppendResponse = true;
        await scenario.RunAsync("spotify");
        AssertAppend(spotify, spotifyBefore, pendingSong);
        var pending = await scenario.MappingAsync(spotify);
        var intent = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(pending.PendingWriteJson));
        var pendingEntry = AssertImported(scenario, await scenario.EntriesAsync(), pendingSong);
        Assert.Equal(pendingEntry.Id, Assert.Single(intent.Items).DestinationBinding!.EntryId);

        // A later Spotify edit makes the complete list insufficient to verify the append.
        spotify.ReplaceFromProvider(23, await scenario.AddSongAsync(OriginalCount + 1, "spotify"));
        var independent = await scenario.AddSongAsync(OriginalCount + 2, "spotify", addLocally: true);
        var healthySong = await scenario.AddSongAsync(OriginalCount + 3, "youtube");
        var entriesBefore = await scenario.EntriesAsync();
        var removed = scenario.OriginalEntries[23];
        var removedVideo = ExternalId("youtube", removed.Position);
        youtube.RemoveFromProvider(removedVideo);
        youtube.RemoveFromProvider(pendingSong.ExternalId);
        youtube.AddFromProvider(healthySong);
        var ambiguousSpotify = spotify.Remote;
        var youtubeBefore = youtube.Remote;
        var spotifyCaptures = spotify.Captures;
        EntryState[]? stableEntries = null;

        await SetSpotifyStateAsync(mappingState, connectionState);
        for (var pass = 0; pass < 2; pass++)
        {
            await using (var db = scope.NewContext())
                await scenario.Coordinator(db).RequestLinkSyncAsync(scope.UserId, scope.Playlist.Id, "youtube", default);
            await using (var db = scope.NewContext())
                await scenario.Coordinator(db).RunScheduledLinkAsync(scope.UserId, scope.Playlist.Id, youtube.Link.Id,
                    automaticEnabled: true, default);
            Assert.Equal(spotifyCaptures, spotify.Captures);
            Assert.Equal(mappingState, (await scenario.MappingAsync(spotify)).State);
            await AssertSafeAsync();
        }

        await SetSpotifyStateAsync("active", "connected");
        await SetLinkAttemptTimeAsync(scenario, spotify, DateTimeOffset.UtcNow.AddMinutes(-1));
        await scenario.RunAsync();

        Assert.Equal(spotifyCaptures + 1, spotify.Captures);
        Assert.Equal(PlaylistSyncIssue.WriteUncertain, (await scenario.MappingAsync(spotify)).LastSyncIssueCode);
        await AssertSafeAsync();

        async Task SetSpotifyStateAsync(string state, string connection)
        {
            await using var db = scope.NewContext();
            var link = await db.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount)
                .SingleAsync(item => item.Id == spotify.Link.Id);
            link.State = state;
            link.ConnectedServiceAccount!.ConnectionState = connection;
            await db.SaveChangesAsync();
        }

        async Task AssertSafeAsync()
        {
            var entries = await scenario.EntriesAsync();
            var imported = AssertImported(scenario, entries, healthySong);
            Assert.Equal(entriesBefore.Where(entry => entry.Id != removed.Id)
                    .Select((entry, position) => entry with { Position = position }),
                entries.Where(entry => entry.Id != imported.Id)
                .Select((entry, position) => entry with { Position = position }));
            stableEntries ??= entries;
            Assert.Equal(stableEntries, entries);
            AssertAppend(youtube, youtubeBefore, independent);
            await scenario.AssertExportAsync(youtube, independent, AssertImported(scenario, entries, independent).Id);
            Assert.Single(spotify.Appends);
            Assert.Empty(spotify.UnexpectedOperations);
            Assert.Equal(ambiguousSpotify, spotify.Remote);
            var spotifyLink = await scenario.MappingAsync(spotify);
            Assert.Equal((pending.BaselineJson, pending.PendingWriteJson), (spotifyLink.BaselineJson, spotifyLink.PendingWriteJson));
            var youtubeLink = await scenario.MappingAsync(youtube);
            Assert.Equal(("partial", PlaylistSyncIssue.DuplicateMatch), (youtubeLink.LastSyncStatus, youtubeLink.LastSyncIssueCode));
            Assert.Null(youtubeLink.PendingWriteJson);
            var baseline = await scenario.ReceiptAsync(youtubeLink);
            var deferred = Assert.Single(baseline.DeferredRemovals!);
            Assert.Equal((pendingEntry.Id, pendingSong.ExternalId), (deferred.EntryId, deferred.Receipt.ExternalId));
            Assert.DoesNotContain(baseline.Items, item => item.ExternalId == removedVideo);
            Assert.DoesNotContain(baseline.Items, item => item.ExternalId == pendingSong.ExternalId);
            Assert.Equal(scenario.ExpectedObservations, await scenario.ObservationsAsync());
        }
    }

    [Fact]
    public async Task Sync_IncompleteYouTubeDoesNotMarkHealthySpotifyPartial()
    {
        await using var scenario = await Scenario.CreateAsync(cleanMembership: true);
        var local = await scenario.AddSongAsync(OriginalCount, "youtube", addLocally: true);
        var entries = await scenario.EntriesAsync();
        var spotifyBefore = scenario.Spotify.Remote;
        var youtubeBefore = scenario.YouTube.Remote;
        scenario.YouTube.ReturnIncompleteCapture = true;

        await scenario.RunAsync();

        var spotify = await scenario.MappingAsync(scenario.Spotify);
        Assert.True(spotify.LastSyncStatus == "success", spotify.LastError);
        Assert.Null(spotify.LastSyncIssueCode);
        AssertAppend(scenario.Spotify, spotifyBefore, local);
        await scenario.AssertExportAsync(scenario.Spotify, local, AssertImported(scenario, entries, local).Id);
        Assert.Equal(entries, await scenario.EntriesAsync());
        AssertNoWrites(scenario.YouTube, youtubeBefore);
        Assert.Equal("error", (await scenario.MappingAsync(scenario.YouTube)).LastSyncStatus);
    }

    [Fact]
    public async Task Sync_LostSpotifyAppendResponseAllowsIndependentYouTubeAppendBeforeVerification()
    {
        await using var scenario = await Scenario.CreateAsync();
        var spotify = scenario.Spotify;
        var youtube = scenario.YouTube;
        var spotifySong = await scenario.AddSongAsync(OriginalCount, "spotify");
        var youtubeSong = await scenario.AddSongAsync(OriginalCount + 1, "youtube");
        spotify.AddFromProvider(spotifySong);
        youtube.AddFromProvider(youtubeSong);
        var spotifyBefore = spotify.Remote;
        var youtubeBefore = youtube.Remote;
        spotify.LoseNextAppendResponse = true;

        await scenario.RunAsync();

        AssertAppend(spotify, spotifyBefore, youtubeSong);
        AssertAppend(youtube, youtubeBefore, spotifySong);
        var spotifyLink = await scenario.MappingAsync(spotify);
        var pending = Assert.IsType<PlaylistSyncBaseline>(PlaylistSyncBaseline.Parse(spotifyLink.PendingWriteJson));
        Assert.Null(pending.TrackWrite!.Append!.Confirmation);
        var youtubeLink = await scenario.MappingAsync(youtube);
        Assert.Equal(("partial", PlaylistSyncIssue.DuplicateMatch), (youtubeLink.LastSyncStatus, youtubeLink.LastSyncIssueCode));
        Assert.Null(youtubeLink.PendingWriteJson);
        var entries = await scenario.EntriesAsync();
        Assert.Equal(OriginalCount + 2, entries.Length);
        var spotifyEntry = AssertImported(scenario, entries, spotifySong);
        var youtubeEntry = AssertImported(scenario, entries, youtubeSong);

        await SetLinkAttemptTimeAsync(scenario, spotify, DateTimeOffset.UtcNow.AddMinutes(-1));
        for (var pass = 0; pass < 2; pass++)
        {
            await scenario.RunAsync();

            Assert.Equal(entries, await scenario.EntriesAsync());
            AssertAppend(spotify, spotifyBefore, youtubeSong);
            AssertAppend(youtube, youtubeBefore, spotifySong);
            Assert.Null((await scenario.MappingAsync(spotify)).PendingWriteJson);
            Assert.Null((await scenario.MappingAsync(youtube)).PendingWriteJson);
            await scenario.AssertExportAsync(spotify, youtubeSong, youtubeEntry.Id);
            await scenario.AssertExportAsync(youtube, spotifySong, spotifyEntry.Id);
        }
    }

    [Fact]
    public async Task MatchingWorker_RespectsClassifiedSpotifyHoldEvenIfYouTubeReadFails()
    {
        await using var scenario = await Scenario.CreateAsync();
        scenario.YouTube.FailMaterialization = true;
        await scenario.RunAsync();

        Assert.Equal("error", (await scenario.MappingAsync(scenario.YouTube)).LastSyncStatus);
        await scenario.AssertSourceAsync(scenario.Spotify, scenario.SpotifyOriginal, scenario.SpotifyHolds());
        var held = scenario.OriginalEntries[DisagreementPositions[0]];
        await using (var db = scenario.Scope.NewContext())
            Assert.True(await db.PlaylistSourceOccurrences.AnyAsync(slot => slot.EntryId == held.Id
                && slot.IssueCode == PlaylistSyncIssue.RecordingConflict));
        var earlier = await scenario.InsertUnmatchedSongAsync(held.Position, held.TrackId!.Value);
        var before = await scenario.EntriesAsync();
        await RunMatchingWorkerAsync(scenario.Scope, earlier.Id);

        var observed = Assert.Single(await scenario.ObservationsAsync(), item => item.Id == earlier.Id);
        Assert.Equal((held.TrackId, TrackMatchingStatuses.Matched), (observed.TrackId, observed.Status));
        Assert.Equal(before, await scenario.EntriesAsync());
        Assert.Empty(scenario.YouTube.Appends);
        Assert.Empty(scenario.Spotify.Appends);
    }

    [Fact]
    public async Task MatchingWorker_QueuesNewRecordingOnceForEnabledPlaylists()
    {
        await using var scope = await Scope.CreateAsync("spotify", relational: true);
        var db = scope.Db;
        var now = DateTimeOffset.UtcNow;
        var track = scope.Entry.TrackId!.Value;
        scope.Entry.TrackId = null;
        scope.Playlist.SyncEnabled = true;
        scope.Playlist.NextSyncAt = now.AddDays(1);
        await db.SaveChangesAsync();
        var reconciler = new PlaylistCanonicalReconciliationService(db);
        await reconciler.ReconcileObservationAsync(scope.Entry.TrackObservationId!.Value, track, default);
        await db.SaveChangesAsync();
        Assert.Equal(track, scope.Entry.TrackId);
        Assert.InRange(scope.Playlist.NextSyncAt!.Value, now.AddSeconds(29), DateTimeOffset.UtcNow.AddSeconds(31));

        var revision = scope.Playlist.SyncRevision;
        scope.Playlist.NextSyncAt = now.AddDays(1);
        await reconciler.ReconcileObservationAsync(scope.Entry.TrackObservationId.Value, track, default);
        Assert.Equal(now.AddDays(1), scope.Playlist.NextSyncAt);
        Assert.Equal(revision, scope.Playlist.SyncRevision);
    }

    [Fact]
    public async Task MatchingWorker_PreservesRecordingSiblingWhenEarlierObservationMatches()
    {
        await using var scenario = await Scenario.CreateAsync();
        await scenario.RunAsync();
        var held = scenario.OriginalEntries[DuplicatePosition];
        var sibling = scenario.OriginalEntries[DuplicateCandidatePosition];
        await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
        var earlier = await scenario.InsertUnmatchedSongAsync(sibling.Position, sibling.TrackId!.Value);
        var before = await scenario.EntriesAsync();
        var earlierEntry = Assert.Single(before, entry => entry.ObservationId == earlier.Id);

        await RunMatchingWorkerAsync(scenario.Scope, earlier.Id);

        var match = Assert.Single(await scenario.ObservationsAsync(), observation => observation.Id == earlier.Id);
        Assert.Equal((sibling.TrackId, TrackMatchingStatuses.Matched), (match.TrackId, match.Status));
        Assert.Equal(before, await scenario.EntriesAsync());

        await scenario.RunAsync();

        var after = await scenario.EntriesAsync();
        Assert.Equal(before.Select(entry => entry.Id), after.Select(entry => entry.Id));
        Assert.Equal(sibling.Id, Assert.Single(after, entry => entry.TrackId == sibling.TrackId).Id);
        Assert.Null(Assert.Single(after, entry => entry.Id == earlierEntry.Id).TrackId);
        Assert.Null(Assert.Single(after, entry => entry.Id == held.Id).TrackId);
        await scenario.AssertSourceAsync(scenario.YouTube, scenario.YouTubeOriginal, scenario.YouTubeHolds());
    }

    private static async Task RunMatchingWorkerAsync(Scope scope, Guid observationId)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddScoped<ApplicationDbContext>(_ => scope.NewContext())
            .AddScoped<TrackMatchQueue>()
            .AddScoped(service => new TrackMatchingService(service.GetRequiredService<ApplicationDbContext>(), [],
                NullLogger<TrackMatchingService>.Instance))
            .BuildServiceProvider();
        await using var db = scope.NewContext();
        await new TrackMatchQueue(db, TimeProvider.System).EnqueueAsync(observationId, default);
        await db.SaveChangesAsync();
        Assert.True(await db.TrackMatchQueueItems.AnyAsync(item => item.TrackObservationId == observationId));

        using var worker = new TrackMatchingWorker(services.GetRequiredService<IServiceScopeFactory>(),
            new MusicBrainzRequestGate(TimeProvider.System), TimeProvider.System,
            Options.Create(new TrackMatchingOptions()), NullLogger<TrackMatchingWorker>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.StartAsync(timeout.Token);
        try
        {
            while (await db.TrackMatchQueueItems.AnyAsync(item => item.TrackObservationId == observationId, timeout.Token))
                await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
        finally
        {
            await worker.StopAsync(default);
        }
    }

    private static async Task SetPlaylistSyncEnabledAsync(Scenario scenario, bool enabled)
    {
        var scope = scenario.Scope;
        await using var db = scope.NewContext();
        var lifecycle = new PlaylistLinkLifecycleService(db, new PlatformRegistry([]), [scenario.Spotify, scenario.YouTube],
            scenario.Coordinator(db), new EphemeralDataProtectionProvider());
        await lifecycle.SetEnabledAsync(scope.UserId, scope.Playlist.Id, enabled, default);
    }

    private static async Task SwapLocalEntriesAsync(ApplicationDbContext db, EntryState first, EntryState second)
    {
        // Use an open position while swapping rows under the unique position index.
        var a = await db.PlaylistEntries.SingleAsync(entry => entry.Id == first.Id);
        var b = await db.PlaylistEntries.SingleAsync(entry => entry.Id == second.Id);
        a.Position = OriginalCount;
        await db.SaveChangesAsync();
        b.Position = first.Position;
        await db.SaveChangesAsync();
        a.Position = second.Position;
        (await db.Playlists.SingleAsync()).SyncRevision++;
    }

    private static Task SetYouTubeAttemptTimeAsync(Scenario scenario, DateTimeOffset due)
        => SetLinkAttemptTimeAsync(scenario, scenario.YouTube, due);

    private static async Task SetLinkAttemptTimeAsync(Scenario scenario, Source source, DateTimeOffset due)
    {
        await using var db = scenario.Scope.NewContext();
        var link = await db.ServicePlaylistMappings.SingleAsync(item => item.Id == source.Link.Id);
        link.NextAttemptAt = due;
        await db.SaveChangesAsync();
    }

    private static ServiceProvider CreateSchedulerServices(Scenario scenario)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(scenario.Scope.Db.Database.GetConnectionString()).Options;
        return new ServiceCollection()
            .AddScoped<ApplicationDbContext>(_ => new SchedulingDbContext(options))
            .AddScoped(service => scenario.Coordinator(service.GetRequiredService<ApplicationDbContext>()))
            .BuildServiceProvider();
    }

    private static PlaylistSyncScheduler CreateScheduler(IServiceProvider services, bool automaticEnabled)
        => new(services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationManager { ["MusicPlaylistSync:AutomaticEnabled"] = automaticEnabled.ToString() },
            TimeProvider.System, NullLogger<PlaylistSyncScheduler>.Instance);

    private sealed class SchedulingDbContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            // Keep the fixture's SQLite storage formats while enabling SQL comparisons of due times.
            var timestamp = new ValueConverter<DateTimeOffset, string>(
                value => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture),
                value => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture));
            builder.Entity<Playlist>().Property(item => item.NextSyncAt).HasConversion(timestamp);
            builder.Entity<ServicePlaylistMapping>().Property(item => item.NextAttemptAt).HasConversion(timestamp);
            builder.Entity<Playlist>().Property(item => item.SyncLeaseExpiresAt)
                .HasConversion(value => value.HasValue ? (long?)value.Value.UtcTicks : null,
                    value => value.HasValue ? new DateTimeOffset(value.Value, TimeSpan.Zero) : null);
        }
    }

    private static EntryState AssertImported(Scenario scenario, EntryState[] entries, TrackObservation source)
    {
        var entry = Assert.Single(entries, entry => entry.ObservationId == source.Id);
        Assert.Equal((scenario.Scope.UserId, scenario.Scope.Playlist.Id, source.TrackId, source.SourceType),
            (entry.OwnerUserId, entry.PlaylistId, entry.TrackId, entry.SourceService));
        return entry;
    }

    private static void AssertNoWrites(Source source, PlaylistRemoteSnapshot before)
    {
        Assert.Empty(source.Appends);
        Assert.Empty(source.UnexpectedOperations);
        Assert.Equal(before, source.Remote);
    }

    private static void AssertAppend(Source source, PlaylistRemoteSnapshot before, TrackObservation song)
    {
        var append = Assert.Single(source.Appends);
        var id = ExternalId(source.PlatformId, SongNumber(song.ExternalId));
        Assert.Equal((source.Account, source.Link.ServicePlaylistId, id),
            (append.Account, append.PlaylistId, Assert.Single(append.ExternalIds)));
        Assert.True(append.Expected.IsComplete);
        Assert.Equal(before.Revision, append.Expected.Revision);
        Assert.Equal(before.Tracks.Select(SlotIdentity), append.Expected.Tracks.Select(SlotIdentity));
        Assert.Equal(before.Tracks.Select(SlotIdentity), source.Remote.Tracks.SkipLast(1).Select(SlotIdentity));
        Assert.Equal(id, source.Remote.Tracks[^1].ExternalId);
        Assert.Empty(source.UnexpectedOperations);
    }

    private static string ExternalId(string service, int number)
        => service == "spotify" ? $"S{number:D21}" : $"Y{number:D10}";

    private static int SongNumber(string externalId) => int.Parse(externalId.AsSpan(1));

    private sealed record SlotState(int Position, string ExternalId, string? RemoteItemId, bool IsAvailable);

    private static SlotState SlotIdentity(PlaylistRemoteTrack track)
        => new(track.Position, track.ExternalId, track.RemoteItemId, track.IsAvailable);

    private sealed record OccurrenceState(SlotState Identity, Guid? EntryId, string? IssueCode, Guid? CandidateTrackId);

    private sealed record Hold(string ExternalId, Guid EntryId, string Reason, Guid? CandidateTrackId);

    private sealed class Scenario(Scope scope, Source spotify, Source youtube, PlaylistSyncItem[] spotifyOriginal,
        PlaylistSyncItem[] youtubeOriginal, IReadOnlyDictionary<int, Guid> spotifyCandidates) : IAsyncDisposable
    {
        public Scope Scope { get; } = scope;
        public Source Spotify { get; } = spotify;
        public Source YouTube { get; } = youtube;
        public PlaylistSyncItem[] SpotifyOriginal { get; } = spotifyOriginal;
        public PlaylistSyncItem[] YouTubeOriginal { get; } = youtubeOriginal;
        public EntryState[] OriginalEntries { get; private set; } = [];
        public ObservationState[] ExpectedObservations { get; private set; } = [];

        public static async Task<Scenario> CreateAsync(bool postgres = false, bool youtubeRecovery = false,
            bool slotWriters = false, bool cleanMembership = false)
        {
            var scope = await Scope.CreateAsync("spotify", relational: !postgres, postgres: postgres);
            try
            {
                var db = scope.Db;
                var spotify = scope.Link;
                var youtubeAccount = new ConnectedServiceAccount
                {
                    Id = 52, UserId = scope.UserId, Service = "youtube", ExternalAccountId = "youtube-channel",
                    ConnectionState = "connected", TokenVersion = 3
                };
                var youtube = new ServicePlaylistMapping
                {
                    Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, UserId = scope.UserId, Service = "youtube",
                    ServicePlaylistId = "youtube-playlist", ConnectedServiceAccountId = youtubeAccount.Id,
                    ExternalAccountId = youtubeAccount.ExternalAccountId, SyncMode = "bidirectional", State = "active"
                };
                db.AddRange(youtubeAccount, youtube);
                var spotifyAccount = await db.ConnectedServiceAccounts.SingleAsync();
                spotifyAccount.ExternalAccountId = spotify.ExternalAccountId = "spotify-account";
                spotifyAccount.TokenVersion = 2;
                spotify.ServicePlaylistId = "spotify-playlist";

                // The recovered copy omits an old reference and 21 songs with no verified YouTube match.
                int[] omitted = youtubeRecovery ? [ProtectedOmittedPosition, .. Enumerable.Range(OriginalCount - 21, 21)] : [];
                var candidates = new Dictionary<int, Guid>();
                var entries = new PlaylistEntry[OriginalCount];
                for (var position = 0; position < entries.Length; position++)
                {
                    if ((!cleanMembership && position == DuplicatePosition) || (youtubeRecovery && position == ProtectedOmittedPosition))
                    {
                        var reference = new TrackObservation
                        {
                            Id = Guid.NewGuid(), OwnerUserId = scope.UserId, SourceType = "youtube",
                            ExternalId = ExternalId("youtube", position), InputKind = ObservationInputKind.Reference,
                            MatchStatus = TrackMatchingStatuses.Pending
                        };
                        var observationOnly = new PlaylistEntry
                        {
                            Id = Guid.NewGuid(), PlaylistId = scope.Playlist.Id, OwnerUserId = scope.UserId,
                            Position = position, SourceService = "youtube", TrackObservation = reference
                        };
                        db.AddRange(reference, observationOnly);
                        entries[position] = observationOnly;
                        continue;
                    }
                    var entry = position == 0 ? scope.Entry : scope.AddEntry($"Song {position}", ExternalId("spotify", position));
                    var observation = entry.TrackObservation!;
                    observation.SourceType = "spotify";
                    observation.ExternalId = ExternalId("spotify", position);
                    entry.SourceService = "spotify";
                    entry.Position = position;

                    var spotifyRecording = entry.TrackId!.Value;
                    if (!cleanMembership && DisagreementPositions.Contains(position))
                    {
                        var candidate = new Track { Id = Guid.NewGuid() };
                        db.Add(candidate);
                        spotifyRecording = candidate.Id;
                        candidates.Add(position, spotifyRecording);
                    }
                    ObservationInput.SetPublic(observation, AddCatalog(db, "spotify", position, spotifyRecording));
                    if (!omitted.Contains(position)) AddCatalog(db, "youtube", position, entry.TrackId.Value);
                    entries[position] = entry;
                }

                var spotifyReceipts = entries.Where(entry => entry.SourceService == "spotify")
                    .Select(entry => Receipt(spotify, entry)).ToArray();
                var youtubeReceipts = entries.Where(entry => !omitted.Contains(entry.Position))
                    .Select(entry => Receipt(youtube, entry)).ToArray();
                var youtubeLocalOrder = youtubeRecovery ? youtubeReceipts.Select(receipt => receipt.ExternalId!).ToArray() : null;
                if (youtubeRecovery)
                {
                    var first = FirstSwappedYouTubeSlot;
                    (youtubeReceipts[first], youtubeReceipts[first + 1]) = (youtubeReceipts[first + 1], youtubeReceipts[first]);
                    youtube.LastSyncStatus = "order_conflict";
                }
                var spotifySource = CreateSource(spotify, spotifyAccount.TokenVersion, spotifyReceipts);
                var youtubeSource = CreateSource(youtube, youtubeAccount.TokenVersion, youtubeReceipts,
                    cleanMembership ? null : UnavailableSongNumbers);
                youtubeSource.UnmatchedEntries.UnionWith(omitted.Where(position => position != ProtectedOmittedPosition)
                    .Select(position => entries[position].Id));
                spotify.BaselineName = youtube.BaselineName = scope.Playlist.Name;
                spotify.BaselineJson = new PlaylistSyncBaseline([.. spotifyReceipts], spotifySource.Remote.Revision).Serialize();
                youtube.BaselineJson = new PlaylistSyncBaseline([.. youtubeReceipts], youtubeSource.Remote.Revision)
                {
                    YouTubeRecovery = youtubeRecovery ? YouTubeRecoveryMode.KeepOrder : YouTubeRecoveryMode.None,
                    OrderConflict = youtubeRecovery,
                    YouTubeLocalOrder = youtubeLocalOrder,
                    ProtectedYouTubeObservations = youtubeRecovery ? [entries[ProtectedOmittedPosition].TrackObservationId!.Value] : null
                }.Serialize();

                // The worker found a match after the source acknowledged this observation-only entry.
                if (!cleanMembership)
                {
                    var pending = entries[DuplicatePosition].TrackObservation!;
                    pending.TrackId = entries[DuplicateCandidatePosition].TrackId;
                    pending.MatchStatus = TrackMatchingStatuses.Matched;
                }
                await db.SaveChangesAsync();

                var scenario = new Scenario(scope, spotifySource, youtubeSource, spotifyReceipts, youtubeReceipts, candidates);
                scenario.OriginalEntries = await scenario.EntriesAsync();
                scenario.ExpectedObservations = await scenario.ObservationsAsync();
                return scenario;

                Source CreateSource(ServicePlaylistMapping link, long tokenVersion, PlaylistSyncItem[] receipts,
                    int[]? unavailable = null) => slotWriters
                    ? new SlotSource(scope, link, tokenVersion, receipts, unavailable)
                    : new Source(scope, link, tokenVersion, receipts, unavailable);
            }
            catch
            {
                await scope.DisposeAsync();
                throw;
            }
        }

        public async Task<TrackObservation> AddSongAsync(int number, string sourceService, bool addLocally = false)
        {
            await using var db = Scope.NewContext();
            var track = new Track { Id = Guid.NewGuid() };
            db.Add(track);
            var spotifyCatalog = AddCatalog(db, "spotify", number, track.Id);
            var youtubeCatalog = AddCatalog(db, "youtube", number, track.Id);
            var sourceCatalog = sourceService == "spotify" ? spotifyCatalog : youtubeCatalog;
            var observation = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = Scope.UserId, SourceType = sourceService, ExternalId = sourceCatalog.ExternalId,
                TrackId = track.Id, MatchStatus = TrackMatchingStatuses.Matched, InputKind = ObservationInputKind.Public
            };
            ObservationInput.SetPublic(observation, sourceCatalog);
            db.Add(observation);
            if (addLocally)
                db.Add(new PlaylistEntry
                {
                    Id = Guid.NewGuid(), PlaylistId = Scope.Playlist.Id, OwnerUserId = Scope.UserId,
                    TrackId = track.Id, TrackObservationId = observation.Id, SourceService = sourceService,
                    Position = await db.PlaylistEntries.CountAsync()
                });
            await db.SaveChangesAsync();
            ExpectedObservations = await ObservationsAsync();
            return observation;
        }

        public async Task<TrackObservation> InsertUnmatchedSongAsync(int position, Guid recording)
        {
            await using var db = Scope.NewContext();
            (await db.Playlists.SingleAsync()).AllowDuplicateTracks = false;
            var source = AddCatalog(db, "youtube", OriginalCount, recording);
            var observation = new TrackObservation
            {
                Id = Guid.NewGuid(), OwnerUserId = Scope.UserId, SourceType = source.SourceType,
                ExternalId = source.ExternalId, MatchStatus = TrackMatchingStatuses.Pending
            };
            ObservationInput.SetPublic(observation, source);
            // Move existing rows aside before opening the gap under SQLite's unique position index.
            await db.PlaylistEntries.Where(entry => entry.Position >= position)
                .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Position, entry => entry.Position + OriginalCount));
            await db.PlaylistEntries.Where(entry => entry.Position >= position + OriginalCount)
                .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Position, entry => entry.Position - OriginalCount + 1));
            db.AddRange(observation, new PlaylistEntry
            {
                Id = Guid.NewGuid(), PlaylistId = Scope.Playlist.Id, OwnerUserId = Scope.UserId,
                TrackObservationId = observation.Id, SourceService = source.SourceType, Position = position
            });
            await db.SaveChangesAsync();
            return observation;
        }

        public PlaylistSyncCoordinator Coordinator(ApplicationDbContext db, TimeProvider? clock = null)
            => new(db, [Spotify, YouTube], [Spotify, YouTube], clock ?? TimeProvider.System,
                NullLogger<PlaylistSyncCoordinator>.Instance);

        public async Task<DateTimeOffset?> NextSyncAtAsync()
        {
            await using var db = Scope.NewContext();
            return await db.Playlists.Select(playlist => playlist.NextSyncAt).SingleAsync();
        }

        public async Task RunAsync(string? service = null)
        {
            await using (var db = Scope.NewContext())
            {
                await Coordinator(db).RunAsync(Scope.UserId, Scope.Playlist.Id, service, default);
            }
            await using var inspection = Scope.NewContext();
            Assert.Null(await inspection.Playlists.Select(playlist => playlist.SyncLeaseId).SingleAsync());
        }

        public async Task<EntryState[]> EntriesAsync()
        {
            await using var db = Scope.NewContext();
            return await ReadEntryState(db).ToArrayAsync();
        }

        public async Task<ObservationState[]> ObservationsAsync()
        {
            await using var db = Scope.NewContext();
            return await ReadObservationState(db).ToArrayAsync();
        }

        public async Task<long> LocalRevisionAsync()
        {
            await using var db = Scope.NewContext();
            return await db.Playlists.Select(playlist => playlist.SyncRevision).SingleAsync();
        }

        public async Task<ServicePlaylistMapping> MappingAsync(Source source)
        {
            await using var db = Scope.NewContext();
            return await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(link => link.Id == source.Link.Id);
        }

        public async Task<PlaylistSyncBaseline> ReceiptAsync(ServicePlaylistMapping link)
        {
            await using var db = Scope.NewContext();
            return Assert.IsType<PlaylistSyncBaseline>(await PlaylistReceiptStore.ReadAsync(db, link, default));
        }

        public async Task<PlaylistSourceSnapshot> SourceSnapshotAsync(Source source)
        {
            await using var db = Scope.NewContext();
            return await db.PlaylistSourceSnapshots.AsNoTracking().SingleAsync(snapshot => snapshot.MappingId == source.Link.Id);
        }

        public async Task<OccurrenceState[]> OccurrencesAsync(Source source)
        {
            await using var db = Scope.NewContext();
            return await db.PlaylistSourceOccurrences.AsNoTracking().Where(slot => slot.MappingId == source.Link.Id)
                .OrderBy(slot => slot.Position).Select(slot => new OccurrenceState(
                    new SlotState(slot.Position, slot.ExternalId!, slot.RemoteItemId, slot.IsAvailable),
                    slot.EntryId, slot.IssueCode, slot.CandidateTrackId)).ToArrayAsync();
        }

        public IEnumerable<Hold> SpotifyHolds() => DisagreementPositions.Select(position =>
            new Hold(ExternalId("spotify", position), OriginalEntries[position].Id, PlaylistSyncIssue.RecordingConflict,
                spotifyCandidates[position]));

        public IEnumerable<Hold> YouTubeHolds() =>
        [
            new(ExternalId("youtube", DuplicatePosition), OriginalEntries[DuplicatePosition].Id,
                PlaylistSyncIssue.DuplicateMatch, OriginalEntries[DuplicateCandidatePosition].TrackId)
        ];

        public async Task AssertSourceAsync(Source source, IEnumerable<PlaylistSyncItem> retainedReceipts,
            IEnumerable<Hold> expectedHolds, string expectedStatus = "partial")
        {
            var holds = expectedHolds.ToArray();
            var link = await MappingAsync(source);
            Assert.True(link.LastSyncStatus == expectedStatus, $"{link.Service} sync was '{link.LastSyncStatus}'. {link.LastError}");
            Assert.Equal(holds[0].Reason, link.LastSyncIssueCode);
            Assert.Null(link.PendingWriteJson);
            var baseline = await ReceiptAsync(link);
            Assert.Equal(source.Remote.Revision, baseline.ProviderRevision);
            Assert.Equal(source.Remote.Tracks.Select(slot => ((string?)slot.ExternalId, slot.RemoteItemId)),
                baseline.Items.Select(item => (item.ExternalId, item.RemoteItemId)));
            Assert.Equal(retainedReceipts, baseline.Items.Take(retainedReceipts.Count()));
            var snapshot = await SourceSnapshotAsync(source);
            Assert.Equal((link.Id, Scope.UserId, Scope.Playlist.Id, link.ConnectedServiceAccountId, link.ExternalAccountId,
                    link.Service, link.ServicePlaylistId, source.TokenVersion, source.Remote.Revision, source.Remote.Tracks.Count),
                (snapshot.MappingId, snapshot.UserId, snapshot.PlaylistId, snapshot.ConnectedServiceAccountId, snapshot.ExternalAccountId,
                    snapshot.Service, snapshot.ServicePlaylistId, snapshot.TokenVersion, snapshot.ProviderRevision, snapshot.OccurrenceCount));
            var slots = await OccurrencesAsync(source);
            Assert.Equal(source.Remote.Tracks.Select(SlotIdentity), slots.Select(slot => slot.Identity));
            Assert.Equal(holds, slots.Where(slot => slot.IssueCode is not null).Select(slot =>
                new Hold(slot.Identity.ExternalId, slot.EntryId!.Value, slot.IssueCode!, slot.CandidateTrackId)));
            var unavailable = slots.Where(slot => !slot.Identity.IsAvailable).Select(slot => slot.Identity.ExternalId);
            Assert.Equal(source == YouTube ? UnavailableSongNumbers.Select(number => ExternalId("youtube", number)) : [], unavailable);
        }

        public async Task AssertExportAsync(Source destination, TrackObservation source, Guid entryId)
        {
            var link = await MappingAsync(destination);
            var receipt = (await ReceiptAsync(link)).Items[^1];
            Assert.Equal((source.TrackId, (Guid?)source.Id, ExternalId(destination.PlatformId, SongNumber(source.ExternalId))),
                (receipt.TrackId, receipt.ObservationId, receipt.ExternalId));
            Assert.Equal(new PlaylistDestinationBinding(Scope.UserId, Scope.Playlist.Id, link.Id,
                destination.Account.ConnectedServiceAccountId, destination.Link.ExternalAccountId, destination.PlatformId,
                destination.Link.ServicePlaylistId, entryId, source.TrackId), receipt.DestinationBinding);
            if (destination == YouTube) Assert.Equal(destination.Remote.Tracks[^1].RemoteItemId, receipt.RemoteItemId);
        }

        private static PlaylistSyncItem Receipt(ServicePlaylistMapping link, PlaylistEntry entry)
            => new(entry.TrackId, entry.TrackObservationId, ExternalId(link.Service, entry.Position), link.Service,
                PlaylistDestinationBinding.From(link, entry))
            {
                RemoteItemId = link.Service == "youtube" ? $"item-{entry.Position}" : null
            };

        private static ProviderCatalogItem AddCatalog(ApplicationDbContext db, string service, int number, Guid recording)
        {
            var item = new ProviderCatalogItem
            {
                Id = Guid.NewGuid(), TrackId = recording, SourceType = service, ExternalId = ExternalId(service, number),
                FactsJson = "{}"
            };
            CatalogFixture.Verify(item, new ProviderCatalogFacts
            {
                Title = $"Song {number}", Artist = "Test artist", DurationSeconds = 180
            });
            db.Add(item);
            return item;
        }

        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }

    private class Source : IPlaylistSyncProvider, IPlaylistAppendWriter, IPlaylistSnapshotSource
    {
        private readonly Scope _scope;
        private int _revision;

        public Source(Scope scope, ServicePlaylistMapping link, long tokenVersion, PlaylistSyncItem[] baseline,
            int[]? unavailableSongNumbers = null)
        {
            _scope = scope;
            Link = link;
            TokenVersion = tokenVersion;
            Account = new(link.UserId, link.ConnectedServiceAccountId, link.ExternalAccountId);
            var tracks = baseline.Select((item, position) => new PlaylistRemoteTrack(item.ExternalId!, null, null,
                $"Song {position}", position, unavailableSongNumbers?.Contains(SongNumber(item.ExternalId!)) != true,
                RemoteItemId: item.RemoteItemId)).ToArray();
            Remote = new(link.ServicePlaylistId, scope.Playlist.Name, tracks, Revision, UnavailableItemCount: tracks.Count(slot => !slot.IsAvailable));
        }

        public ServicePlaylistMapping Link { get; }
        public string PlatformId => Link.Service;
        public long TokenVersion { get; }
        public PlatformAccountContext Account { get; }
        public PlaylistRemoteSnapshot Remote { get; private set; }
        public PlaylistRemoteSnapshot? DelayedSnapshot { get; set; }
        public bool ReturnIncompleteCapture { get; set; }
        public PlatformApiException? ThrowOnNextCapture { get; set; }
        public bool FailMaterialization { get; set; }
        public bool LoseNextAppendResponse { get; set; }
        public int Captures { get; private set; }
        public HashSet<Guid> UnmatchedEntries { get; } = [];
        public List<AppendRequest> Appends { get; } = [];
        public List<string> UnexpectedOperations { get; } = [];
        private string Revision => $"{PlatformId}-revision-{_revision}";

        public sealed record AppendRequest(PlatformAccountContext Account, string PlaylistId, string[] ExternalIds,
            PlaylistRemoteSnapshot Expected);

        public void AddFromProvider(TrackObservation observation, int? position = null)
        {
            Assert.Equal(PlatformId, observation.SourceType);
            var tracks = Remote.Tracks.ToList();
            tracks.Insert(position ?? tracks.Count, NewSlot(observation.ExternalId, tracks.Count));
            ChangeTracks(tracks.ToArray());
        }

        public void ReplaceFromProvider(int position, TrackObservation observation)
        {
            Assert.Equal(PlatformId, observation.SourceType);
            var tracks = Remote.Tracks.ToArray();
            tracks[position] = NewSlot(observation.ExternalId, position);
            ChangeTracks(tracks);
        }

        public void RemoveFromProvider(string id)
        {
            Assert.Single(Remote.Tracks, slot => slot.ExternalId == id);
            ChangeTracks(Remote.Tracks.Where(slot => slot.ExternalId != id).ToArray());
        }

        public void MoveFromProvider(string id, int position)
        {
            var tracks = Remote.Tracks.ToList();
            var track = Assert.Single(tracks, slot => slot.ExternalId == id);
            tracks.Remove(track);
            tracks.Insert(position, track);
            ChangeTracks(tracks.ToArray());
        }

        public Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
        {
            Assert.Equal(Account, account);
            Assert.Equal(Remote.Id, playlistId);
            Captures++;
            if (ThrowOnNextCapture is { } failure)
            {
                ThrowOnNextCapture = null;
                throw failure;
            }
            var membership = ReturnIncompleteCapture
                ? Remote with { IsComplete = false, Tracks = Remote.Tracks.Take(100).ToArray(), UnavailableItemCount = 0 }
                : DelayedSnapshot ?? Remote;
            return Task.FromResult(new PlaylistCapturedRead(new(account, PlatformId, Link.ExternalAccountId, TokenVersion),
                membership, MaterializeAsync));

            async Task<PlaylistRemoteSnapshot> MaterializeAsync(Guid? mappingId, CancellationToken token)
            {
                if (FailMaterialization) throw new HttpRequestException("Simulated metadata lookup failure.");
                await using var db = _scope.NewContext();
                var bound = await PlaylistDestinationReadBindings.BindReadAsync(db, account, PlatformId, playlistId,
                    membership.Tracks, token, syncingMappingId: mappingId);
                // Production leaves verified, independently readable recordings for provider
                // ingestion. Supply those identities from the fixture's catalog and owned inputs.
                var ids = bound.Where(slot => slot is { ReadScope: null, IsAvailable: true })
                    .Select(slot => slot.ExternalId).ToArray();
                var catalog = await db.ProviderCatalogItems.AsNoTracking().Where(item =>
                    item.SourceType == PlatformId && ids.Contains(item.ExternalId)).ToListAsync(token);
                var recordings = catalog.Where(item => ProviderCatalogPolicy.IsVerified(item, DateTimeOffset.UtcNow))
                    .ToDictionary(item => item.ExternalId, item => item.TrackId, StringComparer.Ordinal);
                var observations = await db.TrackObservations.AsNoTracking().Where(observation =>
                    observation.OwnerUserId == account.UserId && observation.SourceType == PlatformId
                    && ids.Contains(observation.ExternalId)).ToDictionaryAsync(observation => observation.ExternalId, token);
                return membership with
                {
                    Tracks = bound.Select(slot => slot is { ReadScope: null, IsAvailable: true }
                        && recordings.TryGetValue(slot.ExternalId, out var recording)
                        ? slot with { TrackId = recording, ObservationId = GetObservationId(slot.ExternalId, recording) }
                        : slot).ToArray()
                };

                Guid? GetObservationId(string externalId, Guid? recording)
                    => observations.TryGetValue(externalId, out var observation) && observation.TrackId == recording
                        ? observation.Id : null;
            }
        }

        public async Task<string> AppendAsync(PlatformAccountContext account, string playlistId,
            IReadOnlyList<string> additions, PlaylistRemoteSnapshot expected, CancellationToken ct,
            Func<CancellationToken, Task>? beforeSend = null)
        {
            Assert.Equal(Remote.Tracks.Select(SlotIdentity), expected.Tracks.Select(SlotIdentity));
            Assert.Equal(Remote.Revision, expected.Revision);
            if (beforeSend is not null) await beforeSend(ct);
            if (LoseNextAppendResponse)
            {
                await using var db = _scope.NewContext();
                Assert.NotNull(await db.ServicePlaylistMappings.Where(link => link.Id == Link.Id)
                    .Select(link => link.PendingWriteJson).SingleAsync(ct));
            }
            Appends.Add(new(account, playlistId, additions.ToArray(), expected));
            var newSlots = additions.Select((id, index) => NewSlot(id, Remote.Tracks.Count + index)).ToArray();
            ChangeTracks([.. Remote.Tracks, .. newSlots]);
            if (LoseNextAppendResponse)
            {
                LoseNextAppendResponse = false;
                throw new HttpRequestException("The platform accepted the append before the response was lost.");
            }
            return PlatformId == "youtube" ? Assert.Single(newSlots).RemoteItemId! : Revision;
        }

        private PlaylistRemoteTrack NewSlot(string id, int position)
            => new(id, null, null, $"Song {SongNumber(id)}", position,
                RemoteItemId: PlatformId == "youtube" ? $"new-item-{SongNumber(id)}" : null);

        protected void ChangeTracks(PlaylistRemoteTrack[] tracks)
        {
            _revision++;
            Remote = Remote with
            {
                Revision = Revision, UnavailableItemCount = tracks.Count(slot => !slot.IsAvailable),
                Tracks = tracks.Select((slot, position) => slot with { Position = position }).ToArray()
            };
        }

        public Task<PlaylistRemoteSnapshot> ReadAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => Unexpected<PlaylistRemoteSnapshot>("read without snapshot");

        public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry, CancellationToken ct)
            => UnmatchedEntries.Contains(entry.Id) ? Task.FromResult<string?>(null) : Unexpected<string?>($"resolve {entry.Id}");

        public Task ReconcileAsync(PlatformAccountContext account, string playlistId, IReadOnlyList<string> trackIds,
            PlaylistRemoteSnapshot expected, CancellationToken ct) => Unexpected<object>("replace tracks");

        public Task RenameAsync(PlatformAccountContext account, string playlistId, string name, CancellationToken ct)
            => Unexpected<object>("rename playlist");

        public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => Unexpected<object>("delete playlist");

        public Task<string> CreatePlaylistAsync(PlatformAccountContext account, string name, CancellationToken ct)
            => Unexpected<string>("create playlist");

        public Task ValidateDestinationAsync(PlatformAccountContext account, string playlistId, CancellationToken ct)
            => Task.CompletedTask;

        public Task ValidateCreationAsync(PlatformAccountContext account, CancellationToken ct)
            => Unexpected<object>("validate playlist creation");

        public Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(PlatformAccountContext account, CancellationToken ct)
            => Unexpected<IReadOnlyList<PlaylistRemoteCatalogItem>>("list playlists");

        private Task<T> Unexpected<T>(string operation)
        {
            UnexpectedOperations.Add(operation);
            throw new InvalidOperationException($"Unexpected {PlatformId} operation '{operation}'.");
        }
    }

    private sealed class SlotSource(Scope scope, ServicePlaylistMapping link, long tokenVersion,
        PlaylistSyncItem[] baseline, int[]? unavailableSongNumbers)
        : Source(scope, link, tokenVersion, baseline, unavailableSongNumbers), IPlaylistSlotWriter
    {
        public List<AppliedEdit> Edits { get; } = [];
        public List<PlaylistRemoteSnapshot> EditInputs { get; } = [];
        public int EditConfirmations { get; private set; }
        public Func<int, Task>? BeforeEdit { get; set; }
        public Func<int, Task>? AfterEdit { get; set; }

        public sealed record AppliedEdit(SlotState Target, int? MoveTo);

        public void SetSlotAvailability(string remoteItemId, string videoId, bool isAvailable)
            => ChangeTracks(Remote.Tracks.Select(slot => slot.RemoteItemId == remoteItemId
                ? slot with { IsAvailable = isAvailable, ExternalId = isAvailable ? videoId : $"!unavailable:{remoteItemId}" }
                : slot).ToArray());

        public Task<PlaylistRemoteSnapshot?> ConfirmEditsAsync(PlatformAccountContext account, string playlistId,
            PlaylistRemoteSnapshot expected, IReadOnlyList<PlaylistRemoteTrack> projected, CancellationToken ct)
        {
            if (PlatformId != "youtube") return Task.FromResult<PlaylistRemoteSnapshot?>(null);
            ct.ThrowIfCancellationRequested();
            Assert.Equal((Account, Remote.Id, Remote.Name), (account, playlistId, expected.Name));
            Assert.True(expected.IsComplete);
            Assert.Equal(Remote.Tracks.Select(SlotIdentity), projected.Select(SlotIdentity));
            EditConfirmations++;
            return Task.FromResult<PlaylistRemoteSnapshot?>(expected with { Tracks = projected, Revision = Remote.Revision });
        }

        public async Task ApplyEditsAsync(PlatformAccountContext account, string playlistId,
            PlaylistRemoteSnapshot expected, IReadOnlyList<PlaylistSlotEdit> edits,
            Func<CancellationToken, Task> beforeSend, Func<int, string?, CancellationToken, Task> checkpoint,
            CancellationToken ct)
        {
            Assert.Equal((Account, Remote.Id, Remote.Revision), (account, playlistId, expected.Revision));
            Assert.True(expected.IsComplete);
            Assert.Equal(Remote.Tracks.Select(SlotIdentity), expected.Tracks.Select(SlotIdentity));
            if (edits.Count == 0) return;

            await beforeSend(ct);
            EditInputs.Add(expected);
            var tracks = Remote.Tracks.ToList();
            for (var index = 0; index < edits.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (BeforeEdit is not null) await BeforeEdit(index);
                var edit = edits[index];
                var target = tracks[edit.Position];
                Assert.True(target.IsAvailable);
                if (PlatformId == "youtube") Assert.True(PlaylistSyncCoordinator.IsStableYouTubeItemId(target.RemoteItemId));
                else if (edit.MoveTo is null) Assert.Single(tracks, slot => slot.ExternalId == target.ExternalId);
                Edits.Add(new(SlotIdentity(target with { Position = edit.Position }), edit.MoveTo));
                tracks.RemoveAt(edit.Position);
                if (edit.MoveTo is { } destination) tracks.Insert(destination, target);
                ChangeTracks(tracks.ToArray());
                if (AfterEdit is not null) await AfterEdit(index);
                await checkpoint(index + 1, PlatformId == "spotify" ? Remote.Revision : null, ct);
            }
        }
    }
}
