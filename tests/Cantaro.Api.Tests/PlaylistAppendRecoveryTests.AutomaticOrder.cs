using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class PlaylistAppendRecoveryTests
{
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
        await RunFreshSyncAsync(scope, provider, clock);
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
