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
        var requests = new List<YouTubeReconcileStep>();

        var write = writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["c", "a", "new", "new", "b"],
            wire.Capture(), null, cancellation.Token, (request, ct) =>
            {
                Assert.Equal(cancellation.Token, ct);
                wire.Calls.Add(request.AfterSlots is null ? "save insert" : "save edit");
                requests.Add(request);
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

        Assert.Equal(["metadata", "items", "videos", "metadata", "save edit", "delete", "save edit", "move",
            "save insert", "insert", "ack inserted-0", "save insert", "insert", "ack inserted-1"], wire.Calls);
        Assert.Equal([("new", 2), ("new", 3)], wire.Inserts);
        Assert.All(requests, request =>
        {
            Assert.Equal(Account, request.Account);
            Assert.Equal("owned", request.PlaylistId);
        });
        Assert.Equal(requests[0].AfterSlots, requests[1].BeforeSlots);
        Assert.Equal(requests[1].AfterSlots, requests[2].BeforeSlots);
        Assert.All(requests.Skip(2), request => Assert.Equal("new", request.VideoId));
        Assert.DoesNotContain("inserted-0", requests[2].BeforeItemIds);
        Assert.Equal("inserted-0", requests[3].BeforeItemIds[2]);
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
                    Assert.NotNull(request.AfterSlots);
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
        YouTubeReconcileStep? saved = null;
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
        var request = Assert.IsType<YouTubeReconcileStep>(saved);
        Assert.Equal(["item-0", "item-1"], request.BeforeItemIds);
        var link = ReconcileInsertionLink();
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
        var request = YouTubeReconcileStep.PrepareInsert(Account, "owned", "video",
            [new("item-0", "video", 0), new("item-1", "other", 1)], 2);
        var confirmed = request with { ReturnedId = "item-2" };

        Assert.True(confirmed.MatchesStep(link, Account, visible));
        var repeat = visible with
        {
            Tracks = [.. visible.Tracks, visible.Tracks[2] with { Position = 3, RemoteItemId = "phone" }]
        };
        var write = new PlaylistTrackWrite(["video", "other"], ["video", "other", "video"], []);
        Assert.Null(request.IndependentAdditions(link, Account, write, repeat));
        Assert.Equal(["phone"], confirmed.IndependentAdditions(link, Account, write, repeat));
        Assert.False((request with { ReturnedId = "replacement" }).MatchesStep(link, Account, visible));
        Assert.False(request.MatchesStep(link, Account, visible with { IsComplete = false }));
        Assert.False(request.MatchesStep(link, Account, visible with { Id = "foreign" }));
        Assert.False(request.MatchesStep(link, Account, visible with { CapturedAccount = null }));
        var otherAccount = Account with { ExpectedExternalAccountId = "another-channel" };
        Assert.False(request.MatchesStep(link, otherAccount, visible));
        Assert.False(request.MatchesStep(link, Account, visible with { CapturedAccount = new(otherAccount, "youtube", "another-channel", 1) }));

        Assert.False(request.MatchesStep(link, Account, new EditWire(["video", "video", "video"]).Capture()));
        wire.ReplaceItemId(0, "replacement");
        Assert.False(confirmed.MatchesStep(link, Account, wire.Capture()));
        wire.ReplaceItemId(0, "item-0");
        wire.ReplaceItemId(2, YouTubeService.MissingPlaylistItemIdPrefix + "2");
        Assert.False(request.MatchesStep(link, Account, wire.Capture()));
        wire.ReplaceItemId(2, "item-1");
        Assert.False(request.MatchesStep(link, Account, wire.Capture()));
    }

    [Fact]
    public void ReconcileInsertion_OnlyResumesOnEitherSideOfTheRecordedMoveWithTheSameOccurrences()
    {
        var link = ReconcileInsertionLink();
        var wire = new EditWire(["a", "x", "b", "c"]);
        var before = wire.Capture();
        var slots = before.Tracks.Select(item => new YouTubeWritablePlaylistItem(
            item.RemoteItemId!, item.ExternalId, item.Position)).ToArray();
        var checkpoint = YouTubeReconcileStep.PrepareEdit(Account, "owned", slots, 3, 2);
        var after = before with { Tracks = [before.Tracks[0], before.Tracks[1],
            before.Tracks[3] with { Position = 2 }, before.Tracks[2] with { Position = 3 }] };

        Assert.True(checkpoint.MatchesStep(link, Account, before));
        Assert.False(checkpoint.MatchesStep(link, Account, before, accepted: true));
        Assert.True(checkpoint.MatchesStep(link, Account, after));
        Assert.Equal("item-1", checkpoint.BeforeItemIds[1]);
        Assert.False(checkpoint.MatchesStep(link, Account, after with
        {
            Tracks = after.Tracks.Select(item => item.ExternalId == "x"
                ? item with { RemoteItemId = "another-x" } : item).ToArray()
        }));

        var write = new PlaylistTrackWrite(["a", "b", "c"], ["a", "x", "c", "b"], [])
            { YouTubeAcceptedAt = DateTimeOffset.UtcNow };
        var phone = new PlaylistRemoteTrack("phone-video", null, null, "Phone", 0, RemoteItemId: "phone-item");
        PlaylistRemoteSnapshot WithPhone(PlaylistRemoteSnapshot snapshot) => snapshot with
        {
            Tracks = [phone, .. snapshot.Tracks.Select(item => item with { Position = item.Position + 1 })]
        };
        var observed = WithPhone(after);
        Assert.Equal(["phone-item"], checkpoint.IndependentAdditions(link, Account, write, observed));
        Assert.Null(checkpoint.IndependentAdditions(link, Account, write, WithPhone(before)));
        Assert.Null(checkpoint.IndependentAdditions(link, Account, write, observed with
        {
            Tracks = observed.Tracks.Select(item => item.ExternalId == "b"
                ? item with { RemoteItemId = "replacement" } : item).ToArray()
        }));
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
