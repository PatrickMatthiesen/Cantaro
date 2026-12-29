using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal static class PlaylistMembershipStore
{
    // The test provider has no transactions or row locks. Serialize store
    // operations and stage each complete change in one SaveChanges call.
    private static readonly SemaphoreSlim InMemoryGate = new(1, 1);

    internal static Task<Guid> PublishAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlaylistReadAccount account, PlaylistRemoteSnapshot snapshot, DateTimeOffset now, CancellationToken ct)
    {
        var tracks = ValidateCapture(link, account, snapshot);
        return RunAsync(db, link, account, async store =>
        {
            var current = await store.PlaylistSourceSnapshots.AsTracking()
                .SingleOrDefaultAsync(item => item.MappingId == link.Id, ct);
            if (current?.CompletedAt > now) throw Changed("stale_capture");
            var sameScope = current is not null && MatchesScope(current, link, account);

            var next = new PlaylistSourceSnapshot
            {
                MappingId = link.Id, Generation = Guid.NewGuid(), PlaylistId = link.PlaylistId, UserId = link.UserId,
                ConnectedServiceAccountId = link.ConnectedServiceAccountId, ExternalAccountId = link.ExternalAccountId,
                Service = link.Service, ServicePlaylistId = link.ServicePlaylistId, TokenVersion = account.TokenVersion,
                CompletedAt = now.ToUniversalTime(), ProviderRevision = snapshot.Revision, OccurrenceCount = tracks.Length
            };
            if (current is null) store.PlaylistSourceSnapshots.Add(next);
            else store.Entry(current).CurrentValues.SetValues(next);

            var occurrences = Occurrences(store, link.Id);
            // PostgreSQL can reactivate parked positions in the upsert. EF needs
            // their tracked entities to reuse the existing primary keys.
            var existing = await (store.Database.IsNpgsql() ? RawSlots(occurrences)
                : occurrences.IgnoreQueryFilters().AsTracking()).ToListAsync(ct);
            await PublishOccurrencesAsync(store, link, tracks, existing, sameScope, ct);
            return next.Generation;
        }, ct);
    }

    internal static Task ClassifyAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlaylistReadAccount account, Guid generation, PlaylistRemoteSnapshot materialized, CancellationToken ct)
    {
        var tracks = ValidateCapture(link, account, materialized);
        return RunAsync(db, link, account, async store =>
        {
            var current = await store.PlaylistSourceSnapshots.AsTracking()
                .SingleOrDefaultAsync(item => item.MappingId == link.Id, ct);
            if (current is null || current.Generation != generation || !MatchesScope(current, link, account)
                || current.OccurrenceCount != tracks.Length || current.ProviderRevision != materialized.Revision)
                throw Changed("generation_changed");

            var decisions = tracks.Select(track => ReadDecision(link, track)).ToArray();
            // Match the exact owned observation only when it identifies a
            // single entry. This annotation belongs solely to the snapshot.
            // It is never a receipt or permission to write a destination.
            var entries = await LoadCandidateEntriesAsync(store, link, tracks, decisions, ct);
            var byId = entries.ToDictionary(item => item.Id);
            var uniqueSources = entries.Where(item => item.TrackObservationId.HasValue)
                .GroupBy(item => (item.TrackId, item.TrackObservationId)).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Id);
            var ids = new Guid?[tracks.Length];
            for (var index = 0; index < tracks.Length; index++)
            {
                var track = tracks[index];
                if (decisions[index].Receipt is { DestinationBinding: { } binding } receipt)
                {
                    if (byId.TryGetValue(binding.EntryId, out var entry)
                        && entry.TrackId == receipt.TrackId && entry.TrackObservationId == receipt.ObservationId)
                        ids[index] = entry.Id;
                }
                else if (track is { IsAvailable: true, ObservationId: not null, DestinationBinding: null }
                    && track.ReadScope?.DeferredSpotify is null
                    && uniqueSources.TryGetValue((track.TrackId, track.ObservationId), out var entryId))
                    ids[index] = entryId;
            }
            // A recording imported from another service has a different
            // observation. It can still be compared by its unique recording
            // identity. Never let this displace an exact occurrence above.
            var assigned = ids.OfType<Guid>().ToHashSet();
            var uniqueRecordings = entries.Where(entry => entry.TrackId.HasValue)
                .GroupBy(entry => entry.TrackId!.Value).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Id);
            for (var index = 0; index < tracks.Length; index++)
                if (ids[index] is null && tracks[index] is { IsAvailable: true, TrackId: { } recording,
                        DestinationBinding: null, ReadScope: null }
                    && uniqueRecordings.TryGetValue(recording, out var entryId) && !assigned.Contains(entryId))
                    ids[index] = entryId;
            var ambiguous = ids.OfType<Guid>().GroupBy(id => id).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet();
            var classified = new ClassifiedOccurrence[tracks.Length];
            for (var index = 0; index < tracks.Length; index++)
            {
                var decision = decisions[index];
                var entryId = ids[index] is { } id && !ambiguous.Contains(id) ? id : (Guid?)null;
                if (decision.IssueCode is not null && entryId is null) throw Changed("held_entry_changed");
                var track = tracks[index];
                classified[index] = new(track.Position, track.ExternalId, StableItemId(link.Service, track.RemoteItemId),
                    track.IsAvailable, entryId, decision.IssueCode, decision.CandidateTrackId);
            }
            if (store.Database.IsNpgsql())
            {
                if (!await PlaylistPostgresOccurrences.ClassifyAsync(store, link.Id, classified, ct))
                    throw Changed("sequence_changed");
            }
            else
            {
                var existing = await Occurrences(store, link.Id).AsTracking().ToListAsync(ct);
                if (!SequenceMatches(existing, tracks, link.Service)) throw Changed("sequence_changed");
                foreach (var slot in existing)
                {
                    var decision = classified[slot.Position];
                    slot.EntryId = decision.EntryId;
                    slot.IssueCode = decision.IssueCode;
                    slot.CandidateTrackId = decision.CandidateTrackId;
                }
            }

            current.IsClassified = true;
            await PlaylistHeldSongs.PruneDecisionsAsync(store, current, classified, ct);
            return true;
        }, ct);
    }

    private static async Task<T> RunAsync<T>(ApplicationDbContext caller, ServicePlaylistMapping link,
        PlaylistReadAccount account, Func<ApplicationDbContext, Task<T>> change, CancellationToken ct)
    {
        if (caller.Database.IsRelational())
        {
            try
            {
                return await PlaylistReadIngestion.RunAsync(caller, account, async store =>
                {
                    await ValidateMappingAsync(store, link, ct);
                    return await change(store);
                }, ct);
            }
            catch (DbUpdateConcurrencyException exception) when (exception.Entries.Any(entry => entry.Entity is PlaylistSourceSnapshot))
            {
                throw Changed("generation_changed");
            }
        }

        await InMemoryGate.WaitAsync(ct);
        try
        {
            await using var store = PlaylistReadIngestion.CreateContext(caller);
            await account.ValidateAsync(store, ct);
            await ValidateMappingAsync(store, link, ct);
            var result = await change(store);
            await account.ValidateAsync(store, ct);
            await ValidateMappingAsync(store, link, ct);
            await store.SaveChangesAsync(ct);
            return result;
        }
        finally
        {
            InMemoryGate.Release();
        }
    }

    private static async Task ValidateMappingAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        CancellationToken ct)
    {
        // Account replacement can retire membership outside the playlist lease.
        // Serialize on the mapping before touching its generation or locking the account.
        if (db.Database.IsNpgsql())
        {
            var locked = await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value"
                FROM "ServicePlaylistMappings" AS mapping
                INNER JOIN "Playlists" AS playlist ON playlist."Id" = mapping."PlaylistId"
                    AND playlist."UserId" = mapping."UserId"
                WHERE mapping."Id" = {link.Id} AND mapping."State" = 'active'
                    AND mapping."UserId" = {link.UserId} AND mapping."PlaylistId" = {link.PlaylistId}
                    AND mapping."ConnectedServiceAccountId" = {link.ConnectedServiceAccountId}
                    AND mapping."ExternalAccountId" = {link.ExternalAccountId} AND mapping."Service" = {link.Service}
                    AND mapping."ServicePlaylistId" = {link.ServicePlaylistId}
                FOR NO KEY UPDATE OF mapping
                """).ToListAsync(ct);
            if (locked.Count != 1) throw Changed("mapping_changed");
            return;
        }

        var current = db.ServicePlaylistMappings.Where(item => item.Id == link.Id && item.State == "active"
            && item.UserId == link.UserId && item.PlaylistId == link.PlaylistId
            && item.ConnectedServiceAccountId == link.ConnectedServiceAccountId
            && item.ExternalAccountId == link.ExternalAccountId && item.Service == link.Service
            && item.ServicePlaylistId == link.ServicePlaylistId && item.Playlist!.UserId == link.UserId);
        if (!await current.AsNoTracking().AnyAsync(ct)) throw Changed("mapping_changed");
    }

    private static PlaylistRemoteTrack[] ValidateCapture(ServicePlaylistMapping link, PlaylistReadAccount account,
        PlaylistRemoteSnapshot snapshot)
    {
        if (link.State != "active" || link.UserId != account.Context.UserId || link.Service != account.Service
            || link.ConnectedServiceAccountId != account.Context.ConnectedServiceAccountId
            || link.ExternalAccountId != account.ExternalAccountId || link.ServicePlaylistId != snapshot.Id
            || string.IsNullOrWhiteSpace(link.ExternalAccountId) || string.IsNullOrWhiteSpace(link.ServicePlaylistId)
            || account.Context.ExpectedExternalAccountId is { } expected && expected != account.ExternalAccountId)
            throw Changed("scope_changed");

        var tracks = snapshot.Tracks.ToArray();
        var stableIds = new HashSet<string>(StringComparer.Ordinal);
        if (!snapshot.IsComplete || tracks.Count(track => !track.IsAvailable) != snapshot.UnavailableItemCount
            || tracks.Where((track, position) => track.Position != position
                || track.IsAvailable && PlaylistSyncCoordinator.IsOpaqueUnavailableId(track.ExternalId)
                || StableItemId(link.Service, track.RemoteItemId) is { } id && !stableIds.Add(id)).Any())
            throw new PlatformApiException("incomplete_playlist",
                "The platform returned an incomplete playlist. Its missing items were not treated as removals.", 503);
        return tracks;
    }

    private static bool MatchesScope(PlaylistSourceSnapshot current, ServicePlaylistMapping link, PlaylistReadAccount account)
        => current.PlaylistId == link.PlaylistId && current.UserId == link.UserId && current.Service == link.Service
            && current.ConnectedServiceAccountId == link.ConnectedServiceAccountId
            && current.ExternalAccountId == link.ExternalAccountId && current.ServicePlaylistId == link.ServicePlaylistId
            && current.TokenVersion == account.TokenVersion;

    private static IQueryable<PlaylistSourceOccurrence> Occurrences(ApplicationDbContext db, Guid mappingId)
        => db.PlaylistSourceOccurrences.Where(item => item.MappingId == mappingId).OrderBy(item => item.Position);

    // Raw publication needs no columns from accepted membership.
    private static IQueryable<PlaylistSourceOccurrence> RawSlots(IQueryable<PlaylistSourceOccurrence> occurrences)
        => occurrences.AsNoTracking().Select(slot => new PlaylistSourceOccurrence
        {
            MappingId = slot.MappingId, Position = slot.Position, ExternalId = slot.ExternalId,
            RemoteItemId = slot.RemoteItemId, IsAvailable = slot.IsAvailable, EntryId = slot.EntryId,
            IssueCode = slot.IssueCode, CandidateTrackId = slot.CandidateTrackId
        });

    private static bool SequenceMatches(IReadOnlyCollection<PlaylistSourceOccurrence> existing,
        IReadOnlyCollection<PlaylistRemoteTrack> tracks, string service)
        => existing.Count == tracks.Count && existing.Zip(tracks).All(pair =>
            pair.First.Position == pair.Second.Position && pair.First.ExternalId == pair.Second.ExternalId
            && pair.First.IsAvailable == pair.Second.IsAvailable
            && pair.First.RemoteItemId == StableItemId(service, pair.Second.RemoteItemId));

    private static async Task PublishOccurrencesAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        IReadOnlyList<PlaylistRemoteTrack> tracks, List<PlaylistSourceOccurrence> existing, bool sameScope,
        CancellationToken ct)
    {
        var observed = existing.Where(slot => !slot.ReceiptOnly).ToArray();
        var sameSequence = sameScope && SequenceMatches(observed, tracks, link.Service);
        if (sameSequence && observed.All(slot => slot.IssueCode is null && slot.CandidateTrackId is null))
            return;

        var byPosition = existing.ToDictionary(item => item.Position);
        var retired = observed.Where(item => item.Position < 0 || item.Position >= tracks.Count).ToArray();
        var postgres = db.Database.IsNpgsql();
        if (retired.Length > 0)
        {
            if (postgres)
                await PlaylistSourceRetirement.ClearRawAsync(db.PlaylistSourceOccurrences.Where(slot => slot.MappingId == link.Id
                    && (slot.Position < 0 || slot.Position >= tracks.Count)), ct);
            else PlaylistSourceRetirement.ClearRaw(db, retired);
        }

        var identities = tracks.Select(track => new SlotIdentity(track.ExternalId,
            StableItemId(link.Service, track.RemoteItemId), track.IsAvailable)).ToArray();
        var reusable = sameScope && !sameSequence && observed.Any(slot => PlainEntryId(slot).HasValue)
            ? observed.Where(slot => slot.Position >= 0).GroupBy(IdentityOf).Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => PlainEntryId(group.Single()))
            : null;
        var repeated = reusable is null ? null : identities.GroupBy(identity => identity)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet();
        var changes = new List<ClassifiedOccurrence>();
        for (var position = 0; position < identities.Length; position++)
        {
            var identity = identities[position];
            byPosition.TryGetValue(position, out var old);
            // Plain assignments are reusable hints while the new generation
            // is unclassified. Held details are visible without order
            // classification, so retire them until they are verified again.
            Guid? entryId = null;
            if (sameSequence && old is not null) entryId = PlainEntryId(old);
            else if (reusable is not null && !repeated!.Contains(identity))
                entryId = reusable.GetValueOrDefault(identity);
            if (old is { ReceiptOnly: false } && IdentityOf(old) == identity && old.EntryId == entryId
                && old.IssueCode is null && old.CandidateTrackId is null) continue;

            if (postgres)
            {
                changes.Add(new(position, identity.ExternalId, identity.RemoteItemId, identity.IsAvailable,
                    entryId, null, null));
                continue;
            }

            var slot = old ?? new PlaylistSourceOccurrence { MappingId = link.Id, Position = position };
            if (old is null) db.PlaylistSourceOccurrences.Add(slot);
            slot.ReceiptOnly = false;
            slot.ExternalId = identity.ExternalId;
            slot.RemoteItemId = identity.RemoteItemId;
            slot.IsAvailable = identity.IsAvailable;
            slot.EntryId = entryId;
            slot.IssueCode = null;
            slot.CandidateTrackId = null;
        }

        if (changes.Count > 0)
            await PlaylistPostgresOccurrences.UpsertAsync(db, link.Id, changes, ct);
    }

    private sealed record EntryCandidate(Guid Id, Guid? TrackId, Guid? TrackObservationId);
    private readonly record struct SlotIdentity(string? ExternalId, string? RemoteItemId, bool IsAvailable);
    private readonly record struct ReadClassification(PlaylistSyncItem? Receipt, string? IssueCode, Guid? CandidateTrackId);

    internal readonly record struct ClassifiedOccurrence(int Position, string? ExternalId, string? RemoteItemId,
        bool IsAvailable, Guid? EntryId, string? IssueCode, Guid? CandidateTrackId);

    private static SlotIdentity IdentityOf(PlaylistSourceOccurrence slot)
        => new(slot.ExternalId, slot.RemoteItemId, slot.IsAvailable);

    private static Guid? PlainEntryId(PlaylistSourceOccurrence slot)
        => slot is { IssueCode: null, CandidateTrackId: null } ? slot.EntryId : null;

    private static async Task<EntryCandidate[]> LoadCandidateEntriesAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        IReadOnlyList<PlaylistRemoteTrack> tracks, IReadOnlyList<ReadClassification> decisions, CancellationToken ct)
    {
        var boundIds = decisions.Select(decision => decision.Receipt?.DestinationBinding?.EntryId).OfType<Guid>().Distinct().ToArray();
        var observationIds = tracks.Where(track => track is { IsAvailable: true, DestinationBinding: null }
                && track.ReadScope?.DeferredSpotify is null)
            .Select(track => track.ObservationId).OfType<Guid>().Distinct().ToArray();
        var trackIds = tracks.Where(track => track is { IsAvailable: true, DestinationBinding: null, ReadScope: null })
            .Select(track => track.TrackId).OfType<Guid>().Distinct().ToArray();
        if (boundIds.Length + observationIds.Length + trackIds.Length == 0) return [];

        return await db.PlaylistEntries.AsNoTracking()
            .Where(entry => entry.PlaylistId == link.PlaylistId && entry.OwnerUserId == link.UserId
                && (boundIds.Contains(entry.Id) || (entry.TrackObservationId.HasValue && observationIds.Contains(entry.TrackObservationId.Value))
                    || (entry.TrackId.HasValue && trackIds.Contains(entry.TrackId.Value))))
            .Select(entry => new EntryCandidate(entry.Id, entry.TrackId, entry.TrackObservationId)).ToArrayAsync(ct);
    }

    private static ReadClassification ReadDecision(
        ServicePlaylistMapping link, PlaylistRemoteTrack track)
    {
        if (track.ReadScope is { Held: { } held } scope)
        {
            var issue = (link.Service, held.Reason) switch
            {
                ("spotify", PlaylistReadConflicts.SpotifyRecording or PlaylistSyncIssue.RecordingConflict)
                    => PlaylistSyncIssue.RecordingConflict,
                ("youtube", PlaylistReadConflicts.YouTubeDuplicate or PlaylistSyncIssue.DuplicateMatch)
                    => PlaylistSyncIssue.DuplicateMatch,
                _ => null
            };
            if (issue is null || !track.IsAvailable || scope.UserId != link.UserId || scope.Service != link.Service
                || scope.ConnectedServiceAccountId != link.ConnectedServiceAccountId
                || scope.ExternalAccountId != link.ExternalAccountId || scope.ServicePlaylistId != link.ServicePlaylistId
                || !IsExactReceipt(link, track, held.Receipt))
                throw Changed("held_receipt_changed");
            return new(held.Receipt, issue, held.CandidateTrackId);
        }

        var receipt = track.ReadScope?.DeferredSpotify?.Receipt
            ?? PlaylistSyncItem.From(track, link.Service) with { RemoteItemId = track.RemoteItemId };
        return new(IsExactReceipt(link, track, receipt) ? receipt : null, null, null);
    }

    private static bool IsExactReceipt(ServicePlaylistMapping link, PlaylistRemoteTrack track, PlaylistSyncItem receipt)
        => receipt.DestinationBinding is { } binding && binding.EntryId != Guid.Empty
            && binding.UserId == link.UserId && binding.PlaylistId == link.PlaylistId && binding.MappingId == link.Id
            && binding.ConnectedServiceAccountId == link.ConnectedServiceAccountId
            && binding.ExternalAccountId == link.ExternalAccountId && binding.Service == link.Service
            && binding.ServicePlaylistId == link.ServicePlaylistId && receipt.Service == link.Service
            && receipt.ExternalId == track.ExternalId && !PlaylistSyncCoordinator.IsOpaqueUnavailableId(track.ExternalId)
            && (link.Service != "youtube" || StableItemId(link.Service, track.RemoteItemId) is { } id
                && receipt.RemoteItemId == id);

    private static string? StableItemId(string service, string? id)
        => service == "youtube" && PlaylistSyncCoordinator.IsStableYouTubeItemId(id) ? id : null;

    private static PlatformApiException Changed(string reason) => new("remote_changed",
        "The playlist changed during its read. Refresh before syncing.", 409)
    {
        DiagnosticReason = "membership." + reason
    };
}
