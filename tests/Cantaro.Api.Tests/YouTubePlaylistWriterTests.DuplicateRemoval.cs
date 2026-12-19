using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task ReconcileAsync_PreservesAnExactSurvivorDuringAReorder()
    {
        var client = new FakeClient("a", "b", "b", null, "c");
        var writer = new YouTubePlaylistWriter(client);

        await writer.ReconcileKeepingOccurrencesAsync(Account, "owned", ["c", "a", "b"], client.Snapshot(),
            new Dictionary<string, string> { ["item-1"] = "b" }, CancellationToken.None);

        Assert.Equal(["item-2"], client.DeletedItemIds);
        Assert.Equal(["item-4"], client.MovedItemIds);
        Assert.Equal(["item-4", "item-0", "item-1", "item-3"], client.ItemIds);
        Assert.Empty(client.InsertedVideoIds);
        Assert.Equal(1, client.ReadCount);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("item-0")]
    [InlineData("item-1")]
    public async Task ReconcileAsync_RejectsMissingWrongVideoOrUnavailableSurvivorBeforeWriting(string retainedId)
    {
        var client = new FakeClient("a", "b", "b", "b");
        client.SetUnavailableAt(1);
        var writer = new YouTubePlaylistWriter(client);

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => writer.ReconcileKeepingOccurrencesAsync(
            Account, "owned", ["a", "b"], client.Snapshot(),
            new Dictionary<string, string> { [retainedId] = "b" }, CancellationToken.None));

        Assert.Equal("remote_changed", failure.Code);
        Assert.Equal(0, client.WriteCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Coordinator_DeletesTheExactReadableDuplicateRemovedLocally(bool removeFirst, bool restoreFirst)
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator) = await SeedOpaqueMembershipAsync(db, "a");
        var ct = CancellationToken.None;
        var playlistId = await coordinator.ImportAsync(Account, "youtube", "owned", ct);
        var playlist = await db.Playlists.SingleAsync(ct);
        playlist.AllowDuplicateTracks = true;
        var copies = Enumerable.Range(1, 2).Select(position => new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, PlaylistId = playlistId,
            TrackId = tracks["b"], Position = position
        }).ToArray();
        db.PlaylistEntries.AddRange(copies);
        await db.SaveChangesAsync(ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        Assert.Equal(["b", "b"], client.InsertedVideoIds);
        Assert.Equal(["item-0", "item-1", "item-2"], client.ItemIds);

        provider.ReadBindingDb = db;
        provider.UseExportReadGuard = true;
        if (restoreFirst)
        {
            client.SetVideoIdAt(1, null);
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
            await AssertReceiptsAsync();
            client.SetVideoIdAt(1, "b");
            await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        }
        await AssertReceiptsAsync();

        var removedIndex = removeFirst ? 0 : 1;
        var survivingIndex = 1 - removedIndex;
        var survivorId = $"item-{survivingIndex + 1}";
        var deletedId = $"item-{removedIndex + 1}";
        var entries = await ReadOpaqueEntryIdsAsync(db);
        Assert.True(await new MusicLibraryQueryService(db)
            .RemoveEntryFromPlaylistAsync(copies[removedIndex].Id, playlistId, Account.UserId, ct));

        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);
        await coordinator.RunAsync(Account.UserId, playlistId, "youtube", ct);

        var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
        Assert.Multiple(
            () => Assert.Equal([deletedId], client.DeletedItemIds),
            () => Assert.Equal(["item-0", survivorId], client.ItemIds),
            () => Assert.True(link.LastSyncStatus == "success", link.LastError ?? link.LastSyncStatus),
            () => Assert.Null(link.PendingWriteJson),
            () => Assert.Equal(3, client.WriteCount));
        Assert.Equal([entries[0], copies[survivingIndex].Id], await ReadOpaqueEntryIdsAsync(db));
        var survivor = Assert.Single(PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items, item => item.ExternalId == "b");
        Assert.Equal(survivorId, survivor.RemoteItemId);
        Assert.Equal(PlaylistDestinationBinding.From(link, copies[survivingIndex]), survivor.DestinationBinding);

        async Task AssertReceiptsAsync()
        {
            var link = await db.ServicePlaylistMappings.AsNoTracking().SingleAsync(ct);
            Assert.True(link.LastSyncStatus == "success", link.LastError ?? link.LastSyncStatus);
            var receipts = PlaylistSyncBaseline.Parse(link.BaselineJson)!.Items.Where(item => item.ExternalId == "b").ToArray();
            Assert.Equal(["item-1", "item-2"], receipts.Select(item => item.RemoteItemId));
            Assert.Equal(copies.Select(entry => PlaylistDestinationBinding.From(link, entry)),
                receipts.Select(item => item.DestinationBinding));
        }
    }
}
