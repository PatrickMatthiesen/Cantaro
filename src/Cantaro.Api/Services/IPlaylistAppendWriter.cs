namespace Cantaro.Api.Services;

internal interface IPlaylistAppendWriter : IPlaylistWriter
{
    // Send one append against a pinned account and a complete playlist snapshot.
    // The caller verifies the outcome before attempting another mutation.
    Task<string> AppendAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> additions,
        PlaylistRemoteSnapshot expected,
        CancellationToken ct,
        Func<CancellationToken, Task>? beforeSend = null);
}

// A positioned insertion uses the same durable intent as a tail append.
internal interface IPlaylistInsertWriter : IPlaylistAppendWriter
{
    Task<string> InsertAsync(PlatformAccountContext account, string playlistId,
        IReadOnlyList<string> additions, int position, PlaylistRemoteSnapshot expected,
        CancellationToken ct, Func<CancellationToken, Task> beforeSend);
}
