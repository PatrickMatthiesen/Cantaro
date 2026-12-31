using System.Text.Json.Serialization;
using Cantaro.Api.Models;
using Cantaro.Api.Services.Spotify;

namespace Cantaro.Api.Services;

// An append can follow a completed edit without a second full playlist
// read. The append's original slots are the edit's projected result. Retain
// the earlier proof until the complete playlist verifies both operations.
internal sealed record PlaylistAppliedEdits(string Revision, string[] Before, string[] Unavailable,
    PlaylistEditCheckpoint Edit);

// Edits are never replayed from this record. A new complete read first
// identifies what actually happened, then a fresh plan uses current positions.
internal sealed record PlaylistEditCheckpoint(PlatformAccountContext Account, Guid MappingId, string PlaylistId,
    string?[] SlotIds, int[] UnavailablePositions, PlaylistSlotEdit[] Steps, int Completed = 0, string? LastRevision = null)
{
    // Older Spotify intents used a separate request for every move.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SpotifyRangeMoves { get; init; }

    internal static PlaylistSyncBaseline Prepare(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistRemoteSnapshot snapshot, PlaylistSlotPlan plan)
    {
        if (link.PendingWriteJson is not null || !PlaylistAppendPlan.ValidSnapshot(link, account, snapshot)
            || PlaylistReceiptStore.Header(link)?.ProviderRevision != snapshot.Revision
            || !PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, link.Service))
            throw PlaylistWritePreflight.RemoteChanged();

        var original = snapshot.Tracks.Select(slot => slot.ExternalId).ToArray();
        var unavailable = snapshot.Tracks.Where(slot => !slot.IsAvailable).ToArray();
        return new([], snapshot.Revision)
        {
            TrackWrite = new(original, plan.Order.Select(index => original[index]).ToArray(),
                unavailable.Select(slot => slot.ExternalId).ToArray())
            {
                Edit = new(account, link.Id, link.ServicePlaylistId, snapshot.Tracks.Select(slot => slot.RemoteItemId).ToArray(),
                    unavailable.Select(slot => slot.Position).ToArray(), [.. plan.Edits])
                {
                    SpotifyRangeMoves = link.Service == "spotify"
                }
            }
        };
    }

    internal static PlaylistSyncBaseline? Verify(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistSyncBaseline before, PlaylistSyncBaseline pending, PlaylistRemoteSnapshot actual,
        PlaylistAppendCheckpoint? followUp = null)
    {
        if (pending.TrackWrite is not { Edit: { } edit } write
            || ConfirmedOrder(link, account, before.ProviderRevision, pending, actual, followUp) is not { } confirmed)
            return null;
        return edit.Project(before, write.Before, confirmed, actual.Revision);
    }

    internal bool ShowsOriginalYouTubeSlots(PlaylistTrackWrite write, PlaylistRemoteSnapshot actual)
        => SlotIds is not null && SlotIds.Length == write.Before.Length && actual.Tracks.Count >= SlotIds.Length
            && Matches("youtube", write.Before, Enumerable.Range(0, SlotIds.Length).ToList(), actual);

    internal static bool MatchesCompletedEdit(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistSyncBaseline pending, PlaylistRemoteSnapshot actual)
        => pending.TrackWrite?.Edit is { Steps: { } steps } edit && edit.Completed == steps.Length
            && ConfirmedOrder(link, account, PlaylistReceiptStore.Header(link)?.ProviderRevision,
                pending, actual, null) is not null;

    private static int[]? ConfirmedOrder(ServicePlaylistMapping link, PlatformAccountContext account,
        string? beforeRevision, PlaylistSyncBaseline pending, PlaylistRemoteSnapshot actual,
        PlaylistAppendCheckpoint? followUp)
    {
        if (pending.TrackWrite is not { Edit: { } edit, Append: null, SpotifyCheckpoint: null, Completed: false } write
            || edit.MappingId != link.Id || edit.Account != account || edit.PlaylistId != link.ServicePlaylistId
            || account.ExpectedExternalAccountId != link.ExternalAccountId || string.IsNullOrEmpty(link.ExternalAccountId)
            || !PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, link.Service)
            || pending.ProviderRevision != beforeRevision || string.IsNullOrWhiteSpace(pending.ProviderRevision)
            || write.Before is null || write.Target is null || write.Unavailable is null || edit.SlotIds is null
            || edit.UnavailablePositions is null || edit.Steps is not { Length: > 0 } steps
            || steps.Length > (link.Service == "youtube" ? 25 : 100) || (uint)edit.Completed > steps.Length
            || !PlaylistAppendPlan.ValidSnapshot(link, account, actual)
            || !PlaylistAppendPlan.ValidOriginal(link.Service, write, edit.SlotIds, edit.UnavailablePositions)) return null;

        var order = Enumerable.Range(0, write.Before.Length).ToList();
        var lastPossible = edit.Completed;
        if (edit.SpotifyRangeMoves)
        {
            if (link.Service != "spotify" || SpotifyPlaylistWriter.PlanSlotBatches(write.Before, steps,
                    index => Array.BinarySearch(edit.UnavailablePositions, index) >= 0) is not { } batches)
                return null;

            if (edit.Completed > 0 && (!batches.Any(batch => batch.End == edit.Completed)
                    || string.IsNullOrWhiteSpace(edit.LastRevision) || edit.LastRevision == pending.ProviderRevision
                    || actual.Revision == pending.ProviderRevision)
                || edit.Completed == 0 && edit.LastRevision is not null)
                return null;

            // A new revision can appear before its items. When a reply was lost,
            // only the next full request can prove the new order. Accepting the
            // old prefix would let the next plan repeat a positional move.
            if (actual.Revision != (edit.LastRevision ?? pending.ProviderRevision))
                lastPossible = batches.FirstOrDefault(batch => batch.End > edit.Completed)?.End ?? edit.Completed;
        }
        else if (lastPossible < steps.Length)
        {
            // Legacy Spotify requests could group consecutive deletions.
            if (link.Service == "spotify" && steps[lastPossible]?.MoveTo is null)
                while (lastPossible < steps.Length && steps[lastPossible]?.MoveTo is null) lastPossible++;
            else lastPossible++;
        }
        int[]? confirmed = null;
        for (var i = 0; i <= steps.Length; i++)
        {
            // Extra items can explain the revision change independently.
            // Matches still requires every old slot in its confirmed order.
            if ((i == lastPossible || i == edit.Completed && (!edit.SpotifyRangeMoves || actual.Tracks.Count > order.Count))
                && edit.Matches(link.Service, write.Before, order, actual))
                confirmed = [.. order];
            if (i == steps.Length) break;
            var step = steps[i];
            if (step is null || (uint)step.Position >= order.Count) return null;
            var slot = order[step.Position];
            if (Array.BinarySearch(edit.UnavailablePositions, slot) >= 0) return null;
            order.RemoveAt(step.Position);
            if (step.MoveTo is { } destination)
            {
                if ((uint)destination > order.Count || destination == step.Position) return null;
                order.Insert(destination, slot);
            }
        }
        if (confirmed is null) return null;
        if (followUp is null)
        {
            if (!write.Target.SequenceEqual(order.Select(index => write.Before[index]))) return null;
        }
        else
        {
            if (edit.Completed != steps.Length || write.Target.Length != order.Count
                || !followUp.SlotIds.SequenceEqual(order.Select(index => edit.SlotIds[index]))) return null;
            var unavailable = edit.UnavailablePositions.ToHashSet();
            if (!followUp.UnavailablePositions.SequenceEqual(
                Enumerable.Range(0, order.Count).Where(i => unavailable.Contains(order[i])))) return null;
            for (var i = 0; i < order.Count; i++)
                if (write.Target[i] != ProjectedId(link.Service, write.Before[order[i]], i)) return null;
        }
        return confirmed;
    }

    internal static string ProjectedId(string service, string externalId, int position)
        => service == "spotify" && PlaylistSyncCoordinator.IsOpaqueUnavailableId(externalId)
            ? FormattableString.Invariant($"!unavailable:{position}") : externalId;

    private bool Matches(string service, string[] original, List<int> order, PlaylistRemoteSnapshot actual)
    {
        var youtube = service == "youtube";
        var known = (youtube ? SlotIds : original).ToHashSet(StringComparer.Ordinal);
        var position = 0;
        foreach (var slot in actual.Tracks)
        {
            // A phone can add an independent slot between our write and read.
            var opaque = PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId);
            if (!known.Contains(youtube ? slot.RemoteItemId : slot.ExternalId) && (youtube || !opaque)) continue;
            if (position == order.Count) return false;
            var index = order[position++];
            if (youtube)
            {
                if (slot.RemoteItemId != SlotIds[index] || slot.ExternalId != original[index]
                    && slot.IsAvailable && !PlaylistSyncCoordinator.IsOpaqueUnavailableId(original[index])) return false;
            }
            else if (slot.ExternalId != original[index] && !(opaque && PlaylistSyncCoordinator.IsOpaqueUnavailableId(original[index])))
                return false;
        }
        return position == order.Count;
    }

    private PlaylistSyncBaseline Project(PlaylistSyncBaseline before, string[] original, int[] confirmed, string? revision)
    {
        // A hidden receipt can have no readable slot on this round. Leave it
        // in place and permute only occurrences with a proven correspondence.
        var bySlot = new Dictionary<string, int>(StringComparer.Ordinal);
        var byId = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (var i = 0; i < before.Items.Count; i++)
        {
            var item = before.Items[i];
            if (item.RemoteItemId is { } slot) bySlot.Add(slot, i);
            else if (item.ExternalId is { } id)
            {
                if (!byId.TryGetValue(id, out var queue)) byId[id] = queue = new();
                queue.Enqueue(i);
            }
        }
        var receipts = new Dictionary<int, int>();
        for (var i = 0; i < original.Length; i++)
            if (SlotIds[i] is { } slot && bySlot.TryGetValue(slot, out var index)
                || byId.TryGetValue(original[i], out var queue) && queue.TryDequeue(out index))
                receipts.Add(i, index);
        var represented = receipts.Values.ToHashSet();
        var reordered = confirmed.Where(receipts.ContainsKey).Select(i => receipts[i]).ToArray();
        var retained = reordered.ToHashSet();
        var result = new List<PlaylistSyncItem>(before.Items.Count);
        var next = 0;
        for (var i = 0; i < before.Items.Count; i++)
            if (!represented.Contains(i)) result.Add(before.Items[i]);
            else if (retained.Contains(i)) result.Add(before.Items[reordered[next++]]);
        return before with { Items = result, ProviderRevision = revision };
    }
}
