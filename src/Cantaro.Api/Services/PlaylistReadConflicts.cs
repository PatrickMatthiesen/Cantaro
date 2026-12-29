using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

// Classify a recording conflict only after proving which local and provider
// occurrences survived. An ordinal is meaningful only within this one read.
internal sealed class PlaylistReadConflicts(ServicePlaylistMapping link, PlaylistBindingEntries entries)
{
    internal const string SpotifyRecording = "binding.spotify_recording_conflict";
    internal const string YouTubeDuplicate = "binding.youtube_duplicate_match";

    private readonly List<int> positions = [];

    internal Dictionary<int, PlaylistHeldMatch> Isolate(IReadOnlyList<PlaylistRemoteTrack> slots,
        IEnumerable<(PlaylistRemoteTrack Slot, PlaylistSyncItem Receipt)>? exactYouTubeReceipts,
        IReadOnlyList<PlaylistSyncItem> previousYouTube, ILookup<string, PlaylistSyncItem>? spotifyReceipts,
        PlaylistBindingEvidence evidence)
    {
        var held = new Dictionary<int, PlaylistHeldMatch>();
        var byExternalId = slots.ToLookup(slot => slot.ExternalId, StringComparer.Ordinal);
        if (exactYouTubeReceipts is not null)
        {
            var receiptsByEntry = previousYouTube.ToLookup(item => item.DestinationBinding?.EntryId);
            foreach (var (slot, receipt) in exactYouTubeReceipts)
            {
                if (!slot.IsAvailable || receipt.DestinationBinding is not { } binding
                    || receiptsByEntry[binding.EntryId].Count() != 1 || byExternalId[slot.ExternalId].Count() != 1
                    || evidence.CatalogConflicts.Contains(slot.ExternalId) || !IsDuplicateMatch(receipt, out var recording)
                    || evidence.ConflictsWithAssignment(slot.ExternalId, recording)) continue;
                held.Add(slot.Position, new(receipt, PlaylistSyncIssue.DuplicateMatch, recording));
            }
        }
        else if (spotifyReceipts is not null)
        {
            // Spotify does not identify copies. Only a complete group with
            // identical recording evidence can be paired in occurrence order.
            foreach (var group in PlaylistDestinationReadBindings.FindUnambiguousSpotifyReceiptGroups(
                spotifyReceipts, id => byExternalId[id].Count()))
            {
                if (!evidence.SpotifyCatalog.TryGetValue(group.Key, out var current) || !ProviderCatalogPolicy.IsVerified(current, evidence.Now)
                    || current.TrackId == group.First().TrackId || byExternalId[group.Key].Any(slot => !slot.IsAvailable)
                    || !group.All(receipt => IsExactSpotifyMember(receipt, current))) continue;
                foreach (var (slot, receipt) in byExternalId[group.Key].Zip(group))
                    held.Add(slot.Position, new(receipt, PlaylistSyncIssue.RecordingConflict, current.TrackId));
            }
        }
        return held;

        bool IsExactSpotifyMember(PlaylistSyncItem receipt, ProviderCatalogItem current)
            => receipt is { Service: "spotify", DestinationBinding: { } binding, ObservationId: { } sourceId }
                && entries.ById.TryGetValue(binding.EntryId, out var entry) && entry.OwnerUserId == link.UserId
                && entry.TrackId == receipt.TrackId && entry.TrackObservationId == sourceId
                && binding == PlaylistDestinationBinding.From(link, entry)
                && evidence.Observations.TryGetValue(sourceId, out var source)
                && source is { SourceType: "spotify", InputKind: ObservationInputKind.Public, MatchStatus: TrackMatchingStatuses.Matched }
                && source.TrackId == receipt.TrackId && source.OwnerUserId == link.UserId
                && source.ExternalId == current.ExternalId && source.ProviderCatalogItemId == current.Id;
    }

    public void Add(int position) => positions.Add(position + 1);

    public void ThrowIfBlocked(string service)
    {
        if (positions.Count == 0) return;
        var where = positions.Count == 1 ? $"position {positions[0]}"
            : $"positions {string.Join(", ", positions.Take(5))}"
                + (positions.Count > 5 ? $" and {positions.Count - 5} more" : "");
        var message = service == "spotify"
            ? (positions.Count == 1 ? "Cantaro found two possible recordings for the song"
                : $"Cantaro found conflicting recordings for {positions.Count} songs")
                + $" at {where} in your Spotify playlist. Your saved matches are unchanged."
            : (positions.Count == 1 ? "The video" : "The videos")
                + $" at {where} on YouTube matched music already in this playlist. Cantaro kept all entries.";
        throw new PlatformApiException("remote_changed", message, 409)
        {
            DiagnosticReason = service == "spotify" ? SpotifyRecording : YouTubeDuplicate
        };
    }

    public bool IsDuplicateMatch(PlaylistSyncItem receipt, out Guid recordingId)
    {
        recordingId = default;
        if (receipt is not { TrackId: null, ObservationId: { } sourceId, DestinationBinding: { ObservationTrackId: null } binding }
            || !entries.ById.TryGetValue(binding.EntryId, out var entry) || entry.OwnerUserId != link.UserId
            || entry.TrackId is not null || entry.TrackObservationId != sourceId
            || !binding.BelongsTo(link)
            || entry.TrackObservation is not { SourceType: "youtube", MatchStatus: TrackMatchingStatuses.Matched, TrackId: { } recording } observation
            || observation.OwnerUserId != link.UserId || observation.ExternalId != receipt.ExternalId) return false;

        if (!entries.ByRecording[recording].Any()) return false;
        recordingId = recording;
        return true;
    }
}
