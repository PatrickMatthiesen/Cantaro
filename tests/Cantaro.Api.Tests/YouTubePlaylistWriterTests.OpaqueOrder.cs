using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed partial class YouTubePlaylistWriterTests
{
    [Fact]
    public async Task ResolveOrderAsync_UsesReadableDuplicateAndKeepsOpaqueAndLocalOnlySlots()
    {
        await using var db = CreateOpaqueMembershipDb();
        var (tracks, client, provider, coordinator, link) = await SeedVerifiedOpaqueDuplicatesAsync(db);
        provider.ReadBindingDb = db;
        var ct = CancellationToken.None;
        var entries = await db.PlaylistEntries.OrderBy(entry => entry.Position).ToListAsync(ct);
        var localOnly = new PlaylistEntry
        {
            Id = Guid.NewGuid(), OwnerUserId = Account.UserId, PlaylistId = link.PlaylistId,
            TrackId = tracks["d"], Position = 2
        };
        entries[2].Position = 4;
        db.PlaylistEntries.Add(localOnly);
        await db.SaveChangesAsync(ct);

        // The readable order started as A, C, B2. Cantaro has A, B2, C and YouTube has C, A, B2.
        client.SetVideoIdAt(1, null);
        await client.MovePlaylistItemAsync(Account, "owned", new("item-2", "c", 2), 0, ct);
        await client.MovePlaylistItemAsync(Account, "owned", new("item-0", "a", 1), 2, ct);
        var writesBeforeSync = client.WriteCount;
        await coordinator.RunAsync(Account.UserId, link.PlaylistId, "youtube", ct);
        Assert.Equal("order_conflict", link.LastSyncStatus);

        await coordinator.ResolveOrderAsync(Account.UserId, link.PlaylistId, link.Id, "platform", ct);

        var labels = new Dictionary<Guid, string>
        {
            [entries[0].Id] = "A", [entries[1].Id] = "B1", [entries[2].Id] = "C",
            [entries[3].Id] = "B2", [localOnly.Id] = "D"
        };
        Assert.Equal(new[] { "C", "B1", "D", "A", "B2" },
            (await ReadOpaqueEntryIdsAsync(db)).Select(id => labels.GetValueOrDefault(id, "new row")));
        Assert.Equal("pending", link.LastSyncStatus);
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson)!;
        Assert.False(baseline.OrderConflict);
        Assert.Equal(entries[1].Id, Assert.Single(baseline.Items, item => item.RemoteItemId == "item-1").DestinationBinding?.EntryId);
        Assert.Equal(entries[3].Id, Assert.Single(baseline.Items, item => item.RemoteItemId == "item-3").DestinationBinding?.EntryId);
        Assert.Equal(writesBeforeSync, client.WriteCount);
    }
}
