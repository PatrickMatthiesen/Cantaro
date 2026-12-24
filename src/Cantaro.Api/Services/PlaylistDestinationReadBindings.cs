using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

// Read membership is scoped to the exact account/link/entry. Apply it before a
// provider can mistake our own export for independent catalog/artist evidence.
internal static class PlaylistDestinationReadBindings
{
    public static async Task<IReadOnlyList<PlaylistRemoteTrack>> BindReadAsync(ApplicationDbContext db,
        PlatformAccountContext account, string service, string playlistId,
        IReadOnlyList<PlaylistRemoteTrack> incoming, CancellationToken ct,
        ISet<int>? ownedYouTubeReferenceSlots = null)
    {
        // Inactive links retain export provenance. Losing authority to write
        // must not turn our previous exports into independent catalog evidence.
        var links = await db.ServicePlaylistMappings.AsNoTracking().Include(item => item.ConnectedServiceAccount)
            .Where(item => item.UserId == account.UserId && item.Playlist!.UserId == account.UserId
                && item.Service == service && item.ServicePlaylistId == playlistId).ToListAsync(ct);
        var original = incoming.Select(item => PlaylistSyncItem.From(item, service) with
        {
            RemoteItemId = service == "youtube" ? item.RemoteItemId : null
        }).ToList();
        var bound = new PlaylistSyncItem?[incoming.Count];
        var unavailableMembership = new HashSet<string>(StringComparer.Ordinal);
        var conflictedSlots = new HashSet<int>();
        foreach (var link in links)
        {
            if (!PlaylistDestinationIdentityEvidence.IsReadAccount(link, account, service))
            {
                var protectedIds = ProtectedIds(link);
                if (incoming.Any(item => item.IsAvailable && protectedIds.Contains(item.ExternalId))) throw ChangedBinding();
                continue;
            }
            if (service == "youtube")
                unavailableMembership.UnionWith(ReadMembership(link).Select(item => item.ExternalId).OfType<string>());
            // Validate each receipt against the raw read. A previous mapping's
            // entry binding is never input to another mapping's validator.
            var sourceSlots = ownedYouTubeReferenceSlots is null ? null : new HashSet<int>();
            var candidate = await BindAsync(db, link, account, original, ct, rawRead: incoming,
                ownedYouTubeReferenceSlots: sourceSlots);
            for (var index = 0; index < candidate.Count; index++)
            {
                var item = candidate[index];
                if (item.DestinationBinding is null && item.ReadScope is null) continue;
                if (bound[index] is { } previous)
                {
                    // More than one mapping can retain membership for a remote slot.
                    // Neither mapping then establishes the original source on its own.
                    ownedYouTubeReferenceSlots?.Remove(index);
                    if (previous.ReadScope?.DeferredSpotify is not null || item.ReadScope?.DeferredSpotify is not null)
                        throw ChangedBinding();
                    if (previous.TrackId != item.TrackId)
                    {
                        if (incoming[index].IsAvailable) throw ChangedBinding();
                        conflictedSlots.Add(index);
                        continue;
                    }
                    // Source observations for the same recording can differ.
                    // Choose consistently without depending on mapping GUIDs.
                    if (previous.DestinationBinding is not null && item.DestinationBinding is null
                        || (previous.DestinationBinding is null) == (item.DestinationBinding is null)
                        && Nullable.Compare(previous.ObservationId, item.ObservationId) <= 0) continue;
                }
                else if (sourceSlots?.Contains(index) == true)
                    ownedYouTubeReferenceSlots!.Add(index);
                bound[index] = item;
            }
        }
        return incoming.Select((item, index) =>
        {
            if (!conflictedSlots.Contains(index) && bound[index] is { } source)
            {
                if (source.ReadScope?.DeferredSpotify is not null)
                    return item with { TrackId = null, ObservationId = null, DestinationBinding = null,
                        ReadScope = source.ReadScope };
                return item with { TrackId = source.TrackId, ObservationId = source.ObservationId,
                    DestinationBinding = null, ReadScope = source.ReadScope ?? new(account.UserId, account.ConnectedServiceAccountId,
                        source.DestinationBinding!.ExternalAccountId, service, playlistId,
                        source.DestinationBinding.ObservationTrackId) };
            }
            // A stale local observation must not change the identity acknowledged
            // for an unavailable slot. Leave that slot opaque to reconciliation.
            if (!item.IsAvailable && (conflictedSlots.Contains(index) || unavailableMembership.Contains(item.ExternalId)))
                return item with { ReadScope = new(account.UserId, account.ConnectedServiceAccountId,
                    account.ExpectedExternalAccountId!, service, playlistId, null) };
            return item;
        }).ToArray();
    }

