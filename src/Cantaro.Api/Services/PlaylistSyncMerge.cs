using System.Text.Json;
using System.Text.Json.Serialization;
using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

// Transient evidence that a provider read has already excluded our own export
// from ingestion. It grants no entry membership or permission for another write.
public sealed record PlaylistReadScope(int UserId, int ConnectedServiceAccountId,
    string ExternalAccountId, string Service, string ServicePlaylistId, Guid? ObservationTrackId);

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
    public string Identity => TrackId is { } track ? $"track:{track}" : ObservationId is { } observation
        ? $"observation:{observation}" : $"{Service}:{ExternalId}";
    public static PlaylistSyncItem From(PlaylistEntry entry) => new(
        entry.TrackId, entry.TrackObservationId, entry.TrackObservation?.ExternalId,
        entry.TrackObservation?.SourceType ?? entry.SourceService);
    public static PlaylistSyncItem From(PlaylistRemoteTrack track, string service) => new(
        track.TrackId, track.ObservationId, track.ExternalId, service, track.DestinationBinding, track.ReadScope);
}

public sealed record PlaylistSyncBaseline(List<PlaylistSyncItem> Items, string? ProviderRevision = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OrderConflict { get; init; }
    [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    internal PlaylistTrackWrite? TrackWrite { get; init; }

    public static PlaylistSyncBaseline? Parse(string? json) => string.IsNullOrWhiteSpace(json)
        ? null : JsonSerializer.Deserialize<PlaylistSyncBaseline>(json);
    public string Serialize() => JsonSerializer.Serialize(this);
}

internal sealed record PlaylistTrackWrite(
    string[] Before, string[] Target, string[] Unavailable, bool Completed = false);

public sealed record PlaylistMergeResult(List<PlaylistSyncItem> Items, bool OrderConflict);

/// <summary>Compares changes against one link's acknowledged contents, including repeated occurrences.</summary>
public static class PlaylistSyncMerge
{
    public static List<PlaylistSyncItem> Normalize(IEnumerable<PlaylistSyncItem> items, bool allowDuplicates)
        => allowDuplicates ? items.ToList() : items.DistinctBy(item => item.Identity).ToList();

    public static PlaylistMergeResult Merge(
        IReadOnlyList<PlaylistSyncItem> current, IReadOnlyList<PlaylistSyncItem>? baseline,
        IReadOnlyList<PlaylistSyncItem> remote, bool allowDuplicates,
        IReadOnlyList<PlaylistSyncItem>? acknowledged = null, bool orderConflict = false,
        IReadOnlyList<PlaylistSyncItem>? positioned = null)
    {
        var local = Tokens(Normalize(current, allowDuplicates));
        var incoming = Tokens(Normalize(remote, allowDuplicates));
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
                || readableItems.Contains(item) || !readableIdentities.Contains(item.Identity)), allowDuplicates));
            incoming = placement.Where(item => readableItems.Contains(item.Item)).ToList();
        }
        var previous = Tokens(Normalize(baseline, allowDuplicates));
        var oldKeys = previous.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var remoteKeys = incoming.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var membership = acknowledged is null ? remoteKeys
            : Tokens(Normalize(acknowledged, allowDuplicates)).Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        var removed = oldKeys.Except(membership).ToHashSet(StringComparer.Ordinal);
        local.RemoveAll(item => removed.Contains(item.Key));
        var common = oldKeys.Intersect(remoteKeys).Intersect(local.Select(item => item.Key)).ToHashSet();
        var previousOrder = previous.Where(item => common.Contains(item.Key)).Select(item => item.Key).ToList();
        var remoteOrder = incoming.Where(item => common.Contains(item.Key)).Select(item => item.Key).ToList();
        var localOrder = local.Where(item => common.Contains(item.Key)).Select(item => item.Key).ToList();
        var remoteReordered = !previousOrder.SequenceEqual(remoteOrder);
        var conflict = orderConflict
            || remoteReordered && !previousOrder.SequenceEqual(localOrder) && !remoteOrder.SequenceEqual(localOrder);
        if (remoteReordered && !conflict)
        {
            var ordered = incoming.Where(item => common.Contains(item.Key)).GetEnumerator();
            for (var index = 0; index < local.Count; index++)
                if (common.Contains(local[index].Key) && ordered.MoveNext()) local[index] = ordered.Current;
        }

        for (var index = 0; index < placement.Count; index++)
        {
            var addition = placement[index];
            if (!remoteKeys.Contains(addition.Key) || oldKeys.Contains(addition.Key) || local.Any(item => item.Key == addition.Key)) continue;
            var predecessor = placement.Take(index).Reverse()
                .Select(item => local.FindIndex(candidate => candidate.Key == item.Key)).FirstOrDefault(position => position >= 0, -1);
            local.Insert(predecessor < 0 ? 0 : predecessor + 1, addition);
        }
        var observed = incoming.ToDictionary(item => item.Key, item => item.Item);
        return new(local.Select(item => observed.GetValueOrDefault(item.Key, item.Item)).ToList(), conflict);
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
