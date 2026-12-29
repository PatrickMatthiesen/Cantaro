using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

// Read membership is scoped to the exact account/link/entry. Apply it before a
// provider can mistake our own export for independent catalog/artist evidence.
internal static partial class PlaylistDestinationReadBindings
{
    public static async Task<IReadOnlyList<PlaylistRemoteTrack>> BindReadAsync(ApplicationDbContext db,
        PlatformAccountContext account, string service, string playlistId,
        IReadOnlyList<PlaylistRemoteTrack> incoming, CancellationToken ct,
        ISet<int>? ownedYouTubeReferenceSlots = null, Guid? syncingMappingId = null,
        List<PlaylistEntry>? localEntries = null, PlaylistLoadedReceipt? receipt = null)
    {
        // Inactive links retain export provenance. Losing authority to write
        // must not turn our previous exports into independent catalog evidence.
        var links = await db.ServicePlaylistMappings.AsNoTracking().AsSplitQuery().Include(item => item.ConnectedServiceAccount)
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
            var saved = new SavedMembership(link, await PlaylistReceiptStore.ReadAsync(db, link, ct, receipt));
            if (!PlaylistDestinationIdentityEvidence.IsReadAccount(link, account, service))
            {
                var protectedIds = saved.ProtectedIds();
                if (incoming.Any(item => item.IsAvailable && protectedIds.Contains(item.ExternalId))) throw ChangedBinding("account_mismatch");
                continue;
            }
            if (service == "youtube")
                unavailableMembership.UnionWith(saved.Items.Select(item => item.ExternalId).OfType<string>());
            // Validate each receipt against the raw read. A previous mapping's
            // entry binding is never input to another mapping's validator.
            var sourceSlots = ownedYouTubeReferenceSlots is null ? null : new HashSet<int>();
            var read = new BindingRead(original) { Raw = incoming, OwnedYouTubeReferenceSlots = sourceSlots,
                AllowHolds = link.Id == syncingMappingId };
            var candidate = await BindCoreAsync(db, link, account, read, ct, saved,
                link.Id == syncingMappingId ? localEntries : null);
            for (var index = 0; index < candidate.Count; index++)
            {
                var item = candidate[index];
                if (item.DestinationBinding is null && item.ReadScope is null) continue;
                if (bound[index] is { } previous)
                {
                    // More than one mapping can retain membership for a remote slot.
                    // Neither mapping then establishes the original source on its own.
                    ownedYouTubeReferenceSlots?.Remove(index);
                    if (previous.ReadScope?.Held is not null || item.ReadScope?.Held is not null)
                        throw ChangedBinding("overlapping_held_receipts");
                    if (previous.ReadScope?.DeferredSpotify is not null || item.ReadScope?.DeferredSpotify is not null)
                        throw ChangedBinding("overlapping_deferred_receipts");
                    if (previous.TrackId != item.TrackId)
                    {
                        if (incoming[index].IsAvailable) throw ChangedBinding("conflicting_link_recordings");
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
                if (source.ReadScope?.DeferredSpotify is not null || source.ReadScope?.Held is not null)
                    return item with { TrackId = null, ObservationId = null, DestinationBinding = null,
                        ReadScope = source.ReadScope };
                return item with { TrackId = source.TrackId, ObservationId = source.ObservationId,
                    DestinationBinding = null, ReadScope = source.ReadScope ?? ReceiptScope(source.DestinationBinding!) };
            }
            // A stale local observation must not change the identity acknowledged
            // for an unavailable slot. Leave that slot opaque to reconciliation.
            if (!item.IsAvailable && (conflictedSlots.Contains(index) || unavailableMembership.Contains(item.ExternalId)))
                return item with { ReadScope = new(account.UserId, account.ConnectedServiceAccountId,
                    account.ExpectedExternalAccountId!, service, playlistId, null) };
            return item;
        }).ToArray();
    }

