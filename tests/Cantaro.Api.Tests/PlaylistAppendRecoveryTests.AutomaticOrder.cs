using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistAppendRecoveryTests
{
    [Theory]
    [InlineData("bidirectional", false, true, false)]
    [InlineData("bidirectional", false, true, true)]
    [InlineData("bidirectional", true, false, false)]
    [InlineData("from_cantaro", false, false, false)]
    public async Task PlacementDoesNotTurnAnAdditionIntoAMove(string mode, bool allowDuplicates, bool prepend, bool unavailable)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        scope.Link.SyncMode = mode;
        scope.Playlist.AllowDuplicateTracks = allowDuplicates;
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: false, count: 2, unavailable);
        provider.ResolveAdditions = true;
        provider.NewestFirst = !prepend;
        if (prepend)
        {
            scope.Entry.Position = 3;
            await scope.Db.SaveChangesAsync();
        }
        await using var inspection = scope.NewContext();
        var originalOrder = await ReadEntryState(inspection).Select(entry => entry.Id).ToArrayAsync();
        var localVideos = prepend ? ids.Append(HeldId) : new[] { HeldId }.Concat(ids);
        var remoteVideos = prepend ? new[] { HeldId }.Concat(ids) : ids.Reverse().Append(HeldId);
        var clock = BatchClock();
        for (var pass = 0; pass < 3; pass++)
        {
            var link = await RunFreshSyncAsync(scope, provider, clock);
            Assert.Empty(provider.OtherCalls);
            Assert.Equal("success", link.LastSyncStatus);
            Assert.Null(link.PendingWriteJson);
            Assert.Equal(ids, provider.AttemptedInserts);
            var slots = await ReadSourceOccurrencesAsync(inspection, scope.Link, provider.Remote.Revision!, provider.Remote.Tracks.Count);
            Assert.Equal(provider.Remote.Tracks.Select(PositionAndIdentity),
                slots.Select(slot => (slot.Position, slot.ExternalId, slot.IsAvailable, slot.RemoteItemId)));
            var receipt = await PlaylistReceiptStore.ReadAsync(inspection, link, default);
            Assert.Equal(localVideos, receipt!.YouTubeLocalOrder);
            Assert.Equal(remoteVideos, receipt.Items.Select(item => item.ExternalId));
            Assert.Equal(provider.Remote.Tracks.Where(slot => slot.IsAvailable).Select(slot => slot.RemoteItemId),
                receipt.Items.Select(item => item.RemoteItemId));
            Assert.Equal(originalOrder, await ReadEntryState(inspection).Select(entry => entry.Id).ToArrayAsync());
            clock.Advance(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task AdditionBetweenRetainedVideosAppendsWhenYouTubeSortsAtTheTail()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: false, count: YouTubeBatchCap + 1);
        var clock = BatchClock();
        await RunFreshSyncAsync(scope, provider, clock);
        Assert.Equal(ids[..^1], provider.AttemptedInserts);

        await using var edit = scope.NewContext();
        var entries = await edit.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        entries[^1].Position = entries.Count;
        await edit.SaveChangesAsync();
        entries[^1].Position = 1;
        foreach (var entry in entries.Skip(1).SkipLast(1)) entry.Position++;
        (await edit.Playlists.SingleAsync()).SyncRevision++;
        await edit.SaveChangesAsync();
        clock.Advance(TimeSpan.FromSeconds(1));

        var link = await RunFreshSyncAsync(scope, provider, clock);
        Assert.Equal(ids, provider.AttemptedInserts);
        Assert.Empty(provider.OtherCalls);
        Assert.Equal("success", link.LastSyncStatus);
        var receipt = await PlaylistReceiptStore.ReadAsync(edit, link, default);
        Assert.Equal(new[] { HeldId, ids[^1] }.Concat(ids[..^1]), receipt!.YouTubeLocalOrder);
        await AssertAcceptedBatchStateAsync(scope, provider, link, held: false);
        await AssertStableBatchAsync(scope, provider, clock, link, held: false);
    }

    [Theory]
    [InlineData("bidirectional", true)]
    [InlineData("from_cantaro", false)]
    public async Task LaterLocalReorderStillReachesTheWriter(string mode, bool allowDuplicates)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        scope.Link.SyncMode = mode;
        scope.Playlist.AllowDuplicateTracks = allowDuplicates;
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: false, count: 2);
        provider.NewestFirst = true;
        var clock = BatchClock();
        var appended = await RunFreshSyncAsync(scope, provider, clock);
        Assert.Equal("success", appended.LastSyncStatus);
        Assert.Empty(provider.OtherCalls);

        await using var edit = scope.NewContext();
        var entries = await edit.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync();
        entries[0].Position = entries.Count;
        await edit.SaveChangesAsync();
        entries[0].Position = 1;
        entries[1].Position = 0;
        (await edit.Playlists.SingleAsync()).SyncRevision++;
        await edit.SaveChangesAsync();

        var reordered = await RunFreshSyncAsync(scope, provider, clock);
        Assert.Equal("ReconcileAsync", Assert.Single(provider.OtherCalls));
        Assert.Equal(new[] { ids[0], HeldId, ids[1] }, PlaylistSyncBaseline.Parse(reordered.PendingWriteJson)?.TrackWrite?.Target);
        Assert.Equal(ids, provider.AttemptedInserts);
    }

    [Fact]
    public async Task ManualSortingRejectionIsActionableAndRequiresFreshEvidenceToRetry()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: true, count: 1);
        var clock = BatchClock();
        provider.ManualSortRequired = true;

        var failed = await RunFreshSyncAsync(scope, provider, clock);
        var intent = PlaylistSyncBaseline.Parse(failed.PendingWriteJson);
        Assert.True(intent?.TrackWrite?.Append?.Rejected);
        Assert.Contains("Manual", PlaylistSyncIssue.ForStatus(failed).Message);
        Assert.Null(failed.NextAttemptAt);
        Assert.Same(provider.Original, provider.Remote);

        // A previously interrupted request can have a verified rejection
        // checkpoint but still carry the old generic error on its link.
        failed.LastSyncIssueCode = PlaylistSyncIssue.WriteUncertain;
        failed.LastError = PlaylistSyncIssue.UnverifiedChangeMessage;
        Assert.Contains("Retry sync", PlaylistSyncIssue.ForStatus(failed).Message);

        provider.ManualSortRequired = false;
        var recovered = await RunFreshSyncAsync(scope, provider, clock);
        Assert.Equal(ids.Concat(ids), provider.AttemptedInserts);
        await AssertAcceptedBatchStateAsync(scope, provider, recovered, held: true);
        await AssertStableBatchAsync(scope, provider, clock, recovered, held: true);
    }

    [Fact]
    public async Task MoreAdditionsAfterAutomaticSortingDoNotForcePositionalWrites()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: false, count: YouTubeBatchCap + 2);
        var clock = BatchClock();
        provider.NewestFirst = true;
        await using var inspection = scope.NewContext();
        var originalEntries = await ReadEntryState(inspection).ToArrayAsync();

        for (var i = 0; i < 3; i++)
        {
            await RunFreshSyncAsync(scope, provider, clock);
            clock.Advance(TimeSpan.FromSeconds(2));
        }
        Assert.Empty(provider.OtherCalls);
        Assert.Equal(ids, provider.AttemptedInserts);
        Assert.Equal(ids.Reverse(), provider.Remote.Tracks.Take(ids.Length).Select(slot => slot.ExternalId));
        Assert.Equal(originalEntries, await ReadEntryState(inspection).ToArrayAsync());
    }

    [Fact]
    public async Task TailAdditionsAfterMatchingWithUnavailableSlotsStillUseTheAppendWriter()
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held: false, count: 2, unavailable: true);
        var clock = BatchClock();
        provider.ResolveAdditions = true;
        provider.NewestFirst = true;
        scope.Link.DesiredName = scope.Playlist.Name = "New name";
        await scope.Db.SaveChangesAsync();
        var renamed = await RunFreshSyncAsync(scope, provider, clock);
        Assert.Equal("New name", provider.Remote.Name);
        Assert.Equal("success", renamed.LastSyncStatus);
        Assert.Empty(provider.OtherCalls);
        Assert.Equal(ids, provider.AttemptedInserts);
        Assert.Equal(provider.Original.Tracks.Select(slot => slot.RemoteItemId),
            provider.Remote.Tracks.Skip(2).Select(slot => slot.RemoteItemId));

        var next = await RunFreshSyncAsync(scope, provider, clock);
        Assert.Null(next.PendingWriteJson);
        Assert.Equal("success", next.LastSyncStatus);
        Assert.Equal(ids, provider.AttemptedInserts);
        Assert.Empty(provider.OtherCalls);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ConfirmedBatchMayAppearNewestFirstWithoutBeingSentOrMovedAgain(bool held, bool delayed)
    {
        await using var scope = await Scope.CreateAsync("youtube", relational: true);
        var (provider, ids) = await SeedYouTubeBatchAsync(scope, held, count: 2);
        var clock = BatchClock();
        await using var inspection = scope.NewContext();
        var originalEntries = await ReadEntryState(inspection).ToArrayAsync();
        provider.NewestFirst = true;
        provider.ReturnStaleConfirmation = delayed;

        var verified = await RunFreshSyncAsync(scope, provider, clock);
        if (delayed)
        {
            Assert.NotNull(verified.PendingWriteJson);
            clock.Advance(TimeSpan.FromSeconds(1));
            verified = await RunFreshSyncAsync(scope, provider, clock, scheduled: true);
        }
        Assert.Null(verified.PendingWriteJson);
        Assert.Equal(ids.Reverse(), provider.Remote.Tracks.Take(2).Select(slot => slot.ExternalId));
        var remote = provider.Remote;
        for (var i = 0; i < 2; i++)
        {
            var saved = await RunFreshSyncAsync(scope, provider, clock);
            Assert.Equal(held ? "partial" : "success", saved.LastSyncStatus);
            Assert.Equal(originalEntries, await ReadEntryState(inspection).ToArrayAsync());
            Assert.Null(saved.NextAttemptAt);
            Assert.Null(saved.PendingWriteJson);
            Assert.Same(remote, provider.Remote);
            Assert.Equal(ids, provider.AttemptedInserts);
            Assert.Empty(provider.OtherCalls);
            var baseline = await PlaylistReceiptStore.ReadAsync(scope.Db, saved, default);
            Assert.Equal(remote.Tracks.Where(slot => slot.IsAvailable).Select(slot => slot.RemoteItemId),
                baseline!.Items.Select(item => item.RemoteItemId));
        }
    }
}
