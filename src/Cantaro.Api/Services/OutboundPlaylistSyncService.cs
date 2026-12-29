using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed class OutboundPlaylistSyncService(
    ApplicationDbContext dbContext,
    IEnumerable<IPlaylistWriter> writers,
    PlaylistSyncCoordinator coordinator)
{
    private const string PendingDestinationPrefix = "pending:";
    private static readonly string[] AwaitingStatuses =
        ["pending", "running", "rate_limited", "quota_limited", "reconnect_required", "error"];

    public async Task<string?> ValidateAsync(
        PlatformAccountContext account, string service, Guid playlistId, string? requestedDestinationId,
        CancellationToken cancellationToken)
    {
        var linked = await FindDestinationLinkAsync(account, service, playlistId,
            requestedDestinationId, cancellationToken);
        ThrowIfCooldown(linked, service);
        var writer = GetWriter(service);
        if (linked is null) await writer.ValidateCreationAsync(account, cancellationToken);
        else await writer.ValidateDestinationAsync(account, linked.ServicePlaylistId, cancellationToken);
        return linked?.ServicePlaylistId;
    }

    public async Task<Guid> SyncAsync(
        PlatformAccountContext account, string service, Guid playlistId, string? requestedDestinationId,
        CancellationToken cancellationToken)
    {
        var linked = await PrepareJobExportAsync(account, service, playlistId, requestedDestinationId, cancellationToken);
        ThrowIfCooldown(linked, service);
        await StartLinkedJobAsync(linked, recordLink: null, cancellationToken);
        var outcome = await FindJobLinkAsync(account, service, linked.Id, playlistId, linked.ServicePlaylistId, cancellationToken);
        ThrowIfCooldown(outcome, service);
        if (outcome?.LastSyncStatus == "reconnect_required")
            throw new PlatformReconnectRequiredException(outcome.LastError ?? "Reconnect the provider to resume.");
        if (IsAwaitingSync(outcome))
            throw new PlatformApiException("sync_in_progress", "The linked playlist is still syncing.", 409,
                TimeSpan.FromSeconds(1));
        RequireSyncSuccess(outcome);
        return playlistId;
    }

    internal Task<ServicePlaylistMapping?> FindJobLinkAsync(
        PlatformAccountContext account, string service, Guid? mappingId, Guid? playlistId,
        string? remoteId, CancellationToken ct)
        => JobLinks(account, service, mappingId, playlistId, remoteId).SingleOrDefaultAsync(ct);

    internal Task<bool> IsJobWaitingForSchedulerAsync(
        PlatformAccountContext account, string service, Guid mappingId, Guid? playlistId,
        string? remoteId, string incompatibleMode, CancellationToken ct)
        => JobLinks(account, service, mappingId, playlistId, remoteId).AnyAsync(link =>
            link.SyncMode != incompatibleMode && link.State == "active" && link.NextAttemptAt != null
            && !link.AutomaticAttempt && AwaitingStatuses.Contains(link.LastSyncStatus!), ct);

    private IQueryable<ServicePlaylistMapping> JobLinks(
        PlatformAccountContext account, string service, Guid? mappingId, Guid? playlistId, string? remoteId)
        => dbContext.ServicePlaylistMappings.AsNoTracking().Where(link =>
            link.UserId == account.UserId && link.ConnectedServiceAccountId == account.ConnectedServiceAccountId
            && link.ExternalAccountId == account.ExpectedExternalAccountId && link.Service == service
            && (mappingId == null || link.Id == mappingId)
            && (playlistId == null || link.PlaylistId == playlistId)
            && (remoteId == null || link.ServicePlaylistId == remoteId)
            && (mappingId != null || link.State == "active"));

    internal async Task<ServicePlaylistMapping> PrepareJobExportAsync(
        PlatformAccountContext account, string service, Guid playlistId, string? destinationId, CancellationToken ct)
    {
        var link = await FindDestinationLinkAsync(account, service, playlistId, destinationId, ct);
        if (link is not null) return link;

        await coordinator.CreateLinkAsync(account, playlistId, service, ct);
        return await FindDestinationLinkAsync(account, service, playlistId, destinationId, ct)
            ?? throw new PlatformApiException("playlist_sync_failed", "The linked playlist is unavailable.", 409);
    }

    internal async Task StartLinkedJobAsync(
        ServicePlaylistMapping link, Action? recordLink, CancellationToken ct, bool continuationOnly = false)
    {
        var scheduled = false;
        await coordinator.WithPlaylistLeaseAsync(link.UserId, link.PlaylistId, async token =>
        {
            var account = new PlatformAccountContext(link.UserId, link.ConnectedServiceAccountId, link.ExternalAccountId);
            var current = await FindJobLinkAsync(account, link.Service, link.Id, link.PlaylistId, link.ServicePlaylistId, token);
            if (current is not { State: "active" } || current.SyncMode != link.SyncMode)
                throw new PlatformApiException("playlist_link_unavailable", "Review this platform link before syncing it.", 409);

            var awaiting = IsAwaitingSync(current);
            var takeOver = awaiting && current.AutomaticAttempt;
            // A scheduler may have advanced the link since the worker read its checkpoint.
            if (continuationOnly && !takeOver) return;

            // Save the job checkpoint with the queued link so a restarted worker can
            // observe the result without resetting attempts or matching progress.
            recordLink?.Invoke();
            if (awaiting)
            {
                if (takeOver)
                {
                    // Change only who requested the continuation. Its evidence and deadline
                    // still belong to the same attempt.
                    var tracked = dbContext.ServicePlaylistMappings.Local.FindEntry(current.Id)?.Entity
                        ?? dbContext.ServicePlaylistMappings.Attach(current).Entity;
                    var automatic = dbContext.Entry(tracked).Property(item => item.AutomaticAttempt);
                    automatic.CurrentValue = false;
                    automatic.IsModified = true;
                }
                await dbContext.SaveChangesAsync(token);
            }
            else
                await coordinator.QueueAsync(link.UserId, link.PlaylistId, link.Service, token);
            scheduled = true;
        }, ct);
        if (!scheduled) return;

        // The scheduled entry point rechecks the due time under its lease. It also
        // avoids a second provider read if the background scheduler finished first.
        dbContext.ChangeTracker.Clear();
        try { await coordinator.RunScheduledLinkAsync(link.UserId, link.PlaylistId, link.Id, automaticEnabled: false, ct); }
        catch (PlatformApiException ex) when (ex.Code == "sync_in_progress") { }
    }

    internal static bool IsAwaitingSync(ServicePlaylistMapping? link)
        => link is { State: "active", NextAttemptAt: not null, LastSyncStatus: { } status }
            && AwaitingStatuses.Contains(status);

    internal static ServicePlaylistMapping RequireSyncSuccess(ServicePlaylistMapping? link)
    {
        if (link is { State: "missing", InitialMode: null })
            throw new PlatformApiException("playlist_sync_failed", PlaylistSyncIssue.MissingPlaylistMessage, 409);
        if (link is not { State: "active" })
            throw new PlatformApiException("playlist_sync_failed",
                link?.LastError ?? "The linked playlist is unavailable. Review its connection before retrying.", 409);
        if (link.LastSyncStatus == "partial")
        {
            var review = PlaylistSyncIssue.PartialJobMessage(link.LastSyncIssueCode);
            if (review is not null || link.UnresolvedCount <= 0)
                throw new PlatformApiException("playlist_review_required",
                    review ?? "Open the playlist in Cantaro to review the changes that didn't sync.", 409);
            var count = link.UnresolvedCount == 1 ? "One song needs a match." : $"{link.UnresolvedCount} songs need a match.";
            throw new PlatformApiException("unmatched_tracks", $"{count} Open the playlist in Cantaro to review matches.", 422);
        }
        if (link.LastSyncStatus == "order_conflict")
            throw new PlatformApiException("order_conflict",
                link.LastError ?? "Choose a playlist order before syncing this copy.", 409);
        if (link.LastSyncStatus == "error")
            throw new PlatformApiException("playlist_sync_failed", PlaylistSyncIssue.FailedJobMessage(link), 409);
        if (link.LastSyncStatus != "success")
            throw new PlatformApiException("playlist_sync_failed",
                link.LastError ?? "The linked playlist did not finish syncing. Review its status before retrying.", 409);
        return link;
    }

    private IPlaylistWriter GetWriter(string service) => writers.SingleOrDefault(writer => writer.PlatformId == service)
        ?? throw new PlatformApiException("unsupported_destination", "This platform does not support outbound sync.", 400);

    private static void ThrowIfCooldown(ServicePlaylistMapping? mapping, string service)
    {
        if (mapping?.LastSyncStatus is not ("rate_limited" or "quota_limited")
            || mapping.NextAttemptAt is not { } nextAttemptAt
            || nextAttemptAt <= DateTimeOffset.UtcNow)
            return;
        var retryAfter = nextAttemptAt - DateTimeOffset.UtcNow;
        var quotaExceeded = mapping.LastSyncStatus == "quota_limited";
        throw new PlatformApiException(
            quotaExceeded ? "spotify_quota_exceeded" : $"{service}_rate_limited",
            quotaExceeded ? "Spotify's development quota is temporarily exhausted. Try again later."
                : $"{service} is rate limiting requests. Try again later.",
            StatusCodes.Status429TooManyRequests,
            retryAfter);
    }

    private async Task<ServicePlaylistMapping?> FindDestinationLinkAsync(
        PlatformAccountContext account, string service, Guid playlistId, string? requestedDestinationId,
        CancellationToken ct)
    {
        var playlist = await dbContext.Playlists.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == playlistId && item.UserId == account.UserId, ct)
            ?? throw new PlatformApiException("playlist_not_found", "Cantaro playlist not found.", 404);
        var connected = await dbContext.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == account.ConnectedServiceAccountId && item.UserId == account.UserId
            && item.Service == service
            && account.ExpectedExternalAccountId != null
            && item.ExternalAccountId == account.ExpectedExternalAccountId, ct);
        if (connected is null)
            throw new PlatformApiException("account_changed",
                "Reconnect the original destination account before syncing.", 409);
        ProviderReconnectState.RequireUsable(connected);

        var links = await dbContext.ServicePlaylistMappings.AsNoTracking().Where(item =>
            item.PlaylistId == playlistId && item.UserId == account.UserId && item.Service == service
            && item.ExternalAccountId == account.ExpectedExternalAccountId && item.State != "unlinked").ToListAsync(ct);
        if (links.Count > 1)
            throw new PlatformApiException("playlist_link_conflict", "Review this playlist's platform links before syncing.", 409);
        var mapping = links.SingleOrDefault();
        if (mapping is { State: "missing", InitialMode: null }
            && mapping.ConnectedServiceAccountId == account.ConnectedServiceAccountId)
            throw new PlatformApiException("playlist_link_unavailable", PlaylistSyncIssue.MissingPlaylistMessage, 409);
        if (mapping is { SyncMode: "import_only" } || (mapping is null && playlist.ImportedFromService == service))
            throw new PlatformApiException("import_only_source",
                $"This playlist came from {service}. Refresh it from {service}; use a Cantaro playlist to sync changes out.", 409);
        if (mapping is not null && (mapping.State != "active"
            || mapping.ConnectedServiceAccountId != account.ConnectedServiceAccountId
            || mapping.ServicePlaylistId.StartsWith(PendingDestinationPrefix, StringComparison.Ordinal)))
            throw new PlatformApiException("playlist_link_unavailable",
                "Review this platform link before syncing it.", 409);
        if (!string.IsNullOrWhiteSpace(requestedDestinationId)
            && (mapping is null || !string.Equals(mapping.ServicePlaylistId, requestedDestinationId, StringComparison.Ordinal)))
            throw new PlatformApiException("unlinked_destination",
                "Cantaro can sync only to the playlist already linked to this source.", 409);
        return mapping;
    }
}
