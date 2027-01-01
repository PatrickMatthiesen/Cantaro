using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    // An observed occurrence can be moved without giving it export permission.
    // Only a fully matched projection is eligible for a full-list write.
    private sealed record PlaylistChanges(PlaylistSlotPlan? Slots, AdditionPlan Additions, bool Limited,
        MatchedPlaylist? Projection = null, bool DeferredRepeatedEdit = false);

    private async Task ApplyChangesAsync(Playlist playlist, LinkRead read, HashSet<Guid> protectedEntries,
        List<PlaylistEntry> entries, CancellationToken ct)
    {
        if (read.AmbiguousWrite) return;
        var link = read.Link;
        var revision = playlist.SyncRevision;
        var plan = await PlanChangesAsync(playlist, read, protectedEntries, entries, ct);
        if (plan is null) return;
        if (plan.Projection is { } projection)
        {
            if (link.Service == "spotify") link.UnresolvedCount = projection.Unresolved;
            await ReconcileAsync(playlist, read, projection, ct);
            return;
        }

        // Matching can change local membership. Its saved matches are reusable,
        // but the slots and removals were planned against the old revision.
        if (link.Service == "spotify" && playlist.SyncRevision != revision)
        {
            QueueFreshMerge(link, read.OrderConflict);
            return;
        }

        // Matching evidence is available before a write can hit Spotify's quota.
        var additions = plan.Additions;
        if (link.Service == "spotify" && !additions.More)
            link.UnresolvedCount = additions.Unresolved;

        if (plan.Slots is { Edits.Count: > 0 } edits)
        {
            if (await ApplySlotEditsAsync(playlist, read, (IPlaylistSlotWriter)Writer(link.Service),
                edits, plan.Additions.Additions.Count > 0, ct)
                is not { } updated) return;
            read = updated;
        }
        var latest = read.Snapshot;
        var more = additions.More;
        if (additions.Additions.Count > 0)
        {
            if (await AppendAsync(playlist, read, additions, entries, revision, ct) is not { } appended) return;
            latest = appended.Snapshot;
            if (!more && (link.Service == "spotify" || plan.Limited) && plan.Slots is not null && CanMoveSlots(read)
                && read.YouTubeRecovery == YouTubeRecoveryMode.None)
            {
                // Continue only if the verified membership admits a targeted
                // move. The next merge plans it against a fresh snapshot.
                more = PlaylistSlotPlan.Create(link, latest, [], appended.Items, entries,
                    protectedEntries, allowMoves: true).Edits.Count > 0;
            }
        }
        if (link.SyncMode != "import_only" && link.DesiredName is { } desired)
            await ApplyApprovedNameAsync(playlist, read, latest, desired, revision, ct);

        // The planner protects disputed slots on every service. Report an
        // issue only on a copy that still needs a decision or a deferred edit.
        var issue = plan.Limited ? read.LimitedSyncIssue : null;
        if (issue is null && plan.DeferredRepeatedEdit && protectedEntries.Count > 0)
            issue = PlaylistSyncIssue.LinkedRecordingConflict;
        if (issue is null && !read.OrderConflict && !more && !plan.DeferredRepeatedEdit) link.CanonicalRevision = revision;
        link.UnresolvedCount = additions.Unresolved;
        link.LastSyncedAt = clock.GetUtcNow();
        link.LastSyncStatus = more ? "pending" : read.OrderConflict ? "order_conflict"
            : issue is not null || additions.Unresolved > 0 ? "partial" : "success";
        link.LastSyncIssueCode = issue;
        if (!read.OrderConflict) link.LastError = null;
        link.NextAttemptAt = more ? clock.GetUtcNow().AddSeconds(1) : null;
        link.AttemptCount = 0;
        if (!more || link.MatchingProcessedCount == link.MatchingTotalCount)
        {
            link.MatchingProcessedCount = 0;
            link.MatchingTotalCount = 0;
        }
        if (read.Snapshot.SpotifyCatalogContinuationLinks?.Contains(link.Id) == true)
            ScheduleSpotifyCatalogContinuation(link);
    }

    private async Task<PlaylistChanges?> PlanChangesAsync(Playlist playlist, LinkRead read,
        HashSet<Guid> protectedEntries, List<PlaylistEntry> entries, CancellationToken ct)
    {
        var link = read.Link;
        var limited = protectedEntries.Count > 0 || read.PreserveRepeatedItems || read.HasOpaqueSpotifySlots
            || read.OrderConflict && !read.DeferSpotifyOrder && read.Source?.Capture is not null;
        if (!limited && read.DeferSpotifyOrder)
        {
            // A replacement would write expired Spotify identities.
            link.UnresolvedCount = Math.Max(link.UnresolvedCount, read.Deferred.Count);
            if (read.Snapshot.SpotifyCatalogContinuationLinks?.Contains(link.Id) == true)
                ScheduleSpotifyCatalogContinuation(link);
            else
            {
                link.LastSyncStatus = read.OrderConflict ? "order_conflict" : "partial";
                link.LastSyncIssueCode = PlaylistSyncIssue.VerificationPending;
                link.LastError = null;
                link.NextAttemptAt = null;
                link.AttemptCount = 0;
            }
            return null;
        }
        if (!limited && read.OrderConflict) return null;
        if (link.SyncMode == "import_only") return new(null, new([], 0, false), limited);
        if (limited && read.SpotifyPendingWrite is not null)
            throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);

        PlaylistSlotPlan? slots = null;
        var canPlanSlots = read.Source?.Capture is not null && read.SpotifyPendingWrite is null
            && read.YouTubeRecovery != YouTubeRecoveryMode.KeepOrder
            && Writer(link.Service) is IPlaylistSlotWriter;
        var (repeatedRemovals, deferredRepeatedRemoval) = limited && playlist.AllowDuplicateTracks && link.Service == "youtube"
            ? PlaylistSlotPlan.FindRepeatedYouTubeRemovals(link, read.Snapshot, read.Previous ?? [], read.Items, entries,
                protectedEntries, canPlanSlots && read.YouTubeRecovery == YouTubeRecoveryMode.None
                    && link.PendingWriteJson is null && PlaylistAppendPlan.ValidSnapshot(link, read.Account, read.Snapshot)
                    && PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, read.Account, "youtube"))
            : ([], false);
        if (canPlanSlots)
        {
            slots = PlaylistSlotPlan.Create(link, read.Snapshot, read.Previous ?? [], read.Items, entries,
                protectedEntries, CanMoveSlots(read), repeatedRemovals);
            if (read.YouTubeRecovery != YouTubeRecoveryMode.None && slots.Edits.Any(edit => edit.MoveTo is null))
                throw PlaylistWritePreflight.RemoteChanged();
        }

        var progress = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
        PlaylistSlotPlan? spotifyRemovals = null;
        // Confirm necessary removals and verified additions before planning the remaining Spotify moves.
        if (link.Service == "spotify" && slots is not null && (slots.More || slots.Edits.Any(edit => edit.MoveTo is not null))
            && !read.ReplaceReviewedRepeats && link.PendingWriteJson is null
            && Writer(link.Service) is IPlaylistAppendWriter
            && PlaylistAppendPlan.ValidSnapshot(link, read.Account, read.Snapshot))
        {
            var removals = PlaylistSlotPlan.Create(link, read.Snapshot, read.Previous ?? [], read.Items, entries,
                protectedEntries, allowMoves: false);
            if (!removals.More)
            {
                spotifyRemovals = removals;
                var (missing, deferredRepeat) = MissingEntries(read, entries, protectedEntries, playlist.AllowDuplicateTracks);
                var verified = await MatchAdditionsAsync(playlist, read, protectedEntries, missing, progress,
                    limited: true, ct, spotifyPriorityEntries: entries, verifiedOnly: !limited, keepNoMatches: slots.More);
                if (verified is { Additions.Count: > 0 })
                {
                    link.UnresolvedCount = verified.Unresolved;
                    return new(removals, verified with { More = verified.More || !limited && deferredRepeat }, limited,
                        DeferredRepeatedEdit: limited && deferredRepeat);
                }
                if (limited && verified is not null)
                    return new(verified.More ? removals : slots, verified, limited, DeferredRepeatedEdit: deferredRepeat);
            }
        }

        int? insertAt = null;
        var laterGaps = false;
        var (candidates, deferredRepeatedAddition) = limited
            ? MissingEntries(read, entries, protectedEntries, playlist.AllowDuplicateTracks)
            : (VerifiedAdditions(read, slots, entries, progress, out insertAt, out laterGaps), false);
        if (candidates is not null)
        {
            if (slots?.More == true) return new(slots, new([], 0, true), limited);
            var additions = await MatchAdditionsAsync(playlist, read, protectedEntries, candidates, progress, limited, ct,
                protectedVideos: ProtectedYouTubeVideos(read, entries));
            if (additions is not null)
                return new(slots, additions with { InsertAt = insertAt, More = additions.More || laterGaps }, limited,
                    DeferredRepeatedEdit: deferredRepeatedRemoval || deferredRepeatedAddition);
        }

        // A changed identity, deliberate duplicate, legacy recovery, or a
        // destination requiring search needs the complete matching rules.
        var projection = await MatchPlaylistAsync(playlist, read, entries, ct);
        if (projection is null) return null;
        if (!limited && spotifyRemovals is not null && projection.ResolvedTracks)
        {
            // Full matching may have just verified a new destination. Reuse its
            // checkpoint and give independent additions priority over survivor moves.
            var (missing, deferredRepeat) = MissingEntries(read, projection.Entries, protectedEntries, playlist.AllowDuplicateTracks);
            var verified = await MatchAdditionsAsync(playlist, read, protectedEntries, missing, projection.Progress,
                limited: true, ct, spotifyPriorityEntries: projection.Entries, verifiedOnly: true);
            if (verified is { Additions.Count: > 0 })
                return new(spotifyRemovals, verified with { More = verified.More || deferredRepeat }, limited);
        }
        return new(null, new([], 0, false), false, projection);
    }

    private static bool CanMoveSlots(LinkRead read) => !read.OrderConflict && !read.KeepYouTubeSurvivorOrder
        && (read.Link.Service != "spotify" || read.Deferred.Count == 0);

    private List<PlaylistEntry>? VerifiedAdditions(LinkRead read, PlaylistSlotPlan? slots,
        List<PlaylistEntry> entries, Dictionary<Guid, PlaylistMatchingResult> progress, out int? insertAt, out bool laterGaps)
    {
        insertAt = null;
        laterGaps = false;
        var link = read.Link;
        if (read.Source?.Capture is null || read.YouTubeRecovery != YouTubeRecoveryMode.None
            || read.YouTubeLocalOrder is not null && !read.KeepYouTubeSurvivorOrder
            || read.ProtectedYouTubeObservations is { Count: > 0 }
            || read.SpotifyPendingWrite is not null || link.PendingWriteJson is not null
            || read.Snapshot.UnavailableItemCount != 0 || read.Items.Count != read.Snapshot.Tracks.Count
            || string.IsNullOrWhiteSpace(read.Snapshot.Revision)
            || read.Items.Any(item => item.TrackId is null || item.DestinationBinding is null)
            || !read.Items.Select(item => item.ExternalId).SequenceEqual(ReadableTrackIds(read.Snapshot))
            || link.Service == "youtube" && !HasUniqueYouTubeSlots(read.Snapshot)
            || Writer(link.Service) is not IPlaylistAppendWriter) return null;

        var retained = slots?.Order.Select(index => read.Items[index]).ToList() ?? read.Items;
        if (slots?.More == true)
        {
            // A partial move batch is safe when every remaining slot identifies
            // exactly one desired entry. The next merge will plan the remaining moves.
            if (link.Service != "spotify" || retained.Count != entries.Count
                || retained.DistinctBy(item => item.ExternalId).Count() != retained.Count
                || retained.DistinctBy(item => item.Identity).Count() != retained.Count) return null;
            var byEntry = retained.ToLookup(item => item.DestinationBinding!.EntryId);
            if (entries.Any(entry => byEntry[entry.Id].Count() != 1)) return null;
            retained = entries.Select(entry => byEntry[entry.Id].Single()).ToList();
        }
        if (read.YouTubeLocalOrder is { } localOrder)
        {
            // YouTube may sort every batch newest first. Check the existing
            // bindings against Cantaro's last accepted order before continuing.
            if (retained.Count != localOrder.Length || slots?.Edits.Count > 0
                || retained.DistinctBy(item => item.ExternalId).Count() != retained.Count
                || localOrder.Distinct(StringComparer.Ordinal).Count() != localOrder.Length) return null;
            var videos = retained.ToDictionary(item => item.ExternalId!, StringComparer.Ordinal);
            if (!localOrder.All(videos.ContainsKey)) return null;
            retained = localOrder.Select(id => videos[id]).ToList();
        }
        var extra = entries.Count - retained.Count;
        if (extra < 0) return null;
        // YouTube chooses the placement. Once the survivors are verified in
        // local order, collect additions from every gap in that order.
        List<PlaylistEntry>? positionless = link.Service == "youtube" && slots?.Edits.Count is null or 0
            && Writer(link.Service) is IYouTubeAppendBatchWriter ? [] : null;
        var next = 0;
        var count = 0;
        foreach (var item in retained)
        {
            var start = next;
            while (next < entries.Count && entries[next].Id != item.DestinationBinding!.EntryId) next++;
            if (next == entries.Count) return null;
            if (next != start && positionless is not null)
                positionless.AddRange(entries.GetRange(start, next - start));
            else if (next != start && insertAt is null)
            {
                // Spotify fills one contiguous gap per confirmed revision.
                if (Writer(link.Service) is not IPlaylistInsertWriter || read.Deferred.Count > 0
                    || retained.Select(slot => slot.ExternalId).Distinct(StringComparer.Ordinal).Count() != retained.Count
                    || !read.Snapshot.Tracks.Select(slot => slot.ExternalId)
                        .SequenceEqual((read.Acknowledged ?? read.Items).Select(slot => slot.ExternalId))) return null;
                insertAt = start;
                count = next - start;
            }
            var entry = entries[next++];
            if (entry.TrackId != item.TrackId || entry.TrackObservationId != item.ObservationId
                || item.DestinationBinding != PlaylistDestinationBinding.From(link, entry)
                || entry.TrackObservation?.MatchStatus == TrackMatchingStatuses.NotMusic
                || progress.TryGetValue(entry.Id, out var saved) && (saved.ExternalId != item.ExternalId
                    || !PlaylistMatchingProgress.CanReuse(saved, entry, link))) return null;
        }
        if (positionless is not null)
        {
            positionless.AddRange(entries.GetRange(next, entries.Count - next));
            return positionless;
        }
        if (insertAt is not { } position) return entries.GetRange(next, extra);
        laterGaps = count < extra;
        return entries.GetRange(position, count);
    }
}
