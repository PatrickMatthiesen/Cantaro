using Cantaro.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal static class CanonicalTrackAccess
{
    // Read access covers owned tracks and their immediate canonical relationships only.
    // Observation metadata must still be scoped separately to the requesting user's entries.
    public static IQueryable<Guid> GetAccessibleTrackIds(ApplicationDbContext dbContext, int userId, bool musicOnly = false)
    {
        var entries = dbContext.PlaylistEntries.AsQueryable();
        if (musicOnly)
            entries = entries.Where(entry => entry.TrackObservation == null
                || entry.TrackObservation.MatchStatus != TrackMatchingStatuses.NotMusic);
        var owned = entries
            .Where(entry => entry.TrackId != null && entry.Playlist != null && entry.Playlist.UserId == userId)
            .Select(entry => entry.TrackId!.Value);
        var sameComposition = dbContext.SongTracks
            .Where(member => dbContext.SongTracks.Any(ownedMember =>
                ownedMember.SongId == member.SongId && owned.Contains(ownedMember.TrackId)))
            .Select(member => member.TrackId);
        var relationTargets = dbContext.TrackRelations
            .Where(relation => owned.Contains(relation.FromTrackId))
            .Select(relation => relation.ToTrackId);
        var relationSources = dbContext.TrackRelations
            .Where(relation => owned.Contains(relation.ToTrackId))
            .Select(relation => relation.FromTrackId);
        return owned.Union(sameComposition).Union(relationTargets).Union(relationSources);
    }

    public static async Task<bool> CanAddAsync(ApplicationDbContext dbContext, Guid trackId, int userId,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await GetAccessibleTrackIds(dbContext, userId).ContainsAsync(trackId, cancellationToken))
            return true;

        var sources = await ProviderCatalogPolicy.CurrentSources(dbContext.ProviderCatalogItems.AsNoTracking(), now)
            .Where(item => item.TrackId == trackId)
            .ToListAsync(cancellationToken);
        return sources.Any(item => ProviderCatalogPolicy.ReadFacts(item, now) is not null);
    }
}
