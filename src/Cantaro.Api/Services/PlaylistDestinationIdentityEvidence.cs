using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

// Shared eligibility for review and resolution. Global canonical mappings alone
// never authorize a destination ID for the requester.
internal static class PlaylistDestinationIdentityEvidence
{
    private const int BatchSize = 256;

    public static async Task<string?> FindAsync(ApplicationDbContext db, PlatformAccountContext account,
        string service, PlaylistEntry entry, CancellationToken ct, ServicePlaylistMapping? link = null)
    {
        var links = link is null
            ? await db.ServicePlaylistMappings.AsNoTracking().Include(item => item.ConnectedServiceAccount)
                .Where(item => item.PlaylistId == entry.PlaylistId && item.UserId == account.UserId
                    && item.Playlist!.UserId == account.UserId && item.Service == service
                    && item.ConnectedServiceAccountId == account.ConnectedServiceAccountId && item.State == "active")
                .ToListAsync(ct)
            : [link];
        var identities = await FindCoreAsync(db, account, service, [entry], links, ct);
        return identities.GetValueOrDefault(entry.Id);
    }

    // All evidence lives only for this operation. Proofs remain scoped to each
    // entry even when several entries share the same canonical track.
    public static Task<Dictionary<Guid, string>> FindManyAsync(ApplicationDbContext db,
        PlatformAccountContext account, string service, IReadOnlyList<PlaylistEntry> entries,
        ServicePlaylistMapping link, CancellationToken ct, IReadOnlyDictionary<Guid, PlaylistMatchingResult>? progress = null)
        => FindCoreAsync(db, account, service, entries, [link], ct, progress);

