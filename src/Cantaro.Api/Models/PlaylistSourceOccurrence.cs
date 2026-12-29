namespace Cantaro.Api.Models;

public sealed class PlaylistSourceOccurrence
{
    public Guid MappingId { get; set; }
    public int Position { get; set; }
    public string? ExternalId { get; set; }
    public string? RemoteItemId { get; set; }
    public bool IsAvailable { get; set; }
    public Guid? EntryId { get; set; }
    public string? IssueCode { get; set; }
    public Guid? CandidateTrackId { get; set; }

    // Reading a new provider version must not acknowledge it. Ordinals can
    // outlive either a shortened read or deletion of their local playlist row.
    public bool ReceiptOnly { get; set; }
    public bool HasReceipt { get; set; }
    public Guid? AcceptedTrackId { get; set; }
    public Guid? AcceptedObservationId { get; set; }
    public string? AcceptedExternalId { get; set; }
    public string? AcceptedService { get; set; }
    public string? AcceptedRemoteItemId { get; set; }
    public Guid? AcceptedEntryId { get; set; }
    public Guid? AcceptedObservationTrackId { get; set; }
}
