using System.Security.Cryptography;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ClassifiedOccurrence = Cantaro.Api.Services.PlaylistMembershipStore.ClassifiedOccurrence;

namespace Cantaro.Api.Services;

public sealed record PlaylistHeldSong(int Position, Guid EntryId, string Reason, string Title, string? Artist,
    string? PlatformUrl, int? LocalPosition, string? OtherTitle, string? OtherArtist, int? OtherPosition,
    Guid? OtherEntryId = null, string? PreviewToken = null, string? Decision = null, bool CanMerge = false,
    string? VersionLabel = null, string? OtherVersionLabel = null);

internal static partial class PlaylistHeldSongs
{
    internal sealed record SourceStatus(int Count, DateTimeOffset ObservedAt, IReadOnlyList<PlaylistHeldSong>? HeldSongs,
        PlaylistOrderComparison? OrderComparison = null);

    internal sealed record Review(string EvidenceFingerprint, string Token, bool Kept, Guid Generation, long TokenVersion,
        Guid? Version, YouTubeMerge? Merge);

    internal static async Task<Dictionary<Guid, SourceStatus>> LoadAsync(ApplicationDbContext db, int userId,
        Guid playlistId, IReadOnlyList<ServicePlaylistMapping> mappings, CancellationToken ct, bool includeOrder = true,
        IMemoryCache? cache = null)
    {
        var activeLinks = mappings.Where(link => link.State == "active"
                && link.ConnectedServiceAccount is { ConnectionState: "connected" })
            .ToDictionary(link => link.Id);
        if (activeLinks.Count == 0) return [];

        var mappingIds = activeLinks.Keys.ToArray();
        var ownedEntries = OwnedEntries(db, userId, playlistId);
        var heldOccurrences = HeldOccurrences(db, ownedEntries);

        // Read snapshot and occurrences together so a replacement cannot pair slots with another generation.
        var rows = await (from snapshot in ScopedSnapshots(db, userId, playlistId)
            where mappingIds.Contains(snapshot.MappingId)
            join playlist in db.Playlists.AsNoTracking() on snapshot.PlaylistId equals playlist.Id
            join occurrence in ComparisonSlots(db, heldOccurrences) on snapshot.MappingId equals occurrence.MappingId into held
            from occurrence in held.DefaultIfEmpty()
            select new
            {
                Snapshot = snapshot, playlist.SyncRevision,
                Occurrence = occurrence == null ? (ClassifiedOccurrence?)null : new ClassifiedOccurrence(
                    occurrence.Position, occurrence.ExternalId, occurrence.RemoteItemId, occurrence.IsAvailable,
                    occurrence.EntryId, occurrence.IssueCode, occurrence.CandidateTrackId)
            }).ToListAsync(ct);

        // The link status was loaded separately. Discard a freshly rebound snapshot if its link changed since then.
        var scopedRows = rows.Where(row => MatchesLink(row.Snapshot, activeLinks[row.Snapshot.MappingId])).ToList();
        var statuses = new Dictionary<Guid, SourceStatus>();
        foreach (var row in scopedRows.DistinctBy(row => row.Snapshot.MappingId))
        {
            var snapshot = row.Snapshot;
            var link = activeLinks[snapshot.MappingId];
            var order = includeOrder && link.LastSyncStatus == "order_conflict" && link.PendingWriteJson is null
                && !(link.Service == "spotify" && link.LastSyncIssueCode is
                    PlaylistSyncIssue.UnavailableItems or PlaylistSyncIssue.VerificationPending)
                ? await PlaylistOrderComparison.ForStatusAsync(db, link, snapshot, row.SyncRevision, cache, ct) : null;
            statuses.Add(link.Id, new SourceStatus(snapshot.OccurrenceCount, snapshot.CompletedAt, null, order));
        }
        var classified = scopedRows.Where(row => row.Occurrence.HasValue)
            .Select(row => (row.Snapshot, row.SyncRevision, Occurrence: row.Occurrence!.Value)).ToArray();
        var heldRows = classified.Where(row => IsHeld(row.Occurrence)
            && row.Occurrence.Position < row.Snapshot.OccurrenceCount).ToList();
        if (heldRows.Count == 0) return statuses;

        var slots = heldRows.Select(row => row.Occurrence).ToArray();
        var entries = await LoadEntriesAsync(ownedEntries.Include(entry => entry.Track), slots, ct);
        var entriesById = entries.ToDictionary(entry => entry.Id);
        heldRows.RemoveAll(row => !entriesById.ContainsKey(row.Occurrence.EntryId!.Value));
        if (heldRows.Count == 0) return statuses;

        var entriesByTrack = ByTrack(entries.OrderBy(entry => entry.Position).ThenBy(entry => entry.Id));
        var trackIds = entries.Select(entry => entry.TrackId).OfType<Guid>()
            .Concat(slots.Select(slot => slot.CandidateTrackId).OfType<Guid>()).Distinct().ToArray();
        var now = DateTimeOffset.UtcNow;
        var heldMappingIds = heldRows.Where(row => row.Snapshot.IsClassified).Select(row => row.Snapshot.MappingId)
            .Distinct().ToArray();
        var saved = heldMappingIds.Length == 0 ? new Dictionary<(Guid, Guid), PlaylistRecordingDecision>()
            : await db.PlaylistRecordingDecisions.AsNoTracking()
                .Where(decision => heldMappingIds.Contains(decision.MappingId))
                .ToDictionaryAsync(decision => (decision.MappingId, decision.EntryId), ct);
        var sources = await ProviderCatalogPolicy.CurrentSources(db.ProviderCatalogItems.AsNoTracking(), now)
            .Where(item => trackIds.Contains(item.TrackId!.Value)).ToListAsync(ct);
        var publicFacts = sources.OrderBy(item => item.SourceType, StringComparer.Ordinal)
            .ThenBy(item => item.ExternalId, StringComparer.Ordinal).ToLookup(item => item.TrackId!.Value,
                item => ProviderCatalogPolicy.ReadFacts(item, now));

        var catalog = await LoadCatalogAsync(db, heldRows.Select(row => row.Occurrence.ExternalId)
            .Concat(entries.Select(entry => entry.TrackObservation?.ExternalId)), ct);
        var comparisonSlots = classified.ToLookup(row => row.Snapshot.MappingId, row => row.Occurrence);
        Task<MergeEvidence?>? mergeEvidence = null;

        foreach (var group in heldRows.GroupBy(row => row.Snapshot.MappingId))
        {
            var snapshot = group.First().Snapshot;
            var fingerprints = Fingerprints(snapshot, comparisonSlots[group.Key], entriesById, entriesByTrack, catalog, now);
            var songs = new List<PlaylistHeldSong>();
            foreach (var row in group.OrderBy(row => row.Occurrence.Position))
            {
                var occurrence = row.Occurrence;
                var entry = entriesById[occurrence.EntryId!.Value];
                var (title, artist) = Display(entry.TrackId, entry);
                var candidateId = occurrence.CandidateTrackId != entry.TrackId ? occurrence.CandidateTrackId : null;
                var otherEntry = candidateId is { } candidate ? entriesByTrack[candidate].FirstOrDefault() : null;
                var (otherTitle, otherArtist) = Display(candidateId, otherEntry);
                var url = occurrence.ExternalId is { } externalId
                    && catalog.GetValueOrDefault((snapshot.Service, externalId))?.VisibilityState != CatalogVisibility.Withdrawn
                    ? PlatformUrl(row.Snapshot.Service, externalId) : null;
                Review? review = null;
                if (fingerprints.TryGetValue(entry.Id, out var fingerprint))
                {
                    var decision = saved.GetValueOrDefault((group.Key, entry.Id));
                    YouTubeMerge? merge = null;
                    if (snapshot.Service == "youtube" && !IsKept(decision, fingerprint))
                    {
                        mergeEvidence ??= LoadMergeEvidenceAsync(db, userId, playlistId, heldRows
                            .Where(held => held.Snapshot is { Service: "youtube", IsClassified: true })
                            .Select(held => held.Occurrence).ToArray(), ct);
                        merge = ReviewYouTubeMerge(await mergeEvidence, snapshot, entry.Id, row.SyncRevision);
                    }
                    review = ToReview(snapshot, fingerprint, decision, merge);
                }
                string? version = null, otherVersion = null;
                if (snapshot.Service == "spotify" && entry.Track is { } savedTrack && otherEntry?.Track is { } catalogTrack
                    && savedTrack.VersionFlags != catalogTrack.VersionFlags)
                {
                    version = VersionLabel(savedTrack.VersionFlags);
                    otherVersion = VersionLabel(catalogTrack.VersionFlags);
                }
                songs.Add(new PlaylistHeldSong(occurrence.Position, entry.Id, occurrence.IssueCode!, title ?? "Unknown song",
                    artist, url, entry.Position, otherTitle, otherArtist, otherEntry?.Position, otherEntry?.Id,
                    review?.Token, review?.Kept == true ? "keep" : null, review?.Merge is not null, version, otherVersion));
            }

            statuses[group.Key] = statuses[group.Key] with { HeldSongs = songs };
        }

        return statuses;

        (string? Title, string? Artist) Display(Guid? trackId, PlaylistEntry? entry)
        {
            var facts = trackId is { } id ? publicFacts[id].FirstOrDefault(facts => facts is not null) : null;
            var observation = entry?.TrackObservation;
            var input = observation is not null && catalog.GetValueOrDefault((observation.SourceType, observation.ExternalId))
                ?.VisibilityState != CatalogVisibility.Withdrawn
                ? ObservationInput.Read(observation, userId, now) : null;
            var artist = facts?.Artist;
            if (string.IsNullOrWhiteSpace(artist) && facts?.ArtistCredits.Count > 0)
                artist = string.Join(", ", facts.ArtistCredits.Select(credit => credit.Name));
            return (facts?.Title ?? (input is null ? null : TrackObservationDisplayFormatter.GetQueueTitle(input, input.Metadata)),
                artist ?? (input is null ? null : TrackObservationDisplayFormatter.GetQueueArtist(input, input.Metadata)));
        }
    }

