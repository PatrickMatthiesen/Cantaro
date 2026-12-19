using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public class MediaLibraryImportQueueTests
{
    [Fact]
    public async Task EnqueueAsync_StoresQueuedEventForLateSubscribers()
    {
        var queue = new MediaLibraryImportQueue();

        var workItem = await queue.EnqueueAsync(123, "AniList", CancellationToken.None);

        Assert.True(queue.TryGetLatestEvent(123, workItem.ImportId, out var queuedEvent));
        Assert.False(queue.TryGetLatestEvent(124, workItem.ImportId, out _));
        Assert.NotNull(queuedEvent);
        Assert.Equal("AniList", queuedEvent.ProviderId);
        Assert.Equal(workItem.ImportId, queuedEvent.ImportId);
        Assert.Equal("queued", queuedEvent.Status);
        var owner = queue.Subscribe(123, out _, workItem.ImportId);
        var otherUser = queue.Subscribe(124, out _, workItem.ImportId);
        Assert.True(owner.TryRead(out var replayed));
        Assert.Same(queuedEvent, replayed);
        Assert.False(otherUser.TryRead(out _));
    }

    [Fact]
    public async Task Publish_ReplacesLatestEventForImport()
    {
        var queue = new MediaLibraryImportQueue();
        var workItem = await queue.EnqueueAsync(123, "AniList", CancellationToken.None);
        var completedAt = DateTimeOffset.UtcNow;

        queue.Publish(123, new MediaLibraryImportEventDto
        {
            ProviderId = "AniList",
            ImportId = workItem.ImportId,
            Status = "completed",
            CreatedEntries = 2,
            UpdatedEntries = 3,
            OccurredAt = completedAt
        });

        Assert.True(queue.TryGetLatestEvent(123, workItem.ImportId, out var latestEvent));
        Assert.NotNull(latestEvent);
        Assert.Equal("completed", latestEvent.Status);
        Assert.Equal(2, latestEvent.CreatedEntries);
        Assert.Equal(3, latestEvent.UpdatedEntries);
        Assert.Equal(completedAt, latestEvent.OccurredAt);
    }

    [Fact]
    public async Task EnqueueAsync_ReusesActiveImport()
    {
        var queue = new MediaLibraryImportQueue();

        var firstWorkItem = await queue.EnqueueAsync(123, "AniList", CancellationToken.None);
        var secondWorkItem = await queue.EnqueueAsync(123, "anilist", CancellationToken.None);

        Assert.Equal(firstWorkItem.ImportId, secondWorkItem.ImportId);
    }

    [Fact]
    public async Task EnqueueAsync_RequeuesPausedImportWithTheSameId()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var queue = new MediaLibraryImportQueue();
        var first = await queue.EnqueueAsync(123, "myanimelist", timeout.Token);
        await using var queued = queue.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await queued.MoveNextAsync());
        queue.Pause(queued.Current, queue.GetReconnectVersion(first));

        var resumed = await queue.EnqueueAsync(123, "myanimelist", timeout.Token);

        Assert.Same(first, resumed);
        Assert.True(queue.TryGetLatestEvent(123, first.ImportId, out var latestEvent));
        Assert.Equal("queued", latestEvent?.Status);
        Assert.True(await queued.MoveNextAsync());
        Assert.Same(first, queued.Current);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectResumesAnImportWithTheSameId(bool reconnectBeforePause)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var queue = new MediaLibraryImportQueue();
        var first = await queue.EnqueueAsync(123, "simkl", timeout.Token);
        await using var queued = queue.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await queued.MoveNextAsync());
        var version = queue.GetReconnectVersion(first);

        if (reconnectBeforePause) queue.ResumeAfterReconnect(123, "simkl");
        queue.Pause(first, version);
        if (!reconnectBeforePause) queue.ResumeAfterReconnect(123, "simkl");

        Assert.True(await queued.MoveNextAsync());
        Assert.Same(first, queued.Current);
        Assert.True(queue.TryGetLatestEvent(123, first.ImportId, out var latestEvent));
        Assert.Equal("queued", latestEvent?.Status);
    }

    [Fact]
    public async Task CancelPaused_ClearsPausedImportAndCompleteIgnoresStaleWorkItem()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var queue = new MediaLibraryImportQueue();
        var first = await queue.EnqueueAsync(123, "simkl", timeout.Token);
        await using var queued = queue.ReadAllAsync(timeout.Token).GetAsyncEnumerator();
        Assert.True(await queued.MoveNextAsync());
        queue.Pause(first, queue.GetReconnectVersion(first));

        Assert.True(queue.CancelPaused(123, "SIMKL"));
        Assert.False(queue.CancelPaused(123, "simkl"));
        Assert.True(queue.TryGetLatestEvent(123, first.ImportId, out var failedEvent));
        Assert.Equal("failed", failedEvent?.Status);
        Assert.Contains("disconnected", failedEvent?.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var second = await queue.EnqueueAsync(123, "simkl", timeout.Token);
        Assert.NotEqual(first.ImportId, second.ImportId);

        // Stale completion for the cancelled import must not evict the new active import.
        queue.Complete(first);
        var reused = await queue.EnqueueAsync(123, "simkl", timeout.Token);
        Assert.Equal(second.ImportId, reused.ImportId);
    }
}
