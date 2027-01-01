using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    // A public Spotify ID can move from an obsolete track to the recording
    // already imported from YouTube. Fold only the two playlist occurrences.
    // Never rewrite the shared catalog, owner observations or remote playlists.
    private async Task ReconcileSpotifyRecordingsAsync(Playlist playlist, List<LinkRead> reads,
        List<PlaylistSyncItem> current, HashSet<Guid> protectedEntries, CancellationToken ct)
    {
        if (playlist.AllowDuplicateTracks || reads.Count != 2
            || reads.Find(r => r.Link.Service == "spotify") is not { HeldMatches.Length: > 0 } spotify
            || reads.Find(r => r.Link.Service == "youtube") is not { HeldMatches.Length: 0 } youtube
            || reads.Any(r => r.Link.SyncMode != "bidirectional" || r.Link.PendingWriteJson is not null
                || r.Source?.Capture is null || r.AmbiguousWrite || r.OrderConflict || r.Previous is null
                || r.DeferredRemovals is { Count: > 0 } || r.PreserveRepeatedItems || r.ReplaceReviewedRepeats)
            || spotify.DeferSpotifyOrder || youtube.StartingYouTubeRecovery
            || youtube.YouTubeRecovery is not (YouTubeRecoveryMode.None or YouTubeRecoveryMode.KeepOrder)
            || youtube.LocalReordered && (youtube.YouTubeRecovery != YouTubeRecoveryMode.KeepOrder
                || youtube.YouTubeLocalOrder is not null)) return;

        var present = current.ToLookup(item => item.TrackId);
        var candidates = spotify.HeldMatches.Where(h => h.Reason == PlaylistSyncIssue.RecordingConflict
            && h.CandidateTrackId != null && h.Receipt.TrackId != null && h.Receipt.ExternalId != null
            && present[h.CandidateTrackId].Count() == 1 && present[h.Receipt.TrackId].Count() == 1)
            .GroupBy(h => h.CandidateTrackId).Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        if (candidates.Length == 0) return;
        var tracks = candidates.SelectMany(h => new[] { h.Receipt.TrackId, h.CandidateTrackId }).Distinct().ToArray();

        // KeepOrder rebases Previous by video ID. Only the original receipt can
        // prove this is still the same occurrence and the same recording.
        var youtubeReceipts = (await PlaylistReceiptStore.ReadAsync(db, youtube.Link, ct))?.Items;
        if (youtubeReceipts is null) return;

        // Matching can change the playlist outside the sync lease. Recheck
        // both sides inside the same transaction that stores the new receipts.
        if (db.Database.IsRelational())
        {
            var locked = await db.Playlists.Where(p => p.Id == playlist.Id && p.UserId == playlist.UserId
                && p.SyncRevision == playlist.SyncRevision && p.SyncLeaseId == playlist.SyncLeaseId
                && p.SyncLeaseExpiresAt > clock.GetUtcNow())
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.SyncRevision, p => p.SyncRevision), ct);
            if (locked != 1) throw PlaylistWritePreflight.RemoteChanged();
        }
        var entries = await MatchingEntries(playlist).Where(e => tracks.Contains(e.TrackId))
            .Include(e => e.TrackObservation).ThenInclude(o => o!.Candidates.Where(c => c.IsAccepted))
            .AsNoTrackingWithIdentityResolution().AsSplitQuery().ToListAsync(ct);
        var byTrack = entries.ToLookup(e => e.TrackId);
        var entryIds = entries.Select(e => e.Id).ToArray();
        var excluded = (await db.PlaylistRecordingDecisions.AsNoTracking().Where(d => entryIds.Contains(d.EntryId))
            .Select(d => d.EntryId).ToArrayAsync(ct)).ToHashSet();
        var choices = reads.Select(r => (r.Link, Progress: PlaylistMatchingProgress.Read(r.Link.MatchingProgressJson))).ToArray();
        if (choices.Any(c => c.Progress.Count == 0 && c.Link.MatchingProgressJson is not (null or "{}"))) return;
        var manual = choices.SelectMany(c => c.Progress.Where(p => p.Value.ManualConfirmation)
            .Select(p => (p.Key, c.Link.Service, p.Value.ExternalId))).ToArray();
        excluded.UnionWith(manual.Select(m => m.Key));
        if (youtube.ProtectedYouTubeObservations is { Count: > 0 } guarded)
        {
            // A protected video can already have a match while its playlist
            // entry is still unresolved. Exclude either side of that match.
            var protectedTracks = await db.TrackObservations.Where(o => o.OwnerUserId == playlist.UserId
                    && guarded.Contains(o.Id) && o.SourceType == "youtube")
                .Select(o => o.TrackId).ToListAsync(ct);
            if (protectedTracks.Count != guarded.Count) return;
            excluded.UnionWith(entries.Where(e => protectedTracks.Contains(e.TrackId)
                || e.TrackObservationId is { } id && guarded.Contains(id)).Select(e => e.Id));
        }
        var foldedVideos = new HashSet<string>(StringComparer.Ordinal);
        var replacements = new Dictionary<Guid, PlaylistSyncItem>();
        var receipts = new Dictionary<string, PlaylistSyncItem>(StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        foreach (var held in candidates)
        {
            var prior = held.Receipt;
            var id = prior.ExternalId!;
            if (byTrack[prior.TrackId].ToArray() is not [var old] || byTrack[held.CandidateTrackId].ToArray() is not [var peer]
                || excluded.Contains(old.Id) || excluded.Contains(peer.Id)
                || !SameRecording(old, peer, id, now)
                || prior.DestinationBinding != PlaylistDestinationBinding.From(spotify.Link, old)
                || prior.ObservationId != old.TrackObservationId
                || !HasSingleOccurrence(spotify, old, peer) || !HasSingleOccurrence(youtube, peer, old)
                || manual.Any(m => m.ExternalId == (m.Service == "spotify" ? id : peer.TrackObservation!.ExternalId))) continue;

            foldedVideos.Add(peer.TrackObservation!.ExternalId);
            replacements.Add(old.Id, PlaylistSyncItem.From(peer) with { LocalEntryId = peer.Id, PreserveLocalEntry = true });
            receipts.Add(id, prior with { TrackId = peer.TrackId, ObservationId = peer.TrackObservationId,
                DestinationBinding = PlaylistDestinationBinding.From(spotify.Link, peer), ReadScope = null });
        }
        if (receipts.Count == 0) return;

        // Keep Spotify's local position, but use the surviving YouTube entry
        // and its observation. The video itself has not moved on YouTube.
        var survivors = replacements.Values.Select(item => item.LocalEntryId!.Value).ToHashSet();
        current.RemoveAll(item => item.LocalEntryId is { } key && survivors.Contains(key));
        for (var index = 0; index < current.Count; index++)
            if (current[index].LocalEntryId is { } key && replacements.TryGetValue(key, out var survivor))
                current[index] = survivor;
        protectedEntries.ExceptWith(replacements.Keys);
        protectedEntries.ExceptWith(survivors);
        foreach (var (link, progress) in choices)
        {
            var before = progress.Count;
            foreach (var removed in replacements.Keys) progress.Remove(removed);
            if (progress.Count != before) link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress);
        }

        // A fold moves the surviving local entry to Spotify's position. Save
        // both orders so that finishing recovery cannot export that move.
        // An actual edit against a saved local order was excluded above.
        var acknowledged = youtube.Acknowledged!;
        var remoteOrder = acknowledged.Select(item => item.ExternalId!).ToArray();
        // Preserve unavailable positions among the untouched survivors. A
        // folded entry takes its new local position even across a hidden slot.
        var priorOrder = (youtube.YouTubeLocalOrder ?? remoteOrder).Where(id => !foldedVideos.Contains(id)).ToArray();
        var order = CaptureYouTubeLocalOrder(current, acknowledged, priorOrder, youtube.Deferred);
        youtube.YouTubeLocalOrder = order.SequenceEqual(remoteOrder) ? null : order;

        reads[reads.IndexOf(spotify)] = RebindSpotifyReceipts(spotify, receipts);

        bool HasSingleOccurrence(LinkRead read, PlaylistEntry entry, PlaylistEntry other)
        {
            var id = entry.TrackObservation!.ExternalId;
            var local = present[entry.TrackId].Single();
            if (local.LocalEntryId != entry.Id || local.ObservationId != entry.TrackObservationId
                || read.Snapshot.Tracks.Where(s => s.ExternalId == id).ToArray() is not [{ IsAvailable: true } slot]
                || read.Link.Service == "youtube" && (!IsStableYouTubeItemId(slot.RemoteItemId)
                    || read.Snapshot.Tracks.Count(s => s.RemoteItemId == slot.RemoteItemId) != 1)) return false;
            return Exact(read.Link.Service == "youtube" ? youtubeReceipts : read.Previous!) && Exact(read.Acknowledged!);

            bool Exact(List<PlaylistSyncItem> items) => items.Where(i => i.ExternalId == id
                    || i.TrackId == entry.TrackId || i.TrackId == other.TrackId
                    || i.DestinationBinding?.EntryId == entry.Id || i.DestinationBinding?.EntryId == other.Id)
                .ToArray() is [var item] && item.ExternalId == id && item.TrackId == entry.TrackId
                && item.ObservationId == entry.TrackObservationId && item.RemoteItemId == slot.RemoteItemId
                && (item.DestinationBinding is null || item.DestinationBinding == PlaylistDestinationBinding.From(read.Link, entry));
        }
    }

    private static LinkRead RebindSpotifyReceipts(LinkRead spotify, Dictionary<string, PlaylistSyncItem> receipts)
    {
        var slots = spotify.Snapshot.Tracks.Select(slot => receipts.TryGetValue(slot.ExternalId, out var receipt)
            ? slot with { TrackId = receipt.TrackId, ObservationId = receipt.ObservationId,
                DestinationBinding = receipt.DestinationBinding, ReadScope = null } : slot).ToArray();
        return spotify with
        {
            Snapshot = spotify.Snapshot with { Tracks = slots },
            Items = Rebind(spotify.Items), Acknowledged = Rebind(spotify.Acknowledged!), Previous = Rebind(spotify.Previous!),
            HeldMatches = spotify.HeldMatches.Where(h => h.Receipt.ExternalId is not { } id || !receipts.ContainsKey(id)).ToArray()
        };

        List<PlaylistSyncItem> Rebind(List<PlaylistSyncItem> items) => items.Select(item =>
            item.ExternalId is { } id && receipts.TryGetValue(id, out var receipt) ? receipt : item).ToList();
    }

    private static bool SameRecording(PlaylistEntry old, PlaylistEntry peer, string id, DateTimeOffset now)
    {
        if (old.TrackObservation is not { SourceType: "spotify", InputKind: ObservationInputKind.Public,
                ProviderCatalogItem: { AssociationMethod: "provider_origin" } source } original
            || original.ExternalId != id || source.SourceType != "spotify" || source.ExternalId != id
            || peer.TrackObservation is not { SourceType: "youtube" } video
            || !Automatic(old, original) || !Automatic(peer, video, source)
            || video.ProviderCatalogItem is { } publicVideo
                && (publicVideo.AssociationState == RecordingAssociationState.Conflicted
                    || publicVideo.VisibilityState == CatalogVisibility.Withdrawn
                    || ProviderCatalogPolicy.IsVerified(publicVideo, now) && publicVideo.TrackId != peer.TrackId)
            || old.Track is not { } previous || peer.Track is not { } candidate || previous.Id == candidate.Id
            || previous.VersionFlags != candidate.VersionFlags || !ProviderCatalogPolicy.IsVerified(source, now)
            || source.TrackId != candidate.Id || previous.ProviderItems.Any(item => ProviderCatalogPolicy.IsVerified(item, now))
            || candidate.ProviderItems.Any(item => item.SourceType == "spotify" && item.Id != source.Id
                && ProviderCatalogPolicy.IsVerified(item, now))) return false;

        var isrc = TrackIdentityResolver.NormalizeIsrc(previous.Isrc);
        return isrc is { Length: 12 } && char.IsAsciiLetter(isrc[0]) && char.IsAsciiLetter(isrc[1])
            && isrc.All(char.IsAsciiLetterOrDigit) && isrc[5..].All(char.IsAsciiDigit)
            && isrc == TrackIdentityResolver.NormalizeIsrc(candidate.Isrc)
            && (source.NormalizedIsrc is null || source.NormalizedIsrc == isrc)
            && (previous.MbidRecording is null || candidate.MbidRecording is null
                || string.Equals(previous.MbidRecording, candidate.MbidRecording, StringComparison.OrdinalIgnoreCase));

        static bool Automatic(PlaylistEntry entry, TrackObservation observation, ProviderCatalogItem? spotify = null)
        {
            if (observation.OwnerUserId != entry.OwnerUserId || observation.TrackId != entry.TrackId
                || observation.MatchStatus != TrackMatchingStatuses.Matched) return false;
            var provenance = ObservationInput.ReadMatchProvenance(observation);
            if (observation.AcceptedCandidateId is not { } accepted)
                return observation.MatchProvenanceJson is null
                    || provenance is { Kind: ObservationMatchKind.ExactProvider or ObservationMatchKind.OwnerSource or ObservationMatchKind.LocalMetadata };

            // Both the matcher and the owner can accept candidates. Only trust
            // an automatic video match to this exact verified Spotify revision.
            return spotify is not null && provenance?.Kind == ObservationMatchKind.Candidate
                && observation.Candidates.ToArray() is [var match] && match.Id == accepted && match.IsAccepted
                && match.TrackObservationId == observation.Id && match.CandidateSource == "spotify"
                && match.ExternalId == spotify.ExternalId && match.ProviderCatalogItemId == spotify.Id
                && match.ProviderCatalogRevision == spotify.Revision;
        }
    }
}
