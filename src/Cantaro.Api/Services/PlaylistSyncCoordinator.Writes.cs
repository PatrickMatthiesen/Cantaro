using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    private async Task CreateMissingLinksAsync(Playlist playlist, List<LinkRead> reads,
        CancellationToken ct, string? service = null, bool skipDuplicateNameCheck = false, bool ignoreUnlinked = false,
        PlatformAccountContext? expectedAccount = null)
    {
        var expectedAccountId = expectedAccount?.ConnectedServiceAccountId;
        var expectedExternalId = expectedAccount?.ExpectedExternalAccountId;
        var accounts = await db.ConnectedServiceAccounts.AsNoTracking().Where(account => account.UserId == playlist.UserId
            && (expectedAccountId == null ? account.ConnectionState == "connected"
                : account.Id == expectedAccountId && account.ExternalAccountId == expectedExternalId)
            && (account.Service == "youtube" || account.Service == "spotify")
            && (service == null || account.Service == service)).ToListAsync(ct);
        if (expectedAccount is not null && accounts.Count != 1)
            throw new PlatformApiException("account_changed", "The connected platform account changed.", 409);
        foreach (var account in accounts)
        {
            ProviderReconnectState.RequireUsable(account);
            var existing = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlist.Id && link.Service == account.Service
                && (link.ExternalAccountId == account.ExternalAccountId || (link.ExternalAccountId == "" && link.ConnectedServiceAccountId == account.Id))
                && (!ignoreUnlinked || link.State != "unlinked")).ToListAsync(ct);
            if (existing.Any(link => !IsUnwrittenCreation(link) || link.AttemptCount >= 5
                || link.NextAttemptAt is null || link.NextAttemptAt > clock.GetUtcNow())) continue;
            if (!skipDuplicateNameCheck)
            {
                try
                {
                    var remote = await Provider(account.Service).ListPlaylistsAsync(
                        new PlatformAccountContext(playlist.UserId, account.Id, account.ExternalAccountId), ct);
                    if (remote.Any(item => PlaylistLinkLifecycleService.NormalizePlaylistName(item.Name)
                        == PlaylistLinkLifecycleService.NormalizePlaylistName(playlist.Name)))
                        continue;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (PlatformReconnectRequiredException) when (expectedAccount is not null) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not check existing {Service} playlists before automatic creation for {PlaylistId}",
                        account.Service, playlist.Id);
                    continue;
                }
            }
            var attempt = existing.Select(link => link.AttemptCount).DefaultIfEmpty(0).Max();
            db.ServicePlaylistMappings.RemoveRange(existing);
            await db.SaveChangesAsync(ct);
            var context = new PlatformAccountContext(playlist.UserId, account.Id, account.ExternalAccountId);
            var writer = Writer(account.Service);
            var link = new ServicePlaylistMapping
            {
                Id = Guid.NewGuid(), PlaylistId = playlist.Id, UserId = playlist.UserId,
                Service = account.Service, ConnectedServiceAccountId = account.Id, ExternalAccountId = account.ExternalAccountId,
                ServicePlaylistId = $"pending:{Guid.NewGuid():N}", SyncMode = "bidirectional", State = "creating", LastSyncStatus = "creating",
                AttemptCount = attempt
            };
            try
            {
                db.ServicePlaylistMappings.Add(link);
                await db.SaveChangesAsync(ct); // reserve before the non-idempotent provider POST
                await db.Entry(link).Reference(item => item.ConnectedServiceAccount).LoadAsync(ct);
                try { await writer.ValidateCreationAsync(context, ct); }
                catch { link.State = "creation_failed"; throw; }
                var pendingId = link.ServicePlaylistId;
                try
                {
                    link.ServicePlaylistId = await writer.CreatePlaylistAsync(context, playlist.Name, ct);
                    link.State = "active";
                    link.BaselineName = playlist.Name;
                    link.BaselineJson = new PlaylistSyncBaseline([]).Serialize();
                    await db.SaveChangesAsync(ct);
                }
                catch (PlatformApiException ex) when (ex.Code == "spotify_quota_exceeded"
                    || ex.Code.EndsWith("playlist_creation_rejected", StringComparison.Ordinal))
                {
                    link.State = "creation_failed";
                    await db.SaveChangesAsync(CancellationToken.None);
                    if (ex.Code == "youtube_playlist_creation_rejected"
                        && ex.InnerException is PlatformReconnectRequiredException reconnect) throw reconnect;
                    throw;
                }
                catch
                {
                    link.ServicePlaylistId = pendingId;
                    link.State = "creation_uncertain";
                    link.LastSyncStatus = "creation_uncertain";
                    link.LastError = "The platform may have created this playlist. Check it before attaching the resulting copy.";
                    await db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                var snapshot = await Provider(account.Service).ReadAsync(context, link.ServicePlaylistId, ct);
                RequireComplete(snapshot);
                link.ArtworkUrl = snapshot.ArtworkUrl;
                reads.Add(new(link, context, snapshot, [], []));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not create {Service} counterpart for playlist {PlaylistId}", account.Service, playlist.Id);
                if (expectedAccount is not null && ex is PlatformReconnectRequiredException && IsUnwrittenCreation(link))
                {
                    // Validation failed before any POST. Release only this unwritten reservation.
                    db.ServicePlaylistMappings.Remove(link);
                    await db.SaveChangesAsync(ct);
                    throw;
                }
                if (db.Entry(link).State != EntityState.Detached && link.State != "creation_uncertain")
                    RecordFailure(link, ex);
                await db.SaveChangesAsync(ct);
                if (expectedAccount is not null && ex is PlatformReconnectRequiredException
                    && link.State != "creation_uncertain") throw;
            }
        }
    }

    private static bool IsUnwrittenCreation(ServicePlaylistMapping link)
        => link.State == "creation_failed" && link.ServicePlaylistId.StartsWith("pending:", StringComparison.Ordinal)
            && link.BaselineJson is null && link.PendingWriteJson is null && link.MatchingProgressJson is null;

    private async Task WriteLinkAsync(Playlist playlist, LinkRead read, CancellationToken ct)
    {
        var link = read.Link;
        var provider = Provider(link.Service);
        link.LastSyncStatus = "running";
        link.LastError = null;
        var entries = await db.PlaylistEntries.Where(item => item.PlaylistId == playlist.Id)
            .Include(item => item.Track).ThenInclude(track => track!.ProviderItems)
            .Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
            .OrderBy(item => item.Position).ToListAsync(ct);
        var resolutions = new Dictionary<Guid, string?>();
        var available = read.Items.Select((item, index) => (Item: item, Index: index))
            .ToLookup(item => item.Item.Identity);
        var consumed = new HashSet<int>();
        var progress = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
        var entriesById = entries.ToDictionary(entry => entry.Id);
        var unavailable = read.Link.Service == "youtube" ? UnavailableTrackIds(read.Snapshot).ToHashSet(StringComparer.Ordinal) : [];
        HashSet<string> absentProtectedYouTubeVideos = [];
        if (read.YouTubeRecovery != YouTubeRecoveryMode.None && read.ProtectedYouTubeObservations is { Count: > 0 } guardedObservations)
        {
            absentProtectedYouTubeVideos = entries.Select(entry => entry.TrackObservation)
                .OfType<TrackObservation>().Where(source => source.SourceType == "youtube" && guardedObservations.Contains(source.Id))
                .Select(source => source.ExternalId).ToHashSet(StringComparer.Ordinal);
            absentProtectedYouTubeVideos.ExceptWith(read.Snapshot.Tracks.Select(item => item.ExternalId));
        }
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
        var remainingEntries = entriesById.Keys.ToHashSet();
        var retainedAcknowledgements = new HashSet<Guid>();
        var retainedScopedYouTube = new Dictionary<Guid, PlaylistSyncItem>();
        var deferredEntries = new HashSet<Guid>();
        var excludedEntries = new HashSet<Guid>();
        var retainedExcluded = new Dictionary<Guid, PlaylistSyncItem>();
        var associations = new ProviderRecordingAssociations(db);
        await LoadReuseEvidenceAsync(entries);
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
                    var exportEligible = await CanExportFromObservationAsync(entry);
                    // Revalidate durable choices through the resolver before a read or attached shortcut.
                    var manualChoice = !deferMatch && exportEligible && progress.TryGetValue(entry.Id, out var confirmed)
                        && confirmed.ManualConfirmation && PlaylistMatchingProgress.CanReuse(confirmed, entry, link);
                    var confirmedId = manualChoice ? await provider.ResolveConfirmedAsync(read.Account, entry, ct) : null;
                    if (manualChoice && confirmedId is null)
                    {
                        progress.Remove(entry.Id);
                        manualChoice = false;
                    }
                    var occurrence = TakeOccurrence(manualChoice, confirmedId);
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
                        && PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, occurrenceId, entry.TrackId))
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
                            await CheckpointAsync(ct);
                            return;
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
                if (id is not null && unavailable.Contains(id) && !retainedScopedYouTube.ContainsKey(entry.Id))
                {
                    deferredEntries.Add(entry.Id);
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
                    ? await MatchingEntries().SingleOrDefaultAsync(item => item.Id == entry.Id, ct) : entry;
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
                if (searchedEntry && searched % 10 == 0) await CheckpointAsync(ct);
            }
        }
        catch
        {
            await CheckpointAfterFailureAsync();
            throw;
        }
        await CheckpointAsync(ct);

        Task CheckpointAsync(CancellationToken token)
        {
            link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress);
            return db.SaveChangesAsync(token);
        }

        async Task CheckpointAfterFailureAsync()
        {
            // Preserve completed lookups even when the next search fails or is cancelled.
            try { await CheckpointAsync(CancellationToken.None); }
            catch (Exception ex) { logger.LogWarning(ex, "Could not save matching checkpoint for playlist link {MappingId}", link.Id); }
        }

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

        IQueryable<PlaylistEntry> MatchingEntries()
            => db.PlaylistEntries.AsNoTracking().Where(item => item.PlaylistId == playlist.Id)
                .Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
                .Include(item => item.Track).ThenInclude(track => track!.ProviderItems);

        bool HasExportProof(PlaylistEntry entry, string id)
            => progress.TryGetValue(entry.Id, out var proof) && proof.ExternalId == id
                && PlaylistMatchingProgress.CanReuse(proof, entry, link);

        static PlatformApiException SpotifyEvidenceUnavailable()
            => new("remote_changed",
                "Cantaro could not verify tracks from the interrupted Spotify write. It will refresh before writing.", 409);

        bool CanSelect(PlaylistEntry entry, string id)
            => claims is null || !claims.TryGetValue(id, out var claim) || claim.EntryId == entry.Id
                || playlist.AllowDuplicateTracks && entry.TrackId is { } trackId && claim.TrackId == trackId;

        void RecordClaim(string id, PlaylistEntry entry)
        {
            if (claims is not null) AddSpotifyDestinationClaim(claims, id, new(entry.Id, entry.TrackId));
        }
        // Matching can unify observations and remove duplicate entries. Export the resulting
        // membership rather than the list that existed before destination lookup.
        var matchedRevision = playlist.SyncRevision;
        entries = await db.PlaylistEntries.AsNoTracking().Where(item => item.PlaylistId == playlist.Id)
            .Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem).OrderBy(item => item.Position).ToListAsync(ct);
        var ids = new List<string>();
        var resolvedEntryIds = new List<Guid>();
        var desiredMembers = new List<PlaylistSyncItem>();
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
            ids.Add(id);
            resolvedEntryIds.Add(entry.Id);
            if (retainedExcluded.TryGetValue(entry.Id, out var retained))
            {
                desiredMembers.Add(retained);
                continue;
            }
            var item = PlaylistSyncItem.From(entry) with { ExternalId = id, Service = link.Service,
                DestinationBinding = PlaylistDestinationBinding.From(link, entry) };
            if (retainedScopedYouTube.TryGetValue(entry.Id, out var occurrence))
                item = occurrence.TrackId == item.TrackId && occurrence.ObservationId == item.ObservationId
                    ? item with { RemoteItemId = occurrence.RemoteItemId } : occurrence;
            desiredMembers.Add(item);
        }

        var recovery = read.SpotifyPendingWrite;
        var interrupted = recovery?.TrackWrite;
        var boundRecoveryExports = Array.Empty<Guid>();
        if (interrupted is not null && retainedAcknowledgements.Count > 0)
        {
            // A verified Spotify checkpoint has no unavailable slots. Only positions
            // the writer would send need fresh export proof.
            var prefix = ReadableTrackIds(read.Snapshot);
            var offset = prefix.SequenceEqual(ids.Take(prefix.Length)) ? prefix.Length : 0;
            boundRecoveryExports = resolvedEntryIds.Skip(offset).Where(retainedAcknowledgements.Contains).ToArray();
        }
        if (boundRecoveryExports.Length > 0)
        {
            try
            {
                var boundEntries = await MatchingEntries().Where(entry => boundRecoveryExports.Contains(entry.Id))
                    .OrderBy(entry => entry.Position).ToListAsync(ct);
                var needsProof = boundEntries.Where(entry => resolutions[entry.Id] is { } id && !HasExportProof(entry, id))
                    .ToArray();
                associations = new ProviderRecordingAssociations(db);
                await LoadReuseEvidenceAsync(needsProof);
                foreach (var entry in needsProof)
                {
                    var id = resolutions[entry.Id]!;
                    if (!CanSelect(entry, id) || !await CanExportFromObservationAsync(entry)
                        || PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, id, entry.TrackId))
                        throw SpotifyEvidenceUnavailable();

                    var resolvedEntry = entry;
                    if (AttachedDestinationId(entry, link.Service, playlist.UserId) != id)
                    {
                        if (!TryStartLookup())
                        {
                            await CheckpointAsync(ct);
                            return;
                        }
                        string? resolved;
                        try { resolved = await ResolveDestinationAsync(entry, id); }
                        catch (PlatformApiException ex) when (ex.Code is "no_match" or "ambiguous_match") { resolved = null; }
                        if (resolved != id)
                            throw SpotifyEvidenceUnavailable();
                        resolvedEntry = await MatchingEntries().SingleOrDefaultAsync(item => item.Id == entry.Id, ct)
                            ?? throw SpotifyEvidenceUnavailable();
                    }
                    progress[entry.Id] = PlaylistMatchingProgress.Create(link, resolvedEntry, id);
                }
                await CheckpointAsync(ct);
            }
            catch
            {
                await CheckpointAfterFailureAsync();
                throw;
            }
        }

        // Search and metadata resolution can take time. Refuse to overwrite an edit made since the read phase.
        var fresh = await provider.ReadAsync(read.Account, link.ServicePlaylistId, ct);
        RequireComplete(fresh);
        VerifyScopedYouTube(fresh);
        if (fresh.Name != read.Snapshot.Name || fresh.Tracks.Count != read.Snapshot.Tracks.Count
            || read.Snapshot.Tracks.Zip(fresh.Tracks).Any(pair =>
                pair.First.ExternalId != pair.Second.ExternalId || pair.First.IsAvailable != pair.Second.IsAvailable
                || link.Service == "youtube" && IsStableYouTubeItemId(pair.First.RemoteItemId)
                    && pair.First.RemoteItemId != pair.Second.RemoteItemId))
            throw new PlatformApiException("remote_changed", "The platform playlist changed during sync. Cantaro will read it again before writing.", 409);
        var revision = await db.Playlists.AsNoTracking().Where(item => item.Id == playlist.Id).Select(item => item.SyncRevision).SingleAsync(ct);
        if (revision != matchedRevision)
            throw new PlatformApiException("remote_changed", "The Cantaro playlist changed during sync. The platform was not overwritten.", 409);

        var unavailableIds = UnavailableTrackIds(fresh);
        // The YouTube resolutions already exclude new writes for unavailable IDs and
        // retain each separately observed readable occurrence at most once.
        var protectedIds = unavailableIds.ToHashSet(StringComparer.Ordinal);
        var writableIds = link.Service == "youtube" ? ids.ToArray()
            : ids.Where(id => !protectedIds.Contains(id)).ToArray();
        var before = ReadableTrackIds(fresh);
        if (read.YouTubeRecovery != YouTubeRecoveryMode.None)
        {
            // Matching can change the target after the merge. Keep every observed
            // video exactly once and only reorder when the owner chose Cantaro.
            var observed = before.ToHashSet(StringComparer.Ordinal);
            var target = writableIds.ToHashSet(StringComparer.Ordinal);
            if (observed.Count != before.Length || target.Count != writableIds.Length || !observed.IsSubsetOf(target)
                || target.Overlaps(absentProtectedYouTubeVideos))
                throw PlaylistWritePreflight.RemoteChanged();
        }
        if (read.KeepYouTubeSurvivorOrder)
            ProjectYouTubeSurvivorOrder(before, writableIds, desiredMembers);
        // A fresh local move after the first checkpoint is still pending if
        // recovery projected it out of the verified target.
        var deferredLocalMove = read.YouTubeRecovery == YouTubeRecoveryMode.KeepOrder
            && !read.StartingYouTubeRecovery && read.LocalReordered && !ids.SequenceEqual(writableIds);
        var changesTracks = !writableIds.SequenceEqual(before);
        var writer = changesTracks ? Writer(link.Service) : null;
        var retainedYouTubeOccurrences = writer is YouTubePlaylistWriter && playlist.AllowDuplicateTracks
            ? SelectRetainedYouTubeOccurrences(read, entries, resolvedEntryIds, writableIds)
            : null;
        VerifyRetainedYouTubeOccurrences(fresh);
        int? resumeOffset = null;
        var recoveryExports = new HashSet<Guid>();
        if (interrupted is not null)
        {
            if (!MatchesSpotifyCheckpoint(interrupted, link, read.Account, fresh))
                throw PlaylistWritePreflight.RemoteChanged();

            var scope = PlaylistDestinationBinding.From(link, new PlaylistEntry());
            var previousEntries = recovery!.Items.Where(item => item.DestinationBinding is { } binding
                && binding == (scope with { EntryId = binding.EntryId, ObservationTrackId = binding.ObservationTrackId }))
                .Select(item => item.DestinationBinding!.EntryId).ToHashSet();
            var unboundMembers = recovery.Items.Where(item => item.DestinationBinding is null)
                .Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
            var missing = entries.Where(entry => string.IsNullOrWhiteSpace(resolutions[entry.Id])
                && (previousEntries.Contains(entry.Id) || unboundMembers.Contains(PlaylistSyncItem.From(entry).Identity)))
                .ToArray();
            if (missing.Length > 0)
            {
                // A failed match for a surviving occurrence cannot shrink the target.
                foreach (var entry in missing)
                    if (progress.TryGetValue(entry.Id, out var saved) && saved.ExternalId is null)
                        progress.Remove(entry.Id);
                await CheckpointAsync(ct);
                throw SpotifyEvidenceUnavailable();
            }

            if (before.SequenceEqual(writableIds.Take(before.Length)))
                resumeOffset = before.Length;
            if (changesTracks)
                recoveryExports.UnionWith(resolvedEntryIds.Skip(resumeOffset ?? 0));
        }

        // Recheck the exact source and catalog revisions after the potentially
        // slow remote read. An expired or withdrawn shared association cannot
        // authorize a new outbound write using an earlier matching checkpoint.
        var finalEntries = await MatchingEntries().ToListAsync(ct);
        associations = new ProviderRecordingAssociations(db);
        await LoadReuseEvidenceAsync(finalEntries);
        var exports = new List<(PlaylistEntry Entry, string ExternalId)>();
        HashSet<(string ExternalId, Guid? TrackId, Guid? ObservationId)>? scopedFreshTracks = null;
        foreach (var entry in finalEntries)
        {
            var requiresExport = recoveryExports.Contains(entry.Id);
            if (resolutions.GetValueOrDefault(entry.Id) is not { } id || excludedEntries.Contains(entry.Id)
                || deferredEntries.Contains(entry.Id) || retainedAcknowledgements.Contains(entry.Id) && !requiresExport) continue;
            if (!await CanExportFromObservationAsync(entry))
                throw new PlatformApiException("remote_changed", "Track evidence changed during sync. Cantaro will refresh before writing.", 409);
            if (!HasExportProof(entry, id))
            {
                // Keeping a scoped occurrence that is still present does not
                // renew permission to recreate it after removal.
                scopedFreshTracks ??= fresh.Tracks
                    .Where(item => item.ReadScope is { } scope
                        && scope.UserId == playlist.UserId && scope.ConnectedServiceAccountId == link.ConnectedServiceAccountId
                        && scope.ExternalAccountId == link.ExternalAccountId && scope.Service == link.Service
                        && scope.ServicePlaylistId == link.ServicePlaylistId)
                    .Select(item => (item.ExternalId, item.TrackId, item.ObservationId))
                    .ToHashSet();
                if (!requiresExport && scopedFreshTracks.Contains((id, entry.TrackId, entry.TrackObservationId))) continue;
                throw new PlatformApiException("remote_changed", "Track evidence changed during sync. Cantaro will refresh before writing.", 409);
            }
            exports.Add((entry, id));
        }
        if (!recoveryExports.IsSubsetOf(exports.Select(export => export.Entry.Id)))
            throw new PlatformApiException("remote_changed",
                "Track evidence changed during sync. Cantaro will refresh before writing.", 409);

        var exportIds = exports.Select(export => export.ExternalId).ToArray();
        var finalRestrictions = await PlaylistDestinationIdentityEvidence.LoadRestrictionsAsync(db, playlist.UserId,
            link.Service, exportIds.Concat(progress.Values.Select(proof => proof.ExternalId).OfType<string>()),
            clock.GetUtcNow(), ct);
        foreach (var entry in finalEntries)
            if (progress.TryGetValue(entry.Id, out var proof) && proof.ExternalId is { } id
                && PlaylistDestinationIdentityEvidence.IsRestricted(finalRestrictions, id, entry.TrackId))
                progress.Remove(entry.Id);
        if (exports.Any(export => PlaylistDestinationIdentityEvidence.IsRestricted(
            finalRestrictions, export.ExternalId, export.Entry.TrackId)))
        {
            await CheckpointAsync(ct);
            throw new PlatformApiException("remote_changed", "Track evidence changed during sync. Cantaro will refresh before writing.", 409);
        }

        // Even an approved export requiring no HTTP mutation creates a scoped
        // acknowledgement. Retain its suppression before that receipt can go away.
        await PlaylistExportAttemptStore.RecordAsync(db, read.Account, link.Service, link.ServicePlaylistId, exportIds, ct);
        var verified = fresh;
        if (changesTracks || recovery is not null)
        {
            var pendingMembers = desiredMembers;
            if (recovery is not null && resumeOffset is null)
            {
                // The old prefix may still be read before the replacement succeeds.
                // Keep its receipts available to the provider's ingestion guard.
                var previousPrefixIds = before.ToHashSet(StringComparer.Ordinal);
                pendingMembers = recovery.Items.Where(item => item.ExternalId is { } id && previousPrefixIds.Contains(id))
                    .Concat(desiredMembers).Distinct().ToList();
            }
            var pending = new PlaylistSyncBaseline(pendingMembers, recovery?.ProviderRevision ?? fresh.Revision)
            {
                TrackWrite = new PlaylistTrackWrite(interrupted?.Before ?? before, writableIds, unavailableIds)
                {
                    SpotifyCheckpoint = interrupted?.SpotifyCheckpoint is { } checkpoint
                        ? checkpoint with { PreviousPrefix = resumeOffset is null ? before : null }
                        : null
                }
            };
            link.PendingWriteJson = pending.Serialize();
            await db.SaveChangesAsync(ct);
            if (writer is not null)
            {
                try
                {
                    if (link.Service == "spotify" && writer is ISpotifyPlaylistBatchWriter spotify)
                    {
                        await spotify.ReconcileBatchesAsync(read.Account, link.ServicePlaylistId, writableIds, fresh,
                            resumeOffset, SaveSpotifyCheckpointAsync, ct);
                    }
                    else if (writer is YouTubePlaylistWriter youtube && retainedYouTubeOccurrences is { Count: > 0 })
                        await youtube.ReconcileKeepingOccurrencesAsync(read.Account, link.ServicePlaylistId, writableIds,
                            fresh, retainedYouTubeOccurrences, ct);
                    else if (recovery is null)
                        await writer.ReconcileAsync(read.Account, link.ServicePlaylistId, writableIds, fresh, ct);
                    else
                        throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);
                }
                catch (PlatformApiException ex) when (ex.Code == "remote_changed"
                    && recovery is null && pending.TrackWrite!.SpotifyCheckpoint is null)
                {
                    // The initial snapshot rejection happened before any mutations.
                    link.PendingWriteJson = null;
                    await db.SaveChangesAsync(CancellationToken.None);
                    throw;
                }
                verified = await provider.ReadAsync(read.Account, link.ServicePlaylistId, ct);
            }
            VerifyTracks(verified);
            if (pending.TrackWrite!.SpotifyCheckpoint is not null
                && !MatchesSpotifyCheckpoint(pending.TrackWrite, link, read.Account, verified))
                throw PlaylistWritePreflight.RemoteChanged();
            link.PendingWriteJson = (pending with
            {
                Items = desiredMembers,
                YouTubeLocalOrder = deferredLocalMove || read.YouTubeLocalOrder is null ? read.YouTubeLocalOrder
                    : CaptureYouTubeLocalOrder(entries.Select(PlaylistSyncItem.From), [.. desiredMembers, .. read.Deferred],
                        read.YouTubeLocalOrder, read.Deferred),
                TrackWrite = pending.TrackWrite with { Completed = true }
            }).Serialize();
            await db.SaveChangesAsync(CancellationToken.None);

            Task SaveSpotifyCheckpointAsync(int offset, string snapshot)
            {
                pending = pending with
                {
                    Items = desiredMembers,
                    TrackWrite = pending.TrackWrite! with
                    {
                        SpotifyCheckpoint = new(read.Account, link.Id, link.ServicePlaylistId, offset, snapshot)
                    }
                };
                link.PendingWriteJson = pending.Serialize();
                return db.SaveChangesAsync(CancellationToken.None);
            }
        }

        if (link.DesiredName is { } desiredName && desiredName != verified.Name)
        {
            // Track writes can take several provider requests. Their verification
            // read must still show the name the approved rename would replace.
            if (verified.Name != fresh.Name)
            {
                link.DesiredName = null;
                ObserveRemoteName(playlist, link, verified.Name);
            }
            else
            {
                await provider.RenameAsync(read.Account, link.ServicePlaylistId, desiredName, verified.Name, ct);
                verified = await provider.ReadAsync(read.Account, link.ServicePlaylistId, ct);
                VerifyTracks(verified);
            }
        }
        if (link.DesiredName is { } expectedName && verified.Name != expectedName)
            throw new PlatformApiException("playlist_verification_failed", "The platform did not retain the approved name. Cantaro will retry.", 502);
        link.ArtworkUrl = verified.ArtworkUrl;
        ObserveRemoteName(playlist, link, verified.Name);
        link.DesiredName = null;
        link.PendingWriteJson = null;
        if (link.PendingName is null) link.BaselineName = verified.Name;
        var verifiedItems = await BindDestinationChoicesAsync(link, read.Account,
            await ReadKnownTracksAsync(verified, link.Service, ct), ct,
            acknowledged: retainedScopedYouTube.Count == 0 ? desiredMembers : desiredMembers.Concat(read.Deferred).ToList(),
            spotifyAliasRead: playlist.AllowDuplicateTracks && link.Service == "spotify" ? verified : null,
            youtubeRead: verified);
        var acknowledged = DeferUnavailableMembership(link, verified, read.Acknowledged, verifiedItems).Acknowledged;
        string[]? youtubeLocalOrder = null;
        if (deferredLocalMove)
            youtubeLocalOrder = read.YouTubeLocalOrder;
        else if (read.YouTubeRecovery == YouTubeRecoveryMode.KeepOrder || read.YouTubeLocalOrder is not null)
        {
            var localOrder = CaptureYouTubeLocalOrder(entries.Select(PlaylistSyncItem.From), acknowledged,
                read.YouTubeLocalOrder, read.Deferred);
            var shared = localOrder.ToHashSet(StringComparer.Ordinal);
            var remoteOrder = acknowledged.Select(item => item.ExternalId).OfType<string>()
                .Where(shared.Contains).Distinct(StringComparer.Ordinal);
            if (!localOrder.SequenceEqual(remoteOrder))
                youtubeLocalOrder = localOrder;
            else if (acknowledged.Count != verified.Tracks.Count
                || verified.Tracks.Any(item => IsOpaqueUnavailableId(item.ExternalId)))
                youtubeLocalOrder = read.YouTubeLocalOrder;
        }
        var guarded = read.ProtectedYouTubeObservations;
        if (read.YouTubeRecovery != YouTubeRecoveryMode.None || guarded is not null)
        {
            guarded = entries.Where(entry => entry.TrackId is null && entry.TrackObservationId is not null
                    && entry.TrackObservation?.MatchStatus != TrackMatchingStatuses.NotMusic)
                .Select(entry => entry.TrackObservationId!.Value)
                .Where(id => read.YouTubeRecovery != YouTubeRecoveryMode.None || read.ProtectedYouTubeObservations!.Contains(id))
                .ToHashSet();
        }
        link.BaselineJson = new PlaylistSyncBaseline(acknowledged, verified.Revision)
        {
            YouTubeLocalOrder = youtubeLocalOrder,
            ProtectedYouTubeObservations = guarded is { Count: > 0 } ? guarded : null
        }.Serialize();
        link.CanonicalRevision = playlist.SyncRevision;
        link.UnresolvedCount = unresolved;
        link.LastSyncedAt = clock.GetUtcNow();
        link.LastSyncStatus = unresolved > 0 ? "partial" : "success";
        link.NextAttemptAt = null; // unresolved identities are looked up again on the next daily run
        link.AttemptCount = 0;
        link.LastError = null;
        link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress
            .Where(item => item.Value.ExternalId is not null).ToDictionary());
        link.MatchingProcessedCount = 0;
        link.MatchingTotalCount = 0;

        void VerifyTracks(PlaylistRemoteSnapshot snapshot)
        {
            RequireComplete(snapshot);
            if (read.YouTubeRecovery != YouTubeRecoveryMode.None
                && (snapshot.Id != link.ServicePlaylistId || !HasUniqueYouTubeSlots(snapshot)))
                throw PlaylistWritePreflight.RemoteChanged();
            VerifyScopedYouTube(snapshot);
            VerifyRetainedYouTubeOccurrences(snapshot);
            if (!writableIds.SequenceEqual(ReadableTrackIds(snapshot))
                || !unavailableIds.SequenceEqual(UnavailableTrackIds(snapshot)))
                throw new PlatformApiException("playlist_verification_failed",
                    "The platform did not retain the requested tracks. Cantaro will retry from fresh state.", 502);
        }

        void VerifyRetainedYouTubeOccurrences(PlaylistRemoteSnapshot snapshot)
        {
            if (retainedYouTubeOccurrences is not { Count: > 0 }) return;
            var slots = snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            foreach (var (itemId, videoId) in retainedYouTubeOccurrences)
                if (snapshot.Id != link.ServicePlaylistId
                    || slots[itemId].Take(2).ToArray() is not [{ IsAvailable: true } slot]
                    || slot.ExternalId != videoId)
                    throw PlaylistWritePreflight.RemoteChanged();
        }

        static bool IsScopedYouTube(PlaylistSyncItem? item) => item is { Service: "youtube", DestinationBinding: null, ReadScope: not null }
            && IsStableYouTubeItemId(item.RemoteItemId);

        void VerifyScopedYouTube(PlaylistRemoteSnapshot snapshot)
        {
            if (retainedScopedYouTube.Count == 0) return;
            var slots = snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            foreach (var item in retainedScopedYouTube.Values)
                if (snapshot.Id != link.ServicePlaylistId
                    || slots[item.RemoteItemId].Take(2).ToArray() is not [var slot] || !slot.IsAvailable
                    || slot.ExternalId != item.ExternalId || slot.TrackId != item.TrackId
                    || slot.ObservationId != item.ObservationId || slot.ReadScope != item.ReadScope)
                    throw PlaylistWritePreflight.RemoteChanged();
        }

        Task LoadReuseEvidenceAsync(IEnumerable<PlaylistEntry> batch)
            => associations.LoadReuseEvidenceAsync(batch.Select(entry => entry.TrackObservation)
                .OfType<TrackObservation>(), playlist.UserId, ct);

        async Task<bool> CanExportFromObservationAsync(PlaylistEntry entry)
        {
            if (entry.TrackObservation is not { } observation) return true;
            if (observation.MatchStatus == TrackMatchingStatuses.NotMusic) return false;
            if (observation.InputKind == ObservationInputKind.Private
                && (observation.MatchProvenanceJson is not null || observation.AcceptedCandidateId is not null)
                && !ObservationInput.HasReviewedResult(observation)
                && (observation.TrackId is not null || entry.TrackId is not null))
                return (entry.TrackId is null || observation.TrackId == entry.TrackId)
                    && await associations.CanReuseObservationResultAsync(observation, playlist.UserId, ct);
            return observation.InputKind != ObservationInputKind.Public || observation.TrackId is null
                || observation.TrackId != entry.TrackId
                || await associations.CanReuseObservationResultAsync(observation, playlist.UserId, ct);
        }

    }

    private static void ProjectYouTubeSurvivorOrder(IReadOnlyList<string> before,
        string[] target, List<PlaylistSyncItem> members)
    {
        var targetSlots = target.Select((id, index) => (VideoId: id, Index: index))
            .GroupBy(item => item.VideoId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<int>(group.Select(item => item.Index)), StringComparer.Ordinal);
        var survivors = new List<int>();
        foreach (var id in before)
            if (targetSlots.TryGetValue(id, out var slots) && slots.TryDequeue(out var index))
                survivors.Add(index);

        // Fill only the survivor slots, leaving the intended addition positions
        // intact. Keep each destination receipt with the video it describes.
        var destinations = survivors.Order().ToArray();
        if (survivors.SequenceEqual(destinations)) return;
        var orderedMembers = survivors.Select(index => members[index]).ToArray();
        for (var index = 0; index < destinations.Length; index++)
        {
            var destination = destinations[index];
            var member = orderedMembers[index];
            target[destination] = member.ExternalId!;
            members[destination] = member;
        }
    }

    private static Dictionary<string, string>? SelectRetainedYouTubeOccurrences(LinkRead read,
        List<PlaylistEntry> entries, List<Guid> resolvedEntryIds, string[] desiredVideoIds)
    {
        var link = read.Link;
        if (read.Snapshot.Id != link.ServicePlaylistId
            || !PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, read.Account, "youtube")
            || PlaylistSyncBaseline.Parse(link.BaselineJson) is not { } baseline)
            return null;

        var readableByVideo = read.Snapshot.Tracks.Where(item => item.IsAvailable)
            .ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var reductions = resolvedEntryIds.Zip(desiredVideoIds)
            .GroupBy(item => item.Second, StringComparer.Ordinal)
            .Where(group => group.Count() < readableByVideo[group.Key].Count()).ToArray();
        if (reductions.Length == 0) return null;

        var entriesById = entries.ToDictionary(entry => entry.Id);
        var priorByEntry = baseline.Items.Where(item => item.DestinationBinding is not null)
            .ToLookup(item => (item.DestinationBinding!.EntryId, item.ExternalId));
        var priorById = baseline.Items.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var slots = read.Snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var retained = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in reductions)
        {
            var exactIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (entryId, videoId) in group)
            {
                var entry = entriesById[entryId];
                if (priorByEntry[(entryId, videoId)].Take(2).ToArray() is not [var prior]
                    || prior.Service != "youtube" || prior.DestinationBinding != PlaylistDestinationBinding.From(link, entry)
                    || prior.TrackId != entry.TrackId || prior.ObservationId != entry.TrackObservationId
                    || prior.RemoteItemId is not { } itemId || !IsStableYouTubeItemId(itemId)
                    || priorById[itemId].Count() != 1
                    || slots[itemId].Take(2).ToArray() is not [{ IsAvailable: true } slot]
                    || slot.ExternalId != videoId
                    || slot.TrackId is { } trackId && trackId != prior.TrackId
                    || slot.ObservationId is { } observationId && observationId != prior.ObservationId)
                    break;
                exactIds.Add(itemId);
            }
            // Incomplete receipts leave surplus selection to the normal matcher.
            if (exactIds.Count == group.Count())
                foreach (var itemId in exactIds)
                    retained.Add(itemId, group.Key);
        }
        return retained;
    }

    private readonly record struct SpotifyDestinationClaim(Guid? EntryId, Guid? TrackId);

    private static void AddSpotifyDestinationClaim(Dictionary<string, SpotifyDestinationClaim> claims, string id,
        SpotifyDestinationClaim claim)
    {
        if (!claims.TryAdd(id, claim))
        {
            var existing = claims[id];
            claims[id] = new(existing.EntryId == claim.EntryId ? claim.EntryId : null,
                existing.TrackId == claim.TrackId ? claim.TrackId : null);
        }
    }

    private static Dictionary<string, SpotifyDestinationClaim> ReadSpotifyDestinationClaims(LinkRead read, List<PlaylistEntry> entries)
    {
        var claims = new Dictionary<string, SpotifyDestinationClaim>(StringComparer.Ordinal);
        var scope = PlaylistDestinationBinding.From(read.Link, new PlaylistEntry());
        var remoteIds = read.Snapshot.Tracks.Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
        var byId = entries.ToDictionary(entry => entry.Id);
        foreach (var item in (read.Previous ?? []).Concat(read.Acknowledged ?? read.Items))
        {
            if (item.ExternalId is not { } id || !remoteIds.Contains(id)
                || item.DestinationBinding is not { } binding
                || binding != (scope with { EntryId = binding.EntryId, ObservationTrackId = binding.ObservationTrackId }))
                continue;
            var trackId = byId.GetValueOrDefault(binding.EntryId)?.TrackId == item.TrackId ? item.TrackId : null;
            AddSpotifyDestinationClaim(claims, id, new(binding.EntryId, trackId));
        }

        var byObservation = entries.ToLookup(entry => entry.TrackObservationId);
        var byTrack = entries.ToLookup(entry => entry.TrackId);
        foreach (var group in read.Snapshot.Tracks.GroupBy(item => item.ExternalId, StringComparer.Ordinal))
        {
            if (claims.TryGetValue(group.Key, out var bound))
            {
                if (bound.TrackId is { } trackId && group.Any(item => item.TrackId is { } observed && observed != trackId))
                    claims[group.Key] = bound with { TrackId = null };
                continue;
            }
            // Independent provider reads need no destination binding. Reserve
            // the ID even if the local member cannot be identified uniquely.
            foreach (var item in group)
            {
                var owner = item.ObservationId is { } observationId && byObservation[observationId].Take(2).ToArray() is [var observed]
                    ? observed
                    : item.TrackId is { } trackId && byTrack[trackId].Take(2).ToArray() is [var tracked] ? tracked : null;
                var canonical = owner is null || owner.TrackId == item.TrackId ? item.TrackId : null;
                AddSpotifyDestinationClaim(claims, group.Key, new(owner?.Id, canonical));
            }
        }
        return claims;
    }

    private static HashSet<Guid> UnavailableEntries(LinkRead read, List<PlaylistEntry> entries, HashSet<string> unavailable,
        out HashSet<Guid> exactUnavailableEntries)
    {
        exactUnavailableEntries = [];
        var protectedEntries = new HashSet<Guid>();
        if (unavailable.Count == 0) return protectedEntries;
        var link = read.Link;
        var entriesById = entries.ToDictionary(entry => entry.Id);
        var exact = read.ConfirmedYouTubeOccurrences.ToHashSet();
        foreach (var item in read.Deferred)
            if (item.DestinationBinding is { } binding && entriesById.TryGetValue(binding.EntryId, out var entry)
                && binding == (PlaylistDestinationBinding.From(link, entry) with { ObservationTrackId = binding.ObservationTrackId }))
            {
                protectedEntries.Add(entry.Id);
                if (exact.Contains(item) && entry.TrackId == item.TrackId && entry.TrackObservationId == item.ObservationId)
                    exactUnavailableEntries.Add(entry.Id);
            }

        var acknowledgedIds = read.Deferred.Select(item => item.ExternalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unbound = read.Deferred.Where(item => item.DestinationBinding is null)
            .Concat(read.Snapshot.Tracks.Where(item => !item.IsAvailable && !IsOpaqueUnavailableId(item.ExternalId)
                && !acknowledgedIds.Contains(item.ExternalId)
                && (item.TrackId is not null || item.ObservationId is not null))
                .Select(item => PlaylistSyncItem.From(item, link.Service)));
        foreach (var item in unbound)
        {
            var available = entries.Where(entry => !protectedEntries.Contains(entry.Id));
            var match = available.FirstOrDefault(entry => item.ObservationId is { } observationId && entry.TrackObservationId == observationId)
                ?? available.FirstOrDefault(entry => PlaylistSyncItem.From(entry).Identity == item.Identity);
            if (match is not null) protectedEntries.Add(match.Id);
        }
        return protectedEntries;
    }

    private static string? AttachedDestinationId(PlaylistEntry entry, string service, int userId)
    {
        var observation = entry.TrackObservation;
        var track = entry.Track;
        if (observation?.SourceType == service && ProviderCatalogPolicy.HasOwnedInput(observation, userId)
            && (track is null || observation.TrackId == track.Id))
            return observation.ExternalId;
        return null;
    }
}
