using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task ReconcileAsync_CheckpointsEachMutationAndAwaitsInsertReceipts()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "a", "c"]);
        var writer = await CreateWireWriterAsync(db, wire);
        var checkpointStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCheckpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var requests = new List<YouTubeReconcileInsertion>();

        var write = writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["c", "a", "new", "new", "b"],
            wire.Capture(), null, cancellation.Token, (request, ct) =>
            {
                Assert.Equal(cancellation.Token, ct);
                wire.Calls.Add(request is null ? "check lease" : "save request");
                if (request is not null) requests.Add(request);
                return Task.CompletedTask;
            }, async id =>
            {
                wire.Calls.Add($"ack {id}");
                if (id != "inserted-0") return;
                checkpointStarted.SetResult();
                await releaseCheckpoint.Task;
            });

        await Task.WhenAny(checkpointStarted.Task, write).WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.True(checkpointStarted.Task.IsCompletedSuccessfully);
            Assert.Equal([("new", 2)], wire.Inserts);
        }
        finally
        {
            releaseCheckpoint.SetResult();
            await write;
        }

        Assert.Equal(["metadata", "items", "videos", "metadata", "check lease", "delete", "check lease", "move",
            "save request", "insert", "ack inserted-0", "save request", "insert", "ack inserted-1"], wire.Calls);
        Assert.Equal([("new", 2), ("new", 3)], wire.Inserts);
        Assert.All(requests, request =>
        {
            Assert.Equal(Account, request.Account);
            Assert.Equal("owned", request.PlaylistId);
            Assert.Equal("new", request.VideoId);
        });
        Assert.Empty(requests[0].BeforeItemIds);
        Assert.Equal(["inserted-0"], requests[1].BeforeItemIds);
    }

    [Fact]
    public async Task ReconcileAsync_LeaseFailureStopsBeforeTheNextMutation()
    {
        var client = new FakeClient("a", "b", "a", "c");
        var writer = new YouTubePlaylistWriter(client);
        var leaseLost = new InvalidOperationException("Lease lost.");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["c", "a", "b"], client.Snapshot(), null, default,
                (request, _) =>
                {
                    Assert.Null(request);
                    return client.WriteCount == 0 ? Task.CompletedTask : Task.FromException(leaseLost);
                }));

        Assert.Same(leaseLost, failure);
        Assert.Equal(1, client.DeleteCount);
        Assert.Equal(0, client.MoveCount);
    }

    [Fact]
    public async Task ReconcileAsync_LostInsertReplyRequiresTheNewOccurrenceToBeVisible()
    {
        var client = new FakeClient("a", "b") { FailAfterFirstWrite = true };
        var writer = new YouTubePlaylistWriter(client);
        PlaylistRemoteSnapshot Capture() => client.Snapshot() with { CapturedAccount = new(Account, "youtube", "channel", 1) };
        var before = Capture();
        YouTubeReconcileInsertion? saved = null;
        var receipts = new List<string>();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["a", "a", "b"], before, null, default,
                (request, _) =>
                {
                    Assert.Equal(0, client.WriteCount);
                    saved = request;
                    return Task.CompletedTask;
                }, id =>
                {
                    receipts.Add(id);
                    return Task.CompletedTask;
                }));

        Assert.Equal("youtube_unavailable", failure.Code);
        Assert.Equal(1, client.InsertCount);
        Assert.Empty(receipts);
        var request = Assert.IsType<YouTubeReconcileInsertion>(saved);
        Assert.Equal(["item-0"], request.BeforeItemIds);
        var link = ReconcileInsertionLink();
        Assert.False(request.IsVisible(link, Account, before));
        Assert.True(request.IsVisible(link, Account, Capture()));
        Assert.False(request.MatchesStep(link, Account, before));
        Assert.True((request with { Rejected = true }).MatchesStep(link, Account, before));
        Assert.True(request.MatchesStep(link, Account, Capture()));
        var changed = Capture();
        Assert.False(request.MatchesStep(link, Account, changed with
        {
            Tracks = changed.Tracks.Select(item => item.ExternalId == "b"
                ? item with { RemoteItemId = "replacement" } : item).ToArray()
        }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(YouTubeService.MissingPlaylistItemIdPrefix + "2")]
    [InlineData("item-0")]
    [InlineData("item-2")]
    public async Task ReconcileAsync_RejectsMissingUnstableOrReusedInsertIds(string? returnedId)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "old"]) { InsertReplyId = _ => returnedId };
        var writer = await CreateWireWriterAsync(db, wire);
        var receipts = new List<string>();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["a", "new", "b", "later"], wire.Capture(), null,
                default, inserted: id =>
                {
                    receipts.Add(id);
                    return Task.CompletedTask;
                }));

        Assert.Equal("youtube_playlist_write_unknown", failure.Code);
        Assert.Equal("item-2", wire.Deleted);
        Assert.Equal([("new", 1)], wire.Inserts);
        Assert.Empty(receipts);
    }

    [Fact]
    public void ReconcileInsertion_RequiresCompleteScopedReadAndUnambiguousItemIdentity()
    {
        var wire = new EditWire(["video", "other", "video"]);
        var visible = wire.Capture();
        var link = ReconcileInsertionLink();
        var request = new YouTubeReconcileInsertion(Account, "owned", "video", ["item-0"]);
        var confirmed = request with { ReturnedId = "item-2" };

        Assert.True(confirmed.IsVisible(link, Account, visible));
        Assert.False((request with { ReturnedId = "replacement" }).IsVisible(link, Account, visible));
        Assert.False(request.IsVisible(link, Account, visible with { IsComplete = false }));
        Assert.False(request.IsVisible(link, Account, visible with { Id = "foreign" }));
        Assert.False(request.IsVisible(link, Account, visible with { CapturedAccount = null }));
        var otherAccount = Account with { ExpectedExternalAccountId = "another-channel" };
        Assert.False(request.IsVisible(link, otherAccount, visible));
        Assert.False(request.IsVisible(link, Account, visible with { CapturedAccount = new(otherAccount, "youtube", "another-channel", 1) }));

        Assert.False(request.IsVisible(link, Account, new EditWire(["video", "video", "video"]).Capture()));
        wire.ReplaceItemId(0, "replacement");
        Assert.False(confirmed.IsVisible(link, Account, wire.Capture()));
        wire.ReplaceItemId(0, "item-0");
        wire.ReplaceItemId(2, YouTubeService.MissingPlaylistItemIdPrefix + "2");
        Assert.False(request.IsVisible(link, Account, wire.Capture()));
        wire.ReplaceItemId(2, "item-1");
        Assert.False(request.IsVisible(link, Account, wire.Capture()));
    }

    private static ServicePlaylistMapping ReconcileInsertionLink() => new()
    {
        UserId = Account.UserId,
        ConnectedServiceAccountId = Account.ConnectedServiceAccountId,
        ExternalAccountId = Account.ExpectedExternalAccountId!,
        Service = "youtube",
        ServicePlaylistId = "owned",
        SyncMode = "bidirectional"
    };
}
