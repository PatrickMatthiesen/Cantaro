using System.Security.Cryptography;
using System.Text.Json;
using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal sealed record YouTubeReconcileStep(
    PlatformAccountContext Account, string PlaylistId, string? VideoId, string[] BeforeItemIds)
{
    public string? ReturnedId { get; init; }
    public bool Rejected { get; init; }
    public int Position { get; init; }
    public string? BeforeSlots { get; init; }
    public string? AfterSlots { get; init; }

    public static YouTubeReconcileStep PrepareInsert(PlatformAccountContext account, string playlistId, string videoId,
        IReadOnlyList<YouTubeWritablePlaylistItem> current, int position)
        => new(account, playlistId, videoId, current.Where(item => item.VideoId == videoId).Select(item => item.Id).ToArray())
        {
            Position = position,
            BeforeSlots = Fingerprint(current)
        };

    // Both sides of a removal or move are known before sending it. Keep
    // the last confirmed insert ID when a move comes after an insertion.
    public static YouTubeReconcileStep PrepareEdit(PlatformAccountContext account, string playlistId,
        IReadOnlyList<YouTubeWritablePlaylistItem> current, int from, int? to, YouTubeReconcileStep? confirmed)
    {
        var after = current.ToList();
        after.RemoveAt(from);
        if (to is { } position) after.Insert(position, current[from]);
        var step = confirmed ?? new YouTubeReconcileStep(account, playlistId, null, []);
        return step with { BeforeSlots = Fingerprint(current), AfterSlots = Fingerprint(after) };
    }

    // Between two requests the list can match neither the starting list nor
    // the final target. Resume only from the exact step we attempted.
    public bool MatchesStep(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot,
        bool accepted = false)
    {
        if (BeforeSlots is null || Position < 0 || !InScope(link, account, snapshot)) return false;
        var slots = snapshot.Tracks.Select(item => new Slot(item.RemoteItemId!, item.IsAvailable ? item.ExternalId : null));
        if (AfterSlots is not null)
        {
            if (VideoId is not null && (ReturnedId is null || !HasInsertion(snapshot))) return false;
            var observed = Fingerprint(slots);
            return observed == AfterSlots || !accepted && observed == BeforeSlots;
        }
        if (VideoId is null) return false;
        if (!accepted && Rejected && ReturnedId is null && Position <= snapshot.Tracks.Count && Fingerprint(slots) == BeforeSlots)
            return true;
        return Position < snapshot.Tracks.Count && snapshot.Tracks[Position].ExternalId == VideoId
            && HasInsertion(snapshot) && Fingerprint(slots.Where((_, index) => index != Position)) == BeforeSlots;
    }

    // Only ignore readable additions outside both sides of our write. Removing
    // them must reproduce the exact step, including every surviving item ID.
    public HashSet<string>? IndependentAdditions(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistTrackWrite write, PlaylistRemoteSnapshot snapshot)
    {
        if (AfterSlots is null && ReturnedId is null || !InScope(link, account, snapshot)) return null;
        var known = write.Before.Concat(write.Target).ToHashSet(StringComparer.Ordinal);
        var additions = snapshot.Tracks.Where(item => item.IsAvailable && !known.Contains(item.ExternalId))
            .Select(item => item.RemoteItemId!).ToHashSet(StringComparer.Ordinal);
        if (additions.Count == 0) return null;
        var retained = snapshot.Tracks.Where(item => !additions.Contains(item.RemoteItemId!))
            .Select((item, index) => item with { Position = index }).ToArray();
        if (write.YouTubeAcceptedAt is not null
            && !retained.Where(item => item.IsAvailable).Select(item => item.ExternalId).SequenceEqual(write.Target))
            return null;
        return MatchesStep(link, account, snapshot with { Tracks = retained }, write.YouTubeAcceptedAt is not null)
            ? additions : null;
    }

    private sealed record Slot(string Id, string? VideoId);

    private static string Fingerprint(IEnumerable<YouTubeWritablePlaylistItem> items)
        => Fingerprint(items.Select(item => new Slot(item.Id, item.IsAvailable ? item.VideoId : null)));

    private static string Fingerprint(IEnumerable<Slot> slots)
        => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(slots)));

    private bool InScope(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
    {
        if (Account != account || string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
            || link.Service != "youtube" || link.ServicePlaylistId != PlaylistId
            || link.UserId != account.UserId || link.ConnectedServiceAccountId != account.ConnectedServiceAccountId
            || link.ExternalAccountId != account.ExpectedExternalAccountId || snapshot.CapturedAccount is null
            || !PlaylistAppendPlan.ValidSnapshot(link, account, snapshot)
            || VideoId is not null && PlaylistSyncCoordinator.IsOpaqueUnavailableId(VideoId) || BeforeItemIds is null)
            return false;

        return snapshot.Tracks.All(track => track.ReadScope is not { } scope || scope.UserId == account.UserId
            && scope.ConnectedServiceAccountId == account.ConnectedServiceAccountId
            && scope.ExternalAccountId == account.ExpectedExternalAccountId && scope.Service == link.Service
            && scope.ServicePlaylistId == PlaylistId);
    }

    private bool HasInsertion(PlaylistRemoteSnapshot snapshot)
    {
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
