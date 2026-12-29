namespace Cantaro.Api.Services;

// Positions refer to the list after all preceding edits. A move's destination
// is its final zero-based index. A null destination removes the occurrence.
internal sealed record PlaylistSlotEdit(int Position, int? MoveTo);

internal interface IPlaylistSlotWriter : IPlaylistWriter
{
    Task ApplyEditsAsync(PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected,
        IReadOnlyList<PlaylistSlotEdit> edits, Func<CancellationToken, Task> beforeSend,
        Func<int, string?, CancellationToken, Task> checkpoint, CancellationToken ct);

    // Used only to chain an append to confirmed edits. A final full read
    // verifies both. Writers without a cheap confirmation can request a read.
    Task<PlaylistRemoteSnapshot?> ConfirmEditsAsync(PlatformAccountContext account, string playlistId,
        PlaylistRemoteSnapshot expected, IReadOnlyList<PlaylistRemoteTrack> projected, CancellationToken ct)
        => Task.FromResult<PlaylistRemoteSnapshot?>(null);
}

internal interface IYouTubeAppendBatchWriter : IPlaylistAppendWriter
{
    const int BatchSize = 25;

    // Persist the intent before the first insert and the returned item ID
    // after each insert, before another request can be sent.
    Task AppendBatchAsync(PlatformAccountContext account, string playlistId, IReadOnlyList<string> additions,
        PlaylistRemoteSnapshot expected, Func<CancellationToken, Task> beforeSend,
        Func<int, string, CancellationToken, Task> checkpoint, CancellationToken ct);
}
