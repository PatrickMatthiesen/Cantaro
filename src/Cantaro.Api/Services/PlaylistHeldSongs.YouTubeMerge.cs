using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using ClassifiedOccurrence = Cantaro.Api.Services.PlaylistMembershipStore.ClassifiedOccurrence;

namespace Cantaro.Api.Services;

internal static partial class PlaylistHeldSongs
{
    internal sealed record YouTubeMerge(string Fingerprint, Guid SurvivorId, int Position,
        PlaylistSyncBaseline Baseline, bool HasOtherHolds);

    private sealed record MergeLink(ServicePlaylistMapping Link, PlaylistSyncBaseline? Baseline,
        Dictionary<Guid, PlaylistMatchingResult> Progress);

    private sealed record MergeEvidence(MergeLink[] Links, PlaylistSourceOccurrence[] Slots, PlaylistEntry[] Entries,
        HashSet<Guid> SharedObservations, ProviderCatalogItem[] Catalog, ILookup<Guid, string> MatchedVideos);

    private static async Task<MergeEvidence?> LoadMergeEvidenceAsync(ApplicationDbContext db, int userId, Guid playlistId,
        ClassifiedOccurrence[] comparisons, CancellationToken ct)
    {
        if (comparisons.Length == 0) return null;
        var links = await db.ServicePlaylistMappings.IgnoreAutoIncludes().AsNoTracking()
            .Include(link => link.ConnectedServiceAccount)
            .Where(link => link.PlaylistId == playlistId && link.UserId == userId && link.State != "unlinked")
            .OrderBy(link => link.Id).ToArrayAsync(ct);
        if (links.Any(link => link.PendingWriteJson is not null || link.InitialMode is not null
                || link.LastSyncIssueCode is PlaylistSyncIssue.WriteUncertain or PlaylistSyncIssue.LinkedWriteUncertain))
            return null;

        var mappingIds = links.Select(link => link.Id).ToArray();
        var slots = await db.PlaylistSourceOccurrences.AsNoTracking()
            .Where(slot => mappingIds.Contains(slot.MappingId)).ToArrayAsync(ct);
        var owned = OwnedEntries(db, userId, playlistId);
        var entries = await LoadEntriesAsync(owned, comparisons, ct);
        var observations = entries.Where(entry => entry.TrackId == null).Select(entry => entry.TrackObservationId)
            .OfType<Guid>().Distinct().ToArray();
        var sharedObservations = await owned.Where(entry => entry.TrackObservationId != null
                && observations.Contains(entry.TrackObservationId.Value)).GroupBy(entry => entry.TrackObservationId!.Value)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSetAsync(ct);
        var trackIds = comparisons.Select(slot => slot.CandidateTrackId).OfType<Guid>().Distinct().ToArray();
        var youtubeIds = links.Where(link => link.Service == "youtube").Select(link => link.Id).ToHashSet();
        var videos = slots.Where(slot => youtubeIds.Contains(slot.MappingId)).Select(slot => slot.ExternalId)
            .OfType<string>().Distinct().ToArray();
        var heldVideos = comparisons.Select(slot => slot.ExternalId).OfType<string>().Distinct().ToArray();
        var catalog = await db.ProviderCatalogItems.AsNoTracking().Where(item => item.SourceType == "youtube"
                && (heldVideos.Contains(item.ExternalId) || item.TrackId != null && trackIds.Contains(item.TrackId.Value)
                    && videos.Contains(item.ExternalId)))
            .OrderBy(item => item.ExternalId).ToArrayAsync(ct);
        var matchedVideos = await db.TrackObservations.Where(item => item.OwnerUserId == userId && item.SourceType == "youtube"
                && item.TrackId != null && trackIds.Contains(item.TrackId.Value) && item.MatchStatus == TrackMatchingStatuses.Matched
                && videos.Contains(item.ExternalId)).Select(item => new { TrackId = item.TrackId!.Value, item.ExternalId }).ToArrayAsync(ct);
        var mergeLinks = new List<MergeLink>(links.Length);
        foreach (var link in links)
        {
            PlaylistSyncBaseline? baseline;
            try { baseline = await PlaylistReceiptStore.ReadAsync(db, link, ct); }
            catch (Exception ex) when (ex is JsonException or PlatformApiException { Code: "remote_changed" }) { return null; }
            if (baseline?.TrackWrite is not null) return null;
            mergeLinks.Add(new(link, baseline, PlaylistMatchingProgress.Read(link.MatchingProgressJson)));
        }
        return new(mergeLinks.ToArray(), slots, entries.ToArray(), sharedObservations, catalog,
            matchedVideos.ToLookup(item => item.TrackId, item => item.ExternalId));
    }

