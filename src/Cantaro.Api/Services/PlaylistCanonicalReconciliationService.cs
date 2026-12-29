using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>
/// Enforces canonical playlist membership while preserving every source observation.
/// A playlist contains a canonical Track at most once, even when several provider
/// presentations resolve to that Track.
/// </summary>
public sealed class PlaylistCanonicalReconciliationService(ApplicationDbContext dbContext)
{
    private readonly ApplicationDbContext _dbContext = dbContext;

    public IReadOnlyList<PlaylistEntry> ReconcileImportedEntries(IEnumerable<PlaylistEntry> entries, bool allowDuplicates = false)
    {
        var retainedEntries = new List<PlaylistEntry>();
        var retainedCountByPlaylist = new Dictionary<Guid, int>();
        var seenObservationsByPlaylist = new HashSet<(Guid PlaylistId, Guid ObservationId)>();
        var seenTracksByPlaylist = new HashSet<(Guid PlaylistId, Guid TrackId)>();

        foreach (var entry in entries.OrderBy(entry => entry.Position).ThenBy(entry => entry.Id))
        {
            if (!allowDuplicates && entry.TrackObservationId is { } observationId
                && !seenObservationsByPlaylist.Add((entry.PlaylistId, observationId)))
            {
                continue;
            }

            if (!allowDuplicates && entry.TrackId is { } trackId
                && !seenTracksByPlaylist.Add((entry.PlaylistId, trackId)))
            {
                continue;
            }

            entry.Position = retainedCountByPlaylist.GetValueOrDefault(entry.PlaylistId);
            retainedCountByPlaylist[entry.PlaylistId] = entry.Position + 1;
            retainedEntries.Add(entry);
        }

        return retainedEntries;
    }

    public async Task ReconcileObservationAsync(
        Guid observationId,
        Guid? trackId,
        CancellationToken cancellationToken)
    {
        var observation = _dbContext.TrackObservations.Local.FirstOrDefault(o => o.Id == observationId)
            ?? await _dbContext.TrackObservations.AsNoTracking().Include(o => o.ProviderCatalogItem)
                .SingleOrDefaultAsync(o => o.Id == observationId, cancellationToken);
        if (observation is null || observation.OwnerUserId <= 0
            || (trackId is not null && ObservationInput.Read(observation, observation.OwnerUserId, DateTimeOffset.UtcNow) is null))
            return;
        var ownerId = observation.OwnerUserId;
        var entries = await _dbContext.PlaylistEntries.Include(entry => entry.TrackObservation)
            .ThenInclude(o => o!.ProviderCatalogItem)
            .Include(entry => entry.Track).ThenInclude(track => track!.ProviderItems)
            .Where(entry => entry.TrackObservationId == observationId && entry.Playlist!.UserId == ownerId)
            .ToListAsync(cancellationToken);
        var playlistIdsWithEntries = entries.Select(entry => entry.PlaylistId).Distinct().ToArray();
        var links = await _dbContext.ServicePlaylistMappings.AsNoTracking()
            .Where(link => playlistIdsWithEntries.Contains(link.PlaylistId) && link.UserId == ownerId)
            .ToListAsync(cancellationToken);
        var allPlaylistEntries = await _dbContext.PlaylistEntries
            .Where(entry => playlistIdsWithEntries.Contains(entry.PlaylistId) && entry.OwnerUserId == ownerId)
            .ToListAsync(cancellationToken);
        // A scoped manual choice protects membership even when later input changes
        // make its destination proof ineligible for reuse. This does not grant export permission.
        var (protectedEntryIds, disputed) = await ProtectedEntriesAsync(ownerId, links, allPlaylistEntries, cancellationToken);
        entries = entries.Where(entry => !protectedEntryIds.Contains(entry.Id)).ToList();

        if (trackId == null)
        {
            var affected = entries.Where(entry => entry.TrackId is not null).ToArray();
            var affectedPlaylists = affected.Select(entry => entry.PlaylistId).Distinct().ToArray();
            foreach (var entry in affected)
            {
                entry.TrackId = null;
            }
            foreach (var playlist in await _dbContext.Playlists
                .Where(item => affectedPlaylists.Contains(item.Id)).ToListAsync(cancellationToken))
                RecordIdentityChange(playlist);

            return;
        }

        var entryIds = entries.Select(entry => entry.Id).ToHashSet();
        var playlistIds = entries.Select(entry => entry.PlaylistId).Distinct().ToArray();
        // A protected row still owns its place in the playlist. Assigning its
        // recording to an earlier row would let normalization drop the owner.
        var existingCanonicalEntries = allPlaylistEntries
            .Where(entry => entry.TrackId == trackId && !entryIds.Contains(entry.Id) && !protectedEntryIds.Contains(entry.Id))
            .ToLookup(entry => entry.PlaylistId);

        foreach (var playlistId in playlistIds)
        {
            var observationEntries = entries.Where(entry => entry.PlaylistId == playlistId);
            var playlist = await _dbContext.Playlists.SingleAsync(item => item.Id == playlistId, cancellationToken);
            if (playlist.AllowDuplicateTracks)
            {
                if (observationEntries.All(entry => entry.TrackId == trackId)) continue;
                RecordIdentityChange(playlist);
                foreach (var entry in observationEntries) entry.TrackId = trackId;
                continue;
            }
            var canonicalEntries = existingCanonicalEntries[playlistId];
            if (disputed.Contains((playlistId, trackId.Value))) continue;
            var candidates = observationEntries
                .Concat(canonicalEntries)
                .OrderBy(entry => entry.Position)
                .ThenBy(entry => entry.Id)
                .ToList();
            // A queued match can finish between a recovery read and an order
            // choice. Keep its result on the observation without deleting rows.
            if (candidates.Count > 1 && links.Any(link => link.PlaylistId == playlistId
                && ProtectsRecoveryRows(link, candidates)))
                continue;
            if (candidates.Count == 1 && candidates[0].TrackId == trackId) continue;
            RecordIdentityChange(playlist);
            var retainedEntry = candidates[0];
            retainedEntry.TrackId = trackId;

            _dbContext.PlaylistEntries.RemoveRange(candidates.Where(entry => entry.Id != retainedEntry.Id));
        }
    }

