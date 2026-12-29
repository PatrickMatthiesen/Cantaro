using System.Text.Json;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistWriterTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    public async Task AppendAsync_SendsOnePostAndReturnsTheNewRevision(int amount)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.AddRange(["old", "!local", "old", "privateTrack"]);
        var current = CurrentSnapshot(scope.Handler);
        var expected = current with
        {
            Tracks = [..current.Tracks.Take(3), current.Tracks[3] with { IsAvailable = false }],
            UnavailableItemCount = 2
        };
        var additions = Enumerable.Range(0, amount).Select(index => $"addition{index}").ToArray();

        var revision = await AppendWriter(scope).AppendAsync(PinnedAccount(scope), "playlist1", additions, expected, default);

        Assert.Equal($"append{4 + amount}", revision);
        Assert.Equal(new[] { "old", "!local", "old", "privateTrack" }.Concat(additions), scope.Handler.TrackIds);
        var write = Assert.Single(scope.Handler.Requests, request => request.Method != HttpMethod.Get);
        Assert.Equal(HttpMethod.Post, write.Method);
        Assert.Equal("/v1/playlists/playlist1/items", write.Path);
        Assert.Equal(additions, write.TrackIds);
        using var payload = JsonDocument.Parse(write.Body!);
        Assert.False(payload.RootElement.TryGetProperty("position", out _));
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("title")]
    [InlineData("account")]
    [InlineData("unavailable")]
    [InlineData("available-placeholder")]
    [InlineData("wrong-placeholder")]
    [InlineData("wrong-position")]
    [InlineData("unavailable-count")]
    [InlineData("existing")]
    [InlineData("incomplete")]
    [InlineData("wrong-playlist")]
    public async Task AppendAsync_RejectsUnprovenOrAlreadyPresentAdditions(string change)
    {
        await using var scope = await TestScope.CreateAsync();
        var expected = Expected("old");
        var addition = "new";
        switch (change)
        {
            case "revision":
                scope.Handler.Revision = "edited";
                break;
            case "title":
                scope.Handler.PlaylistName = "Edited";
                break;
            case "account":
                await scope.ChangeExternalAccountIdAsync("different-account");
                break;
            case "unavailable":
                expected = expected with
                {
                    Tracks = [expected.Tracks[0] with { IsAvailable = false }],
                    UnavailableItemCount = 1
                };
                addition = "old";
                break;
            case "available-placeholder":
                expected = expected with { Tracks = [expected.Tracks[0] with { ExternalId = "!unavailable:0" }] };
                break;
            case "wrong-placeholder":
                expected = expected with
                {
                    Tracks = [expected.Tracks[0] with { ExternalId = "!unavailable:1", IsAvailable = false }],
                    UnavailableItemCount = 1
                };
                break;
            case "wrong-position":
                expected = expected with { Tracks = [expected.Tracks[0] with { Position = 1 }] };
                break;
            case "unavailable-count":
                expected = expected with
                {
                    Tracks = [expected.Tracks[0] with { ExternalId = "!unavailable:0", IsAvailable = false }]
                };
                break;
            case "existing":
                addition = "old";
                break;
            case "incomplete":
                expected = expected with { IsComplete = false };
                break;
            case "wrong-playlist":
                expected = expected with { Id = "foreign" };
                break;
        }

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            AppendWriter(scope).AppendAsync(PinnedAccount(scope), "playlist1", [addition], expected, default));

        if (change != "account") Assert.Equal("remote_changed", failure.Code);
        Assert.All(scope.Handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task AppendAsync_RejectsInvalidBatchBeforeProviderCalls()
    {
        await using var scope = await TestScope.CreateAsync();
        var writer = AppendWriter(scope);
        var account = PinnedAccount(scope);
        var expected = Expected("old");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.AppendAsync(account, "playlist1", [], expected, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => writer.AppendAsync(account, "playlist1",
            Enumerable.Range(0, 101).Select(index => $"track{index}").ToArray(), expected, default));
        await Assert.ThrowsAsync<ArgumentException>(() => writer.AppendAsync(account, "playlist1", ["new", "new"], expected, default));
        var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(account, "playlist1", ["spotify:track:new"], expected, default));

        Assert.Equal("spotify_invalid_id", failure.Code);
        Assert.Empty(scope.Handler.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppendAsync_DoesNotResendAfterTheFirstPostMayHaveSucceeded(bool unauthorized)
    {
        await using var scope = await TestScope.CreateAsync();
        scope.Handler.TrackIds.Add("old");
        scope.Handler.LoseAppendResponse = !unauthorized;
        scope.Handler.RejectFirstAppendAfterApplying = unauthorized;
        var writer = AppendWriter(scope);
        var account = PinnedAccount(scope);
        var expected = Expected("old");

        if (unauthorized)
        {
            var failure = await Assert.ThrowsAsync<PlatformApiException>(() =>
                writer.AppendAsync(account, "playlist1", ["new"], expected, default));
            Assert.Equal(401, failure.StatusCode);
        }
        else
        {
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                writer.AppendAsync(account, "playlist1", ["new"], expected, default));
        }
        var stale = await Assert.ThrowsAsync<PlatformApiException>(() =>
            writer.AppendAsync(account, "playlist1", ["new"], expected, default));

        Assert.Equal("remote_changed", stale.Code);
        Assert.Equal(["old", "new"], scope.Handler.TrackIds);
        var mutation = Assert.Single(scope.Handler.Requests, request => request.Path.EndsWith("/items", StringComparison.Ordinal));
        Assert.Equal(HttpMethod.Post, mutation.Method);
    }

    private static IPlaylistAppendWriter AppendWriter(TestScope scope) => scope.Writer;

    private static PlatformAccountContext PinnedAccount(TestScope scope)
        => scope.Account with { ExpectedExternalAccountId = "spotify-user" };
}
