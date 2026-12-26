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
}
