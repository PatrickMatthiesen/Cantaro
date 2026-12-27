using System.Security.Cryptography;
using System.Text;

namespace Cantaro.Api.Models;

public class ConnectedAccountDto
{
    public required string PlatformId { get; set; }
    public bool IsConnected { get; set; }
    public string? DisplayName { get; set; }
    public string? ExternalAccountId { get; set; }
    public DateTime? ConnectedAt { get; set; }
    public string ConnectionState { get; set; } = "disconnected";
    public bool NeedsReconnect { get; set; }
}

public class PlatformPlaylistDto
{
    // Compare separately cached responses without including the provider account ID in every playlist.
    internal static string AccountKey(int accountId, string externalId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{accountId}:{externalId}")));

    public string? ArtworkAccountKey { get; set; }
    public required string Id { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string? ThumbnailUrl { get; set; }
    public int ItemCount { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? ExternalUrl { get; set; }
    public string? OwnerName { get; set; }
}

public class PlatformSongDto
{
    public required string Id { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? ArtistName { get; set; }
    public int Index { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? ExternalUrl { get; set; }
    public string? AlbumName { get; set; }
    public string? AlbumUrl { get; set; }
    public string? ArtistUrl { get; set; }
    public int? DurationSeconds { get; set; }
}