    private static string VersionLabel(TrackVersionFlags flags) =>
        flags == TrackVersionFlags.None ? "No version tag" : flags.ToString()
            .Replace("ACappella", "A cappella").Replace("RadioEdit", "Radio edit")
            .Replace("ReRecorded", "Re-recorded").Replace("SpedUp", "Sped up").Replace("AlternateTake", "Alternate take");

    internal static async Task<HashSet<Guid>> AcceptedAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        Guid generation, CancellationToken ct)
    {
        if (link.State != "active" || generation == Guid.Empty) return [];

        var snapshots = ScopedSnapshots(db, link.UserId, link.PlaylistId).Where(snapshot =>
            snapshot.MappingId == link.Id && snapshot.Generation == generation
            && snapshot.ConnectedServiceAccountId == link.ConnectedServiceAccountId
            && snapshot.ExternalAccountId == link.ExternalAccountId && snapshot.Service == link.Service
            && snapshot.ServicePlaylistId == link.ServicePlaylistId);
        var saved = await (from decision in db.PlaylistRecordingDecisions.AsNoTracking()
            join snapshot in snapshots on decision.MappingId equals snapshot.MappingId
            where snapshot.IsClassified && decision.Keep
            select decision).ToArrayAsync(ct);
        if (saved.Length == 0) return [];

        var (captured, fingerprints, _) = await LoadFingerprintsAsync(db, snapshots, link.UserId, link.PlaylistId,
            saved.Select(decision => decision.EntryId).ToArray(), ct);
        var accepted = saved.Where(decision => fingerprints.GetValueOrDefault(decision.EntryId) == decision.EvidenceFingerprint)
            .Select(decision => decision.EntryId).ToHashSet();
        return accepted.Count > 0 && captured is not null && await snapshots.AnyAsync(
            current => current.IsClassified && current.TokenVersion == captured.TokenVersion, ct) ? accepted : [];
    }

    internal static async Task<Review?> ReviewAsync(ApplicationDbContext db, Playlist playlist, Guid mappingId,
        Guid entryId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var snapshots = ScopedSnapshots(db, playlist.UserId, playlist.Id).Where(snapshot =>
            snapshot.MappingId == mappingId && db.Playlists.Any(current => current.Id == snapshot.PlaylistId
                && current.SyncLeaseId == playlist.SyncLeaseId && current.SyncLeaseExpiresAt > now
                && current.SyncRevision == playlist.SyncRevision));
        var (snapshot, fingerprints, slots) = await LoadFingerprintsAsync(db, snapshots, playlist.UserId, playlist.Id, [entryId], ct);
        if (snapshot is null || !fingerprints.TryGetValue(entryId, out var fingerprint)) return null;

        var saved = db.PlaylistRecordingDecisions.AsNoTracking().Where(decision => decision.EntryId == entryId);
        var checkedScope = await (from current in snapshots
            where current.IsClassified && current.Generation == snapshot.Generation && current.TokenVersion == snapshot.TokenVersion
            join decision in saved on current.MappingId equals decision.MappingId into matching
            from decision in matching.DefaultIfEmpty()
            select new { Decision = decision }).SingleOrDefaultAsync(ct);
        if (checkedScope is null) return null;
        var merge = snapshot.Service == "youtube" && !IsKept(checkedScope.Decision, fingerprint)
            ? ReviewYouTubeMerge(await LoadMergeEvidenceAsync(db, playlist.UserId, playlist.Id, slots, ct),
                snapshot, entryId, playlist.SyncRevision) : null;
        return ToReview(snapshot, fingerprint, checkedScope.Decision, merge);
    }

    private static bool IsKept(PlaylistRecordingDecision? saved, string fingerprint)
        => saved is { Keep: true } && saved.EvidenceFingerprint == fingerprint;

    private static Review ToReview(PlaylistSourceSnapshot snapshot, string fingerprint, PlaylistRecordingDecision? saved,
        YouTubeMerge? merge)
    {
        var current = saved?.EvidenceFingerprint == fingerprint ? saved : null;
        var token = merge is null
            ? Hash(new { snapshot.Generation, snapshot.TokenVersion, Fingerprint = fingerprint, Version = current?.Version })
            : Hash(new { snapshot.Generation, snapshot.TokenVersion, Fingerprint = fingerprint, Version = current?.Version,
                Merge = merge.Fingerprint });
        return new(fingerprint, token, current?.Keep == true, snapshot.Generation, snapshot.TokenVersion, saved?.Version, merge);
    }

    private static async Task<(PlaylistSourceSnapshot? Snapshot, Dictionary<Guid, string> Fingerprints, ClassifiedOccurrence[] Slots)> LoadFingerprintsAsync(
        ApplicationDbContext db, IQueryable<PlaylistSourceSnapshot> snapshots, int userId, Guid playlistId,
        Guid[] entryIds, CancellationToken ct)
    {
        var owned = OwnedEntries(db, userId, playlistId);
        var held = HeldOccurrences(db, owned).Where(slot => entryIds.Contains(slot.EntryId!.Value));
        var rows = await (from snapshot in snapshots
            where snapshot.IsClassified
            join slot in ComparisonSlots(db, held) on snapshot.MappingId equals slot.MappingId
            where slot.Position < snapshot.OccurrenceCount
            select new { Snapshot = snapshot, Slot = new ClassifiedOccurrence(slot.Position,
                slot.ExternalId, slot.RemoteItemId, slot.IsAvailable, slot.EntryId, slot.IssueCode, slot.CandidateTrackId) })
            .ToArrayAsync(ct);
        if (rows.Length == 0) return (null, [], []);

        var snapshotRow = rows[0].Snapshot;
        var slots = rows.Select(row => row.Slot).ToArray();
        var entries = await LoadEntriesAsync(owned, slots.Where(IsHeld).ToArray(), ct);
        var catalog = await LoadCatalogAsync(db, slots.Select(slot => slot.ExternalId), ct);
        return (snapshotRow, Fingerprints(snapshotRow, slots, entries.ToDictionary(entry => entry.Id), ByTrack(entries),
            catalog, DateTimeOffset.UtcNow), slots);
    }

    // Keep approval only while the same classified receipt and comparison survive.
    // An unclassified publication must not retire an approval for a later reread.
    internal static async Task PruneDecisionsAsync(ApplicationDbContext db, PlaylistSourceSnapshot snapshot,
        IReadOnlyList<ClassifiedOccurrence> classified, CancellationToken ct)
    {
        var saved = await db.PlaylistRecordingDecisions.AsTracking()
            .Where(decision => decision.MappingId == snapshot.MappingId).ToArrayAsync(ct);
        if (saved.Length == 0) return;

        var held = classified.Where(IsHeld).ToArray();
        var entries = held.Length == 0 ? []
            : await LoadEntriesAsync(OwnedEntries(db, snapshot.UserId, snapshot.PlaylistId), held, ct);
        var catalog = await LoadCatalogAsync(db, held.Select(slot => slot.ExternalId), ct);
        var fingerprints = Fingerprints(snapshot, classified, entries.ToDictionary(entry => entry.Id), ByTrack(entries),
            catalog, DateTimeOffset.UtcNow);
        db.PlaylistRecordingDecisions.RemoveRange(saved.Where(decision =>
            fingerprints.GetValueOrDefault(decision.EntryId) != decision.EvidenceFingerprint));
    }

    private static Dictionary<Guid, string> Fingerprints(PlaylistSourceSnapshot snapshot,
        IEnumerable<ClassifiedOccurrence> occurrences, IReadOnlyDictionary<Guid, PlaylistEntry> entries,
        ILookup<Guid, PlaylistEntry> entriesByTrack,
        IReadOnlyDictionary<(string Service, string ExternalId), ProviderCatalogItem> catalog, DateTimeOffset now)
    {
        var result = new Dictionary<Guid, string>();
        if (!snapshot.IsClassified) return result;

        var slots = occurrences.Where(slot => slot.Position >= 0 && slot.Position < snapshot.OccurrenceCount
            && slot.ExternalId != null).ToArray();
        // Spotify copies have no platform item ID. They are paired in
        // occurrence order only while this same group remains intact.
        var heldSources = slots.Where(IsHeld).Select(slot => slot.ExternalId!).ToHashSet(StringComparer.Ordinal);
        var copies = slots.Where(slot => heldSources.Contains(slot.ExternalId!))
            .GroupBy(slot => slot.ExternalId!, StringComparer.Ordinal).ToDictionary(group => group.Key, group =>
            (
                Count: group.Count(),
                Candidate: group.All(IsHeld) && group.Select(slot => slot.CandidateTrackId).Distinct().Take(2).Count() == 1
                    ? group.First().CandidateTrackId : null,
                Fingerprint: Hash(group.OrderBy(slot => slot.Position).Select(slot => slot.EntryId))
            ), StringComparer.Ordinal);
        foreach (var group in slots.Where(slot => slot.EntryId.HasValue).GroupBy(slot => slot.EntryId!.Value))
        {
            if (group.Take(2).ToArray() is not [var slot] || !IsHeld(slot) || slot.CandidateTrackId is not { } candidate
                || !entries.TryGetValue(group.Key, out var entry) || entry.TrackId == candidate
                || entry.TrackObservation is not { MatchStatus: TrackMatchingStatuses.Matched } observation
                || observation.OwnerUserId != snapshot.UserId || observation.SourceType != snapshot.Service
                || observation.ExternalId != slot.ExternalId || PlatformUrl(snapshot.Service, slot.ExternalId!) is null)
                continue;

            var source = catalog.GetValueOrDefault((snapshot.Service, slot.ExternalId!));
            if (source?.VisibilityState == CatalogVisibility.Withdrawn) continue;

            PlaylistEntry? companion = null;
            var sameSource = copies[slot.ExternalId!];
            if (snapshot.Service == "spotify")
            {
                if (slot.IssueCode != PlaylistSyncIssue.RecordingConflict || entry.TrackId is null
                    || observation.TrackId != entry.TrackId || observation.InputKind != ObservationInputKind.Public
                    || source is null || source.Id != observation.ProviderCatalogItemId || source.TrackId != candidate
                    || !ProviderCatalogPolicy.IsVerified(source, now) || sameSource.Candidate != candidate) continue;
            }
            else
            {
                if (snapshot.Service != "youtube" || slot.IssueCode != PlaylistSyncIssue.DuplicateMatch
                    || entry.TrackId is not null || observation.TrackId != candidate || sameSource.Count != 1
                    || !PlaylistSyncCoordinator.IsStableYouTubeItemId(slot.RemoteItemId)
                    || observation.ProviderCatalogItem?.VisibilityState == CatalogVisibility.Withdrawn
                    || source?.AssociationState == RecordingAssociationState.Conflicted
                    || ProviderCatalogPolicy.IsVerified(source, now) && source!.TrackId != candidate
                    || entriesByTrack[candidate].Take(2).ToArray() is not [var other]) continue;
                companion = other;
            }

            result.Add(entry.Id, Hash(new
            {
                snapshot.MappingId, snapshot.UserId, snapshot.PlaylistId, snapshot.ConnectedServiceAccountId,
                snapshot.ExternalAccountId, snapshot.Service, snapshot.ServicePlaylistId,
                Entry = EntryIdentity(entry), slot.IssueCode, slot.ExternalId, slot.RemoteItemId, Candidate = candidate,
                Companion = companion is null ? null : EntryIdentity(companion), Copies = sameSource.Fingerprint
            }));
        }

        return result;
    }

    private static object EntryIdentity(PlaylistEntry entry) => new
    {
        entry.Id, entry.TrackId, entry.TrackObservationId,
        ObservationService = entry.TrackObservation?.SourceType,
        ObservationExternalId = entry.TrackObservation?.ExternalId,
        ObservationRecording = entry.TrackObservation?.TrackId,
        ObservationCatalogItem = entry.TrackObservation?.ProviderCatalogItemId
    };

    private static IQueryable<PlaylistEntry> OwnedEntries(ApplicationDbContext db, int userId, Guid playlistId)
        => db.PlaylistEntries.IgnoreAutoIncludes().AsNoTracking().Where(entry => entry.PlaylistId == playlistId
            && entry.OwnerUserId == userId && entry.Playlist!.UserId == userId);

    private static IQueryable<PlaylistSourceSnapshot> ScopedSnapshots(ApplicationDbContext db, int userId, Guid playlistId)
        => from snapshot in db.PlaylistSourceSnapshots.AsNoTracking()
           join link in db.ServicePlaylistMappings.IgnoreAutoIncludes().AsNoTracking() on snapshot.MappingId equals link.Id
           where link.State == "active" && link.UserId == userId && link.PlaylistId == playlistId && link.Playlist!.UserId == userId
               && snapshot.UserId == link.UserId && snapshot.PlaylistId == link.PlaylistId
               && snapshot.ConnectedServiceAccountId == link.ConnectedServiceAccountId
               && snapshot.Service == link.Service && snapshot.ServicePlaylistId == link.ServicePlaylistId
               && snapshot.ExternalAccountId == link.ExternalAccountId && link.ExternalAccountId != ""
               && link.ConnectedServiceAccount != null && link.ConnectedServiceAccount.ConnectionState == "connected"
               && link.ConnectedServiceAccount.UserId == userId && link.ConnectedServiceAccount.Service == link.Service
               && link.ConnectedServiceAccount.ExternalAccountId == snapshot.ExternalAccountId
               && link.ConnectedServiceAccount.TokenVersion == snapshot.TokenVersion
           select snapshot;

    private static IQueryable<PlaylistSourceOccurrence> HeldOccurrences(ApplicationDbContext db, IQueryable<PlaylistEntry> owned)
        => db.PlaylistSourceOccurrences.AsNoTracking().Where(slot => slot.IsAvailable && slot.EntryId != null && slot.Position >= 0
            && (slot.IssueCode == PlaylistSyncIssue.RecordingConflict || slot.IssueCode == PlaylistSyncIssue.DuplicateMatch)
            && owned.Any(entry => entry.Id == slot.EntryId));

    // Include other copies so a newly ambiguous occurrence invalidates the comparison.
    private static IQueryable<PlaylistSourceOccurrence> ComparisonSlots(ApplicationDbContext db,
        IQueryable<PlaylistSourceOccurrence> held)
        => db.PlaylistSourceOccurrences.AsNoTracking().Where(slot => held.Any(candidate =>
            slot.MappingId == candidate.MappingId && (slot.Position == candidate.Position
                || slot.ExternalId != null && slot.ExternalId == candidate.ExternalId)));

    private static bool IsHeld(ClassifiedOccurrence slot) => slot.IsAvailable && slot.Position >= 0 && slot.EntryId != null
        && slot.IssueCode is PlaylistSyncIssue.RecordingConflict or PlaylistSyncIssue.DuplicateMatch;

    private static ILookup<Guid, PlaylistEntry> ByTrack(IEnumerable<PlaylistEntry> entries)
        => entries.Where(entry => entry.TrackId.HasValue).ToLookup(entry => entry.TrackId!.Value);

    private static async Task<Dictionary<(string, string), ProviderCatalogItem>> LoadCatalogAsync(ApplicationDbContext db,
        IEnumerable<string?> externalIds, CancellationToken ct)
    {
        var ids = externalIds.OfType<string>().Distinct().ToArray();
        return ids.Length == 0 ? [] : await db.ProviderCatalogItems.AsNoTracking()
            .Where(item => ids.Contains(item.ExternalId)).ToDictionaryAsync(item => (item.SourceType, item.ExternalId), ct);
    }

    private static Task<List<PlaylistEntry>> LoadEntriesAsync(IQueryable<PlaylistEntry> owned, ClassifiedOccurrence[] slots,
        CancellationToken ct)
    {
        var entryIds = slots.Select(slot => slot.EntryId).OfType<Guid>().Distinct().ToArray();
        var candidateIds = slots.Select(slot => slot.CandidateTrackId).OfType<Guid>().Distinct().ToArray();
        return owned.Where(entry => entryIds.Contains(entry.Id) || (entry.TrackId != null && candidateIds.Contains(entry.TrackId.Value)))
            .Include(entry => entry.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem).ToListAsync(ct);
    }

    private static string Hash<T>(T evidence) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));

    private static bool MatchesLink(PlaylistSourceSnapshot snapshot, ServicePlaylistMapping link) =>
        snapshot.UserId == link.UserId && snapshot.PlaylistId == link.PlaylistId
        && snapshot.ConnectedServiceAccountId == link.ConnectedServiceAccountId
        && snapshot.Service == link.Service && snapshot.ServicePlaylistId == link.ServicePlaylistId
        && snapshot.ExternalAccountId == link.ExternalAccountId && link.ConnectedServiceAccount is { } account
        && account.Id == snapshot.ConnectedServiceAccountId && account.UserId == snapshot.UserId
        && account.Service == snapshot.Service && account.ExternalAccountId == snapshot.ExternalAccountId
        && account.TokenVersion == snapshot.TokenVersion;

    private static string? PlatformUrl(string service, string externalId) => service switch
    {
        "spotify" when externalId.Length == 22 && externalId.All(char.IsAsciiLetterOrDigit) =>
            $"https://open.spotify.com/track/{externalId}",
        "youtube" when externalId.Length == 11 && externalId.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_') =>
            $"https://www.youtube.com/watch?v={externalId}",
        _ => null
    };
}
