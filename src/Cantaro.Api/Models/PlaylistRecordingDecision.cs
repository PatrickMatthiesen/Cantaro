namespace Cantaro.Api.Models;

/// <summary>Records the owner's review of a held playlist occurrence.</summary>
public sealed class PlaylistRecordingDecision
{
    public Guid MappingId { get; set; }
    public Guid EntryId { get; set; }
    public required string EvidenceFingerprint { get; set; }
    public Guid Version { get; set; }
    public bool Keep { get; set; }
}
