using System.Net;
using System.Text.Json;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistWriterTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ApplyEditsAsync_BatchesEquivalentMovesAndCheckpointsTheLogicalPrefix(bool right, bool repeated)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "b", "c", "d", "e", "f", "g", "h"]);
        IPlaylistSlotWriter writer = scope.Writer;
        PlaylistSlotEdit[] moves = (right, repeated) switch
        {
            (true, false) => [new(3, 7), new(2, 6), new(1, 5)],
            (true, true) => [new(1, 7), new(1, 7), new(1, 7)],
            (false, false) => [new(4, 1), new(5, 2), new(6, 3)],
            _ => [new(6, 1), new(6, 1), new(6, 1)]
        };
        var checkpoints = new List<(int, string?)>();

        await writer.ApplyEditsAsync(PinnedAccount(scope), "playlist1", CurrentSnapshot(scope.Handler),
            [.. moves, new(0, null)], _ => Task.CompletedTask, (count, revision, _) =>
            {
                checkpoints.Add((count, revision));
                return Task.CompletedTask;
            }, default);

        string[] expected = right ? ["e", "f", "g", "h", "b", "c", "d"] : ["e", "f", "g", "b", "c", "d", "h"];
        Assert.Equal(expected, scope.Handler.TrackIds);
        Assert.Equal([(3, "slot1"), (4, "slot2")], checkpoints);
        Assert.Collection(scope.Handler.Requests.Where(request => request.Method != HttpMethod.Get),
            request => AssertMove(request, right ? 1 : 4, right ? 8 : 1, "revision1", length: 3),
            request => AssertRemoval(request, ["spotify:track:a"], "slot1"));
    }

    [Fact]
    public async Task ApplyEditsAsync_RangePreservesOpaqueAndDuplicateSlotsOutsideTheSource()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "!local", "a", "d", "e"]);
        IPlaylistSlotWriter writer = scope.Writer;

        await writer.ApplyEditsAsync(PinnedAccount(scope), "playlist1", CurrentSnapshot(scope.Handler),
            [new(4, 1), new(4, 1)], _ => Task.CompletedTask, (count, _, _) =>
            {
                Assert.Equal(2, count);
                return Task.CompletedTask;
            }, default);

        Assert.Equal(["a", "d", "e", "!local", "a"], scope.Handler.TrackIds);
        AssertMove(Assert.Single(scope.Handler.Requests, request => request.Method != HttpMethod.Get),
            3, 1, "revision1", length: 2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplyEditsAsync_LeavesDuplicateOrOverlappingMovesAsSingles(bool duplicate)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(duplicate ? ["a", "b", "dupe", "c", "dupe"] : ["a", "b", "c", "d", "e"]);
        IPlaylistSlotWriter writer = scope.Writer;
        var position = duplicate ? 3 : 1;

        await writer.ApplyEditsAsync(PinnedAccount(scope), "playlist1", CurrentSnapshot(scope.Handler),
            [new(position, 0), new(position, 0)], _ => Task.CompletedTask, (_, _, _) => Task.CompletedTask, default);

        Assert.Collection(scope.Handler.Requests.Where(request => request.Method != HttpMethod.Get),
            request => AssertMove(request, position, 0, "revision1"),
            request => AssertMove(request, position, 0, "slot1"));
    }

    [Theory]
    [InlineData("held")]
    [InlineData("deferred")]
    public async Task ApplyEditsAsync_RejectsProtectedSourcesBeforeSendingAnyRequest(string protection)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "b", "c", "d", "e"]);
        IPlaylistSlotWriter writer = scope.Writer;
        var account = PinnedAccount(scope);
        var expected = WithProtectedSlot(CurrentSnapshot(scope.Handler), account, protection);

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(account, "playlist1", expected,
            [new(4, 1), new(4, 1), new(0, 2)], _ => throw new InvalidOperationException(),
            (_, _, _) => throw new InvalidOperationException(), default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scope.Handler.Requests);
    }

    [Fact]
    public async Task ApplyEditsAsync_UsesSuccessorSnapshotsAndPreservesTheOpaqueSlot()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "!local", "a", "c", "d", "e"]);
        IPlaylistSlotWriter writer = scope.Writer;
        var beforeSendCount = 0;
        var checkpoints = new List<(int, string?)>();

        await writer.ApplyEditsAsync(PinnedAccount(scope), "playlist1", CurrentSnapshot(scope.Handler),
            [new(0, 5), new(2, null), new(2, null), new(3, 1)], _ =>
            {
                Assert.Equal(0, scope.Handler.SlotMutationCount);
                beforeSendCount++;
                return Task.CompletedTask;
            }, (count, revision, _) =>
            {
                Assert.Equal(checkpoints.Count + 1, scope.Handler.SlotMutationCount);
                checkpoints.Add((count, revision));
                return Task.CompletedTask;
            }, default);

        Assert.Equal(1, beforeSendCount);
        Assert.Equal([(1, "slot1"), (3, "slot2"), (4, "slot3")], checkpoints);
        Assert.Equal(["!local", "a", "a", "e"], scope.Handler.TrackIds);
        Assert.Collection(scope.Handler.Requests.Where(request => request.Method != HttpMethod.Get),
            request => AssertMove(request, 0, 6, "revision1"),
            request => AssertRemoval(request, ["spotify:track:c", "spotify:track:d"], "slot1"),
            request => AssertMove(request, 3, 1, "slot2"));
    }

    [Fact]
    public async Task ApplyEditsAsync_SplitsRemovalBatchesAtTheSpotifyLimit()
    {
        await using var scope = await TestScope.CreateAsync();
        var ids = Enumerable.Range(0, 101).Select(index => $"track{index}").ToArray();
        scope.Handler.TrackIds.AddRange(ids);
        scope.Handler.TrackIds.Add("!local");
        IPlaylistSlotWriter writer = scope.Writer;
        var checkpoints = new List<int>();

        await writer.ApplyEditsAsync(PinnedAccount(scope), "playlist1", CurrentSnapshot(scope.Handler),
            Enumerable.Repeat(new PlaylistSlotEdit(0, null), ids.Length).ToArray(), _ => Task.CompletedTask,
            (count, _, _) => { checkpoints.Add(count); return Task.CompletedTask; }, default);

        Assert.Equal([100, 101], checkpoints);
        Assert.Equal(["!local"], scope.Handler.TrackIds);
        Assert.Collection(scope.Handler.Requests.Where(request => request.Method != HttpMethod.Get),
            request => AssertRemoval(request, ids.Take(100).Select(id => $"spotify:track:{id}"), "revision1"),
            request => AssertRemoval(request, ["spotify:track:track100"], "slot1"));
    }

    [Theory]
    [InlineData(0, null)] // Opaque removal
    [InlineData(0, 2)] // Opaque move
    [InlineData(1, null)] // Duplicate URI, including a known unavailable occurrence
    [InlineData(3, null)] // Known unavailable removal
    [InlineData(3, 2)] // Known unavailable move
    [InlineData(-1, null)]
    [InlineData(6, null)]
    [InlineData(4, 6)]
    [InlineData(4, 4)]
    public async Task ApplyEditsAsync_RejectsAnInvalidLaterEditBeforeSendingAnyRequest(int position, int? moveTo)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "!local", "dupe", "dupe", "privateTrack", "c"]);
        var expected = CurrentSnapshot(scope.Handler);
        expected = expected with
        {
            Tracks = [..expected.Tracks.Take(3), expected.Tracks[3] with { IsAvailable = false },
                expected.Tracks[4] with { IsAvailable = false }, expected.Tracks[5]],
            UnavailableItemCount = 3
        };
        IPlaylistSlotWriter writer = scope.Writer;

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(
            PinnedAccount(scope), "playlist1", expected, [new(0, 5), new(position, moveTo)],
            _ => throw new InvalidOperationException("Invalid edit prepared a request."),
            (_, _, _) => throw new InvalidOperationException("Invalid edit reached a checkpoint."), default));

        Assert.Equal("remote_changed", error.Code);
        Assert.Empty(scope.Handler.Requests);
    }

    [Theory]
    [InlineData("network")]
    [InlineData("malformed")]
    [InlineData("unchanged")]
    [InlineData("unauthorized")]
    public async Task ApplyEditsAsync_StopsAfterAnAmbiguousMutationResponse(string failure)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "b", "c", "d"]);
        IPlaylistSlotWriter writer = scope.Writer;
        var beforeSendCount = 0;
        var checkpoints = new List<int>();

        var error = await Record.ExceptionAsync(() => writer.ApplyEditsAsync(PinnedAccount(scope), "playlist1",
            CurrentSnapshot(scope.Handler), [new(0, 3), new(1, null), new(2, 0)], _ =>
            {
                beforeSendCount++;
                return Task.CompletedTask;
            }, (count, _, _) =>
            {
                checkpoints.Add(count);
                scope.Handler.OverrideSlotMutationResponse = () => failure switch
                {
                    "network" => throw new HttpRequestException("Lost the removal response."),
                    "malformed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") },
                    "unchanged" => Json(HttpStatusCode.OK, new { snapshot_id = "slot1" }),
                    _ => Json(HttpStatusCode.Unauthorized, new { error = new { status = 401 } })
                };
                return Task.CompletedTask;
            }, default));

        if (failure == "network")
            Assert.IsType<HttpRequestException>(error);
        else
            Assert.Equal(failure == "unauthorized" ? "spotify_unauthorized" : "spotify_playlist_write_unknown",
                Assert.IsType<PlatformApiException>(error).Code);
        Assert.Equal(1, beforeSendCount);
        Assert.Equal([1], checkpoints);
        Assert.Equal(["b", "d", "a"], scope.Handler.TrackIds);
        Assert.Equal(2, scope.Handler.Requests.Count(request => request.Method != HttpMethod.Get
            && request.Path == "/v1/playlists/playlist1/items"));
    }

    [Fact]
    public async Task ApplyEditsAsync_StopsWhenThePinnedAccountChangesBetweenRequests()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "b", "c"]);
        IPlaylistSlotWriter writer = scope.Writer;

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(PinnedAccount(scope),
            "playlist1", CurrentSnapshot(scope.Handler), [new(0, 2), new(0, null)], _ => Task.CompletedTask,
            (_, _, _) => scope.ChangeExternalAccountIdAsync("different-account"), default));

        Assert.Equal("spotify_account_changed", error.Code);
        Assert.Equal(["b", "c", "a"], scope.Handler.TrackIds);
        Assert.Equal(1, scope.Handler.SlotMutationCount);
    }

    [Fact]
    public async Task ApplyEditsAsync_RejectsAStaleSnapshotBeforePreparingARequest()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["a", "b", "c"]);
        var expected = CurrentSnapshot(scope.Handler);
        scope.Handler.Revision = "changed";
        IPlaylistSlotWriter writer = scope.Writer;

        var error = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ApplyEditsAsync(PinnedAccount(scope),
            "playlist1", expected, [new(1, 2), new(0, 1)],
            _ => throw new InvalidOperationException("Stale edit prepared a request."),
            (_, _, _) => throw new InvalidOperationException("Stale edit reached a checkpoint."), default));

        Assert.Equal("remote_changed", error.Code);
        Assert.All(scope.Handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    private static void AssertMove(RecordedRequest request, int from, int insertBefore, string snapshot, int length = 1)
    {
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("/v1/playlists/playlist1/items", request.Path);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(snapshot, body.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(from, body.RootElement.GetProperty("range_start").GetInt32());
        Assert.Equal(length, body.RootElement.GetProperty("range_length").GetInt32());
        Assert.Equal(insertBefore, body.RootElement.GetProperty("insert_before").GetInt32());
    }

    private static void AssertRemoval(RecordedRequest request, IEnumerable<string> uris, string snapshot)
    {
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("/v1/playlists/playlist1/items", request.Path);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(snapshot, body.RootElement.GetProperty("snapshot_id").GetString());
        Assert.Equal(uris, body.RootElement.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("uri").GetString()));
    }
}
