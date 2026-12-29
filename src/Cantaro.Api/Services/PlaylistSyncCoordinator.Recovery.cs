using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    // A worker can record a match without attaching it while another row owns
    // the recording. A later read can finish the attachment without replacing
    // the original entry if that collision has since been resolved.
    private async Task ResumeProtectedMatchesAsync(Playlist playlist, ServicePlaylistMapping link,
        PlaylistRemoteSnapshot snapshot, HashSet<Guid> guarded, CancellationToken ct)
    {
        var matches = snapshot.Tracks.Where(item => item.IsAvailable && item.TrackId is not null
                && item.ObservationId is { } id && guarded.Contains(id))
            .ToLookup(item => item.ObservationId!.Value);
        if (matches.Count == 0) return;
        var ids = matches.Select(group => group.Key).ToArray();
        var rows = await db.PlaylistEntries.Include(entry => entry.TrackObservation).ThenInclude(item => item!.ProviderCatalogItem)
            .Where(entry => entry.PlaylistId == playlist.Id && entry.OwnerUserId == playlist.UserId
                && entry.TrackId == null && entry.TrackObservationId != null && ids.Contains(entry.TrackObservationId.Value))
            .ToListAsync(ct);
        if (rows.Count == 0) return;

        // A second video can now own the same recording even after the local
        // collision disappears. Count every slot before attaching any matches.
        if (snapshot.Id != link.ServicePlaylistId || !HasUniqueYouTubeSlots(snapshot))
            throw PlaylistCanonicalReconciliationService.RecoveryConflict();
        var remoteRecordings = snapshot.Tracks.ToLookup(item => item.TrackId);
        var videos = snapshot.Tracks.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var recordings = await db.PlaylistEntries.Where(entry => entry.PlaylistId == playlist.Id && entry.TrackId != null)
            .Select(entry => entry.TrackId!.Value).ToHashSetAsync(ct);
        var mappings = await db.ServicePlaylistMappings.AsNoTracking().Where(item => item.PlaylistId == playlist.Id
            && item.UserId == playlist.UserId && item.MatchingProgressJson != null).ToListAsync(ct);
        var choices = mappings.Select(item => (Link: item, Progress: PlaylistMatchingProgress.Read(item.MatchingProgressJson))).ToList();
        var associations = new ProviderRecordingAssociations(db);
        foreach (var row in rows)
        {
            if (row.TrackObservation is not { SourceType: "youtube", TrackId: { } recording } observation
                || matches[observation.Id].Take(2).ToArray() is not [var match]
                || match.ExternalId != observation.ExternalId || match.TrackId != recording
                || remoteRecordings[recording].Count() != 1 || videos[match.ExternalId].Count() != 1
                || match.ReadScope is not null || match.DestinationBinding is not null
                || !recordings.Add(recording)
                || choices.Any(choice => choice.Progress.TryGetValue(row.Id, out var saved)
                    && saved.ManualConfirmation && saved.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
                    && saved.Scope == PlaylistMatchingProgress.ScopeFor(choice.Link, row))
                || !await associations.CanReuseObservationResultAsync(observation, playlist.UserId, ct))
                throw PlaylistCanonicalReconciliationService.RecoveryConflict();
        }
        foreach (var row in rows) row.TrackId = row.TrackObservation!.TrackId;
        playlist.SyncRevision++;
        await db.SaveChangesAsync(ct);
    }

    private static bool HasUniqueYouTubeSlots(PlaylistRemoteSnapshot snapshot)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return snapshot.Tracks.All(slot => IsStableYouTubeItemId(slot.RemoteItemId) && ids.Add(slot.RemoteItemId!));
    }

    private static bool SupportsYouTubeRecovery(Playlist playlist, ServicePlaylistMapping link)
        => !playlist.AllowDuplicateTracks && link is { Service: "youtube", State: "active", SyncMode: "bidirectional" };

    private async Task<(bool Accepted, PlaylistSyncItem? MissingReference)> CheckLegacyYouTubeAdditionsAsync(
        Playlist playlist, ServicePlaylistMapping link, PlaylistSyncBaseline? baseline,
        PlaylistSyncBaseline pending, PlaylistRemoteSnapshot snapshot, CancellationToken ct)
    {
        if (!SupportsYouTubeRecovery(playlist, link)
            || baseline is not { TrackWrite: null, OrderConflict: false, Items.Count: > 0 }
            || pending is not { TrackWrite: null, ProviderRevision: null }
            || !snapshot.IsComplete || snapshot.Id != link.ServicePlaylistId || snapshot.Tracks.Count <= baseline.Items.Count)
            return default;

        var pendingById = new Dictionary<string, PlaylistSyncItem>(StringComparer.Ordinal);
        foreach (var item in pending.Items)
            if (!IsLegacyReceipt(item) || !pendingById.TryAdd(item.ExternalId!, item)) return default;

        var originalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in baseline.Items)
            if (!IsLegacyReceipt(item) || !originalIds.Add(item.ExternalId!)
                || !pendingById.TryGetValue(item.ExternalId!, out var receipt) || receipt != item) return default;

        // Check the whole snapshot, including known unavailable videos. A new
        // readable slot must be independent of the interrupted write.
        var observedIds = new HashSet<string>(StringComparer.Ordinal);
        var observedOriginals = new List<string>();
        foreach (var slot in snapshot.Tracks)
        {
            var id = slot.ExternalId;
            if (IsOpaqueUnavailableId(id) || !observedIds.Add(id)) return default;
            if (originalIds.Contains(id))
                observedOriginals.Add(id);
            else if (!slot.IsAvailable || slot.ReadScope is not null || slot.DestinationBinding is not null
                || pendingById.ContainsKey(id)) return default;
        }
        if (observedOriginals.Count == 0
            || !observedOriginals.SequenceEqual(baseline.Items.Select(item => item.ExternalId!).Where(observedIds.Contains)))
            return default;
        if (observedOriginals.Count == baseline.Items.Count) return (true, null);
        if (observedOriginals.Count != baseline.Items.Count - 1
            || baseline.Items.Single(item => !observedIds.Contains(item.ExternalId!)) is not
                { TrackId: null, ObservationId: { } sourceId, ExternalId: { } videoId } missing)
            return default;

        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == playlist.Id && item.OwnerUserId == playlist.UserId
                && item.TrackObservationId == sourceId).Take(2).ToListAsync(ct);
        if (entries is not [{ TrackId: null, SourceService: "youtube", TrackObservation: { } source }]
            || source.OwnerUserId != playlist.UserId || source.SourceType != "youtube" || source.ExternalId != videoId
            || source is not { TrackId: null, InputKind: ObservationInputKind.Reference, MatchStatus: TrackMatchingStatuses.Pending,
                ProviderCatalogItemId: null, PrivateInputJson: null, MatchProvenanceJson: null, AcceptedCandidateId: null })
            return default;
        return (true, missing);

        static bool IsLegacyReceipt(PlaylistSyncItem item)
            => item is { Service: "youtube", ExternalId: { } id, RemoteItemId: null, DestinationBinding: null }
                && !IsOpaqueUnavailableId(id) && (item.TrackId is not null || item.ObservationId is not null);
    }

    // Only a scoped acknowledgement of the final request starts a visibility window.
    private static string? SpotifyConfirmationRevision(ServicePlaylistMapping link, PlaylistSyncBaseline pending)
    {
        if (pending.TrackWrite is not { Completed: false, SpotifyAcceptedAt: not null } write
            || string.IsNullOrWhiteSpace(pending.ProviderRevision)) return null;
        var revision = write switch
        {
            { SpotifyCheckpoint: { PreviousPrefix: null } batch, Append: null, Edit: null,
                SpotifyBatchInFlight: not true, SpotifyRequest: null }
                when batch.Offset == write.Target.Length && write.Unavailable.Length == 0
                    && Scoped(batch.Account, batch.MappingId, batch.PlaylistId) => batch.Revision,
            { Append: { Rejected: false } append, SpotifyCheckpoint: null, Edit: null }
                when Scoped(append.Account, append.MappingId, append.PlaylistId) => append.Confirmation,
            { Edit: { } edit, SpotifyCheckpoint: null, Append: null }
                when edit.Completed > 0 && edit.Completed == edit.Steps.Length
                    && Scoped(edit.Account, edit.MappingId, edit.PlaylistId) => edit.LastRevision,
            _ => null
        };
        return string.IsNullOrWhiteSpace(revision) || revision == pending.ProviderRevision ? null : revision;

        bool Scoped(PlatformAccountContext account, Guid mappingId, string playlistId)
            => mappingId == link.Id && playlistId == link.ServicePlaylistId
                && !string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
                && PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, "spotify");
    }

    private static bool SpotifyReadIsStale(PlaylistTrackWrite write, string previous, string successor,
        PlaylistRemoteSnapshot snapshot)
    {
        // The metadata can lag the item list, or vice versa. Wait only for
        // known versions and exact sequences. A different edit still goes
        // through the normal membership and checkpoint checks.
        var preceding = write.SpotifyCheckpoint?.BeforeFinalBatch;
        if (snapshot.Revision != previous && snapshot.Revision != successor && snapshot.Revision != preceding?.Revision)
            return false;
        var visible = snapshot.Tracks.Select(item => item.ExternalId);
        var target = write.Edit is null ? write.Target : write.Target.Select((id, position) =>
            PlaylistEditCheckpoint.ProjectedId("spotify", id, position));
        if (visible.SequenceEqual(target)) return snapshot.Revision != successor;
        return visible.SequenceEqual(write.Before)
            || preceding is not null && snapshot.UnavailableItemCount == 0
                && preceding.Offset >= 0
                && (preceding.Prefix is { } prefix ? prefix.Length == preceding.Offset : preceding.Offset < write.Target.Length)
                && visible.SequenceEqual(preceding.Prefix ?? write.Target.Take(preceding.Offset));
    }

    private static bool MatchesSpotifyCheckpoint(PlaylistTrackWrite write, ServicePlaylistMapping link,
        PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
        => write.SpotifyCheckpoint is { } checkpoint
            && write.SpotifyRequest is null
            && (write.SpotifyBatchInFlight == false
                || write.SpotifyBatchInFlight is null
                    && checkpoint.PreviousPrefix is null && checkpoint.Offset == write.Target.Length)
            && checkpoint.Account == account && !string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
            && checkpoint.MappingId == link.Id && checkpoint.PlaylistId == link.ServicePlaylistId
            && snapshot.IsComplete && snapshot.Id == checkpoint.PlaylistId
            && (snapshot.CapturedAccount is not { } captured || captured.Context == account
                && captured.Service == "spotify" && captured.ExternalAccountId == account.ExpectedExternalAccountId)
            && !string.IsNullOrWhiteSpace(checkpoint.Revision) && checkpoint.Revision == snapshot.Revision
            && checkpoint.Offset >= 0
            && (checkpoint.PreviousPrefix is { } prefix ? prefix.Length == checkpoint.Offset
                : checkpoint.Offset <= write.Target.Length)
            && snapshot.UnavailableItemCount == 0 && write.Unavailable.Length == 0
            && snapshot.Tracks.Count == checkpoint.Offset
            && snapshot.Tracks.All(item => item.IsAvailable && !IsOpaqueUnavailableId(item.ExternalId))
            && snapshot.Tracks.Select(item => item.ExternalId)
                .SequenceEqual(checkpoint.PreviousPrefix ?? write.Target.Take(checkpoint.Offset));

    private static PlaylistTrackWrite? ObserveSpotifyBatch(PlaylistSyncBaseline pending, ServicePlaylistMapping link,
        PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
    {
        if (pending.TrackWrite is not { SpotifyBatchInFlight: true, SpotifyRequest: { } request } write
            || snapshot.CapturedAccount is null || !PlaylistAppendPlan.ValidSnapshot(link, account, snapshot)
            || !PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, "spotify")
            || request.PreviousRevision != (write.SpotifyCheckpoint?.Revision ?? pending.ProviderRevision)
            || snapshot.Revision == request.PreviousRevision || snapshot.Revision == pending.ProviderRevision
            || (request.Replaces
                ? request.TargetOffset != Math.Min(write.Target.Length, ISpotifyPlaylistBatchWriter.BatchSize)
                : request.TargetOffset - (write.SpotifyCheckpoint?.Offset ?? write.Before.Length)
                    is < 1 or > ISpotifyPlaylistBatchWriter.BatchSize)
            || write.SpotifyCheckpoint is { } previous && (previous.Account != request.Account
                || previous.MappingId != request.MappingId || previous.PlaylistId != request.PlaylistId))
            return null;

        // A complete read under the pinned account can establish the exact
        // result of a PUT or POST. A previous version cannot release it.
        var observed = write with
        {
            SpotifyBatchInFlight = false,
            SpotifyRequest = null,
            SpotifyCheckpoint = new(request.Account, request.MappingId, request.PlaylistId, request.TargetOffset, snapshot.Revision!)
        };
        return MatchesSpotifyCheckpoint(observed, link, account, snapshot) ? observed : null;
    }

    private static (List<PlaylistSyncItem> Acknowledged, List<PlaylistSyncItem> Deferred, List<PlaylistSyncItem>? Positioned)
        DeferExpiredSpotifyMembership(List<PlaylistSyncItem> incoming)
    {
        var deferred = incoming.Select(item => item.ReadScope?.DeferredSpotify?.Receipt).OfType<PlaylistSyncItem>().ToList();
        if (deferred.Count == 0) return (incoming, deferred, null);
        var acknowledged = incoming.Select(item => item.ReadScope?.DeferredSpotify is { } occurrence
            ? occurrence.Receipt with { ReadScope = item.ReadScope } : item).ToList();
        return (acknowledged, deferred, acknowledged);
    }

    private static List<PlaylistSyncItem> RecoverCompletedYouTubeWrite(
        List<PlaylistSyncItem> pending, PlaylistTrackWrite write, List<PlaylistSyncItem>? previous, PlaylistRemoteSnapshot snapshot)
    {
        // Older receipts can include members excluded from the actual write.
        // Only the verified target acknowledges readable occurrences.
        var pendingById = pending.Where(item => item.ExternalId is not null)
            .GroupBy(item => item.ExternalId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<PlaylistSyncItem>(group), StringComparer.Ordinal);
        var attempted = new Queue<PlaylistSyncItem>();
        foreach (var id in write.Target)
            if (pendingById.TryGetValue(id, out var members) && members.TryDequeue(out var member))
                attempted.Enqueue(member);

        var readableCounts = write.Before.GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var targetIds = write.Target.ToHashSet(StringComparer.Ordinal);
        var unavailableCounts = write.Unavailable.Where(targetIds.Contains).GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var mixedProtected = new Dictionary<string, Queue<PlaylistSyncItem>>(StringComparer.Ordinal);
        var otherProtected = new List<PlaylistSyncItem>();
        foreach (var item in previous ?? [])
        {
            if (item.ExternalId is { } id && readableCounts.GetValueOrDefault(id) > 0)
            {
                readableCounts[id]--;
                continue;
            }
            if (item.ExternalId is { } protectedId && unavailableCounts.GetValueOrDefault(protectedId) > 0)
            {
                unavailableCounts[protectedId]--;
                if (!mixedProtected.TryGetValue(protectedId, out var occurrences))
                    mixedProtected.Add(protectedId, occurrences = new Queue<PlaylistSyncItem>());
                occurrences.Enqueue(item);
            }
            else otherProtected.Add(item);
        }

        // Place confirmed protected copies beside the target using the observed slots.
        // This keeps their occurrence numbers consistent without using the observed readable order.
        var acknowledged = new List<PlaylistSyncItem>();
        foreach (var slot in snapshot.Tracks)
        {
            if (slot.IsAvailable)
            {
                if (attempted.TryDequeue(out var member)) acknowledged.Add(member);
            }
            else if (mixedProtected.TryGetValue(slot.ExternalId, out var occurrences) && occurrences.TryDequeue(out var member))
                acknowledged.Add(member);
        }
        acknowledged.AddRange(attempted);
        foreach (var occurrences in mixedProtected.Values) acknowledged.AddRange(occurrences);
        return PlaylistSyncMerge.DeferMissing(otherProtected, acknowledged, true, _ => true, RemoteOccurrenceIdentity).Acknowledged;
    }

    private static bool IsCompatiblePartialWrite(IReadOnlyList<string> before, IReadOnlyList<string> target,
        IReadOnlyList<string> actual)
    {
        // A deletion phase can leave a subset of the original sequence. Resume
        // only if all retained occurrences are present in compatible order,
        // and there is evidence of both an applied and an outstanding deletion.
        // A missing retained track or an intermediate reorder could be an edit
        // after the write completed. Leave that state for review.
        if (actual.Count >= before.Count) return false;
        var desired = target.ToLookup(id => id, StringComparer.Ordinal);
        var observed = actual.ToLookup(id => id, StringComparer.Ordinal);
        var original = before.ToLookup(id => id, StringComparer.Ordinal);
        if (observed.Any(group => group.Count() > original[group.Key].Count())
            || original.Any(group => observed[group.Key].Count() < Math.Min(group.Count(), desired[group.Key].Count()))
            || !observed.Any(group => group.Count() > desired[group.Key].Count()))
            return false;
        return actual.SequenceEqual(KeepOccurrences(before, observed))
            && KeepOccurrences(actual, desired).SequenceEqual(KeepOccurrences(target, observed));

        static IEnumerable<string> KeepOccurrences(IEnumerable<string> source, ILookup<string, string> included)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in source)
            {
                var count = counts.GetValueOrDefault(id);
                if (count >= included[id].Count()) continue;
                counts[id] = count + 1;
                yield return id;
            }
        }
    }

    private static (List<PlaylistSyncItem> Acknowledged, List<PlaylistSyncItem> Deferred,
        List<PlaylistSyncItem>? Positioned, List<PlaylistSyncItem> ExactOccurrences,
        List<(PlaylistSyncItem Receipt, bool RemotePresent)> ComparisonCandidates) DeferUnavailableMembership(
        ServicePlaylistMapping link, PlaylistRemoteSnapshot snapshot,
        IReadOnlyList<PlaylistSyncItem>? previous, List<PlaylistSyncItem> incoming, bool confirmExactMembership = false)
    {
        if (link.Service != "youtube") return (incoming, [], null, [], []);
        var samePlaylist = snapshot.IsComplete && snapshot.Id == link.ServicePlaylistId;
        var snapshotIds = snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var completeIds = samePlaylist && snapshot.Tracks.All(slot => UniqueSnapshotItemId(slot) is not null);
        var unavailable = snapshot.Tracks.Where(item => !item.IsAvailable).ToList();
        var previousIds = (previous ?? []).ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var exact = samePlaylist && previous is not null
            ? PlaylistDestinationReadBindings.ExactYouTubeSlots(snapshot.Tracks, previous)
                .ToDictionary(match => match.Slot.RemoteItemId!, StringComparer.Ordinal) : [];
        // A readable survivor can still need its exact local row after its last sibling was removed.
        var duplicateIdentities = confirmExactMembership && samePlaylist && previous is not null
            ? previous.GroupBy(item => item.Identity, StringComparer.Ordinal).Where(group => group.Skip(1).Any())
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal) : null;

        var unavailableIds = unavailable.Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
        var readableById = incoming.Where(item => item.RemoteItemId is not { } id
                || !exact.TryGetValue(id, out var match) || !match.Slot.IsAvailable)
            .ToLookup(RemoteOccurrenceIdentity, StringComparer.Ordinal);
        var byId = (previous ?? []).Where(item => item.ExternalId is { } id && unavailableIds.Contains(id)
                && (item.RemoteItemId is null || !exact.ContainsKey(item.RemoteItemId)))
            .GroupBy(RemoteOccurrenceIdentity, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<PlaylistSyncItem>(group.Skip(readableById[group.Key].Count())),
                StringComparer.Ordinal);
        var positioned = new List<PlaylistSyncItem>();
        var acknowledged = new List<PlaylistSyncItem>();
        var deferred = new List<PlaylistSyncItem>();
        var exactOccurrences = new List<PlaylistSyncItem>();
        var hasUnmatchedOpaqueSlot = false;
        var readableIndex = 0;
        foreach (var slot in snapshot.Tracks)
        {
            var itemId = UniqueSnapshotItemId(slot);
            if (slot.IsAvailable)
            {
                var item = incoming[readableIndex];
                var verifiedId = slot.ExternalId == item.ExternalId ? itemId : null;
                if (item.RemoteItemId != verifiedId)
                    incoming[readableIndex] = item = item with { RemoteItemId = verifiedId };
                if (verifiedId is not null && duplicateIdentities?.Contains(item.Identity) == true
                    && exact.TryGetValue(verifiedId, out var readableMatch) && item == readableMatch.Receipt)
                    exactOccurrences.Add(item);
                readableIndex++;
                positioned.Add(item);
                acknowledged.Add(item);
            }
            else if (itemId is not null && exact.TryGetValue(itemId, out var match))
            {
                PreserveUnavailable(match.Receipt);
                if (confirmExactMembership) exactOccurrences.Add(match.Receipt);
            }
            else if (IsOpaqueUnavailableId(slot.ExternalId))
            {
                hasUnmatchedOpaqueSlot = true;
            }
            else if (byId.TryGetValue(RemoteOccurrenceIdentity(slot.ExternalId), out var occurrences)
                && occurrences.TryDequeue(out var receiptByVideo))
            {
                PreserveUnavailable(receiptByVideo with { RemoteItemId = null });
            }
        }
        var knownPositions = deferred.Count > 0 ? positioned : null;
        if (hasUnmatchedOpaqueSlot)
        {
            // A complete read with stable slot IDs proves absence for an exact prior ID,
            // even when a different slot has no readable video ID.
            bool MayBeOpaque(PlaylistSyncItem item) => !completeIds || item.Service != "youtube"
                || item.RemoteItemId is not { } id || !IsStableYouTubeItemId(id)
                || previousIds[id].Count() != 1 || snapshotIds[id].Any();

            // A fallback receipt cannot carry an ID already claimed by a current slot,
            // or an ID that was ambiguous in the previous acknowledgment.
            var fallback = previous?.Where(MayBeOpaque).Select(item => item.RemoteItemId is { } id
                && (snapshotIds[id].Any() || previousIds[id].Count() > 1) ? item with { RemoteItemId = null } : item).ToList();
            var opaque = PlaylistSyncMerge.DeferMissing(fallback, acknowledged, true, _ => true, RemoteOccurrenceIdentity);
            acknowledged = opaque.Acknowledged;
            deferred.AddRange(opaque.Deferred);
        }
        // Only a fully identified read can distinguish a vanished slot from
        // an unavailable or otherwise ambiguous occurrence of the same video.
        var comparisonCandidates = new List<(PlaylistSyncItem Receipt, bool RemotePresent)>();
        if (completeIds && duplicateIdentities is { Count: > 0 })
        {
            // A receipt deferred without its slot ID still needs ordinal matching.
            duplicateIdentities.ExceptWith(deferred.Where(item => item.RemoteItemId is null).Select(item => item.Identity));
            var observedBySlot = acknowledged.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            comparisonCandidates = previous!.Where(item => item is { Service: "youtube", ExternalId: { } video, RemoteItemId: { } id }
                && !IsOpaqueUnavailableId(video) && IsStableYouTubeItemId(id) && previousIds[id].Count() == 1
                && duplicateIdentities.Contains(item.Identity)
                && (!snapshotIds[id].Any() || exact.ContainsKey(id)
                    && observedBySlot[id].Take(2).ToArray() is [var observed]
                    && PlaylistSyncMerge.MatchesYouTubeSlot(item, observed)))
                .Select(item => (item, snapshotIds[item.RemoteItemId].Any())).ToList();
        }
        return (acknowledged, deferred, knownPositions, exactOccurrences, comparisonCandidates);

        string? UniqueSnapshotItemId(PlaylistRemoteTrack slot)
            => samePlaylist && slot.RemoteItemId is { } id && IsStableYouTubeItemId(id)
                && snapshotIds[id].Count() == 1 ? id : null;

        void PreserveUnavailable(PlaylistSyncItem receipt)
        {
            positioned.Add(receipt);
            acknowledged.Add(receipt);
            deferred.Add(receipt);
        }
    }

    internal static bool IsStableYouTubeItemId(string? id)
        => !string.IsNullOrWhiteSpace(id)
            && !id.StartsWith(YouTubeService.MissingPlaylistItemIdPrefix, StringComparison.Ordinal);

    private static string RemoteOccurrenceIdentity(PlaylistSyncItem item)
        => item.ExternalId is { Length: > 0 } id ? RemoteOccurrenceIdentity(id) : item.Identity;

    private static string RemoteOccurrenceIdentity(string externalId) => $"remote:{externalId}";

    internal static bool IsOpaqueUnavailableId(string externalId)
        => string.IsNullOrWhiteSpace(externalId) || externalId.StartsWith("!unavailable:", StringComparison.Ordinal);

    private static string[] ReadableTrackIds(PlaylistRemoteSnapshot snapshot)
        => snapshot.Tracks.Where(item => item.IsAvailable).Select(item => item.ExternalId).ToArray();

    private static string[] UnavailableTrackIds(PlaylistRemoteSnapshot snapshot)
        => snapshot.Tracks.Where(item => !item.IsAvailable).Select(item => item.ExternalId).ToArray();
}
