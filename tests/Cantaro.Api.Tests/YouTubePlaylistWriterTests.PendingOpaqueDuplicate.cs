using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task Coordinator_KeepsExactOpaquePendingDuplicateWhenEarlierCopyIsDeleted()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (_, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a", "b", "c", "b");
        var ct = CancellationToken.None;
        var observation = new TrackObservation
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, SourceType = "youtube",
            ExternalId = "b", MatchStatus = TrackMatchingStatuses.Pending
        };
        ObservationInput.SetPrivate(observation, "Track B", "Artist", null, null, new TrackObservationMetadata());
        db.TrackObservations.Add(observation);
        await db.SaveChangesAsync(ct);
        provider.ChangeReadItem = item => item.ExternalId == "b"
            ? item with { TrackId = null, ObservationId = observation.Id }
            : item;

        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync(ct);
        playlist.AllowDuplicateTracks = true;
        db.PlaylistEntries.Add(new PlaylistEntry
        {
            Id = Guid.NewGuid(), PlaylistId = playlistId, OwnerUserId = Account.UserId,
            Position = 3, TrackObservationId = observation.Id, SourceService = "youtube"
        });
        await db.SaveChangesAsync(ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        db.ChangeTracker.Clear();

        var link = await db.ServicePlaylistMappings.SingleAsync(ct);
        Assert.Equal("success", link.LastSyncStatus);
        Assert.Equal(0, client.WriteCount);
        var initialEntries = await db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync(ct);
        var initialReceipts = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        Assert.Equal(["item-0", "item-1", "item-2", "item-3"], initialReceipts.Select(item => item.RemoteItemId));
        var firstCopy = initialEntries[1];
        var survivingCopy = initialEntries[3];
        Assert.NotEqual(firstCopy.Id, survivingCopy.Id);
        foreach (var index in new[] { 1, 3 })
        {
            Assert.Null(initialEntries[index].TrackId);
            Assert.Equal(observation.Id, initialEntries[index].TrackObservationId);
            Assert.Null(initialReceipts[index].TrackId);
            Assert.Equal(observation.Id, initialReceipts[index].ObservationId);
            Assert.Equal(PlaylistDestinationBinding.From(link, initialEntries[index]), initialReceipts[index].DestinationBinding);
        }

        await client.DeletePlaylistItemAsync(Account, "item-1", ct);
        client.SetVideoIdAt(2, null);
        var writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);

        var remaining = await db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync(ct);
        var receipts = (await PlaylistReceiptStore.ReadAsync(db, link, default))!.Items;
        var survivingReceipt = Assert.Single(receipts, item => item.RemoteItemId == "item-3");
        Assert.Multiple(
            () => Assert.Equal("success", link.LastSyncStatus),
            () => Assert.Equal(["item-0", "item-2", "item-3"], client.ItemIds),
            () => Assert.Equal(["item-3"], client.ProtectedItemIds),
            () => Assert.Equal(writesBeforeSync, client.WriteCount),
            () => Assert.Empty(client.InsertedVideoIds),
            () => Assert.Equal(["item-0", "item-2", "item-3"], receipts.Select(item => item.RemoteItemId)),
            () => Assert.Equal(initialReceipts[3], survivingReceipt),
            () => Assert.Equal(new[]
            {
                (initialEntries[0].Id, 0), (initialEntries[2].Id, 1), (survivingCopy.Id, 2)
            }, remaining.Select(entry => (entry.Id, entry.Position))));
    }
}
