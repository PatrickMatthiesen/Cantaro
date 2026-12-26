using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    public Task ResolveOrderAsync(int userId, Guid playlistId, Guid mappingId, string use, CancellationToken ct)
        => WithLeaseAsync(userId, playlistId, async (playlist, token) =>
        {
            if (use is not ("cantaro" or "platform"))
                throw new PlatformApiException("invalid_order", "Choose which playlist order to keep.", 400);
            var link = await db.ServicePlaylistMappings.Include(item => item.ConnectedServiceAccount).SingleOrDefaultAsync(item => item.Id == mappingId
                && item.PlaylistId == playlistId && item.UserId == userId && item.State == "active", token)
                ?? throw new PlatformApiException("link_not_found", "Playlist link not found.", 404);
            if (link.LastSyncStatus != "order_conflict" && PlaylistSyncBaseline.Parse(link.BaselineJson)?.OrderConflict != true)
                throw new PlatformApiException("order_already_resolved", "This playlist no longer has an order conflict.", 409);
            var confirmedEntries = new HashSet<Guid>();
            var read = await ReadLinkAsync(playlist, link, link.LastSyncStatus, confirmedEntries, token);
            if (read.AmbiguousWrite)
                throw new PlatformApiException("interrupted_playlist_write",
                    InterruptedWriteMessage, 409);
            if (read.DeferSpotifyOrder)
                throw new PlatformApiException("spotify_order_verification_pending",
                    "Some Spotify tracks still need verification. Wait for verification to finish, then try again.", 409);
            var current = await ReadItemsAsync(playlistId, token, link.Service);
            if (!read.HasRecoveryMembership(current))
                throw new PlatformApiException("interrupted_playlist_write", InterruptedWriteMessage, 409);
            var merged = link.SyncMode == "from_cantaro" ? current
                : PlaylistSyncMerge.Merge(current, read.Previous, read.Items, playlist.AllowDuplicateTracks,
                    read.Acknowledged, orderConflict: true, positioned: read.Positioned,
                    confirmedYouTubeOccurrences: read.ConfirmedYouTubeOccurrences).Items;
            if (use == "platform")
                merged = PlaylistSyncMerge.UseRemoteOrder(merged,
                    read.YouTubeRecovery == YouTubeRecoveryMode.None ? read.Items : read.Acknowledged!,
                    playlist.AllowDuplicateTracks,
                    confirmedYouTubeOccurrences: read.ConfirmedYouTubeOccurrences);
            await PersistAtomicallyAsync(async () =>
            {
                await SaveItemsAsync(playlist, merged, token, confirmedEntries);
                read.OrderConflict = false;
                read.YouTubeLocalOrder = use == "platform" && read.YouTubeLocalOrder is not null
                    ? GetYouTubeLocalOrder(merged, read.Acknowledged!) : null;
                var baseline = read.CreateBaseline();
                if (baseline.YouTubeRecovery != YouTubeRecoveryMode.None)
                    baseline = baseline with
                    {
                        YouTubeRecovery = use == "cantaro" ? YouTubeRecoveryMode.AllowReorder : YouTubeRecoveryMode.KeepOrder
                    };
                link.BaselineJson = baseline.Serialize();
                link.PendingWriteJson = null;
                ObserveRemoteName(playlist, link, read.Snapshot.Name);
                link.LastSyncStatus = "pending";
                link.LastError = null;
                link.NextAttemptAt = clock.GetUtcNow();
                await db.SaveChangesAsync(token);
            }, token);
        }, ct);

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
