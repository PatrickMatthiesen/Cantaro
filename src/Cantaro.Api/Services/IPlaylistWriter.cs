namespace Cantaro.Api.Services;

public interface IPlaylistWriter
{
    string PlatformId { get; }

    Task ValidateCreationAsync(
        PlatformAccountContext account,
        CancellationToken cancellationToken);

    Task<string> CreatePlaylistAsync(
        PlatformAccountContext account,
        string name,
        CancellationToken cancellationToken);

    Task ValidateDestinationAsync(
        PlatformAccountContext account,
        string playlistId,
        CancellationToken cancellationToken);

    // Validate the caller's snapshot before mutating. The caller verifies the result.
    Task ReconcileAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken);
}

internal interface ISpotifyPlaylistBatchWriter : IPlaylistWriter
{
    const int BatchSize = 100;

    Task ReconcileBatchesAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        int? resumeOffset,
        Func<int, string, Task> checkpoint,
        CancellationToken cancellationToken,
        // POST passes its expected resulting offset. PUT passes null.
        Func<int?, Task>? beforeSend = null,
        Func<Task>? onRejected = null);
}

internal static class PlaylistWritePreflight
{
    internal static PlatformApiException RemoteChanged() => new(
        "remote_changed", "The platform playlist changed during sync. Cantaro will read it again before writing.", 409);
}
