using System.Security.Cryptography;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Cantaro.Api.Services;

public sealed record PlaylistOrderDifference(Guid CantaroEntryId, int CantaroPosition,
    Guid PlatformEntryId, int PlatformPosition);

public sealed record PlaylistOrderComparison(string PreviewToken, IReadOnlyList<PlaylistOrderDifference> Differences)
{
    // Status can be polled repeatedly while another link is running. Actions
    // always use LoadAsync to re-read the two orders inside their own scope.
    internal static async Task<PlaylistOrderComparison?> ForStatusAsync(ApplicationDbContext db,
        ServicePlaylistMapping link, PlaylistSourceSnapshot snapshot, long revision, IMemoryCache? cache,
        CancellationToken ct)
    {
        if (!snapshot.IsClassified) return null;
        if (cache is null) return await LoadAsync(db, link, snapshot.Generation, ct);
        var key = (typeof(PlaylistOrderComparison), link.UserId, link.PlaylistId, link.Id, link.ConnectedServiceAccountId,
            link.ExternalAccountId, link.Service, link.ServicePlaylistId, link.SyncMode, snapshot.Generation,
            snapshot.TokenVersion, revision);
        if (cache.TryGetValue(key, out PlaylistOrderComparison? cached)) return cached;
        var comparison = await LoadAsync(db, link, snapshot.Generation, ct);
        if (comparison is not null) cache.Set(key, comparison, TimeSpan.FromSeconds(30));
        return comparison;
    }

    // Both callers supply a generation from a scoped, complete read. Include
    // every slot in the check for edits, even when it cannot be shown.
    internal static async Task<PlaylistOrderComparison?> LoadAsync(ApplicationDbContext db,
        ServicePlaylistMapping link, Guid generation, CancellationToken ct)
    {
        var owned = await db.PlaylistEntries.Where(entry => entry.PlaylistId == link.PlaylistId
                && entry.OwnerUserId == link.UserId && entry.Playlist!.UserId == link.UserId)
            .OrderBy(entry => entry.Position).Select(entry => new { entry.Id, entry.Position }).ToArrayAsync(ct);
        // Keep the header even when the owner emptied the playlist. Fetch
        // its slots in the same statement so they cannot cross generations.
        var source = await (from snapshot in db.PlaylistSourceSnapshots
            join playlist in db.Playlists on snapshot.PlaylistId equals playlist.Id
            where snapshot.MappingId == link.Id && snapshot.Generation == generation && snapshot.IsClassified
                && snapshot.UserId == link.UserId && playlist.UserId == link.UserId && playlist.Id == link.PlaylistId
            select new
            {
                playlist.SyncRevision, snapshot.ProviderRevision, snapshot.OccurrenceCount,
                Slots = db.PlaylistSourceOccurrences.Where(slot => slot.MappingId == snapshot.MappingId)
                    .OrderBy(slot => slot.Position)
                    .Select(slot => new { slot.Position, slot.ExternalId, slot.RemoteItemId, slot.IsAvailable, slot.EntryId })
                    .ToArray()
            }).AsSingleQuery().SingleOrDefaultAsync(ct);
        if (source is null || source.Slots.Length != source.OccurrenceCount
            || source.Slots.Where((row, index) => row.Position != index).Any()) return null;

        // Compare ranks among shared songs. A local-only song or an
        // unavailable video shifts positions without changing their order.
        var localIds = owned.Select(entry => entry.Id).ToHashSet();
        var shared = source.Slots.Where(row => row.EntryId is { } id && localIds.Contains(id))
            .GroupBy(row => row.EntryId).Where(group => group.Count() == 1)
            .Select(group => group.Single()).Where(row => row.IsAvailable).ToArray();
        var sharedIds = shared.Select(row => row.EntryId!.Value).ToHashSet();
        var local = owned.Where(entry => sharedIds.Contains(entry.Id));
        var differences = local.Zip(shared).Where(pair => pair.First.Id != pair.Second.EntryId)
            .Select(pair => new PlaylistOrderDifference(pair.First.Id, pair.First.Position,
                pair.Second.EntryId!.Value, pair.Second.Position)).ToArray();
        // Rechecking the same order creates a new generation. Only an
        // actual change to a list, its assignments or its scope invalidates it.
        var fingerprint = JsonSerializer.SerializeToUtf8Bytes(new
        {
            link.Id, link.UserId, link.PlaylistId, link.ConnectedServiceAccountId, link.ExternalAccountId,
            link.Service, link.ServicePlaylistId, link.SyncMode, owned, source
        });
        return new(Convert.ToHexString(SHA256.HashData(fingerprint)), differences);
    }

    internal static PlatformApiException Changed() => new("order_preview_changed",
        "The playlist changed. Review the latest song order before choosing again.", 409);
}
