using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    public async Task<Guid> ImportAsync(PlatformAccountContext account, string service, string remoteId, CancellationToken ct)
    {
        var connected = await db.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == account.ConnectedServiceAccountId
            && item.UserId == account.UserId && item.Service == service, ct)
            ?? throw new PlatformApiException("account_changed", "Reconnect the original platform account before importing.", 409);
        if (account.ExpectedExternalAccountId is { } expected && connected.ExternalAccountId != expected)
            throw new PlatformApiException("account_changed", "The connected platform account changed.", 409);
        ProviderReconnectState.RequireUsable(connected);
        var pinned = account with { ExpectedExternalAccountId = connected.ExternalAccountId };
        var existing = await db.ServicePlaylistMappings.AsNoTracking().SingleOrDefaultAsync(link => link.Service == service
            && link.ServicePlaylistId == remoteId && link.UserId == account.UserId && link.ExternalAccountId == connected.ExternalAccountId
            && link.State != "unlinked", ct);
        if (existing is not null)
        {
            await WithLeaseAsync(account.UserId, existing.PlaylistId, async (playlist, token) =>
            {
                var link = await db.ServicePlaylistMappings.SingleOrDefaultAsync(item => item.Id == existing.Id
                    && item.ConnectedServiceAccountId == connected.Id && item.ExternalAccountId == connected.ExternalAccountId
                    && item.ServicePlaylistId == remoteId, token);
                if (link is null || link.State == "unlinked")
                    throw new PlatformApiException("link_removed",
                        "This playlist link is no longer available. Attach it explicitly to resume syncing.", 409);
                if (link.State == "missing")
                    throw new PlatformApiException("playlist_unavailable",
                        "This playlist is already linked. Open it in Cantaro and choose Check and sync.", 409);
                if (link.State != "active")
                    throw new PlatformApiException("playlist_link_unavailable",
                        "Review this platform link before syncing it.", 409);
                await RequireAccountAsync(playlist, link, token);
                await QueueAsync(account.UserId, playlist.Id, service, token);
            }, ct);
            wakeup?.Signal();
            return existing.PlaylistId;
        }

        if (await db.ServicePlaylistMappings.AnyAsync(link => link.Service == service && link.ServicePlaylistId == remoteId
            && link.UserId == account.UserId && link.ExternalAccountId == connected.ExternalAccountId && link.State == "unlinked", ct))
            throw new PlatformApiException("link_removed", "This playlist was unlinked. Attach it to the intended Cantaro playlist to resume syncing.", 409);

        var mappingId = Guid.NewGuid();
        var (snapshot, capture) = await ReadInitialAsync(pinned, service, remoteId, ct, mappingId);
        RequireComplete(snapshot);
        var incoming = await ReadKnownTracksAsync(snapshot, service, ct);
        var now = clock.GetUtcNow();
        var playlist = new Playlist
        {
            Id = Guid.NewGuid(), UserId = account.UserId, Name = snapshot.Name, ImportedFromService = service,
            CreatedAt = now, UpdatedAt = now, SyncEnabled = true, NextSyncAt = now
        };
        var mapping = new ServicePlaylistMapping
        {
            Id = mappingId, PlaylistId = playlist.Id, UserId = account.UserId,
            ConnectedServiceAccountId = connected.Id, ExternalAccountId = connected.ExternalAccountId,
            Service = service, ServicePlaylistId = remoteId, SyncMode = "bidirectional", State = "active",
            ArtworkUrl = snapshot.ArtworkUrl,
            BaselineName = snapshot.Name,
            LastSyncedAt = now, LastSyncStatus = "success"
        };
        var baseline = InitialBaseline(playlist, mapping, snapshot, null, incoming, retainRepeats: true);
        if (service == "spotify" && snapshot.UnavailableItemCount > 0 || baseline.PreserveRepeatedItems == true)
        {
            mapping.LastSyncStatus = "partial";
            mapping.LastSyncIssueCode = service == "spotify" && snapshot.UnavailableItemCount > 0
                ? PlaylistSyncIssue.UnavailableItems : PlaylistSyncIssue.RepeatedItems;
        }
        await PersistAtomicallyAsync(async () =>
        {
            db.Playlists.Add(playlist);
            db.ServicePlaylistMappings.Add(mapping);
            await db.SaveChangesAsync(ct);
            await SaveItemsAsync(playlist, incoming, ct);
            await db.SaveChangesAsync(ct);
            await PublishInitialAsync(mapping, capture, snapshot, ct);
            await PlaylistReceiptStore.StageAsync(db, mapping, baseline, ct);
            await db.SaveChangesAsync(ct);
        }, ct);
        wakeup?.Signal();
        return playlist.Id;
    }

    private static PlaylistSyncBaseline InitialBaseline(Playlist playlist, ServicePlaylistMapping link,
        PlaylistRemoteSnapshot snapshot, List<PlaylistSyncItem>? previous, List<PlaylistSyncItem> incoming,
        bool retainRepeats)
    {
        var members = DeferUnavailableMembership(link, snapshot, previous, incoming).Acknowledged;
        var repeats = !playlist.AllowDuplicateTracks && members.DistinctBy(item => item.Identity).Count() < members.Count;
        return new(members, snapshot.Revision)
        {
            PreserveRepeatedItems = retainRepeats && repeats,
            ReplaceReviewedRepeats = !retainRepeats && repeats
        };
    }

    public Task CreateLinkAsync(int userId, Guid playlistId, string service, CancellationToken ct)
        => CreateLinkCoreAsync(userId, playlistId, service, _ => Task.CompletedTask,
            reviewedCreate: false, ct: ct);

    public Task CreateLinkAsync(PlatformAccountContext account, Guid playlistId, string service, CancellationToken ct)
        => CreateLinkCoreAsync(account.UserId, playlistId, service, _ => Task.CompletedTask,
            reviewedCreate: false, ct: ct, expectedAccount: account);

    public Task CreateLinkAsync(int userId, Guid playlistId, string service,
        Func<CancellationToken, Task> validateBeforeCreate, CancellationToken ct)
        => CreateLinkCoreAsync(userId, playlistId, service, validateBeforeCreate,
            reviewedCreate: true, ct: ct);

    private async Task CreateLinkCoreAsync(int userId, Guid playlistId, string service,
        Func<CancellationToken, Task> validateBeforeCreate, bool reviewedCreate, CancellationToken ct,
        PlatformAccountContext? expectedAccount = null)
    {
        await WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            if (service is not ("youtube" or "spotify")) throw new PlatformApiException("invalid_platform", "Choose YouTube or Spotify.", 400);
            var connected = await db.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(account => account.UserId == userId
                && account.Service == service, token);
            if (expectedAccount is not null && (connected is null || connected.Id != expectedAccount.ConnectedServiceAccountId
                || connected.ExternalAccountId != expectedAccount.ExpectedExternalAccountId))
                throw new PlatformApiException("account_changed", "The connected platform account changed.", 409);
            if (connected is null) throw new PlatformApiException("account_not_connected", "Connect this platform before creating its playlist.", 409);
            ProviderReconnectState.RequireUsable(connected);
            var current = await db.ServicePlaylistMappings.FirstOrDefaultAsync(link =>
                link.PlaylistId == playlistId && link.Service == service && link.State != "unlinked"
                && link.ConnectedServiceAccountId == connected.Id
                && (link.ExternalAccountId == connected.ExternalAccountId || link.ExternalAccountId == ""), token);
            if (current?.State == "active")
            {
                await QueueAsync(userId, playlistId, service, token);
                return;
            }
            if (current is not null && !IsUnwrittenCreation(current))
                throw new PlatformApiException("playlist_creation_unavailable",
                    current.LastError ?? "Review the existing platform link before creating a new copy.", 409);
            if (current is not null) RequireNoLinkBackoff([current]);
            await validateBeforeCreate(token);
            if (current is not null)
            {
                db.ServicePlaylistMappings.Remove(current);
                await db.SaveChangesAsync(token);
            }
            var reads = new List<LinkRead>();
            await CreateMissingLinksAsync(playlist, reads, token, service,
                skipDuplicateNameCheck: reviewedCreate, ignoreUnlinked: true,
                expectedAccount: new(userId, connected.Id, connected.ExternalAccountId));
            if (reads.Count == 0)
            {
                var existing = await db.ServicePlaylistMappings.FirstOrDefaultAsync(link => link.PlaylistId == playlistId
                    && link.Service == service && link.State != "unlinked"
                    && link.ConnectedServiceAccountId == connected.Id && link.ExternalAccountId == connected.ExternalAccountId, token);
                if (existing is { State: "active", LastSyncStatus: "pending", LastSyncIssueCode: PlaylistSyncIssue.AwaitingPlaylist,
                    NextAttemptAt: not null }) return;
                if (existing is { State: "creation_failed" or "active" }) RequireNoLinkBackoff([existing]);
                throw new PlatformApiException("playlist_creation_unavailable", existing?.LastError
                    ?? "The platform playlist could not be created. Check the connection or attach an existing playlist.", 409);
            }
            foreach (var read in reads)
            {
                read.Link.NextAttemptAt = clock.GetUtcNow();
                read.Link.LastSyncStatus = "pending";
            }
            await db.SaveChangesAsync(token);
        }, ct);
        wakeup?.Signal();
    }
}
