using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal static partial class PlaylistDestinationReadBindings
{
    private static Dictionary<int, DeferredSpotifyOccurrence> ReadSpotifyDeferrals(ServicePlaylistMapping link,
        BindingRead read, PlaylistBindingEvidence evidence, PlaylistBindingEntries entries,
        ILookup<string, PlaylistSyncItem> spotifyReceipts, PlaylistSyncItem[] deferredReads, bool isolatedAppend)
    {
        var incoming = read.Incoming;
        var deferredByPosition = new Dictionary<int, DeferredSpotifyOccurrence>();
        if (link.State == "active" && (link.PendingWriteJson is null || isolatedAppend)
            && (read.IsRetained || deferredReads.Length > 0))
        {
            var slots = Enumerable.Range(0, incoming.Count).Where(position => incoming[position].ExternalId is not null)
                .ToLookup(position => incoming[position].ExternalId!, StringComparer.Ordinal);
            foreach (var group in FindUnambiguousSpotifyReceiptGroups(spotifyReceipts, id => slots[id].Count()))
            {
                if (!evidence.SpotifyCatalog.TryGetValue(group.Key, out var catalog) || evidence.HasAssignment(group.Key)) continue;
                var first = group.First();
                if (!entries.ById.TryGetValue(first.DestinationBinding!.EntryId, out var firstEntry)
                    || !evidence.Observations.TryGetValue(first.ObservationId!.Value, out var observation)
                    || TryDeferSpotify(link, first, firstEntry, observation, catalog, evidence.Now) is not { } firstDeferral)
                    continue;

                // Every receipt in the group shares the validated observation and recording.
                // Only the entry binding needs to be checked again for each copy.
                var deferred = new List<DeferredSpotifyOccurrence> { firstDeferral };
                foreach (var receipt in group.Skip(1))
                {
                    if (!entries.ById.TryGetValue(receipt.DestinationBinding!.EntryId, out var entry)
                        || !HasValidSpotifyReceipt(link, receipt, entry))
                        break;
                    deferred.Add(firstDeferral with { Receipt = receipt, EntryObservationId = entry.TrackObservationId });
                }
                var positions = slots[group.Key];
                if (deferred.Count != positions.Count()
                    || (read.Raw is not null && positions.Any(position => !read.Raw[position].IsAvailable))
                    || (!read.IsRetained && positions.All(position => incoming[position].ReadScope?.DeferredSpotify is null)))
                    continue;
                // Equal Spotify IDs have no separate occurrence IDs. Pair each slot
                // with its baseline receipt in order after validating the whole group.
                foreach (var (position, occurrence) in positions.Zip(deferred))
                    deferredByPosition.Add(position, occurrence);
            }
        }
        if (deferredReads.Length > 0)
        {
            if (deferredReads.Length != deferredByPosition.Count) throw ChangedBinding("deferred_count_mismatch");
            foreach (var (position, occurrence) in deferredByPosition)
            {
                var item = incoming[position];
                if (item is not { Service: "spotify", TrackId: null, ObservationId: null, DestinationBinding: null }
                    || item.ReadScope != ScopeForDeferred(occurrence)) throw ChangedBinding("deferred_scope_mismatch");
            }
            read.ConfirmedEntries?.UnionWith(deferredByPosition.Values.Select(item => item.Receipt.DestinationBinding!.EntryId));
        }
        return deferredByPosition;
    }

    private sealed class SpotifySlots(ServicePlaylistMapping link, BindingRead read, PlaylistBindingEvidence evidence,
        ILookup<string, PlaylistSyncItem> receipts, Dictionary<int, DeferredSpotifyOccurrence> deferredByPosition,
        Dictionary<string, PlaylistSyncItem> aliases)
    {
        private readonly Dictionary<string, string?> rejectedReceipts = new(StringComparer.Ordinal);

        public static SpotifySlots Create(ServicePlaylistMapping link, BindingRead read, PlaylistBindingEvidence evidence,
            PlaylistBindingEntries entries, ILookup<string, PlaylistSyncItem> receipts, PlaylistSyncItem[] deferredReads,
            bool isolatedAppend)
        {
            var deferred = ReadSpotifyDeferrals(link, read, evidence, entries, receipts, deferredReads, isolatedAppend);
            var aliases = link.PendingWriteJson is null && read.SpotifyAliasRead is { IsComplete: true } snapshot
                && snapshot.Id == link.ServicePlaylistId
                ? FindSpotifyAliases(link, snapshot, read.Incoming, receipts, entries, evidence) : [];
            return new(link, read, evidence, receipts, deferred, aliases);
        }

        public PlaylistSyncItem? Bind(PlaylistSyncItem item, int position, bool available, PlaylistReadConflicts conflicts)
        {
            if (item.ExternalId is not { } id) return null;
            if (item.ReadScope?.DeferredSpotify is not null) return item;
            if (aliases.TryGetValue(id, out var alias))
            {
                read.ConfirmedEntries?.Add(alias.DestinationBinding!.EntryId);
                return alias;
            }
            if (!read.IsRetained) return null;
            if (deferredByPosition.TryGetValue(position, out var deferred))
            {
                if (item.TrackId is { } observedTrackId && observedTrackId != deferred.Receipt.TrackId
                    || item.ObservationId is { } observedObservationId && observedObservationId != deferred.Receipt.ObservationId)
                    throw ChangedBinding("spotify_deferred_identity_changed");
                return deferred.Receipt with { ReadScope = ScopeForDeferred(deferred) };
            }
            if (!available) return null;

            if (!rejectedReceipts.TryGetValue(id, out var reason))
                rejectedReceipts[id] = reason = FindRejectedReceipt(id);
            if (reason is null) return null;
            if (reason != PlaylistReadConflicts.SpotifyRecording) throw ChangedBinding(reason);
            conflicts.Add(position);
            return item;
        }

        private string? FindRejectedReceipt(string id)
        {
            var catalog = evidence.SpotifyCatalog.GetValueOrDefault(id);
            foreach (var receipt in receipts[id])
            {
                if (receipt.DestinationBinding is not { } binding || receipt.ObservationId is not { } observationId
                    || !evidence.Observations.TryGetValue(observationId, out var observation)
                    || observation is not { InputKind: ObservationInputKind.Public, SourceType: "spotify" }
                    || observation.ExternalId != id || !RejectSpotifyReceipt(receipt, observation, catalog, evidence.Now))
                    continue;

                return link.State == "active" && link.PendingWriteJson is null
                    && catalog is not null && catalog.Id == observation.ProviderCatalogItemId
                    && observation.OwnerUserId == link.UserId && receipt.TrackId is not null
                    && binding.BelongsTo(link)
                    && catalog.TrackId != receipt.TrackId && ProviderCatalogPolicy.IsVerified(catalog, evidence.Now)
                    ? PlaylistReadConflicts.SpotifyRecording : "spotify_receipt_rejected";
            }
            return null;
        }
    }

    private static Dictionary<string, PlaylistSyncItem> FindSpotifyAliases(ServicePlaylistMapping link,
        PlaylistRemoteSnapshot snapshot, List<PlaylistSyncItem> incoming, ILookup<string, PlaylistSyncItem> receipts,
        PlaylistBindingEntries entries, PlaylistBindingEvidence evidence)
    {
        // The exact destination ID must survive on this link. Keep repeated IDs
        // on ordinal matching because Spotify cannot tell their copies apart.
        var now = evidence.Now;
        var slots = snapshot.Tracks.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var readable = incoming.Where(item => item.ExternalId is not null).ToLookup(item => item.ExternalId!, StringComparer.Ordinal);
        var surviving = incoming.Select(item => item.ReadScope?.DeferredSpotify?.Receipt ?? item)
            .Where(item => item is { TrackId: not null, ExternalId: not null }
                && slots[item.ExternalId].Any(slot => slot.IsAvailable)
                && receipts[item.ExternalId].Any(receipt => receipt.TrackId == item.TrackId))
            .GroupBy(item => item.TrackId!.Value)
            .Where(group => group.Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        var aliases = new Dictionary<string, PlaylistSyncItem>(StringComparer.Ordinal);
        foreach (var group in FindUnambiguousSpotifyReceiptGroups(receipts, id => slots[id].Count()))
        {
            if (group.Take(2).ToArray() is not [var receipt] || !surviving.Contains(receipt.TrackId!.Value)
                || readable[group.Key].Take(2).ToArray() is not [var item]
                || slots[group.Key].Single() is not { IsAvailable: true } slot
                || slot.TrackId != item.TrackId || slot.ObservationId != item.ObservationId || slot.ReadScope != item.ReadScope
                || item.ReadScope?.DeferredSpotify is not null
                || item.Service != link.Service || item.TrackId != receipt.TrackId || item.ObservationId != receipt.ObservationId
                || item.DestinationBinding is not null && item.DestinationBinding != receipt.DestinationBinding
                || receipt.Service != link.Service
                || !entries.ById.TryGetValue(receipt.DestinationBinding!.EntryId, out var entry)
                || !MatchesSpotifyEntry(link, receipt, entry)
                || !evidence.Observations.TryGetValue(receipt.ObservationId!.Value, out var source)
                || source.OwnerUserId != link.UserId
                || source.TrackId != receipt.TrackId || source.MatchStatus != TrackMatchingStatuses.Matched) continue;

            var currentCatalog = evidence.SpotifyCatalog.GetValueOrDefault(group.Key);
            if (currentCatalog is { VisibilityState: CatalogVisibility.Withdrawn } or { AssociationState: RecordingAssociationState.Conflicted }
                || ProviderCatalogPolicy.IsVerified(currentCatalog, now) && currentCatalog!.TrackId != receipt.TrackId) continue;

            if (source.SourceType == link.Service)
            {
                if (source.ExternalId != group.Key
                    || !evidence.HasInput(source)
                    || source.InputKind == ObservationInputKind.Public && (RejectSpotifyReceipt(receipt, source, currentCatalog, now)
                        || ProviderRecordingAssociations.ConflictsWithCatalogRevision(source, currentCatalog!))) continue;
            }
            else
            {
                // A writer receipt can retain the entry's source from another provider.
                // Only a scoped read of that same receipt can reserve the entry.
                var binding = receipt.DestinationBinding;
                if (entry.TrackObservationId != source.Id || item.ReadScope != ReceiptScope(binding)) continue;
                if (!evidence.HasInput(source) && !HasExpiredVerifiedSource(source, evidence))
                    continue;
            }

            // This is the existing membership receipt for an observed ID. It
            // must not refresh outbound matching permission for the local source.
            aliases.Add(group.Key, receipt with { IsSpotifyAlias = true });
        }
        return aliases;
    }

    private static bool HasExpiredVerifiedSource(TrackObservation source, PlaylistBindingEvidence evidence)
        => source is { InputKind: ObservationInputKind.Public, ProviderCatalogItemId: { } catalogId }
            && evidence.CatalogById.TryGetValue(catalogId, out var catalog)
            && catalog.TrackId == source.TrackId
            && catalog.VerifiedAt is { } verifiedAt && catalog.RevalidateAfter is { } expires && expires <= evidence.Now
            && ProviderCatalogPolicy.IsVerified(catalog, verifiedAt)
            && evidence.HasInput(source, verifiedAt)
            && !ProviderRecordingAssociations.ConflictsWithCatalogRevision(source, catalog);

    private static bool RejectSpotifyReceipt(PlaylistSyncItem receipt, TrackObservation observation,
        ProviderCatalogItem? catalog, DateTimeOffset now)
    {
        if (catalog is null || catalog.Id != observation.ProviderCatalogItemId
            || catalog.VisibilityState == CatalogVisibility.Withdrawn) return true;
        // An observation can have public input without a recording association.
        // Keep its ordinary read binding when that input expires.
        if (catalog is { AssociationState: RecordingAssociationState.Unknown, TrackId: null, AssociationFactsRevision: null }) return false;
        return catalog.TrackId != receipt.TrackId || !ProviderCatalogPolicy.IsVerified(catalog, now);
    }

    internal static IEnumerable<IGrouping<string, PlaylistSyncItem>> FindUnambiguousSpotifyReceiptGroups(
        ILookup<string, PlaylistSyncItem> receipts, Func<string, int> occurrenceCount)
    {
        var reusedEntries = receipts.SelectMany(group => group).Select(item => item.DestinationBinding?.EntryId)
            .OfType<Guid>().GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return receipts.Where(group => group.Count() == occurrenceCount(group.Key)
            && group.All(item => item is { TrackId: not null, ObservationId: not null, DestinationBinding: { } binding }
                && !reusedEntries.Contains(binding.EntryId))
            && group.Select(item => (item.TrackId, item.ObservationId)).Distinct().Take(2).Count() == 1);
    }

    internal static DeferredSpotifyOccurrence? TryDeferSpotify(ServicePlaylistMapping link, PlaylistSyncItem receipt,
        PlaylistEntry entry, TrackObservation observation, ProviderCatalogItem catalog, DateTimeOffset now)
    {
        if (!CanRefreshExpiredSpotifyReceipt(link, receipt, entry, observation, catalog, now)) return null;
        return new(receipt, entry.TrackObservationId, catalog.Id, catalog.Revision, catalog.AssociationRevision,
            catalog.VerifiedAt!.Value, catalog.RevalidateAfter!.Value);
    }

    internal static bool CanRefreshExpiredSpotifyReceipt(ServicePlaylistMapping link, PlaylistSyncItem receipt,
        PlaylistEntry? entry, TrackObservation observation, ProviderCatalogItem catalog, DateTimeOffset now)
    {
        if (!HasValidSpotifyReceipt(link, receipt, entry)
            || receipt.ObservationId != observation.Id
            || observation.OwnerUserId != link.UserId || observation.SourceType != "spotify"
            || observation.ExternalId != receipt.ExternalId || observation.TrackId != receipt.TrackId
            || observation.InputKind != ObservationInputKind.Public || observation.MatchStatus != TrackMatchingStatuses.Matched
            || catalog.SourceType != "spotify" || catalog.ExternalId != receipt.ExternalId
            || observation.ProviderCatalogItemId != catalog.Id || catalog.TrackId != receipt.TrackId
            || catalog.VerifiedAt is not { } verifiedAt || catalog.RevalidateAfter is not { } expires || expires > now
            || !ProviderCatalogPolicy.IsVerified(catalog, verifiedAt)
            || ProviderCatalogPolicy.ReadFacts(catalog, verifiedAt) is null) return false;
        return !ProviderRecordingAssociations.ConflictsWithCatalogRevision(observation, catalog);
    }

    private static bool HasValidSpotifyReceipt(ServicePlaylistMapping link, PlaylistSyncItem receipt, PlaylistEntry? entry)
        => receipt is { Service: "spotify", ExternalId.Length: > 0, TrackId: { } trackId, DestinationBinding: { } binding }
            && binding.BelongsTo(link) && binding.ObservationTrackId == trackId
            && (entry is null || entry.PlaylistId == link.PlaylistId && MatchesSpotifyEntry(link, receipt, entry));

    private static bool MatchesSpotifyEntry(ServicePlaylistMapping link, PlaylistSyncItem receipt, PlaylistEntry entry)
        => receipt.DestinationBinding == (PlaylistDestinationBinding.From(link, entry) with { ObservationTrackId = receipt.TrackId })
            && entry.OwnerUserId == link.UserId && entry.TrackId == receipt.TrackId && entry.Track is not null
            && (entry.TrackObservationId is null || entry.TrackObservation is { } local && local.OwnerUserId == link.UserId
                && local.TrackId == receipt.TrackId && local.MatchStatus != TrackMatchingStatuses.NotMusic);

    private static PlaylistReadScope ScopeForDeferred(DeferredSpotifyOccurrence deferred)
        => ReceiptScope(deferred.Receipt.DestinationBinding!) with { DeferredSpotify = deferred };
}
