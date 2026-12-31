using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal static class PlaylistSyncIssue
{
    internal const string RecordingConflict = "recording_conflict";
    internal const string DuplicateMatch = "duplicate_match";
    internal const string UnavailableItems = "unavailable_items";
    internal const string RepeatedItems = "repeated_items";
    internal const string LinkedRecordingConflict = "linked_recording_conflict";
    internal const string VerificationPending = "verification_pending";
    private const string TrackVerification = "track_verification";
    private const string PlaylistChanged = "playlist_changed";
    internal const string WriteUncertain = "write_uncertain";
    internal const string LinkedWriteUncertain = "linked_write_uncertain";
    internal const string LinkedReadIncomplete = "linked_read_incomplete";
    internal const string SyncInterrupted = "sync_interrupted";
    internal const string AutomaticPaused = "automatic_paused";
    internal const string AwaitingPlaylist = "awaiting_playlist";
    internal const string VerifyingChanges = "verifying_changes";
    internal const string MissingPlaylistMessage =
        "Open the linked playlist on the platform to check access, then choose Check and sync in Cantaro.";
    private const string SyncFailed = "sync_failed";

    private const string LegacyBindingError =
        "The playlist binding changed during its read. Cantaro will refresh before syncing.";
    private const string TrackVerificationMessage = "Cantaro couldn't verify which songs match this playlist.";
    private const string SyncFailedMessage = "Cantaro couldn't sync this playlist.";
    private const string LegacyInterruptedWriteMessage =
        "Cantaro could not verify an interrupted write. Review the platform playlist, then unlink and reattach it to resume sync.";
    internal const string InterruptedWriteMessage =
        "Check both playlists, then retry sync. If Cantaro still can't confirm the last change, unlink and reattach this playlist to review both copies.";
    internal const string UnverifiedChangeMessage =
        "Cantaro paused updates to avoid sending the same change twice. Check the linked playlist, then retry sync to verify it.";
    internal const string RestoreRecoverySettingsMessage =
        "Restore two-way YouTube sync and disable duplicates to resume playlist recovery.";
    internal const string ReviewRecoveryDuplicatesMessage =
        "Review duplicate playlist entries before resuming YouTube recovery.";
    private const string ReviewRecoveryMatchesMessage =
        "Matching would combine existing playlist entries during YouTube recovery. Review the matches before retrying.";

    internal static string Classify(string failureCode, string? diagnosticReason)
        => diagnosticReason switch
        {
            PlaylistReadConflicts.SpotifyRecording => RecordingConflict,
            PlaylistReadConflicts.YouTubeDuplicate => DuplicateMatch,
            _ when diagnosticReason?.StartsWith("binding.", StringComparison.Ordinal) == true => TrackVerification,
            _ when failureCode == "remote_changed" => PlaylistChanged,
            _ when failureCode == "interrupted_playlist_write" => WriteUncertain,
            _ => SyncFailed
        };

    internal static string FailureMessage(string issueCode, string failureCode, string message)
        => issueCode switch
        {
            TrackVerification => TrackVerificationMessage,
            SyncFailed => ActionableMessage(failureCode) ?? SyncFailedMessage,
            _ => message
        };

    internal static (string? Status, string? Code, string? Message, DateTimeOffset? NextAttempt) Present(
        ServicePlaylistMapping link, bool running, bool automatic, DateTimeOffset now)
    {
        var (code, message) = ForStatus(link);
        var status = link.LastSyncStatus;
        var next = link.NextAttemptAt;
        if (link is { State: "paused", InitialMode: not null, LastSyncStatus: "error" })
            status = "initialization_pending";
        else if (status == "success" && link.BaselineJson is null) status = "awaiting_first_sync";
        else if (status == "running" && !running) status = "pending";

        if (link.State == "active" && status == "pending" && next is null && !running)
        {
            // A cancelled request or expired lease can leave no scheduled
            // attempt. Offer another read without clearing a possible write.
            if (link.PendingWriteJson is not null)
                return ("error", WriteUncertain, UnverifiedChangeMessage, null);
            return ("error", SyncInterrupted, "Retry sync to check the latest playlist before sending changes.", null);
        }
        if (link.State == "active" && link.AutomaticAttempt && !automatic)
        {
            if (status == "pending" || status is "rate_limited" or "quota_limited" && !(next > now))
                return ("partial", AutomaticPaused, null, null);
            if (next <= now) next = null;
        }
        return (status, code, message, next);
    }

    internal static (string? Code, string? Message) ForStatus(ServicePlaylistMapping link)
    {
        if (link is { State: "active", LastSyncStatus: "pending", LastSyncIssueCode: AwaitingPlaylist or VerifyingChanges })
            return (link.LastSyncIssueCode, null);
        if (link is { State: "missing", LastSyncStatus: "error", InitialMode: null })
            return (null, MissingPlaylistMessage);
        if (link.LastSyncStatus is "running" or "pending") return (null, null);
        if (link is { State: "active", LastSyncStatus: "partial" or "order_conflict",
            LastSyncIssueCode: RecordingConflict or DuplicateMatch or LinkedRecordingConflict
                or RepeatedItems or UnavailableItems or VerificationPending or LinkedWriteUncertain or LinkedReadIncomplete })
            return (link.LastSyncIssueCode, null);
        if (link is not { State: "active", LastSyncStatus: "error" }) return (null, link.LastError);

        // Rows predating issue codes may contain provider response text. Only recognize exact legacy messages.
        return (link.LastSyncIssueCode, link.LastError) switch
        {
            (RecordingConflict or DuplicateMatch, _) => (link.LastSyncIssueCode, link.LastError),
            (TrackVerification, _) or (null, LegacyBindingError) => (TrackVerification, TrackVerificationMessage),
            (PlaylistChanged, _) => (PlaylistChanged, "The playlist changed during sync."),
            (null or WriteUncertain, RestoreRecoverySettingsMessage or ReviewRecoveryDuplicatesMessage
                or ReviewRecoveryMatchesMessage) => (WriteUncertain, link.LastError),
            (WriteUncertain, UnverifiedChangeMessage) when link.Service == "youtube"
                && PlaylistSyncBaseline.Parse(link.PendingWriteJson)?.TrackWrite?.Append is { Rejected: true }
                => (SyncFailed, "YouTube declined a song addition. Choose Retry sync to check the playlist before trying again."),
            (WriteUncertain, _) or (null, LegacyInterruptedWriteMessage or InterruptedWriteMessage or UnverifiedChangeMessage)
                => (WriteUncertain, link.PendingWriteJson is not null && link.LastError == InterruptedWriteMessage
                    ? InterruptedWriteMessage : UnverifiedChangeMessage),
            (SyncFailed, _) => (SyncFailed, link.LastError ?? SyncFailedMessage),
            _ => (SyncFailed, SyncFailedMessage)
        };
    }

    internal static string FailedJobMessage(ServicePlaylistMapping link)
    {
        var (code, message) = ForStatus(link);
        return code switch
        {
            TrackVerification => "Cantaro couldn't verify which songs match. Check the linked playlist, then retry sync.",
            PlaylistChanged => "The playlist changed during sync. Retry sync to use its latest contents.",
            _ when message is null or SyncFailedMessage =>
                "Cantaro couldn't sync this playlist. Check that you can open it on the platform, then retry sync.",
            _ => message
        };
    }

    // The activity view has one line for a job result. A partial sync can
    // have no unmatched songs when the planner protected existing entries.
    internal static string? PartialJobMessage(string? issue) => issue switch
    {
        RecordingConflict or DuplicateMatch or LinkedRecordingConflict =>
            "Open the playlist in Cantaro to review possible song matches.",
        RepeatedItems => "This playlist has repeated songs. Review Allow duplicate tracks in playlist settings.",
        UnavailableItems => "Some songs are unavailable on Spotify. Check the playlist in Spotify.",
        VerificationPending => "Cantaro couldn't verify some Spotify songs. Open the playlist in Cantaro and retry later.",
        LinkedReadIncomplete => "Cantaro couldn't read the other playlist in full. Open the playlist in Cantaro and choose Sync all.",
        LinkedWriteUncertain => "Check the other playlist for recent changes, then choose Sync all in Cantaro.",
        _ => null
    };

    private static string? ActionableMessage(string? code)
        => code switch
        {
            "youtube_manual_sort_required" => "Set the YouTube playlist order to Manual, then retry synchronization.",
            "youtube_playlist_rejected" => "YouTube rejected the request. Check the playlist and video permissions.",
            "destination_unavailable" => "Check that the connected account can edit the linked playlist.",
            "spotify_playlist_not_writable" => "The linked Spotify playlist is no longer writable by the connected account.",
            "spotify_write_scope_required" => "Reconnect Spotify with playlist write access.",
            "spotify_not_connected" => "Reconnect Spotify to continue syncing.",
            "spotify_account_changed" or "account_changed" => "Reconnect the original platform account before syncing.",
            "incomplete_playlist" => "The platform returned an incomplete playlist. Its missing items were not treated as removals.",
            "playlist_verification_failed" => "Cantaro couldn't confirm the changes on the platform.",
            "sync_connection_failed" => "The provider request failed or timed out.",
            "sync_database_failed" => "Cantaro could not save the playlist sync changes.",
            _ => null
        };
}
