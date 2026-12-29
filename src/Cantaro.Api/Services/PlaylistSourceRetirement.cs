using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal static class PlaylistSourceRetirement
{
    internal static async Task<int> SaveAsync(ApplicationDbContext db, IQueryable<ServicePlaylistMapping> mappings,
        CancellationToken ct, Func<Task<int>>? save = null)
    {
        save ??= () => db.SaveChangesAsync(ct);
        var mappingIds = mappings.Select(mapping => mapping.Id);
        var snapshots = db.PlaylistSourceSnapshots.Where(snapshot => mappingIds.Contains(snapshot.MappingId));
        var observations = db.PlaylistSourceOccurrences.Where(slot => mappingIds.Contains(slot.MappingId));
        if (!db.Database.IsRelational())
        {
            // The test provider only cascades to loaded entities.
            var decisions = await db.PlaylistRecordingDecisions.AsTracking()
                .Where(decision => mappingIds.Contains(decision.MappingId)).ToListAsync(ct);
            db.PlaylistRecordingDecisions.RemoveRange(decisions);
            ClearRaw(db, await observations.AsTracking().ToListAsync(ct));
            db.PlaylistSourceSnapshots.RemoveRange(await snapshots.AsTracking().ToListAsync(ct));
            return await save();
        }

        return await new PlaylistSyncCoordinator.PlaylistTransactionStrategy(db).ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // Account replacement saves credentials before retiring the snapshot. Take the
            // mapping fence first to preserve the same lock order as membership publication.
            if (db.Database.IsNpgsql())
                await PlaylistPostgresReceipts.FenceAsync(db, await mappingIds.ToArrayAsync(ct), ct);
            var changed = await save();
            if (changed > 0)
            {
                await ClearRawAsync(observations, ct);
                await snapshots.ExecuteDeleteAsync(ct);
            }
            await transaction.CommitAsync(ct);
            return changed;
        });
    }

    internal static async Task ClearRawAsync(IQueryable<PlaylistSourceOccurrence> observations, CancellationToken ct)
    {
        await observations.Where(slot => !slot.HasReceipt).ExecuteDeleteAsync(ct);
        await observations.Where(slot => slot.HasReceipt).ExecuteUpdateAsync(setters => setters
            .SetProperty(slot => slot.ReceiptOnly, true)
            .SetProperty(slot => slot.ExternalId, (string?)null)
            .SetProperty(slot => slot.RemoteItemId, (string?)null)
            .SetProperty(slot => slot.IsAvailable, false)
            .SetProperty(slot => slot.EntryId, (Guid?)null)
            .SetProperty(slot => slot.IssueCode, (string?)null)
            .SetProperty(slot => slot.CandidateTrackId, (Guid?)null), ct);
    }

    internal static void ClearRaw(ApplicationDbContext db, IEnumerable<PlaylistSourceOccurrence> observations)
    {
        foreach (var slot in observations)
        {
            if (!slot.HasReceipt)
            {
                db.PlaylistSourceOccurrences.Remove(slot);
                continue;
            }

            slot.ReceiptOnly = true;
            slot.ExternalId = null;
            slot.RemoteItemId = null;
            slot.IsAvailable = false;
            slot.EntryId = null;
            slot.IssueCode = null;
            slot.CandidateTrackId = null;
        }
    }
}
