using Cantaro.Api.Models;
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

    [Theory]
    [InlineData(101, 2, null)]
    [InlineData(108, 108, null)]
    [InlineData(109, 108, "hold")]
    [InlineData(109, 108, "no match")]
    [InlineData(101, 2, "revision")]
    [InlineData(101, 2, "rematched")]
    public async Task Sync_RealSpotifyResolvesAdditionsBeforeReorderingSurvivors(int survivorCount, int reversedCount,
        string? change)
    {
        const string addedId = "newMatch";
        const string title = "New match from YouTube";
        await using var scenario = await Scenario.CreateAsync(survivorCount);
        var scope = scenario.Scope;
        var db = scope.Db;
        var handler = scenario.Handler;
        var held = change is "hold" or "no match";
        var original = handler.Ids.ToArray();
        await PrepareBatchAsync(scenario, original);
        var coordinator = new PlaylistSyncCoordinator(db, [scenario.Provider], [scenario.Writer], TimeProvider.System,
            NullLogger<PlaylistSyncCoordinator>.Instance);
        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);
        Assert.Empty(handler.PlaylistWrites);

        db.ChangeTracker.Clear();
        if (held)
        {
            var candidate = new Track { Id = Guid.NewGuid() };
            db.Add(candidate);
            var heldId = original[^1];
            var catalog = await db.ProviderCatalogItems.SingleAsync(item => item.ExternalId == heldId);
            CatalogFixture.Associate(catalog, candidate.Id);
        }
        var removing = change is "revision" or "rematched";
        if (removing)
        {
            await db.PlaylistEntries.Where(entry => entry.Position == survivorCount - 1).ExecuteDeleteAsync();
            handler.BeforeSearchReturns = async ct =>
            {
                if (change == "rematched")
                {
                    // Matching can advance the coordinator's own tracked revision.
                    (await db.Playlists.SingleAsync(ct)).SyncRevision++;
                    await db.SaveChangesAsync(ct);
                }
                else await db.Playlists.ExecuteUpdateAsync(setters =>
                    setters.SetProperty(playlist => playlist.SyncRevision, playlist => playlist.SyncRevision + 1), ct);
            };
        }
        await db.PlaylistEntries.Where(entry => entry.Position < reversedCount)
            .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Position, entry => entry.Position + survivorCount));
        await db.PlaylistEntries.Where(entry => entry.Position >= survivorCount)
            .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Position,
                entry => survivorCount + reversedCount - 1 - entry.Position));
        var local = scope.AddEntry(title, "newYouTubeSong");
        local.Position = removing ? survivorCount - 1 : survivorCount;
        var source = db.TrackObservations.Local.Single(observation => observation.Id == local.TrackObservationId);
        source.Artist = "Public artist";
        source.DurationSeconds = 180;
        (await db.Playlists.SingleAsync()).SyncRevision++;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        if (change != "no match") handler.SearchResult = (addedId, title);
        handler.RejectAppendAfterReplacement = true;

        await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);

        var appended = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        if (removing)
        {
            Assert.Single(handler.SearchQueries);
            Assert.Empty(handler.PlaylistWrites);
            Assert.Equal(original, handler.RemoteIds);
            Assert.Equal(change == "rematched" ? "pending" : "error", appended.LastSyncStatus);
            Assert.Equal(addedId, PlaylistMatchingProgress.Read(appended.MatchingProgressJson)[local.Id].ExternalId);
            Assert.NotNull(appended.NextAttemptAt);
            Assert.Null(appended.PendingWriteJson);
            return;
        }
        if (change == "no match")
        {
            var searches = handler.SearchQueries.Count;
            Assert.True(searches > 0);
            Assert.Equal("pending", appended.LastSyncStatus);
            Assert.Equal(original.Order(), handler.RemoteIds.Order());
            Assert.Equal(100, handler.ReorderLengths.Sum());
            db.ChangeTracker.Clear();
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);
            Assert.Equal(searches, handler.SearchQueries.Count);
            Assert.Equal(original.Take(reversedCount).Reverse().Concat(original.Skip(reversedCount)), handler.RemoteIds);
            var unmatched = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
            Assert.Equal(("partial", 1), (unmatched.LastSyncStatus, unmatched.UnresolvedCount));
            return;
        }
        Assert.True(handler.RemoteIds.SequenceEqual(original.Append(addedId)),
            $"Expected {survivorCount + 1} items in the original order plus the addition. "
            + $"Spotify has {handler.RemoteIds.Count} items after {string.Join(", ", handler.PlaylistWrites)}. "
            + $"Sync status: {appended.LastSyncStatus}. {appended.LastError}");
        Assert.Equal(HttpMethod.Post, Assert.Single(handler.PlaylistWrites));
        Assert.Single(handler.SearchQueries);
        Assert.Equal("pending", appended.LastSyncStatus);
        Assert.Null(appended.PendingWriteJson);
        var receipt = await PlaylistReceiptStore.ReadAsync(db, appended, default);
        Assert.Equal(local.Id, Assert.Single(receipt!.Items, item => item.ExternalId == addedId).DestinationBinding?.EntryId);

        for (var attempt = 0; attempt < (reversedCount > 100 ? 2 : 1); attempt++)
        {
            db.ChangeTracker.Clear();
            await coordinator.RunAsync(scope.UserId, scope.Playlist.Id, "spotify", default);
        }

        Assert.Equal(original.Take(reversedCount).Reverse().Concat(original.Skip(reversedCount)).Append(addedId),
            handler.RemoteIds);
        Assert.Equal(handler.PlaylistWrites.Count - 1, handler.ReorderLengths.Count);
        Assert.Single(handler.SearchQueries);
        var settled = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync();
        Assert.Equal(held ? "partial" : "success", settled.LastSyncStatus);
        if (held) Assert.Equal(PlaylistSyncIssue.RecordingConflict, settled.LastSyncIssueCode);
        Assert.Null(settled.PendingWriteJson);
    }
}
