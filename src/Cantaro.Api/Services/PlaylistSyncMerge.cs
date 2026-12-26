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
}

internal sealed record DeferredSpotifyOccurrence(PlaylistSyncItem Receipt, Guid? EntryObservationId,
    Guid CatalogItemId, long CatalogRevision, long AssociationRevision,
    DateTimeOffset VerifiedAt, DateTimeOffset RevalidateAfter);

// A verified occurrence is membership evidence on this account/link, independent
// of the mutable metadata used to authorize a new destination match.
public sealed record PlaylistDestinationBinding(int UserId, Guid PlaylistId, Guid MappingId,
    int ConnectedServiceAccountId, string ExternalAccountId, string Service,
    string ServicePlaylistId, Guid EntryId, Guid? ObservationTrackId)
{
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

public sealed record PlaylistSyncBaseline(List<PlaylistSyncItem> Items, string? ProviderRevision = null)
{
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpotifyPlaylistWriteCheckpoint? SpotifyCheckpoint { get; init; }
}

internal sealed record SpotifyPlaylistWriteCheckpoint(
    PlatformAccountContext Account, Guid MappingId, string PlaylistId, int Offset, string Revision)
{
    // A replacement may be pending while the previous write's prefix is still on Spotify.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? PreviousPrefix { get; init; }
}

public sealed record PlaylistMergeResult(List<PlaylistSyncItem> Items, bool OrderConflict)
{
    internal bool LocalReordered { get; init; }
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
        IReadOnlyList<PlaylistSyncItem>? localOrderBaseline = null)
    {
        var receipts = EntryReceipts(allowDuplicates, acknowledged ?? remote, confirmedYouTubeOccurrences);
        var compared = allowDuplicates && baseline is not null
            ? baseline.Where(item => item.CompareYouTubeSlot).ToDictionary(item => item.RemoteItemId!, StringComparer.Ordinal) : [];
        if (receipts.Count == 0 && compared.Count == 0)
            return MergeCore(current, baseline, remote, allowDuplicates, acknowledged, orderConflict, positioned, deferOrder,
                localOrderBaseline: localOrderBaseline);

        var retained = RetainedEntries(receipts);
        var local = ReserveEntries(current, retained);
        retained.UnionWith(compared.Values.Select(item => (item.DestinationBinding!.EntryId, item.TrackId)));
        return MergeCore(local, baseline, remote, allowDuplicates, acknowledged, orderConflict, positioned, deferOrder,
            item => LocalIdentity(item, retained),
            item => item.RemoteItemId is { } id && compared.TryGetValue(id, out var previous) && MatchesYouTubeSlot(previous, item)
                ? EntryIdentity(previous.DestinationBinding!.EntryId) : ReceiptIdentity(item, receipts),
            localOrderBaseline);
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
        IReadOnlyList<PlaylistSyncItem>? localOrderBaseline = null)
    {
        var local = Tokens(Normalize(current, allowDuplicates), localIdentity);
        var incoming = Tokens(Normalize(remote, allowDuplicates), receiptIdentity);
        if (baseline is null)
        {
            // Preserve existing local order, but place new remote occurrences alongside
            // their remote neighbors instead of appending them all to the end.
            // Without a shared anchor, the two lists retain their separate order.
            var firstShared = incoming.FindIndex(item => local.Any(old => old.Key == item.Key));
            var insertionIndex = firstShared < 0 ? local.Count
                : local.FindIndex(item => item.Key == incoming[firstShared].Key);
            foreach (var item in incoming)
            {
                var existingIndex = local.FindIndex(old => old.Key == item.Key);
                if (existingIndex >= 0) insertionIndex = existingIndex + 1;
                else local.Insert(insertionIndex++, item);
            }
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
        local.RemoveAll(item => removed.Contains(item.Key));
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
        var conflict = orderConflict
            || remoteReordered && localReordered && !remoteOrder.SequenceEqual(localOrder);
        if (remoteReordered && !conflict)
        {
            var ordered = incoming.Where(item => common.Contains(item.Key)).GetEnumerator();
            var localByKey = local.ToDictionary(item => item.Key, item => item.Item);
            for (var index = 0; index < local.Count; index++)
                if (common.Contains(local[index].Key) && ordered.MoveNext())
                    local[index] = (ordered.Current.Key, localByKey[ordered.Current.Key]);
        }

        InsertAdditions(local, placement, remoteKeys.Except(oldKeys).ToHashSet(StringComparer.Ordinal));
        var observed = incoming.ToDictionary(item => item.Key, item => item.Item);
        return new(local.Select(item => !item.Item.PreserveLocalEntry && observed.TryGetValue(item.Key, out var observation)
            ? observation with { LocalEntryId = item.Item.LocalEntryId } : item.Item).ToList(), conflict)
        {
            LocalReordered = localReordered
        };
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
            ? acknowledged.Where(item => item.IsSpotifyAlias || item.ReadScope?.DeferredSpotify is not null)
                .Select(Receipt).Concat(confirmedYouTubeOccurrences ?? [])
                .ToDictionary(item => item, item => item.DestinationBinding!.EntryId) : [];

    private static PlaylistSyncItem Receipt(PlaylistSyncItem item)
        => item.ReadScope?.DeferredSpotify?.Receipt ?? (item.IsSpotifyAlias ? item with { IsSpotifyAlias = false } : item);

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
        HashSet<string> additionKeys)
    {
        if (additionKeys.Count == 0) return;
        var present = current.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        for (var index = 0; index < placement.Count; index++)
        {
            var addition = placement[index];
            if (!additionKeys.Contains(addition.Key) || !present.Add(addition.Key)) continue;
            var predecessor = placement.Take(index).Reverse()
                .Select(item => current.FindIndex(candidate => candidate.Key == item.Key)).FirstOrDefault(position => position >= 0, -1);
            current.Insert(predecessor + 1, addition);
        }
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
