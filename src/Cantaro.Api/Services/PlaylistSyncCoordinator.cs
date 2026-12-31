using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator(
    ApplicationDbContext db,
    IEnumerable<IPlaylistSyncProvider> providers,
    IEnumerable<IPlaylistWriter> writers,
    TimeProvider clock,
    ILogger<PlaylistSyncCoordinator> logger,
    PlaylistSyncWakeup? wakeup = null,
    IServiceScopeFactory? scopeFactory = null)
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> ActiveLeases = new();
    private const string InterruptedWriteMessage = PlaylistSyncIssue.InterruptedWriteMessage;

    public async Task QueueAsync(int userId, Guid playlistId, string? service, CancellationToken ct)
    {
        var playlist = await RequirePlaylistAsync(userId, playlistId, ct);
        var now = clock.GetUtcNow();
        if (service is null)
        {
            var due = await db.ServicePlaylistMappings.Where(link => link.PlaylistId == playlistId && link.State == "active")
                .Select(link => (link.LastSyncStatus == "rate_limited" || link.LastSyncStatus == "quota_limited")
                    && link.NextAttemptAt > now ? link.NextAttemptAt : now).ToListAsync(ct);
            playlist.NextSyncAt = due.Min() ?? now;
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
                link.AutomaticAttempt = false;
                link.AttemptCount = 0;
                if (link.LastSyncStatus != "order_conflict")
                {
                    link.LastSyncStatus = "pending";
                    link.LastError = null;
                    link.LastSyncIssueCode = null;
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
        var (remote, capture) = await ReadInitialAsync(account, link.Service, link.ServicePlaylistId, ct);
        RequireComplete(remote);
        if (validatePreview is not null) await validatePreview(playlist, remote, ct);
        link.UserId = playlist.UserId;
        link.ExternalAccountId = account.ExpectedExternalAccountId!;
        var confirmedEntries = new HashSet<Guid>();
        var incoming = await ReadKnownTracksAsync(remote, link.Service, ct);
        incoming = await BindDestinationChoicesAsync(link, account, incoming, ct, confirmedEntries, youtubeRead: remote);
        var current = await ReadItemsAsync(playlist.Id, ct, link.Service);
        var previous = (await PlaylistReceiptStore.ReadAsync(db, link, ct))?.Items;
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
            link.AutomaticAttempt = false;
            link.State = "active";
            link.LastSyncStatus = "pending";
            link.LastError = null;
            link.LastSyncIssueCode = null;
            link.AttemptCount = 0;
            // SaveItems may have created entries for a moved remote copy.
            // Acknowledge only freshly validated membership in this mapping.
            var bound = await BindDestinationChoicesAsync(link, account, incoming, ct, youtubeRead: remote);
            await PlaylistReceiptStore.StageAsync(db, link, InitialBaseline(playlist, link, remote, previous, bound,
                retainRepeats: initialMode != "cantaro"), ct);
            playlist.SyncEnabled = true;
            playlist.NextSyncAt ??= clock.GetUtcNow().AddDays(1);
            await db.SaveChangesAsync(ct);
            await PublishInitialAsync(link, capture, remote, ct);
        }, ct);
    }

    private async Task<IReadOnlyList<LinkRead>> RunCoreAsync(Playlist playlist, string? service, bool readOnly, CancellationToken ct,
        bool createMissingLinks = true, bool automatic = false, Guid[]? requestedLinks = null)
    {
        var confirmedEntries = new HashSet<Guid>();
        var local = new PlaylistReadEntries(token => LoadForMergeAsync(playlist, token));
        var (reads, incomplete) = await ReadSelectedAsync(playlist, service, readOnly, confirmedEntries,
            automatic, requestedLinks, local, ct);
        // A manual batch for just the remaining links does not fulfill an
        // already scheduled check of the whole playlist.
        var updateSchedule = service is null && (requestedLinks is null || !incomplete || playlist.NextSyncAt is null);
        if (incomplete && reads.Count == 0)
        {
            // Provider failures retain independent retry deadlines.
            if (updateSchedule && !readOnly && playlist.SyncEnabled && !(playlist.NextSyncAt > clock.GetUtcNow()))
            {
                playlist.NextSyncAt = clock.GetUtcNow().AddDays(1);
                await db.SaveChangesAsync(ct);
            }
            return [];
        }

        // Merge and both destination plans share one ordered graph. Refresh it
        // only after a membership change or a resolver that changes the revision.
        var beforeMerge = playlist.SyncRevision;
        var entries = await local.GetAsync(ct);
        var mergingService = incomplete && reads.Count == 1 ? reads[0].Link.Service : service;
        var (protectedEntries, unresolvedAppend, otherLinks) = await MergeSelectedAsync(
            playlist, mergingService, reads, confirmedEntries, readOnly, entries, ct);
        if (readOnly) return reads;
        if (!incomplete && !unresolvedAppend && service is null && playlist.SyncEnabled && createMissingLinks)
            await CreateMissingLinksAsync(playlist, reads, ct, automatic: automatic);

        var loadedRevision = beforeMerge;
        foreach (var read in reads)
        {
            try
            {
                if (playlist.SyncRevision != loadedRevision)
                {
                    entries = await LoadForMergeAsync(playlist, ct);
                    loadedRevision = playlist.SyncRevision;
                }
                await ApplyChangesAsync(playlist, read, protectedEntries, entries, ct);
                await db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { RecordFailure(read.Link, ex, stage: "write"); await db.SaveChangesAsync(ct); }
            ProtectPendingEntries(read.Link, protectedEntries);
        }
        if (updateSchedule) playlist.NextSyncAt = playlist.SyncEnabled ? clock.GetUtcNow().AddDays(1) : null;
        // A cooldown can split Sync all into separate runs. Once Spotify is
        // readable, schedule one joint read to check its disputed recordings.
        // The retry itself stays scoped to the requested service.
        if (playlist.SyncEnabled && !playlist.AllowDuplicateTracks && !unresolvedAppend
            && reads is [{ Link: { Service: "spotify", SyncMode: "bidirectional", PendingWriteJson: null },
                RecordingIssue: PlaylistSyncIssue.RecordingConflict } spotify]
            && IsProviderCooldown(spotify.PreviousStatus) && spotify.Link.LastSyncStatus is "partial" or "pending"
            && otherLinks is [{ Service: "youtube", SyncMode: "bidirectional", PendingWriteJson: null } youtube])
        {
            var readyAt = new[] { spotify.Link.NextAttemptAt, youtube.NextAttemptAt }.Max();
            PlaylistSyncScheduler.ScheduleAfterChange(playlist, clock.GetUtcNow(), readyAt);
        }
        if (requestedLinks is not null && incomplete && playlist.SyncRevision != beforeMerge)
        {
            // If a deferred source imported an edit, only then wake copies
            // that already finished this manual request.
            var peers = await db.ServicePlaylistMappings.Where(link =>
                link.PlaylistId == playlist.Id && link.State == "active" && !requestedLinks.Contains(link.Id)
                && link.SyncMode != "import_only" && link.NextAttemptAt == null
                && (link.LastSyncStatus == "success" || link.LastSyncStatus == "partial")).ToListAsync(ct);
            foreach (var peer in peers)
            {
                peer.AutomaticAttempt = false;
                peer.NextAttemptAt = clock.GetUtcNow();
            }
        }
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
}
