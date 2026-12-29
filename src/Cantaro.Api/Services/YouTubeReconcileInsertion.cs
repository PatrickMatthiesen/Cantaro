using System.Security.Cryptography;
using System.Text.Json;
using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal sealed record YouTubeReconcileInsertion(
    PlatformAccountContext Account, string PlaylistId, string VideoId, string[] BeforeItemIds)
{
    public string? ReturnedId { get; init; }
    public bool Rejected { get; init; }
    public int Position { get; init; }
    public string? BeforeSlots { get; init; }

    public static YouTubeReconcileInsertion Prepare(PlatformAccountContext account, string playlistId, string videoId,
        IReadOnlyList<YouTubeWritablePlaylistItem> current, int position)
        => new(account, playlistId, videoId, current.Where(item => item.VideoId == videoId).Select(item => item.Id).ToArray())
        {
            Position = position,
            BeforeSlots = Fingerprint(current.Select(item => new Slot(item.Id, item.IsAvailable ? item.VideoId : null)))
        };

    // Between two requests the list can match neither the starting list nor
    // the final target. Resume only from the exact step we attempted.
    public bool MatchesStep(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
    {
        if (BeforeSlots is null || Position < 0 || !InScope(link, account, snapshot)) return false;
        var slots = snapshot.Tracks.Select(item => new Slot(item.RemoteItemId!, item.IsAvailable ? item.ExternalId : null));
        if (Rejected && ReturnedId is null && Position <= snapshot.Tracks.Count && Fingerprint(slots) == BeforeSlots)
            return true;
        return Position < snapshot.Tracks.Count && snapshot.Tracks[Position].ExternalId == VideoId
            && IsVisible(link, account, snapshot) && Fingerprint(slots.Where((_, index) => index != Position)) == BeforeSlots;
    }

    private sealed record Slot(string Id, string? VideoId);

    private static string Fingerprint(IEnumerable<Slot> slots)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(slots)));

    private bool InScope(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
    {
        if (Account != account || string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
            || link.Service != "youtube" || link.ServicePlaylistId != PlaylistId
            || link.UserId != account.UserId || link.ConnectedServiceAccountId != account.ConnectedServiceAccountId
            || link.ExternalAccountId != account.ExpectedExternalAccountId || snapshot.CapturedAccount is null
            || !PlaylistAppendPlan.ValidSnapshot(link, account, snapshot)
            || PlaylistSyncCoordinator.IsOpaqueUnavailableId(VideoId) || BeforeItemIds is null)
            return false;

        return snapshot.Tracks.All(track => track.ReadScope is not { } scope || scope.UserId == account.UserId
            && scope.ConnectedServiceAccountId == account.ConnectedServiceAccountId
            && scope.ExternalAccountId == account.ExpectedExternalAccountId && scope.Service == link.Service
            && scope.ServicePlaylistId == PlaylistId);
    }

    public bool IsVisible(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
    {
        if (!InScope(link, account, snapshot)) return false;
        var priorIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in BeforeItemIds)
            if (!PlaylistSyncCoordinator.IsStableYouTubeItemId(id) || !priorIds.Add(id)) return false;

        // Every earlier occurrence must survive with the same identity. A replacement
        // or more than one new occurrence leaves the outcome ambiguous.
        string? visibleId = null;
        foreach (var track in snapshot.Tracks)
        {
            if (track.ExternalId != VideoId || priorIds.Remove(track.RemoteItemId!)) continue;
            if (visibleId is not null) return false;
            visibleId = track.RemoteItemId;
        }
        return priorIds.Count == 0 && visibleId is not null && (ReturnedId is null || ReturnedId == visibleId);
    }
}
