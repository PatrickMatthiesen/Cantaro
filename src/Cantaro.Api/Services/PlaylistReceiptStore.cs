using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

// Materialization may use a separate DbContext. Only share a receipt when
// the mapping it read still carries the very same version and scope.
internal sealed record PlaylistLoadedReceipt(Guid MappingId, string? Header, PlaylistSyncBaseline? Value);

// A fresh provider read and the last accepted membership share an ordinal,
// but only a successful merge advances the latter. Loading it is opt-in.
// The mapping contains just the shared scope and exceptional recovery state.
internal static class PlaylistReceiptStore
{
    internal static PlaylistSyncBaseline? Header(ServicePlaylistMapping link)
        => PlaylistSyncBaseline.Parse(link.BaselineJson);

    internal static async Task<PlaylistSyncBaseline?> ReadAsync(ApplicationDbContext db,
        ServicePlaylistMapping link, CancellationToken ct, PlaylistLoadedReceipt? known = null)
    {
        if (link.LoadedReceipt is { } cached && ReferenceEquals(cached.Header, link.BaselineJson)) return cached.Value;
        if (known is not null && known.MappingId == link.Id && known.Header == link.BaselineJson)
        {
            link.LoadedReceipt = known with { Header = link.BaselineJson };
            return known.Value;
        }
        var baseline = Header(link);
        if (baseline?.ReceiptIndex is { } index)
        {
            var rows = await db.PlaylistSourceOccurrences.IgnoreQueryFilters().AsNoTracking()
                .Where(slot => slot.MappingId == link.Id && slot.HasReceipt
                    && db.ServicePlaylistMappings.Any(mapping => mapping.Id == link.Id && mapping.BaselineJson == link.BaselineJson))
                .OrderBy(slot => slot.Position)
                .Select(slot => new
                {
                    slot.Position, slot.AcceptedTrackId, slot.AcceptedObservationId, slot.AcceptedExternalId,
                    slot.AcceptedService, slot.AcceptedRemoteItemId, slot.AcceptedEntryId, slot.AcceptedObservationTrackId
                }).ToListAsync(ct);
            if (rows.Count != index.Count || baseline.Items.Count != 0)
                throw PlaylistWritePreflight.RemoteChanged();
            var items = new List<PlaylistSyncItem>(rows.Count);
            foreach (var slot in rows)
            {
                if (slot.Position != items.Count) throw PlaylistWritePreflight.RemoteChanged();
                var binding = slot.AcceptedEntryId is { } entry
                    ? (index.Scope ?? throw PlaylistWritePreflight.RemoteChanged()) with
                        { EntryId = entry, ObservationTrackId = slot.AcceptedObservationTrackId } : null;
                items.Add(new(slot.AcceptedTrackId, slot.AcceptedObservationId, slot.AcceptedExternalId,
                    slot.AcceptedService, binding) { RemoteItemId = slot.AcceptedRemoteItemId });
            }
            baseline = baseline with { ReceiptIndex = null, Items = items };
        }
        link.LoadedReceipt = new(link.Id, link.BaselineJson, baseline);
        return baseline;
    }

