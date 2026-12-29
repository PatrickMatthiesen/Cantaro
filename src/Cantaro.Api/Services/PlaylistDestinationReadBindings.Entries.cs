using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal sealed class PlaylistBindingEntries(List<PlaylistEntry> entries, bool reusedGraph, bool refreshGraph = false)
{
    public List<PlaylistEntry> Items { get; } = entries;
    public Dictionary<Guid, PlaylistEntry> ById { get; } = entries.ToDictionary(entry => entry.Id);
    public Dictionary<Guid, TrackObservation> Observations { get; } = entries
        .Select(entry => entry.TrackObservation).OfType<TrackObservation>()
        .DistinctBy(source => source.Id).ToDictionary(source => source.Id);
    public HashSet<Guid> Tracks { get; } = entries.Select(entry => entry.Track?.Id).OfType<Guid>().ToHashSet();
    public bool ReusedGraph { get; } = reusedGraph;
    public bool RefreshGraph { get; } = refreshGraph;

    private ILookup<(Guid?, Guid?), PlaylistEntry>? byIdentity;
    private ILookup<Guid?, PlaylistEntry>? byObservation;
    private ILookup<Guid?, PlaylistEntry>? byRecording;

    public ILookup<(Guid?, Guid?), PlaylistEntry> ByIdentity => byIdentity ??=
        Items.ToLookup(entry => (entry.TrackId, entry.TrackObservationId));
    public ILookup<Guid?, PlaylistEntry> ByObservation => byObservation ??= Items.ToLookup(entry => entry.TrackObservationId);
    public ILookup<Guid?, PlaylistEntry> ByRecording => byRecording ??= Items.ToLookup(entry => entry.TrackId);

    public static async Task<PlaylistBindingEntries> LoadAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        List<PlaylistEntry>? localEntries, bool refreshGraph, CancellationToken ct)
    {
        var query = Query(db, link);
        var supplied = link.State == "active" && localEntries is not null
            && localEntries.All(entry => entry.PlaylistId == link.PlaylistId && entry.OwnerUserId == link.UserId)
            ? localEntries : null;
        if (supplied is null || !db.Database.IsRelational())
            return new(await WithProofGraph(query).OrderBy(entry => entry.Position).ToListAsync(ct),
                reusedGraph: false, refreshGraph: refreshGraph && supplied is not null);

        var cached = supplied.ToDictionary(entry => entry.Id);
        // Membership or matching can change between the provider and reconciliation reads.
        // Compare the binding fields without fetching the track graph or provider facts again.
        var current = await query.OrderBy(entry => entry.Position).Select(entry => new
        {
            entry.Id, entry.Position, entry.TrackId, entry.TrackObservationId, entry.SourceService,
            Source = entry.TrackObservation == null ? null : new ObservationState(
                entry.TrackObservation.Id, entry.TrackObservation.OwnerUserId, entry.TrackObservation.TrackId,
                entry.TrackObservation.SourceType, entry.TrackObservation.ExternalId, entry.TrackObservation.InputKind,
                entry.TrackObservation.MatchStatus, entry.TrackObservation.ProviderCatalogItemId,
                entry.TrackObservation.AcceptedCandidateId, entry.TrackObservation.MatchProvenanceJson,
                entry.TrackObservation.Title, entry.TrackObservation.PrivateInputJson, entry.TrackObservation.Artist,
                entry.TrackObservation.ThumbnailUrl, entry.TrackObservation.DurationSeconds),
            Catalog = !refreshGraph || entry.TrackObservation!.ProviderCatalogItem == null ? null : new CatalogState(
                entry.TrackObservation.ProviderCatalogItem.Id, entry.TrackObservation.ProviderCatalogItem.Revision,
                entry.TrackObservation.ProviderCatalogItem.AssociationRevision,
                entry.TrackObservation.ProviderCatalogItem.VisibilityState,
                entry.TrackObservation.ProviderCatalogItem.VerifiedAt, entry.TrackObservation.ProviderCatalogItem.RevalidateAfter)
        }).ToListAsync(ct);
        var missing = current.Where(row => !cached.TryGetValue(row.Id, out var entry)
            || entry.TrackId != row.TrackId || entry.TrackObservationId != row.TrackObservationId
            || entry.Position != row.Position || entry.SourceService != row.SourceService
            || entry.Track?.Id != row.TrackId || ObservationState.From(entry.TrackObservation) != row.Source
            || refreshGraph && CatalogState.From(entry.TrackObservation?.ProviderCatalogItem) != row.Catalog)
            .Select(row => row.Id).ToArray();
        var replace = refreshGraph && (missing.Length != 0 || current.Count != cached.Count);
        foreach (var ids in missing.Chunk(256))
        {
            foreach (var id in ids) cached.Remove(id);
            var selected = query.Where(entry => ids.Contains(entry.Id));
            selected = refreshGraph ? WithProofGraph(selected) : selected.Include(entry => entry.Track)
                .Include(entry => entry.TrackObservation);
            foreach (var entry in await selected.ToListAsync(ct))
                cached.Add(entry.Id, entry);
        }
        return new(current.Where(row => cached.ContainsKey(row.Id)).Select(row => cached[row.Id]).ToList(),
            reusedGraph: true, refreshGraph: replace);
    }

    public static IQueryable<PlaylistEntry> Query(ApplicationDbContext db, ServicePlaylistMapping link)
        => db.PlaylistEntries.AsNoTracking().Where(entry => entry.PlaylistId == link.PlaylistId && entry.OwnerUserId == link.UserId);

    public static IQueryable<PlaylistEntry> WithProofGraph(IQueryable<PlaylistEntry> query)
        => query.Include(entry => entry.Track).ThenInclude(track => track!.ProviderItems)
            .Include(entry => entry.TrackObservation).ThenInclude(source => source!.ProviderCatalogItem);

    private sealed record ObservationState(Guid Id, int Owner, Guid? Track, string Service, string ExternalId,
        ObservationInputKind InputKind, string MatchStatus, Guid? CatalogId, Guid? CandidateId,
        string? Provenance, string? Title, string? PrivateInput, string? Artist, string? Thumbnail, int? Duration)
    {
        public static ObservationState? From(TrackObservation? source) => source is null ? null
            : new(source.Id, source.OwnerUserId, source.TrackId, source.SourceType, source.ExternalId,
                source.InputKind, source.MatchStatus, source.ProviderCatalogItemId, source.AcceptedCandidateId,
                source.MatchProvenanceJson, source.Title, source.PrivateInputJson, source.Artist, source.ThumbnailUrl,
                source.DurationSeconds);
    }

    private sealed record CatalogState(Guid Id, long Revision, long AssociationRevision, CatalogVisibility Visibility,
        DateTimeOffset? VerifiedAt, DateTimeOffset? RevalidateAfter)
    {
        public static CatalogState? From(ProviderCatalogItem? catalog) => catalog is null ? null
            : new(catalog.Id, catalog.Revision, catalog.AssociationRevision, catalog.VisibilityState, catalog.VerifiedAt,
                catalog.RevalidateAfter);
    }
}
