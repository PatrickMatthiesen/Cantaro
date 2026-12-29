using System.Text.Json;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistWriterTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 100)]
    public async Task InsertAsync_PostsOnePositionedBatchAfterPreparingTheSend(int position, int amount)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["first", "last"]);
        var expected = CurrentSnapshot(scope.Handler);
        var additions = Enumerable.Range(0, amount).Select(index => $"addition{index}").ToArray();
        var preparations = 0;

        var revision = await InsertWriter(scope).InsertAsync(PinnedAccount(scope), "playlist1", additions, position,
            expected, default, _ =>
            {
                preparations++;
                Assert.Equal(["/v1/me", "/v1/playlists/playlist1"], scope.Handler.Requests.Select(request => request.Path));
                return Task.CompletedTask;
            });

        Assert.Equal(1, preparations);
        Assert.Equal($"append{2 + amount}", revision);
        var original = expected.Tracks.Select(item => item.ExternalId);
        Assert.Equal(original.Take(position).Concat(additions).Concat(original.Skip(position)), scope.Handler.TrackIds);
        AssertAdditionPost(scope, additions, position);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public async Task InsertAsync_RejectsPositionsOutsideTheExistingPlaylist(int position)
    {
        await using var scope = await TestScope.CreateAsync();
        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => InsertWriter(scope).InsertAsync(
            PinnedAccount(scope), "playlist1", ["new"], position, Expected("old"), default,
            _ => throw new InvalidOperationException("Invalid inserts cannot prepare a write.")));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Empty(scope.Handler.Requests);
    }

    [Theory]
    [InlineData("opaque")]
    [InlineData("unavailable")]
    [InlineData("held")]
    [InlineData("deferred")]
    [InlineData("repeated")]
    [InlineData("already-present")]
    [InlineData("foreign-capture")]
    public async Task InsertAsync_RejectsUnprovenSlotsBeforeProviderCalls(string change)
    {
        await using var scope = await TestScope.CreateAsync();
        var account = PinnedAccount(scope);
        scope.Handler.TrackIds.AddRange(["first", change == "repeated" ? "first" : "last"]);
        var expected = CurrentSnapshot(scope.Handler);
        if (change is "opaque" or "unavailable" or "held" or "deferred")
            expected = WithProtectedSlot(expected, account, change);
        if (change == "foreign-capture")
            expected = expected with { CapturedAccount = new(account, "spotify", "other-account", 0) };
        var addition = change == "already-present" ? "first" : "new";

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => InsertWriter(scope).InsertAsync(
            account, "playlist1", [addition], 0, expected, default,
            _ => throw new InvalidOperationException("Unproven slots cannot prepare a write.")));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Empty(scope.Handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InsertAsync_DoesNotReplayAnAmbiguousPost(bool unauthorized)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["first", "last"]);
        scope.Handler.LoseAppendResponse = !unauthorized;
        scope.Handler.RejectFirstAppendAfterApplying = unauthorized;
        var expected = CurrentSnapshot(scope.Handler);
        var preparations = 0;

        if (unauthorized)
        {
            var failure = await Assert.ThrowsAsync<PlatformApiException>(InsertAsync);
            Assert.Equal(401, failure.StatusCode);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(InsertAsync);
        }
        var stale = await Assert.ThrowsAsync<PlatformApiException>(InsertAsync);

        Assert.Equal("remote_changed", stale.Code);
        Assert.Equal(1, preparations);
        Assert.Equal(["first", "new", "last"], scope.Handler.TrackIds);
        var write = Assert.Single(scope.Handler.Requests, request => request.Path.EndsWith("/items", StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Post, write.Method);

        Task<string> InsertAsync() => InsertWriter(scope).InsertAsync(PinnedAccount(scope), "playlist1", ["new"], 1,
            expected, default, _ =>
            {
                preparations++;
                return Task.CompletedTask;
            });
    }

    [Fact]
    public async Task InsertAsync_RejectsThePreviousRevisionAsAConfirmation()
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.Add("old");
        scope.Handler.Revision = "unchanged";
        scope.Handler.IgnoreFirstAppend = true;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => InsertWriter(scope).InsertAsync(
            PinnedAccount(scope), "playlist1", ["new"], 0, CurrentSnapshot(scope.Handler), default,
            _ => Task.CompletedTask));

        Assert.Equal("spotify_playlist_write_unknown", failure.Code);
        AssertAdditionPost(scope, ["new"], 0);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("held")]
    [InlineData("deferred")]
    public async Task ReconcileAsync_PreservesProtectedSlotsWithReadableIds(string protection)
    {
        await using var scope = await TestScope.CreateAsync();
        var account = PinnedAccount(scope);
        scope.Handler.TrackIds.AddRange(["first", "last"]);
        var expected = WithProtectedSlot(CurrentSnapshot(scope.Handler), account, protection);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => scope.Writer.ReconcileAsync(
            account, "playlist1", ["new", "last"], expected, default));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(["first", "last"], scope.Handler.TrackIds);
        Assert.All(scope.Handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconcileBatchesAsync_CheckpointsOnePostForAnEmptyPlaylistOrContiguousInsertion(bool empty)
    {
        await using var scope = await TestScope.CreateAsync();
        if (!empty) scope.Handler.TrackIds.AddRange(["first", "last"]);
        var writer = (ISpotifyPlaylistBatchWriter)scope.Writer;
        string[] additions = ["newA", "newB"];
        string[] desired = empty ? additions : ["first", .. additions, "last"];
        var checkpoints = new List<(int Offset, string Revision)>();
        var account = PinnedAccount(scope);
        for (var pass = 0; pass < 2; pass++)
            await writer.ReconcileBatchesAsync(account, "playlist1", desired, CurrentSnapshot(scope.Handler), null,
                (count, revision) =>
                {
                    checkpoints.Add((count, revision));
                    return Task.CompletedTask;
                }, default);

        Assert.Equal(desired, scope.Handler.TrackIds);
        Assert.Equal([(desired.Length, $"append{desired.Length}")], checkpoints);
        AssertAdditionPost(scope, additions, empty ? null : 1);
    }

    private static IPlaylistInsertWriter InsertWriter(TestScope scope) => scope.Writer;

    private static PlaylistRemoteSnapshot WithProtectedSlot(
        PlaylistRemoteSnapshot snapshot, PlatformAccountContext account, string protection)
    {
        var tracks = snapshot.Tracks.ToArray();
        var track = tracks[0];
        var readScope = new PlaylistReadScope(account.UserId, account.ConnectedServiceAccountId,
            account.ExpectedExternalAccountId!, "spotify", snapshot.Id, null);
        var receipt = PlaylistSyncItem.From(track, "spotify");
        tracks[0] = protection switch
        {
            "opaque" => track with { ExternalId = "!unavailable:0", IsAvailable = false },
            "unavailable" => track with { IsAvailable = false },
            "held" => track with { ReadScope = readScope with { Held = new(receipt, "test", null) } },
            "deferred" => track with
            {
                ReadScope = readScope with { DeferredSpotify = new(receipt, null, Guid.NewGuid(), 0, 0, Now, Now) }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(protection))
        };
        return snapshot with { Tracks = tracks, UnavailableItemCount = tracks.Count(item => !item.IsAvailable) };
    }

    private static void AssertAdditionPost(TestScope scope, IReadOnlyList<string> additions, int? position)
    {
        var write = Assert.Single(scope.Handler.Requests, request => request.Method != HttpMethod.Get);
        Assert.Equal(HttpMethod.Post, write.Method);
        Assert.Equal("/v1/playlists/playlist1/items", write.Path);
        using var payload = JsonDocument.Parse(write.Body!);
        Assert.Equal(additions.Select(id => $"spotify:track:{id}"),
            payload.RootElement.GetProperty("uris").EnumerateArray().Select(uri => uri.GetString()));
        Assert.Equal(position.HasValue, payload.RootElement.TryGetProperty("position", out var index));
        if (position.HasValue) Assert.Equal(position.Value, index.GetInt32());
    }
}