    internal async Task ReconcileObservationsAsync(PlatformAccountContext account, string youtubePlaylistId,
        IReadOnlyDictionary<Guid, Guid?> changes,
        CancellationToken ct)
    {
        if (changes.Count == 0) return;
        var ownerId = account.UserId;
        var ids = changes.Keys.ToArray();
        var playlistIds = await _dbContext.PlaylistEntries.Where(entry => entry.Playlist!.UserId == ownerId
                && entry.TrackObservationId != null && ids.Contains(entry.TrackObservationId.Value))
            .Select(entry => entry.PlaylistId).Distinct().ToArrayAsync(ct);
        if (playlistIds.Length == 0) return;

        var playlists = await _dbContext.Playlists.Where(item => playlistIds.Contains(item.Id) && item.UserId == ownerId)
            .ToDictionaryAsync(item => item.Id, ct);
        var links = await _dbContext.ServicePlaylistMappings.AsNoTracking()
            .Where(item => item.UserId == ownerId && playlistIds.Contains(item.PlaylistId)).ToListAsync(ct);
        var byPlaylist = links.ToLookup(link => link.PlaylistId);
        var entries = await _dbContext.PlaylistEntries
            .Where(entry => entry.OwnerUserId == ownerId && playlistIds.Contains(entry.PlaylistId)).ToListAsync(ct);
        var (protectedEntryIds, disputed) = await ProtectedEntriesAsync(ownerId, links, entries, ct);
        var eligible = entries.Where(entry => !protectedEntryIds.Contains(entry.Id)).ToArray();
        var byObservation = eligible.ToLookup(entry => entry.TrackObservationId);
        var byRecording = eligible.Where(entry => entry.TrackId is not null)
            .GroupBy(entry => (entry.PlaylistId, entry.TrackId!.Value))
            .ToDictionary(group => group.Key, group => group.ToHashSet());
        var removed = new HashSet<Guid>();

        foreach (var (id, trackId) in changes)
        {
            foreach (var group in byObservation[id].Where(entry => !removed.Contains(entry.Id)).GroupBy(entry => entry.PlaylistId))
            {
                var playlist = playlists[group.Key];
                if (!playlist.AllowDuplicateTracks && trackId is { } recording && disputed.Contains((playlist.Id, recording)))
                    continue;
                var candidates = group.ToHashSet();
                if (trackId is not null && !playlist.AllowDuplicateTracks
                    && byRecording.TryGetValue((playlist.Id, trackId.Value), out var canonical))
                    candidates.UnionWith(canonical);
                if ((trackId is null || playlist.AllowDuplicateTracks || candidates.Count == 1)
                    && candidates.All(entry => entry.TrackId == trackId)) continue;
                if (trackId is not null && !playlist.AllowDuplicateTracks && candidates.Count > 1)
                {
                    // Roll back a conflicting read of this playlist. A read of
                    // another playlist must also leave the recovering rows intact.
                    var recovering = byPlaylist[group.Key]
                        .Where(link => ProtectsRecoveryRows(link, candidates)).ToList();
                    if (recovering.Any(link => link.ConnectedServiceAccountId == account.ConnectedServiceAccountId
                        && link.ServicePlaylistId == youtubePlaylistId))
                        throw RecoveryConflict();
                    if (recovering.Count > 0) continue;
                }
                RecordIdentityChange(playlist);
                var retained = trackId is null || playlist.AllowDuplicateTracks ? candidates :
                    candidates.OrderBy(entry => entry.Position).ThenBy(entry => entry.Id).Take(1).ToHashSet();
                foreach (var entry in candidates)
                {
                    if (entry.TrackId is { } oldId)
                        byRecording[(playlist.Id, oldId)].Remove(entry);
                    if (!retained.Contains(entry))
                    {
                        removed.Add(entry.Id);
                        _dbContext.PlaylistEntries.Remove(entry);
                        continue;
                    }
                    entry.TrackId = trackId;
                    if (trackId is { } newId)
                    {
                        if (!byRecording.TryGetValue((playlist.Id, newId), out var sameRecording))
                            byRecording.Add((playlist.Id, newId), sameRecording = []);
                        sameRecording.Add(entry);
                    }
                }
            }
        }
    }

