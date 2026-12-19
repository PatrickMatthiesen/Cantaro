using System.Linq.Expressions;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

// Detached input can describe a recording the owner still has in their library.
// It does not authorize a provider ID or change a playlist entry's provenance.
internal static class OwnedDetachedTrackInput
{
    public static async Task<List<ObservationInput>> LoadAsync(ApplicationDbContext db, int ownerId,
        Guid trackId, DateTimeOffset now, CancellationToken ct)
        => (await LoadAsync(db, ownerId, [trackId], now, ct))[trackId].ToList();

    public static async Task<ILookup<Guid, ObservationInput>> LoadAsync(ApplicationDbContext db, int ownerId,
        Guid[] trackIds, DateTimeOffset now, CancellationToken ct)
    {
        List<DisplayInput> inputs = trackIds.Length == 0 ? [] : await ReadAsync(db, ownerId,
            Detached(db, ownerId, now).Where(observation => trackIds.Contains(observation.TrackId!.Value)), now, ct);
        return inputs.ToLookup(item => item.TrackId, item => item.Input);
    }

    public static async Task<Guid[]> FindSearchIdsAsync(ApplicationDbContext db, int ownerId, DateTimeOffset now,
        Expression<Func<TrackObservation, bool>> matches, CancellationToken ct)
        => (await ReadAsync(db, ownerId, Detached(db, ownerId, now).Where(matches), now, ct))
            .Select(item => item.ObservationId).ToArray();

    private static IQueryable<TrackObservation> Detached(ApplicationDbContext db, int ownerId, DateTimeOffset now)
        => ObservationInput.Eligible(db.TrackObservations.AsNoTracking(), now)
            .Where(observation => observation.OwnerUserId == ownerId && observation.TrackId != null
                && observation.MatchStatus == TrackMatchingStatuses.Matched
                && observation.Track!.PlaylistEntries.Any(entry => entry.OwnerUserId == ownerId)
                && !observation.PlaylistEntries.Any(entry => entry.TrackId == observation.TrackId));

    private static async Task<List<DisplayInput>> ReadAsync(ApplicationDbContext db, int ownerId,
        IQueryable<TrackObservation> query, DateTimeOffset now, CancellationToken ct)
    {
        var observations = await query.Include(observation => observation.ProviderCatalogItem)
            .OrderBy(observation => observation.Id).ToListAsync(ct);
        if (observations.Count == 0)
            return [];

        var associations = new ProviderRecordingAssociations(db, clock: new SnapshotClock(now));
        await associations.LoadReuseEvidenceAsync(observations, ownerId, ct);
        var inputs = new List<DisplayInput>(observations.Count);
        foreach (var observation in observations)
        {
            ct.ThrowIfCancellationRequested();
            if (await associations.CanReuseObservationResultAsync(observation, ownerId, ct)
                && ObservationInput.Read(observation, ownerId, now) is { } input)
                inputs.Add(new(observation.Id, observation.TrackId!.Value, input));
        }
        return inputs;
    }

    private sealed record DisplayInput(Guid ObservationId, Guid TrackId, ObservationInput Input);
    private sealed class SnapshotClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
