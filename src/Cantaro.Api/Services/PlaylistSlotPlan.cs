using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

// Edits to existing occurrences never submit recording IDs for a replacement.
// Only rows that can be paired unambiguously are eligible for a move or removal.
internal sealed record PlaylistSlotPlan(List<PlaylistSlotEdit> Edits, int[] Order, bool More)
{
    internal static PlaylistSlotPlan Create(ServicePlaylistMapping link, PlaylistRemoteSnapshot snapshot,
        IReadOnlyList<PlaylistSyncItem> previous, IReadOnlyList<PlaylistSyncItem> observed,
        IReadOnlyList<PlaylistEntry> local, IReadOnlySet<Guid> protectedEntries, bool allowMoves,
        IReadOnlyList<int>? repeatedRemovals = null)
    {
        var before = previous.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var current = observed.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var byIdentity = local.ToLookup(entry => PlaylistSyncItem.From(entry).Identity, StringComparer.Ordinal);
        var byEntry = local.ToDictionary(entry => entry.Id);
        var repeated = snapshot.Tracks.GroupBy(slot => slot.ExternalId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var ranks = new Dictionary<int, int>();
        List<int> removals = repeatedRemovals is null ? [] : [.. repeatedRemovals];
        foreach (var slot in snapshot.Tracks)
        {
            if (!slot.IsAvailable || slot.ReadScope is { Held: not null } or { DeferredSpotify: not null }
                || repeated.Contains(slot.ExternalId) || current[slot.ExternalId].Count() != 1) continue;
            var item = current[slot.ExternalId].First();
            if (item.TrackId is null && item.ObservationId is null || item.ReadScope is { Held: not null } or { DeferredSpotify: not null }) continue;
            var matches = byIdentity[item.Identity];
            var binding = item.DestinationBinding;
            if (binding is not null && (!binding.BelongsTo(link) || protectedEntries.Contains(binding.EntryId))) continue;
            if (matches.Count() == 1)
            {
                var entry = matches.First();
                if (protectedEntries.Contains(entry.Id) || binding is not null && binding.EntryId != entry.Id) continue;
                ranks.Add(slot.Position, entry.Position);
            }
            else if (!matches.Any() && before[slot.ExternalId].Count() == 1)
            {
                // A missing projection is insufficient. The same occurrence
                // must have belonged to the last acknowledged membership.
                var old = before[slot.ExternalId].First();
                if (old.Identity != item.Identity || binding is not null && byEntry.ContainsKey(binding.EntryId)
                    || old.DestinationBinding is { } saved
                    && (!saved.BelongsTo(link) || protectedEntries.Contains(saved.EntryId) || byEntry.ContainsKey(saved.EntryId))
                    || link.Service == "youtube" && old.RemoteItemId != slot.RemoteItemId) continue;
                removals.Add(slot.Position);
            }
        }
        // Different provider IDs may represent one repeated recording.
        foreach (var group in ranks.ToLookup(pair => pair.Value).Where(group => group.Count() > 1))
            foreach (var pair in group) ranks.Remove(pair.Key);
        return Arrange(snapshot.Tracks.Count, ranks, removals, allowMoves, link.Service == "spotify" ? 100 : 25);
    }

    internal static (List<int> Positions, bool Deferred) FindRepeatedYouTubeRemovals(ServicePlaylistMapping link,
        PlaylistRemoteSnapshot snapshot, IReadOnlyList<PlaylistSyncItem> previous, IReadOnlyList<PlaylistSyncItem> observed,
        IReadOnlyList<PlaylistEntry> local, IReadOnlySet<Guid> protectedEntries, bool canWrite)
    {
        var byVideo = snapshot.Tracks.ToLookup(slot => slot.ExternalId, StringComparer.Ordinal);
        if (snapshot.UnavailableItemCount == 0 && !byVideo.Any(group => group.Count() > 1)) return ([], false);

        var localIds = local.Select(entry => entry.Id).ToHashSet();
        var protectedTracks = local.Where(entry => protectedEntries.Contains(entry.Id))
            .Select(entry => entry.TrackId).OfType<Guid>().ToHashSet();
        var oldByVideo = previous.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var oldById = previous.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var oldByEntry = previous.ToLookup(item => item.DestinationBinding?.EntryId);
        var currentById = observed.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var currentByEntry = observed.ToLookup(item => item.DestinationBinding?.EntryId);
        var slotsById = snapshot.Tracks.ToLookup(slot => slot.RemoteItemId, StringComparer.Ordinal);
        var allSlotsIdentified = snapshot.Tracks.All(slot => PlaylistSyncCoordinator.IsStableYouTubeItemId(slot.RemoteItemId)
            && slotsById[slot.RemoteItemId].Count() == 1);
        var removals = new List<int>();
        var deferred = false;
        foreach (var old in previous)
        {
            if (old is not { Service: "youtube", ExternalId: { } video, DestinationBinding: { } binding }
                || !binding.BelongsTo(link) || localIds.Contains(binding.EntryId)) continue;

            var slots = slotsById[old.RemoteItemId];
            if (byVideo[video].Count() < 2)
            {
                // An unavailable copy can keep its playlist item ID while
                // hiding the video ID that identified it as a repeat.
                deferred |= oldByVideo[video].Count() > 1 && PlaylistSyncCoordinator.IsStableYouTubeItemId(old.RemoteItemId)
                    && slots.Any(slot => !slot.IsAvailable && (slot.ExternalId == video
                        || PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId)));
                continue;
            }
            // A stable item ID missing from a fully identified snapshot
            // means the acknowledged copy already left the provider playlist.
            if (allSlotsIdentified && PlaylistSyncCoordinator.IsStableYouTubeItemId(old.RemoteItemId) && !slots.Any()) continue;

            // A repeated video ID cannot identify a deletion target. Require
            // the same uniquely bound playlist item in both reads.
            if (canWrite && allSlotsIdentified && !protectedEntries.Contains(binding.EntryId) && old.TrackId is { } track
                && !protectedTracks.Contains(track)
                && PlaylistSyncCoordinator.IsStableYouTubeItemId(old.RemoteItemId)
                && oldById[old.RemoteItemId].Count() == 1 && oldByEntry[binding.EntryId].Count() == 1
                && slots.Take(2).ToArray() is [{ IsAvailable: true } slot] && slot.ExternalId == video
                && slot.ReadScope is not ({ Held: not null } or { DeferredSpotify: not null })
                && currentById[old.RemoteItemId].Take(2).ToArray() is [var current]
                && currentByEntry[binding.EntryId].Count() == 1 && current.DestinationBinding == binding
                && current.ReadScope is not ({ Held: not null } or { DeferredSpotify: not null })
                && PlaylistSyncMerge.MatchesYouTubeSlot(old, current))
                removals.Add(slot.Position);
            else deferred = true;
        }
        return (removals, deferred);
    }

