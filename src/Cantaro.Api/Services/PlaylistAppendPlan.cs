using System.Globalization;
using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

// An append intent records the complete original membership, including opaque slots.
internal static class PlaylistAppendPlan
{
    internal static PlaylistSyncBaseline Prepare(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistRemoteSnapshot before, long revision, List<PlaylistSyncItem> additions, bool youtubeBatch = false,
        PlaylistSyncBaseline? prior = null, int? insertAt = null)
    {
        if (revision < 0 || !ValidSnapshot(link, account, before)
            || link.PendingWriteJson != prior?.Serialize()
            || !ValidAdditions(link, account, additions, before.Tracks.Select(item => item.ExternalId)))
            throw PlaylistWritePreflight.RemoteChanged();

        PlaylistAppliedEdits? previous = null;
        if (prior is not null)
        {
            if (prior.TrackWrite is not { Edit: { } edits, Append: null, SpotifyCheckpoint: null, Completed: false } write
                || prior.ProviderRevision is null || edits.Completed != edits.Steps.Length
                || !ValidAdditions(link, account, additions, write.Before))
                throw PlaylistWritePreflight.RemoteChanged();
            previous = new(prior.ProviderRevision, write.Before, write.Unavailable, edits);
        }
        var original = before.Tracks.Select(item => item.ExternalId).ToArray();
        var unavailable = before.Tracks.Where(item => !item.IsAvailable).ToArray();
        if (!ValidPosition(link.Service, insertAt, original, unavailable.Length))
            throw PlaylistWritePreflight.RemoteChanged();
        return new(additions, before.Revision)
        {
            TrackWrite = new PlaylistTrackWrite(original, Target(original, additions, insertAt),
                unavailable.Select(item => item.ExternalId).ToArray())
            {
                Append = new(account, link.Id, link.ServicePlaylistId, revision,
                    before.Tracks.Select(item => item.RemoteItemId).ToArray(),
                    unavailable.Select(item => item.Position).ToArray())
                {
                    PriorEdits = previous,
                    InsertAt = insertAt,
                    InsertedItemIds = link.Service == "youtube" && (youtubeBatch || additions.Count > 1) ? [] : null
                }
            }
        };
    }

