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
        ServicePlaylistMapping link, CancellationToken ct)
        => FindCoreAsync(db, account, service, entries, [link], ct);

    private static async Task<Dictionary<Guid, string>> FindCoreAsync(ApplicationDbContext db,
        PlatformAccountContext account, string service, IReadOnlyList<PlaylistEntry> entries,
        IReadOnlyList<ServicePlaylistMapping> links, CancellationToken ct)
    {
        var savedByEntry = new Dictionary<Guid, List<PlaylistMatchingResult>>();
        foreach (var link in links)
        {
            if (!IsCurrentAccount(link, account, service)) continue;
            var progress = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
            foreach (var entry in entries)
            {
                if (link.PlaylistId != entry.PlaylistId || !progress.TryGetValue(entry.Id, out var saved)
                    || string.IsNullOrWhiteSpace(saved.ExternalId)
                    || !PlaylistMatchingProgress.CanReuse(saved, entry, link)) continue;
                if (!savedByEntry.TryGetValue(entry.Id, out var savedResults))
                    savedByEntry[entry.Id] = savedResults = [];
                savedResults.Add(saved);
            }
        }

        // Restrict reassignment checks to keys from eligible proofs, never the
        // whole catalog. Keep all assignments so any conflicting track rejects it.
        var assignments = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        var rejectedKeys = db.TrackObservations.AsNoTracking().Where(observation =>
            observation.OwnerUserId == account.UserId && observation.SourceType == service
            && observation.MatchStatus == TrackMatchingStatuses.NotMusic).Select(observation => observation.ExternalId);
        foreach (var keys in savedByEntry.Values.SelectMany(items => items)
            .Select(saved => saved.ExternalId!).Distinct(StringComparer.Ordinal).Chunk(BatchSize))
        {
            var sources = await ProviderCatalogPolicy.CurrentSources(db.ProviderCatalogItems.AsNoTracking(), DateTimeOffset.UtcNow)
                .Where(source => source.SourceType == service && keys.Contains(source.ExternalId))
                .Select(source => new { source.ExternalId, source.TrackId })
                .Concat(rejectedKeys.Where(id => keys.Contains(id)).Select(id => new { ExternalId = id, TrackId = (Guid?)null }))
                .ToListAsync(ct);
            foreach (var source in sources)
            {
                if (source.TrackId is null)
                {
                    rejected.Add(source.ExternalId);
                    continue;
                }
                if (!assignments.TryGetValue(source.ExternalId, out var tracks))
                    assignments[source.ExternalId] = tracks = [];
                tracks.Add(source.TrackId!.Value);
            }
        }

        string? FindSaved(PlaylistEntry entry, bool manualConfirmation)
        {
            if (!savedByEntry.TryGetValue(entry.Id, out var savedResults)) return null;
            var trackId = entry.TrackId;
            return savedResults.FirstOrDefault(saved => saved.ManualConfirmation == manualConfirmation && !rejected.Contains(saved.ExternalId!)
                && (!assignments.TryGetValue(saved.ExternalId!, out var tracks)
                    || tracks.All(id => id == trackId)))?.ExternalId;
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
                && (trackId is null || observation.TrackId == trackId))
                identities[entry.Id] = observation.ExternalId;
            else remaining.Add(entry);
        }

        var ownedByTrack = new Dictionary<Guid, string>();
        foreach (var trackIds in remaining.Select(entry => entry.TrackId)
            .OfType<Guid>().Distinct().Chunk(BatchSize))
        {
            var owned = await db.PlaylistEntries.AsNoTracking().Include(item => item.TrackObservation)
                .ThenInclude(observation => observation!.ProviderCatalogItem)
                .Where(item => item.Playlist!.UserId == account.UserId && item.TrackId != null
                    && trackIds.Contains(item.TrackId.Value) && item.TrackObservation != null
                    && item.TrackObservation.SourceType == service && item.TrackObservation.TrackId == item.TrackId
                    && item.TrackObservation.OwnerUserId == account.UserId)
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