    internal static PlaylistSlotPlan Arrange(int count, Dictionary<int, int> ranks, List<int> removals,
        bool allowMoves, int limit)
    {
        var edits = new List<PlaylistSlotEdit>();
        var order = Enumerable.Range(0, count).ToList();
        foreach (var position in removals.OrderDescending())
        {
            if (edits.Count == limit) return new(edits, [.. order], true);
            edits.Add(new(position, null));
            order.RemoveAt(position);
        }
        if (!allowMoves || ranks.Count < 2) return new(edits, [.. order], false);
        var sorted = ranks.OrderBy(pair => pair.Value).Select(pair => pair.Key).GetEnumerator();
        var target = order.Select(slot => ranks.ContainsKey(slot) && sorted.MoveNext() ? sorted.Current : slot).ToArray();
        if (order.SequenceEqual(target)) return new(edits, target, false);

        // A pinned occurrence is always an anchor. Within each gap, keep the
        // longest subsequence already in order so a rotation needs one move.
        var anchors = Anchors(order, target, ranks);
        for (var index = target.Length - 1; index >= 0; index--)
        {
            var slot = target[index];
            if (anchors.Contains(slot)) continue;
            var from = order.IndexOf(slot);
            var to = index + 1 == target.Length ? order.Count : order.IndexOf(target[index + 1]);
            if (from < to) to--;
            if (from == to) continue;
            if (edits.Count == limit) return new(edits, [.. order], true);
            order.RemoveAt(from);
            order.Insert(to, slot);
            edits.Add(new(from, to));
        }
        return new(edits, [.. order], false);
    }

    private static HashSet<int> Anchors(List<int> order, int[] target, Dictionary<int, int> ranks)
    {
        var positions = order.Select((slot, index) => (slot, index)).ToDictionary(pair => pair.slot, pair => pair.index);
        var anchors = new HashSet<int>();
        var predecessor = new int[target.Length];
        var tails = new List<int>();
        for (int start = 0, end = 0; end <= target.Length; end++)
        {
            if (end < target.Length && ranks.ContainsKey(target[end])) continue;
            if (end < target.Length) anchors.Add(target[end]);
            tails.Clear();
            for (var i = start; i < end; i++)
            {
                var position = positions[target[i]];
                if (position < start || position >= end) continue;
                var index = ~tails.BinarySearch(position);
                predecessor[position] = index == 0 ? -1 : tails[index - 1];
                if (index == tails.Count) tails.Add(position);
                else tails[index] = position;
            }
            for (var p = tails.Count == 0 ? -1 : tails[^1]; p >= 0; p = predecessor[p]) anchors.Add(order[p]);
            start = end + 1;
        }
        return anchors;
    }
}