    internal static PlatformApiException RecoveryConflict() => new("interrupted_playlist_write",
        "Matching would combine existing playlist entries during YouTube recovery. Review the matches before retrying.", 409);

    internal static bool ProtectsRecoveryRows(ServicePlaylistMapping link, IEnumerable<PlaylistEntry> candidates)
    {
        if (link is not { Service: "youtube", State: "active", SyncMode: "bidirectional" }) return false;
        var baseline = PlaylistReceiptStore.Header(link);
        if (baseline is { YouTubeRecovery: not YouTubeRecoveryMode.None }
            || PlaylistSyncBaseline.Parse(link.PendingWriteJson) is { TrackWrite: null, ProviderRevision: null })
            return true;
        return baseline?.ProtectedYouTubeObservations is { } guarded && candidates.Any(entry =>
            entry.TrackId is null && entry.TrackObservationId is { } id && guarded.Contains(id));
    }

    private async Task<(HashSet<Guid> Protected, HashSet<(Guid PlaylistId, Guid Recording)> Disputed)>
        ProtectedEntriesAsync(int ownerId, IReadOnlyList<ServicePlaylistMapping> links, List<PlaylistEntry> entries,
            CancellationToken ct)
    {
        var decisions = links.ToLookup(link => link.PlaylistId, link =>
            (Link: link, Progress: PlaylistMatchingProgress.Read(link.MatchingProgressJson)));
        var disputed = links.GroupBy(link => link.PlaylistId)
            .ToDictionary(group => group.Key, group => PlaylistRecordingProtection.FromAcknowledgments(group));
        await PlaylistRecordingProtection.AddClassifiedAsync(_dbContext, ownerId,
            links.Where(link => link.State == "active").Select(link => link.Id).ToArray(), disputed, ct);
        var held = entries.Where(entry =>
            disputed.GetValueOrDefault(entry.PlaylistId)?.Includes(entry.Id, entry.TrackId) == true).ToArray();
        var protectedIds = held.Select(entry => entry.Id).ToHashSet();
        protectedIds.UnionWith(entries.Where(entry => decisions[entry.PlaylistId].Any(choice =>
                    choice.Progress.TryGetValue(entry.Id, out var saved)
                    && saved.ManualConfirmation && saved.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
                    && saved.Scope == PlaylistMatchingProgress.ScopeFor(choice.Link, entry)))
            .Select(entry => entry.Id));
        return (protectedIds, held.Where(entry => entry.TrackId.HasValue)
            .Select(entry => (entry.PlaylistId, entry.TrackId!.Value)).ToHashSet());
    }

    private static void RecordIdentityChange(Playlist playlist)
    {
        playlist.SyncRevision++;
        PlaylistSyncScheduler.ScheduleAfterChange(playlist, DateTimeOffset.UtcNow);
    }
}