    internal static PlaylistSyncBaseline? Verify(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistSyncBaseline before, PlaylistSyncBaseline pending, PlaylistRemoteSnapshot after)
    {
        if (pending.TrackWrite is not { Append: { } append } write || append.MappingId != link.Id
            || append.Account != account || append.PlaylistId != link.ServicePlaylistId
            || write.Completed || write.Edit is not null || write.SpotifyCheckpoint is not null || append.LocalRevision < 0
            || before.Items is null
            || string.IsNullOrWhiteSpace(pending.ProviderRevision)
            || write.Before is null || write.Target is null || write.Unavailable is null || pending.Items is null
            || append.SlotIds is null || append.UnavailablePositions is null
            || !ValidSnapshot(link, account, after)
            || !ValidAdditions(link, account, pending.Items, write.Before)
            || !ValidPosition(link.Service, append.InsertAt, write.Before, write.Unavailable.Length)
            || !write.Target.SequenceEqual(Target(write.Before, pending.Items, append.InsertAt))
            || !ValidOriginal(link.Service, write, append.SlotIds, append.UnavailablePositions)
            || !ValidConfirmation(link.Service, pending, append)) return null;

        if (append.PriorEdits is { } prior)
        {
            if (prior.Edit is null || prior.Before is null || prior.Unavailable is null
                || link.Service == "spotify" && (prior.Edit.LastRevision != pending.ProviderRevision
                    || prior.Revision == pending.ProviderRevision)
                || !ValidAdditions(link, account, pending.Items, prior.Before)) return null;
            var original = new PlaylistSyncBaseline([], prior.Revision)
            {
                TrackWrite = new(prior.Before, write.Before, prior.Unavailable) { Edit = prior.Edit }
            };
            var edited = PlaylistEditCheckpoint.Verify(link, account, before, original, after, append);
            if (edited is null) return null;
            before = edited with { ProviderRevision = pending.ProviderRevision };
        }
        else if (pending.ProviderRevision != before.ProviderRevision) return null;

        // A non-tail insertion needs a one-to-one mapping from provider
        // positions to receipts. A hidden or deferred slot can break it.
        if (append.InsertAt is not null && !before.Items.Select(item => item.ExternalId).SequenceEqual(write.Before))
            return null;

        // Even a rejection can arrive after a mutation reached the provider.
        // Only a rejection plus an unchanged original permits a fresh plan.
        if (append.Rejected && append.InsertedItemIds is not { Length: > 0 }
            && pending.ProviderRevision == after.Revision
            && write.Before.SequenceEqual(after.Tracks.Select(slot => slot.ExternalId))
            && append.SlotIds.SequenceEqual(after.Tracks.Select(slot => slot.RemoteItemId))
            && append.UnavailablePositions.SequenceEqual(after.Tracks.Where(slot => !slot.IsAvailable).Select(slot => slot.Position)))
            return before;

        var observed = link.Service == "youtube"
            ? VerifyYouTube(pending, write, append, after)
            : VerifySpotify(pending, write, append, after);
        if (observed is null) return null;

        var added = pending.Items.Zip(observed,
            (item, slot) => item with { RemoteItemId = slot.RemoteItemId });
        var accepted = before.Items.ToList();
        accepted.InsertRange(append.InsertAt ?? accepted.Count, added);
        if (link.Service == "youtube" && pending.YouTubeLocalOrder is { } localOrder)
        {
            // Attribute only our insertions. Leave independent additions to
            // the next read and unpositioned unavailable receipts in place.
            if (observed.Where((slot, index) => slot.Position != write.Before.Length + index).Any())
            {
                var positions = after.Tracks.ToDictionary(slot => slot.RemoteItemId!, slot => slot.Position);
                bool HasPosition(PlaylistSyncItem item) => item.RemoteItemId is { } id && positions.ContainsKey(id);
                var positioned = new Queue<PlaylistSyncItem>(accepted.Where(HasPosition)
                    .OrderBy(item => positions[item.RemoteItemId!]));
                accepted = accepted.Select(item => HasPosition(item) ? positioned.Dequeue() : item).ToList();
            }

            // Recovery may still have a deferred user move. Keep its saved
            // comparison until the owner or the normal recovery path resolves it.
            if (before.YouTubeRecovery == YouTubeRecoveryMode.None)
            {
                var videos = accepted.Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
                var local = localOrder.Where(videos.Contains).ToArray();
                var shared = local.ToHashSet(StringComparer.Ordinal);
                var remote = accepted.Select(item => item.ExternalId).OfType<string>().Where(shared.Contains);
                before = before with { YouTubeLocalOrder = local.SequenceEqual(remote) ? null : local };
            }
        }
        return before with { Items = accepted, ProviderRevision = after.Revision };
    }

    private static bool ValidPosition(string service, int? position, string[] original, int unavailable)
        => position is null || service == "spotify" && (uint)position.Value < original.Length && unavailable == 0
            && original.Distinct(StringComparer.Ordinal).Count() == original.Length;

    private static string[] Target(string[] original, List<PlaylistSyncItem> additions, int? insertAt)
    {
        var start = insertAt ?? original.Length;
        return [.. original.AsSpan(0, start), .. additions.Select(item => item.ExternalId!), .. original.AsSpan(start)];
    }

