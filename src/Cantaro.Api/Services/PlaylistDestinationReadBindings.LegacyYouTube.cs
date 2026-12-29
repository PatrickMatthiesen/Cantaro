using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal static partial class PlaylistDestinationReadBindings
{
    // Only receipts that predate entry bindings need these lookups. A successful
    // upgrade returns a scoped receipt that can be used by the normal binder.
    private sealed class LegacyYouTubeMembership(ILookup<string, PlaylistSyncItem> receipts,
        int ownerUserId, PlaylistBindingEntries entries)
    {
        private readonly HashSet<string> exportedIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> independentPublicInput = new(StringComparer.Ordinal);
        private readonly Dictionary<(string VideoId, bool Available), (PlaylistSyncItem Receipt, PlaylistEntry Entry)?> matches = [];
        private SourceReceipts? sources;

        public ILookup<string, PlaylistSyncItem> Receipts => receipts;

        public static LegacyYouTubeMembership? Create(ServicePlaylistMapping link, BindingRead read,
            SavedMembership saved, IReadOnlyList<PlaylistSyncItem> scopedReads, PlaylistBindingEntries entries)
        {
            if (link.Service != "youtube") return null;
            var ids = (read.IsRetained ? read.Incoming : scopedReads).Select(item => item.ExternalId)
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0) return null;
            var receipts = saved.Items.Where(item => item.DestinationBinding is null && item.Service == link.Service
                && item.ExternalId is not null && item.ObservationId is not null && ids.Contains(item.ExternalId))
                .ToLookup(item => item.ExternalId!, StringComparer.Ordinal);
            return receipts.Count == 0 ? null : new(receipts, link.UserId, entries);
        }

        public void UpgradeScopedChoices(ServicePlaylistMapping link, IReadOnlyList<PlaylistSyncItem> scopedReads,
            List<PlaylistSyncItem> choices, PlaylistBindingEvidence evidence)
        {
            HashSet<(string ExternalId, Guid? TrackId, Guid? ObservationId)>? choiceIdentities = null;
            foreach (var item in scopedReads)
            {
                if (item.ExternalId is not { } id || item.TrackId is null || !receipts[id].Any(receipt =>
                    (receipt.TrackId is null || receipt.TrackId == item.TrackId) && receipt.ObservationId == item.ObservationId))
                    continue;

                choiceIdentities ??= choices.Select(choice => (choice.ExternalId!, choice.TrackId, choice.ObservationId))
                    .ToHashSet();
                if (choiceIdentities.Contains((id, item.TrackId, item.ObservationId))) continue;
                var member = FindMember(id, evidence, available: true);
                if (member is not { } match || evidence.CatalogConflicts.Contains(id))
                    throw ChangedBinding("legacy_member_unverified");
                var added = item with { ObservationId = match.Entry.TrackObservationId,
                    DestinationBinding = PlaylistDestinationBinding.From(link, match.Entry), ReadScope = null };
                choices.Add(added);
                choiceIdentities.Add((id, added.TrackId, added.ObservationId));
            }
        }

        public async Task PrepareReadsAsync(ApplicationDbContext db, SlotContext context, SavedMembership saved,
            YouTubeSlots? youtube, CancellationToken ct)
        {
            var link = context.Link;
            if (context.Read.Raw is not { } raw || link.State != "active") return;
            foreach (var ids in raw.Where(item => item.IsAvailable && receipts.Contains(item.ExternalId))
                .Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Chunk(256))
                exportedIds.UnionWith(await db.PlaylistExportAttempts.AsNoTracking().Where(item => item.UserId == link.UserId
                    && item.Service == link.Service && item.ExternalAccountId == link.ExternalAccountId
                    && item.ServicePlaylistId == link.ServicePlaylistId && ids.Contains(item.ExternalTrackId))
                    .Select(item => item.ExternalTrackId).ToListAsync(ct));

            if (exportedIds.Count == 0 || youtube is null) return;
            // A legacy membership-only pending write can corroborate an overlapping
            // receipt. Only the baseline establishes that source and identity.
            var pending = saved.Pending is { TrackWrite: null } membership
                && membership.Items.All(item => item.DestinationBinding is null && item.RemoteItemId is null) ? membership : null;
            if (link.PendingWriteJson is null || pending is not null)
                sources = new(raw, youtube, entries, saved, pending);
        }

        public PlaylistSyncItem? ReadUnbound(PlaylistSyncItem item, string id, int position, bool available,
            SlotContext context, YouTubeSlots? youtube)
        {
            if (available && !exportedIds.Contains(id) || !receipts.Contains(id)) return null;
            var evidence = context.Evidence;
            if (available)
            {
                if (sources?.Read(item, id, context) is { } sourceReceipt)
                {
                    context.Read.OwnedYouTubeReferenceSlots?.Add(position);
                    return sourceReceipt;
                }
                if (!evidence.CatalogConflicts.Contains(id) && !evidence.HasAssignment(id)
                    && HasIndependentPublicInput(id, context)) return item;
            }

            var key = (id, available);
            if (!matches.TryGetValue(key, out var member))
                matches[key] = member = FindMember(id, evidence, available, youtube?.OpaqueEntries);
            if (member is { } match && !evidence.CatalogConflicts.Contains(id)
                && !evidence.ConflictsWithAssignment(id, match.Receipt.TrackId))
            {
                if (available && evidence.HasAssignment(id)) return item;
                return match.Receipt with { DestinationBinding = PlaylistDestinationBinding.From(context.Link, match.Entry)
                    with { ObservationTrackId = match.Receipt.TrackId } };
            }

            if (exportedIds.Contains(id)) throw ChangedBinding("legacy_export_unverified");
            return null;
        }

        private bool HasIndependentPublicInput(string id, SlotContext context)
        {
            // A current public observation can be re-matched independently of its historical recording.
            var evidence = context.Evidence;
            if (!independentPublicInput.TryGetValue(id, out var result))
                independentPublicInput[id] = result = receipts[id].Any(receipt =>
                    receipt.ObservationId is { } observationId && evidence.Observations.TryGetValue(observationId, out var source)
                    && source.SourceType == context.Link.Service && source.ExternalId == id
                    && source.InputKind == ObservationInputKind.Public
                    && (!evidence.ProtectedIds.Contains(id) || evidence.IndependentIds.Contains(id)
                        && receipt.TrackId is null && source.TrackId is null
                        && source.MatchStatus is TrackMatchingStatuses.Ambiguous or TrackMatchingStatuses.NoMatch)
                    && evidence.HasInput(source));
            return result;
        }

        private (PlaylistSyncItem Receipt, PlaylistEntry Entry)? FindMember(string videoId, PlaylistBindingEvidence evidence,
            bool available, HashSet<(string? ExternalId, Guid EntryId)>? opaque = null)
        {
            var identities = receipts[videoId].DistinctBy(item => (item.TrackId, item.ObservationId)).Take(2).ToArray();
            if (identities is not [var receipt] || receipt.ObservationId is not { } id
                || !evidence.Observations.TryGetValue(id, out var source) || source.OwnerUserId != ownerUserId
                || source.SourceType != "youtube" || source.ExternalId != receipt.ExternalId
                || (source.TrackId != receipt.TrackId && !(available && receipt.TrackId is null))
                || (available && source.MatchStatus != (source.TrackId is null
                    ? TrackMatchingStatuses.Pending : TrackMatchingStatuses.Matched))) return null;

            // An observation-only receipt may predate matching and deduplication.
            var entry = entries.ByIdentity[(source.TrackId, id)].FirstOrDefault(IsEligible);
            // A canonical entry can keep a different source observation for this recording.
            if (entry is null && source.TrackId is { } recording)
                entry = entries.ByRecording[recording].Where(IsEligible).Take(2).ToArray() is [var canonical] ? canonical : null;
            return entry is null ? null : (receipt with { TrackId = source.TrackId }, entry);

            bool IsEligible(PlaylistEntry entry) => opaque?.Contains((videoId, entry.Id)) != true
                && (entry.TrackId is null || entry.Track is not null)
                && (entry.TrackObservationId is null || entry.TrackObservation is { } observation
                    && observation.OwnerUserId == ownerUserId && observation.TrackId == entry.TrackId);
        }

        private sealed class SourceReceipts(IReadOnlyList<PlaylistRemoteTrack> raw, YouTubeSlots youtube,
            PlaylistBindingEntries entries, SavedMembership saved, PlaylistSyncBaseline? pending)
        {
            private readonly ILookup<string, PlaylistRemoteTrack> slotsByVideo = raw.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
            private readonly ILookup<string?, PlaylistSyncItem> previousVideos = youtube.Previous
                .ToLookup(item => item.ExternalId, StringComparer.Ordinal);
            private readonly ILookup<string?, PlaylistSyncItem>? pendingVideos = pending?.Items
                .ToLookup(item => item.ExternalId, StringComparer.Ordinal);
            private readonly ILookup<Guid?, PlaylistEntry> sourceEntries = entries.ByObservation;
            private readonly ILookup<string?, Guid> proofs = saved.Progress.Where(pair =>
                pair.Value.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion)
                .ToLookup(pair => pair.Value.ExternalId, pair => pair.Key, StringComparer.Ordinal);

            public PlaylistSyncItem? Read(PlaylistSyncItem item, string videoId, SlotContext context)
            {
                // Legacy receipts had no slot or entry ID. Require one readable occurrence
                // and the exact still-owned source entry before recovering its observation.
                var evidence = context.Evidence;
                if (evidence.CatalogConflicts.Contains(videoId) || evidence.HasAssignment(videoId)
                    || !PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId)
                    || youtube.CurrentSlotIds[item.RemoteItemId].Count() != 1 || slotsByVideo[videoId].Count() != 1)
                    return null;

                if (SingleOrNull(previousVideos[videoId]) is not
                        { DestinationBinding: null, RemoteItemId: null, ObservationId: { } sourceId, Service: "youtube" } receipt
                    || pendingVideos is not null && SingleOrNull(pendingVideos[videoId]) != receipt) return null;

                var userId = context.Link.UserId;
                if (!evidence.Observations.TryGetValue(sourceId, out var source)
                    || source is not { TrackId: null, MatchStatus: TrackMatchingStatuses.Pending, AcceptedCandidateId: null,
                        InputKind: ObservationInputKind.Reference or ObservationInputKind.Public, SourceType: "youtube" }
                    || source.OwnerUserId != userId || source.ExternalId != videoId
                    || SingleOrNull(sourceEntries[sourceId]) is not { TrackId: null, SourceService: "youtube" } entry
                    || entry.OwnerUserId != userId || proofs[videoId].Any(entryId => entryId != entry.Id)
                    || saved.Progress.TryGetValue(entry.Id, out var progress)
                        && (progress.ManualConfirmation || progress.ExternalId is not null && progress.ExternalId != videoId))
                    return null;

                if (!saved.WasInvalidated(source) && (receipt.TrackId is not null || source.MatchProvenanceJson is not null))
                    return null;
                return receipt with { TrackId = null, RemoteItemId = item.RemoteItemId,
                    DestinationBinding = PlaylistDestinationBinding.From(context.Link, entry) };
            }
        }
    }

    // Older receipts omitted their entry ID. Index only scoped proofs, keeping
    // removed entries separate since their recording can no longer be compared.
    private sealed class LegacyBindingProofs
    {
        private readonly ServicePlaylistMapping link;
        private readonly ILookup<string, Guid> removedEntries;
        private readonly ILookup<(string ExternalId, Guid? TrackId, Guid? ObservationId), Guid> currentEntries;

        public LegacyBindingProofs(ServicePlaylistMapping link, Dictionary<Guid, PlaylistMatchingResult> saved,
            Dictionary<Guid, PlaylistEntry> entries)
        {
            this.link = link;
            var scope = PlaylistMatchingProgress.ScopeFor(link, new PlaylistEntry());
            var scoped = saved.Where(pair => pair.Value.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
                && pair.Value.ExternalId is not null && pair.Value.Scope == (scope with { EntryId = pair.Key }))
                .Select(pair => (Id: pair.Key, ExternalId: pair.Value.ExternalId!, Entry: entries.GetValueOrDefault(pair.Key)))
                .ToArray();
            removedEntries = scoped.Where(item => item.Entry is null)
                .ToLookup(item => item.ExternalId, item => item.Id, StringComparer.Ordinal);
            currentEntries = scoped.Where(item => item.Entry is not null)
                .ToLookup(item => (item.ExternalId, item.Entry!.TrackId, item.Entry.TrackObservationId), item => item.Id);
        }

        public PlaylistDestinationBinding? Upgrade(string externalId, Guid trackId, Guid? observationId)
        {
            var removed = removedEntries[externalId];
            var current = currentEntries[(externalId, trackId, observationId)];
            if (removed.Count() + current.Count() != 1) return null;
            var entryId = removed.Concat(current).Single();
            return new(link.UserId, link.PlaylistId, link.Id, link.ConnectedServiceAccountId, link.ExternalAccountId,
                link.Service, link.ServicePlaylistId, entryId, observationId is null ? null : trackId);
        }
    }
}
