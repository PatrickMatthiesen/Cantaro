using System.Security.Cryptography;
using System.Text.Json;
using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal sealed record YouTubeReconcileStep(
    PlatformAccountContext Account, string PlaylistId, string[] BeforeItemIds, string BeforeSlots)
{
    public string? VideoId { get; init; }
    public string? ReturnedId { get; init; }
    public bool Rejected { get; init; }
    public int Position { get; init; }
    public string? AfterSlots { get; init; }

    private static YouTubeReconcileStep Before(PlatformAccountContext account, string playlistId,
        IReadOnlyList<YouTubeWritablePlaylistItem> current)
        => new(account, playlistId, current.Select(item => item.Id).ToArray(), Fingerprint(current));

    public static YouTubeReconcileStep PrepareInsert(PlatformAccountContext account, string playlistId, string videoId,
        IReadOnlyList<YouTubeWritablePlaylistItem> current, int position)
        => Before(account, playlistId, current) with { VideoId = videoId, Position = position };

    // Both sides of a removal or move are known before sending it. The
    // current list includes the IDs returned by all previous insertions.
    public static YouTubeReconcileStep PrepareEdit(PlatformAccountContext account, string playlistId,
        IReadOnlyList<YouTubeWritablePlaylistItem> current, int from, int? to)
    {
        var after = current.ToList();
        after.RemoveAt(from);
        if (to is { } position) after.Insert(position, current[from]);
        return Before(account, playlistId, current) with { AfterSlots = Fingerprint(after) };
    }

    public bool MatchesBefore(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot)
    {
        if (!InScope(link, account, snapshot) || snapshot.Tracks.Count < BeforeItemIds.Length
            || ReturnedId is not null && snapshot.Tracks.Any(item => item.RemoteItemId == ReturnedId)) return false;
        var slots = Slots(snapshot);
        if (snapshot.Tracks.Count > BeforeItemIds.Length)
        {
            // A phone can add a song while the last accepted edit is still
            // invisible. Keep waiting only if the entire prior step survives.
            var known = BeforeItemIds.ToHashSet(StringComparer.Ordinal);
            slots = slots.Where(slot => known.Contains(slot.Id));
        }
        return Fingerprint(slots) == BeforeSlots;
    }

    // Between two requests the list can match neither the starting list nor
    // the final target. Resume only from the exact step we attempted.
    public bool MatchesStep(ServicePlaylistMapping link, PlatformAccountContext account, PlaylistRemoteSnapshot snapshot,
        bool accepted = false)
    {
        if (!InScope(link, account, snapshot)) return false;
        var slots = Slots(snapshot);
        if (AfterSlots is not null)
        {
            var observed = Fingerprint(slots);
            return observed == AfterSlots || !accepted && observed == BeforeSlots;
        }
        if (VideoId is null || Position < 0) return false;
        if (!accepted && Rejected && ReturnedId is null && Position <= snapshot.Tracks.Count && Fingerprint(slots) == BeforeSlots)
            return true;
        if (Position >= snapshot.Tracks.Count) return false;
        var inserted = snapshot.Tracks[Position];
        return inserted.IsAvailable && inserted.ExternalId == VideoId
            && (ReturnedId is null || inserted.RemoteItemId == ReturnedId)
            && Fingerprint(slots.Where((_, index) => index != Position)) == BeforeSlots;
    }

    // An extra occurrence may be another copy of a known song. Identify it
    // by item ID, then prove the exact saved step with only those extras gone.
    public HashSet<string>? IndependentAdditions(ServicePlaylistMapping link, PlatformAccountContext account,
        PlaylistTrackWrite write, PlaylistRemoteSnapshot snapshot)
    {
        if (!InScope(link, account, snapshot)) return null;
        var known = BeforeItemIds.ToHashSet(StringComparer.Ordinal);
        if (ReturnedId is not null) known.Add(ReturnedId);
        else if (VideoId is not null)
        {
            // A lost insert reply can be recovered only if one new occurrence
            // could be ours. Two new copies of that video are ambiguous.
            var candidates = snapshot.Tracks.Where(item => item.ExternalId == VideoId && !known.Contains(item.RemoteItemId!))
                .Take(2).ToArray();
            if (candidates.Length > 1 || candidates.Length == 0 && !Rejected) return null;
            if (candidates.Length == 1) known.Add(candidates[0].RemoteItemId!);
        }
        var additions = snapshot.Tracks.Where(item => item.IsAvailable && !known.Contains(item.RemoteItemId!))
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

    private static IEnumerable<Slot> Slots(PlaylistRemoteSnapshot snapshot)
        => snapshot.Tracks.Select(item => new Slot(item.RemoteItemId!, item.IsAvailable ? item.ExternalId : null));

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
            || VideoId is not null && PlaylistSyncCoordinator.IsOpaqueUnavailableId(VideoId)
            || BeforeItemIds is null || string.IsNullOrEmpty(BeforeSlots))
            return false;

        return snapshot.Tracks.All(track => track.ReadScope is not { } scope || scope.UserId == account.UserId
            && scope.ConnectedServiceAccountId == account.ConnectedServiceAccountId
            && scope.ExternalAccountId == account.ExpectedExternalAccountId && scope.Service == link.Service
            && scope.ServicePlaylistId == PlaylistId);
    }
}