    // Stage both parts in the caller's unit of work. Changing a live entry
    // must not erase the old binding needed to interpret a removal.
    internal static async Task StageAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlaylistSyncBaseline baseline, CancellationToken ct)
    {
        var scope = baseline.Items.Select(item => item.DestinationBinding).FirstOrDefault(binding => binding is not null);
        if (scope is not null)
        {
            if (baseline.Items.Any(item => item.DestinationBinding is { } binding && !binding.BelongsTo(link)))
                throw PlaylistWritePreflight.RemoteChanged();
            scope = scope with { EntryId = Guid.Empty, ObservationTrackId = null };
        }

        baseline = baseline with
        {
            ReceiptIndex = null,
            Items = baseline.Items.Select(DurableItem).ToList(),
            DeferredRemovals = baseline.DeferredRemovals?.Select(removal => removal with
                { Receipt = DurableItem(removal.Receipt) }).ToList()
        };
        var previous = Header(link)?.ReceiptIndex;
        var changed = previous is null || previous.Count != baseline.Items.Count || previous.Scope != scope;
        if (changed || link.LoadedReceipt is not { Value: { } loaded }
            || !ReferenceEquals(link.LoadedReceipt.Header, link.BaselineJson)
            || !loaded.Items.SequenceEqual(baseline.Items))
            changed |= await StageRowsAsync(db, link, baseline.Items, ct);
        var index = changed ? new PlaylistReceiptIndex(Guid.NewGuid(), baseline.Items.Count, scope) : previous!;
        var header = (baseline with { Items = [], ReceiptIndex = index }).Serialize();
        if (link.BaselineJson != header) link.BaselineJson = header;
        link.LoadedReceipt = new(link.Id, link.BaselineJson, baseline);
    }

    internal static async Task ClearAsync(ApplicationDbContext db, ServicePlaylistMapping link, CancellationToken ct)
    {
        await StageRowsAsync(db, link, [], ct);
        link.BaselineJson = null;
        link.LoadedReceipt = null;
    }

    private static async Task<bool> StageRowsAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        IReadOnlyList<PlaylistSyncItem> items, CancellationToken ct)
    {
        // Raw publication runs in an isolated context. Refresh unmodified rows
        // while keeping changes already staged in this unit of work.
        var tracked = db.ChangeTracker.Entries<PlaylistSourceOccurrence>()
            .Where(row => row.Entity.MappingId == link.Id).ToArray();
        foreach (var row in tracked.Where(row => row.State == EntityState.Unchanged))
            row.State = EntityState.Detached;
        var pending = tracked.Where(row => row.State != EntityState.Detached)
            .ToDictionary(row => row.Entity.Position, row => row.Entity);

        if (db.Database.IsNpgsql() && db.Database.CurrentTransaction is not null
            && db.Entry(link).State is EntityState.Unchanged or EntityState.Modified)
        {
            await PlaylistPostgresReceipts.FenceAsync(db, [link.Id], ct);
            if (pending.Count == 0) return await PlaylistPostgresReceipts.StageAsync(db, link.Id, items, ct);
        }

        var rows = await db.PlaylistSourceOccurrences.IgnoreQueryFilters().AsTracking()
            .Where(row => row.MappingId == link.Id && (row.Position < items.Count || row.HasReceipt || row.ReceiptOnly))
            .ToDictionaryAsync(row => row.Position, ct);
        foreach (var (position, slot) in pending)
            rows[position] = slot;

        var changed = false;
        foreach (var slot in rows.Values.Where(row => row.Position < 0 || row.Position >= items.Count))
        {
            if (db.Entry(slot).State == EntityState.Deleted) continue;
            changed |= slot.HasReceipt;
            if (slot.ReceiptOnly) db.PlaylistSourceOccurrences.Remove(slot);
            else if (slot.HasReceipt) Assign(slot, null);
        }
        for (var i = 0; i < items.Count; i++)
        {
            if (!rows.TryGetValue(i, out var slot))
            {
                slot = new PlaylistSourceOccurrence { MappingId = link.Id, Position = i, ReceiptOnly = true };
                db.PlaylistSourceOccurrences.Add(slot);
            }
            else if (db.Entry(slot).State == EntityState.Deleted)
            {
                // A second stage can restore a parked position removed by the first.
                db.Entry(slot).State = EntityState.Unchanged;
                changed = true;
            }
            if (Matches(slot, items[i])) continue;
            Assign(slot, items[i]);
            changed = true;
        }
        return changed;
    }

    private static PlaylistSyncItem DurableItem(PlaylistSyncItem item)
        => new(item.TrackId, item.ObservationId, item.ExternalId, item.Service, item.DestinationBinding)
            { RemoteItemId = item.RemoteItemId };

    private static bool Matches(PlaylistSourceOccurrence slot, PlaylistSyncItem item)
        => slot.HasReceipt && slot.AcceptedTrackId == item.TrackId && slot.AcceptedObservationId == item.ObservationId
            && slot.AcceptedExternalId == item.ExternalId && slot.AcceptedService == item.Service
            && slot.AcceptedRemoteItemId == item.RemoteItemId && slot.AcceptedEntryId == item.DestinationBinding?.EntryId
            && slot.AcceptedObservationTrackId == item.DestinationBinding?.ObservationTrackId;

    private static void Assign(PlaylistSourceOccurrence slot, PlaylistSyncItem? item)
    {
        slot.HasReceipt = item is not null;
        slot.AcceptedTrackId = item?.TrackId;
        slot.AcceptedObservationId = item?.ObservationId;
        slot.AcceptedExternalId = item?.ExternalId;
        slot.AcceptedService = item?.Service;
        slot.AcceptedRemoteItemId = item?.RemoteItemId;
        slot.AcceptedEntryId = item?.DestinationBinding?.EntryId;
        slot.AcceptedObservationTrackId = item?.DestinationBinding?.ObservationTrackId;
    }
}
