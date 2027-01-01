using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    // A matched destination describes membership and the evidence required
    // to send it. Keeping a slot never authorizes exporting that song again.
    private sealed record MatchedDestination(Guid EntryId, string ExternalId, PlaylistSyncItem Member,
        bool MembershipOnly, bool RetainedAcknowledgment);

    private sealed record MatchedPlaylist(long Revision, List<PlaylistEntry> Entries,
        List<MatchedDestination> Destinations, int Unresolved, Dictionary<Guid, PlaylistMatchingResult> Progress,
        Dictionary<Guid, PlaylistSyncItem> RetainedScopedYouTube, HashSet<string> AbsentProtectedYouTubeVideos,
        bool ResolvedTracks);

    private static IEnumerable<string> ProtectedYouTubeVideos(LinkRead read, List<PlaylistEntry> entries)
        => read.ProtectedYouTubeObservations is { Count: > 0 } guarded
            ? entries.Where(entry => read.YouTubeRecovery != YouTubeRecoveryMode.None || entry.TrackId is null)
                .Select(entry => entry.TrackObservation).OfType<TrackObservation>()
                .Where(source => source.SourceType == "youtube" && guarded.Contains(source.Id))
                .Select(source => source.ExternalId)
            : [];

    // Search in bounded batches and checkpoint the results. Only a complete
    // projection can reach a writer. This phase performs no playlist writes.
    private async Task<MatchedPlaylist?> MatchPlaylistAsync(Playlist playlist, LinkRead read, List<PlaylistEntry> entries, CancellationToken ct)
    {
        var link = read.Link;
        var provider = Provider(link.Service);
        link.LastSyncStatus = "running";
        link.LastError = null;
        var resolutions = new Dictionary<Guid, string?>();
        var available = read.Items.Select((item, index) => (Item: item, Index: index))
            .ToLookup(item => item.Item.Identity);
        var consumed = new HashSet<int>();
        var progress = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
        var entriesById = entries.ToDictionary(entry => entry.Id);
        var unavailable = read.Link.Service == "youtube" ? UnavailableTrackIds(read.Snapshot).ToHashSet(StringComparer.Ordinal) : [];
        var absentProtectedYouTubeVideos = ProtectedYouTubeVideos(read, entries).ToHashSet(StringComparer.Ordinal);
        if (absentProtectedYouTubeVideos.Count > 0)
            absentProtectedYouTubeVideos.ExceptWith(read.Snapshot.Tracks.Select(item => item.ExternalId));
        var protectedEntries = UnavailableEntries(read, entries, unavailable, out var exactUnavailableEntries);
        protectedEntries.UnionWith(entries.Where(entry => progress.TryGetValue(entry.Id, out var saved)
            && saved.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
            && saved.Scope == PlaylistMatchingProgress.ScopeFor(link, entry)
            && saved.ExternalId is { } id && unavailable.Contains(id)).Select(entry => entry.Id));
        foreach (var obsolete in progress.Keys.Where(id => !entriesById.ContainsKey(id)).ToList()) progress.Remove(obsolete);
        var attachedIds = entries.ToDictionary(entry => entry.Id, entry => AttachedDestinationId(entry, link.Service, playlist.UserId));
        var restrictions = await PlaylistDestinationIdentityEvidence.LoadRestrictionsAsync(db, playlist.UserId, link.Service,
            progress.Values.Select(saved => saved.ExternalId).Concat(read.Items.Select(item => item.ExternalId))
                .Concat(attachedIds.Values).OfType<string>(), clock.GetUtcNow(), ct);
        foreach (var (entryId, saved) in progress.ToArray())
            if (saved.ExternalId is { } id
                && PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, id, entriesById[entryId].TrackId))
                progress.Remove(entryId);
        var claims = link.Service == "spotify" ? ReadSpotifyDestinationClaims(read, entries) : null;
        if (claims is not null)
        {
            // Reserve manual choices and exact provider sources before automatic
            // checkpoints so the result does not depend on lookup order.
            foreach (var entry in entries)
                if (progress.TryGetValue(entry.Id, out var manual) && manual.ManualConfirmation
                    && manual.ExternalId is { } id && PlaylistMatchingProgress.CanReuse(manual, entry, link))
                    RecordClaim(id, entry);
            foreach (var entry in entries)
                if (attachedIds[entry.Id] is { } id && CanSelect(entry, id)
                    && !PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, id, entry.TrackId))
                    RecordClaim(id, entry);
            foreach (var entry in entries)
            {
                if (!progress.TryGetValue(entry.Id, out var saved) || saved.ManualConfirmation
                    || saved.ExternalId is not { } id || !PlaylistMatchingProgress.CanReuse(saved, entry, link))
                    continue;
                if (CanSelect(entry, id)) RecordClaim(id, entry);
                else progress.Remove(entry.Id);
            }
        }
        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress);
        var completed = entries.Where(entry => attachedIds[entry.Id] is { } id
                && CanSelect(entry, id)
                && !PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, id, entry.TrackId)
            || progress.TryGetValue(entry.Id, out var saved)
                && PlaylistMatchingProgress.CanReuse(saved, entry, link))
            .Select(entry => entry.Id).ToHashSet();
        link.MatchingTotalCount = entries.Count;
        link.MatchingProcessedCount = completed.Count;
        await db.SaveChangesAsync(ct);
        var batchStarted = clock.GetTimestamp();
        var searched = 0;
        var checkedManualChoice = false;
        var remainingEntries = entriesById.Keys.ToHashSet();
        var retainedAcknowledgements = new HashSet<Guid>();
        var retainedScopedYouTube = new Dictionary<Guid, PlaylistSyncItem>();
        var deferredEntries = new HashSet<Guid>();
        var excludedEntries = new HashSet<Guid>();
        var retainedExcluded = new Dictionary<Guid, PlaylistSyncItem>();
        var associations = await LoadExportEvidenceAsync(playlist, entries, ct);
        try
        {
            foreach (var entry in entries)
            {
                remainingEntries.Remove(entry.Id);
                string? id;
                var acknowledgedOnly = false;
                var searchedEntry = false;
                try
                {
                    var identity = PlaylistSyncItem.From(entry).Identity;
                    var attachedId = AttachedDestinationId(entry, link.Service, playlist.UserId);
                    // A missing reference has only local membership, including
                    // when its observation was enriched between recovery attempts.
                    if (entry.TrackObservation is { SourceType: "youtube" } source
                        && absentProtectedYouTubeVideos.Contains(source.ExternalId))
                    {
                        resolutions[entry.Id] = null;
                        completed.Add(entry.Id);
                        link.MatchingProcessedCount = completed.Count;
                        continue;
                    }
                    if (protectedEntries.Contains(entry.Id)
                        || attachedId is not null && unavailable.Contains(attachedId))
                    {
                        // A confirmed unavailable entry already has its own slot.
                        // Leave readable siblings for their separate entries.
                        var readable = exactUnavailableEntries.Contains(entry.Id)
                            ? (playlist.AllowDuplicateTracks ? null : TakeOccurrence(scopedYouTubeOnly: true))
                            : TakeOccurrence();
                        if (IsScopedYouTube(readable)) retainedScopedYouTube.Add(entry.Id, readable!);
                        if (readable is not null) retainedExcluded.Add(entry.Id, readable);
                        deferredEntries.Add(entry.Id);
                        resolutions[entry.Id] = readable?.ExternalId;
                        completed.Add(entry.Id);
                        link.MatchingProcessedCount = completed.Count;
                        continue;
                    }
                    // Resolving an unmatched observation can consolidate two local
                    // rows before write validation. Defer that work during recovery.
                    var deferMatch = read.YouTubeRecovery != YouTubeRecoveryMode.None && entry.TrackId is null;
                    var exportEligible = await CanExportFromObservationAsync(entry, associations, playlist.UserId, ct);
                    // Revalidate durable choices through the resolver before a read or attached shortcut.
                    var manualChoice = !deferMatch && exportEligible && progress.TryGetValue(entry.Id, out var confirmed)
                        && confirmed.ManualConfirmation && PlaylistMatchingProgress.CanReuse(confirmed, entry, link);
                    checkedManualChoice |= manualChoice;
                    var confirmedId = manualChoice ? await provider.ResolveConfirmedAsync(read.Account, entry, ct) : null;
                    if (manualChoice && confirmedId is null)
                    {
                        progress.Remove(entry.Id);
                        manualChoice = false;
                    }
                    // A blocked replacement must not remove the video already
                    // in the playlist or overwrite the owner's saved choice.
                    var blockedChoice = confirmedId is not null && absentProtectedYouTubeVideos.Contains(confirmedId);
                    var occurrence = TakeOccurrence(manualChoice && !blockedChoice, confirmedId);
                    if (deferMatch && exportEligible && occurrence is null)
                    {
                        resolutions[entry.Id] = null;
                        completed.Add(entry.Id);
                        link.MatchingProcessedCount = completed.Count;
                        continue;
                    }
                    var scopedYouTube = IsScopedYouTube(occurrence);
                    if (scopedYouTube) retainedScopedYouTube.Add(entry.Id, occurrence!);
                    if (!scopedYouTube && occurrence?.ExternalId is { } readableId && unavailable.Contains(readableId))
                    {
                        retainedExcluded.Add(entry.Id, occurrence);
                        deferredEntries.Add(entry.Id);
                        resolutions[entry.Id] = readableId;
                        completed.Add(entry.Id);
                        link.MatchingProcessedCount = completed.Count;
                        continue;
                    }
                    if (!exportEligible || occurrence?.ExternalId is { } occurrenceId
                        && (blockedChoice || PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, occurrenceId, entry.TrackId)))
                    {
                        // Keep an observed occurrence, but do not derive fresh
                        // matching permission or export provenance from it.
                        excludedEntries.Add(entry.Id);
                        if (occurrence is not null) retainedExcluded.Add(entry.Id, occurrence);
                        resolutions[entry.Id] = occurrence?.ExternalId;
                        completed.Add(entry.Id);
                        link.MatchingProcessedCount = completed.Count;
                        continue;
                    }
                    // A revalidated manual choice needs durable provenance even when the occurrence is already present.
                    acknowledgedOnly = !manualChoice && occurrence is not null
                        && (occurrence.DestinationBinding is not null || occurrence.ReadScope is not null);
                    if (acknowledgedOnly && (occurrence?.DestinationBinding is not null || scopedYouTube))
                        retainedAcknowledgements.Add(entry.Id);
                    if (manualChoice) id = confirmedId;
                    else if (occurrence is not null) id = occurrence.ExternalId;
                    else if (attachedId is not null && CanSelect(entry, attachedId)
                        && !PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, attachedId, entry.TrackId)) id = attachedId;
                    else if (progress.TryGetValue(entry.Id, out var saved)
                        && PlaylistMatchingProgress.CanReuse(saved, entry, link)
                        && (saved.ExternalId is null || CanSelect(entry, saved.ExternalId)))
                        id = saved.ExternalId;
                    else if (entry.TrackId is null && entry.TrackObservation is
                        { TrackId: null, InputKind: ObservationInputKind.Reference, SourceType: "youtube" }
                        && link.Service == "spotify")
                        // No recording or metadata to search. Keep this unresolved
                        // without spending a lookup slot and forcing a new remote read.
                        id = null;
                    else
                    {
                        // Return to the scheduler between batches. Do not write a partially
                        // searched list, since that could temporarily remove unresolved songs.
                        if (!TryStartLookup())
                        {
                            await SaveMatchingProgressAsync(link, progress, ct);
                            return null;
                        }
                        searchedEntry = true;
                        id = await ResolveDestinationAsync(entry);
                    }

                    PlaylistSyncItem? TakeOccurrence(bool requireId = false, string? requiredId = null, bool scopedYouTubeOnly = false)
                    {
                        var candidates = available[identity].Where(item => !consumed.Contains(item.Index)
                            && (!requireId || item.Item.ExternalId == requiredId)
                            && (!scopedYouTubeOnly || IsScopedYouTube(item.Item)));
                        bool CanConsume(PlaylistSyncItem item) => item.DestinationBinding is not { } binding
                            || binding.EntryId == entry.Id || !remainingEntries.Contains(binding.EntryId);
                        var match = candidates.FirstOrDefault(item => item.Item.DestinationBinding?.EntryId == entry.Id);
                        if (match.Item is null && entry.TrackObservationId is { } observationId)
                            match = candidates.FirstOrDefault(item => CanConsume(item.Item) && item.Item.ObservationId == observationId);
                        if (match.Item is null) match = candidates.FirstOrDefault(item => CanConsume(item.Item));
                        if (match.Item is not null) consumed.Add(match.Index);
                        return match.Item;
                    }
                }
                catch (PlatformApiException ex) when (ex.Code is "no_match" or "ambiguous_match") { id = null; }
                // Another row can resolve to the missing video through its catalog,
                // a saved choice or a search. Keep the choice for a later sync.
                if (id is not null && (absentProtectedYouTubeVideos.Contains(id)
                    || unavailable.Contains(id) && !retainedScopedYouTube.ContainsKey(entry.Id)))
                {
                    if (unavailable.Contains(id)) deferredEntries.Add(entry.Id);
                    resolutions[entry.Id] = null;
                    completed.Add(entry.Id);
                    link.MatchingProcessedCount = completed.Count;
                    continue;
                }
                if (id is not null) RecordClaim(id, entry);
                resolutions[entry.Id] = id;
                // Resolution may have attached a canonical track and enriched its metadata.
                // Checkpoint that saved state so our own update does not invalidate the result.
                var resolvedEntry = searchedEntry
                    ? await MatchingEntries(playlist).SingleOrDefaultAsync(item => item.Id == entry.Id, ct) : entry;
                if (resolvedEntry is not null)
                {
                    // An acknowledged read cannot refresh stale outbound permission.
                    // Keep its old proof until a fresh resolution authorizes a new export.
                    if (!acknowledgedOnly && (!progress.TryGetValue(entry.Id, out var confirmed)
                        || !PlaylistMatchingProgress.CanReuse(confirmed, resolvedEntry, link)
                        || confirmed.ExternalId != id))
                        progress[entry.Id] = PlaylistMatchingProgress.Create(link, resolvedEntry, id);
                    completed.Add(entry.Id);
                }
                else
                {
                    progress.Remove(entry.Id);
                    completed.Remove(entry.Id);
                }
                link.MatchingProcessedCount = completed.Count;
                if (searchedEntry && searched % 10 == 0) await SaveMatchingProgressAsync(link, progress, ct);
            }
        }
        catch
        {
            await CheckpointAfterFailureAsync(link, progress);
            throw;
        }
        await SaveMatchingProgressAsync(link, progress, ct);

        bool TryStartLookup()
        {
            if (searched < 25 && clock.GetElapsedTime(batchStarted) < TimeSpan.FromMinutes(2))
            {
                searched++;
                return true;
            }
            link.LastSyncStatus = "pending";
            link.LastError = null;
            link.NextAttemptAt = clock.GetUtcNow().AddSeconds(1);
            return false;
        }

        Task<string?> ResolveDestinationAsync(PlaylistEntry entry, string? requiredId = null)
            => claims is null ? provider.ResolveAsync(read.Account, entry, ct)
                : provider.ResolveAsync(read.Account, entry,
                    candidate => (requiredId is null || candidate == requiredId) && CanSelect(entry, candidate), ct);

        bool CanSelect(PlaylistEntry entry, string id)
            => claims is null || !claims.TryGetValue(id, out var claim) || claim.EntryId == entry.Id
                || playlist.AllowDuplicateTracks && entry.TrackId is { } trackId && claim.TrackId == trackId;

        void RecordClaim(string id, PlaylistEntry entry)
        {
            if (claims is not null) AddSpotifyDestinationClaim(claims, id, new(entry.Id, entry.TrackId));
        }

        // Matching can unify observations and remove duplicate entries. Build
        // the projection from the resulting membership in its current order.
        var matchedRevision = playlist.SyncRevision;
        if (searched > 0 || checkedManualChoice)
            entries = await LoadForMergeAsync(playlist, ct);
        var destinations = new List<MatchedDestination>(entries.Count);
        var unresolved = 0;
        foreach (var entry in entries)
        {
            if (!resolutions.TryGetValue(entry.Id, out var id))
                throw new PlatformApiException("remote_changed", "The Cantaro playlist changed during matching. Cantaro will refresh before writing.", 409);
            if (string.IsNullOrWhiteSpace(id))
            {
                if (!deferredEntries.Contains(entry.Id) && !excludedEntries.Contains(entry.Id)) unresolved++;
                continue;
            }
            if (!retainedExcluded.TryGetValue(entry.Id, out var item))
            {
                item = PlaylistSyncItem.From(entry) with { ExternalId = id, Service = link.Service,
                    DestinationBinding = PlaylistDestinationBinding.From(link, entry) };
                if (retainedScopedYouTube.TryGetValue(entry.Id, out var occurrence))
                    item = occurrence.TrackId == item.TrackId && occurrence.ObservationId == item.ObservationId
                        ? item with { RemoteItemId = occurrence.RemoteItemId } : occurrence;
            }
            destinations.Add(new(entry.Id, id, item, deferredEntries.Contains(entry.Id) || excludedEntries.Contains(entry.Id),
                retainedAcknowledgements.Contains(entry.Id)));
        }

        var recovery = read.SpotifyPendingWrite;
        var interrupted = recovery?.TrackWrite;
        var boundRecoveryExports = Array.Empty<Guid>();
        if (interrupted is not null && retainedAcknowledgements.Count > 0)
        {
            // A verified Spotify checkpoint has no unavailable slots. Only positions
            // the writer would send need fresh export proof.
            var prefix = ReadableTrackIds(read.Snapshot);
            var offset = prefix.SequenceEqual(destinations.Take(prefix.Length).Select(item => item.ExternalId)) ? prefix.Length : 0;
            boundRecoveryExports = destinations.Skip(offset).Where(item => item.RetainedAcknowledgment)
                .Select(item => item.EntryId).ToArray();
        }
        if (boundRecoveryExports.Length > 0)
        {
            try
            {
                var boundEntries = await MatchingEntries(playlist).Where(entry => boundRecoveryExports.Contains(entry.Id))
                    .OrderBy(entry => entry.Position).ToListAsync(ct);
                var needsProof = boundEntries.Where(entry => resolutions[entry.Id] is { } id && !HasExportProof(entry, id, progress, link))
                    .ToArray();
                associations = await LoadExportEvidenceAsync(playlist, needsProof, ct);
                foreach (var entry in needsProof)
                {
                    var id = resolutions[entry.Id]!;
                    if (!CanSelect(entry, id) || !await CanExportFromObservationAsync(entry, associations, playlist.UserId, ct)
                        || PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, id, entry.TrackId))
                        throw SpotifyEvidenceUnavailable();

                    var resolvedEntry = entry;
                    if (AttachedDestinationId(entry, link.Service, playlist.UserId) != id)
                    {
                        if (!TryStartLookup())
                        {
                            await SaveMatchingProgressAsync(link, progress, ct);
                            return null;
                        }
                        string? resolved;
                        try { resolved = await ResolveDestinationAsync(entry, id); }
                        catch (PlatformApiException ex) when (ex.Code is "no_match" or "ambiguous_match") { resolved = null; }
                        if (resolved != id)
                            throw SpotifyEvidenceUnavailable();
                        resolvedEntry = await MatchingEntries(playlist).SingleOrDefaultAsync(item => item.Id == entry.Id, ct)
                            ?? throw SpotifyEvidenceUnavailable();
                    }
                    progress[entry.Id] = PlaylistMatchingProgress.Create(link, resolvedEntry, id);
                }
                await SaveMatchingProgressAsync(link, progress, ct);
            }
            catch
            {
                await CheckpointAfterFailureAsync(link, progress);
                throw;
            }
        }

        return new(matchedRevision, entries, destinations, unresolved, progress, retainedScopedYouTube, absentProtectedYouTubeVideos,
            searched > 0 || checkedManualChoice);

        static bool IsScopedYouTube(PlaylistSyncItem? item) => item is { Service: "youtube", DestinationBinding: null, ReadScope: not null }
            && IsStableYouTubeItemId(item.RemoteItemId);
    }

    private async Task CheckpointAfterFailureAsync(ServicePlaylistMapping link, Dictionary<Guid, PlaylistMatchingResult> progress)
    {
        // Preserve completed lookups even when the next search fails or is cancelled.
        try { await SaveMatchingProgressAsync(link, progress, CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not save matching checkpoint for playlist link {MappingId}", link.Id); }
    }

    private Task SaveMatchingProgressAsync(ServicePlaylistMapping link, Dictionary<Guid, PlaylistMatchingResult> progress,
        CancellationToken token)
    {
        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress);
        return db.SaveChangesAsync(token);
    }

    private IQueryable<PlaylistEntry> MatchingEntries(Playlist playlist)
        => db.PlaylistEntries.AsNoTracking().Where(item => item.PlaylistId == playlist.Id && item.OwnerUserId == playlist.UserId)
            .Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
            .Include(item => item.Track).ThenInclude(track => track!.ProviderItems);

    private Task<List<PlaylistEntry>> LoadForMergeAsync(Playlist playlist, CancellationToken ct)
        => MatchingEntries(playlist).AsNoTrackingWithIdentityResolution().AsSplitQuery().OrderBy(item => item.Position).ToListAsync(ct);

    private static bool HasExportProof(PlaylistEntry entry, string id, Dictionary<Guid, PlaylistMatchingResult> progress,
        ServicePlaylistMapping link)
        => progress.TryGetValue(entry.Id, out var proof) && proof.ExternalId == id
            && PlaylistMatchingProgress.CanReuse(proof, entry, link);

    private static PlatformApiException SpotifyEvidenceUnavailable()
        => new("remote_changed",
            "Cantaro could not verify tracks from the interrupted Spotify write. It will refresh before writing.", 409);

    private async Task<ProviderRecordingAssociations> LoadExportEvidenceAsync(Playlist playlist,
        IEnumerable<PlaylistEntry> entries, CancellationToken ct)
    {
        var associations = new ProviderRecordingAssociations(db);
        await associations.LoadReuseEvidenceAsync(entries.Select(entry => entry.TrackObservation)
            .OfType<TrackObservation>(), playlist.UserId, ct);
        return associations;
    }

    private static async Task<bool> CanExportFromObservationAsync(PlaylistEntry entry,
        ProviderRecordingAssociations associations, int userId, CancellationToken ct)
    {
        if (entry.TrackObservation is not { } observation) return true;
        if (observation.MatchStatus == TrackMatchingStatuses.NotMusic) return false;
        if (observation.InputKind == ObservationInputKind.Private
            && (observation.MatchProvenanceJson is not null || observation.AcceptedCandidateId is not null)
            && !ObservationInput.HasReviewedResult(observation)
            && (observation.TrackId is not null || entry.TrackId is not null))
            return (entry.TrackId is null || observation.TrackId == entry.TrackId)
                && await associations.CanReuseObservationResultAsync(observation, userId, ct);
        return observation.InputKind != ObservationInputKind.Public || observation.TrackId is null
            || observation.TrackId != entry.TrackId
            || await associations.CanReuseObservationResultAsync(observation, userId, ct);
    }
}
