using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

internal interface IPlaylistSnapshotSource
{
    Task<PlaylistCapturedRead> CaptureAsync(PlatformAccountContext account, string playlistId, CancellationToken ct);
}

internal sealed record PlaylistCapturedRead(
    PlaylistReadAccount Account,
    PlaylistRemoteSnapshot Membership,
    Func<Guid?, PlaylistReadEntries?, CancellationToken, Task<PlaylistRemoteSnapshot>> Materialize)
{
    internal PlaylistCapturedRead(PlaylistReadAccount account, PlaylistRemoteSnapshot membership,
        Func<Guid?, CancellationToken, Task<PlaylistRemoteSnapshot>> materialize)
        : this(account, membership, (id, _, ct) => materialize(id, ct)) { }

    internal Task<PlaylistRemoteSnapshot> MaterializeAsync(Guid? mappingId, CancellationToken ct,
        PlaylistReadEntries? entries = null) => Materialize(mappingId, entries, ct);
}

// One ordered local view for a single leased sync. Network captures may run
// concurrently, but only serial materialization and planning use this view.
internal sealed class PlaylistReadEntries(Func<CancellationToken, Task<List<PlaylistEntry>>> load)
{
    private List<PlaylistEntry>? entries;
    internal PlaylistLoadedReceipt? Receipt { get; set; }

    internal async Task<List<PlaylistEntry>> GetAsync(CancellationToken ct)
        => entries ??= await load(ct);
}
