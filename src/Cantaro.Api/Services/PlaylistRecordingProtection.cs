using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

// A disagreement protects both entries, including during a sync of just the
// other service. The last accepted decision survives a failed materialization
// of a newer source snapshot. It never grants permission to export a song.
internal sealed class PlaylistRecordingProtection
{
    private readonly HashSet<Guid> entries = [];
    private readonly HashSet<Guid> candidates = [];

    public void Add(Guid id, Guid? candidate)
    {
        entries.Add(id);
        if (candidate.HasValue) candidates.Add(candidate.Value);
    }

    public bool Includes(Guid id, Guid? track)
        => entries.Contains(id) || track is { } recording && candidates.Contains(recording);

    public static async Task<(ServicePlaylistMapping[] Links, PlaylistRecordingProtection Protection)> LoadAsync(
        ApplicationDbContext db, int userId, Guid playlistId, CancellationToken ct, Guid[]? except = null)
    {
        // A pending operation continues to protect a sibling during a
        // reconnect. Match review still requires a fully connected account.
        var links = CurrentLinks(db, userId, includePending: except is not null).Where(link => link.PlaylistId == playlistId);
        if (except is { Length: > 0 }) links = links.Where(link => !except.Contains(link.Id));
        // Load the requested link and all applicable saved decisions in one
        // query. Most playlists have no disputed occurrences to look up.
        var mappings = await links.Include(link => link.ConnectedServiceAccount).Select(link => new
        {
            Link = link,
            HasIssues = db.PlaylistSourceOccurrences.Any(slot => slot.MappingId == link.Id && slot.IssueCode != null)
        }).ToArrayAsync(ct);
        var current = mappings.Select(item => item.Link).ToArray();
        var result = FromAcknowledgments(current);
        var classified = mappings.Where(item => item.HasIssues).Select(item => item.Link.Id).ToArray();
        if (classified.Length > 0)
            await AddClassifiedAsync(db, userId, classified, new Dictionary<Guid, PlaylistRecordingProtection>
                { [playlistId] = result }, ct);
        return (current, result);
    }

    private static IQueryable<ServicePlaylistMapping> CurrentLinks(ApplicationDbContext db, int userId, bool includePending = false)
        => db.ServicePlaylistMappings.AsNoTracking().Where(link =>
            link.UserId == userId && link.Playlist!.UserId == userId
            && (includePending && link.State != "unlinked" && link.PendingWriteJson != null
                || link.State == "active" && link.ConnectedServiceAccount!.ConnectionState == "connected"
                    && link.ConnectedServiceAccount.UserId == userId && link.ConnectedServiceAccount.Service == link.Service
                    && link.ConnectedServiceAccount.ExternalAccountId == link.ExternalAccountId));

    // Classification can commit before the other copy finishes reading.
    // Background reconciliation must respect it even if the run never merges.
    internal static async Task AddClassifiedAsync(ApplicationDbContext db, int userId, Guid[] mappingIds,
        IReadOnlyDictionary<Guid, PlaylistRecordingProtection> byPlaylist, CancellationToken ct)
    {
        if (mappingIds.Length == 0) return;
        var latest = await (from slot in db.PlaylistSourceOccurrences.AsNoTracking()
            join observed in db.PlaylistSourceSnapshots on slot.MappingId equals observed.MappingId
            join link in CurrentLinks(db, userId) on observed.MappingId equals link.Id
            where mappingIds.Contains(link.Id) && observed.PlaylistId == link.PlaylistId && observed.UserId == userId
                && slot.IssueCode != null && slot.EntryId != null
                && link.Service == observed.Service && link.ServicePlaylistId == observed.ServicePlaylistId
                && link.ExternalAccountId == observed.ExternalAccountId
                && link.ConnectedServiceAccountId == observed.ConnectedServiceAccountId
            select new { link.PlaylistId, EntryId = slot.EntryId!.Value, slot.CandidateTrackId }).ToListAsync(ct);
        foreach (var slot in latest)
            if (byPlaylist.TryGetValue(slot.PlaylistId, out var result))
                result.Add(slot.EntryId, slot.CandidateTrackId);
    }

    public static PlaylistRecordingProtection FromAcknowledgments(IEnumerable<ServicePlaylistMapping> links)
    {
        var result = new PlaylistRecordingProtection();
        foreach (var link in links.Where(link => link.State == "active"))
        {
            if (PlaylistReceiptStore.Header(link) is not { HeldRecordings: { Count: > 0 } held } baseline)
                continue;
            if (baseline.ReceiptIndex?.Scope is { } scope)
            {
                foreach (var (id, candidate) in held)
                    if ((scope with { EntryId = id }).BelongsTo(link)) result.Add(id, candidate);
                continue;
            }
            foreach (var item in baseline.Items)
                if (item.DestinationBinding is { } binding && binding.BelongsTo(link)
                    && held.TryGetValue(binding.EntryId, out var candidate))
                    result.Add(binding.EntryId, candidate);
        }
        return result;
    }
}
