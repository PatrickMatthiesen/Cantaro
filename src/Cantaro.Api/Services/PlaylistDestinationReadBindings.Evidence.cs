using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal sealed class PlaylistBindingEvidence(int ownerUserId, DateTimeOffset now)
{
    private readonly Dictionary<(Guid ObservationId, DateTimeOffset At), bool> usableInput = [];
    private readonly Dictionary<string, List<Guid>> assignments = new(StringComparer.Ordinal);

    public DateTimeOffset Now { get; } = now;
    public required Dictionary<Guid, TrackObservation> Observations { get; init; }
    public required HashSet<Guid> Tracks { get; init; }
    public HashSet<string> IndependentIds { get; } = new(StringComparer.Ordinal);
    public HashSet<string> CatalogConflicts { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, ProviderCatalogItem> SpotifyCatalog { get; } = new(StringComparer.Ordinal);
    public Dictionary<Guid, ProviderCatalogItem> CatalogById { get; } = [];
    public HashSet<string> ProtectedIds { get; init; } = new(StringComparer.Ordinal);

    public bool HasInput(TrackObservation observation, DateTimeOffset? at = null)
    {
        var date = at ?? Now;
        var key = (observation.Id, date);
        if (!usableInput.TryGetValue(key, out var usable))
            usableInput[key] = usable = observation.InputKind == ObservationInputKind.Public
                ? observation.OwnerUserId == ownerUserId && ownerUserId > 0
                    && observation.ProviderCatalogItemId is { } catalogId && CatalogById.TryGetValue(catalogId, out var source)
                    && source.SourceType == observation.SourceType && source.ExternalId == observation.ExternalId
                    && ProviderCatalogPolicy.ReadFacts(source, date) is not null
                : ObservationInput.Read(observation, ownerUserId, date) is not null;
        return usable;
    }

    public void AddCatalog(ProviderCatalogItem source)
    {
        CatalogById.Add(source.Id, source);
        if (source.SourceType == "spotify") SpotifyCatalog.Add(source.ExternalId, source);
        if (source.AssociationState == RecordingAssociationState.Conflicted) CatalogConflicts.Add(source.ExternalId);
        if (!ProviderCatalogPolicy.IsVerified(source, Now)) return;
        if (!assignments.TryGetValue(source.ExternalId, out var ids)) assignments[source.ExternalId] = ids = [];
        ids.Add(source.TrackId!.Value);
    }

    public bool HasAssignment(string id) => assignments.ContainsKey(id);

    public bool ConflictsWithAssignment(string id, Guid? trackId)
        => assignments.TryGetValue(id, out var ids) && ids.Any(id => id != trackId);

    public bool CanBind(PlaylistSyncItem item)
        => (item.TrackId is { } trackId ? Tracks.Contains(trackId) : item.ObservationId is not null)
            && (item.ObservationId is null || Observations.TryGetValue(item.ObservationId.Value, out var observation)
                && observation.TrackId == item.DestinationBinding!.ObservationTrackId
                && observation.OwnerUserId == ownerUserId)
            && !ConflictsWithAssignment(item.ExternalId!, item.TrackId);

    internal sealed record Inputs(
        List<PlaylistSyncItem> Choices, IReadOnlyList<PlaylistSyncItem> Membership,
        PlaylistSyncItem[] ScopedReads, PlaylistSyncItem[] DeferredReads, HashSet<string> ProtectedIds,
        ILookup<string, PlaylistSyncItem>? Legacy, ILookup<string, PlaylistSyncItem>? SpotifyReceipts,
        bool IncludeAliases);

    public static async Task<PlaylistBindingEvidence> LoadAsync(ApplicationDbContext db, ServicePlaylistMapping link,
        PlaylistBindingEntries entries, Inputs inputs, CancellationToken ct)
    {
        var observations = entries.Observations;
        var observationIds = inputs.Choices.Concat(inputs.Membership).Concat(inputs.ScopedReads)
            .Concat(inputs.Legacy?.SelectMany(group => group) ?? [])
            .Concat(inputs.SpotifyReceipts?.SelectMany(group => group) ?? [])
            .Select(item => item.ObservationId).OfType<Guid>().Distinct().Where(id => !observations.ContainsKey(id));
        foreach (var chunk in observationIds.Chunk(256))
        {
            var rows = await db.TrackObservations.AsNoTracking()
                .Where(item => item.OwnerUserId == link.UserId && chunk.Contains(item.Id)).ToListAsync(ct);
            foreach (var row in rows) observations[row.Id] = row;
        }
        foreach (var item in inputs.ScopedReads)
            if (item.ObservationId is { } id && (!observations.TryGetValue(id, out var observation)
                || observation.TrackId != item.ReadScope!.ObservationTrackId
                || observation.OwnerUserId != link.UserId)) throw PlaylistDestinationReadBindings.ChangedBinding("observation_changed");

        var tracks = entries.Tracks;
        foreach (var chunk in inputs.Choices.Select(item => item.TrackId).OfType<Guid>().Distinct()
            .Where(id => !tracks.Contains(id)).Chunk(256))
            tracks.UnionWith(await db.Tracks.AsNoTracking().Where(item => chunk.Contains(item.Id))
                .Select(item => item.Id).ToListAsync(ct));

        var aliasReadIds = !inputs.IncludeAliases || inputs.SpotifyReceipts is null ? []
            : inputs.SpotifyReceipts.SelectMany(group => group).Where(item => item.TrackId is not null)
                .GroupBy(item => item.TrackId).Where(group => group.Select(item => item.ExternalId).Distinct(StringComparer.Ordinal).Skip(1).Any())
                .SelectMany(group => group.Select(item => item.ExternalId!)).ToHashSet(StringComparer.Ordinal);
        var externalIds = inputs.Choices.Select(item => item.ExternalId!).Concat(inputs.ProtectedIds)
            .Concat(inputs.ScopedReads.Select(item => item.ExternalId).OfType<string>())
            .Concat(inputs.DeferredReads.Select(item => item.ExternalId).OfType<string>())
            .Concat(aliasReadIds).Concat(inputs.Legacy?.Select(group => group.Key) ?? []);
        var sources = new List<ProviderCatalogItem>();
        foreach (var keys in externalIds.Distinct(StringComparer.Ordinal).Chunk(256))
            sources.AddRange(await db.ProviderCatalogItems.AsNoTracking()
                .Where(item => item.SourceType == link.Service && keys.Contains(item.ExternalId)).ToListAsync(ct));

        var evidence = new PlaylistBindingEvidence(link.UserId, DateTimeOffset.UtcNow)
        {
            Observations = observations, Tracks = tracks, ProtectedIds = inputs.ProtectedIds
        };
        foreach (var source in sources) evidence.AddCatalog(source);
        if (inputs.SpotifyReceipts is not null)
        {
            var sourceCatalogIds = aliasReadIds.SelectMany(id => inputs.SpotifyReceipts[id])
                .Select(item => item.ObservationId).OfType<Guid>().Distinct()
                .Select(id => observations.GetValueOrDefault(id)?.ProviderCatalogItemId).OfType<Guid>().Distinct()
                .Where(id => !evidence.CatalogById.ContainsKey(id));
            foreach (var chunk in sourceCatalogIds.Chunk(256))
                foreach (var source in await db.ProviderCatalogItems.AsNoTracking().Where(item => chunk.Contains(item.Id)).ToListAsync(ct))
                    evidence.CatalogById.Add(source.Id, source);
        }
        evidence.IndependentIds.UnionWith(inputs.Membership.Where(item => item.ExternalId is { } externalId
            && inputs.ProtectedIds.Contains(externalId) && item.ObservationId is { } id
            && observations.TryGetValue(id, out var observation) && observation.SourceType == link.Service
            && observation.ExternalId == externalId && observation.TrackId == item.TrackId
            && evidence.HasInput(observation)).Select(item => item.ExternalId!));

        return evidence;
    }

}
