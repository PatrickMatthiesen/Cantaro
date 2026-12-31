using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    internal async Task ResolveOrderAsync(int userId, Guid playlistId, Guid mappingId, string use, CancellationToken ct,
        string? previewToken = null)
    {
        await WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            if (use is not ("cantaro" or "platform"))
                throw new PlatformApiException("invalid_order", "Choose which playlist order to keep.", 400);
            var link = await db.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleOrDefaultAsync(item => item.Id == mappingId
                && item.PlaylistId == playlistId && item.UserId == userId && item.State == "active", token)
                ?? throw new PlatformApiException("link_not_found", "Playlist link not found.", 404);
            if (link.LastSyncStatus != "order_conflict" && PlaylistReceiptStore.Header(link)?.OrderConflict != true)
                throw new PlatformApiException("order_already_resolved", "This playlist no longer has an order conflict.", 409);
            // A queued refresh retains the conflict and may still have the
            // same comparison token in another open tab.
            if (previewToken is not null && (link.LastSyncStatus != "order_conflict"
                || link.NextAttemptAt is not null || link.PendingWriteJson is not null))
                throw PlaylistOrderComparison.Changed();
            var confirmedEntries = new HashSet<Guid>();
            var read = await ReadLinkAsync(playlist, link, link.LastSyncStatus, confirmedEntries, token,
                orderPreviewToken: previewToken);
            if (read.AmbiguousWrite)
                throw new PlatformApiException("interrupted_playlist_write",
                    InterruptedWriteMessage, 409);
            if (read.DeferSpotifyOrder)
                throw new PlatformApiException("spotify_order_verification_pending",
                    "Some Spotify tracks still need verification. Wait for verification to finish, then try again.", 409);
            var current = await ReadItemsAsync(playlistId, token, link.Service);
            if (!read.HasRecoveryMembership(current))
                throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);
            var (protectedEntries, unresolvedAppend, otherLinks) = await ReadProtectionAsync(playlist, [read], current, token);
            confirmedEntries.UnionWith(protectedEntries);
            var reserved = DeferredSiblings([read], current);
            confirmedEntries.UnionWith(reserved);
            reserved.UnionWith(protectedEntries);
            current = PreserveEntries(current, reserved);
            var merged = link.SyncMode == "from_cantaro" ? current
                : read.MergeMembership(current, protectedEntries, playlist.AllowDuplicateTracks, resolvingOrder: true).Items;
            if (use == "platform")
                merged = PlaylistSyncMerge.UseRemoteOrder(merged,
                    read.YouTubeRecovery == YouTubeRecoveryMode.None ? read.Items : read.Acknowledged!,
                    playlist.AllowDuplicateTracks,
                    confirmedYouTubeOccurrences: read.ConfirmedYouTubeOccurrences);
            await PersistAtomicallyAsync(async () =>
            {
                if (previewToken is not null)
                {
                    // Matching workers can change entry identities without taking
                    // the sync lease. Lock the revision through this transaction,
                    // even if keeping Cantaro's order won't move any local rows.
                    var scope = db.Playlists.Where(row => row.Id == playlist.Id && row.UserId == userId
                        && row.SyncRevision == playlist.SyncRevision && row.SyncLeaseId == playlist.SyncLeaseId);
                    var currentRevision = db.Database.IsRelational()
                        ? await scope.ExecuteUpdateAsync(set => set.SetProperty(row => row.SyncRevision, row => row.SyncRevision), token) == 1
                        : await scope.AnyAsync(token);
                    if (!currentRevision || (await PlaylistOrderComparison.LoadAsync(db, link,
                            read.SourceGeneration, token))?.PreviewToken != previewToken)
                        throw PlaylistOrderComparison.Changed();
                }
                await SaveMergedItemsAsync(playlist, merged, confirmedEntries, [read], unresolvedAppend ? [] : otherLinks, token);
                read.OrderConflict = false;
                read.YouTubeLocalOrder = use == "platform" && read.YouTubeLocalOrder is not null
                    ? GetYouTubeLocalOrder(merged, read.Acknowledged!) : null;
                var baseline = read.CreateBaseline();
                if (baseline.YouTubeRecovery != YouTubeRecoveryMode.None)
                    baseline = baseline with
                    {
                        YouTubeRecovery = use == "cantaro" ? YouTubeRecoveryMode.AllowReorder : YouTubeRecoveryMode.KeepOrder
                    };
                await PlaylistReceiptStore.StageAsync(db, link, baseline, token);
                link.PendingWriteJson = null;
                ObserveRemoteName(playlist, link, read.Snapshot.Name);
                link.LastSyncStatus = "pending";
                link.AutomaticAttempt = false;
                link.LastError = null;
                link.LastSyncIssueCode = null;
                link.NextAttemptAt = clock.GetUtcNow();
                await db.SaveChangesAsync(token);
            }, token);
        }, ct);
        wakeup?.Signal();
    }

    private static string[] GetYouTubeLocalOrder(IEnumerable<PlaylistSyncItem> current,
        IReadOnlyList<PlaylistSyncItem> acknowledged)
    {
        var videos = acknowledged.Where(item => item.ExternalId is not null).DistinctBy(item => item.Identity)
            .ToDictionary(item => item.Identity, item => item.ExternalId!, StringComparer.Ordinal);
        return current.Select(item => videos.GetValueOrDefault(item.Identity)).OfType<string>()
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string[] CaptureYouTubeLocalOrder(IEnumerable<PlaylistSyncItem> current,
        IReadOnlyList<PlaylistSyncItem> acknowledged, string[]? previous, IReadOnlyList<PlaylistSyncItem> unavailable)
    {
        var order = GetYouTubeLocalOrder(current, acknowledged);
        if (previous is null || unavailable.Count == 0) return order;

        // A move involving an unavailable video hasn't been acknowledged.
        // Keep its old slot among survivors until it can participate again.
        var retained = previous.Intersect(order, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var deferred = unavailable.Select(item => item.ExternalId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var readable = new Queue<string>(order.Where(id => retained.Contains(id) && !deferred.Contains(id)));
        var survivors = new Queue<string>(previous.Distinct(StringComparer.Ordinal).Where(retained.Contains)
            .Select(id => deferred.Contains(id) ? id : readable.Dequeue()));
        return order.Select(id => retained.Contains(id) ? survivors.Dequeue() : id).ToArray();
    }
}
