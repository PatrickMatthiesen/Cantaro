using System.Diagnostics;
using System.Net;
using System.Text;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Google.Apis.Http;
using Google.Apis.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task AppendAsync_InsertsAfterAllDuplicateAndUnavailableSlots()
    {
        var client = new FakeClient("a", "a", "private-video", null);
        client.SetUnavailableAt(2);
        IPlaylistAppendWriter writer = new YouTubePlaylistWriter(client);

        var id = await writer.AppendAsync(Account, "owned", ["new-video"], client.Snapshot(), default);

        Assert.Equal("item-4", id);
        Assert.Equal(["item-0", "item-1", "item-2", "item-3", id], client.ItemIds);
        Assert.Equal(["a", "a", "private-video", null, "new-video"], client.VideoIds.AsEnumerable());
        Assert.Equal("new-video", Assert.Single(client.InsertedVideoIds));
        Assert.Equal(1, client.WriteCount);
    }

    [Theory]
    [InlineData("swapped-items")]
    [InlineData("repeated-item-id")]
    [InlineData("missing-item-id")]
    [InlineData("sentinel-item-id")]
    [InlineData("video-changed")]
    [InlineData("availability-changed")]
    [InlineData("already-present")]
    [InlineData("unavailable-duplicate")]
    [InlineData("incomplete")]
    [InlineData("wrong-playlist")]
    public async Task AppendAsync_RejectsChangedOrUnprovenOccurrences(string change)
    {
        var client = new FakeClient("a", "a", "private-video");
        client.SetUnavailableAt(2);
        IPlaylistAppendWriter writer = new YouTubePlaylistWriter(client);
        var expected = client.Snapshot();
        var tracks = expected.Tracks.ToArray();
        var addition = "new-video";
        switch (change)
        {
            case "swapped-items":
                (tracks[0], tracks[1]) = (tracks[0] with { RemoteItemId = tracks[1].RemoteItemId },
                    tracks[1] with { RemoteItemId = tracks[0].RemoteItemId });
                break;
            case "repeated-item-id":
                tracks[1] = tracks[1] with { RemoteItemId = tracks[0].RemoteItemId };
                break;
            case "missing-item-id":
                tracks[2] = tracks[2] with { RemoteItemId = null };
                break;
            case "sentinel-item-id":
                tracks[2] = tracks[2] with { RemoteItemId = $"{YouTubeService.MissingPlaylistItemIdPrefix}2" };
                break;
            case "video-changed":
                client.SetVideoIdAt(0, "different-video");
                break;
            case "availability-changed":
                client.SetUnavailableAt(0);
                break;
            case "already-present":
                addition = "a";
                break;
            case "unavailable-duplicate":
                addition = "private-video";
                break;
            case "incomplete":
                expected = expected with { IsComplete = false };
                break;
            case "wrong-playlist":
                expected = expected with { Id = "foreign" };
                break;
        }

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(Account, "owned", [addition], expected with { Tracks = tracks }, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(0, client.WriteCount);
    }

    [Fact]
    public async Task AppendAsync_RejectsInvalidBatchAndAccountBeforeWriting()
    {
        var client = new FakeClient();
        IPlaylistAppendWriter writer = new YouTubePlaylistWriter(client);
        var expected = client.Snapshot();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.AppendAsync(Account, "owned", [], expected, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.AppendAsync(Account, "owned", ["new", "new"], expected, default));
        var malformed = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(Account, "owned", ["watch?v=new"], expected, default));
        var wrongAccount = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(Account with { ExpectedExternalAccountId = "other-channel" }, "owned", ["new"], expected, default));

        Assert.Equal("youtube_invalid_id", malformed.Code);
        Assert.Equal("destination_unavailable", wrongAccount.Code);
        Assert.Equal(0, client.WriteCount);
    }

    [Fact]
    public async Task AppendAsync_DoesNotResendAfterTheFirstInsertMayHaveSucceeded()
    {
        var client = new FakeClient("a") { FailAfterFirstWrite = true };
        IPlaylistAppendWriter writer = new YouTubePlaylistWriter(client);
        var expected = client.Snapshot();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(Account, "owned", ["new-video"], expected, default));
        var stale = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(Account, "owned", ["new-video"], expected, default));

        Assert.Equal("youtube_unavailable", failure.Code);
        Assert.Equal("remote_changed", stale.Code);
        Assert.Equal(["a", "new-video"], client.VideoIds.AsEnumerable());
        Assert.Equal(1, client.WriteCount);
    }

    [Fact]
    public async Task AppendBatchAsync_PersistsEachNewSlotInOrderBeforeSendingTheNextVideo()
    {
        var client = new FakeClient("a", "a", null);
        IYouTubeAppendBatchWriter writer = new YouTubePlaylistWriter(client);
        using var cancellation = new CancellationTokenSource();
        var checkpoints = new List<string>();
        var prepared = 0;

        await writer.AppendBatchAsync(Account, "owned", ["new-one", "new-two", "new-three"], client.Snapshot(), ct =>
        {
            Assert.Equal(cancellation.Token, ct);
            Assert.Equal(1, client.ReadCount);
            Assert.Equal(checkpoints.Count, prepared);
            Assert.Equal(checkpoints.Count, client.WriteCount);
            prepared++;
            return Task.CompletedTask;
        }, (count, itemId, ct) =>
        {
            Assert.Equal(cancellation.Token, ct);
            Assert.Equal(count, prepared);
            Assert.Equal(checkpoints.Count + 1, count);
            Assert.Equal(count, client.WriteCount);
            Assert.Equal(client.ItemIds[^1], itemId);
            checkpoints.Add(itemId);
            return Task.CompletedTask;
        }, cancellation.Token);

        Assert.Equal(3, prepared);
        Assert.Equal(1, client.ReadCount);
        Assert.Equal(["item-3", "item-4", "item-5"], checkpoints);
        Assert.Equal(["item-0", "item-1", "item-2", .. checkpoints], client.ItemIds);
        Assert.Equal(["new-one", "new-two", "new-three"], client.InsertedVideoIds);
    }

    [Fact]
    public async Task AppendBatchAsync_StopsWhenCheckpointFailsAndRejectsReplayAgainstOldSnapshot()
    {
        var client = new FakeClient("a");
        IYouTubeAppendBatchWriter writer = new YouTubePlaylistWriter(client);
        var expected = client.Snapshot();
        var checkpointFailure = new InvalidOperationException("Checkpoint failed.");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "new-two"], expected, _ => Task.CompletedTask, async (count, id, _) =>
            {
                Assert.Equal(1, count);
                Assert.Equal("item-1", id);
                await Task.Yield();
                throw checkpointFailure;
            }, default));
        var stale = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "new-two"], expected, NeverPrepare, NeverCheckpoint, default));

        Assert.Same(checkpointFailure, failure);
        Assert.Equal("remote_changed", stale.Code);
        Assert.Equal(["new-one"], client.InsertedVideoIds);
    }

    [Fact]
    public async Task AppendBatchAsync_RejectsInvalidAdditionsAndMismatchedCaptureBeforePreflight()
    {
        var client = new FakeClient("a");
        IYouTubeAppendBatchWriter writer = new YouTubePlaylistWriter(client);
        var expected = client.Snapshot();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.AppendBatchAsync(
            Account, "owned", [], expected, NeverPrepare, NeverCheckpoint, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.AppendBatchAsync(
            Account, "owned", Enumerable.Range(0, 26).Select(index => $"video-{index}").ToArray(),
            expected, NeverPrepare, NeverCheckpoint, default));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "new-one"], expected, NeverPrepare, NeverCheckpoint, default));
        var malformed = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "watch?v=invalid"], expected, NeverPrepare, NeverCheckpoint, default));
        var known = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "a"], expected, NeverPrepare, NeverCheckpoint, default));
        var wrongCapture = expected with
        {
            CapturedAccount = new(Account with { ConnectedServiceAccountId = 42 }, "youtube", "channel", 1)
        };
        var wrongScope = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one"], wrongCapture, NeverPrepare, NeverCheckpoint, default));

        Assert.Equal("youtube_invalid_id", malformed.Code);
        Assert.Equal("remote_changed", known.Code);
        Assert.Equal("remote_changed", wrongScope.Code);
        Assert.Equal(0, client.ReadCount);
        Assert.Equal(0, client.WriteCount);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    public async Task Append_ReadsExactSlotsOnceBeforeAnyInsert(bool batch, bool recent, bool staleRevision)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new AppendWire { Revision = staleRevision ? "changed" : "etag" };
        var writer = await CreateAppendWriterAsync(db, wire);
        var expected = new FakeClient("a").Snapshot() with
        {
            CapturedAccount = new(Account, "youtube", "channel", 1),
            CapturedTimestamp = Stopwatch.GetTimestamp() - (recent ? 0 : Stopwatch.Frequency * 60)
        };
        if (staleRevision)
        {
            var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
                Account, "owned", ["new-one"], expected, NeverPrepare, NeverCheckpoint, default));
            Assert.Equal("remote_changed", failure.Code);
            Assert.Equal(["items", "metadata"], wire.Calls);
        }
        else if (batch)
        {
            var newItems = new List<string>();
            await writer.AppendBatchAsync(Account, "owned", ["new-one", "new-two"], expected,
                _ => Task.CompletedTask, (_, id, _) =>
                {
                    newItems.Add(id);
                    return Task.CompletedTask;
                }, default);

            Assert.Equal(["item-1", "item-2"], newItems);
            if (recent) Assert.Equal(["items", "metadata", "insert", "insert"], wire.Calls);
            else Assert.Equal(["metadata", "items", "videos", "metadata", "insert", "insert"], wire.Calls);
            Assert.Equal(2, wire.ClientCount);
        }
        else
        {
            var itemId = await writer.AppendAsync(Account, "owned", ["new-one"], expected, default);
            Assert.Equal("item-1", itemId);
            Assert.Equal(["metadata", "items", "videos", "metadata", "insert"], wire.Calls);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(51)]
    public async Task AppendBatchAsync_RejectsAnAdditionAlreadyInsertedWithoutMetadataChange(int itemCount)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire([.. Enumerable.Repeat("a", itemCount - 1), "b"]);
        IYouTubeAppendBatchWriter writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        wire.ReplaceSlotWithoutMetadataChange(itemCount - 1, "new-two");
        var prepared = 0;
        var checkpoints = 0;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "new-two"], expected, _ =>
            {
                prepared++;
                return Task.CompletedTask;
            }, (_, _, _) =>
            {
                checkpoints++;
                return Task.CompletedTask;
            }, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(0, prepared);
        Assert.Equal(0, checkpoints);
        Assert.Empty(wire.Inserts);
    }

    [Theory]
    [InlineData("item-0", 1, 0)]
    [InlineData("item-1", 2, 1)]
    public async Task AppendBatchAsync_DoesNotCheckpointAnExistingOrRepeatedReturnedId(
        string returnedId, int insertCount, int checkpointCount)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new AppendWire { ReturnedId = returnedId };
        var writer = await CreateAppendWriterAsync(db, wire);
        var expected = new FakeClient("a").Snapshot() with
        {
            CapturedAccount = new(Account, "youtube", "channel", 1),
            CapturedTimestamp = Stopwatch.GetTimestamp()
        };
        var checkpoints = new List<string>();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.AppendBatchAsync(
            Account, "owned", ["new-one", "new-two", "new-three"], expected, _ => Task.CompletedTask, (_, id, _) =>
            {
                checkpoints.Add(id);
                return Task.CompletedTask;
            }, default));

        Assert.Equal("youtube_playlist_write_unknown", failure.Code);
        Assert.Equal(insertCount, wire.Calls.Count(call => call == "insert"));
        Assert.Equal(checkpointCount, checkpoints.Count);
    }

    [Fact]
    public async Task ApplyEditsAsync_UsesPositionsAfterEachMoveOrRemoval()
    {
        var client = new FakeClient("a", null, "a", "b", "c");
        IPlaylistSlotWriter writer = new YouTubePlaylistWriter(client);
        var checkpoints = new List<int>();
        var prepared = 0;

        await writer.ApplyEditsAsync(Account, "owned", client.Snapshot(), [new(0, 4), new(1, null), new(2, 0)], _ =>
        {
            Assert.Equal(1, client.ReadCount);
            Assert.Equal(0, client.WriteCount);
            prepared++;
            return Task.CompletedTask;
        }, (count, itemId, _) =>
        {
            Assert.Equal(1, prepared);
            Assert.Equal(checkpoints.Count + 1, count);
            Assert.Equal(count, client.WriteCount);
            Assert.Null(itemId);
            checkpoints.Add(count);
            return Task.CompletedTask;
        }, default);

        Assert.Equal(1, prepared);
        Assert.Equal(1, client.ReadCount);
        Assert.Equal([1, 2, 3], checkpoints);
        Assert.Equal(["item-4", "item-1", "item-3", "item-0"], client.ItemIds);
        Assert.Equal(["item-0", "item-4"], client.MovedItemIds);
        Assert.Equal(["item-2"], client.DeletedItemIds);
        Assert.Empty(client.InsertedVideoIds);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(2, null)]
    public async Task ApplyEditsAsync_RejectsInvalidLaterEditBeforeSendingFirstEdit(int position, int? destination)
    {
        var client = new FakeClient("a", null, "b");
        IPlaylistSlotWriter writer = new YouTubePlaylistWriter(client);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(
            Account, "owned", client.Snapshot(), [new(0, null), new(position, destination)],
            NeverPrepare, NeverCheckpoint, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(1, client.ReadCount);
        Assert.Equal(0, client.WriteCount);
    }

    [Fact]
    public async Task ApplyEditsAsync_RejectsSwappedSlotsOfTheSameVideo()
    {
        var client = new FakeClient("a", "a");
        IPlaylistSlotWriter writer = new YouTubePlaylistWriter(client);
        var expected = client.Snapshot();
        var tracks = expected.Tracks;
        expected = expected with
        {
            Tracks = [tracks[0] with { RemoteItemId = tracks[1].RemoteItemId },
                tracks[1] with { RemoteItemId = tracks[0].RemoteItemId }]
        };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(
            Account, "owned", expected, [new(0, null)], NeverPrepare, NeverCheckpoint, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(1, client.ReadCount);
        Assert.Equal(0, client.WriteCount);
    }

    private static Task NeverPrepare(CancellationToken ct)
        => throw new InvalidOperationException("Unexpected prepare callback.");

    private static Task NeverCheckpoint(int count, string? id, CancellationToken ct)
        => throw new InvalidOperationException("Unexpected checkpoint callback.");

    private static async Task<IYouTubeAppendBatchWriter> CreateAppendWriterAsync(ApplicationDbContext db, AppendWire wire)
        => await CreateWireWriterAsync(db, wire);

    private static async Task<YouTubePlaylistWriter> CreateWireWriterAsync(ApplicationDbContext db, HttpClientFactory wire)
        => new(await CreateWireServiceAsync(db, wire));

    private static async Task<YouTubeService> CreateWireServiceAsync(ApplicationDbContext db, HttpClientFactory wire)
    {
        var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
        db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
        {
            Id = Account.ConnectedServiceAccountId, UserId = Account.UserId, Service = "youtube",
            ExternalAccountId = Account.ExpectedExternalAccountId!, ConnectionState = "connected", TokenVersion = 1,
            EncryptedRefreshToken = encryption.Encrypt("refresh"),
            Scopes = "https://www.googleapis.com/auth/youtube.force-ssl"
        });
        await db.SaveChangesAsync();
        return new YouTubeService(new ConfigurationBuilder().Build(), db, encryption,
            NullLogger<YouTubeService>.Instance, (_, _) =>
                Task.FromResult(new Google.Apis.YouTube.v3.YouTubeService(new BaseClientService.Initializer
                {
                    ApplicationName = "Cantaro.Tests",
                    HttpClientFactory = wire
                })));
    }

    private sealed class AppendWire : HttpClientFactory
    {
        public string Revision { get; init; } = "etag";
        public string? ReturnedId { get; init; }
        public int ClientCount { get; private set; }
        public List<string> Calls { get; } = [];
        private int _insertCount;

        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args)
        {
            ClientCount++;
            return new Handler(this);
        }

        private sealed class Handler(AppendWire wire) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var (call, response) = request.RequestUri!.AbsolutePath switch
                {
                    "/youtube/v3/playlists" => ("metadata", $$$"""
                        {"items":[{"id":"owned","etag":"{{{wire.Revision}}}","snippet":{"title":"Owned","channelId":"channel"},"contentDetails":{"itemCount":1}}]}
                        """),
                    "/youtube/v3/playlistItems" when request.Method == HttpMethod.Get => ("items", """
                        {"items":[{"id":"item-0","snippet":{"position":0,"playlistId":"owned","resourceId":{"videoId":"a"}}}]}
                        """),
                    "/youtube/v3/videos" => ("videos", """{"items":[{"id":"a","status":{"privacyStatus":"public"}}]}"""),
                    "/youtube/v3/playlistItems" when request.Method == HttpMethod.Post => ("insert",
                        $$"""{"id":"{{wire.ReturnedId ?? $"item-{++wire._insertCount}"}}"}"""),
                    _ => throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}.")
                };
                wire.Calls.Add(call);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(response, Encoding.UTF8, "application/json")
                });
            }
        }
    }
}
