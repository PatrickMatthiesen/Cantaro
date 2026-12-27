using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator(
    ApplicationDbContext db,
    IEnumerable<IPlaylistSyncProvider> providers,
    IEnumerable<IPlaylistWriter> writers,
    TimeProvider clock,
    ILogger<PlaylistSyncCoordinator> logger)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> ActiveLeases = new();
    private const string InterruptedWriteMessage =
        "Cantaro could not verify an interrupted write. Review the platform playlist, then unlink and reattach it to resume sync.";

    public async Task QueueAsync(int userId, Guid playlistId, string? service, CancellationToken ct)
    {
        var playlist = await RequirePlaylistAsync(userId, playlistId, ct);
        var now = clock.GetUtcNow();
        if (service is null)
        {
            var cooldown = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId
                && link.State == "active" && (link.LastSyncStatus == "rate_limited" || link.LastSyncStatus == "quota_limited") && link.NextAttemptAt > now)
                .MaxAsync(link => link.NextAttemptAt, ct);
            playlist.NextSyncAt = cooldown ?? now;
        }
        else
        {
            var links = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId
                && link.Service == service && link.State == "active").ToListAsync(ct);
            if (links.Count == 0) throw new PlatformApiException("link_not_found", "Attach or create a playlist on this platform first.", 404);
            foreach (var link in links)
            {
                if (IsProviderCooldown(link.LastSyncStatus) && link.NextAttemptAt > now) continue;
                link.NextAttemptAt = now;
                link.AttemptCount = 0;
                if (link.LastSyncStatus != "order_conflict")
                {
                    link.LastSyncStatus = "pending";
                    link.LastError = null;
                }
            }
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task EnableAsync(int userId, Guid playlistId, CancellationToken ct)
    {
        var playlist = await RequirePlaylistAsync(userId, playlistId, ct);
        playlist.SyncEnabled = true;
        playlist.NextSyncAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    public Task RunAsync(int userId, Guid playlistId, string? service, CancellationToken ct, bool readOnly = false)
        => WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            await RunCoreAsync(playlist, service, readOnly, token);
        }, ct);

    public Task WithPlaylistLeaseAsync(int userId, Guid playlistId, Func<CancellationToken, Task> operation, CancellationToken ct)
        => WithLeaseAsync(userId, playlistId, (_, token) => operation(token), ct);

    public Task InitializeLinkAsync(int userId, Guid playlistId, Guid mappingId, string initialMode, CancellationToken ct,
        Func<Playlist, PlaylistRemoteSnapshot, CancellationToken, Task>? validatePreview = null)
        => WithLeaseAsync(userId, playlistId,
            (playlist, token) => InitializeLinkUnderLeaseAsync(playlist, mappingId, initialMode, token, validatePreview), ct);

    internal async Task InitializeLinkUnderLeaseAsync(Playlist playlist, Guid mappingId, string initialMode, CancellationToken ct,
        Func<Playlist, PlaylistRemoteSnapshot, CancellationToken, Task>? validatePreview = null)
    {
        if (initialMode is not ("combine" or "platform" or "cantaro"))
            throw new PlatformApiException("invalid_initial_mode", "Choose how to initialize this playlist link.", 400);
        var link = await db.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount)
            .SingleAsync(item => item.Id == mappingId && item.PlaylistId == playlist.Id, ct);
        var account = await RequireAccountAsync(playlist, link, ct, bind: false);
        var remote = await Provider(link.Service).ReadAsync(account, link.ServicePlaylistId, ct);
        RequireComplete(remote);
        if (validatePreview is not null) await validatePreview(playlist, remote, ct);
        link.UserId = playlist.UserId;
        link.ExternalAccountId = account.ExpectedExternalAccountId!;
        var confirmedEntries = new HashSet<Guid>();
        var incoming = await ReadKnownTracksAsync(remote, link.Service, ct);
        incoming = await BindDestinationChoicesAsync(link, account, incoming, ct, confirmedEntries, youtubeRead: remote);
        var current = await ReadItemsAsync(playlist.Id, ct, link.Service);
        var previous = PlaylistSyncBaseline.Parse(link.BaselineJson)?.Items;
        var acknowledged = DeferUnavailableMembership(link, remote, previous, incoming).Acknowledged;
        var target = initialMode switch
        {
            "platform" => PlaylistSyncMerge.Normalize(acknowledged, playlist.AllowDuplicateTracks),
            "combine" => PlaylistSyncMerge.Merge(current, null, incoming, playlist.AllowDuplicateTracks).Items,
            _ => current
        };
        await PersistAtomicallyAsync(async () =>
        {
            await SaveItemsAsync(playlist, target, ct, confirmedEntries);
            link.PendingWriteJson = null;
            link.ArtworkUrl = remote.ArtworkUrl;
            link.BaselineName = remote.Name;
            link.InitialMode = null;
            link.NextAttemptAt = clock.GetUtcNow();
            link.State = "active";
            link.LastSyncStatus = "pending";
            link.LastError = null;
            link.AttemptCount = 0;
            // SaveItems may have created entries for a moved remote copy.
            // Acknowledge only freshly validated membership in this mapping.
            var bound = await BindDestinationChoicesAsync(link, account, incoming, ct, youtubeRead: remote);
            link.BaselineJson = new PlaylistSyncBaseline(
                DeferUnavailableMembership(link, remote, previous, bound).Acknowledged, remote.Revision).Serialize();
            playlist.SyncEnabled = true;
            playlist.NextSyncAt ??= clock.GetUtcNow().AddDays(1);
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    private async Task<IReadOnlyList<LinkRead>> RunCoreAsync(Playlist playlist, string? service, bool readOnly, CancellationToken ct,
        bool createMissingLinks = true)
    {
        var links = await db.ServicePlaylistMappings.Include(link => link.ConnectedServiceAccount).Where(link => link.PlaylistId == playlist.Id
            && link.State == "active" && (service == null || link.Service == service)).OrderBy(link => link.Service).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var cooldownUntil = links.Where(link => IsProviderCooldown(link.LastSyncStatus) && link.NextAttemptAt > now)
            .Max(link => link.NextAttemptAt);
        if (cooldownUntil is { } cooldown)
        {
            if (service is null && !readOnly && playlist.NextSyncAt <= now)
            {
                playlist.NextSyncAt = cooldown;
                await db.SaveChangesAsync(ct);
            }
            return [];
        }
        var reads = new List<LinkRead>();
        var confirmedEntries = new HashSet<Guid>();
        var previousStatuses = links.ToDictionary(link => link.Id, link => link.LastSyncStatus);
        foreach (var link in links) link.LastSyncStatus = "running";
        await db.SaveChangesAsync(ct);
        foreach (var link in links)
        {
            try
            {
                reads.Add(await ReadLinkAsync(playlist, link, previousStatuses[link.Id], confirmedEntries, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                RecordFailure(link, ex);
                if (readOnly || service is not null && ex is PlatformReconnectRequiredException)
                {
                    foreach (var other in links.Where(other => other.Id != link.Id))
                        other.LastSyncStatus = previousStatuses[other.Id];
                    await db.SaveChangesAsync(ct);
                    throw;
                }
                if (ex is Spotify.SpotifyCatalogContinuationRequired continuation && continuation.MappingId == link.Id)
                {
                    // Finish the selected read set before any merge or provider write.
                    foreach (var other in links.Where(other => other.Id != link.Id && other.LastSyncStatus == "running"))
                        other.LastSyncStatus = previousStatuses[other.Id];
                    break;
                }
            }
        }

        if (reads.Count != links.Count)
        {
            // A daily fan-out must not write while one of the selected sources is unreadable.
            foreach (var read in reads) read.Link.LastSyncStatus = read.PreviousStatus;
            if (service is null)
            {
                now = clock.GetUtcNow();
                var retryAt = links.Where(link => link.State == "active" && link.NextAttemptAt > now).Max(link => link.NextAttemptAt);
                playlist.NextSyncAt = retryAt ?? now.AddDays(1);
            }
            await db.SaveChangesAsync(ct);
            return [];
        }

        // Read every selected copy before writing any. Each baseline reflects that copy's acknowledged subset.
        var current = await ReadItemsAsync(playlist.Id, ct, service);
        // Reserve exact receipts and protected sources before another provider
        // can replace the observation for the same recording.
        var reservedEntries = reads.SelectMany(read => read.ConfirmedYouTubeOccurrences)
            .Select(item => item.DestinationBinding!.EntryId).ToHashSet();
        foreach (var read in reads)
            if (read.YouTubeRecovery != YouTubeRecoveryMode.None && read.ProtectedYouTubeObservations is { Count: > 0 } guarded)
                foreach (var item in current)
                    if (item.ObservationId is { } source && guarded.Contains(source) && item.LocalEntryId is { } entry)
                        reservedEntries.Add(entry);
        if (reservedEntries.Count > 0)
            current = current.Select(item => item.LocalEntryId is { } id && reservedEntries.Contains(id)
                ? item with { PreserveLocalEntry = true } : item).ToList();
        foreach (var read in reads)
        {
            var link = read.Link;
            if (!read.HasRecoveryMembership(current)) read.AmbiguousWrite = true;
            // A confirmed Spotify prefix is our own unfinished write, so it cannot change canonical membership or order.
            if (!read.AmbiguousWrite && read.SpotifyPendingWrite is null && link.SyncMode != "from_cantaro")
            {
                var merged = PlaylistSyncMerge.Merge(current, read.Previous, read.Items, playlist.AllowDuplicateTracks,
                    read.Acknowledged, read.OrderConflict, read.Positioned, deferOrder: read.DeferSpotifyOrder,
                    confirmedYouTubeOccurrences: read.ConfirmedYouTubeOccurrences,
                    localOrderBaseline: read.GetYouTubeLocalOrderBaseline());
                current = merged.Items;
                // Older conflicts saved the new remote baseline, so a remaining
                // disagreement no longer proves which side changed. Require
                // agreement across the complete acknowledged order to clear it.
                read.ClearedOrderConflict = read.OrderConflict && read.YouTubeRecovery == YouTubeRecoveryMode.KeepOrder
                    && link.PendingWriteJson is null && read.Acknowledged is { Count: > 1 } acknowledged
                    && GetYouTubeLocalOrder(current, acknowledged).SequenceEqual(acknowledged.Select(item => item.ExternalId));
                read.LocalReordered = merged.LocalReordered;
                read.OrderConflict = merged.OrderConflict && !read.ClearedOrderConflict;
                if (!read.OrderConflict && (read.StartingYouTubeRecovery
                    || read.YouTubeLocalOrder is not null && !read.LocalReordered))
                    read.YouTubeLocalOrder = CaptureYouTubeLocalOrder(current, read.Acknowledged!, read.YouTubeLocalOrder,
                        read.Deferred);
            }
            ObserveRemoteName(playlist, link, read.Snapshot.Name);
        }
        await PersistAtomicallyAsync(async () =>
        {
            await SaveItemsAsync(playlist, current, ct, confirmedEntries);
            foreach (var read in reads)
            {
                // Persist accepted reads with canonical changes. An interrupted write restarts from this exact observed subset.
                if (!read.AmbiguousWrite && read.SpotifyPendingWrite is null)
                {
                    var baseline = read.CreateBaseline();
                    if (read.DeferSpotifyOrder && read.Previous is { } previous)
                    {
                        // Keep the relative order of retained receipts until Spotify can verify every occurrence.
                        baseline = baseline with
                        {
                            Items = PlaylistSyncMerge.PreserveAcknowledgedOrder(
                                previous, read.Items, baseline.Items, playlist.AllowDuplicateTracks)
                        };
                    }
                    read.Link.BaselineJson = baseline.Serialize();
                    read.Link.PendingWriteJson = null;
                }
                if (read.AmbiguousWrite)
                {
                    read.Link.LastSyncStatus = "error";
                    read.Link.LastError = InterruptedWriteMessage;
                    read.Link.NextAttemptAt = null;
                }
                else if (read.OrderConflict)
                {
                    read.Link.LastSyncStatus = "order_conflict";
                    read.Link.LastError = "Playlist order changed differently on linked platforms. Choose an order before syncing this copy.";
                    read.Link.NextAttemptAt = null;
                }
                else if (readOnly && read.ClearedOrderConflict)
                {
                    read.Link.LastSyncStatus = "pending";
                    read.Link.LastError = null;
                    read.Link.NextAttemptAt = clock.GetUtcNow();
                }
                else read.Link.LastSyncStatus = readOnly ? read.PreviousStatus : "running";
            }
            await db.SaveChangesAsync(ct);
        }, ct);

        if (readOnly) return reads;
        if (service is null && playlist.SyncEnabled && createMissingLinks)
            await CreateMissingLinksAsync(playlist, reads, ct);

        foreach (var read in reads)
        {
            try
            {
                if (read.OrderConflict || read.AmbiguousWrite) continue;
                if (read.Link.Service == "spotify" && read.Deferred.Count > 0)
                {
                    // Spotify reconciliation replaces the track list. An expired
                    // occurrence can keep its membership but cannot join a write.
                    read.Link.UnresolvedCount = Math.Max(read.Link.UnresolvedCount, read.Deferred.Count);
                    if (read.Snapshot.SpotifyCatalogContinuationLinks?.Contains(read.Link.Id) == true)
                        ScheduleSpotifyCatalogContinuation(read.Link);
                    else
                    {
                        read.Link.LastSyncStatus = "partial";
                        read.Link.LastError = "Cantaro could not refresh verification for existing Spotify tracks.";
                        read.Link.NextAttemptAt = null;
                        read.Link.AttemptCount = 0;
                    }
                }
                else if (read.Link.SyncMode != "import_only") await WriteLinkAsync(playlist, read, ct);
                else
                {
                    read.Link.UnresolvedCount = 0;
                    read.Link.LastSyncedAt = clock.GetUtcNow();
                    read.Link.LastSyncStatus = "success";
                    read.Link.NextAttemptAt = null;
                    read.Link.AttemptCount = 0;
                    read.Link.LastError = null;
                }
                await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { RecordFailure(read.Link, ex); await db.SaveChangesAsync(ct); }
        }
        if (service is null) playlist.NextSyncAt = clock.GetUtcNow().AddDays(1);
        await db.SaveChangesAsync(ct);
        return reads;
    }

    private async Task<Playlist> RequirePlaylistAsync(int userId, Guid id, CancellationToken ct)
        => await db.Playlists.SingleOrDefaultAsync(item => item.Id == id && item.UserId == userId, ct)
            ?? throw new PlatformApiException("playlist_not_found", "Playlist not found.", 404);

    private async Task<PlatformAccountContext> RequireAccountAsync(Playlist playlist, ServicePlaylistMapping link,
        CancellationToken ct, bool bind = true)
    {
        var account = await db.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == link.ConnectedServiceAccountId
            && item.UserId == playlist.UserId && item.Service == link.Service, ct);
        if (account is null
            || (!string.IsNullOrEmpty(link.ExternalAccountId) && account.ExternalAccountId != link.ExternalAccountId))
            throw new PlatformApiException("account_changed", "Reconnect the linked platform account before syncing.", 409);
        ProviderReconnectState.RequireUsable(account);
        if (bind)
        {
            link.UserId = playlist.UserId;
            link.ExternalAccountId = account.ExternalAccountId;
        }
        return new(playlist.UserId, account.Id, account.ExternalAccountId);
    }

    private IPlaylistSyncProvider Provider(string service) => providers.Single(provider => provider.PlatformId == service);
    private IPlaylistWriter Writer(string service) => writers.Single(writer => writer.PlatformId == service);
    private static bool IsProviderCooldown(string? status) => status is "rate_limited" or "quota_limited";
    private static IEnumerable<PlaylistRemoteTrack> KnownTracks(PlaylistRemoteSnapshot snapshot, string service)
        => snapshot.Tracks.Where(item => (item.IsAvailable || service != "youtube")
            && (item.TrackId is not null || item.ObservationId is not null));

    private Task<List<PlaylistSyncItem>> ReadKnownTracksAsync(PlaylistRemoteSnapshot snapshot, string service, CancellationToken ct)
    {
        var known = service == "spotify" ? snapshot.Tracks.Where(item => item.ReadScope?.DeferredSpotify is not null
            || item.TrackId is not null || item.ObservationId is not null) : KnownTracks(snapshot, service);
        var items = known.Select(item => PlaylistSyncItem.From(item, service) with
        {
            RemoteItemId = service == "youtube" ? item.RemoteItemId : null
        });
        return service == "youtube" ? Task.FromResult(items.ToList()) : NormalizeIdentitiesAsync(items, ct);
    }

    private static void RequireComplete(PlaylistRemoteSnapshot snapshot, bool allowDeferredSpotify = false)
    {
        if (!snapshot.IsComplete || snapshot.Tracks.Any(item => item.IsAvailable && item.TrackId is null && item.ObservationId is null
            && !(allowDeferredSpotify && item.ReadScope?.DeferredSpotify is not null)))
            throw new PlatformApiException("incomplete_playlist", "The platform returned an incomplete playlist. Its missing items were not treated as removals.", 503);
    }

    private async Task<LinkRead> ReadLinkAsync(Playlist playlist, ServicePlaylistMapping link, string? previousStatus,
        HashSet<Guid> confirmedEntries, CancellationToken ct)
    {
        var account = await RequireAccountAsync(playlist, link, ct);
        var baseline = PlaylistSyncBaseline.Parse(link.BaselineJson);
        if (baseline is { YouTubeRecovery: not YouTubeRecoveryMode.None } && !SupportsYouTubeRecovery(playlist, link))
            throw new PlatformApiException("interrupted_playlist_write",
                "Restore two-way YouTube sync and disable duplicates to resume playlist recovery.", 409);
        var snapshot = await Provider(link.Service).ReadAsync(account, link.ServicePlaylistId, ct);
        RequireComplete(snapshot, allowDeferredSpotify: link.Service == "spotify" && snapshot.Id == link.ServicePlaylistId);
        link.ArtworkUrl = snapshot.ArtworkUrl;
        var incoming = await ReadKnownTracksAsync(snapshot, link.Service, ct);
        if (link.Service == "youtube" && baseline?.ProtectedYouTubeObservations is { Count: > 0 } guarded)
            await ResumeProtectedMatchesAsync(playlist, link, snapshot, guarded, ct);
        incoming = await BindDestinationChoicesAsync(link, account, incoming, ct, confirmedEntries,
            spotifyAliasRead: playlist.AllowDuplicateTracks && link.Service == "spotify" ? snapshot : null,
            youtubeRead: snapshot);
        var previous = baseline?.Items;
        if (previous is not null && link.Service != "youtube")
            previous = await NormalizeIdentitiesAsync(previous, ct);
        var ambiguousWrite = false;
        var legacyYouTubeAdditionsOnly = false;
        PlaylistSyncItem? missingYouTubeReference = null;
        var protectedYouTubeObservations = baseline?.ProtectedYouTubeObservations;
        var youtubeLocalOrder = baseline?.YouTubeLocalOrder;
        PlaylistSyncBaseline? spotifyPendingWrite = null;
        if (PlaylistSyncBaseline.Parse(link.PendingWriteJson) is { } pending)
        {
            var actual = ReadableTrackIds(snapshot);
            var unavailable = UnavailableTrackIds(snapshot);
            var write = pending.TrackWrite;
            var beforeRevision = pending.ProviderRevision ?? baseline?.ProviderRevision;
            var target = write?.Target ?? pending.Items.Select(item => item.ExternalId)
                .OfType<string>().Where(id => !unavailable.Contains(id)).ToArray();
            var before = write?.Before ?? previous?.Select(item => item.ExternalId)
                .OfType<string>().Where(id => !unavailable.Contains(id)).ToArray() ?? [];
            var sameUnavailable = write is null || unavailable.SequenceEqual(write.Unavailable);
            if (write?.Completed == true)
            {
                // The post-write read verified the requested order. Compare
                // subsequent removals and reorders against that verified order.
                youtubeLocalOrder = pending.YouTubeLocalOrder ?? youtubeLocalOrder;
                previous = link.Service == "youtube"
                    ? RecoverCompletedYouTubeWrite(pending.Items, write, previous, snapshot)
                    : PlaylistSyncMerge.DeferMissing(previous?.Where(item => !before.Contains(item.ExternalId)).ToList(),
                        await NormalizeIdentitiesAsync(pending.Items, ct), playlist.AllowDuplicateTracks, _ => true).Acknowledged;
            }
            else if (link.Service == "spotify" && write is { SpotifyCheckpoint: not null })
            {
                if (MatchesSpotifyCheckpoint(write, link, account, snapshot))
                    spotifyPendingWrite = pending;
                else
                    ambiguousWrite = true;
            }
            else if (sameUnavailable && (actual.SequenceEqual(target)
                || link.Service == "youtube" && IsCompatiblePartialWrite(before, target, actual)))
            {
                previous = DeferUnavailableMembership(link, snapshot, previous, incoming).Acknowledged;
            }
            // Legacy membership-only receipts had no write revision. An unchanged
            // baseline can restart matching, but never authorizes a batch resume.
            else if (!sameUnavailable || !actual.SequenceEqual(before)
                || link.Service == "spotify" && (snapshot.Id != link.ServicePlaylistId
                    || (beforeRevision is null ? write is not null
                        : string.IsNullOrWhiteSpace(beforeRevision) || snapshot.Revision != beforeRevision)))
            {
                if (previousStatus != "order_conflict")
                    (legacyYouTubeAdditionsOnly, missingYouTubeReference) =
                        await CheckLegacyYouTubeAdditionsAsync(playlist, link, baseline, pending, snapshot, ct);
                ambiguousWrite = !legacyYouTubeAdditionsOnly;
                if (missingYouTubeReference is not null)
                {
                    // The missing video is neither a deletion from Cantaro nor
                    // an acknowledgement from YouTube.
                    previous = previous!.Where(item => item != missingYouTubeReference).ToList();
                }
            }
        }
        if (link.Service == "youtube")
            previous = PlaylistDestinationReadBindings.RebaseYouTubeMembership(previous, incoming)?.ToList();
        var confirmExactMembership = playlist.AllowDuplicateTracks && link.PendingWriteJson is null
            && PlaylistDestinationIdentityEvidence.IsCurrentAccount(link, account, "youtube");
        var unavailableMembership = DeferUnavailableMembership(link, snapshot, previous, incoming, confirmExactMembership);
        var (acknowledged, deferred, positioned) = link.Service == "spotify"
            ? DeferExpiredSpotifyMembership(incoming)
            : (unavailableMembership.Acknowledged, unavailableMembership.Deferred, unavailableMembership.Positioned);
        var recovery = legacyYouTubeAdditionsOnly ? YouTubeRecoveryMode.KeepOrder
            : baseline?.YouTubeRecovery ?? YouTubeRecoveryMode.None;
        if (recovery != YouTubeRecoveryMode.None)
        {
            // Disabling duplicate tracks leaves existing rows in place. Even a
            // read-only merge would normalize them before the write checks run.
            var entries = await ReadItemsAsync(playlist.Id, ct);
            if (entries.DistinctBy(item => item.Identity).Count() != entries.Count)
                throw new PlatformApiException("interrupted_playlist_write",
                    "Review duplicate playlist entries before resuming YouTube recovery.", 409);

            // Two videos for one recording would collapse during a normal sync
            // and could cause the writer to remove a retained occurrence.
            if (previous is null || snapshot.Id != link.ServicePlaylistId || !HasUniqueYouTubeSlots(snapshot)
                || acknowledged.Count != snapshot.Tracks.Count
                || acknowledged.Any(item => IsOpaqueUnavailableId(item.ExternalId ?? ""))
                || missingYouTubeReference is not null
                    && acknowledged.Any(item => item.ObservationId == missingYouTubeReference.ObservationId)
                || acknowledged.DistinctBy(item => item.ExternalId).Count() != acknowledged.Count
                || acknowledged.DistinctBy(item => item.Identity).Count() != acknowledged.Count)
                ambiguousWrite = true;
            else
            {
                // Rebase by video on every retry, including order resolution.
                // A changed recording does not mean the video was removed.
                var byVideo = acknowledged.ToDictionary(item => item.ExternalId!, StringComparer.Ordinal);
                if (previous.Any(item => item.ExternalId is null || !byVideo.ContainsKey(item.ExternalId)))
                    ambiguousWrite = true;
                else
                {
                    previous = previous.Select(item => byVideo[item.ExternalId!]).ToList();
                    if (missingYouTubeReference?.ObservationId is { } sourceId)
                        (protectedYouTubeObservations ??= []).Add(sourceId);
                }
            }
        }
        if (deferred.Count > 0 && link.Service == "spotify")
            incoming = incoming.Where(item => item.ReadScope?.DeferredSpotify is null).ToList();
        List<PlaylistSyncItem> confirmedYouTubeOccurrences = [];
        if (previous is not null)
        {
            (confirmedYouTubeOccurrences, var comparisons) = await ConfirmYouTubeOccurrencesAsync(link, previous,
                unavailableMembership.ExactOccurrences, unavailableMembership.ComparisonCandidates, confirmedEntries, ct);
            if (comparisons.Count > 0)
                previous = previous.Select(item => comparisons.Contains(item)
                    ? item with { CompareYouTubeSlot = true } : item).ToList();
        }
        return new(link, account, snapshot, incoming, previous, previousStatus)
        {
            Acknowledged = acknowledged,
            Deferred = deferred,
            Positioned = positioned,
            ConfirmedYouTubeOccurrences = confirmedYouTubeOccurrences,
            AmbiguousWrite = ambiguousWrite,
            YouTubeRecovery = recovery,
            StartingYouTubeRecovery = legacyYouTubeAdditionsOnly,
            YouTubeLocalOrder = SupportsYouTubeRecovery(playlist, link) ? youtubeLocalOrder : null,
            ProtectedYouTubeObservations = protectedYouTubeObservations,
            SpotifyPendingWrite = spotifyPendingWrite,
            OrderConflict = baseline?.OrderConflict == true || previousStatus == "order_conflict"
        };
    }

    // A worker can record a match without attaching it while another row owns
    // the recording. A later read can finish the attachment without replacing
    // the original entry if that collision has since been resolved.
    private async Task ResumeProtectedMatchesAsync(Playlist playlist, ServicePlaylistMapping link,
        PlaylistRemoteSnapshot snapshot, HashSet<Guid> guarded, CancellationToken ct)
    {
        var matches = snapshot.Tracks.Where(item => item.IsAvailable && item.TrackId is not null
                && item.ObservationId is { } id && guarded.Contains(id))
            .ToLookup(item => item.ObservationId!.Value);
        if (matches.Count == 0) return;
        var ids = matches.Select(group => group.Key).ToArray();
        var rows = await db.PlaylistEntries.Include(entry => entry.TrackObservation).ThenInclude(item => item!.ProviderCatalogItem)
            .Where(entry => entry.PlaylistId == playlist.Id && entry.OwnerUserId == playlist.UserId
                && entry.TrackId == null && entry.TrackObservationId != null && ids.Contains(entry.TrackObservationId.Value))
            .ToListAsync(ct);
        if (rows.Count == 0) return;

        // A second video can now own the same recording even after the local
        // collision disappears. Count every slot before attaching any matches.
        if (snapshot.Id != link.ServicePlaylistId || !HasUniqueYouTubeSlots(snapshot))
            throw PlaylistCanonicalReconciliationService.RecoveryConflict();
        var remoteRecordings = snapshot.Tracks.ToLookup(item => item.TrackId);
        var videos = snapshot.Tracks.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
        var recordings = await db.PlaylistEntries.Where(entry => entry.PlaylistId == playlist.Id && entry.TrackId != null)
            .Select(entry => entry.TrackId!.Value).ToHashSetAsync(ct);
        var mappings = await db.ServicePlaylistMappings.AsNoTracking().Where(item => item.PlaylistId == playlist.Id
            && item.UserId == playlist.UserId && item.MatchingProgressJson != null).ToListAsync(ct);
        var choices = mappings.Select(item => (Link: item, Progress: PlaylistMatchingProgress.Read(item.MatchingProgressJson))).ToList();
        var associations = new ProviderRecordingAssociations(db);
        foreach (var row in rows)
        {
            if (row.TrackObservation is not { SourceType: "youtube", TrackId: { } recording } observation
                || matches[observation.Id].Take(2).ToArray() is not [var match]
                || match.ExternalId != observation.ExternalId || match.TrackId != recording
                || remoteRecordings[recording].Count() != 1 || videos[match.ExternalId].Count() != 1
                || match.ReadScope is not null || match.DestinationBinding is not null
                || !recordings.Add(recording)
                || choices.Any(choice => choice.Progress.TryGetValue(row.Id, out var saved)
                    && saved.ManualConfirmation && saved.ProofVersion == PlaylistMatchingProgress.CurrentProofVersion
                    && saved.Scope == PlaylistMatchingProgress.ScopeFor(choice.Link, row))
                || !await associations.CanReuseObservationResultAsync(observation, playlist.UserId, ct))
                throw PlaylistCanonicalReconciliationService.RecoveryConflict();
        }
        foreach (var row in rows) row.TrackId = row.TrackObservation!.TrackId;
        playlist.SyncRevision++;
        await db.SaveChangesAsync(ct);
    }

    private static bool HasUniqueYouTubeSlots(PlaylistRemoteSnapshot snapshot)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return snapshot.Tracks.All(slot => IsStableYouTubeItemId(slot.RemoteItemId) && ids.Add(slot.RemoteItemId!));
    }

    private static bool SupportsYouTubeRecovery(Playlist playlist, ServicePlaylistMapping link)
        => !playlist.AllowDuplicateTracks && link is { Service: "youtube", State: "active", SyncMode: "bidirectional" };

    private async Task<(bool Accepted, PlaylistSyncItem? MissingReference)> CheckLegacyYouTubeAdditionsAsync(
        Playlist playlist, ServicePlaylistMapping link, PlaylistSyncBaseline? baseline,
        PlaylistSyncBaseline pending, PlaylistRemoteSnapshot snapshot, CancellationToken ct)
    {
        if (!SupportsYouTubeRecovery(playlist, link)
            || baseline is not { TrackWrite: null, OrderConflict: false, Items.Count: > 0 }
            || pending is not { TrackWrite: null, ProviderRevision: null }
            || !snapshot.IsComplete || snapshot.Id != link.ServicePlaylistId || snapshot.Tracks.Count <= baseline.Items.Count)
            return default;

        var pendingById = new Dictionary<string, PlaylistSyncItem>(StringComparer.Ordinal);
        foreach (var item in pending.Items)
            if (!IsLegacyReceipt(item) || !pendingById.TryAdd(item.ExternalId!, item)) return default;

        var originalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in baseline.Items)
            if (!IsLegacyReceipt(item) || !originalIds.Add(item.ExternalId!)
                || !pendingById.TryGetValue(item.ExternalId!, out var receipt) || receipt != item) return default;

        // Check the whole snapshot, including known unavailable videos. A new
        // readable slot must be independent of the interrupted write.
        var observedIds = new HashSet<string>(StringComparer.Ordinal);
        var observedOriginals = new List<string>();
        foreach (var slot in snapshot.Tracks)
        {
            var id = slot.ExternalId;
            if (IsOpaqueUnavailableId(id) || !observedIds.Add(id)) return default;
            if (originalIds.Contains(id))
                observedOriginals.Add(id);
            else if (!slot.IsAvailable || slot.ReadScope is not null || slot.DestinationBinding is not null
                || pendingById.ContainsKey(id)) return default;
        }
        if (observedOriginals.Count == 0
            || !observedOriginals.SequenceEqual(baseline.Items.Select(item => item.ExternalId!).Where(observedIds.Contains)))
            return default;
        if (observedOriginals.Count == baseline.Items.Count) return (true, null);
        if (observedOriginals.Count != baseline.Items.Count - 1
            || baseline.Items.Single(item => !observedIds.Contains(item.ExternalId!)) is not
                { TrackId: null, ObservationId: { } sourceId, ExternalId: { } videoId } missing)
            return default;

        var entries = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
            .Where(item => item.PlaylistId == playlist.Id && item.OwnerUserId == playlist.UserId
                && item.TrackObservationId == sourceId).Take(2).ToListAsync(ct);
        if (entries is not [{ TrackId: null, SourceService: "youtube", TrackObservation: { } source }]
            || source.OwnerUserId != playlist.UserId || source.SourceType != "youtube" || source.ExternalId != videoId
            || source is not { TrackId: null, InputKind: ObservationInputKind.Reference, MatchStatus: TrackMatchingStatuses.Pending,
                ProviderCatalogItemId: null, PrivateInputJson: null, MatchProvenanceJson: null, AcceptedCandidateId: null })
            return default;
        return (true, missing);

        static bool IsLegacyReceipt(PlaylistSyncItem item)
            => item is { Service: "youtube", ExternalId: { } id, RemoteItemId: null, DestinationBinding: null }
                && !IsOpaqueUnavailableId(id) && (item.TrackId is not null || item.ObservationId is not null);
    }

    private static bool MatchesSpotifyCheckpoint(PlaylistTrackWrite write, ServicePlaylistMapping link,
        PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
        => write.SpotifyCheckpoint is { } checkpoint
            && checkpoint.Account == account && !string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
            && checkpoint.MappingId == link.Id && checkpoint.PlaylistId == link.ServicePlaylistId
            && snapshot.IsComplete && snapshot.Id == checkpoint.PlaylistId
            && !string.IsNullOrWhiteSpace(checkpoint.Revision) && checkpoint.Revision == snapshot.Revision
            && checkpoint.Offset >= 0
            && (checkpoint.PreviousPrefix is { } prefix ? prefix.Length == checkpoint.Offset
                : checkpoint.Offset <= write.Target.Length)
            && snapshot.UnavailableItemCount == 0 && write.Unavailable.Length == 0
            && snapshot.Tracks.Count == checkpoint.Offset
            && snapshot.Tracks.All(item => item.IsAvailable && !IsOpaqueUnavailableId(item.ExternalId))
            && snapshot.Tracks.Select(item => item.ExternalId)
                .SequenceEqual(checkpoint.PreviousPrefix ?? write.Target.Take(checkpoint.Offset));

    private static (List<PlaylistSyncItem> Acknowledged, List<PlaylistSyncItem> Deferred, List<PlaylistSyncItem>? Positioned)
        DeferExpiredSpotifyMembership(List<PlaylistSyncItem> incoming)
    {
        var deferred = incoming.Select(item => item.ReadScope?.DeferredSpotify?.Receipt).OfType<PlaylistSyncItem>().ToList();
        if (deferred.Count == 0) return (incoming, deferred, null);
        var acknowledged = incoming.Select(item => item.ReadScope?.DeferredSpotify is { } occurrence
            ? occurrence.Receipt with { ReadScope = item.ReadScope } : item).ToList();
        return (acknowledged, deferred, acknowledged);
    }

    private static List<PlaylistSyncItem> RecoverCompletedYouTubeWrite(
        List<PlaylistSyncItem> pending, PlaylistTrackWrite write, List<PlaylistSyncItem>? previous, PlaylistRemoteSnapshot snapshot)
    {
        // Older receipts can include members excluded from the actual write.
        // Only the verified target acknowledges readable occurrences.
        var pendingById = pending.Where(item => item.ExternalId is not null)
            .GroupBy(item => item.ExternalId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<PlaylistSyncItem>(group), StringComparer.Ordinal);
        var attempted = new Queue<PlaylistSyncItem>();
        foreach (var id in write.Target)
            if (pendingById.TryGetValue(id, out var members) && members.TryDequeue(out var member))
                attempted.Enqueue(member);

        var readableCounts = write.Before.GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var targetIds = write.Target.ToHashSet(StringComparer.Ordinal);
        var unavailableCounts = write.Unavailable.Where(targetIds.Contains).GroupBy(id => id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var mixedProtected = new Dictionary<string, Queue<PlaylistSyncItem>>(StringComparer.Ordinal);
        var otherProtected = new List<PlaylistSyncItem>();
        foreach (var item in previous ?? [])
        {
            if (item.ExternalId is { } id && readableCounts.GetValueOrDefault(id) > 0)
            {
                readableCounts[id]--;
                continue;
            }
            if (item.ExternalId is { } protectedId && unavailableCounts.GetValueOrDefault(protectedId) > 0)
            {
                unavailableCounts[protectedId]--;
                if (!mixedProtected.TryGetValue(protectedId, out var occurrences))
                    mixedProtected.Add(protectedId, occurrences = new Queue<PlaylistSyncItem>());
                occurrences.Enqueue(item);
            }
            else otherProtected.Add(item);
        }

        // Place confirmed protected copies beside the target using the observed slots.
        // This keeps their occurrence numbers consistent without using the observed readable order.
        var acknowledged = new List<PlaylistSyncItem>();
        foreach (var slot in snapshot.Tracks)
        {
            if (slot.IsAvailable)
            {
                if (attempted.TryDequeue(out var member)) acknowledged.Add(member);
            }
            else if (mixedProtected.TryGetValue(slot.ExternalId, out var occurrences) && occurrences.TryDequeue(out var member))
                acknowledged.Add(member);
        }
        acknowledged.AddRange(attempted);
        foreach (var occurrences in mixedProtected.Values) acknowledged.AddRange(occurrences);
        return PlaylistSyncMerge.DeferMissing(otherProtected, acknowledged, true, _ => true, RemoteOccurrenceIdentity).Acknowledged;
    }

    private static bool IsCompatiblePartialWrite(IReadOnlyList<string> before, IReadOnlyList<string> target,
        IReadOnlyList<string> actual)
    {
        // A deletion phase can leave a subset of the original sequence. Resume
        // only if all retained occurrences are present in compatible order,
        // and there is evidence of both an applied and an outstanding deletion.
        // A missing retained track or an intermediate reorder could be an edit
        // after the write completed. Leave that state for review.
        if (actual.Count >= before.Count) return false;
        var desired = target.ToLookup(id => id, StringComparer.Ordinal);
        var observed = actual.ToLookup(id => id, StringComparer.Ordinal);
        var original = before.ToLookup(id => id, StringComparer.Ordinal);
        if (observed.Any(group => group.Count() > original[group.Key].Count())
            || original.Any(group => observed[group.Key].Count() < Math.Min(group.Count(), desired[group.Key].Count()))
            || !observed.Any(group => group.Count() > desired[group.Key].Count()))
            return false;
        return actual.SequenceEqual(KeepOccurrences(before, observed))
            && KeepOccurrences(actual, desired).SequenceEqual(KeepOccurrences(target, observed));

        static IEnumerable<string> KeepOccurrences(IEnumerable<string> source, ILookup<string, string> included)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var id in source)
            {
                var count = counts.GetValueOrDefault(id);
                if (count >= included[id].Count()) continue;
                counts[id] = count + 1;
                yield return id;
            }
        }
    }

    private static (List<PlaylistSyncItem> Acknowledged, List<PlaylistSyncItem> Deferred,
        List<PlaylistSyncItem>? Positioned, List<PlaylistSyncItem> ExactOccurrences,
        List<(PlaylistSyncItem Receipt, bool RemotePresent)> ComparisonCandidates) DeferUnavailableMembership(
        ServicePlaylistMapping link, PlaylistRemoteSnapshot snapshot,
        IReadOnlyList<PlaylistSyncItem>? previous, List<PlaylistSyncItem> incoming, bool confirmExactMembership = false)
    {
        if (link.Service != "youtube") return (incoming, [], null, [], []);
        var samePlaylist = snapshot.IsComplete && snapshot.Id == link.ServicePlaylistId;
        var snapshotIds = snapshot.Tracks.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var completeIds = samePlaylist && snapshot.Tracks.All(slot => UniqueSnapshotItemId(slot) is not null);
        var unavailable = snapshot.Tracks.Where(item => !item.IsAvailable).ToList();
        var previousIds = (previous ?? []).ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
        var exact = samePlaylist && previous is not null
            ? PlaylistDestinationReadBindings.ExactYouTubeSlots(snapshot.Tracks, previous)
                .ToDictionary(match => match.Slot.RemoteItemId!, StringComparer.Ordinal) : [];
        // A readable survivor can still need its exact local row after its last sibling was removed.
        var duplicateIdentities = confirmExactMembership && samePlaylist && previous is not null
            ? previous.GroupBy(item => item.Identity, StringComparer.Ordinal).Where(group => group.Skip(1).Any())
                .Select(group => group.Key).ToHashSet(StringComparer.Ordinal) : null;

        var unavailableIds = unavailable.Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
        var readableById = incoming.Where(item => item.RemoteItemId is not { } id
                || !exact.TryGetValue(id, out var match) || !match.Slot.IsAvailable)
            .ToLookup(RemoteOccurrenceIdentity, StringComparer.Ordinal);
        var byId = (previous ?? []).Where(item => item.ExternalId is { } id && unavailableIds.Contains(id)
                && (item.RemoteItemId is null || !exact.ContainsKey(item.RemoteItemId)))
            .GroupBy(RemoteOccurrenceIdentity, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<PlaylistSyncItem>(group.Skip(readableById[group.Key].Count())),
                StringComparer.Ordinal);
        var positioned = new List<PlaylistSyncItem>();
        var acknowledged = new List<PlaylistSyncItem>();
        var deferred = new List<PlaylistSyncItem>();
        var exactOccurrences = new List<PlaylistSyncItem>();
        var hasUnmatchedOpaqueSlot = false;
        var readableIndex = 0;
        foreach (var slot in snapshot.Tracks)
        {
            var itemId = UniqueSnapshotItemId(slot);
            if (slot.IsAvailable)
            {
                var item = incoming[readableIndex];
                var verifiedId = slot.ExternalId == item.ExternalId ? itemId : null;
                if (item.RemoteItemId != verifiedId)
                    incoming[readableIndex] = item = item with { RemoteItemId = verifiedId };
                if (verifiedId is not null && duplicateIdentities?.Contains(item.Identity) == true
                    && exact.TryGetValue(verifiedId, out var readableMatch) && item == readableMatch.Receipt)
                    exactOccurrences.Add(item);
                readableIndex++;
                positioned.Add(item);
                acknowledged.Add(item);
            }
            else if (itemId is not null && exact.TryGetValue(itemId, out var match))
            {
                PreserveUnavailable(match.Receipt);
                if (confirmExactMembership) exactOccurrences.Add(match.Receipt);
            }
            else if (IsOpaqueUnavailableId(slot.ExternalId))
            {
                hasUnmatchedOpaqueSlot = true;
            }
            else if (byId.TryGetValue(RemoteOccurrenceIdentity(slot.ExternalId), out var occurrences)
                && occurrences.TryDequeue(out var receiptByVideo))
            {
                PreserveUnavailable(receiptByVideo with { RemoteItemId = null });
            }
        }
        var knownPositions = deferred.Count > 0 ? positioned : null;
        if (hasUnmatchedOpaqueSlot)
        {
            // A complete read with stable slot IDs proves absence for an exact prior ID,
            // even when a different slot has no readable video ID.
            bool MayBeOpaque(PlaylistSyncItem item) => !completeIds || item.Service != "youtube"
                || item.RemoteItemId is not { } id || !IsStableYouTubeItemId(id)
                || previousIds[id].Count() != 1 || snapshotIds[id].Any();

            // A fallback receipt cannot carry an ID already claimed by a current slot,
            // or an ID that was ambiguous in the previous acknowledgment.
            var fallback = previous?.Where(MayBeOpaque).Select(item => item.RemoteItemId is { } id
                && (snapshotIds[id].Any() || previousIds[id].Count() > 1) ? item with { RemoteItemId = null } : item).ToList();
            var opaque = PlaylistSyncMerge.DeferMissing(fallback, acknowledged, true, _ => true, RemoteOccurrenceIdentity);
            acknowledged = opaque.Acknowledged;
            deferred.AddRange(opaque.Deferred);
        }
        // Only a fully identified read can distinguish a vanished slot from
        // an unavailable or otherwise ambiguous occurrence of the same video.
        var comparisonCandidates = new List<(PlaylistSyncItem Receipt, bool RemotePresent)>();
        if (completeIds && duplicateIdentities is { Count: > 0 })
        {
            // A receipt deferred without its slot ID still needs ordinal matching.
            duplicateIdentities.ExceptWith(deferred.Where(item => item.RemoteItemId is null).Select(item => item.Identity));
            var observedBySlot = acknowledged.ToLookup(item => item.RemoteItemId, StringComparer.Ordinal);
            comparisonCandidates = previous!.Where(item => item is { Service: "youtube", ExternalId: { } video, RemoteItemId: { } id }
                && !IsOpaqueUnavailableId(video) && IsStableYouTubeItemId(id) && previousIds[id].Count() == 1
                && duplicateIdentities.Contains(item.Identity)
                && (!snapshotIds[id].Any() || exact.ContainsKey(id)
                    && observedBySlot[id].Take(2).ToArray() is [var observed]
                    && PlaylistSyncMerge.MatchesYouTubeSlot(item, observed)))
                .Select(item => (item, snapshotIds[item.RemoteItemId].Any())).ToList();
        }
        return (acknowledged, deferred, knownPositions, exactOccurrences, comparisonCandidates);

        string? UniqueSnapshotItemId(PlaylistRemoteTrack slot)
            => samePlaylist && slot.RemoteItemId is { } id && IsStableYouTubeItemId(id)
                && snapshotIds[id].Count() == 1 ? id : null;

        void PreserveUnavailable(PlaylistSyncItem receipt)
        {
            positioned.Add(receipt);
            acknowledged.Add(receipt);
            deferred.Add(receipt);
        }
    }

    internal static bool IsStableYouTubeItemId(string? id)
        => !string.IsNullOrWhiteSpace(id)
            && !id.StartsWith(YouTubeService.MissingPlaylistItemIdPrefix, StringComparison.Ordinal);

    private static string RemoteOccurrenceIdentity(PlaylistSyncItem item)
        => item.ExternalId is { Length: > 0 } id ? RemoteOccurrenceIdentity(id) : item.Identity;

    private static string RemoteOccurrenceIdentity(string externalId) => $"remote:{externalId}";

    internal static bool IsOpaqueUnavailableId(string externalId)
        => string.IsNullOrWhiteSpace(externalId) || externalId.StartsWith("!unavailable:", StringComparison.Ordinal);

    private static string[] ReadableTrackIds(PlaylistRemoteSnapshot snapshot)
        => snapshot.Tracks.Where(item => item.IsAvailable).Select(item => item.ExternalId).ToArray();

    private static string[] UnavailableTrackIds(PlaylistRemoteSnapshot snapshot)
        => snapshot.Tracks.Where(item => !item.IsAvailable).Select(item => item.ExternalId).ToArray();

    private static void ObserveRemoteName(Playlist playlist, ServicePlaylistMapping link, string name)
    {
        link.BaselineName ??= name;
        var matchesApproval = name == link.DesiredName;
        if (name != link.BaselineName && !matchesApproval)
            link.DesiredName = null;
        link.PendingName = name != link.BaselineName && name != playlist.Name && name != link.RejectedName && !matchesApproval
            ? name : null;
    }

    private sealed record LinkRead(ServicePlaylistMapping Link, PlatformAccountContext Account,
        PlaylistRemoteSnapshot Snapshot, List<PlaylistSyncItem> Items, List<PlaylistSyncItem>? Previous,
        string? PreviousStatus = null)
    {
        public bool OrderConflict { get; set; }
        public bool ClearedOrderConflict { get; set; }
        public bool LocalReordered { get; set; }
        public bool StartingYouTubeRecovery { get; init; }
        public bool AmbiguousWrite { get; set; }
        public YouTubeRecoveryMode YouTubeRecovery { get; init; }
        public string[]? YouTubeLocalOrder { get; set; }
        public HashSet<Guid>? ProtectedYouTubeObservations { get; init; }
        public PlaylistSyncBaseline? SpotifyPendingWrite { get; init; }
        public List<PlaylistSyncItem>? Acknowledged { get; init; }
        public List<PlaylistSyncItem> Deferred { get; init; } = [];
        public List<PlaylistSyncItem>? Positioned { get; init; }
        public List<PlaylistSyncItem> ConfirmedYouTubeOccurrences { get; init; } = [];
        public bool DeferSpotifyOrder => Link.Service == "spotify" && Deferred.Count > 0;
        public bool KeepYouTubeSurvivorOrder => YouTubeRecovery == YouTubeRecoveryMode.KeepOrder
            || YouTubeLocalOrder is not null && !LocalReordered;

        public IReadOnlyList<PlaylistSyncItem>? GetYouTubeLocalOrderBaseline()
        {
            if (YouTubeLocalOrder is null || Previous is null) return null;
            var byVideo = Previous.ToLookup(item => item.ExternalId, StringComparer.Ordinal);
            return YouTubeLocalOrder.Where(id => byVideo[id].Count() == 1).Select(id => byVideo[id].Single()).ToList();
        }

        public bool HasRecoveryMembership(IEnumerable<PlaylistSyncItem> current)
        {
            if (YouTubeRecovery == YouTubeRecoveryMode.None) return true;
            // A match between attempts can make a different video share the
            // protected entry's recording. Merge would replace its source.
            if (ProtectedYouTubeObservations is { Count: > 0 } guarded)
            {
                var byRecording = Items.ToLookup(item => item.TrackId);
                foreach (var entry in current)
                    if (entry.TrackId is { } recording && entry.ObservationId is { } id && guarded.Contains(id)
                        && byRecording[recording].Any(item => item.ObservationId != id || item.ExternalId != entry.ExternalId))
                        return false;
            }
            var local = current.Select(item => item.Identity).ToHashSet(StringComparer.Ordinal);
            return Previous is not null && Previous.All(item => local.Contains(item.Identity));
        }

        public PlaylistSyncBaseline CreateBaseline()
            => new(Acknowledged ?? Items, Snapshot.Revision)
            {
                OrderConflict = OrderConflict, YouTubeRecovery = YouTubeRecovery,
                YouTubeLocalOrder = YouTubeLocalOrder,
                ProtectedYouTubeObservations = ProtectedYouTubeObservations
            };
    }
}
