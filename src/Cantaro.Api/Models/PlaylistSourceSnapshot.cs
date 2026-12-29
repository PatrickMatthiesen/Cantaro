namespace Cantaro.Api.Models;

public sealed class PlaylistSourceSnapshot
{
    public Guid MappingId { get; set; }
    public Guid Generation { get; set; }
    public Guid PlaylistId { get; set; }
    public int UserId { get; set; }
    public int ConnectedServiceAccountId { get; set; }
    public required string ExternalAccountId { get; set; }
    public required string Service { get; set; }
    public required string ServicePlaylistId { get; set; }
    public long TokenVersion { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
    public string? ProviderRevision { get; set; }
    public int OccurrenceCount { get; set; }
    public bool IsClassified { get; set; }
}
