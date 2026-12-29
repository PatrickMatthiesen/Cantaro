using System.Text.Json;
using System.Text.Json.Serialization;
using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

// Transient evidence that a provider read has already excluded our own export
// from ingestion. It grants no entry membership or permission for another write.
public sealed record PlaylistReadScope(int UserId, int ConnectedServiceAccountId,
    string ExternalAccountId, string Service, string ServicePlaylistId, Guid? ObservationTrackId)
{
    [JsonIgnore]
    internal DeferredSpotifyOccurrence? DeferredSpotify { get; init; }

    [JsonIgnore]
    internal PlaylistHeldMatch? Held { get; init; }
}

// Exact membership survives a disputed match. Never promote this receipt to
// independent recording evidence or permission to write a destination.
internal sealed record PlaylistHeldMatch(PlaylistSyncItem Receipt, string Reason, Guid? CandidateTrackId);

internal sealed record DeferredSpotifyOccurrence(PlaylistSyncItem Receipt, Guid? EntryObservationId,
    Guid CatalogItemId, long CatalogRevision, long AssociationRevision,
    DateTimeOffset VerifiedAt, DateTimeOffset RevalidateAfter);

// A verified occurrence is membership evidence on this account/link, independent
// of the mutable metadata used to authorize a new destination match.
public sealed record PlaylistDestinationBinding(int UserId, Guid PlaylistId, Guid MappingId,
    int ConnectedServiceAccountId, string ExternalAccountId, string Service,
    string ServicePlaylistId, Guid EntryId, Guid? ObservationTrackId)
{
    internal bool BelongsTo(ServicePlaylistMapping link)
        => EntryId != Guid.Empty && UserId == link.UserId && PlaylistId == link.PlaylistId && MappingId == link.Id
            && ConnectedServiceAccountId == link.ConnectedServiceAccountId && ExternalAccountId == link.ExternalAccountId
            && Service == link.Service && ServicePlaylistId == link.ServicePlaylistId;

    internal static PlaylistDestinationBinding From(ServicePlaylistMapping link, PlaylistEntry entry)
        => new(link.UserId, link.PlaylistId, link.Id, link.ConnectedServiceAccountId,
            link.ExternalAccountId, link.Service, link.ServicePlaylistId, entry.Id, entry.TrackObservation?.TrackId);
}

public sealed record PlaylistSyncItem(Guid? TrackId, Guid? ObservationId, string? ExternalId, string? Service,
    PlaylistDestinationBinding? DestinationBinding = null,
    [property: JsonIgnore] PlaylistReadScope? ReadScope = null)
{
    // YouTube playlist-item identity in this link's acknowledgment. It only records membership.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string? RemoteItemId { get; init; }

    [JsonIgnore]
    internal Guid? LocalEntryId { get; init; }
    [JsonIgnore]
    internal bool PreserveLocalEntry { get; init; }
    [JsonIgnore]
    internal bool IsSpotifyAlias { get; init; }
    // Marks a prior YouTube receipt for merge comparison only.
    [JsonIgnore]
    internal bool CompareYouTubeSlot { get; init; }

    public string Identity => TrackId is { } track ? $"track:{track}" : ObservationId is { } observation
        ? $"observation:{observation}" : $"{Service}:{ExternalId}";
    public static PlaylistSyncItem From(PlaylistEntry entry) => new(
        entry.TrackId, entry.TrackObservationId, entry.TrackObservation?.ExternalId,
        entry.TrackObservation?.SourceType ?? entry.SourceService);
    public static PlaylistSyncItem From(PlaylistRemoteTrack track, string service) => new(
        track.TrackId, track.ObservationId, track.ExternalId, service, track.DestinationBinding, track.ReadScope);
}

internal enum YouTubeRecoveryMode { None, KeepOrder, AllowReorder }

// A withheld removal refers to one existing local row. This is separate
// from a destination binding and confers no recording or export authority.
internal sealed record PlaylistDeferredRemoval(Guid EntryId, Guid? TrackId, Guid? ObservationId, PlaylistSyncItem Receipt);

internal sealed record PlaylistReceiptIndex(Guid Version, int Count, PlaylistDestinationBinding? Scope);

