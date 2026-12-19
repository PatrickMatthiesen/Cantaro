using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Theory]
    [InlineData("new-video")]
    [InlineData("repeat")]
    public async Task ReconcileAsync_AppendsToLargeDuplicatePrefixWithoutMovingExistingItems(string appendedVideo)
    {
        var initial = Enumerable.Repeat("repeat", 4_999).ToArray();
        var desired = initial.Append(appendedVideo).ToArray();
        var client = new FakeClient(initial);
        var writer = new YouTubePlaylistWriter(client);
        var originalItemIds = client.ItemIds;
        var snapshot = client.Snapshot();

        // FakeClient completes each playlist operation synchronously.
        var before = GC.GetAllocatedBytesForCurrentThread();
        await writer.ReconcileAsync(Account, "owned", desired, snapshot, CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(desired, client.VideoIds);
        Assert.Equal(originalItemIds.Append("item-4999"), client.ItemIds);
        Assert.Equal([appendedVideo], client.InsertedVideoIds);
        Assert.Empty(client.MovedItemIds);
        Assert.Empty(client.DeletedItemIds);
        Assert.InRange(allocated, 0, 16 * 1024 * 1024);
    }

    [Fact]
    public async Task ReconcileAsync_ReordersDenseDuplicatesWithOneMoveAndPreservesUnavailableItems()
    {
        const int duplicateCount = 4_997;
        var initial = new string?[] { "repeat", "marker", "repeat" }
            .Concat(Enumerable.Repeat("repeat", duplicateCount - 1)).Append(null).ToArray();
        var desired = Enumerable.Repeat("repeat", duplicateCount).Prepend("marker").ToArray();
        var client = new FakeClient(initial);
        client.SetUnavailableAt(2);
        var writer = new YouTubePlaylistWriter(client);
        var originalItemIds = client.ItemIds;
        var protectedItemIds = client.ProtectedItemIds;
        var snapshot = client.Snapshot();

        var before = GC.GetAllocatedBytesForCurrentThread();
        await writer.ReconcileAsync(Account, "owned", desired, snapshot, CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(new[] { "marker", "repeat", "repeat" }.Concat(initial.Skip(3)), client.VideoIds);
        Assert.Equal(new[] { "item-1", "item-0" }.Concat(originalItemIds.Skip(2)), client.ItemIds);
        Assert.Equal(protectedItemIds, client.ProtectedItemIds);
        Assert.Equal(["item-1"], client.MovedItemIds);
        Assert.Empty(client.InsertedVideoIds);
        Assert.Empty(client.DeletedItemIds);
        Assert.InRange(allocated, 0, 24 * 1024 * 1024);
    }
}