    public static async Task<List<PlaylistSyncItem>> BindAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlatformAccountContext account, List<PlaylistSyncItem> incoming, CancellationToken ct,
        HashSet<Guid>? confirmedEntries = null, IReadOnlyList<PlaylistSyncItem>? acknowledged = null,
        IReadOnlyList<PlaylistRemoteTrack>? rawRead = null, ISet<int>? ownedYouTubeReferenceSlots = null,
        PlaylistRemoteSnapshot? spotifyAliasRead = null, PlaylistRemoteSnapshot? youtubeRead = null)
    {
        var retainedRead = rawRead is not null;
        if (!(retainedRead ? PlaylistDestinationIdentityEvidence.IsReadAccount(link, account, link.Service)
            : PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, link.Service)))
        {
            if (incoming.Any(item => item.ReadScope?.DeferredSpotify is not null)) throw ChangedBinding();
            return incoming;
        }
        var protectedIds = retainedRead ? ProtectedIds(link) : [];
        var entries = await db.PlaylistEntries.AsNoTracking().Where(item => item.PlaylistId == link.PlaylistId)
            .Include(item => item.Track).ThenInclude(track => track!.ProviderItems)

            .Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem).OrderBy(item => item.Position).ToListAsync(ct);
        var byId = entries.ToDictionary(entry => entry.Id);
        var saved = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
        var authorized = await PlaylistDestinationIdentityEvidence.FindManyAsync(db, account, link.Service, entries, link, ct);
        var choices = new List<PlaylistSyncItem>();
        var rebound = new HashSet<PlaylistSyncItem>();

        if (!retainedRead)
        {
            foreach (var item in incoming.Where(item => item.ReadScope is { DeferredSpotify: null }))
            {
                var scope = item.ReadScope!;
                if (scope.UserId != link.UserId || scope.ConnectedServiceAccountId != link.ConnectedServiceAccountId
                    || scope.ExternalAccountId != link.ExternalAccountId || scope.Service != link.Service
                    || scope.ServicePlaylistId != link.ServicePlaylistId) throw ChangedBinding();
                // A retained receipt suppresses ingestion for this account/remote.
                // Membership is established only for this mapping's own entries.
                foreach (var entry in entries.Where(entry => entry.TrackId == item.TrackId
                    && entry.TrackObservationId == item.ObservationId))
                    choices.Add(item with { DestinationBinding = PlaylistDestinationBinding.From(link, entry), ReadScope = null });
            }
        }

        // Baselines acknowledge membership, not permission for a new export. Keep
        // them usable after metadata changes and local entry removal, so a remote
        // occurrence does not become a spurious addition in the three-way merge.
        // Pending writes acknowledge only occurrences actually present in this read.
        // They do not authorize exporting an absent destination after a proof expires.
        var savedMembership = ReadMembership(link);
        var membership = acknowledged ?? savedMembership;
        // Recovery requires an unambiguous receipt from the original baseline.
        var sourceReceipts = ownedYouTubeReferenceSlots is not null && rawRead is not null
            && link.Service == "youtube" && link.State == "active" && link.PendingWriteJson is null
            ? savedMembership.Where(item => item.ExternalId is not null)
                .Select(item => item with { RemoteItemId = null }).Distinct()
                .GroupBy(item => item.ExternalId!, StringComparer.Ordinal).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal)
            : null;
        var scopedReads = incoming.Where(item => item.ReadScope is { DeferredSpotify: null }).ToArray();
        var spotifyReceipts = link.Service == "spotify"
            ? PlaylistSyncBaseline.Parse(link.BaselineJson)?.Items.Where(item => item.ExternalId is not null)
                .ToLookup(item => item.ExternalId!, StringComparer.Ordinal) : null;
        var legacyIds = (retainedRead ? incoming : scopedReads.AsEnumerable()).Select(item => item.ExternalId)
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var legacy = link.Service == "youtube" ? savedMembership.Where(item => item.DestinationBinding is null
                && item.Service == link.Service && item.ExternalId is not null && item.ObservationId is not null
                && legacyIds.Contains(item.ExternalId))
            .ToLookup(item => item.ExternalId!, StringComparer.Ordinal) : null;
        foreach (var item in membership)
        {
            var binding = item.DestinationBinding;
            if (binding is null && item.TrackId is not null && item.ExternalId is not null)
            {
                // Upgrade older acknowledged baselines only when a scoped proof
                // identifies the occurrence and its canonical/source membership.
                // The metadata fingerprint still gates new outbound matching.
                var proofs = saved.Where(pair => pair.Value.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
                    && pair.Value.ExternalId == item.ExternalId
                    && pair.Value.Scope == PlaylistMatchingProgress.ScopeFor(link, new PlaylistEntry { Id = pair.Key })
                    && (!byId.TryGetValue(pair.Key, out var member)
                        || member.TrackId == item.TrackId && member.TrackObservationId == item.ObservationId)).ToArray();
                if (proofs.Length == 1)
                {
                    var entryId = proofs[0].Key;
                    binding = new(link.UserId, link.PlaylistId, link.Id, link.ConnectedServiceAccountId,
                        link.ExternalAccountId, link.Service, link.ServicePlaylistId, entryId,
                        item.ObservationId is null ? null : item.TrackId);
                }
            }
            if (binding is null || item.ExternalId is null
                || binding.UserId != account.UserId || binding.PlaylistId != link.PlaylistId
                || binding.MappingId != link.Id || binding.Service != link.Service
                || binding.ConnectedServiceAccountId != account.ConnectedServiceAccountId
                || binding.ExternalAccountId != link.ExternalAccountId
                || binding.ServicePlaylistId != link.ServicePlaylistId) continue;
            if (item.DestinationBinding is not null && YouTubeMembershipKey(item) is not null
                && byId.TryGetValue(binding.EntryId, out var member)
                && (item.TrackId is null) != (member.TrackId is null)
                && member.OwnerUserId == account.UserId && member.TrackObservation is { } source
                && source.Id == item.ObservationId && source.OwnerUserId == account.UserId
                && source.SourceType == link.Service && source.ExternalId == item.ExternalId
                && source.TrackId == member.TrackId
                && (member.TrackId is null
                    ? source.MatchStatus == TrackMatchingStatuses.Pending
                        && (source.InputKind == ObservationInputKind.Reference
                            || member.SourceService == "youtube" && source.InputKind == ObservationInputKind.Public
                                && ObservationInput.ReadMatchProvenance(source)?.Kind == ObservationMatchKind.Invalidated)
                    : source.MatchStatus == TrackMatchingStatuses.Matched))
            {
                // The same owned occurrence survived matching or invalidation.
                // Keep its membership without reviving the earlier recording.
                var current = item with { TrackId = member.TrackId,
                    DestinationBinding = binding with { ObservationTrackId = source.TrackId } };
                rebound.Add(current);
                choices.Add(current);
                continue;
            }
            // A prior read can acknowledge an owned YouTube observation before
            // matching. Reuse it only for the identical, still-present entry.
            if (item.TrackId is null && (link.Service != "youtube" || item.Service != link.Service
                || binding.ObservationTrackId is not null
                || !byId.TryGetValue(binding.EntryId, out var pending)
                || pending.OwnerUserId != account.UserId || pending.TrackObservation is not { } observation
                || observation.SourceType != link.Service || observation.ExternalId != item.ExternalId
                || observation.MatchStatus != TrackMatchingStatuses.Pending)) continue;
            if (byId.TryGetValue(binding.EntryId, out var entry)
                && (entry.TrackId != item.TrackId || entry.TrackObservationId != item.ObservationId)) continue;
            choices.Add(item with { DestinationBinding = binding });
        }
        // Fresh choices can bind an observed occurrence before its first export.
        var existingChoiceEntries = choices.Select(item => (item.DestinationBinding!.EntryId, item.ExternalId!))
            .ToHashSet();
        var spotifyMembers = link.Service == "spotify"
            ? choices.ToLookup(item => item.ExternalId!, StringComparer.Ordinal)
            : null;
        var allowSpotifyDuplicates = spotifyMembers is { Count: > 0 }
            && await db.Playlists.AnyAsync(playlist => playlist.Id == link.PlaylistId && playlist.AllowDuplicateTracks, ct);
        foreach (var entry in entries.Where(entry => link.State == "active" && acknowledged is null && entry.TrackId is not null
            && saved.TryGetValue(entry.Id, out var proof) && PlaylistMatchingProgress.CanReuse(proof, entry, link)
            && proof.ExternalId is not null && authorized.GetValueOrDefault(entry.Id) == proof.ExternalId))
        {
            var proof = saved[entry.Id];
            var id = proof.ExternalId!;
            if (proof.ManualConfirmation) confirmedEntries?.Add(entry.Id);
            else if (spotifyMembers is not null && spotifyMembers[id].Any(item => item.DestinationBinding!.EntryId != entry.Id
                && (!allowSpotifyDuplicates || item.TrackId != entry.TrackId)))
                continue;
            if (existingChoiceEntries.Add((entry.Id, id)))
                choices.Add(PlaylistSyncItem.From(entry) with { ExternalId = id, Service = link.Service,
                    DestinationBinding = PlaylistDestinationBinding.From(link, entry) });
        }

        var observationIds = choices.Concat(membership).Concat(scopedReads).Concat(legacy?.SelectMany(group => group) ?? [])
            .Concat(spotifyReceipts?.SelectMany(group => group) ?? [])
            .Select(item => item.ObservationId).OfType<Guid>().Distinct().ToArray();
        var observations = new Dictionary<Guid, TrackObservation>();
        foreach (var chunk in observationIds.Chunk(256))
        {
            var rows = await db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
                .Where(item => chunk.Contains(item.Id)).ToListAsync(ct);
            foreach (var row in rows) observations[row.Id] = row;
        }
        foreach (var item in scopedReads)
            if (item.ObservationId is { } id && (!observations.TryGetValue(id, out var observation)
                || observation.TrackId != item.ReadScope!.ObservationTrackId
                || observation.OwnerUserId != account.UserId)) throw ChangedBinding();
        var trackIds = choices.Select(item => item.TrackId).OfType<Guid>().Distinct().ToArray();
        var tracks = new HashSet<Guid>();
        foreach (var chunk in trackIds.Chunk(256))
        {
            tracks.UnionWith(await db.Tracks.AsNoTracking().Where(item => chunk.Contains(item.Id))
                .Select(item => item.Id).ToListAsync(ct));
        }
        var independentIds = membership.Where(item => item.ObservationId is { } id
            && observations.TryGetValue(id, out var observation) && observation.SourceType == link.Service
            && observation.OwnerUserId == account.UserId && ObservationInput.Read(observation, account.UserId, DateTimeOffset.UtcNow) is not null
            && observation.ExternalId == item.ExternalId && observation.TrackId == item.TrackId)
            .Select(item => item.ExternalId!).ToHashSet(StringComparer.Ordinal);
        var assignments = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var catalogConflicts = new HashSet<string>(StringComparer.Ordinal);
        var spotifyCatalog = new Dictionary<string, ProviderCatalogItem>(StringComparer.Ordinal);
        var deferredReads = incoming.Where(item => item.ReadScope?.DeferredSpotify is not null).ToArray();
        var aliasReadIds = spotifyAliasRead is null || spotifyReceipts is null ? []
            : spotifyReceipts.SelectMany(group => group).Where(item => item.TrackId is not null)
                .GroupBy(item => item.TrackId).Where(group => group.Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Skip(1).Any())
                .SelectMany(group => group.Select(item => item.ExternalId!));
        foreach (var keys in choices.Select(item => item.ExternalId!).Concat(protectedIds)
            .Concat(scopedReads.Select(item => item.ExternalId).OfType<string>())
            .Concat(deferredReads.Select(item => item.ExternalId).OfType<string>())
            .Concat(aliasReadIds).Concat(legacy?.Select(group => group.Key) ?? []).Distinct(StringComparer.Ordinal).Chunk(256))
        {
            var sources = await db.ProviderCatalogItems.AsNoTracking()
                .Where(item => item.SourceType == link.Service && keys.Contains(item.ExternalId))
                .ToListAsync(ct);
            foreach (var source in sources)
            {
                if (link.Service == "spotify") spotifyCatalog.Add(source.ExternalId, source);
                if (source.AssociationState == RecordingAssociationState.Conflicted) catalogConflicts.Add(source.ExternalId);
                if (!ProviderCatalogPolicy.IsVerified(source, DateTimeOffset.UtcNow)) continue;
                if (!assignments.TryGetValue(source.ExternalId, out var ids)) assignments[source.ExternalId] = ids = [];
                ids.Add(source.TrackId!.Value);
            }
        }
        var now = DateTimeOffset.UtcNow;
        var deferredByPosition = new Dictionary<int, DeferredSpotifyOccurrence>();
        if (spotifyReceipts is not null && link.State == "active" && link.PendingWriteJson is null
            && (retainedRead || deferredReads.Length > 0))
        {
            var slots = Enumerable.Range(0, incoming.Count).Where(position => incoming[position].ExternalId is not null)
                .ToLookup(position => incoming[position].ExternalId!, StringComparer.Ordinal);
            foreach (var group in FindUnambiguousSpotifyReceiptGroups(spotifyReceipts, id => slots[id].Count()))
            {
                if (!spotifyCatalog.TryGetValue(group.Key, out var catalog) || assignments.ContainsKey(group.Key)) continue;
                var deferred = new List<DeferredSpotifyOccurrence>();
                foreach (var receipt in group)
                {
                    if (!byId.TryGetValue(receipt.DestinationBinding!.EntryId, out var entry)
                        || !observations.TryGetValue(receipt.ObservationId!.Value, out var observation)
                        || TryDeferSpotify(link, receipt, entry, observation, catalog, now) is not { } occurrence)
                        break;
                    deferred.Add(occurrence);
                }
                var positions = slots[group.Key];
                if (deferred.Count != positions.Count()
                    || (rawRead is not null && positions.Any(position => !rawRead[position].IsAvailable))
                    || (!retainedRead && positions.All(position => incoming[position].ReadScope?.DeferredSpotify is null)))
                    continue;
                // Equal Spotify IDs have no separate occurrence IDs. Pair each slot
                // with its baseline receipt in order after validating the whole group.
                foreach (var (position, occurrence) in positions.Zip(deferred))
                    deferredByPosition.Add(position, occurrence);
            }
        }
        if (deferredReads.Length > 0)
        {
            if (deferredReads.Length != deferredByPosition.Count) throw ChangedBinding();
            foreach (var (position, occurrence) in deferredByPosition)
            {
                var item = incoming[position];
                if (item is not { Service: "spotify", TrackId: null, ObservationId: null, DestinationBinding: null }
                    || item.ReadScope != ScopeForDeferred(occurrence)) throw ChangedBinding();
            }
            confirmedEntries?.UnionWith(deferredByPosition.Values.Select(item => item.Receipt.DestinationBinding!.EntryId));
        }
        foreach (var item in scopedReads)
            if (item.ExternalId is { } id && assignments.TryGetValue(id, out var assigned)
                && assigned.Any(trackId => trackId != item.TrackId)) throw ChangedBinding();
        var spotifyAliases = spotifyReceipts is not null && link.PendingWriteJson is null
            && spotifyAliasRead is { IsComplete: true } && spotifyAliasRead.Id == link.ServicePlaylistId
            ? FindSpotifyAliases(link, spotifyAliasRead, incoming, spotifyReceipts, byId, observations, spotifyCatalog, now)
            : [];
        if (rebound.Count > 0)
        {
            var readableIds = (rawRead is null ? scopedReads.Select(item => item.ExternalId)
                : rawRead.Where(item => item.IsAvailable).Select(item => item.ExternalId)).ToHashSet(StringComparer.Ordinal);
            foreach (var item in rebound)
            {
                var id = item.ExternalId!;
                if (readableIds.Contains(id) && (catalogConflicts.Contains(id)
                    || assignments.TryGetValue(id, out var assigned) && assigned.Any(trackId => trackId != item.TrackId)))
                    throw ChangedBinding();
            }
        }
        choices = choices.Where(item => (item.TrackId is { } trackId ? tracks.Contains(trackId) : item.ObservationId is not null)
            && (item.ObservationId is null || observations.TryGetValue(item.ObservationId.Value, out var observation)
                && observation.TrackId == item.DestinationBinding!.ObservationTrackId
                && observation.OwnerUserId == account.UserId)
            && (!assignments.TryGetValue(item.ExternalId!, out var ids) || ids.All(id => id == item.TrackId))).ToList();
        HashSet<(string ExternalId, Guid? TrackId, Guid? ObservationId)>? choiceIdentities = null;
        foreach (var item in scopedReads)
        {
            if (item.ExternalId is not { } id || legacy is null || item.TrackId is null
                || !legacy[id].Any(receipt => (receipt.TrackId is null || receipt.TrackId == item.TrackId)
                    && receipt.ObservationId == item.ObservationId)) continue;
            choiceIdentities ??= choices.Select(choice => (choice.ExternalId!, choice.TrackId, choice.ObservationId))
                .ToHashSet();
            if (choiceIdentities.Contains((id, item.TrackId, item.ObservationId))) continue;
            var member = FindLegacyMember(link, legacy[id], entries, observations, available: true);
            if (member is not { } match || catalogConflicts.Contains(id)) throw ChangedBinding();
            var added = item with { ObservationId = match.Entry.TrackObservationId,
                DestinationBinding = PlaylistDestinationBinding.From(link, match.Entry), ReadScope = null };
            choices.Add(added);
            choiceIdentities.Add((added.ExternalId!, added.TrackId, added.ObservationId));
        }
        var youtubeSlots = link.Service == "youtube"
            ? rawRead ?? (youtubeRead is { IsComplete: true } && youtubeRead.Id == link.ServicePlaylistId ? youtubeRead.Tracks : null)
            : null;
        var previousYouTube = youtubeSlots is null ? [] : PlaylistSyncBaseline.Parse(link.BaselineJson)?.Items ?? [];
        var previousSlotIds = previousYouTube.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var currentSlotIds = youtubeSlots?.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var pendingYouTube = rawRead is not null && legacy is { Count: > 0 }
            ? PlaylistSyncBaseline.Parse(link.PendingWriteJson) : null;
        // A legacy membership-only pending write can corroborate an overlapping
        // receipt. It cannot supply a new source or replace the baseline identity.
        var legacyPending = pendingYouTube is { TrackWrite: null }
            && pendingYouTube.Items.All(item => item.DestinationBinding is null && item.RemoteItemId is null);
        var legacySourceSlots = rawRead is not null && legacy is { Count: > 0 } && link.State == "active"
            && (link.PendingWriteJson is null || legacyPending)
            ? rawRead.ToLookup(item => item.ExternalId, StringComparer.Ordinal) : null;
        var previousVideos = legacySourceSlots is null ? null : previousYouTube.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var pendingVideos = legacyPending ? pendingYouTube!.Items.ToLookup(item => item.ExternalId, StringComparer.Ordinal) : null;
        var sourceEntries = legacySourceSlots is null ? null : entries.ToLookup(entry => entry.TrackObservationId);
        var legacyProofs = legacySourceSlots is null ? null : saved.Where(pair =>
            pair.Value.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion)
            .ToLookup(pair => pair.Value.ExternalId, pair => pair.Key, StringComparer.Ordinal);
        // After the merge, a retained readable slot can acknowledge its new local
        // entry. Only upgrade the same unbound ID and recording from the baseline.
        var verifiedSlots = acknowledged?.Where(item => item.RemoteItemId is { } id && item.DestinationBinding is not null
                && previousSlotIds[id].Take(2).ToArray() is [var prior] && prior.DestinationBinding is null
                && prior.ExternalId == item.ExternalId && prior.TrackId == item.TrackId && prior.ObservationId == item.ObservationId)
            .ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var exactYouTube = youtubeSlots is null ? [] : BindExactYouTubeSlots(youtubeSlots, previousYouTube.Select(item =>
            verifiedSlots?[item.RemoteItemId].Take(2).ToArray() is [var occurrence] ? occurrence : item).ToList(), choices, rebound);
        var hasUnverifiedUnavailableSlot = youtubeSlots?.Any(slot => !slot.IsAvailable
            && (slot.RemoteItemId is not { } id || !exactYouTube.ContainsKey(id))) == true;
        var opaqueEntries = exactYouTube.Values.Where(slot => !slot.Available)
            .Select(slot => (slot.Receipt.ExternalId, slot.Receipt.DestinationBinding!.EntryId)).ToHashSet();
        var opaqueRecordings = exactYouTube.Where(slot => !slot.Value.Available)
            .ToLookup(slot => slot.Value.Receipt.ExternalId!, StringComparer.Ordinal);
        var readableEntries = exactYouTube.Values.Where(slot => slot.Available)
            .Select(slot => (slot.Receipt.ExternalId, slot.Receipt.DestinationBinding!.EntryId)).ToHashSet();
        var grouped = choices.Where(item => !opaqueEntries.Contains((item.ExternalId, item.DestinationBinding!.EntryId)))
            .DistinctBy(item => (item.ExternalId, item.DestinationBinding!.EntryId))
            .GroupBy(item => item.ExternalId!).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var unreserved = readableEntries.Count == 0 ? grouped : grouped.ToDictionary(pair => pair.Key,
            pair => pair.Value.Where(item => !readableEntries.Contains((item.ExternalId, item.DestinationBinding!.EntryId))).ToArray(),
            StringComparer.Ordinal);
        var legacyExports = new HashSet<string>(StringComparer.Ordinal);
        if (rawRead is not null && legacy is not null && link.State == "active")
        {
            foreach (var ids in rawRead.Where(item => item.IsAvailable && legacy.Contains(item.ExternalId))
                .Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Chunk(256))
                legacyExports.UnionWith(await db.PlaylistExportAttempts.AsNoTracking().Where(item => item.UserId == link.UserId
                    && item.Service == link.Service && item.ExternalAccountId == link.ExternalAccountId
                    && item.ServicePlaylistId == link.ServicePlaylistId && ids.Contains(item.ExternalTrackId))
                    .Select(item => item.ExternalTrackId).ToListAsync(ct));
        }
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        return incoming.Select((item, position) =>
        {
            var available = rawRead?[position].IsAvailable ?? true;
            if (item.ExternalId is { } spotifyId && spotifyReceipts is not null)
            {
                if (item.ReadScope?.DeferredSpotify is not null) return item;
                if (spotifyAliases.TryGetValue(spotifyId, out var alias))
                {
                    confirmedEntries?.Add(alias.DestinationBinding!.EntryId);
                    return alias;
                }
                if (retainedRead && deferredByPosition.TryGetValue(position, out var deferred))
                {
                    if (item.TrackId is { } observedTrackId && observedTrackId != deferred.Receipt.TrackId
                        || item.ObservationId is { } observedObservationId && observedObservationId != deferred.Receipt.ObservationId)
                        throw ChangedBinding();
                    return deferred.Receipt with { ReadScope = ScopeForDeferred(deferred) };
                }
                if (available && retainedRead && spotifyReceipts[spotifyId].Any(receipt => receipt.DestinationBinding is not null
                    && receipt.ObservationId is { } id && observations.TryGetValue(id, out var observation)
                    && observation is { InputKind: ObservationInputKind.Public, SourceType: "spotify" }
                    && observation.ExternalId == spotifyId
                    && RejectSpotifyReceipt(receipt, observation, spotifyCatalog.GetValueOrDefault(spotifyId), now)))
                    throw ChangedBinding();
            }
            var exact = item.RemoteItemId is { } slotId && exactYouTube.TryGetValue(slotId, out var slot)
                ? slot.Receipt : null;
            if (exact is null && ReadYouTubeCopy(item) is { } scopedCopy) return scopedCopy;
            if (exact is null && (item.ExternalId is null || !grouped.ContainsKey(item.ExternalId)))
            {
                if (item.DestinationBinding is not null) throw ChangedBinding();
                if (item.ExternalId is not { } unbound) return item;
                if (legacy is not null && (!available || legacyExports.Contains(unbound)))
                {
                    if (available && ReadLegacyYouTubeSource(item, unbound) is { } sourceReceipt)
                    {
                        ownedYouTubeReferenceSlots?.Add(position);
                        return sourceReceipt;
                    }
                    // A current public observation can be re-matched independently of
                    // its historical recording. Never restore the old match over it.
                    if (available && !catalogConflicts.Contains(unbound)
                        && !assignments.ContainsKey(unbound) && legacy[unbound].Any(receipt =>
                            receipt.ObservationId is { } observationId && observations.TryGetValue(observationId, out var source)
                            && source.SourceType == link.Service && source.ExternalId == unbound
                            && source.InputKind == ObservationInputKind.Public
                            && (!protectedIds.Contains(unbound) || independentIds.Contains(unbound)
                                && receipt.TrackId is null && source.TrackId is null
                                && source.MatchStatus is TrackMatchingStatuses.Ambiguous or TrackMatchingStatuses.NoMatch)
                            && ObservationInput.Read(source, account.UserId, DateTimeOffset.UtcNow) is not null))
                        return item;
                    var eligible = opaqueEntries.Count == 0 ? entries
                        : entries.Where(entry => !opaqueEntries.Contains((unbound, entry.Id))).ToList();
                    var member = FindLegacyMember(link, legacy[unbound], eligible, observations, available);
                    if (member is { } match && !catalogConflicts.Contains(unbound)
                        && (!assignments.TryGetValue(unbound, out var assigned)
                        || assigned.All(trackId => trackId == match.Receipt.TrackId)))
                    {
                        if (available && assignments.ContainsKey(unbound)) return item;
                        return match.Receipt with { DestinationBinding = PlaylistDestinationBinding.From(link, match.Entry)
                            with { ObservationTrackId = match.Receipt.TrackId } };
                    }
                    if (legacyExports.Contains(unbound)) throw ChangedBinding();
                }
                if (available && protectedIds.Contains(unbound) && !assignments.ContainsKey(unbound)
                    && !independentIds.Contains(unbound)) throw ChangedBinding();
                return item;
            }
            var videoId = exact?.ExternalId ?? item.ExternalId!;
            var choice = exact ?? NextChoice(videoId);
            if (item.TrackId is not null && item.TrackId != choice.TrackId)
            {
                if (item.DestinationBinding is not null) throw ChangedBinding();
                if (available && protectedIds.Contains(videoId) && !assignments.ContainsKey(videoId)) throw ChangedBinding();
                return item;
            }
            if (!available && rebound.Contains(choice)) return item;
            // A real source observation or established recording mapping remains
            // independent import evidence. Keep those reads on normal ingestion.
            if (retainedRead && available && !rebound.Contains(choice) && (assignments.ContainsKey(videoId)
                || choice.ObservationId is { } observationId && observations.TryGetValue(observationId, out var source)
                    && source.OwnerUserId == account.UserId && !string.IsNullOrWhiteSpace(source.Title)
                    && source.SourceType == link.Service && source.ExternalId == videoId && source.TrackId == choice.TrackId))
                return item;
            // An unverified unavailable slot may still be the original. Avoid
            // assigning its deleted entry to the copy by video ID alone.
            if (retainedRead && available && exact is null && hasUnverifiedUnavailableSlot
                && !byId.ContainsKey(choice.DestinationBinding!.EntryId)
                && IsAcknowledgedYouTubeOriginal(choice.RemoteItemId, choice)
                && IsAcknowledgedYouTubeCopy(item, choice)) throw ChangedBinding();
            if (byId.ContainsKey(choice.DestinationBinding!.EntryId))
                confirmedEntries?.Add(choice.DestinationBinding.EntryId);
            if (available && sourceReceipts is not null && sourceReceipts.TryGetValue(videoId, out var receipt)
                && receipt == (choice with { RemoteItemId = null }) && receipt.DestinationBinding is { } sourceBinding
                && receipt is { TrackId: null, ObservationId: { } sourceId, Service: "youtube" }
                && byId.TryGetValue(sourceBinding.EntryId, out var sourceEntry)
                && sourceEntry is { TrackId: null, SourceService: "youtube" }
                && sourceEntry.OwnerUserId == account.UserId && sourceEntry.TrackObservationId == sourceId
                && (!saved.TryGetValue(sourceEntry.Id, out var progress)
                    || !progress.ManualConfirmation && (progress.ExternalId is null || progress.ExternalId == videoId)))
                ownedYouTubeReferenceSlots!.Add(position);
            return link.Service == "youtube" ? choice with { RemoteItemId = item.RemoteItemId } : choice;
        }).ToList();

        PlaylistSyncItem? ReadLegacyYouTubeSource(PlaylistSyncItem item, string videoId)
        {
            // Legacy receipts had no slot or entry ID. Require one readable occurrence
            // and the exact still-owned source entry before recovering its observation.
            if (legacySourceSlots is null || catalogConflicts.Contains(videoId) || assignments.ContainsKey(videoId)
                || !PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId)
                || currentSlotIds![item.RemoteItemId].Count() != 1 || legacySourceSlots[videoId].Count() != 1)
                return null;

            if (previousVideos![videoId].Take(2).ToArray() is not [PlaylistSyncItem
                    { DestinationBinding: null, RemoteItemId: null, ObservationId: { } sourceId, Service: "youtube" } receipt]
                || pendingVideos is not null && (pendingVideos[videoId].Take(2).ToArray() is not [var pendingReceipt]
                    || pendingReceipt != receipt))
                return null;

            if (!observations.TryGetValue(sourceId, out var source)
                || source is not { TrackId: null, MatchStatus: TrackMatchingStatuses.Pending, AcceptedCandidateId: null,
                    InputKind: ObservationInputKind.Reference or ObservationInputKind.Public, SourceType: "youtube" }
                || source.OwnerUserId != account.UserId || source.ExternalId != videoId
                || sourceEntries![sourceId].Take(2).ToArray() is not [PlaylistEntry { TrackId: null, SourceService: "youtube" } entry]
                || entry.OwnerUserId != account.UserId
                || legacyProofs![videoId].Any(entryId => entryId != entry.Id)
                || saved.TryGetValue(entry.Id, out var progress)
                    && (progress.ManualConfirmation || progress.ExternalId is not null && progress.ExternalId != videoId))
                return null;

            var invalidated = ObservationInput.ReadMatchProvenance(source)?.Kind == ObservationMatchKind.Invalidated;
            if (!invalidated && (receipt.TrackId is not null || source.MatchProvenanceJson is not null)) return null;

            return receipt with { TrackId = null, RemoteItemId = item.RemoteItemId,
                DestinationBinding = PlaylistDestinationBinding.From(link, entry) };
        }

        PlaylistSyncItem? ReadYouTubeCopy(PlaylistSyncItem item)
        {
            if (item.ExternalId is not { } videoId || item.DestinationBinding is not null || currentSlotIds is null
                || !PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId)
                || currentSlotIds[item.RemoteItemId].Take(2).ToArray() is not [{ IsAvailable: true } slot]
                || slot.ExternalId != videoId) return null;
            var prior = previousSlotIds[item.RemoteItemId].Take(2).ToArray();
            if (prior.Length > 1 || prior is [var previous] && (previous.ExternalId != videoId || previous.DestinationBinding is not null))
                return null;

            if (catalogConflicts.Contains(videoId) || assignments.ContainsKey(videoId)
                || unreserved.TryGetValue(videoId, out var members) && members.Length > 0
                || opaqueRecordings[videoId].Take(2).ToArray() is not [var opaque]) return null;
            var recording = opaque.Value.Receipt;
            if (recording.TrackId is null || rebound.Contains(recording)
                || recording.ObservationId is { } sourceId && (!observations.TryGetValue(sourceId, out var source)
                    || source.MatchStatus == TrackMatchingStatuses.NotMusic))
                return null;

            var binding = recording.DestinationBinding!;
            if (byId.TryGetValue(binding.EntryId, out var entry))
            {
                if (entry.OwnerUserId != account.UserId || entry.TrackId != recording.TrackId
                    || entry.TrackObservationId != recording.ObservationId
                    || binding != PlaylistDestinationBinding.From(link, entry)) return null;
            }
            // After a local deletion, only the previously acknowledged copy
            // and its exact original can establish this read scope.
            else if (!IsAcknowledgedYouTubeCopy(item, recording)
                || recording.ObservationId is null && binding.ObservationTrackId is not null
                || !IsAcknowledgedYouTubeOriginal(opaque.Key, recording))
                return null;

            // The exact receipt reserves the opaque slot. This slot can use the
            // recording while remaining unbound to a local entry.
            var scope = new PlaylistReadScope(account.UserId, account.ConnectedServiceAccountId,
                link.ExternalAccountId, link.Service, link.ServicePlaylistId, binding.ObservationTrackId);
            if (item.TrackId is { } observedTrack && observedTrack != recording.TrackId
                || item.ObservationId is { } observedSource && observedSource != recording.ObservationId
                || !retainedRead && (item.TrackId != recording.TrackId || item.ObservationId != recording.ObservationId
                    || item.ReadScope != scope)) throw ChangedBinding();
            return item with { TrackId = recording.TrackId, ObservationId = recording.ObservationId, ReadScope = scope };
        }

        bool IsAcknowledgedYouTubeOriginal(string? slotId, PlaylistSyncItem recording)
            => PlaylistSyncCoordinator.IsStableYouTubeItemId(slotId)
                && previousSlotIds[slotId].Take(2).ToArray() is [var original] && original == recording;

        bool IsAcknowledgedYouTubeCopy(PlaylistSyncItem item, PlaylistSyncItem recording)
            => PlaylistSyncCoordinator.IsStableYouTubeItemId(item.RemoteItemId)
                && previousSlotIds[item.RemoteItemId].Take(2).ToArray() is [PlaylistSyncItem { Service: "youtube", DestinationBinding: null } copy]
                && copy.ExternalId == recording.ExternalId && copy.TrackId == recording.TrackId
                && copy.ObservationId == recording.ObservationId;

        PlaylistSyncItem NextChoice(string id)
        {
            var candidates = unreserved[id].Length > 0 ? unreserved[id] : grouped[id];
            var index = occurrences.GetValueOrDefault(id);
            occurrences[id] = index + 1;
            return candidates[index % candidates.Length];
        }
    }

    private static Dictionary<string, (PlaylistSyncItem Receipt, bool Available)> BindExactYouTubeSlots(
        IReadOnlyList<PlaylistRemoteTrack> slots, IReadOnlyList<PlaylistSyncItem> previous,
        List<PlaylistSyncItem> validatedChoices, HashSet<PlaylistSyncItem> rebound)
    {
        var choices = validatedChoices.ToLookup(item => (item.ExternalId, item.DestinationBinding!.EntryId));
        var previousBindings = previous.ToLookup(item => item.DestinationBinding?.EntryId);
        var exact = new Dictionary<string, (PlaylistSyncItem Receipt, bool Available)>(StringComparer.Ordinal);
        foreach (var (slot, receipt) in ExactYouTubeSlots(slots, previous))
        {
            if (receipt.DestinationBinding is not { } binding || previousBindings[binding.EntryId].Count() != 1)
                continue;
            // The slot ID identifies a validated choice. The verified reread may
            // supply desired members whose receipts lack the provider's item ID.
            var matching = choices[(receipt.ExternalId, binding.EntryId)];
            var choice = matching.FirstOrDefault(item => item.DestinationBinding == binding
                && item.TrackId == receipt.TrackId && item.ObservationId == receipt.ObservationId)
                ?? matching.FirstOrDefault(item => rebound.Contains(item) && item.RemoteItemId == receipt.RemoteItemId
                    && YouTubeMembershipKey(item) is { } key && YouTubeMembershipKey(receipt) == key);
            if (choice is not null) exact.Add(slot.RemoteItemId!, (choice, slot.IsAvailable));
        }
        return exact;
    }

    internal static IEnumerable<(PlaylistRemoteTrack Slot, PlaylistSyncItem Receipt)> ExactYouTubeSlots(
        IReadOnlyList<PlaylistRemoteTrack> slots, IReadOnlyList<PlaylistSyncItem> previous)
    {
        var current = slots.ToLookup(slot => slot.RemoteItemId, StringComparer.Ordinal);
        var receipts = previous.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        foreach (var slot in slots)
        {
            var id = slot.RemoteItemId;
            if (PlaylistSyncCoordinator.IsStableYouTubeItemId(id) && current[id].Count() == 1
                && receipts[id].Take(2).ToArray() is [PlaylistSyncItem { Service: "youtube", ExternalId: { } videoId } receipt]
                && !PlaylistSyncCoordinator.IsOpaqueUnavailableId(videoId)
                && (slot.ExternalId == videoId || !slot.IsAvailable && PlaylistSyncCoordinator.IsOpaqueUnavailableId(slot.ExternalId)))
                yield return (slot, receipt);
        }
    }

    private static Dictionary<string, PlaylistSyncItem> FindSpotifyAliases(ServicePlaylistMapping link,
        PlaylistRemoteSnapshot snapshot, List<PlaylistSyncItem> incoming, ILookup<string, PlaylistSyncItem> receipts,
        Dictionary<Guid, PlaylistEntry> entries, Dictionary<Guid, TrackObservation> observations,
        Dictionary<string, ProviderCatalogItem> catalog, DateTimeOffset now)
    {
        // The exact destination ID must survive on this link. Keep repeated IDs
        // on ordinal matching because Spotify cannot tell their copies apart.
        var slots = snapshot.Tracks.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var readable = incoming.Where(item => item.ExternalId is not null).ToLookup(item => item.ExternalId!, StringComparer.Ordinal);
        var surviving = incoming.Select(item => item.ReadScope?.DeferredSpotify?.Receipt ?? item)
            .Where(item => item is { TrackId: not null, ExternalId: not null }
                && slots[item.ExternalId].Any(slot => slot.IsAvailable)
                && receipts[item.ExternalId].Any(receipt => receipt.TrackId == item.TrackId))
            .GroupBy(item => item.TrackId!.Value)
            .Where(group => group.Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(group => group.Key).ToHashSet();
        var aliases = new Dictionary<string, PlaylistSyncItem>(StringComparer.Ordinal);
        foreach (var group in FindUnambiguousSpotifyReceiptGroups(receipts, id => slots[id].Count()))
        {
            if (group.Take(2).ToArray() is not [var receipt] || !surviving.Contains(receipt.TrackId!.Value)
                || readable[group.Key].Take(2).ToArray() is not [var item]
                || slots[group.Key].Single() is not { IsAvailable: true } slot
                || slot.TrackId != item.TrackId || slot.ObservationId != item.ObservationId || slot.ReadScope != item.ReadScope
                || item.ReadScope?.DeferredSpotify is not null
                || item.Service != link.Service || item.TrackId != receipt.TrackId || item.ObservationId != receipt.ObservationId
                || item.DestinationBinding is not null && item.DestinationBinding != receipt.DestinationBinding
                || receipt.Service != link.Service
                || !entries.TryGetValue(receipt.DestinationBinding!.EntryId, out var entry)
                || !MatchesSpotifyEntry(link, receipt, entry)
                || !observations.TryGetValue(receipt.ObservationId!.Value, out var source)
                || source.OwnerUserId != link.UserId
                || source.TrackId != receipt.TrackId || source.MatchStatus != TrackMatchingStatuses.Matched) continue;

            var currentCatalog = catalog.GetValueOrDefault(group.Key);
            if (currentCatalog is { VisibilityState: CatalogVisibility.Withdrawn } or { AssociationState: RecordingAssociationState.Conflicted }
                || ProviderCatalogPolicy.IsVerified(currentCatalog, now) && currentCatalog!.TrackId != receipt.TrackId) continue;

            if (source.SourceType == link.Service)
            {
                if (source.ExternalId != group.Key
                    || ObservationInput.Read(source, link.UserId, now) is null
                    || source.InputKind == ObservationInputKind.Public && (RejectSpotifyReceipt(receipt, source, currentCatalog, now)
                        || ProviderRecordingAssociations.ConflictsWithCatalogRevision(source, currentCatalog!))) continue;
            }
            else
            {
                // A writer receipt can retain the entry's source from another provider.
                // Only a scoped read of that same receipt can reserve the entry.
                var binding = receipt.DestinationBinding;
                if (entry.TrackObservationId != source.Id || item.ReadScope != new PlaylistReadScope(binding.UserId,
                    binding.ConnectedServiceAccountId, binding.ExternalAccountId, binding.Service,
                    binding.ServicePlaylistId, binding.ObservationTrackId)) continue;
                if (ObservationInput.Read(source, link.UserId, now) is null && !HasExpiredVerifiedSource(source, now))
                    continue;
            }

            // This is the existing membership receipt for an observed ID. It
            // must not refresh outbound matching permission for the local source.
            aliases.Add(group.Key, receipt with { IsSpotifyAlias = true });
        }
        return aliases;
    }

    private static bool HasExpiredVerifiedSource(TrackObservation source, DateTimeOffset now)
        => source is { InputKind: ObservationInputKind.Public, ProviderCatalogItem: { } catalog }
            && catalog.TrackId == source.TrackId
            && catalog.VerifiedAt is { } verifiedAt && catalog.RevalidateAfter is { } expires && expires <= now
            && ProviderCatalogPolicy.IsVerified(catalog, verifiedAt)
            && ObservationInput.Read(source, source.OwnerUserId, verifiedAt) is not null
            && !ProviderRecordingAssociations.ConflictsWithCatalogRevision(source, catalog);

    private static bool RejectSpotifyReceipt(PlaylistSyncItem receipt, TrackObservation observation,
        ProviderCatalogItem? catalog, DateTimeOffset now)
    {
        if (catalog is null || catalog.Id != observation.ProviderCatalogItemId
            || catalog.VisibilityState == CatalogVisibility.Withdrawn) return true;
        // An observation can have public input without a recording association.
        // Keep its ordinary read binding when that input expires.
        if (catalog is { AssociationState: RecordingAssociationState.Unknown, TrackId: null, AssociationFactsRevision: null }) return false;
        return catalog.TrackId != receipt.TrackId || !ProviderCatalogPolicy.IsVerified(catalog, now);
    }

    internal static IEnumerable<IGrouping<string, PlaylistSyncItem>> FindUnambiguousSpotifyReceiptGroups(
        ILookup<string, PlaylistSyncItem> receipts, Func<string, int> occurrenceCount)
    {
        var reusedEntries = receipts.SelectMany(group => group).Select(item => item.DestinationBinding?.EntryId)
            .OfType<Guid>().GroupBy(id => id).Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        return receipts.Where(group => group.Count() == occurrenceCount(group.Key)
            && group.All(item => item is { TrackId: not null, ObservationId: not null, DestinationBinding: { } binding }
                && !reusedEntries.Contains(binding.EntryId))
            && group.Select(item => (item.TrackId, item.ObservationId)).Distinct().Take(2).Count() == 1);
    }

    internal static DeferredSpotifyOccurrence? TryDeferSpotify(ServicePlaylistMapping link, PlaylistSyncItem receipt,
        PlaylistEntry entry, TrackObservation observation, ProviderCatalogItem catalog, DateTimeOffset now)
    {
        if (!CanRefreshExpiredSpotifyReceipt(link, receipt, entry, observation, catalog, now)) return null;
        return new(receipt, entry.TrackObservationId, catalog.Id, catalog.Revision, catalog.AssociationRevision,
            catalog.VerifiedAt!.Value, catalog.RevalidateAfter!.Value);
    }

    internal static bool CanRefreshExpiredSpotifyReceipt(ServicePlaylistMapping link, PlaylistSyncItem receipt,
        PlaylistEntry? entry, TrackObservation observation, ProviderCatalogItem catalog, DateTimeOffset now)
    {
        if (receipt is not { Service: "spotify", ExternalId: { Length: > 0 } id,
                TrackId: { } trackId, DestinationBinding: { } binding }
            || binding.EntryId == Guid.Empty
            || binding != new PlaylistDestinationBinding(link.UserId, link.PlaylistId, link.Id,
                link.ConnectedServiceAccountId, link.ExternalAccountId, link.Service, link.ServicePlaylistId,
                binding.EntryId, trackId)
            || entry is not null && (entry.PlaylistId != link.PlaylistId || !MatchesSpotifyEntry(link, receipt, entry))
            || receipt.ObservationId != observation.Id
            || observation.OwnerUserId != link.UserId || observation.SourceType != "spotify"
            || observation.ExternalId != id || observation.TrackId != trackId
            || observation.InputKind != ObservationInputKind.Public || observation.MatchStatus != TrackMatchingStatuses.Matched
            || catalog.SourceType != "spotify" || catalog.ExternalId != id
            || observation.ProviderCatalogItemId != catalog.Id || catalog.TrackId != trackId
            || catalog.VerifiedAt is not { } verifiedAt || catalog.RevalidateAfter is not { } expires || expires > now
            || !ProviderCatalogPolicy.IsVerified(catalog, verifiedAt)
            || ProviderCatalogPolicy.ReadFacts(catalog, verifiedAt) is null) return false;
        return !ProviderRecordingAssociations.ConflictsWithCatalogRevision(observation, catalog);
    }

    private static bool MatchesSpotifyEntry(ServicePlaylistMapping link, PlaylistSyncItem receipt, PlaylistEntry entry)
        => receipt.DestinationBinding == (PlaylistDestinationBinding.From(link, entry) with { ObservationTrackId = receipt.TrackId })
            && entry.OwnerUserId == link.UserId && entry.TrackId == receipt.TrackId && entry.Track is not null
            && (entry.TrackObservationId is null || entry.TrackObservation is { } local && local.OwnerUserId == link.UserId
                && local.TrackId == receipt.TrackId && local.MatchStatus != TrackMatchingStatuses.NotMusic);

    private static PlaylistReadScope ScopeForDeferred(DeferredSpotifyOccurrence deferred)
    {
        var binding = deferred.Receipt.DestinationBinding!;
        return new(binding.UserId, binding.ConnectedServiceAccountId, binding.ExternalAccountId, binding.Service,
            binding.ServicePlaylistId, binding.ObservationTrackId) { DeferredSpotify = deferred };
    }

    internal static IReadOnlyList<PlaylistSyncItem>? RebaseYouTubeMembership(IReadOnlyList<PlaylistSyncItem>? previous,
        IReadOnlyList<PlaylistSyncItem> incoming)
    {
        if (previous is null) return null;
        var current = incoming.ToLookup(YouTubeMembershipKey);
        var previousVideos = previous.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var currentVideos = incoming.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        return previous.Select(item =>
        {
            if (YouTubeMembershipKey(item) is { } key
                && current[key].Select(candidate => candidate with { RemoteItemId = null }).Distinct().Take(2).ToArray() is [var match]
                && (item.TrackId is null) != (match.TrackId is null))
                return match with { RemoteItemId = item.RemoteItemId };

            // Use the current identity for a legacy occurrence restored to its
            // observation-only entry so the merge keeps its existing membership.
            if (item is { DestinationBinding: null, RemoteItemId: null, TrackId: not null,
                    ObservationId: not null, ExternalId: { } videoId, Service: "youtube" }
                && previousVideos[videoId].Count() == 1
                && currentVideos[videoId].Take(2).ToArray() is [var candidate]
                && candidate.TrackId is null && candidate.ObservationId == item.ObservationId
                && PlaylistSyncCoordinator.IsStableYouTubeItemId(candidate.RemoteItemId)
                && YouTubeMembershipKey(candidate) is not null)
                return candidate with { RemoteItemId = null };

            return item;
        }).ToList();
    }

    private static (string ExternalId, Guid ObservationId, PlaylistDestinationBinding Scope)? YouTubeMembershipKey(PlaylistSyncItem item)
        => item is { Service: "youtube", ExternalId: { } externalId, ObservationId: { } observationId,
                DestinationBinding: { Service: "youtube" } binding } && binding.ObservationTrackId == item.TrackId
            ? (externalId, observationId, binding with { ObservationTrackId = null }) : null;

    private static (PlaylistSyncItem Receipt, PlaylistEntry Entry)? FindLegacyMember(ServicePlaylistMapping link,
        IEnumerable<PlaylistSyncItem> receipts, IReadOnlyList<PlaylistEntry> entries,
        IReadOnlyDictionary<Guid, TrackObservation> observations, bool available)
    {
        var identities = receipts.DistinctBy(item => (item.TrackId, item.ObservationId)).Take(2).ToArray();
        if (identities is not [var receipt] || receipt.ObservationId is not { } id
            || !observations.TryGetValue(id, out var source) || source.OwnerUserId != link.UserId
            || source.SourceType != link.Service || source.ExternalId != receipt.ExternalId
            || (source.TrackId != receipt.TrackId && !(available && receipt.TrackId is null))
            || (available && source.MatchStatus != (source.TrackId is null
                ? TrackMatchingStatuses.Pending : TrackMatchingStatuses.Matched))) return null;

        // An observation-only receipt may predate matching and deduplication.
        // Require the resulting recording to still be in this same playlist.
        receipt = receipt with { TrackId = source.TrackId };
        var matching = entries.Where(entry => entry.OwnerUserId == link.UserId && entry.TrackId == receipt.TrackId
            && (entry.TrackId is null || entry.Track is not null)
            && (entry.TrackObservationId is null || entry.TrackObservation is { } observation
                && observation.OwnerUserId == link.UserId && observation.TrackId == receipt.TrackId)).ToArray();
        var exact = matching.FirstOrDefault(entry => entry.TrackObservationId == id);
        if (exact is not null) return (receipt, exact);
        // A canonical entry can keep a different source observation for this recording.
        return receipt.TrackId is not null && matching is [var entry] ? (receipt, entry) : null;
    }

    private static List<PlaylistSyncItem> ReadMembership(ServicePlaylistMapping link)
        => (PlaylistSyncBaseline.Parse(link.BaselineJson)?.Items ?? [])
            .Concat(PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.Items ?? []).ToList();

    private static HashSet<string> ProtectedIds(ServicePlaylistMapping link)
    {
        var saved = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
        var proofs = saved.Values.Where(item => item.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
            && item.ExternalId is not null).Select(item => item.ExternalId!).ToHashSet(StringComparer.Ordinal);
        return ReadMembership(link)
            .Where(item => item.ExternalId is not null && (item.DestinationBinding is not null || proofs.Contains(item.ExternalId)))
            .Select(item => item.ExternalId!).Concat(proofs).ToHashSet(StringComparer.Ordinal);
    }

    private static PlatformApiException ChangedBinding()
        => new("remote_changed", "The playlist binding changed during its read. Cantaro will refresh before syncing.", 409);

}
