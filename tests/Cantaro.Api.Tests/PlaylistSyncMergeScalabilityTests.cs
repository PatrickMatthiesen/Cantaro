using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class PlaylistSyncMergeScalabilityTests
{
    [Theory]
    [InlineData("ABCD", "BACD", "ABDC", "BADC")]
    [InlineData("ABCDEF", "BCDAEF", "ABCDFE", "BCDAFE")]
    [InlineData("ABCDEF", "BLACDEF", "ABCRDFE", "BLACRDFE")]
    [InlineData("ABCD", "BACD", "BACD", "BACD")]
    [InlineData("ABCDEF", "BADCEF", "BACDFE", "BADCFE")]
    public void CompatibleReordersAreComposed(string baseline, string current, string remote, string expected)
    {
        var result = PlaylistSyncMerge.Merge(Items(current), Items(baseline), Items(remote), false);

        Assert.False(result.OrderConflict);
        Assert.True(result.LocalReordered);
        Assert.Equal(expected, Ids(result.Items));
    }

    [Theory]
    [InlineData("BACDFEGH", "ACBDEFHG")]
    [InlineData("BCADEFGH", "CABDEFGH")]
    public void CompetingReordersPreserveTheEntireLocalOrder(string current, string remote)
    {
        var result = PlaylistSyncMerge.Merge(Items(current), Items("ABCDEFGH"), Items(remote), false);

        Assert.True(result.OrderConflict);
        Assert.Equal(current, Ids(result.Items));
    }

    [Fact]
    public void ComposingReordersPreservesRepeatedOccurrenceEntryIds()
    {
        var current = Items("BACABC").Select(item => item with { LocalEntryId = Guid.NewGuid() }).ToArray();

        var result = PlaylistSyncMerge.Merge(current, Items("ABCABC"), Items("ABCACB"), true);

        Assert.False(result.OrderConflict);
        Assert.Equal("BACACB", Ids(result.Items));
        Assert.Equal(new[] { 0, 1, 2, 3, 5, 4 }.Select(index => current[index].LocalEntryId),
            result.Items.Select(item => item.LocalEntryId));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeferredOrderAndPersistedConflictKeepLocalOrder(bool deferOrder, bool orderConflict)
    {
        var result = PlaylistSyncMerge.Merge(Items("BACD"), Items("ABCD"), Items("ABDCX"), false,
            orderConflict: orderConflict, deferOrder: deferOrder);

        Assert.Equal(orderConflict, result.OrderConflict);
        Assert.True(result.LocalReordered);
        Assert.Equal("BACXD", Ids(result.Items));
    }

    [Theory]
    [InlineData("ABCEFD", true, "BACDEF")]
    [InlineData("BACDEF", false, "ABCDFE")]
    public void RecoveryComparesLocalOrderAgainstItsOwnAcknowledgment(
        string localBaseline, bool localReordered, string expected)
    {
        var result = PlaylistSyncMerge.Merge(Items("BACDEF"), Items("ABCDEF"), Items("ABCDFE"), false,
            localOrderBaseline: Items(localBaseline));

        Assert.Equal(localReordered, result.LocalReordered);
        Assert.Equal(localReordered, result.OrderConflict);
        Assert.Equal(expected, Ids(result.Items));
    }

    [Fact]
    public void InitialCombineInsertsLeadingRunBeforeFirstSharedAnchorInRemoteOrder()
    {
        var result = PlaylistSyncMerge.Merge(Items("LBACT"), null, Items("WXAYBZCQ"), false);

        Assert.Equal("LBZWXAYCQT", Ids(result.Items));
    }

    [Fact]
    public void PlacementUsesUnavailableAnchorAndSkipsMissingLocalPredecessor()
    {
        var current = Items("LBUCM");
        var positioned = Items("XADBUECF");
        var remote = positioned.Where(item => item.ExternalId != "U").ToArray();
        var result = PlaylistSyncMerge.Merge(current, Items("ABUC"), remote, false,
            acknowledged: positioned, positioned: positioned);

        Assert.False(result.OrderConflict);
        Assert.False(result.LocalReordered);
        Assert.Equal("XDLBUECFM", Ids(result.Items));
        Assert.Same(current[2], result.Items[4]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PlacementUsesTheExactConfirmedReceiptAsAnAnchor(bool initialCombine)
    {
        var first = new PlaylistSyncItem(Guid.NewGuid(), null, "local-first", "test") { LocalEntryId = Guid.NewGuid() };
        var second = first with { ExternalId = "local-second", LocalEntryId = Guid.NewGuid() };
        var binding = new PlaylistDestinationBinding(1, Guid.NewGuid(), Guid.NewGuid(), 2, "account", "youtube",
            "playlist", second.LocalEntryId!.Value, first.TrackId);
        var receipt = new PlaylistSyncItem(first.TrackId, null, "video", "youtube", binding);
        var addition = new PlaylistSyncItem(Guid.NewGuid(), null, "addition", "youtube");

        var result = PlaylistSyncMerge.Merge([first, second], initialCombine ? null : [receipt],
            [receipt, addition], true, confirmedYouTubeOccurrences: [receipt]);

        Assert.False(result.OrderConflict);
        Assert.Equal(new[] { "local-first", "local-second", "addition" }, result.Items.Select(item => item.ExternalId));
        Assert.Equal(second.LocalEntryId, result.Items[1].LocalEntryId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LargeMergeKeepsAllocationBoundedWhilePlacingThousandsOfAdditions(bool initialCombine)
    {
        const int count = 16_000;
        var baseline = Enumerable.Range(0, count).Select(index => Item($"old-{index}")).ToArray();
        var additions = Enumerable.Range(0, count).Select(index => Item($"new-{index}")).ToArray();
        // Local swaps the first pair in each block. Remote swaps the second pair
        // and inserts one new occurrence after each anchor.
        var localIndices = Enumerable.Range(0, count).Select(index => index % 4 < 2 ? index ^ 1 : index).ToArray();
        var remoteIndices = Enumerable.Range(0, count).Select(index => index % 4 >= 2 ? index ^ 1 : index).ToArray();
        var current = localIndices.Select(index => baseline[index]).ToArray();
        var remote = remoteIndices.SelectMany(index => new[] { baseline[index], additions[index] }).ToArray();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var result = PlaylistSyncMerge.Merge(current, initialCombine ? null : baseline, remote, true);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        var expectedIndices = initialCombine ? localIndices : Enumerable.Range(0, count).Select(index => index ^ 1);
        var expected = expectedIndices.SelectMany(index => new[] { baseline[index].ExternalId, additions[index].ExternalId });
        Assert.Equal(expected, result.Items.Select(item => item.ExternalId));
        Assert.False(result.OrderConflict);
        Assert.InRange(allocated, 0, 32 * 1024 * 1024);
    }

    private static PlaylistSyncItem Item(string id) => new(null, null, id, "test");
    private static PlaylistSyncItem[] Items(string ids) => ids.Select(id => Item(id.ToString())).ToArray();
    private static string Ids(IEnumerable<PlaylistSyncItem> items) => string.Concat(items.Select(item => item.ExternalId));
}
