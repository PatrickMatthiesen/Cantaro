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
        IReadOnlyList<PlaylistRemoteTrack> incoming, CancellationToken ct)
    {
        // Inactive links retain export provenance. Losing authority to write
        // must not turn our previous exports into independent catalog evidence.
        var links = await db.ServicePlaylistMappings.AsNoTracking().Include(item => item.ConnectedServiceAccount)
            .Where(item => item.UserId == account.UserId && item.Playlist!.UserId == account.UserId
                && item.Service == service && item.ServicePlaylistId == playlistId).ToListAsync(ct);
        var original = incoming.Select(item => PlaylistSyncItem.From(item, service)).ToList();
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
            var candidate = await BindAsync(db, link, account, original, ct, rawRead: incoming);
            for (var index = 0; index < candidate.Count; index++)
            {
                var item = candidate[index];
                if (item.DestinationBinding is null) continue;
                if (bound[index] is { } previous)
                {
                    if (previous.TrackId != item.TrackId)
                    {
                        if (incoming[index].IsAvailable) throw ChangedBinding();
                        conflictedSlots.Add(index);
                        continue;
                    }
                    // Source observations for the same recording can differ.
                    // Choose consistently without depending on mapping GUIDs.
                    if (Nullable.Compare(previous.ObservationId, item.ObservationId) <= 0) continue;
                }
                bound[index] = item;
            }
        }
        return incoming.Select((item, index) =>
        {
            if (!conflictedSlots.Contains(index) && bound[index] is { } source)
                return item with { TrackId = source.TrackId, ObservationId = source.ObservationId,
                    DestinationBinding = null, ReadScope = new(account.UserId, account.ConnectedServiceAccountId,
                        source.DestinationBinding!.ExternalAccountId, service, playlistId,
                        source.DestinationBinding.ObservationTrackId) };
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
        IReadOnlyList<PlaylistRemoteTrack>? rawRead = null)
    {
        var retainedRead = rawRead is not null;
        if (!(retainedRead ? PlaylistDestinationIdentityEvidence.IsReadAccount(link, account, link.Service)
            : PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, link.Service))) return incoming;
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
            foreach (var item in incoming.Where(item => item.ReadScope is not null))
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
        var scopedReads = incoming.Where(item => item.ReadScope is not null).ToArray();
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
                    ? source is { InputKind: ObservationInputKind.Reference, MatchStatus: TrackMatchingStatuses.Pending }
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
        foreach (var entry in entries.Where(entry => link.State == "active" && acknowledged is null && entry.TrackId is not null
            && saved.TryGetValue(entry.Id, out var proof) && PlaylistMatchingProgress.CanReuse(proof, entry, link)
            && proof.ExternalId is not null && authorized.GetValueOrDefault(entry.Id) == proof.ExternalId))
        {
            var id = saved[entry.Id].ExternalId!;
            if (saved[entry.Id].ManualConfirmation) confirmedEntries?.Add(entry.Id);
            if (existingChoiceEntries.Add((entry.Id, id)))
                choices.Add(PlaylistSyncItem.From(entry) with { ExternalId = id, Service = link.Service,
                    DestinationBinding = PlaylistDestinationBinding.From(link, entry) });
        }

        var observationIds = choices.Concat(membership).Concat(scopedReads).Concat(legacy?.SelectMany(group => group) ?? [])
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
        foreach (var keys in choices.Select(item => item.ExternalId!).Concat(protectedIds)
            .Concat(scopedReads.Select(item => item.ExternalId).OfType<string>())
            .Concat(legacy?.Select(group => group.Key) ?? []).Distinct(StringComparer.Ordinal).Chunk(256))
        {
            var sources = await db.ProviderCatalogItems.AsNoTracking()
                .Where(item => item.SourceType == link.Service && keys.Contains(item.ExternalId))
                .ToListAsync(ct);
            foreach (var source in sources)
            {
                if (source.AssociationState == RecordingAssociationState.Conflicted) catalogConflicts.Add(source.ExternalId);
                if (!ProviderCatalogPolicy.IsVerified(source, DateTimeOffset.UtcNow)) continue;
                if (!assignments.TryGetValue(source.ExternalId, out var ids)) assignments[source.ExternalId] = ids = [];
                ids.Add(source.TrackId!.Value);
            }
        }
        foreach (var item in scopedReads)
            if (item.ExternalId is { } id && assignments.TryGetValue(id, out var assigned)
                && assigned.Any(trackId => trackId != item.TrackId)) throw ChangedBinding();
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
        var grouped = choices.DistinctBy(item => (item.ExternalId, item.DestinationBinding!.EntryId))
            .GroupBy(item => item.ExternalId!).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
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
            if (item.ExternalId is not { } id || !grouped.TryGetValue(id, out var candidates))
            {
                if (item.DestinationBinding is not null) throw ChangedBinding();
                if (item.ExternalId is not { } unbound) return item;
                if (legacy is not null && (!available || legacyExports.Contains(unbound)))
                {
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
                    var member = FindLegacyMember(link, legacy[unbound], entries, observations, available);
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
            var index = occurrences.GetValueOrDefault(id);
            occurrences[id] = index + 1;
            // Consume each acknowledged choice in order, then consistently bind
            // additional repeats before duplicate normalization. Never drop slots.
            var choice = candidates[index % candidates.Length];
            if (item.TrackId is not null && item.TrackId != choice.TrackId)
            {
                if (item.DestinationBinding is not null) throw ChangedBinding();
                if (available && protectedIds.Contains(id) && !assignments.ContainsKey(id)) throw ChangedBinding();
                return item;
            }
            if (!available && rebound.Contains(choice)) return item;
            // A real source observation or established recording mapping remains
            // independent import evidence. Keep those reads on normal ingestion.
            if (retainedRead && available && !rebound.Contains(choice) && (assignments.ContainsKey(id)
                || choice.ObservationId is { } observationId && observations.TryGetValue(observationId, out var source)
                    && source.OwnerUserId == account.UserId && !string.IsNullOrWhiteSpace(source.Title)
                    && source.SourceType == link.Service && source.ExternalId == id && source.TrackId == choice.TrackId))
                return item;
            if (byId.ContainsKey(choice.DestinationBinding!.EntryId))
                confirmedEntries?.Add(choice.DestinationBinding.EntryId);
            return choice;
        }).ToList();
    }

    internal static IReadOnlyList<PlaylistSyncItem>? RebaseYouTubeMembership(IReadOnlyList<PlaylistSyncItem>? previous,
        IReadOnlyList<PlaylistSyncItem> incoming)
    {
        if (previous is null) return null;
        var current = incoming.ToLookup(YouTubeMembershipKey);
        return previous.Select(item => YouTubeMembershipKey(item) is { } key
            && current[key].Distinct().Take(2).ToArray() is [var match]
            && (item.TrackId is null) != (match.TrackId is null)
            ? match : item).ToList();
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
