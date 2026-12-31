using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class SpotifyPlaylistMetadataRecoveryTests
{
    [Fact]
    public async Task SpotifySync_InsertsAVerifiedGapWithoutSchedulingReorder()
    {
        await using var scenario = await Scenario.CreateAsync(3);
        var scope = scenario.Scope;
        var handler = scenario.Handler;
        await PrepareBatchAsync(scenario, [handler.Ids[0], handler.Ids[2]]);
        handler.AfterPlaylistMutation = async ct =>
        {
            var link = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            var intent = PlaylistSyncBaseline.Parse(link.PendingWriteJson);
            Assert.Equal(1, intent?.TrackWrite?.Append?.InsertAt);
            // The fixture appends each POST. Mirror Spotify's positioned insert.
            var added = handler.RemoteIds[^1];
            handler.RemoteIds.RemoveAt(handler.RemoteIds.Count - 1);
            handler.RemoteIds.Insert(1, added);
        };
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scenario.Provider], [scenario.Writer],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Equal(HttpMethod.Post, Assert.Single(handler.PlaylistWrites));
        Assert.Equal(handler.Ids, handler.RemoteIds);
        var result = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.True(result.LastSyncStatus == "success", result.LastError);
        Assert.Null(result.PendingWriteJson);
        Assert.Null(result.NextAttemptAt);
    }

    [Fact]
    public async Task SpotifySync_RefreshesUnresolvedCountWhenAWriteIsRateLimited()
    {
        await using var scenario = await Scenario.CreateAsync(4);
        var scope = scenario.Scope;
        var handler = scenario.Handler;
        scope.Link.UnresolvedCount = 173;
        await PrepareBatchAsync(scenario, [handler.Ids[0], handler.Ids[2], handler.Ids[1]]);
        handler.BeforeWriteMetadataReturns = _ => throw new PlatformApiException("test_rate_limit",
            "The playlist write was rate limited.", 429, TimeSpan.FromMinutes(40));
        var coordinator = new PlaylistSyncCoordinator(scope.Db, [scenario.Provider], [scenario.Writer],
            TimeProvider.System, NullLogger<PlaylistSyncCoordinator>.Instance);

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        Assert.Empty(handler.PlaylistWrites);
        var result = await scope.Db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal("rate_limited", result.LastSyncStatus);
        Assert.Equal(0, result.UnresolvedCount);
        Assert.NotNull(result.NextAttemptAt);
    }
}
