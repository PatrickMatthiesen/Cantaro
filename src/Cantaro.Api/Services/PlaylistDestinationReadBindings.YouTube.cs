using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal static partial class PlaylistDestinationReadBindings
{
    private sealed class YouTubeSlots
    {
        private readonly ILookup<string, KeyValuePair<string, (PlaylistSyncItem Receipt, bool Available)>> opaqueRecordings;
        private readonly Dictionary<string, PlaylistSyncItem>? sourceReceipts;
        private readonly SavedMembership saved;

        public IReadOnlyList<PlaylistSyncItem> Previous { get; }
        public ILookup<string?, PlaylistSyncItem> PreviousSlotIds { get; }
        public ILookup<string?, PlaylistRemoteTrack> CurrentSlotIds { get; }
        public Dictionary<string, (PlaylistSyncItem Receipt, bool Available)> Exact { get; }
        public HashSet<(string? ExternalId, Guid EntryId)> OpaqueEntries { get; }
        public bool HasUnverifiedUnavailableSlot { get; }

        public static YouTubeSlots? Create(ServicePlaylistMapping link, BindingRead read, SavedMembership saved,
            BindingChoices choices)
        {
            if (link.Service != "youtube") return null;
            var slots = read.Raw ?? (read.YouTubeRead is { IsComplete: true } && read.YouTubeRead.Id == link.ServicePlaylistId
                ? read.YouTubeRead.Tracks : null);
            return slots is null ? null : new(link, read, saved, choices, slots);
        }

        private YouTubeSlots(ServicePlaylistMapping link, BindingRead read, SavedMembership saved,
            BindingChoices choices, IReadOnlyList<PlaylistRemoteTrack> slots)
        {
            this.saved = saved;
            Previous = saved.Baseline?.Items ?? [];
            PreviousSlotIds = Previous.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            CurrentSlotIds = slots.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);

            // A verified read after merge can upgrade the same unbound
            // occurrence to its new local entry without changing its recording.
            var upgraded = read.Acknowledged?.Where(item => item.RemoteItemId is { } id && item.DestinationBinding is not null
                && SingleOrNull(PreviousSlotIds[id]) is { DestinationBinding: null } prior
                && prior.ExternalId == item.ExternalId && prior.TrackId == item.TrackId && prior.ObservationId == item.ObservationId)
                .ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            var upgradedPrevious = upgraded is { Count: > 0 }
                ? Previous.Select(item => SingleOrNull(upgraded[item.RemoteItemId]) ?? item).ToList() : Previous;
            var upgradedSlotIds = ReferenceEquals(upgradedPrevious, Previous) ? PreviousSlotIds
                : upgradedPrevious.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            Exact = BindExactYouTubeSlots(slots, upgradedPrevious, choices, CurrentSlotIds, upgradedSlotIds);
            HasUnverifiedUnavailableSlot = slots.Any(slot => !slot.IsAvailable
                && (slot.RemoteItemId is not { } id || !Exact.ContainsKey(id)));
            OpaqueEntries = Exact.Values.Where(slot => !slot.Available)
                .Select(slot => (slot.Receipt.ExternalId, slot.Receipt.DestinationBinding!.EntryId)).ToHashSet();
            opaqueRecordings = Exact.Where(slot => !slot.Value.Available)
                .ToLookup(slot => slot.Value.Receipt.ExternalId!, StringComparer.Ordinal);

            if (read.OwnedYouTubeReferenceSlots is not null && read.IsRetained
                && link.State == "active" && link.PendingWriteJson is null)
                sourceReceipts = saved.Items.Where(item => item.ExternalId is not null)
                    .Select(item => item with { RemoteItemId = null }).Distinct()
                    .GroupBy(item => item.ExternalId!, StringComparer.Ordinal).Where(group => group.Count() == 1)
                    .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        }

        public PlaylistSyncItem? ExactReceipt(string? slotId)
            => slotId is not null && Exact.TryGetValue(slotId, out var slot) ? slot.Receipt : null;

        public IEnumerable<(PlaylistRemoteTrack Slot, PlaylistSyncItem Receipt)> ExactPreviousReceipts(
            IReadOnlyList<PlaylistRemoteTrack> slots)
            => ExactYouTubeSlots(slots, CurrentSlotIds, PreviousSlotIds);

        public bool IsExactDuplicate(PlaylistSyncItem item, string videoId, PlaylistReadConflicts conflicts)
            => PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId) && CurrentSlotIds[item.RemoteItemId].Count() == 1
                && SingleOrNull(PreviousSlotIds[item.RemoteItemId]) is { } prior && prior.ExternalId == videoId
                && conflicts.IsDuplicateMatch(prior, out _);

        public void MarkOwnedReference(PlaylistSyncItem choice, string videoId, int position, SlotContext context)
        {
            if (sourceReceipts is not null && sourceReceipts.TryGetValue(videoId, out var receipt)
                && receipt == (choice with { RemoteItemId = null }) && receipt.DestinationBinding is { } binding
                && receipt is { TrackId: null, ObservationId: { } sourceId, Service: "youtube" }
                && context.Entries.ById.TryGetValue(binding.EntryId, out var entry)
                && entry is { TrackId: null, SourceService: "youtube" }
                && entry.OwnerUserId == context.Link.UserId && entry.TrackObservationId == sourceId
                && (!saved.Progress.TryGetValue(entry.Id, out var progress)
                    || !progress.ManualConfirmation && (progress.ExternalId is null || progress.ExternalId == videoId)))
                context.Read.OwnedYouTubeReferenceSlots!.Add(position);
        }

        public PlaylistSyncItem? ReadCopy(PlaylistSyncItem item, SlotContext context, BindingChoices choices)
        {
            if (item.ExternalId is not { } videoId || item.DestinationBinding is not null
                || !PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId)
                || SingleOrNull(CurrentSlotIds[item.RemoteItemId]) is not { IsAvailable: true } slot
                || slot.ExternalId != videoId) return null;
            var prior = PreviousSlotIds[item.RemoteItemId];
            if (prior.Count() > 1 || SingleOrNull(prior) is { } previous
                && (previous.ExternalId != videoId || previous.DestinationBinding is not null)) return null;

            var evidence = context.Evidence;
            if (evidence.CatalogConflicts.Contains(videoId) || evidence.HasAssignment(videoId)
                || choices.HasUnreserved(videoId) || opaqueRecordings[videoId].Count() != 1) return null;
            var opaque = opaqueRecordings[videoId].Single();
            var recording = opaque.Value.Receipt;
            if (recording.TrackId is null || choices.IsRebound(recording)
                || recording.ObservationId is { } sourceId && (!evidence.Observations.TryGetValue(sourceId, out var source)
                    || source.MatchStatus == TrackMatchingStatuses.NotMusic)) return null;

            var binding = recording.DestinationBinding!;
            if (context.Entries.ById.TryGetValue(binding.EntryId, out var entry))
            {
                if (entry.OwnerUserId != context.Link.UserId || entry.TrackId != recording.TrackId
                    || entry.TrackObservationId != recording.ObservationId
                    || binding != PlaylistDestinationBinding.From(context.Link, entry)) return null;
            }
            // After a local deletion, require the acknowledged copy and its exact original.
            else if (!IsAcknowledgedCopy(item, recording)
                || recording.ObservationId is null && binding.ObservationTrackId is not null
                || !IsAcknowledgedOriginal(opaque.Key, recording)) return null;

            // The exact receipt reserves the opaque slot. Its copy remains unbound.
            var scope = context.Scope(binding.ObservationTrackId);
            if (item.TrackId is { } observedTrack && observedTrack != recording.TrackId
                || item.ObservationId is { } observedSource && observedSource != recording.ObservationId
                || !context.Read.IsRetained && (item.TrackId != recording.TrackId || item.ObservationId != recording.ObservationId
                    || item.ReadScope != scope)) throw ChangedBinding("youtube_copy_scope_mismatch");
            return item with { TrackId = recording.TrackId, ObservationId = recording.ObservationId, ReadScope = scope };
        }

        public bool IsAcknowledgedOriginal(string? slotId, PlaylistSyncItem recording)
            => PlaylistSyncCoordinator.IsStableYouTubeItemId(slotId) && SingleOrNull(PreviousSlotIds[slotId]) == recording;

        public bool IsAcknowledgedCopy(PlaylistSyncItem item, PlaylistSyncItem recording)
            => PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId)
                && SingleOrNull(PreviousSlotIds[item.RemoteItemId]) is { Service: "youtube", DestinationBinding: null } copy
                && copy.ExternalId == recording.ExternalId && copy.TrackId == recording.TrackId
                && copy.ObservationId == recording.ObservationId;
    }

    private static T? SingleOrNull<T>(IEnumerable<T> group) where T : class
        => group.Count() == 1 ? group.Single() : null;

    private static Dictionary<string, (PlaylistSyncItem Receipt, bool Available)> BindExactYouTubeSlots(
        IReadOnlyList<PlaylistRemoteTrack> slots, IReadOnlyList<PlaylistSyncItem> previous,
        BindingChoices validated, ILookup<string?, PlaylistRemoteTrack> currentSlotIds,
        ILookup<string?, PlaylistSyncItem> previousSlotIds)
    {
        var choices = validated.Items.ToLookup(item => (item.ExternalId, item.DestinationBinding!.EntryId));
        var previousBindings = previous.ToLookup(item => item.DestinationBinding?.EntryId);
        var exact = new Dictionary<string, (PlaylistSyncItem Receipt, bool Available)>(StringComparer.Ordinal);
        foreach (var (slot, receipt) in ExactYouTubeSlots(slots, currentSlotIds, previousSlotIds))
        {
            if (receipt.DestinationBinding is not { } binding || previousBindings[binding.EntryId].Count() != 1)
                continue;
            // The slot ID identifies a validated choice. The verified reread may
            // supply desired members whose receipts lack the provider's item ID.
            var matching = choices[(receipt.ExternalId, binding.EntryId)];
            var choice = matching.FirstOrDefault(item => item.DestinationBinding == binding
                && item.TrackId == receipt.TrackId && item.ObservationId == receipt.ObservationId)
                ?? matching.FirstOrDefault(item => validated.Rebound.Contains(item) && item.RemoteItemId == receipt.RemoteItemId
                    && YouTubeMembershipKey(item) is { } key && YouTubeMembershipKey(receipt) == key);
            if (choice is not null) exact.Add(slot.RemoteItemId!, (choice, slot.IsAvailable));
        }
        return exact;
    }

    internal static IEnumerable<(PlaylistRemoteTrack Slot, PlaylistSyncItem Receipt)> ExactYouTubeSlots(
        IReadOnlyList<PlaylistRemoteTrack> slots, IReadOnlyList<PlaylistSyncItem> previous)
        => ExactYouTubeSlots(slots, slots.ToLookup(slot => slot.RemoteItemId, StringComparer.Ordinal),
            previous.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal));

    private static IEnumerable<(PlaylistRemoteTrack Slot, PlaylistSyncItem Receipt)> ExactYouTubeSlots(
        IReadOnlyList<PlaylistRemoteTrack> slots, ILookup<string?, PlaylistRemoteTrack> current,
        ILookup<string?, PlaylistSyncItem> receipts)
    {
        foreach (var slot in slots)
        {
            var id = slot.RemoteItemId;
            if (PlaylistSyncCoordinator.IsStableYouTubeItemId(id) && current[id].Count() == 1
                && SingleOrNull(receipts[id]) is { Service: "youtube", ExternalId: { } videoId } receipt
                && !PlaylistSyncCoordinator.IsOpaqueUnavailableId(videoId)
                && (slot.ExternalId == videoId || !slot.IsAvailable && PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId)))
                yield return (slot, receipt);
        }
    }

    internal static IReadOnlyList<PlaylistSyncItem>? RebaseYouTubeMembership(IReadOnlyList<PlaylistSyncItem>? previous,
        IReadOnlyList<PlaylistSyncItem> incoming)
    {
        if (previous is null) return null;
        var current = incoming.ToLookup(YouTubeMembershipKey);
        var previousVideos = previous.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var currentVideos = incoming.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        return previous.Select(item =>
        {
            if (YouTubeMembershipKey(item) is { } key
                && current[key].Select(candidate => candidate with { RemoteItemId = null }).Distinct().Take(2).ToArray() is [var match]
                && (item.TrackId is null) != (match.TrackId is null))
                return match with { RemoteItemId = item.RemoteItemId };

            // Use the current identity for a legacy occurrence restored to its
            // observation-only entry so the merge keeps its existing membership.
            if (item is { DestinationBinding: null, RemoteItemId: null, TrackId: not null,
                    ObservationId: not null, ExternalId: { } videoId, Service: "youtube" }
                && previousVideos[videoId].Count() == 1
                && currentVideos[videoId].Take(2).ToArray() is [var candidate]
                && candidate.TrackId is null && candidate.ObservationId == item.ObservationId
                && PlaylistSyncCoordinator.IsStableYouTubeItemId(candidate.RemoteItemId)
                && YouTubeMembershipKey(candidate) is not null)
                return candidate with { RemoteItemId = null };

            return item;
        }).ToList();
    }

    private static PlaylistSyncItem? RebindYouTubeMember(PlaylistSyncItem receipt, PlaylistEntry? member,
        SavedMembership saved)
    {
        if (YouTubeMembershipKey(receipt) is null || member?.TrackObservation is not { } source
            || (receipt.TrackId is null) == (member.TrackId is null)
            || source.Id != receipt.ObservationId || source.OwnerUserId != member.OwnerUserId
            || source.SourceType != "youtube" || source.ExternalId != receipt.ExternalId || source.TrackId != member.TrackId)
            return null;

        var valid = member.TrackId is null
            ? source.MatchStatus == TrackMatchingStatuses.Pending
                && (source.InputKind == ObservationInputKind.Reference || member.SourceService == "youtube"
                    && source.InputKind == ObservationInputKind.Public && saved.WasInvalidated(source))
            : source.MatchStatus == TrackMatchingStatuses.Matched;

        // The owned occurrence survived matching or invalidation. Retain its membership.
        return valid ? receipt with { TrackId = member.TrackId,
            DestinationBinding = receipt.DestinationBinding! with { ObservationTrackId = source.TrackId } } : null;
    }

    private static bool CanKeepPendingYouTubeMember(ServicePlaylistMapping link, PlaylistSyncItem receipt,
        PlaylistDestinationBinding binding, PlaylistEntry? entry)
        => link.Service == "youtube" && receipt.Service == "youtube" && binding.ObservationTrackId is null
            && entry?.TrackObservation is { SourceType: "youtube", MatchStatus: TrackMatchingStatuses.Pending } source
            && source.ExternalId == receipt.ExternalId;

    private static (string ExternalId, Guid ObservationId, PlaylistDestinationBinding Scope)? YouTubeMembershipKey(PlaylistSyncItem item)
        => item is { Service: "youtube", ExternalId: { } externalId, ObservationId: { } observationId,
                DestinationBinding: { Service: "youtube" } binding } && binding.ObservationTrackId == item.TrackId
            ? (externalId, observationId, binding with { ObservationTrackId = null }) : null;

}