    private static List<PlaylistRemoteTrack>? VerifyYouTube(PlaylistSyncBaseline pending, PlaylistTrackWrite write,
        PlaylistAppendCheckpoint append, PlaylistRemoteSnapshot after)
    {
        var originalIds = append.SlotIds.ToHashSet(StringComparer.Ordinal);
        var confirmed = append.InsertedItemIds ?? (append.Confirmation is { } id ? [id] : []);
        // A crash between requests leaves an exact confirmed prefix. Even if
        // a later song appeared independently, Cantaro never sent it.
        var requestedCount = append.BetweenInserts ? confirmed.Length : pending.Items.Count;
        var requestedIds = pending.Items.Take(requestedCount).Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
        var originalPosition = 0;
        var independentAddition = false;
        foreach (var slot in after.Tracks)
        {
            if (!originalIds.Contains(slot.RemoteItemId))
            {
                if (PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId)) return null;
                independentAddition |= !requestedIds.Contains(slot.ExternalId);
                continue;
            }

            // An old video can lose its visible ID, while its playlist item still identifies it.
            if (slot.RemoteItemId != append.SlotIds[originalPosition]
                || slot.ExternalId != write.Before[originalPosition]
                && !PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId)) return null;
            originalPosition++;
        }
        if (originalPosition != write.Before.Length) return null;

        var matches = after.Tracks.ToLookup(slot => slot.ExternalId, StringComparer.Ordinal);
        var observed = new List<PlaylistRemoteTrack>(requestedCount);
        for (var index = 0; index < requestedCount; index++)
        {
            var candidates = matches[pending.Items[index].ExternalId!];
            // A phone can add the same video at the same time. Attribute
            // only the returned item ID and leave other copies for the merge.
            // Without a reply the video must still identify a single slot.
            if (index < confirmed.Length)
                candidates = candidates.Where(slot => slot.RemoteItemId == confirmed[index]);
            if (!candidates.Any())
            {
                if (index < confirmed.Length) return null;
                continue;
            }
            // The writer checkpoints each reply before the next request can be sent.
            if (index != observed.Count || index > confirmed.Length
                || candidates.Take(2).ToArray() is not [var slot] || !slot.IsAvailable
                || originalIds.Contains(slot.RemoteItemId)) return null;
            var insertionPosition = write.Before.Length + index;
            if (index >= confirmed.Length && slot.Position < insertionPosition) return null;
            // Only a returned playlist item ID proves a non-tail insertion.
            // Lost replies and older positional writes retain their original checks.
            if (!independentAddition && slot.Position != insertionPosition
                && (index >= confirmed.Length || pending.YouTubeLocalOrder is null)) return null;
            observed.Add(slot);
        }

        // An absent next item after a timeout may still appear on a later read.
        if (observed.Count == 0
            || observed.Count == confirmed.Length && observed.Count < requestedCount && !append.Rejected) return null;
        return observed;
    }

    private static List<PlaylistRemoteTrack>? VerifySpotify(PlaylistSyncBaseline pending, PlaylistTrackWrite write,
        PlaylistAppendCheckpoint append, PlaylistRemoteSnapshot after)
    {
        if (pending.ProviderRevision == after.Revision) return null;

        var expectedIds = write.Target.ToHashSet(StringComparer.Ordinal);
        var independentAddition = false;
        var position = 0;
        var start = append.InsertAt ?? write.Before.Length;
        var observed = new List<PlaylistRemoteTrack>(pending.Items.Count);
        foreach (var slot in after.Tracks)
        {
            var opaque = PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId);
            if (!opaque && !expectedIds.Contains(slot.ExternalId))
            {
                independentAddition = true;
                continue;
            }
            if (position == write.Target.Length) return null;

            var expectedId = write.Target[position];
            if (position < start || position >= start + pending.Items.Count)
            {
                var previous = position < start ? position : position - pending.Items.Count;
                // Spotify regenerates opaque placeholders from the current position.
                if (slot.ExternalId != expectedId && !(opaque && PlaylistSyncCoordinator.IsOpaqueUnavailableId(expectedId))
                    || slot.RemoteItemId != append.SlotIds[previous]
                    || slot.IsAvailable != (Array.BinarySearch(append.UnavailablePositions, previous) < 0)) return null;
            }
            else
            {
                if (slot.ExternalId != expectedId || !slot.IsAvailable) return null;
                observed.Add(slot);
            }
            position++;
        }

        if (position != write.Target.Length
            || append.Confirmation is { } snapshot && snapshot != after.Revision && !independentAddition) return null;
        return observed;
    }

    internal static bool ValidSnapshot(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
        => snapshot.IsComplete && snapshot.Id == link.ServicePlaylistId && !string.IsNullOrWhiteSpace(snapshot.Revision)
            && (snapshot.CapturedAccount is not { } captured || captured.Context == account
                && captured.Service == link.Service && captured.ExternalAccountId == account.ExpectedExternalAccountId)
            && snapshot.Tracks is { } tracks && (link.Service != "youtube" || HasStableSlots(tracks.Select(slot => slot?.RemoteItemId)))
            && !tracks.Where((slot, position) => slot is null || slot.Position != position
                || !ValidSlotId(link.Service, slot.ExternalId, slot.RemoteItemId, position, slot.IsAvailable)).Any()
            && tracks.Count(slot => !slot.IsAvailable) == snapshot.UnavailableItemCount;

    internal static bool ValidOriginal(string service, PlaylistTrackWrite write, string?[] slotIds, int[] unavailablePositions)
    {
        if (write.Before.Length != slotIds.Length || write.Unavailable.Length != unavailablePositions.Length
            || service == "youtube" && !HasStableSlots(slotIds)) return false;

        var nextUnavailable = 0;
        for (var position = 0; position < write.Before.Length; position++)
        {
            var unavailable = nextUnavailable < unavailablePositions.Length
                && unavailablePositions[nextUnavailable] == position;
            var id = write.Before[position];
            if (!ValidSlotId(service, id, slotIds[position], position, !unavailable)) return false;
            if (!unavailable) continue;
            if (write.Unavailable[nextUnavailable] != id) return false;
            nextUnavailable++;
        }
        return nextUnavailable == unavailablePositions.Length;
    }

    private static bool ValidSlotId(string service, string? externalId, string? slotId, int position, bool available)
        => !string.IsNullOrWhiteSpace(externalId)
            && (!PlaylistSyncCoordinator.IsOpaqueUnavailableId(externalId) || !available
                && externalId == $"!unavailable:{(service == "youtube" ? slotId : position.ToString(CultureInfo.InvariantCulture))}");

    private static bool ValidConfirmation(string service, PlaylistSyncBaseline pending, PlaylistAppendCheckpoint append)
    {
        if (append.BetweenInserts && (append.Rejected || append.InsertedItemIds is not { Length: > 0 } prefix
            || prefix.Length >= pending.Items.Count)) return false;
        if (append.InsertedItemIds is { } inserted)
            return service == "youtube" && append.Confirmation is null && inserted.Length <= pending.Items.Count
                && HasStableSlots(append.SlotIds.Concat(inserted));
        if (service == "youtube" && pending.Items.Count != 1) return false;
        return append.Confirmation is not { } confirmation || !append.Rejected && !string.IsNullOrWhiteSpace(confirmation)
            && (service == "youtube"
                ? PlaylistSyncCoordinator.IsStableYouTubeItemId(confirmation) && !append.SlotIds.Contains(confirmation, StringComparer.Ordinal)
                : confirmation != pending.ProviderRevision);
    }

    private static bool ValidAdditions(ServicePlaylistMapping link, PlatformAccountContext account,
        List<PlaylistSyncItem> additions, IEnumerable<string> before)
    {
        if (account.UserId != link.UserId || account.ConnectedServiceAccountId != link.ConnectedServiceAccountId
            || string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
            || account.ExpectedExternalAccountId != link.ExternalAccountId || link.State != "active"
            || link.SyncMode is not ("bidirectional" or "from_cantaro")
            || additions.Count is < 1 or > 100 || link.Service == "youtube" && additions.Count > IYouTubeAppendBatchWriter.BatchSize
            || link.Service is not ("spotify" or "youtube")) return false;
        var seen = before.ToHashSet(StringComparer.Ordinal);
        var entries = new HashSet<Guid>();
        return additions.All(item => item is { TrackId: { } track, ExternalId: { } id, DestinationBinding: { } binding }
            && track != Guid.Empty && !string.IsNullOrWhiteSpace(id)
            && !PlaylistSyncCoordinator.IsOpaqueUnavailableId(id) && seen.Add(id)
            && item.Service == link.Service && binding.BelongsTo(link) && entries.Add(binding.EntryId));
    }

    private static bool HasStableSlots(IEnumerable<string?> slots)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return slots.All(id => PlaylistSyncCoordinator.IsStableYouTubeItemId(id) && ids.Add(id!));
    }
}
