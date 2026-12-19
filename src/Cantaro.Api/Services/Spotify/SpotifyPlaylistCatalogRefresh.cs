using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services.Spotify;

internal sealed class SpotifyPlaylistCatalogRefresh(ProviderCatalogAcquisition catalog)
{
    internal const int MaxLookups = 8;
    private const string Service = SpotifyService.ServiceName;
    private readonly Dictionary<Guid, LookupBudget> _budgets = [];

    public async Task RefreshAsync(ApplicationDbContext db, PlaylistReadAccount account,
        SpotifySyncReadSnapshot snapshot, CancellationToken ct)
    {
        // Catalog writes use their own connection. Never issue them under a caller's transaction.
        if (db.Database.IsRelational()
            && (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null))
            return;

        var records = await ReadAcknowledgedCatalogAsync(db, account, snapshot, catalog.GetUtcNow(), ct);
        foreach (var group in records.GroupBy(record => (record.MappingId, record.LeaseId)))
        {
            var (mappingId, leaseId) = group.Key;
            if (!_budgets.TryGetValue(mappingId, out var budget) || budget.LeaseId != leaseId)
                _budgets[mappingId] = budget = new LookupBudget(leaseId);
            foreach (var record in group)
            {
                if (budget.Remaining == 0) break;
                budget.Remaining--;
                var refreshed = await catalog.EnsureSpotifyAsync(record.Item, ct);
                if (refreshed is not null && HasRecordingEvidence(refreshed, record.TrackId)
                    && refreshed.Revision == record.Item.Revision) continue;

                // A failed check may leave stale evidence or may record a withdrawal.
                // The ingestion read checks the stored state before it binds anything.
                budget.Remaining = 0;
                break;
            }
        }
    }

    internal static bool HasRecordingEvidence(ProviderCatalogItem item, Guid trackId)
        => item.TrackId == trackId && item.AssociationState == RecordingAssociationState.Verified
            && item.AssociationFactsRevision == item.Revision;

    internal static bool IsExpiredPublicItem(ProviderCatalogItem item, DateTimeOffset now)
        => item.SourceType == Service && item.VisibilityState == CatalogVisibility.Public
            && item.VerificationMethod == CatalogVerificationMethods.SpotifyApplication
            && item.VerifiedAt is { } verified && verified <= now
            && item.RevalidateAfter is { } expires && expires >= verified && expires <= now;

    private static async Task<List<AcknowledgedCatalogItem>> ReadAcknowledgedCatalogAsync(ApplicationDbContext db,
        PlaylistReadAccount account, SpotifySyncReadSnapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        var readable = snapshot.Items.Select(item => item.Track?.Id).OfType<string>()
            .ToLookup(id => id, StringComparer.Ordinal);
        if (readable.Count == 0) return [];

        var userId = account.Context.UserId;
        var accountId = account.Context.ConnectedServiceAccountId;
        var links = await db.ServicePlaylistMappings.AsNoTracking().Where(link =>
                link.UserId == userId && link.Playlist!.UserId == userId && link.Service == Service
                && link.ServicePlaylistId == snapshot.Id && link.ConnectedServiceAccountId == accountId
                && link.ExternalAccountId == account.ExternalAccountId && link.State == "active"
                && link.PendingWriteJson == null
                && link.ConnectedServiceAccount!.UserId == userId && link.ConnectedServiceAccount.Service == Service
                && link.ConnectedServiceAccount.ExternalAccountId == account.ExternalAccountId
                && link.ConnectedServiceAccount.ConnectionState == "connected"
                && link.ConnectedServiceAccount.TokenVersion == account.TokenVersion && link.BaselineJson != null)
            .Select(link => new { Mapping = link, link.Playlist!.SyncLeaseId }).ToListAsync(ct);

        var result = new List<AcknowledgedCatalogItem>();
        foreach (var row in links)
        {
            var link = row.Mapping;
            var receipts = (PlaylistSyncBaseline.Parse(link.BaselineJson)?.Items ?? [])
                .Where(item => item.ExternalId is not null).ToLookup(item => item.ExternalId!, StringComparer.Ordinal);
            var groups = PlaylistDestinationReadBindings.FindUnambiguousSpotifyReceiptGroups(receipts,
                id => readable[id].Count()).ToArray();
            var observations = new Dictionary<Guid, TrackObservation>();
            foreach (var ids in groups.Select(group => group.First().ObservationId!.Value).Distinct().Chunk(256))
            {
                var rows = await db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
                    .Where(item => ids.Contains(item.Id) && item.OwnerUserId == userId).ToListAsync(ct);
                foreach (var source in rows)
                    if (source.ProviderCatalogItem is { } item && IsExpiredPublicItem(item, now))
                        observations.Add(source.Id, source);
            }
            var expiredGroups = groups.Where(group => observations.ContainsKey(group.First().ObservationId!.Value)).ToArray();
            var entries = new Dictionary<Guid, PlaylistEntry>();
            foreach (var ids in expiredGroups.SelectMany(group => group).Select(item => item.DestinationBinding!.EntryId).Chunk(256))
            {
                var rows = await db.PlaylistEntries.AsNoTracking().Include(entry => entry.Track)
                    .Include(entry => entry.TrackObservation)
                    .Where(entry => ids.Contains(entry.Id) && entry.PlaylistId == link.PlaylistId).ToListAsync(ct);
                foreach (var entry in rows) entries.Add(entry.Id, entry);
            }
            foreach (var group in expiredGroups)
            {
                var source = observations[group.First().ObservationId!.Value];
                var item = source.ProviderCatalogItem!;
                if (group.Any(receipt => !entries.TryGetValue(receipt.DestinationBinding!.EntryId, out var entry)
                        || PlaylistDestinationReadBindings.TryDeferSpotify(link, receipt, entry, source, item, now) is null))
                    continue;
                result.Add(new(link.Id, row.SyncLeaseId, source.TrackId!.Value, item));
            }
        }
        return result;
    }

    private sealed record AcknowledgedCatalogItem(Guid MappingId, Guid? LeaseId, Guid TrackId, ProviderCatalogItem Item);

    private sealed class LookupBudget(Guid? leaseId)
    {
        public Guid? LeaseId { get; } = leaseId;
        public int Remaining { get; set; } = MaxLookups;
    }
}
