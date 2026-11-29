using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class MediaRelationGraphRefreshQueueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enqueue_UpgradesQueuedRoutineWithoutChangingItsPosition(bool hasSnapshot)
    {
        var queue = new MediaRelationGraphRefreshQueue();
        var snapshot = hasSnapshot ? Guid.NewGuid() : (Guid?)null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = queue.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        Assert.True(queue.Enqueue(42, " AniList ", " 100 "));
        Assert.True(queue.Enqueue(42, "anilist", "200"));
        Assert.True(queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: snapshot));
        Assert.False(queue.Enqueue(42, "anilist", "100"));

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(new MediaRelationGraphRefreshWorkItem(42, "anilist", "100", true, snapshot), reader.Current);
        queue.Complete(reader.Current);

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(new MediaRelationGraphRefreshWorkItem(42, "anilist", "200"), reader.Current);
        queue.Complete(reader.Current);
    }

    [Fact]
    public async Task Enqueue_ConcurrentRepairsSurviveRoutineCompletionAndDeduplicateBySnapshot()
    {
        var queue = new MediaRelationGraphRefreshQueue();
        var firstSnapshot = Guid.NewGuid();
        var secondSnapshot = Guid.NewGuid();
        var snapshots = new[] { firstSnapshot, secondSnapshot, firstSnapshot, secondSnapshot };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var reader = queue.ReadAllAsync(timeout.Token).GetAsyncEnumerator();

        Assert.True(queue.Enqueue(42, "anilist", "100"));
        Assert.True(await reader.MoveNextAsync());
        var routine = reader.Current;

        var producers = snapshots.Select(snapshot => Task.Run(async () =>
        {
            await start.Task;
            return queue.Enqueue(42, "anilist", "100", repairSnapshot: true, expectedSnapshotId: snapshot);
        })).ToArray();
        var completion = Task.Run(async () =>
        {
            await start.Task;
            queue.Complete(routine);
        });
        start.SetResult();

        var accepted = await Task.WhenAll(producers);
        await completion;
        Assert.Equal(2, accepted.Count(result => result));

        var delivered = new HashSet<Guid?>();
        for (var index = 0; index < 2; index++)
        {
            Assert.True(await reader.MoveNextAsync());
            var repair = reader.Current;
            Assert.True(repair.RepairSnapshot);
            Assert.True(delivered.Add(repair.ExpectedSnapshotId));
            queue.Complete(routine);
            Assert.False(queue.Enqueue(42, "anilist", "100", repairSnapshot: true,
                expectedSnapshotId: repair.ExpectedSnapshotId));
            queue.Complete(repair);
        }

        Assert.True(delivered.SetEquals([firstSnapshot, secondSnapshot]));
        Assert.True(queue.Enqueue(42, "anilist", "100"));
        Assert.True(await reader.MoveNextAsync());
        Assert.False(reader.Current.RepairSnapshot);
        queue.Complete(reader.Current);
    }
}
