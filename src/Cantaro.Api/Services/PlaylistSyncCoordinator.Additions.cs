using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    // A name change cannot affect a disputed song. Apply it only to the
    // reviewed name and verify that the ordered membership stayed intact.
    private async Task ApplyApprovedNameAsync(Playlist playlist, LinkRead read, PlaylistRemoteSnapshot latest,
        string desired, long revision, CancellationToken ct)
    {
        var link = read.Link;
        if (desired != latest.Name)
        {
            if (latest.Name != read.Snapshot.Name)
            {
                ObserveRemoteName(playlist, link, latest.Name);
                return;
            }
            if (!await SourceWriteScope(playlist, read, revision).AnyAsync(row => row.DesiredName == desired, ct))
                throw PlaylistWritePreflight.RemoteChanged();
            await Provider(link.Service).RenameAsync(read.Account, link.ServicePlaylistId, desired, latest.Name, ct);
            var fresh = await CaptureLinkAsync(playlist, link, ct);
            var capture = fresh.Capture ?? throw PlaylistWritePreflight.RemoteChanged();
            var after = capture.Membership;
            if (fresh.Account != read.Account || after.Tracks.Count != latest.Tracks.Count
                || after.Tracks.Zip(latest.Tracks).Any(pair => pair.First.ExternalId != pair.Second.ExternalId
                    || pair.First.IsAvailable != pair.Second.IsAvailable || pair.First.RemoteItemId != pair.Second.RemoteItemId))
                throw PlaylistWritePreflight.RemoteChanged();
            if (after.Name != desired)
                throw new PlatformApiException("playlist_verification_failed", "The platform did not save the approved name.", 502);
            await PlaylistMembershipStore.ClassifyAsync(db, link, capture.Account, fresh.Generation, after with { Tracks = latest.Tracks }, ct);
            var accepted = await PlaylistReceiptStore.ReadAsync(db, link, ct) ?? throw PlaylistWritePreflight.RemoteChanged();
            await PlaylistReceiptStore.StageAsync(db, link, accepted with { ProviderRevision = after.Revision }, ct);
            link.ArtworkUrl = after.ArtworkUrl;
            read.Source = fresh;
        }
        link.BaselineName = desired;
        link.DesiredName = null;
        link.PendingName = null;
    }

    private sealed record AdditionPlan(List<PlaylistSyncItem> Additions, int Unresolved, bool More, int? InsertAt = null);

    private static (List<PlaylistEntry> Candidates, bool DeferredRepeat) MissingEntries(LinkRead read,
        List<PlaylistEntry> entries, HashSet<Guid> protectedEntries, bool allowDuplicates)
    {
        var acknowledged = read.Acknowledged ?? read.Items;
        var represented = acknowledged.Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
        var bound = acknowledged.Select(item => item.DestinationBinding).OfType<PlaylistDestinationBinding>()
            .Where(binding => binding.BelongsTo(read.Link)).Select(binding => binding.EntryId).ToHashSet();
        var unmatched = entries.Where(entry => !bound.Contains(entry.Id)).ToList();
        if (!allowDuplicates)
            return (unmatched.Where(entry => !Excluded(entry)
                && !represented.Contains(PlaylistSyncItem.From(entry).Identity)).ToList(), false);

        // A scoped receipt covers its own entry. An unbound occurrence can
        // cover one entry by identity, with protected entries taking priority.
        var unbound = acknowledged.Where(item => item.DestinationBinding is null)
            .GroupBy(item => item.Identity, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        foreach (var entry in unmatched.Where(Excluded))
        {
            var identity = PlaylistSyncItem.From(entry).Identity;
            ConsumeUnbound(identity);
            represented.Add(identity);
        }

        var candidates = new List<PlaylistEntry>();
        var deferredRepeat = false;
        foreach (var entry in unmatched.Where(entry => !Excluded(entry)))
        {
            var identity = PlaylistSyncItem.From(entry).Identity;
            if (ConsumeUnbound(identity)) continue;
            // The append checkpoint requires a new destination ID. Leave
            // extra copies for full matching after the hold is lifted.
            if (represented.Add(identity)) candidates.Add(entry);
            else deferredRepeat = true;
        }
        return (candidates, deferredRepeat);

        bool Excluded(PlaylistEntry entry) => protectedEntries.Contains(entry.Id)
            || entry.TrackObservationId is { } source && read.ProtectedYouTubeObservations?.Contains(source) == true
            || entry.TrackObservation?.MatchStatus == TrackMatchingStatuses.NotMusic;

        bool ConsumeUnbound(string identity)
        {
            if (unbound.GetValueOrDefault(identity) == 0) return false;
            unbound[identity]--;
            return true;
        }
    }

    private async Task<AdditionPlan?> MatchAdditionsAsync(Playlist playlist, LinkRead read,
        HashSet<Guid> protectedEntries, List<PlaylistEntry> candidates, Dictionary<Guid, PlaylistMatchingResult> progress,
        bool limited, CancellationToken ct, IReadOnlyList<PlaylistEntry>? spotifyPriorityEntries = null,
        bool verifiedOnly = false, bool keepNoMatches = false, IEnumerable<string>? protectedVideos = null)
    {
        if (candidates.Count == 0) return new([], 0, false);
        var link = read.Link;
        var limit = AppendLimit(link);
        var more = !limited && candidates.Count > limit;
        if (more) candidates = candidates.GetRange(0, limit);
        var acknowledged = read.Acknowledged ?? read.Items;
        var reserved = read.Snapshot.Tracks.Select(item => item.ExternalId)
            .Concat(acknowledged.Select(item => item.ExternalId).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        // A different local row can resolve to the same missing, protected video.
        if (protectedVideos is not null) reserved.UnionWith(protectedVideos);
        var choices = await PlaylistDestinationIdentityEvidence.FindManyAsync(db, read.Account, link.Service,
            candidates, link, ct, progress);
        var associations = limited ? await LoadExportEvidenceAsync(playlist, candidates, ct) : null;
        Dictionary<string, SpotifyDestinationClaim>? claims = null;
        if (spotifyPriorityEntries is not null)
        {
            claims = new(StringComparer.Ordinal);
            foreach (var entry in spotifyPriorityEntries)
            {
                var manualId = progress.TryGetValue(entry.Id, out var saved) && saved.ManualConfirmation
                    && PlaylistMatchingProgress.CanReuse(saved, entry, link) ? saved.ExternalId : null;
                var id = manualId ?? AttachedDestinationId(entry, link.Service, playlist.UserId);
                if (id is not null) AddSpotifyDestinationClaim(claims, id, new(entry.Id, entry.TrackId));
            }
        }
        var unresolved = 0;
        var ready = new List<PlaylistSyncItem>();
        var unknown = new List<PlaylistEntry>();
        foreach (var entry in candidates)
        {
            if (entry.TrackId is null || entry.TrackObservation is { } source && source.TrackId != entry.TrackId
                || associations is not null && !await CanExportFromObservationAsync(entry, associations, playlist.UserId, ct))
            {
                if (!limited) return null;
                unresolved++;
                continue;
            }
            if (choices.TryGetValue(entry.Id, out var id))
            {
                if (HonorsManualChoice(progress, link, entry, id) && AddChoice(entry, id)) continue;
                if (!limited) return null;
                unresolved++;
                continue;
            }
            if (!limited) return null;
            if (entry.TrackObservation is null && ProviderCatalogPolicy.SharedSource(entry.Track, clock.GetUtcNow()) is null
                || progress.TryGetValue(entry.Id, out var saved)
                && (saved.ManualConfirmation || saved.ExternalId is null && PlaylistMatchingProgress.CanReuse(saved, entry, link)))
                unresolved++;
            else unknown.Add(entry);
        }

        if (limited && (!verifiedOnly || ready.Count > 0))
        {
            link.MatchingTotalCount = candidates.Count;
            link.MatchingProcessedCount = candidates.Count - unknown.Count;
        }
        if (verifiedOnly)
            return new(ready.Take(limit).ToList(), unresolved + unknown.Count, unknown.Count > 0 || ready.Count > limit);

        // Send already verified songs first. Slow searches and rate limits must
        // not strand a ready addition. Searches resume in bounded batches.
        if (ready.Count > 0 && unknown.Count > 0) more = true;
        else if (unknown.Count > 0)
        {
            var started = clock.GetTimestamp();
            var provider = Provider(link.Service);
            var searched = 0;
            try
            {
                await SaveMatchingProgressAsync(link, progress, ct);
                foreach (var entry in unknown)
                {
                    if (searched >= 25 || clock.GetElapsedTime(started) >= TimeSpan.FromMinutes(2))
                    {
                        more = true;
                        break;
                    }
                    string? id;
                    try { id = await provider.ResolveAsync(read.Account, entry, candidate => CanSelect(entry, candidate), ct); }
                    catch (PlatformApiException ex) when (ex.Code is "ambiguous_match" or "no_match") { id = null; }
                    var refreshed = await MatchingEntries(playlist).SingleOrDefaultAsync(item => item.Id == entry.Id, ct);
                    if (refreshed is null || refreshed.TrackId != entry.TrackId
                        || refreshed.TrackObservationId != entry.TrackObservationId) throw PlaylistWritePreflight.RemoteChanged();
                    if (string.IsNullOrWhiteSpace(id) || !AddChoice(refreshed, id))
                    {
                        id = null;
                        unresolved++;
                    }
                    progress[entry.Id] = PlaylistMatchingProgress.Create(link, refreshed, id);
                    link.MatchingProcessedCount++;
                    searched++;
                    if (searched % 10 == 0) await SaveMatchingProgressAsync(link, progress, ct);
                }
                await SaveMatchingProgressAsync(link, progress, ct);
            }
            catch
            {
                await CheckpointAfterFailureAsync(link, progress);
                throw;
            }
        }
        // Keep negative results through the follow-up move batch after a Spotify addition.
        if (limited && !keepNoMatches && !more && ready.Count <= limit
            && (spotifyPriorityEntries is null || ready.Count == 0))
            link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress
                .Where(pair => pair.Value.ExternalId is not null || protectedEntries.Contains(pair.Key)).ToDictionary());
        return new(ready.Take(limit).ToList(), unresolved, more || ready.Count > limit);

        bool AddChoice(PlaylistEntry entry, string id)
        {
            if (IsOpaqueUnavailableId(id) || !CanSelect(entry, id)) return false;
            reserved.Add(id);
            ready.Add(new(entry.TrackId, entry.TrackObservationId, id, link.Service,
                PlaylistDestinationBinding.From(link, entry)));
            return true;
        }

        bool CanSelect(PlaylistEntry entry, string id)
            => !reserved.Contains(id) && (claims is null || !claims.TryGetValue(id, out var claim) || claim.EntryId == entry.Id
                || playlist.AllowDuplicateTracks && entry.TrackId is { } trackId && claim.TrackId == trackId);
    }

    private int AppendLimit(ServicePlaylistMapping link) => link.Service == "spotify" ? 100
        : Writer(link.Service) is IYouTubeAppendBatchWriter ? IYouTubeAppendBatchWriter.BatchSize : 1;

    private async Task<(PlaylistRemoteSnapshot Snapshot, List<PlaylistSyncItem> Items)?> AppendAsync(
        Playlist playlist, LinkRead read, AdditionPlan plan,
        List<PlaylistEntry> entries, long revision, CancellationToken ct)
    {
        var link = read.Link;
        var additions = plan.Additions;
        if (Writer(link.Service) is not IPlaylistAppendWriter writer || read.SourceGeneration == Guid.Empty)
            throw PlaylistWritePreflight.RemoteChanged();
        var before = await PlaylistReceiptStore.ReadAsync(db, link, ct) ?? throw PlaylistWritePreflight.RemoteChanged();
        var batch = writer as IYouTubeAppendBatchWriter;
        var earlierIntent = link.PendingWriteJson;
        var pending = PlaylistAppendPlan.Prepare(link, read.Account, read.Snapshot, revision, additions, batch is not null,
            read.AppliedEdits, plan.InsertAt);
        if (batch is not null)
        {
            // YouTube chooses where to put new videos. Remember the local
            // order at send time so automatic sorting cannot move Spotify songs.
            pending = pending with
            {
                YouTubeLocalOrder = CaptureYouTubeLocalOrder(entries.Select(PlaylistSyncItem.From),
                    [.. before.Items, .. additions], read.YouTubeLocalOrder, read.Deferred)
            };
        }
        var ids = additions.Select(item => item.ExternalId!).ToArray();

        var prepared = false;
        async Task BeforeSendAsync(CancellationToken token)
        {
            if (prepared)
            {
                if (pending.TrackWrite is not { Append: { BetweenInserts: true } next } write)
                    throw PlaylistWritePreflight.RemoteChanged();
                // Clear the safe restart point under the same lease and source
                // checks before another insert can reach YouTube.
                var sending = pending with { TrackWrite = write with { Append = next with { BetweenInserts = false } } };
                await InstallIntentAsync(playlist, read, revision, sending, token, link.PendingWriteJson);
                pending = sending;
                return;
            }
            // HTTP preflight can take long enough to change either the entry
            // or its permission. Recheck both before committing the intent.
            var current = await SourceWriteScope(playlist, read, revision, earlierIntent)
                .AsNoTracking().Include(item => item.ConnectedServiceAccount).SingleOrDefaultAsync(token)
                ?? throw PlaylistWritePreflight.RemoteChanged();
            var entryIds = additions.Select(item => item.DestinationBinding!.EntryId).ToArray();
            var entries = await MatchingEntries(playlist).Where(item => entryIds.Contains(item.Id)).ToListAsync(token);
            var allowed = await PlaylistDestinationIdentityEvidence.FindManyAsync(db, read.Account, link.Service,
                entries, current, token);
            var associations = await LoadExportEvidenceAsync(playlist, entries, token);
            foreach (var entry in entries)
                if (!await CanExportFromObservationAsync(entry, associations, playlist.UserId, token))
                    throw PlaylistWritePreflight.RemoteChanged();
            var byId = entries.ToDictionary(item => item.Id);
            var progress = PlaylistMatchingProgress.Read(current.MatchingProgressJson);
            if (additions.Any(item => !byId.TryGetValue(item.DestinationBinding!.EntryId, out var entry)
                || allowed.GetValueOrDefault(entry.Id) != item.ExternalId || entry.TrackId != item.TrackId
                || entry.TrackObservationId != item.ObservationId || item.DestinationBinding != PlaylistDestinationBinding.From(link, entry)
                || !HonorsManualChoice(progress, current, entry, item.ExternalId!)))
                throw PlaylistWritePreflight.RemoteChanged();

            await PlaylistExportAttemptStore.RecordAsync(db, read.Account, link.Service, link.ServicePlaylistId, ids, token);
            await InstallIntentAsync(playlist, read, revision, pending, token, earlierIntent);
            prepared = true;
        }

        async Task RecordAsync(int completed, string id, CancellationToken token)
        {
            var write = pending.TrackWrite!;
            var append = write.Append!;
            var inserted = append.InsertedItemIds;
            if (!prepared || append.BetweenInserts || string.IsNullOrWhiteSpace(id) || completed != (inserted?.Length ?? 0) + 1)
                throw new PlatformApiException("playlist_verification_failed", "Cantaro could not verify the added songs.", 502);
            append = inserted is null ? append with { Confirmation = id }
                : append with { InsertedItemIds = [.. inserted, id], BetweenInserts = completed < ids.Length };
            if (link.Service == "youtube" && completed == ids.Length)
            {
                write = write with { YouTubeAcceptedAt = clock.GetUtcNow() };
                link.AttemptCount = 0;
            }
            else if (link.Service == "spotify" && id != pending.ProviderRevision)
            {
                // Spotify confirms the whole batch with one snapshot ID.
                write = write with { SpotifyAcceptedAt = clock.GetUtcNow() };
                link.AttemptCount = 0;
            }
            pending = pending with { TrackWrite = write with { Append = append } };
            link.PendingWriteJson = pending.Serialize();
            // Always retain a returned ID, even if cancellation arrives after
            // the request. The next insert requires a current lease.
            await db.SaveChangesAsync(CancellationToken.None);
        }

        try
        {
            if (batch is not null)
                await batch.AppendBatchAsync(read.Account, link.ServicePlaylistId, ids, read.Snapshot, BeforeSendAsync,
                    RecordAsync, ct);
            else if (plan.InsertAt is { } position)
                await RecordAsync(1, await ((IPlaylistInsertWriter)writer).InsertAsync(read.Account, link.ServicePlaylistId,
                    ids, position, read.Snapshot, ct, BeforeSendAsync), ct);
            else
                await RecordAsync(1, await writer.AppendAsync(read.Account, link.ServicePlaylistId, ids, read.Snapshot,
                    ct, BeforeSendAsync), ct);
        }
        catch (PlatformApiException ex) when (prepared &&
            (ex.StatusCode is 400 or 401 or 403 or 404 or 429 || link.Service == "youtube" && ex.StatusCode == 422))
        {
            // A retry first verifies the confirmed prefix and any in-flight
            // insert. A rejection alone does not prove that nothing changed.
            var rejected = pending.TrackWrite!;
            link.PendingWriteJson = (pending with
            {
                TrackWrite = rejected with { Append = rejected.Append! with { Rejected = true } }
            }).Serialize();
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
        if (!prepared || batch is not null && pending.TrackWrite!.Append!.InsertedItemIds?.Length != ids.Length)
            throw PlaylistWritePreflight.RemoteChanged();
        var verified = await CaptureLinkAsync(playlist, link, ct);
        var capture = verified.Capture ?? throw PlaylistWritePreflight.RemoteChanged();
        var after = PlaylistAppendPlan.Verify(link, read.Account, before, pending, capture.Membership)
            ?? throw new PlatformApiException("playlist_verification_failed", "Cantaro could not verify the added songs.", 502);
        var start = plan.InsertAt ?? read.Snapshot.Tracks.Count;
        var write = pending.TrackWrite!;
        var tracks = capture.Membership.Tracks;
        // Returned playlist item IDs locate the confirmed batch under any
        // YouTube sort order. Older recovery modes retain their existing checks.
        var inserted = batch is not null && read.YouTubeRecovery == YouTubeRecoveryMode.None
            ? write.Append!.InsertedItemIds!.Zip(additions).ToDictionary(pair => pair.First, pair => pair.Second, StringComparer.Ordinal)
            : null;
        var added = tracks.Select((slot, index) => inserted is not null ? inserted.GetValueOrDefault(slot.RemoteItemId!)
            : index >= start && index < start + additions.Count ? additions[index - start] : null).ToArray();
        var retained = tracks.Where((_, index) => added[index] is null);
        if (tracks.Count != read.Snapshot.Tracks.Count + additions.Count
            || inserted is null && !write.Target.SequenceEqual(tracks.Select(slot => slot.ExternalId))
            || read.Snapshot.Tracks.Zip(retained).Any(pair => pair.First.ExternalId != pair.Second.ExternalId
                || pair.First.IsAvailable != pair.Second.IsAvailable || pair.First.RemoteItemId != pair.Second.RemoteItemId))
        {
            // The append succeeded alongside an independent edit. Only
            // acknowledge our own work. The next merge imports the edit.
            await PlaylistReceiptStore.StageAsync(db, link, after, ct);
            link.PendingWriteJson = null;
            QueueFreshMerge(link, read.OrderConflict);
            await db.SaveChangesAsync(ct);
            return null;
        }
        var next = 0;
        var slots = tracks.Select((slot, index) => added[index] is { } item
            ? slot with { DestinationBinding = item.DestinationBinding, TrackId = item.TrackId, ObservationId = item.ObservationId }
            : read.Snapshot.Tracks[next++] with { Position = index }).ToArray();
        var result = capture.Membership with { Tracks = slots };
        await PlaylistMembershipStore.ClassifyAsync(db, link, capture.Account, verified.Generation, result, ct);
        read.Source = verified;
        if (read.YouTubeRecovery == YouTubeRecoveryMode.None)
            read.YouTubeLocalOrder = after.YouTubeLocalOrder;
        await PlaylistReceiptStore.StageAsync(db, link, after, ct);
        link.PendingWriteJson = null;
        await db.SaveChangesAsync(ct);
        return (result, after.Items);
    }

    private static bool HonorsManualChoice(Dictionary<Guid, PlaylistMatchingResult> progress,
        ServicePlaylistMapping link, PlaylistEntry entry, string id)
        => !progress.TryGetValue(entry.Id, out var proof) || !proof.ManualConfirmation
            || proof.ExternalId == id && PlaylistMatchingProgress.CanReuse(proof, entry, link);

    private void QueueFreshMerge(ServicePlaylistMapping link, bool conflict)
    {
        link.LastSyncStatus = conflict ? "order_conflict" : "pending";
        link.NextAttemptAt = clock.GetUtcNow();
        link.LastError = null;
        link.LastSyncIssueCode = null;
        link.AttemptCount = 0;
    }

    private async Task InstallIntentAsync(Playlist playlist, LinkRead read, long revision,
        PlaylistSyncBaseline pending, CancellationToken token, string? earlierIntent = null)
    {
        var link = read.Link;
        // Install the intent with the same scope check in the UPDATE. A
        // mapping or manual choice may have changed during the preflight.
        var scope = SourceWriteScope(playlist, read, revision, earlierIntent);
        var intent = pending.Serialize();
        if (db.Database.IsRelational())
        {
            // Keep joins in a subquery. SQLite cannot reference the outer
            // update target inside an UPDATE FROM join condition.
            var matchingIds = scope.Select(row => row.Id);
            if (await db.ServicePlaylistMappings.Where(row => matchingIds.Contains(row.Id))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.PendingWriteJson, intent), token) != 1)
                throw PlaylistWritePreflight.RemoteChanged();
            link.PendingWriteJson = intent;
            db.Entry(link).Property(item => item.PendingWriteJson).OriginalValue = intent;
        }
        else
        {
            if (!await scope.AnyAsync(token)) throw PlaylistWritePreflight.RemoteChanged();
            link.PendingWriteJson = intent;
            await db.SaveChangesAsync(token);
        }
    }

    private async Task RequireCurrentIntentAsync(Playlist playlist, LinkRead read, long revision, CancellationToken ct)
    {
        if (!await SourceWriteScope(playlist, read, revision, read.Link.PendingWriteJson).AnyAsync(ct))
            throw PlaylistWritePreflight.RemoteChanged();
    }

    private IQueryable<ServicePlaylistMapping> SourceWriteScope(Playlist playlist, LinkRead read, long revision,
        string? pendingIntent = null)
    {
        var link = read.Link;
        var now = clock.GetUtcNow();
        if (playlist.SyncLeaseId is null) throw PlaylistWritePreflight.RemoteChanged();
        var savedChoices = db.Entry(link).Property(item => item.MatchingProgressJson).OriginalValue;
        var scope = from current in db.ServicePlaylistMappings
            where current.Id == link.Id
                && current.UserId == playlist.UserId && current.PlaylistId == playlist.Id
                && current.State == "active" && current.Service == link.Service && current.SyncMode == link.SyncMode
                && current.ServicePlaylistId == link.ServicePlaylistId && current.ExternalAccountId == link.ExternalAccountId
                && current.ConnectedServiceAccountId == link.ConnectedServiceAccountId && current.PendingWriteJson == pendingIntent
                && current.MatchingProgressJson == savedChoices && current.BaselineJson == link.BaselineJson
                && current.ConnectedServiceAccount!.ConnectionState == "connected"
                && current.ConnectedServiceAccount.ExternalAccountId == link.ExternalAccountId
                && current.Playlist!.SyncRevision == revision && current.Playlist.SyncLeaseId == playlist.SyncLeaseId
                && current.Playlist.SyncLeaseExpiresAt > now
            select current;
        // Direct providers do not publish snapshots. Captured reads also need
        // the exact generation and credential version used for planning.
        if (read.Source is { Capture: null, Generation: var generation } && generation == Guid.Empty)
            return scope;
        return from current in scope
            join snapshot in db.PlaylistSourceSnapshots on current.Id equals snapshot.MappingId
            where snapshot.Generation == read.SourceGeneration
                && current.ConnectedServiceAccount!.TokenVersion == snapshot.TokenVersion
            select current;
    }
}
