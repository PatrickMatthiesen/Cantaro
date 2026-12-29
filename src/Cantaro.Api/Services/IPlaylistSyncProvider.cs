using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

public sealed record PlaylistRemoteTrack(
    string ExternalId,
    Guid? TrackId,
    Guid? ObservationId,
    string Title,
    int Position,
    bool IsAvailable = true,
    PlaylistDestinationBinding? DestinationBinding = null,
    [property: System.Text.Json.Serialization.JsonIgnore] PlaylistReadScope? ReadScope = null,
    [property: System.Text.Json.Serialization.JsonIgnore] string? RemoteItemId = null);

public sealed record PlaylistRemoteSnapshot(
    string Id,
    string Name,
    IReadOnlyList<PlaylistRemoteTrack> Tracks,
    string? Revision = null,
    bool IsComplete = true,
    int UnavailableItemCount = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ArtworkUrl { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlySet<Guid>? SpotifyCatalogContinuationLinks { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal PlaylistReadAccount? CapturedAccount { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal long? CapturedTimestamp { get; init; }
}

public sealed record PlaylistRemoteCatalogItem(string Id, string Name);

public interface IPlaylistSyncProvider
{
    string PlatformId { get; }
    Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
        PlatformAccountContext account, CancellationToken cancellationToken);
    Task<PlaylistRemoteSnapshot> ReadAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken);
    Task<string?> ResolveAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken);
    async Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry,
        Func<string, bool> canSelect, CancellationToken cancellationToken)
    {
        var id = await ResolveAsync(account, entry, cancellationToken);
        return id is not null && canSelect(id) ? id : null;
    }
    Task<string?> ResolveConfirmedAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
        => ResolveAsync(account, entry, cancellationToken);
    Task RenameAsync(
        PlatformAccountContext account, string playlistId, string name, CancellationToken cancellationToken);
    Task RenameAsync(
        PlatformAccountContext account, string playlistId, string name, string expectedName, CancellationToken cancellationToken)
        => RenameAsync(account, playlistId, name, cancellationToken);
    Task DeleteAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken);
}
