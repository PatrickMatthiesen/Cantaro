namespace Cantaro.Api.Models;

// Keep uploaded bytes out of playlist sync and library queries.
public sealed class PlaylistArtwork
{
    public Guid PlaylistId { get; set; }
    public int UserId { get; set; }
    public Guid Version { get; set; }
    public required byte[] Content { get; set; }
}