    public static Task<List<PlaylistSyncItem>> BindAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlatformAccountContext account, List<PlaylistSyncItem> incoming, CancellationToken ct,
        HashSet<Guid>? confirmedEntries = null, IReadOnlyList<PlaylistSyncItem>? acknowledged = null,
        IReadOnlyList<PlaylistRemoteTrack>? rawRead = null, ISet<int>? ownedYouTubeReferenceSlots = null,
        PlaylistRemoteSnapshot? spotifyAliasRead = null, PlaylistRemoteSnapshot? youtubeRead = null,
        bool allowHolds = false, List<PlaylistEntry>? localEntries = null)
        => BindCoreAsync(db, link, account, new(incoming)
        {
            ConfirmedEntries = confirmedEntries, Acknowledged = acknowledged, Raw = rawRead,
            OwnedYouTubeReferenceSlots = ownedYouTubeReferenceSlots, SpotifyAliasRead = spotifyAliasRead,
            YouTubeRead = youtubeRead, AllowHolds = allowHolds
        }, ct, localEntries: localEntries);

    private static async Task<List<PlaylistSyncItem>> BindCoreAsync(ApplicationDbContext db,
        ServicePlaylistMapping link, PlatformAccountContext account, BindingRead read, CancellationToken ct,
        SavedMembership? saved = null, List<PlaylistEntry>? localEntries = null)
    {
        if (!(read.IsRetained ? PlaylistDestinationIdentityEvidence.IsReadAccount(link, account, link.Service)
            : PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, link.Service)))
        {
            if (read.Incoming.Any(item => item.ReadScope?.DeferredSpotify is not null))
                throw ChangedBinding("deferred_account_mismatch");
            return read.Incoming;
        }

        var confirmations = read.ConfirmedEntries;
        if (confirmations is not null) read = read with { ConfirmedEntries = [] };
        saved ??= new(link, await PlaylistReceiptStore.ReadAsync(db, link, ct));
        var pendingWrite = saved.Pending?.TrackWrite;
        var isolatedAppend = pendingWrite?.Append is { } append
            && append.MappingId == link.Id && append.Account == account && append.PlaylistId == link.ServicePlaylistId;
        var isolatedEdit = pendingWrite?.Edit is { } edit && pendingWrite.Append is null
            && edit.MappingId == link.Id && edit.Account == account && edit.PlaylistId == link.ServicePlaylistId;
        var canIsolate = read.AllowHolds && read.IsRetained && link.State == "active"
            && (link.PendingWriteJson is null || isolatedAppend || isolatedEdit);
        var protectedIds = read.IsRetained ? saved.ProtectedIds() : [];
        var membership = read.Acknowledged ?? saved.Items;
        var scopedReads = read.Incoming.Where(item => item.ReadScope is { DeferredSpotify: null }).ToArray();
        var deferredReads = read.Incoming.Where(item => item.ReadScope?.DeferredSpotify is not null).ToArray();
        var entries = await PlaylistBindingEntries.LoadAsync(db, link, localEntries, refreshGraph: !read.IsRetained, ct);
        var choices = ReadMembershipChoices(link, read, saved, scopedReads, entries);
        await AddFreshChoicesAsync(db, link, account, read, saved, entries, choices.Items, ct);

        var legacy = LegacyYouTubeMembership.Create(link, read, saved, scopedReads, entries);
        var spotifyReceipts = link.Service == "spotify"
            ? saved.Baseline?.Items.Where(item => item.ExternalId is not null)
                .ToLookup(item => item.ExternalId!, StringComparer.Ordinal) : null;
        var evidence = await PlaylistBindingEvidence.LoadAsync(db, link, entries, new(choices.Items, membership, scopedReads, deferredReads,
            protectedIds, legacy?.Receipts, spotifyReceipts, read.SpotifyAliasRead is not null), ct);

        var spotify = spotifyReceipts is null
            ? null : SpotifySlots.Create(link, read, evidence, entries, spotifyReceipts, deferredReads, isolatedAppend);
        if (spotify is null && deferredReads.Length > 0) throw ChangedBinding("deferred_count_mismatch");
        ValidateAssignments(scopedReads, evidence);
        ValidateReboundChoices(read, scopedReads, choices.Rebound, evidence);
        choices.Items.RemoveAll(item => !evidence.CanBind(item));
        legacy?.UpgradeScopedChoices(link, scopedReads, choices.Items, evidence);

        var youtube = YouTubeSlots.Create(link, read, saved, choices);
        var context = new SlotContext(link, read, evidence, entries);
        if (legacy is not null)
            await legacy.PrepareReadsAsync(db, context, saved, youtube, ct);

        var conflicts = new PlaylistReadConflicts(link, entries);
        var held = canIsolate
            ? conflicts.Isolate(read.Raw!, youtube?.ExactPreviousReceipts(read.Raw!), youtube?.Previous ?? [], spotifyReceipts, evidence)
            : [];
        var result = BindSlots(context, choices, conflicts, held, spotify, youtube, legacy);
        if (confirmations is not null) confirmations.UnionWith(read.ConfirmedEntries!);
        if (entries.RefreshGraph)
        {
            localEntries!.Clear();
            localEntries.AddRange(entries.Items);
        }
        return result;
    }

    private static void ValidateAssignments(IEnumerable<PlaylistSyncItem> scopedReads, PlaylistBindingEvidence evidence)
    {
        foreach (var item in scopedReads)
            if (item.ExternalId is { } id && evidence.ConflictsWithAssignment(id, item.TrackId))
                throw ChangedBinding("conflicting_assignment");
    }

    private static void ValidateReboundChoices(BindingRead read, IReadOnlyList<PlaylistSyncItem> scopedReads,
        HashSet<PlaylistSyncItem> rebound, PlaylistBindingEvidence evidence)
    {
        if (rebound.Count == 0) return;
        var readableIds = (read.Raw is null ? scopedReads.Select(item => item.ExternalId)
            : read.Raw.Where(item => item.IsAvailable).Select(item => item.ExternalId)).ToHashSet(StringComparer.Ordinal);
        foreach (var item in rebound)
        {
            var id = item.ExternalId!;
            if (readableIds.Contains(id) && (evidence.CatalogConflicts.Contains(id)
                || evidence.ConflictsWithAssignment(id, item.TrackId))) throw ChangedBinding("rebound_recording_conflict");
        }
    }

    private sealed record SlotContext(ServicePlaylistMapping Link, BindingRead Read, PlaylistBindingEvidence Evidence,
        PlaylistBindingEntries Entries)
    {
        public PlaylistReadScope Scope(Guid? observationTrackId)
            => new(Link.UserId, Link.ConnectedServiceAccountId, Link.ExternalAccountId, Link.Service,
                Link.ServicePlaylistId, observationTrackId);
    }

    private static List<PlaylistSyncItem> BindSlots(SlotContext context, BindingChoices choices,
        PlaylistReadConflicts conflicts, Dictionary<int, PlaylistHeldMatch> held,
        SpotifySlots? spotify, YouTubeSlots? youtube, LegacyYouTubeMembership? legacy)
    {
        choices.PrepareSlots(youtube);
        var result = context.Read.Incoming.Select(BindSlot).ToList();
        conflicts.ThrowIfBlocked(context.Link.Service);
        return result;

        PlaylistSyncItem BindSlot(PlaylistSyncItem item, int position)
        {
            var available = context.Read.Raw?[position].IsAvailable ?? true;
            if (held.TryGetValue(position, out var hold))
            {
                if (item.TrackId is not null || item.ObservationId is not null || item.DestinationBinding is not null)
                    throw ChangedBinding("held_slot_already_bound");
                return item with { ReadScope = context.Scope(null) with { Held = hold } };
            }
            if (spotify?.Bind(item, position, available, conflicts) is { } spotifyMatch) return spotifyMatch;

            var exact = youtube?.ExactReceipt(item.RemoteItemId);
            if (exact is null && youtube?.ReadCopy(item, context, choices) is { } scopedCopy) return scopedCopy;
            var choice = exact ?? choices.Next(item.ExternalId);
            return choice is null ? BindUnmatched(item, position, available)
                : BindChoice(item, position, available, choice, exact is not null);
        }

        PlaylistSyncItem BindUnmatched(PlaylistSyncItem item, int position, bool available)
        {
            if (item.DestinationBinding is not null) throw ChangedBinding("missing_destination_choice");
            if (item.ExternalId is not { } id) return item;
            if (legacy?.ReadUnbound(item, id, position, available, context, youtube) is { } legacyMatch) return legacyMatch;

            var evidence = context.Evidence;
            if (available && evidence.ProtectedIds.Contains(id) && !evidence.HasAssignment(id)
                && !evidence.IndependentIds.Contains(id))
            {
                if (context.Link is { Service: "youtube", State: "active", PendingWriteJson: null }
                    && youtube?.IsExactDuplicate(item, id, conflicts) == true)
                    conflicts.Add(position);
                else throw ChangedBinding("protected_export_unverified");
            }
            return item;
        }

        PlaylistSyncItem BindChoice(PlaylistSyncItem item, int position, bool available, PlaylistSyncItem choice, bool exact)
        {
            var id = choice.ExternalId!;
            var evidence = context.Evidence;
            if (item.TrackId is not null && item.TrackId != choice.TrackId)
            {
                if (item.DestinationBinding is not null) throw ChangedBinding("destination_recording_changed");
                if (available && evidence.ProtectedIds.Contains(id) && !evidence.HasAssignment(id))
                    throw ChangedBinding("protected_recording_changed");
                return item;
            }

            var rebound = choices.IsRebound(choice);
            if (!available && rebound) return item;
            // Keep reads with independent source or recording evidence on normal ingestion.
            if (context.Read.IsRetained && available && !rebound && (evidence.HasAssignment(id)
                || choice.ObservationId is { } observationId && evidence.Observations.TryGetValue(observationId, out var source)
                    && source.OwnerUserId == context.Link.UserId && !string.IsNullOrWhiteSpace(source.Title)
                    && source.SourceType == context.Link.Service && source.ExternalId == id && source.TrackId == choice.TrackId))
                return item;

            var hasEntry = context.Entries.ById.ContainsKey(choice.DestinationBinding!.EntryId);
            // An unverified unavailable slot may still be the original. Avoid
            // assigning its deleted entry to a copy by video ID alone.
            if (context.Read.IsRetained && available && !exact && !hasEntry
                && youtube is { HasUnverifiedUnavailableSlot: true } && youtube.IsAcknowledgedOriginal(choice.RemoteItemId, choice)
                && youtube.IsAcknowledgedCopy(item, choice)) throw ChangedBinding("ambiguous_unavailable_original");

            if (hasEntry) context.Read.ConfirmedEntries?.Add(choice.DestinationBinding.EntryId);
            if (available) youtube?.MarkOwnedReference(choice, id, position, context);
            return context.Link.Service == "youtube" ? choice with { RemoteItemId = item.RemoteItemId } : choice;
        }
    }

    private sealed record BindingChoices(List<PlaylistSyncItem> Items, HashSet<PlaylistSyncItem> Rebound)
    {
        private Dictionary<string, PlaylistSyncItem[]> grouped = new(StringComparer.Ordinal);
        private Dictionary<string, PlaylistSyncItem[]> unreserved = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> occurrences = new(StringComparer.Ordinal);

        public void PrepareSlots(YouTubeSlots? youtube)
        {
            grouped = Items.Where(item => youtube?.OpaqueEntries.Contains((item.ExternalId, item.DestinationBinding!.EntryId)) != true)
                .DistinctBy(item => (item.ExternalId, item.DestinationBinding!.EntryId))
                .GroupBy(item => item.ExternalId!).ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            var readable = youtube?.Exact.Values.Where(slot => slot.Available)
                .Select(slot => (slot.Receipt.ExternalId, slot.Receipt.DestinationBinding!.EntryId)).ToHashSet();
            unreserved = readable is { Count: > 0 } ? grouped.ToDictionary(pair => pair.Key,
                pair => pair.Value.Where(item => !readable.Contains((item.ExternalId, item.DestinationBinding!.EntryId))).ToArray(),
                StringComparer.Ordinal) : grouped;
        }

        public bool IsRebound(PlaylistSyncItem item) => Rebound.Contains(item);
        public bool HasUnreserved(string id) => unreserved.TryGetValue(id, out var members) && members.Length > 0;

        public PlaylistSyncItem? Next(string? id)
        {
            if (id is null || !grouped.TryGetValue(id, out var members)) return null;
            var candidates = unreserved[id] is { Length: > 0 } available ? available : members;
            var index = occurrences.GetValueOrDefault(id);
            occurrences[id] = index + 1;
            return candidates[index % candidates.Length];
        }
    }

    private sealed class SavedMembership(ServicePlaylistMapping link, PlaylistSyncBaseline? baseline)
    {
        private List<PlaylistSyncItem>? items;
        private Dictionary<Guid, PlaylistMatchingResult>? progress;
        private Dictionary<string, bool>? invalidatedJson;

        public PlaylistSyncBaseline? Baseline => baseline;
        public PlaylistSyncBaseline? Pending { get; } = PlaylistSyncBaseline.Parse(link.PendingWriteJson);
        public List<PlaylistSyncItem> Items => items ??= [.. Baseline?.Items ?? [], .. Pending?.Items ?? []];
        public Dictionary<Guid, PlaylistMatchingResult> Progress => progress ??= PlaylistMatchingProgress.Read(link.MatchingProgressJson);

        public HashSet<string> ProtectedIds()
        {
            var proofs = Progress.Values.Where(item => item.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion)
                .Select(item => item.ExternalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            proofs.UnionWith(Items.Where(item => item.DestinationBinding is not null)
                .Select(item => item.ExternalId).OfType<string>());
            return proofs;
        }

        public bool WasInvalidated(TrackObservation source)
        {
            if (source.MatchProvenanceJson is not { } json) return false;
            invalidatedJson ??= new(StringComparer.Ordinal);
            if (!invalidatedJson.TryGetValue(json, out var invalidated))
                invalidatedJson[json] = invalidated = ObservationInput.ReadMatchProvenance(source)?.Kind == ObservationMatchKind.Invalidated;
            return invalidated;
        }
    }

    private static BindingChoices ReadMembershipChoices(ServicePlaylistMapping link, BindingRead read,
        SavedMembership saved, IReadOnlyList<PlaylistSyncItem> scopedReads, PlaylistBindingEntries entries)
    {
        var choices = new List<PlaylistSyncItem>();
        var rebound = new HashSet<PlaylistSyncItem>();
        if (!read.IsRetained && scopedReads.Count > 0) AddScopedChoices(link, scopedReads, entries, choices);

        // A receipt acknowledges membership even after metadata changes or local
        // removal. A pending write acknowledges only occurrences found in the read.
        LegacyBindingProofs? legacy = null;
        foreach (var item in read.Acknowledged ?? saved.Items)
        {
            var binding = item.DestinationBinding;
            if (binding is null && item.TrackId is { } trackId && item.ExternalId is { } externalId)
            {
                legacy ??= new(link, saved.Progress, entries.ById);
                binding = legacy.Upgrade(externalId, trackId, item.ObservationId);
            }
            if (binding is null || item.ExternalId is null || !binding.BelongsTo(link)) continue;
            var member = entries.ById.GetValueOrDefault(binding.EntryId);
            if (RebindYouTubeMember(item, member, saved) is { } current)
            {
                rebound.Add(current);
                choices.Add(current);
                continue;
            }
            if (item.TrackId is null && !CanKeepPendingYouTubeMember(link, item, binding, member)) continue;
            if (member is not null && (member.TrackId != item.TrackId || member.TrackObservationId != item.ObservationId)) continue;
            choices.Add(item with { DestinationBinding = binding });
        }
        return new(choices, rebound);
    }

    private static void AddScopedChoices(ServicePlaylistMapping link, IReadOnlyList<PlaylistSyncItem> scopedReads,
        PlaylistBindingEntries entries, List<PlaylistSyncItem> choices)
    {
        foreach (var item in scopedReads)
        {
            var scope = item.ReadScope!;
            if (scope.UserId != link.UserId || scope.ConnectedServiceAccountId != link.ConnectedServiceAccountId
                || scope.ExternalAccountId != link.ExternalAccountId || scope.Service != link.Service
                || scope.ServicePlaylistId != link.ServicePlaylistId) throw ChangedBinding("read_scope_mismatch");

            // A retained receipt suppresses ingestion for this account and remote.
            // Only establish membership for this mapping's own entries.
            foreach (var entry in entries.ByIdentity[(item.TrackId, item.ObservationId)])
                choices.Add(item with { DestinationBinding = PlaylistDestinationBinding.From(link, entry), ReadScope = null });
        }
    }

    private static async Task AddFreshChoicesAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlatformAccountContext account, BindingRead read, SavedMembership saved, PlaylistBindingEntries entries,
        List<PlaylistSyncItem> choices, CancellationToken ct)
    {
        if (link.State != "active" || read.Acknowledged is not null || saved.Progress.Count == 0) return;
        var existingChoiceEntries = choices.Select(item => (item.DestinationBinding!.EntryId, item.ExternalId!))
            .ToHashSet();
        var candidates = entries.Items.Where(entry => entry.TrackId is not null
            && saved.Progress.TryGetValue(entry.Id, out var proof) && proof.ExternalId is { } id
            && (proof.ManualConfirmation && read.ConfirmedEntries is not null
                || !existingChoiceEntries.Contains((entry.Id, id)))).ToArray();
        if (candidates.Length == 0) return;
        if (entries.ReusedGraph)
        {
            // New matching authority depends on the current catalog and the complete track fingerprint.
            var fresh = new List<PlaylistEntry>();
            foreach (var ids in candidates.Select(entry => entry.Id).Chunk(256))
                fresh.AddRange(await PlaylistBindingEntries.WithProofGraph(PlaylistBindingEntries.Query(db, link)
                    .Where(entry => ids.Contains(entry.Id))).ToListAsync(ct));
            candidates = fresh.ToArray();
        }
        var authorized = await PlaylistDestinationIdentityEvidence.FindManyAsync(db, account, link.Service,
            candidates, link, ct, saved.Progress);

        // Fresh choices can bind an observed occurrence before its first export.
        var spotifyMembers = link.Service == "spotify"
            ? choices.ToLookup(item => item.ExternalId!, StringComparer.Ordinal)
            : null;
        var allowSpotifyDuplicates = spotifyMembers is { Count: > 0 }
            && await db.Playlists.AnyAsync(playlist => playlist.Id == link.PlaylistId && playlist.AllowDuplicateTracks, ct);
        foreach (var entry in candidates)
        {
            var proof = saved.Progress[entry.Id];
            var id = proof.ExternalId!;
            if (authorized.GetValueOrDefault(entry.Id) != id || !PlaylistMatchingProgress.CanReuse(proof, entry, link)) continue;
            if (proof.ManualConfirmation) read.ConfirmedEntries?.Add(entry.Id);
            else if (spotifyMembers is not null && spotifyMembers[id].Any(item => item.DestinationBinding!.EntryId != entry.Id
                && (!allowSpotifyDuplicates || item.TrackId != entry.TrackId)))
                continue;
            if (existingChoiceEntries.Add((entry.Id, id)))
                choices.Add(PlaylistSyncItem.From(entry) with { ExternalId = id, Service = link.Service,
                    DestinationBinding = PlaylistDestinationBinding.From(link, entry) });
        }
    }

    private sealed record BindingRead(List<PlaylistSyncItem> Incoming)
    {
        public IReadOnlyList<PlaylistRemoteTrack>? Raw { get; init; }
        public IReadOnlyList<PlaylistSyncItem>? Acknowledged { get; init; }
        public HashSet<Guid>? ConfirmedEntries { get; init; }
        public ISet<int>? OwnedYouTubeReferenceSlots { get; init; }
        public PlaylistRemoteSnapshot? SpotifyAliasRead { get; init; }
        public PlaylistRemoteSnapshot? YouTubeRead { get; init; }
        public bool AllowHolds { get; init; }
        public bool IsRetained => Raw is not null;
    }

    private static PlaylistReadScope ReceiptScope(PlaylistDestinationBinding binding)
        => new(binding.UserId, binding.ConnectedServiceAccountId, binding.ExternalAccountId, binding.Service,
            binding.ServicePlaylistId, binding.ObservationTrackId);

    internal static PlatformApiException ChangedBinding(string reason)
        => new("remote_changed", "Cantaro couldn't verify which songs match this playlist.", 409)
        {
            DiagnosticReason = $"binding.{reason}"
        };

}