    private static async Task<Dictionary<Guid, string>> FindCoreAsync(ApplicationDbContext db,
        PlatformAccountContext account, string service, IReadOnlyList<PlaylistEntry> entries,
        IReadOnlyList<ServicePlaylistMapping> links, CancellationToken ct,
        IReadOnlyDictionary<Guid, PlaylistMatchingResult>? progress = null)
    {
        var savedByEntry = new Dictionary<Guid, List<PlaylistMatchingResult>>();
        foreach (var link in links)
        {
            if (!IsCurrentAccount(link, account, service)) continue;
            var linkProgress = progress ?? PlaylistMatchingProgress.Read(link.MatchingProgressJson);
            foreach (var entry in entries)
            {
                if (link.PlaylistId != entry.PlaylistId || !linkProgress.TryGetValue(entry.Id, out var saved)
                    || string.IsNullOrWhiteSpace(saved.ExternalId)
                    || !PlaylistMatchingProgress.CanReuse(saved, entry, link)) continue;
                if (!savedByEntry.TryGetValue(entry.Id, out var savedResults))
                    savedByEntry[entry.Id] = savedResults = [];
                savedResults.Add(saved);
            }
        }

        var assignments = await LoadRestrictionsAsync(db, account.UserId, service,
            savedByEntry.Values.SelectMany(items => items).Select(saved => saved.ExternalId!)
                .Concat(entries.Select(entry => entry.TrackObservation)
                    .OfType<TrackObservation>().Where(observation => observation.SourceType == service
                        && observation.OwnerUserId == account.UserId).Select(observation => observation.ExternalId)),
            DateTimeOffset.UtcNow, ct);

        string? FindSaved(PlaylistEntry entry, bool manualConfirmation)
        {
            if (!savedByEntry.TryGetValue(entry.Id, out var savedResults)) return null;
            return savedResults.FirstOrDefault(saved => saved.ManualConfirmation == manualConfirmation
                && !IsRestricted(assignments, saved.ExternalId!, entry.TrackId))?.ExternalId;
        }

        var identities = new Dictionary<Guid, string>();
        var remaining = new List<PlaylistEntry>();
        var associations = new ProviderRecordingAssociations(db);
        await associations.LoadReuseEvidenceAsync(entries.Select(entry => entry.TrackObservation)
            .OfType<TrackObservation>(), account.UserId, ct);
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.TrackObservation is { } attached
                && (attached.OwnerUserId != account.UserId || attached.MatchStatus == TrackMatchingStatuses.NotMusic))
                continue;
            var confirmed = FindSaved(entry, manualConfirmation: true);
            var observation = entry.TrackObservation;
            var trackId = entry.TrackId;
            if (confirmed is not null) identities[entry.Id] = confirmed;
            else if (trackId is not null && observation is not null
                && (observation.TrackId != trackId || (!ProviderRecordingAssociations.IsLegacyPrivateResult(observation)
                    && !await associations.CanReuseObservationResultAsync(observation, account.UserId, ct))))
                continue;
            else if (observation?.SourceType == service
                && ProviderCatalogPolicy.HasOwnedInput(observation, account.UserId)
                && (trackId is null || observation.TrackId == trackId)
                && !IsRestricted(assignments, observation.ExternalId, trackId))
                identities[entry.Id] = observation.ExternalId;
            else remaining.Add(entry);
        }

        var ownedByTrack = new Dictionary<Guid, string>();
        var rejectedKeys = RejectedKeys(db, account.UserId, service);
        var catalog = db.ProviderCatalogItems.AsNoTracking().Where(source => source.SourceType == service);
        var currentSources = ProviderCatalogPolicy.CurrentSources(catalog, DateTimeOffset.UtcNow);
        var conflictedKeys = catalog.Where(source => source.AssociationState == RecordingAssociationState.Conflicted)
            .Select(source => source.ExternalId);
        foreach (var trackIds in remaining.Select(entry => entry.TrackId)
            .OfType<Guid>().Distinct().Chunk(BatchSize))
        {
            var owned = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
                .ThenInclude(observation => observation!.ProviderCatalogItem)
                .Where(item => item.Playlist!.UserId == account.UserId && item.TrackId != null
                    && trackIds.Contains(item.TrackId.Value) && item.TrackObservation != null
                    && item.TrackObservation.SourceType == service && item.TrackObservation.TrackId == item.TrackId
                    && item.TrackObservation.OwnerUserId == account.UserId
                    && !rejectedKeys.Contains(item.TrackObservation.ExternalId)
                    && !conflictedKeys.Contains(item.TrackObservation.ExternalId)
                    && !currentSources.Any(source => source.ExternalId == item.TrackObservation.ExternalId
                        && source.TrackId != item.TrackId))
                .OrderBy(item => item.TrackObservation!.ExternalId).ToListAsync(ct);
            await associations.LoadReuseEvidenceAsync(owned.Select(member => member.TrackObservation!), account.UserId, ct);
            foreach (var member in owned)
                if (!ownedByTrack.ContainsKey(member.TrackId!.Value)
                    && await associations.CanReuseObservationResultAsync(member.TrackObservation!, account.UserId, ct))
                    ownedByTrack.TryAdd(member.TrackId!.Value, member.TrackObservation!.ExternalId);
        }
        var publicByTrack = new Dictionary<Guid, string>();
        foreach (var trackIds in remaining.Select(entry => entry.TrackId)
            .OfType<Guid>().Distinct().Chunk(BatchSize))
        {
            var sources = await db.ProviderCatalogItems.AsNoTracking()
                .Where(source => source.TrackId != null && trackIds.Contains(source.TrackId.Value) && source.SourceType == service
                    && source.AssociationState == RecordingAssociationState.Verified && !rejectedKeys.Contains(source.ExternalId))
                .OrderBy(source => source.ExternalId).ToListAsync(ct);
            foreach (var source in sources)
                if (ProviderCatalogPolicy.IsVerified(source, DateTimeOffset.UtcNow))
                    publicByTrack.TryAdd(source.TrackId!.Value, source.ExternalId);
        }
        foreach (var entry in remaining)
        {
            ct.ThrowIfCancellationRequested();
            var trackId = entry.TrackId;
            var externalId = trackId is { } id && ownedByTrack.TryGetValue(id, out var owned)
                ? owned : FindSaved(entry, manualConfirmation: false);
            if (externalId is null && trackId is { } canonicalTrackId)
                externalId = publicByTrack.GetValueOrDefault(canonicalTrackId);
            if (externalId is not null) identities[entry.Id] = externalId;
        }
        return identities;
    }

    // A null assignment blocks the ID outright. A verified assignment limits it to one track.
    internal static async Task<Dictionary<string, Guid?>> LoadRestrictionsAsync(ApplicationDbContext db, int userId,
        string service, IEnumerable<string> externalIds, DateTimeOffset now, CancellationToken ct)
    {
        var restrictions = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        var rejectedKeys = RejectedKeys(db, userId, service);
        foreach (var keys in externalIds.Distinct(StringComparer.Ordinal).Chunk(BatchSize))
        {
            var catalog = db.ProviderCatalogItems.AsNoTracking()
                .Where(source => source.SourceType == service && keys.Contains(source.ExternalId));
            var assignments = await ProviderCatalogPolicy.CurrentSources(catalog, now)
                .Select(source => new { source.ExternalId, source.TrackId })
                .Concat(catalog.Where(source => source.AssociationState == RecordingAssociationState.Conflicted)
                    .Select(source => new { source.ExternalId, TrackId = (Guid?)null }))
                .Concat(rejectedKeys.Where(id => keys.Contains(id)).Select(id => new { ExternalId = id, TrackId = (Guid?)null }))
                .ToListAsync(ct);
            foreach (var assignment in assignments)
                if (assignment.TrackId is null || !restrictions.ContainsKey(assignment.ExternalId))
                    restrictions[assignment.ExternalId] = assignment.TrackId;
        }
        return restrictions;
    }

    internal static bool IsRestricted(Dictionary<string, Guid?> restrictions, string externalId, Guid? trackId)
        => restrictions.TryGetValue(externalId, out var assigned) && (assigned is null || assigned != trackId);

    private static IQueryable<string> RejectedKeys(ApplicationDbContext db, int userId, string service)
        => db.TrackObservations.AsNoTracking().Where(observation => observation.OwnerUserId == userId
            && observation.SourceType == service && observation.MatchStatus == TrackMatchingStatuses.NotMusic)
            .Select(observation => observation.ExternalId);

    internal static bool IsCurrentAccount(ServicePlaylistMapping candidate, PlatformAccountContext account, string service)
        => candidate.State == "active" && IsReadAccount(candidate, account, service);

    internal static bool IsReadAccount(ServicePlaylistMapping candidate, PlatformAccountContext account, string service)
    {
        var connected = candidate.ConnectedServiceAccount;
        return candidate.UserId == account.UserId && candidate.Service == service
            && candidate.ConnectedServiceAccountId == account.ConnectedServiceAccountId
            && connected is not null && connected.UserId == account.UserId && connected.Service == service
            && connected.ConnectionState == "connected" && connected.ExternalAccountId == candidate.ExternalAccountId
            && (account.ExpectedExternalAccountId is not { } expected || expected == candidate.ExternalAccountId);
    }
}