public sealed record PlaylistSyncBaseline(List<PlaylistSyncItem> Items, string? ProviderRevision = null)
{
    [JsonInclude, JsonPropertyOrder(-1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal PlaylistReceiptIndex? ReceiptIndex { get; init; }

    // Only a confirmed create may briefly tolerate a missing first read.
    // An ordinary empty playlist is not evidence that we just created it.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal DateTimeOffset? YouTubeVisibilityDeadline { get; init; }

    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal Dictionary<Guid, Guid?>? HeldRecordings { get; init; }

    // These are edits on another copy withheld while a song was disputed.
    // They are not members of this provider's current playlist.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal List<PlaylistDeferredRemoval>? DeferredRemovals { get; init; }

    // A first import can contain repeated provider slots even when Cantaro
    // displays just one song. That projection is not a request to delete them.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal bool? PreserveRepeatedItems { get; init; }

    // Only the reviewed initial "Use Cantaro" selection authorizes replacing
    // repeats. A playlist that used to contain no repeats grants no permission.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal bool ReplaceReviewedRepeats { get; init; }

    // Keep recovery checks across matching checkpoints and rejected writes.
    // A verified write replaces this baseline with a fresh acknowledgment.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    internal YouTubeRecoveryMode YouTubeRecovery { get; init; }

    // The local order can differ from a verified YouTube order after an
    // additions-only write. Compare future edits against each copy's own order.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal string[]? YouTubeLocalOrder { get; init; }

    // Queued matches can outlive verification. These observations protect
    // existing rows only and never authorize a destination or cache a lookup.
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal HashSet<Guid>? ProtectedYouTubeObservations { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OrderConflict { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal PlaylistTrackWrite? TrackWrite { get; init; }

    public static PlaylistSyncBaseline? Parse(string? json) => string.IsNullOrWhiteSpace(json)
        ? null : JsonSerializer.Deserialize<PlaylistSyncBaseline>(json);
    public string Serialize() => JsonSerializer.Serialize(this);
}

internal sealed record PlaylistTrackWrite(
    string[] Before, string[] Target, string[] Unavailable, bool Completed = false)
{
    // YouTube returned success for every request. Only an independent read
    // can set Completed. An older view must never authorize the same write.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? YouTubeAcceptedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public YouTubeReconcileInsertion? YouTubeInsertion { get; init; }

    // The final Spotify request returned a successor revision. The playlist
    // metadata and its items can become visible at different times.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SpotifyAcceptedAt { get; init; }

    // Null identifies intents written before the mutation boundary was tracked.
    // A previous acknowledgement alone cannot rule out a later request.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SpotifyBatchInFlight { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpotifyPlaylistBatchRequest? SpotifyRequest { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlaylistEditCheckpoint? Edit { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpotifyPlaylistWriteCheckpoint? SpotifyCheckpoint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlaylistAppendCheckpoint? Append { get; init; }
}

// An additions-only operation never sends any of the original IDs. The full
// observed sequence and its opaque slots are retained to verify a lost response.
internal sealed record PlaylistAppendCheckpoint(PlatformAccountContext Account, Guid MappingId, string PlaylistId,
    long LocalRevision, string?[] SlotIds, int[] UnavailablePositions, string? Confirmation = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Rejected { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? InsertedItemIds { get; init; }

    // The last insert was acknowledged, and no subsequent request has started.
    // Older intents lack this proof and may still have an insert in flight.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BetweenInserts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlaylistAppliedEdits? PriorEdits { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? InsertAt { get; init; }
}

internal sealed record SpotifyPlaylistWriteCheckpoint(
    PlatformAccountContext Account, Guid MappingId, string PlaylistId, int Offset, string Revision)
{
    // A replacement may be pending while the previous write's prefix is still on Spotify.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? PreviousPrefix { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpotifyPlaylistBatchView? BeforeFinalBatch { get; init; }
}

internal sealed record SpotifyPlaylistBatchView(string Revision, int Offset,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Prefix);

internal sealed record SpotifyPlaylistBatchRequest(
    PlatformAccountContext Account, Guid MappingId, string PlaylistId, int TargetOffset, string PreviousRevision,
    bool Replaces);

public sealed record PlaylistMergeResult(List<PlaylistSyncItem> Items, bool OrderConflict)
{
    internal bool LocalReordered { get; init; }
    internal List<PlaylistDeferredRemoval>? Withheld { get; init; }
}

/// <summary>Compares changes against one link's acknowledged contents, including repeated occurrences.</summary>
public static class PlaylistSyncMerge
{
    public static List<PlaylistSyncItem> Normalize(IEnumerable<PlaylistSyncItem> items, bool allowDuplicates)
        => allowDuplicates ? items.ToList() : items.DistinctBy(item => item.Identity).ToList();

    public static PlaylistMergeResult Merge(
        IReadOnlyList<PlaylistSyncItem> current, IReadOnlyList<PlaylistSyncItem>? baseline,
        IReadOnlyList<PlaylistSyncItem> remote, bool allowDuplicates,
        IReadOnlyList<PlaylistSyncItem>? acknowledged = null, bool orderConflict = false,
        IReadOnlyList<PlaylistSyncItem>? positioned = null, bool deferOrder = false,
        IReadOnlyList<PlaylistSyncItem>? confirmedYouTubeOccurrences = null,
        IReadOnlyList<PlaylistSyncItem>? localOrderBaseline = null, IReadOnlySet<Guid>? protectedEntries = null)
    {
        var receipts = EntryReceipts(allowDuplicates, acknowledged ?? remote, confirmedYouTubeOccurrences);
        var compared = allowDuplicates && baseline is not null
            ? baseline.Where(item => item.CompareYouTubeSlot).ToDictionary(item => item.RemoteItemId!, StringComparer.Ordinal) : [];
        if (receipts.Count == 0 && compared.Count == 0)
            return MergeCore(current, baseline, remote, allowDuplicates, acknowledged, orderConflict, positioned, deferOrder,
                localOrderBaseline: localOrderBaseline, protectedEntries: protectedEntries);

        var retained = RetainedEntries(receipts);
        var local = ReserveEntries(current, retained);
        retained.UnionWith(compared.Values.Select(item => (item.DestinationBinding!.EntryId, item.TrackId)));
        return MergeCore(local, baseline, remote, allowDuplicates, acknowledged, orderConflict, positioned, deferOrder,
            item => LocalIdentity(item, retained),
            item => item.RemoteItemId is { } id && compared.TryGetValue(id, out var previous) && MatchesYouTubeSlot(previous, item)
                ? EntryIdentity(previous.DestinationBinding!.EntryId) : ReceiptIdentity(item, receipts),
            localOrderBaseline, protectedEntries);
    }

    internal static bool MatchesYouTubeSlot(PlaylistSyncItem receipt, PlaylistSyncItem item)
        => item.Service == "youtube" && item.RemoteItemId == receipt.RemoteItemId && item.ExternalId == receipt.ExternalId
            && item.TrackId == receipt.TrackId && item.ObservationId == receipt.ObservationId;

    private static PlaylistMergeResult MergeCore(
        IReadOnlyList<PlaylistSyncItem> current, IReadOnlyList<PlaylistSyncItem>? baseline,
        IReadOnlyList<PlaylistSyncItem> remote, bool allowDuplicates,
        IReadOnlyList<PlaylistSyncItem>? acknowledged, bool orderConflict,
        IReadOnlyList<PlaylistSyncItem>? positioned, bool deferOrder,
        Func<PlaylistSyncItem, string>? localIdentity = null, Func<PlaylistSyncItem, string>? receiptIdentity = null,
        IReadOnlyList<PlaylistSyncItem>? localOrderBaseline = null, IReadOnlySet<Guid>? protectedEntries = null)
    {
        var local = Tokens(Normalize(current, allowDuplicates), localIdentity);
        var incoming = Tokens(Normalize(remote, allowDuplicates), receiptIdentity);
        if (baseline is null)
        {
            InsertAdditions(local, incoming);
            return new(local.Select(item => item.Item).ToList(), orderConflict);
        }

        // A known unavailable slot can position an addition, even though its
        // acknowledgement supplies no new identity or reorder evidence.
        var placement = incoming;
        if (positioned is not null)
        {
            var readableItems = remote.ToHashSet(ReferenceEqualityComparer.Instance);
            var readableIdentities = remote.Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
            placement = Tokens(Normalize(positioned.Where(item => allowDuplicates
                || readableItems.Contains(item) || !readableIdentities.Contains(item.Identity)), allowDuplicates), receiptIdentity);
            incoming = placement.Where(item => readableItems.Contains(item.Item)).ToList();
        }
        var previous = Tokens(Normalize(baseline, allowDuplicates), receiptIdentity);
        var oldKeys = previous.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var remoteKeys = incoming.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var membership = acknowledged is null ? remoteKeys
            : Tokens(Normalize(acknowledged, allowDuplicates), receiptIdentity).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var removed = oldKeys.Except(membership).ToHashSet(StringComparer.Ordinal);
        List<PlaylistDeferredRemoval>? withheld = null;
        if (removed.Count > 0 && protectedEntries is { Count: > 0 })
        {
            // Use the very same occurrence keys as the merge. A surviving
            // sibling with the same recording cannot hide an exact removal.
            var receipts = previous.Where(item => removed.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Item);
            foreach (var (key, entry) in local)
                if (entry.LocalEntryId is { } id && protectedEntries.Contains(id) && receipts.TryGetValue(key, out var receipt))
                    (withheld ??= []).Add(new(id, entry.TrackId, entry.ObservationId, receipt));
        }
        local.RemoveAll(item => removed.Contains(item.Key)
            && !(item.Item.LocalEntryId is { } id && protectedEntries?.Contains(id) == true));
        var common = oldKeys.Intersect(remoteKeys).Intersect(local.Select(item => item.Key)).ToHashSet();
        var previousOrder = previous.Where(item => common.Contains(item.Key)).Select(item => item.Key).ToList();
        var remoteOrder = incoming.Where(item => common.Contains(item.Key)).Select(item => item.Key).ToList();
        var localOrder = local.Where(item => common.Contains(item.Key)).Select(item => item.Key).ToList();
        var localReordered = !previousOrder.SequenceEqual(localOrder);
        if (localOrderBaseline is not null)
        {
            var beforeLocalOrder = Tokens(Normalize(localOrderBaseline, allowDuplicates), receiptIdentity)
                .Where(item => common.Contains(item.Key)).Select(item => item.Key).ToArray();
            var comparedLocal = beforeLocalOrder.ToHashSet(StringComparer.Ordinal);
            localReordered = !beforeLocalOrder.SequenceEqual(localOrder.Where(comparedLocal.Contains));
        }
        var remoteReordered = !deferOrder && !previousOrder.SequenceEqual(remoteOrder);
        var conflict = orderConflict;
        if (remoteReordered && !conflict)
        {
            IReadOnlyList<string>? order = remoteOrder;
            if (localReordered && !remoteOrder.SequenceEqual(localOrder))
            {
                // Recovery can acknowledge different orders for the two copies.
                // Only compose simultaneous edits with a shared starting order.
                order = localOrderBaseline is null ? MergeOrders(previousOrder, localOrder, remoteOrder) : null;
            }
            if (order is null)
                conflict = true;
            else
            {
                var localByKey = local.ToDictionary(item => item.Key, item => item.Item);
                var orderedIndex = 0;
                for (var index = 0; index < local.Count; index++)
                    if (common.Contains(local[index].Key))
                    {
                        var key = order[orderedIndex++];
                        local[index] = (key, localByKey[key]);
                    }
            }
        }

        InsertAdditions(local, placement, remoteKeys.Except(oldKeys).ToHashSet(StringComparer.Ordinal));
        var observed = incoming.ToDictionary(item => item.Key, item => item.Item);
        return new(local.Select(item => !item.Item.PreserveLocalEntry && observed.TryGetValue(item.Key, out var observation)
            ? observation with { LocalEntryId = item.Item.LocalEntryId } : item.Item).ToList(), conflict)
        {
            LocalReordered = localReordered, Withheld = withheld
        };
    }

    private static string[]? MergeOrders(
        List<string> previousOrder, List<string> localOrder, List<string> remoteOrder)
    {
        var positions = new Dictionary<string, int>(previousOrder.Count, StringComparer.Ordinal);
        for (var index = 0; index < previousOrder.Count; index++)
            positions.Add(previousOrder[index], index);

        var merged = localOrder.ToArray();
        using var localRanges = ReorderedRanges(localOrder, positions).GetEnumerator();
        var hasLocalRange = localRanges.MoveNext();
        foreach (var (start, end) in ReorderedRanges(remoteOrder, positions))
        {
            while (hasLocalRange && localRanges.Current.End <= start)
                hasLocalRange = localRanges.MoveNext();
            var overlaps = hasLocalRange && localRanges.Current.Start < end;
            if (overlaps && localRanges.Current != (start, end)) return null;
            for (var index = start; index < end; index++)
            {
                if (overlaps && merged[index] != remoteOrder[index]) return null;
                merged[index] = remoteOrder[index];
            }
        }
        return merged;
    }

    private static IEnumerable<(int Start, int End)> ReorderedRanges(
        List<string> order, Dictionary<string, int> positions)
    {
        var start = 0;
        var furthest = -1;
        for (var index = 0; index < order.Count; index++)
        {
            furthest = Math.Max(furthest, positions[order[index]]);
            // These orders contain the same unique occurrence keys. The first
            // prefix that stays within its old bounds closes the smallest range.
            if (furthest != index) continue;
            if (index > start) yield return (start, index + 1);
            start = index + 1;
        }
    }

    internal static List<PlaylistSyncItem> PreserveAcknowledgedOrder(
        IReadOnlyList<PlaylistSyncItem> previous, IReadOnlyList<PlaylistSyncItem> readable,
        IReadOnlyList<PlaylistSyncItem> acknowledged, bool allowDuplicates)
    {
        // Use the same placement rules as the local merge so an imported addition
        // does not look like a local reorder when all occurrences become readable.
        var entries = EntryReceipts(allowDuplicates, acknowledged);
        string Identity(PlaylistSyncItem item) => ReceiptIdentity(item, entries);
        var ordered = MergeCore(previous, previous, readable, allowDuplicates, acknowledged, orderConflict: false,
            positioned: acknowledged, deferOrder: true, localIdentity: Identity, receiptIdentity: Identity).Items;
        if (!allowDuplicates)
        {
            var receipts = acknowledged.ToLookup(item => item.Identity, StringComparer.Ordinal);
            return ordered.SelectMany(item => receipts[item.Identity]).ToList();
        }

        // The merge describes canonical order. Persist the exact occurrence
        // receipts from the read, including distinct bindings for repeated IDs.
        var incoming = Tokens(acknowledged, Identity);
        var byKey = incoming.ToDictionary(item => item.Key, item => item.Item, StringComparer.Ordinal);
        var retained = Tokens(ordered, Identity).Where(item => byKey.ContainsKey(item.Key))
            .Select(item => (item.Key, Item: byKey[item.Key])).ToList();
        InsertAdditions(retained, incoming, byKey.Keys.Except(retained.Select(item => item.Key)).ToHashSet(StringComparer.Ordinal));
        return retained.Select(item => item.Item).ToList();
    }

    // Reserve entry keys only for receipts revalidated on this link. Other
    // occurrences keep their canonical keys and their usual ordinal matching.
    private static Dictionary<PlaylistSyncItem, Guid> EntryReceipts(bool allowDuplicates,
        IReadOnlyList<PlaylistSyncItem> acknowledged, IReadOnlyList<PlaylistSyncItem>? confirmedYouTubeOccurrences = null)
        => allowDuplicates
            ? acknowledged.Where(item => item.IsSpotifyAlias || item.ReadScope?.DeferredSpotify is not null || item.ReadScope?.Held is not null)
                .Select(Receipt).Concat(confirmedYouTubeOccurrences ?? []).Distinct()
                .ToDictionary(item => item, item => item.DestinationBinding!.EntryId) : [];

    private static PlaylistSyncItem Receipt(PlaylistSyncItem item)
        => item.ReadScope?.Held?.Receipt ?? item.ReadScope?.DeferredSpotify?.Receipt ?? (item.IsSpotifyAlias ? item with { IsSpotifyAlias = false } : item);

    private static string ReceiptIdentity(PlaylistSyncItem item, Dictionary<PlaylistSyncItem, Guid> receipts)
        => receipts.TryGetValue(Receipt(item), out var id) ? EntryIdentity(id) : item.Identity;

    private static HashSet<(Guid EntryId, Guid? TrackId)> RetainedEntries(Dictionary<PlaylistSyncItem, Guid> receipts)
        => receipts.Select(pair => (pair.Value, pair.Key.TrackId)).ToHashSet();

    private static string LocalIdentity(PlaylistSyncItem item, HashSet<(Guid EntryId, Guid? TrackId)> retained)
        => item.LocalEntryId is { } id && retained.Contains((id, item.TrackId)) ? EntryIdentity(id) : item.Identity;

    private static List<PlaylistSyncItem> ReserveEntries(IReadOnlyList<PlaylistSyncItem> current,
        HashSet<(Guid EntryId, Guid? TrackId)> retained)
        => current.Select(item => item.LocalEntryId is { } id && retained.Contains((id, item.TrackId))
            ? item with { PreserveLocalEntry = true } : item).ToList();

    private static string EntryIdentity(Guid id) => $"entry:{id}";

    internal static List<PlaylistSyncItem> UseRemoteOrder(List<PlaylistSyncItem> current, List<PlaylistSyncItem> incoming,
        bool allowDuplicates, IReadOnlyList<PlaylistSyncItem>? confirmedYouTubeOccurrences = null)
    {
        var receipts = EntryReceipts(allowDuplicates, incoming, confirmedYouTubeOccurrences);
        var retained = RetainedEntries(receipts);
        if (retained.Count > 0) current = ReserveEntries(current, retained);
        string Identity(PlaylistSyncItem item) => LocalIdentity(item, retained);
        var available = current.GroupBy(Identity).ToDictionary(group => group.Key, group => new Queue<PlaylistSyncItem>(group));
        var ordered = new Queue<PlaylistSyncItem>();
        foreach (var item in incoming)
            if (available.TryGetValue(ReceiptIdentity(item, receipts), out var occurrences) && occurrences.TryDequeue(out var occurrence))
                ordered.Enqueue(occurrence);
        var counts = ordered.GroupBy(Identity).ToDictionary(group => group.Key, group => group.Count());
        return current.Select(item =>
        {
            var identity = Identity(item);
            if (counts.GetValueOrDefault(identity) == 0) return item;
            counts[identity]--;
            return ordered.Dequeue();
        }).ToList();
    }

    private static void InsertAdditions(
        List<(string Key, PlaylistSyncItem Item)> current, List<(string Key, PlaylistSyncItem Item)> placement,
        HashSet<string>? additionKeys = null)
    {
        if (placement.Count == 0 || additionKeys?.Count == 0) return;
        var ordered = new LinkedList<(string Key, PlaylistSyncItem Item)>(current);
        var anchors = new Dictionary<string, LinkedListNode<(string Key, PlaylistSyncItem Item)>>(current.Count,
            StringComparer.Ordinal);
        for (var node = ordered.First; node is not null; node = node.Next)
            anchors.Add(node.Value.Key, node);

        LinkedListNode<(string Key, PlaylistSyncItem Item)>? predecessor = null;
        if (additionKeys is null)
        {
            // Initial combine puts leading additions just before the first
            // shared occurrence, or after the local copy if there is no anchor.
            predecessor = ordered.Last;
            foreach (var item in placement)
                if (anchors.TryGetValue(item.Key, out var firstShared))
                {
                    predecessor = firstShared.Previous;
                    break;
                }
        }
        // Placement contains each occurrence key once. Earlier additions are
        // already tracked by the cursor until another existing anchor appears.
        foreach (var item in placement)
            if (anchors.TryGetValue(item.Key, out var anchor))
                predecessor = anchor;
            else if (additionKeys is null || additionKeys.Contains(item.Key))
                predecessor = predecessor is null ? ordered.AddFirst(item) : ordered.AddAfter(predecessor, item);

        current.Clear();
        current.AddRange(ordered);
    }

    internal static (List<PlaylistSyncItem> Acknowledged, List<PlaylistSyncItem> Deferred) DeferMissing(
        IReadOnlyList<PlaylistSyncItem>? baseline, List<PlaylistSyncItem> remote,
        bool allowDuplicates, Func<PlaylistSyncItem, bool> isAmbiguous,
        Func<PlaylistSyncItem, string>? occurrenceIdentity = null)
    {
        if (baseline is null) return (remote, []);
        var previous = Tokens(Normalize(baseline, allowDuplicates), occurrenceIdentity);
        var incoming = Tokens(remote, occurrenceIdentity);
        var observed = incoming.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var deferred = new List<PlaylistSyncItem>();
        var beforeAnchor = new Dictionary<string, List<PlaylistSyncItem>>(StringComparer.Ordinal);
        var waiting = new List<PlaylistSyncItem>();
        foreach (var item in previous)
        {
            if (observed.Contains(item.Key))
            {
                if (waiting.Count == 0) continue;
                beforeAnchor.Add(item.Key, waiting);
                waiting = [];
            }
            else if (isAmbiguous(item.Item))
            {
                waiting.Add(item.Item);
                deferred.Add(item.Item);
            }
        }
        if (deferred.Count == 0) return (remote, deferred);
        var acknowledged = new List<PlaylistSyncItem>();
        foreach (var item in incoming)
        {
            if (beforeAnchor.TryGetValue(item.Key, out var missing)) acknowledged.AddRange(missing);
            acknowledged.Add(item.Item);
        }
        acknowledged.AddRange(waiting);
        return (acknowledged, deferred);
    }

    private static List<(string Key, PlaylistSyncItem Item)> Tokens(IEnumerable<PlaylistSyncItem> items,
        Func<PlaylistSyncItem, string>? occurrenceIdentity = null)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        return items.Select(item =>
        {
            var identity = occurrenceIdentity?.Invoke(item) ?? item.Identity;
            var count = counts.GetValueOrDefault(identity) + 1;
            counts[identity] = count;
            return ($"{identity}#{count}", item);
        }).ToList();
    }
}