    private static YouTubeMerge? ReviewYouTubeMerge(MergeEvidence? evidence, PlaylistSourceSnapshot snapshot, Guid entryId, long revision)
    {
        if (evidence is null || evidence.Links.FirstOrDefault(item => item.Link.Id == snapshot.MappingId)?.Link is not
                { State: "active", Service: "youtube", ConnectedServiceAccount.ConnectionState: "connected" } youtube
            || !MatchesLink(snapshot, youtube)) return null;

        var youtubeSlots = evidence.Slots.Where(slot => slot.MappingId == youtube.Id).ToArray();
        if (youtubeSlots.Length != snapshot.OccurrenceCount
            || youtubeSlots.Any(slot => slot.Position < 0 || slot.Position >= snapshot.OccurrenceCount)
            || youtubeSlots.Where(slot => slot.EntryId == entryId).ToArray() is not
                [{ IsAvailable: true, IssueCode: PlaylistSyncIssue.DuplicateMatch,
                    ExternalId: { } video, RemoteItemId: { } remoteItem, CandidateTrackId: { } trackId } held]
            || !PlaylistSyncCoordinator.IsStableYouTubeItemId(remoteItem)
            || youtubeSlots.Any(slot => slot.Position != held.Position && (slot.ExternalId == video || slot.RemoteItemId == remoteItem)))
            return null;

        var source = evidence.Entries.FirstOrDefault(entry => entry.Id == entryId);
        var now = DateTimeOffset.UtcNow;
        if (source is not { TrackId: null, TrackObservation: { SourceType: "youtube", TrackId: not null,
                MatchStatus: TrackMatchingStatuses.Matched } observation }
            || observation.OwnerUserId != snapshot.UserId || observation.ExternalId != video || observation.TrackId != trackId
            || evidence.Entries.Where(entry => entry.TrackId == trackId).ToArray() is not [var survivor]
            || survivor.TrackObservation is { } survivorSource && (survivorSource.OwnerUserId != snapshot.UserId
                || survivorSource.TrackId != trackId || IsConflicted(survivorSource.ProviderCatalogItem, trackId, now))
            || IsConflicted(observation.ProviderCatalogItem, trackId, now)
            || evidence.SharedObservations.Contains(observation.Id))
            return null;

        if (evidence.Slots.Any(slot => slot.MappingId == youtube.Id && slot.EntryId == survivor.Id
            || (slot.MappingId != youtube.Id || slot.Position != held.Position)
                && (slot.EntryId == source.Id || slot.IssueCode != null && (slot.EntryId == survivor.Id || slot.CandidateTrackId == trackId))))
            return null;

        var videos = youtubeSlots.Select(slot => slot.ExternalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var catalog = evidence.Catalog.Where(item => item.ExternalId == video || item.TrackId == trackId
            && videos.Contains(item.ExternalId)).ToArray();
        if (catalog.Any(item => item.ExternalId == video ? IsConflicted(item, trackId, now) : ProviderCatalogPolicy.IsVerified(item, now))
            || evidence.MatchedVideos[trackId].Any(id => id != video && videos.Contains(id)))
            return null;

        PlaylistSyncBaseline? baseline = null;
        var receiptPosition = -1;
        foreach (var (link, receipt, progress) in evidence.Links)
        {
            if (progress.TryGetValue(source.Id, out var saved) && IsScopedChoice(saved, link, source) && saved.ManualConfirmation)
                return null;
            if (receipt?.DeferredRemovals?.Any(removal => removal.EntryId == source.Id
                || removal.EntryId == survivor.Id || removal.TrackId == trackId || removal.ObservationId == observation.Id) == true)
                return null;

            if (link.Id != youtube.Id)
            {
                if (receipt?.HeldRecordings?.Any(pair => pair.Key == source.Id || pair.Key == survivor.Id || pair.Value == trackId) == true
                    || receipt?.Items?.Any(item => item.DestinationBinding?.EntryId == source.Id || item.ObservationId == observation.Id
                        || item.DestinationBinding?.EntryId == survivor.Id && (item.DestinationBinding != PlaylistDestinationBinding.From(link, survivor)
                            || item.TrackId != trackId || item.ObservationId != survivor.TrackObservationId
                            || evidence.Slots.Any(slot => slot.MappingId == link.Id && !slot.IsAvailable
                                && (slot.EntryId == survivor.Id || item.ExternalId != null && slot.ExternalId == item.ExternalId)))) == true)
                    return null;
                continue;
            }

            if (receipt?.Items is null || survivor.TrackObservationId is { } survivorObservationId
                    && receipt.ProtectedYouTubeObservations?.Contains(survivorObservationId) == true
                || receipt.HeldRecordings?.Any(pair => pair.Key == survivor.Id
                || pair.Key == source.Id && pair.Value != trackId || pair.Key != source.Id && pair.Value == trackId) == true
                || progress.TryGetValue(survivor.Id, out var choice) && IsScopedChoice(choice, link, survivor)
                    && choice.ExternalId is { } chosenVideo && chosenVideo != video && (choice.ManualConfirmation || videos.Contains(chosenVideo))
                || progress.Values.Any(proof => proof.ManualConfirmation && proof.ExternalId == video
                    && proof.Scope is { } scope && scope.EntryId != survivor.Id && scope.EntryId != source.Id
                    && proof.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
                    && scope == PlaylistMatchingProgress.ScopeFor(link, new PlaylistEntry { Id = scope.EntryId })))
                return null;

            baseline = receipt;
            for (var index = 0; index < receipt.Items.Count; index++)
            {
                var item = receipt.Items[index];
                if (item.DestinationBinding?.EntryId == survivor.Id || item.TrackId == trackId) return null;
                if (item.DestinationBinding?.EntryId != source.Id && item.ObservationId != observation.Id
                    && item.ExternalId != video && item.RemoteItemId != remoteItem) continue;
                if (receiptPosition >= 0 || item is not { TrackId: null, Service: "youtube" }
                    || item.ObservationId != observation.Id || item.ExternalId != video || item.RemoteItemId != remoteItem
                    || item.DestinationBinding != (PlaylistDestinationBinding.From(link, source) with { ObservationTrackId = null }))
                    return null;
                receiptPosition = index;
            }
        }

        if (baseline is null || receiptPosition < 0) return null;
        var items = baseline.Items.ToList();
        items[receiptPosition] = items[receiptPosition] with { TrackId = trackId, ObservationId = survivor.TrackObservationId,
            DestinationBinding = PlaylistDestinationBinding.From(youtube, survivor) };
        var remainingHolds = baseline.HeldRecordings?.Where(pair => pair.Key != source.Id).ToDictionary();
        var merged = baseline with { Items = items, HeldRecordings = remainingHolds is { Count: > 0 } ? remainingHolds : null };
        var fingerprint = Hash(new
        {
            revision, held.Position, held.ExternalId, held.RemoteItemId, ReceiptPosition = receiptPosition,
            Source = EntryIdentity(source), SourcePosition = source.Position, observation.UpdatedAt,
            Survivor = EntryIdentity(survivor), SurvivorPosition = survivor.Position,
            Catalog = catalog.Select(item => new { item.Id, item.Revision, item.AssociationRevision }),
            Links = evidence.Links.Select(item => new { item.Link.Id, item.Link.State, item.Link.ConnectedServiceAccountId,
                TokenVersion = item.Link.ConnectedServiceAccount?.TokenVersion, item.Link.ExternalAccountId, item.Link.ServicePlaylistId,
                item.Link.BaselineJson, item.Link.MatchingProgressJson })
        });
        return new(fingerprint, survivor.Id, held.Position, merged,
            remainingHolds is { Count: > 0 } || youtubeSlots.Any(slot => slot.Position != held.Position && slot.IssueCode is not null));
    }

    private static bool IsConflicted(ProviderCatalogItem? item, Guid trackId, DateTimeOffset now)
        => item is { VisibilityState: CatalogVisibility.Withdrawn } or { AssociationState: RecordingAssociationState.Conflicted }
            || ProviderCatalogPolicy.IsVerified(item, now) && item!.TrackId != trackId;

    private static bool IsScopedChoice(PlaylistMatchingResult saved, ServicePlaylistMapping link, PlaylistEntry entry)
        => saved.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
            && saved.Scope == PlaylistMatchingProgress.ScopeFor(link, entry);
}
