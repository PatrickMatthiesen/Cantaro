using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    private async Task<(HashSet<Guid> ProtectedEntries, bool UnresolvedAppend, ServicePlaylistMapping[] OtherLinks)> MergeSelectedAsync(
        Playlist playlist, string? service, List<LinkRead> reads, HashSet<Guid> confirmedEntries,
        bool readOnly, List<PlaylistEntry> entries, CancellationToken ct)
    {
        // Read every selected copy before writing any. Each baseline reflects that copy's acknowledged subset.
        var current = await ReadItemsAsync(playlist.Id, ct, service, entries);
        // Reserve exact receipts and protected sources before another provider
        // can replace the observation for the same recording.
        var (protectedEntries, unresolvedAppend, otherLinks) = await ReadProtectionAsync(playlist, reads, current, ct);
        confirmedEntries.UnionWith(protectedEntries);
        var reservedEntries = reads.SelectMany(read => read.ConfirmedYouTubeOccurrences)
            .Select(item => item.DestinationBinding!.EntryId).ToHashSet();
        var deferredSiblings = DeferredSiblings(reads, current);
        reservedEntries.UnionWith(deferredSiblings);
        confirmedEntries.UnionWith(deferredSiblings);
        reservedEntries.UnionWith(protectedEntries);
        foreach (var read in reads)
            if (read.YouTubeRecovery != YouTubeRecoveryMode.None && read.ProtectedYouTubeObservations is { Count: > 0 } guarded)
                foreach (var item in current)
                    if (item.ObservationId is { } source && guarded.Contains(source) && item.LocalEntryId is { } entry)
                        reservedEntries.Add(entry);
        current = PreserveEntries(current, reservedEntries);
        foreach (var read in reads)
        {
            var link = read.Link;
            if (!read.HasRecoveryMembership(current)) read.AmbiguousWrite = true;
            // A confirmed Spotify prefix is our own unfinished write, so it cannot change canonical membership or order.
            if (!read.AmbiguousWrite && read.SpotifyPendingWrite is null && link.SyncMode != "from_cantaro")
            {
                var merged = read.MergeMembership(current, protectedEntries, playlist.AllowDuplicateTracks);
                current = merged.Items;
                // Older conflicts saved the new remote baseline, so a remaining
                // disagreement no longer proves which side changed. Require
                // agreement across the complete acknowledged order to clear it.
                read.ClearedOrderConflict = read.OrderConflict && read.YouTubeRecovery == YouTubeRecoveryMode.KeepOrder
                    && link.PendingWriteJson is null && read.Acknowledged is { Count: > 1 } acknowledged
                    && GetYouTubeLocalOrder(current, acknowledged).SequenceEqual(acknowledged.Select(item => item.ExternalId));
                read.LocalReordered = merged.LocalReordered;
                read.OrderConflict = merged.OrderConflict && !read.ClearedOrderConflict;
                if (!read.OrderConflict && (read.StartingYouTubeRecovery
                    || read.YouTubeLocalOrder is not null && !read.LocalReordered))
                    read.YouTubeLocalOrder = CaptureYouTubeLocalOrder(current, read.Acknowledged!, read.YouTubeLocalOrder,
                        read.Deferred);
            }
            else if (!read.AmbiguousWrite && link.SyncMode == "from_cantaro"
                && read.GetYouTubeLocalOrderBaseline() is { } placement)
            {
                // An outbound-only link skips the merge but still needs to
                // detect intentional changes among the readable survivors.
                var readable = read.Items.Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
                var survivors = placement.Where(item => readable.Contains(item.ExternalId)).ToList();
                var localOrder = GetYouTubeLocalOrder(current, survivors);
                var localVideos = localOrder.ToHashSet(StringComparer.Ordinal);
                read.LocalReordered = !survivors.Select(item => item.ExternalId)
                    .Where(id => id is not null && localVideos.Contains(id)).SequenceEqual(localOrder);
            }
            if (!read.AmbiguousAppend) ObserveRemoteName(playlist, link, read.Snapshot.Name);
        }
        await PersistAtomicallyAsync(async () =>
        {
            if (!readOnly && !unresolvedAppend && otherLinks.Length == 0)
                await ReconcileSpotifyRecordingsAsync(playlist, reads, current, protectedEntries, ct);
            await SaveMergedItemsAsync(playlist, current, confirmedEntries, reads,
                readOnly || service is null ? [] : otherLinks, ct, entries);
            foreach (var read in reads)
            {
                if (read.HeldMatches.Length > 0)
                {
                    // A kept occurrence still pins both identities. Only the exact
                    // reviewed comparison stops requiring the owner's attention.
                    var accepted = await PlaylistHeldSongs.AcceptedAsync(db, read.Link, read.SourceGeneration, ct);
                    read.RecordingIssue = read.HeldMatches.FirstOrDefault(match =>
                        !accepted.Contains(match.Receipt.DestinationBinding!.EntryId))?.Reason;
                }
                // Persist accepted reads with canonical changes. An interrupted write restarts from this exact observed subset.
                if (!read.AmbiguousWrite && read.SpotifyPendingWrite is null)
                {
                    var baseline = read.CreateBaseline();
                    if (read.DeferSpotifyOrder && read.Previous is { } previous)
                    {
                        // Keep the relative order of retained receipts until Spotify can verify every occurrence.
                        baseline = baseline with
                        {
                            Items = PlaylistSyncMerge.PreserveAcknowledgedOrder(
                                previous, read.Items, baseline.Items, playlist.AllowDuplicateTracks
                                    || read.HasOpaqueSpotifySlots && read.PreserveRepeatedItems)
                        };
                    }
                    await PlaylistReceiptStore.StageAsync(db, read.Link, baseline, ct);
                    read.Link.PendingWriteJson = null;
                }
                if (read.AmbiguousWrite)
                {
                    read.Link.LastSyncStatus = "error";
                    read.Link.LastError = read.AmbiguousAppend ? PlaylistSyncIssue.UnverifiedChangeMessage : InterruptedWriteMessage;
                    read.Link.LastSyncIssueCode = PlaylistSyncIssue.WriteUncertain;
                    read.Link.NextAttemptAt = null;
                }
                else if (read.OrderConflict)
                {
                    read.Link.LastSyncStatus = "order_conflict";
                    read.Link.LastError = "Playlist order changed differently on linked platforms. Choose an order before syncing this copy.";
                    read.Link.NextAttemptAt = null;
                }
                else if (readOnly && read.ClearedOrderConflict)
                {
                    read.Link.LastSyncStatus = "pending";
                    read.Link.LastError = null;
                    read.Link.NextAttemptAt = clock.GetUtcNow();
                }
                else read.Link.LastSyncStatus = readOnly ? read.PreviousStatus : "running";
                if (read.Link.LastSyncStatus == "order_conflict")
                    read.Link.LastSyncIssueCode = read.LimitedSyncIssue;
                else if (read.Link.LastSyncStatus != "error" && (!readOnly || read.ClearedOrderConflict))
                    read.Link.LastSyncIssueCode = null;
            }
            await db.SaveChangesAsync(ct);
        }, ct);
        return (protectedEntries, unresolvedAppend, otherLinks);
    }

    private async Task SaveMergedItemsAsync(Playlist playlist, List<PlaylistSyncItem> current,
        HashSet<Guid> confirmedEntries, List<LinkRead> reads, ServicePlaylistMapping[] otherLinks, CancellationToken ct,
        List<PlaylistEntry>? entries = null)
    {
        var before = playlist.SyncRevision;
        var playlistChanged = await SaveItemsAsync(playlist, current, ct, confirmedEntries, entries);
        // A service-specific run still writes only that service. Also wake
        // the other copies when their previous run was waiting for this one.
        if (playlist.SyncEnabled && !reads.Any(read => read.AmbiguousWrite)
            && otherLinks.Any(link => playlistChanged && link.SyncMode != "import_only"
                || link.LastSyncIssueCode is PlaylistSyncIssue.LinkedReadIncomplete or PlaylistSyncIssue.LinkedWriteUncertain))
            PlaylistSyncScheduler.ScheduleAfterChange(playlist, clock.GetUtcNow());
        if (playlist.SyncRevision == before) return;
        // A newly imported song did not have a row when we first classified
        // the read. Link it now, in the same transaction as the local merge.
        foreach (var read in reads)
            if (!read.AmbiguousWrite && read.Source?.Capture is { } capture)
                await PlaylistMembershipStore.ClassifyAsync(db, read.Link, capture.Account,
                    read.SourceGeneration, read.Snapshot, ct);
    }

    private static List<PlaylistSyncItem> PreserveEntries(List<PlaylistSyncItem> current, HashSet<Guid> reserved)
        => reserved.Count == 0 ? current : current.Select(item =>
            item.LocalEntryId is { } id && reserved.Contains(id)
                ? item with { PreserveLocalEntry = true } : item).ToList();

    // When the first of two copies is removed, persistence must reserve the
    // second row before matching the remaining songs by recording.
    private static HashSet<Guid> DeferredSiblings(IEnumerable<LinkRead> reads, List<PlaylistSyncItem> current)
    {
        var affected = reads.SelectMany(read => read.DeferredRemovals ?? [])
            .Select(removal => removal.Receipt.Identity).ToHashSet(StringComparer.Ordinal);
        return affected.Count == 0 ? [] : current.Where(item => affected.Contains(item.Identity))
            .Select(item => item.LocalEntryId).OfType<Guid>().ToHashSet();
    }

    private async Task<(HashSet<Guid> Entries, bool UnresolvedAppend, ServicePlaylistMapping[] OtherLinks)>
        ReadProtectionAsync(Playlist playlist, List<LinkRead> reads, List<PlaylistSyncItem> local, CancellationToken ct)
    {
        // A provider with an incomplete read or unverified write retains
        // its last accepted protections. It cannot block independent tracks.
        var (otherLinks, protection) = await PlaylistRecordingProtection.LoadAsync(db, playlist.UserId, playlist.Id, ct,
            reads.Where(read => !read.AmbiguousWrite).Select(read => read.Link.Id).ToArray());
        foreach (var match in reads.SelectMany(read => read.HeldMatches))
            protection.Add(match.Receipt.DestinationBinding!.EntryId, match.CandidateTrackId);
        var entries = local.Where(item => item.LocalEntryId is { } id && protection.Includes(id, item.TrackId))
            .Select(item => item.LocalEntryId!.Value).ToHashSet();
        foreach (var link in otherLinks) ProtectPendingEntries(link, entries);
        return (entries, otherLinks.Any(HasPendingAppend),
            otherLinks.Where(link => link.State == "active" && !reads.Any(read => read.Link.Id == link.Id)).ToArray());
    }

    private static bool HasPendingAppend(ServicePlaylistMapping link)
        => PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.TrackWrite?.Append is not null;

    private static void ProtectPendingEntries(ServicePlaylistMapping link, HashSet<Guid> entries)
    {
        if (PlaylistSyncBaseline.Parse(link.PendingWriteJson) is not { TrackWrite.Append: not null } pending) return;
        foreach (var item in pending.Items)
            if (item.DestinationBinding is { } binding && binding.BelongsTo(link)) entries.Add(binding.EntryId);
    }

    private static void ObserveRemoteName(Playlist playlist, ServicePlaylistMapping link, string name)
    {
        link.BaselineName ??= name;
        var matchesApproval = name == link.DesiredName;
        if (name != link.BaselineName && !matchesApproval)
            link.DesiredName = null;
        link.PendingName = name != link.BaselineName && name != playlist.Name && name != link.RejectedName && !matchesApproval
            ? name : null;
    }

    private sealed record LinkRead(ServicePlaylistMapping Link, PlatformAccountContext Account,
        PlaylistRemoteSnapshot Snapshot, List<PlaylistSyncItem> Items, List<PlaylistSyncItem>? Previous,
        string? PreviousStatus = null)
    {
        public SourceRead? Source { get; set; }
        public Guid SourceGeneration => Source?.Generation ?? Guid.Empty;
        public PlaylistHeldMatch[] HeldMatches { get; init; } = Snapshot.Tracks
            .Select(slot => slot.ReadScope?.Held).OfType<PlaylistHeldMatch>().ToArray();
        public List<PlaylistDeferredRemoval>? DeferredRemovals { get; set; }
        public bool PreserveRepeatedItems { get; init; }
        public bool ReplaceReviewedRepeats { get; init; }
        public bool HasOpaqueSpotifySlots => Link.Service == "spotify" && Snapshot.Tracks.Any(slot => !slot.IsAvailable);
        public bool OrderConflict { get; set; }
        public bool ClearedOrderConflict { get; set; }
        public bool LocalReordered { get; set; }
        public bool StartingYouTubeRecovery { get; init; }
        public bool AmbiguousWrite { get; set; }
        public bool AmbiguousAppend { get; init; }
        public YouTubeRecoveryMode YouTubeRecovery { get; init; }
        public string[]? YouTubeLocalOrder { get; set; }
        public HashSet<Guid>? ProtectedYouTubeObservations { get; init; }
        public PlaylistSyncBaseline? AppliedEdits { get; init; }
        public PlaylistSyncBaseline? SpotifyPendingWrite { get; init; }
        public List<PlaylistSyncItem>? Acknowledged { get; init; }
        public List<PlaylistSyncItem> Deferred { get; init; } = [];
        public List<PlaylistSyncItem>? Positioned { get; init; }
        public List<PlaylistSyncItem> ConfirmedYouTubeOccurrences { get; init; } = [];
        public bool DeferSpotifyOrder => Link.Service == "spotify" && (Deferred.Count > 0 || HasOpaqueSpotifySlots);
        public string? RecordingIssue { get; set; }
        public string? LimitedSyncIssue
            => HasOpaqueSpotifySlots ? PlaylistSyncIssue.UnavailableItems
                : OrderConflict && DeferSpotifyOrder ? PlaylistSyncIssue.VerificationPending
                : RecordingIssue ?? (PreserveRepeatedItems && Link.SyncMode != "import_only" ? PlaylistSyncIssue.RepeatedItems
                    : DeferSpotifyOrder ? PlaylistSyncIssue.VerificationPending
                    : DeferredRemovals is { Count: > 0 } ? PlaylistSyncIssue.LinkedRecordingConflict : null);
        public bool KeepYouTubeSurvivorOrder => YouTubeRecovery == YouTubeRecoveryMode.KeepOrder
            || YouTubeRecovery == YouTubeRecoveryMode.None && YouTubeLocalOrder is not null && !LocalReordered;

        public IReadOnlyList<PlaylistSyncItem>? GetYouTubeLocalOrderBaseline()
        {
            if (YouTubeLocalOrder is null || Previous is null) return null;
            var byVideo = Previous.Where(item => item.ExternalId is not null).GroupBy(item => item.ExternalId!)
                .ToDictionary(group => group.Key, group => new Queue<PlaylistSyncItem>(group), StringComparer.Ordinal);
            var baseline = new List<PlaylistSyncItem>();
            foreach (var video in YouTubeLocalOrder)
                if (byVideo.TryGetValue(video, out var copies) && copies.TryDequeue(out var copy)) baseline.Add(copy);
            return baseline;
        }

        public bool HasRecoveryMembership(IEnumerable<PlaylistSyncItem> current)
        {
            if (YouTubeRecovery == YouTubeRecoveryMode.None) return true;
            // A match between attempts can make a different video share the
            // protected entry's recording. Merge would replace its source.
            if (ProtectedYouTubeObservations is { Count: > 0 } guarded)
            {
                var byRecording = Items.ToLookup(item => item.TrackId);
                foreach (var entry in current)
                    if (entry.TrackId is { } recording && entry.ObservationId is { } id && guarded.Contains(id)
                        && byRecording[recording].Any(item => item.ObservationId != id || item.ExternalId != entry.ExternalId))
                        return false;
            }
            var local = current.Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
            return Previous is not null && Previous.All(item => local.Contains(item.Identity));
        }

        public PlaylistMergeResult MergeMembership(List<PlaylistSyncItem> current, HashSet<Guid> protectedEntries,
            bool allowDuplicates, bool resolvingOrder = false)
        {
            var retained = new List<PlaylistDeferredRemoval>();
            if (DeferredRemovals is { Count: > 0 } && Previous is not null)
            {
                var entries = current.Where(item => item.LocalEntryId is not null).ToDictionary(item => item.LocalEntryId!.Value);
                var observed = Acknowledged ?? Items;
                var before = Previous.ToLookup(item => item.Identity, StringComparer.Ordinal);
                var after = observed.ToLookup(item => item.Identity, StringComparer.Ordinal);
                var slots = Snapshot.Tracks.Select(item => item.RemoteItemId).OfType<string>().ToHashSet(StringComparer.Ordinal);
                var released = new HashSet<Guid>();
                foreach (var removal in DeferredRemovals)
                {
                    var receipt = removal.Receipt;
                    if (!entries.TryGetValue(removal.EntryId, out var entry) || entry.TrackId != removal.TrackId
                        || entry.ObservationId != removal.ObservationId || entry.Identity != receipt.Identity
                        || !InScope(removal)) continue;
                    // Readding the same recording or replacing the exact slot
                    // cancels the withheld edit. Do not remove the new copy.
                    if (receipt.RemoteItemId is { } id && slots.Contains(id)
                        || after[receipt.Identity].Count() > before[receipt.Identity].Count()
                        || observed.Count(item => item.ExternalId == receipt.ExternalId)
                            > Previous.Count(item => item.ExternalId == receipt.ExternalId)) continue;
                    if (protectedEntries.Contains(removal.EntryId) || HasOpaqueSpotifySlots
                        || Link.Service == "youtube" && Snapshot.UnavailableItemCount > 0
                            && (!IsStableYouTubeItemId(receipt.RemoteItemId) || !HasUniqueYouTubeSlots(Snapshot)))
                    {
                        retained.Add(removal);
                        protectedEntries.Add(removal.EntryId);
                        continue;
                    }
                    released.Add(removal.EntryId);
                }
                if (released.Count > 0) current = current.Where(item => item.LocalEntryId is not { } id || !released.Contains(id)).ToList();
            }

            var result = PlaylistSyncMerge.Merge(current, Previous, Items, allowDuplicates,
                Acknowledged, resolvingOrder || OrderConflict, Positioned, deferOrder: DeferSpotifyOrder,
                confirmedYouTubeOccurrences: ConfirmedYouTubeOccurrences,
                localOrderBaseline: resolvingOrder ? null : GetYouTubeLocalOrderBaseline(), protectedEntries: protectedEntries);
            if (result.Withheld is { } pending) retained.AddRange(pending.Where(InScope));
            DeferredRemovals = retained.Count == 0 ? null : retained.DistinctBy(item => item.EntryId).ToList();
            return result;

            bool InScope(PlaylistDeferredRemoval removal)
                => removal.Receipt.DestinationBinding is not { } binding
                    || binding.BelongsTo(Link) && binding.EntryId == removal.EntryId;
        }

        public PlaylistSyncBaseline CreateBaseline()
            => new(Acknowledged ?? Items, Snapshot.Revision)
            {
                OrderConflict = OrderConflict, YouTubeRecovery = YouTubeRecovery,
                PreserveRepeatedItems = PreserveRepeatedItems,
                ReplaceReviewedRepeats = ReplaceReviewedRepeats,
                DeferredRemovals = DeferredRemovals,
                HeldRecordings = HeldMatches.Length == 0 ? null
                    : HeldMatches.ToDictionary(match => match.Receipt.DestinationBinding!.EntryId, match => match.CandidateTrackId),
                YouTubeLocalOrder = YouTubeLocalOrder,
                ProtectedYouTubeObservations = ProtectedYouTubeObservations
            };
    }
}
