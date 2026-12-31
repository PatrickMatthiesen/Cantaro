using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cantaro.Api.Services;
using Google.Apis.Http;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task ApplyEditsAsync_OnlyRechecksAffectedOccurrencesAndVideosAfterRecentCapture()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(Enumerable.Range(0, 101).Select(index => $"video-{index}").ToArray());
        IPlaylistSlotWriter writer = await CreateWireWriterAsync(db, wire);
        var checkpoints = new List<int>();

        await writer.ApplyEditsAsync(Account, "owned", wire.Capture(), [new(0, 100), new(1, null), new(0, 4)], _ =>
        {
            Assert.Equal(["targets", "videos", "metadata"], wire.Calls);
            return Task.CompletedTask;
        }, (count, _, _) =>
        {
            checkpoints.Add(count);
            return Task.CompletedTask;
        }, default);

        Assert.Equal(["targets", "videos", "metadata", "move", "delete", "move"], wire.Calls);
        Assert.Equal(["item-0", "item-1", "item-2"], wire.Targets);
        Assert.Equal(["video-0", "video-1", "video-2"], wire.Videos);
        Assert.Equal([("item-0", 100), ("item-1", 4)], wire.Moves);
        Assert.Equal("item-2", wire.Deleted);
        Assert.Equal([1, 2, 3], checkpoints);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("unknown-time")]
    [InlineData("unknown-account")]
    public async Task ApplyEditsAsync_FallsBackToExactSlotAndAvailabilityReads(string capture)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b"]);
        IPlaylistSlotWriter writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture() with
        {
            CapturedAccount = capture == "unknown-account" ? null : new(Account, "youtube", "channel", 1),
            CapturedTimestamp = capture == "unknown-time" ? null
                : Stopwatch.GetTimestamp() - (capture == "stale" ? Stopwatch.Frequency * 60 : 0)
        };

        await writer.ApplyEditsAsync(Account, "owned", expected, [new(0, null)],
            _ => Task.CompletedTask, (_, _, _) => Task.CompletedTask, default);

        Assert.Equal(["metadata", "items", "videos", "metadata", "delete"], wire.Calls);
        Assert.Equal(["a", "b"], wire.Videos);
        Assert.Equal("item-0", wire.Deleted);
    }

    [Theory]
    [InlineData("missing", "remote_changed")]
    [InlineData("duplicate", "remote_changed")]
    [InlineData("position", "remote_changed")]
    [InlineData("other-playlist", "remote_changed")]
    [InlineData("different-video", "remote_changed")]
    [InlineData("item-private", "remote_changed")]
    [InlineData("video-private", "remote_changed")]
    [InlineData("revision", "remote_changed")]
    [InlineData("name", "remote_changed")]
    [InlineData("count", "remote_changed")]
    [InlineData("owner", "destination_unavailable")]
    public async Task ApplyEditsAsync_RejectsDriftBeforePreparingAnyMutation(string drift, string code)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "a"]);
        IPlaylistSlotWriter writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        wire.Drift = drift;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(
            Account, "owned", expected, [new(0, null), new(1, 0)], NeverPrepare, NeverCheckpoint, default));

        Assert.Equal(code, failure.Code);
        Assert.Equal(["item-0", "item-2"], wire.Targets);
        Assert.All(wire.Calls, call => Assert.Contains(call, new[] { "targets", "videos", "metadata" }));
    }

    [Fact]
    public async Task ApplyEditsAsync_RejectsARecentCaptureFromAnOlderCredentialVersion()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b"]);
        IPlaylistSlotWriter writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture() with { CapturedAccount = new(Account, "youtube", "channel", 0) };

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(
            Account, "owned", expected, [new(0, null)], NeverPrepare, NeverCheckpoint, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Empty(wire.Calls);
    }

    [Fact]
    public async Task ApplyEditsAsync_StopsBeforeCheckpointWhenYouTubeReturnsAnUnexpectedMoveReceipt()
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b", "c"]) { Drift = "move-reply" };
        IPlaylistSlotWriter writer = await CreateWireWriterAsync(db, wire);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(
            Account, "owned", wire.Capture(), [new(0, 2), new(0, null)],
            _ => Task.CompletedTask, NeverCheckpoint, default));

        Assert.Equal("youtube_playlist_write_unknown", failure.Code);
        Assert.Equal(["targets", "videos", "metadata", "move"], wire.Calls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("owner")]
    [InlineData("name")]
    [InlineData("count")]
    [InlineData("missing-revision")]
    public async Task ConfirmEditsAsync_UsesCurrentMetadataAndProjectedSlots(string? drift)
    {
        await using var db = CreateOpaqueMembershipDb();
        var wire = new EditWire(["a", "b"]);
        var writer = await CreateWireWriterAsync(db, wire);
        var expected = wire.Capture();
        await ((IPlaylistSlotWriter)writer).ApplyEditsAsync(Account, "owned", expected, [new(0, null)],
            _ => Task.CompletedTask, (_, _, _) => Task.CompletedTask, default);
        wire.Calls.Clear();
        wire.Drift = drift;
        PlaylistRemoteTrack[] projected = [expected.Tracks[1] with { Position = 0 }];

        var confirmed = await writer.ConfirmEditsAsync(Account, "owned", expected, projected, default);

        Assert.Equal(["metadata"], wire.Calls);
        if (drift is null)
        {
            Assert.NotNull(confirmed);
            Assert.Equal("etag-1", confirmed.Revision);
            Assert.Equal("Owned", confirmed.Name);
            Assert.Equal("https://example.test/cover.jpg", confirmed.ArtworkUrl);
            Assert.Equal(expected.CapturedAccount, confirmed.CapturedAccount);
            Assert.True(confirmed.CapturedTimestamp > expected.CapturedTimestamp);
            Assert.Equal(projected, confirmed.Tracks);

            await ((IYouTubeAppendBatchWriter)writer).AppendBatchAsync(Account, "owned", ["c"], confirmed,
                _ => Task.CompletedTask, (_, _, _) => Task.CompletedTask, default);
            Assert.Equal(["metadata", "items", "metadata", "insert"], wire.Calls);
            Assert.Equal([("c", null)], wire.Inserts);
        }
        else Assert.Null(confirmed);
    }

    private sealed class EditWire(IReadOnlyList<string> videos) : HttpClientFactory
    {
        private readonly List<Slot> _slots = videos.Select((video, index) => new Slot($"item-{index}", video)).ToList();
        private int _revision;
        public string? Drift { get; set; }
        public string? UnavailableVideo { get; init; }
        public Func<string, string?>? InsertReplyId { get; init; }
        public List<string> Calls { get; } = [];
        public List<string> Targets { get; } = [];
        public List<string> Videos { get; } = [];
        public List<(string, int)> Moves { get; } = [];
        public List<(string Video, int? Position)> Inserts { get; } = [];
        public string? Deleted { get; private set; }

        public PlaylistRemoteSnapshot Capture()
            => new("owned", "Owned", _slots.Select((slot, position) => new PlaylistRemoteTrack(
                slot.VideoId, null, null, slot.VideoId, position, slot.VideoId != UnavailableVideo, RemoteItemId: slot.Id)).ToArray(),
                $"etag-{_revision}", UnavailableItemCount: _slots.Count(slot => slot.VideoId == UnavailableVideo))
            {
                CapturedAccount = new(Account, "youtube", "channel", 1),
                CapturedTimestamp = Stopwatch.GetTimestamp()
            };

        public void ReplaceItemId(int position, string id) => _slots[position] = _slots[position] with { Id = id };

        public void ReplaceSlotWithoutMetadataChange(int position, string videoId)
            => _slots[position] = new Slot($"replacement-{position}", videoId);

        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new Handler(this);

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var query = QueryHelpers.ParseQuery(uri.Query);
            var ids = query.TryGetValue("id", out var requestedIds)
                ? requestedIds.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries)
                : [];
            switch (request.Method.Method, uri.Segments[^1])
            {
                case ("GET", "playlists"):
                    Calls.Add("metadata");
                    Assert.Equal("owned", Assert.Single(ids));
                    return Json(new { items = new[] { new
                    {
                        id = "owned",
                        etag = Drift == "revision" ? "changed-etag" : Drift == "missing-revision" ? null : $"etag-{_revision}",
                        snippet = new { title = Drift == "name" ? "Renamed" : "Owned", channelId = Drift == "owner" ? "another-channel" : "channel",
                            thumbnails = new { medium = new { url = "https://example.test/cover.jpg" } } },
                        contentDetails = new { itemCount = _slots.Count + (Drift == "count" ? 1 : 0) }
                    } } });
                case ("GET", "playlistItems") when ids.Length != 0:
                    Calls.Add("targets");
                    Assert.False(query.ContainsKey("playlistId"));
                    Targets.AddRange(ids);
                    var targeted = ids.Select(id => _slots.SingleOrDefault(slot => slot.Id == id)).OfType<Slot>().ToList();
                    if (Drift == "missing") targeted.RemoveAt(0);
                    if (Drift == "duplicate") targeted[1] = targeted[0];
                    return Json(new { items = targeted.Select(slot => Item(slot, _slots.IndexOf(slot))) });
                case ("GET", "playlistItems"):
                    Calls.Add("items");
                    Assert.Equal("owned", query["playlistId"].ToString());
                    var pageStart = query.TryGetValue("pageToken", out var token) ? int.Parse(token.ToString()) : 0;
                    var next = pageStart + 50;
                    return Json(new { items = _slots.Skip(pageStart).Take(50).Select((slot, index) => Item(slot, pageStart + index)),
                        nextPageToken = next < _slots.Count ? next.ToString() : null });
                case ("GET", "videos"):
                    Calls.Add("videos");
                    Assert.False(query.ContainsKey("maxResults"));
                    Videos.AddRange(ids);
                    return Json(new { items = ids.Select(id => new { id, status = new
                    {
                        privacyStatus = Drift == "video-private" || id == UnavailableVideo ? "private" : "public"
                    } }) });
                case ("PUT", "playlistItems"):
                    Calls.Add("move");
                    using (var body = await ReadBodyAsync(request, ct))
                    {
                        var slot = _slots.Single(slot => slot.Id == body.RootElement.GetProperty("id").GetString());
                        var snippet = body.RootElement.GetProperty("snippet");
                        Assert.Equal("owned", snippet.GetProperty("playlistId").GetString());
                        Assert.Equal(slot.VideoId, snippet.GetProperty("resourceId").GetProperty("videoId").GetString());
                        var destination = snippet.GetProperty("position").GetInt32();
                        Moves.Add((slot.Id, destination));
                        _slots.Remove(slot);
                        _slots.Insert(destination, slot);
                        _revision++;
                        return Json(Item(Drift == "move-reply" ? slot with { Id = "another-item" } : slot, destination));
                    }
                case ("DELETE", "playlistItems"):
                    Calls.Add("delete");
                    Deleted = Assert.Single(query["id"]);
                    _slots.Remove(_slots.Single(slot => slot.Id == Deleted));
                    _revision++;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ("POST", "playlistItems"):
                    Calls.Add("insert");
                    using (var body = await ReadBodyAsync(request, ct))
                    {
                        var snippet = body.RootElement.GetProperty("snippet");
                        Assert.Equal("owned", snippet.GetProperty("playlistId").GetString());
                        var video = snippet.GetProperty("resourceId").GetProperty("videoId").GetString()!;
                        int? position = snippet.TryGetProperty("position", out var requestedPosition)
                            ? requestedPosition.GetInt32() : null;
                        var slot = new Slot($"inserted-{Inserts.Count}", video);
                        Inserts.Add((video, position));
                        _slots.Insert(position ?? _slots.Count, slot);
                        _revision++;
                        return Json(new { id = InsertReplyId is null ? slot.Id : InsertReplyId(slot.Id) });
                    }
                default:
                    throw new InvalidOperationException($"Unexpected request {request.Method} {uri}.");
            }
        }

        private object Item(Slot slot, int position) => new
        {
            id = slot.Id,
            snippet = new
            {
                playlistId = Drift == "other-playlist" ? "foreign" : "owned",
                position = position + (Drift == "position" ? 1 : 0),
                title = slot.VideoId,
                resourceId = new { videoId = Drift == "different-video" ? "changed-video" : slot.VideoId }
            },
            status = new { privacyStatus = Drift == "item-private" ? "private" : "public" }
        };

        private static HttpResponseMessage Json(object payload)
            => new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };

        private static async Task<JsonDocument> ReadBodyAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await using var content = await request.Content!.ReadAsStreamAsync(ct);
            await using var uncompressed = request.Content.Headers.ContentEncoding.Contains("gzip")
                ? new GZipStream(content, CompressionMode.Decompress) : null;
            return await JsonDocument.ParseAsync(uncompressed ?? content, cancellationToken: ct);
        }

        private sealed record Slot(string Id, string VideoId);

        private sealed class Handler(EditWire wire) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => wire.SendAsync(request, ct);
        }
    }
}
