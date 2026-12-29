using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services;

internal static class PlaylistDestinationIdentityResolver
{
    // Coalesce lookups for the same recording across playlists in this API process.
    // Fixed stripes keep the lock set bounded as the library grows.
    private static readonly SemaphoreSlim[] LookupGates = Enumerable.Range(0, 128)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static async Task<string?> ResolveAsync(
        ApplicationDbContext dbContext,
        TrackMatchingOptions options,
        Func<Guid, TrackMatchSearchCandidate, CancellationToken, Task<Guid>> materializeObservationAsync,
        Func<Guid, Guid, CancellationToken, Task> reconcileObservationAsync,
        PlatformAccountContext account,
        string service,
        PlaylistEntry entry,
        Func<ObservationInput, CancellationToken, Task<IReadOnlyList<TrackMatchSearchCandidate>>> searchAsync,
        CancellationToken cancellationToken,
        bool allowSearch = true,
        Func<string, bool>? canSelect = null)
    {
        var identity = await dbContext.PlaylistEntries.AsNoTracking()
            .Where(item => item.Id == entry.Id && item.Playlist!.UserId == account.UserId)
            .Select(item => new { item.TrackId, item.TrackObservationId }).SingleOrDefaultAsync(cancellationToken);
        if (identity is null) return null;
        var key = identity.TrackObservationId ?? identity.TrackId ?? entry.Id;
        var gate = LookupGates[(int)((uint)HashCode.Combine(key, service) % (uint)LookupGates.Length)];
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await ResolveStoredAsync(dbContext, options, materializeObservationAsync,
                reconcileObservationAsync, account, service, entry, searchAsync, cancellationToken, allowSearch, canSelect);
        }
        finally { gate.Release(); }
    }

    private static async Task<string?> ResolveStoredAsync(
        ApplicationDbContext dbContext,
        TrackMatchingOptions options,
        Func<Guid, TrackMatchSearchCandidate, CancellationToken, Task<Guid>> materializeObservationAsync,
        Func<Guid, Guid, CancellationToken, Task> reconcileObservationAsync,
        PlatformAccountContext account,
        string service,
        PlaylistEntry entry,
        Func<ObservationInput, CancellationToken, Task<IReadOnlyList<TrackMatchSearchCandidate>>> searchAsync,
        CancellationToken cancellationToken, bool allowSearch, Func<string, bool>? canSelect)
    {
        var stored = await dbContext.PlaylistEntries.AsNoTracking()
            .Include(item => item.Playlist)
            .Include(item => item.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
            .Include(item => item.TrackObservation).ThenInclude(observation => observation!.Track)
                .ThenInclude(track => track!.ProviderItems)
            .Include(item => item.Track).ThenInclude(track => track!.ProviderItems)

            .SingleOrDefaultAsync(item => item.Id == entry.Id, cancellationToken);
        if (stored?.Playlist?.UserId != account.UserId)
            return null;

        var exactObservation = stored.TrackObservation;
        if (exactObservation is not null && (exactObservation.OwnerUserId != account.UserId
            || exactObservation.MatchStatus == TrackMatchingStatuses.NotMusic)) return null;
        var associations = new ProviderRecordingAssociations(dbContext, options);
        var ownedInput = ObservationInput.Read(exactObservation, account.UserId, DateTimeOffset.UtcNow);
        var track = stored.Track;
        var trackId = track?.Id;
        var canReuseObservation = exactObservation?.TrackId is not null
            && await associations.CanReuseObservationResultAsync(exactObservation, account.UserId, cancellationToken);
        if (exactObservation is { TrackId: not null } && !canReuseObservation
            && !ObservationInput.HasReviewedResult(exactObservation)
            && !ProviderRecordingAssociations.IsLegacyPrivateResult(exactObservation))
        {
            var observation = await dbContext.TrackObservations.SingleAsync(item => item.Id == exactObservation.Id, cancellationToken);
            if (observation.TrackId == exactObservation.TrackId && observation.MatchStatus == TrackMatchingStatuses.Matched
                && !ObservationInput.HasReviewedResult(observation))
            {
                ProviderRecordingAssociations.InvalidateResult(observation);
                await new PlaylistCanonicalReconciliationService(dbContext).ReconcileObservationAsync(observation.Id, null, cancellationToken);
                await dbContext.SaveChangesAsync(cancellationToken);
                await new TrackMatchQueue(dbContext, TimeProvider.System).EnqueueAsync(observation.Id, cancellationToken);
                await dbContext.SaveChangesAsync(cancellationToken);
            }
            return null;
        }

        TrackIdentityMatch? local = null;
        if (track is null && exactObservation is not null && ownedInput is not null)
        {
            if (canReuseObservation) track = exactObservation.Track;
            else
            {
                var parsed = TrackObservationParser.Parse(ownedInput);
                local = await new TrackIdentityResolver(dbContext, Options.Create(options)).ResolveExistingAsync(
                    new TrackIdentityQuery(exactObservation.SourceType, exactObservation.ExternalId,
                        ownedInput.Title, ownedInput.Artist, ownedInput.DurationSeconds,
                        Isrc: ownedInput.Metadata.Isrc, MusicBrainzRecordingId: ownedInput.Metadata.MbidRecording,
                        ArtistCredits: parsed.ArtistCredits, RawMetadata: JsonSerializer.Serialize(ownedInput.Metadata),
                        OwnerUserId: account.UserId, ExcludedObservationId: exactObservation.Id),
                    cancellationToken);
                track = local?.Track;
            }
            trackId = track?.Id;
        }
        if (trackId is not null && exactObservation is not null
            && stored.TrackId is null)
        {
            if (await WouldCombineRecoveryRowsAsync(trackId.Value)) return null;
            var sourceMapping = await dbContext.ProviderCatalogItems.AsNoTracking().SingleOrDefaultAsync(source =>
                source.SourceType == exactObservation.SourceType && source.ExternalId == exactObservation.ExternalId,
                cancellationToken);
            if (sourceMapping is { AssociationState: RecordingAssociationState.Conflicted }
                || ProviderCatalogPolicy.IsVerified(sourceMapping, DateTimeOffset.UtcNow)
                    && sourceMapping!.TrackId != trackId) return null;
            var observation = await dbContext.TrackObservations.SingleAsync(item => item.Id == exactObservation.Id, cancellationToken);
            if (observation.MatchStatus == TrackMatchingStatuses.NotMusic
                || (observation.TrackId is not null && observation.TrackId != trackId)) return null;
            observation.TrackId = trackId;
            observation.MatchStatus = TrackMatchingStatuses.Matched;
            observation.UpdatedAt = DateTimeOffset.UtcNow;
            if (local is not null && !ObservationInput.HasReviewedResult(observation))
                ObservationInput.RecordMatch(observation, local.Provenance(local.Kind == TrackIdentityMatchKind.ExactSource
                    ? ObservationMatchKind.ExactProvider : ObservationMatchKind.LocalMetadata));
            await reconcileObservationAsync(observation.Id, trackId.Value, cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            stored.TrackId = trackId;
            stored.Track = track;
            exactObservation.TrackId = trackId;
            exactObservation.MatchStatus = observation.MatchStatus;
            exactObservation.MatchProvenanceJson = observation.MatchProvenanceJson;
        }
        var authorizedId = await PlaylistDestinationIdentityEvidence.FindAsync(
            dbContext, account, service, stored, cancellationToken);
        if (authorizedId is not null && canSelect?.Invoke(authorizedId) != false) return authorizedId;
        if (!allowSearch || trackId is null && exactObservation is null) return null;

        var now = DateTimeOffset.UtcNow;
        var publicFacts = ProviderCatalogPolicy.SharedFacts(track, now);
        if (publicFacts is null && ownedInput is null && trackId is not null)
        {
            var usableIds = ObservationInput.Eligible(dbContext.TrackObservations.AsNoTracking(), now)
                .Where(input => input.OwnerUserId == account.UserId).Select(input => input.Id);
            var supportingInputs = dbContext.PlaylistEntries.AsNoTracking()
                .Where(item => item.TrackId == trackId && item.Playlist!.UserId == account.UserId
                    && item.TrackObservationId != null && usableIds.Contains(item.TrackObservationId.Value))
                .OrderBy(item => item.Id)
                .Include(item => item.TrackObservation).ThenInclude(input => input!.ProviderCatalogItem)
                .Select(item => item.TrackObservation);
            foreach (var supporting in await supportingInputs.ToListAsync(cancellationToken))
            {
                var input = ObservationInput.Read(supporting, account.UserId, now);
                if (string.IsNullOrWhiteSpace(input?.Title) || string.IsNullOrWhiteSpace(input.Artist)) continue;
                if (await associations.CanReuseObservationResultAsync(supporting!, account.UserId, cancellationToken))
                {
                    ownedInput = input;
                    break;
                }
            }
        }
        if (publicFacts is null && ownedInput is null && trackId is { } originalId)
            ownedInput = (await OwnedCandidateAnchorInput.LoadAsync(dbContext, account.UserId, [originalId], cancellationToken))
                .GetValueOrDefault(originalId);
        if (publicFacts is null && ownedInput is null && trackId is { } detachedId)
            ownedInput = (await OwnedDetachedTrackInput.LoadAsync(dbContext, account.UserId, detachedId, now, cancellationToken))
                .FirstOrDefault(input => !string.IsNullOrWhiteSpace(input.Title) && !string.IsNullOrWhiteSpace(input.Artist));
        var title = publicFacts?.Title ?? (ownedInput?.Title);
        var artist = publicFacts?.Artist ?? (ownedInput?.Artist);
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
            return null;

        var evidence = ownedInput ?? ObservationInput.FromFacts("cantaro", trackId!.Value.ToString(), publicFacts!);
        string? borrowedIsrc = null;
        if (service == "spotify" && ownedInput is not null && track is not null
            && (exactObservation?.TrackId is null || exactObservation.TrackId == track.Id))
        {
            var isrcs = VerifiedIsrcs(track.ProviderItems, now);
            var ownedIsrc = TrackIdentityResolver.NormalizeIsrc(ownedInput.Metadata.Isrc);
            if (isrcs.Length > 1 || isrcs.Length == 1 && ownedIsrc is not null && ownedIsrc != isrcs[0])
                return null;
            if (ownedIsrc is null && isrcs.Length == 1)
            {
                borrowedIsrc = isrcs[0];
                // ObservationInput owns its operation metadata. This does not update the stored observation.
                evidence.Metadata.Isrc = borrowedIsrc;
            }
        }
        var candidates = await searchAsync(evidence, cancellationToken);
        var assessment = Assess(evidence,
            candidates.Where(candidate => candidate.CandidateSource == service).ToArray(), options);
        // Check the winner before it can create a recording association. Keep all
        // candidates in the assessment so a collision cannot make a weaker match win.
        if (assessment.Accepted is not { } top || canSelect?.Invoke(top.Candidate.ExternalId) == false) return null;
        if (top.Candidate.ProviderCatalogItemId is not null
            && await associations.LoadCandidateAsync(top.Candidate, cancellationToken) is null) return null;

        var destination = dbContext.ProviderCatalogItems.Where(source =>
            source.SourceType == service && source.ExternalId == top.Candidate.ExternalId);
        // Keep EF relationship fixup for a canonical track materialized by local reconciliation.
        // The separate, untracked restriction check below determines export eligibility.
        var existing = await (trackId is null ? destination.AsNoTracking() : destination).SingleOrDefaultAsync(cancellationToken);
        var restrictions = await PlaylistDestinationIdentityEvidence.LoadRestrictionsAsync(dbContext, account.UserId,
            service, [top.Candidate.ExternalId], DateTimeOffset.UtcNow, cancellationToken);
        // An unresolved observation can use a verified mapping during materialization.
        var expectedTrackId = trackId ?? restrictions.GetValueOrDefault(top.Candidate.ExternalId);
        if (PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, top.Candidate.ExternalId, expectedTrackId))
            return null;

        if (borrowedIsrc is not null)
        {
            var current = DateTimeOffset.UtcNow;
            var sources = await ProviderCatalogPolicy.CurrentSources(dbContext.ProviderCatalogItems.AsNoTracking(), current)
                .Where(source => source.TrackId == trackId).ToListAsync(cancellationToken);
            var isrcs = VerifiedIsrcs(sources, current);
            if (isrcs.Length != 1 || isrcs[0] != borrowedIsrc) return null;
        }

        if (trackId is null)
        {
            if (exactObservation is null) return null;
            var selected = top.Candidate;
            var current = DateTimeOffset.UtcNow;
            if (selected.ProviderCatalogItemId is null && ProviderCatalogPolicy.IsVerified(existing, current)
                && ProviderCatalogPolicy.ReadFacts(existing, current) is { } facts)
            {
                selected = ProviderCatalogPolicy.Candidate(existing!, facts);
                if (!associations.Matches(evidence, selected)) return null;
            }
            trackId = await materializeObservationAsync(exactObservation.Id, selected, cancellationToken);
            if (await WouldCombineRecoveryRowsAsync(trackId.Value)) return null;
            restrictions = await PlaylistDestinationIdentityEvidence.LoadRestrictionsAsync(dbContext, account.UserId,
                service, [top.Candidate.ExternalId], DateTimeOffset.UtcNow, cancellationToken);
            if (PlaylistDestinationIdentityEvidence.IsRestricted(restrictions, top.Candidate.ExternalId, trackId))
                return null;
        }

        // Search selections and manual destination choices stay scoped to this
        // playlist. They never create a reusable provider-to-recording assertion.
        await dbContext.SaveChangesAsync(cancellationToken);
        return top.Candidate.ExternalId;

        // A daily lookup may now succeed, but it cannot authorize an export
        // if reconciliation would have to combine two protected entries.
        async Task<bool> WouldCombineRecoveryRowsAsync(Guid recordingId)
        {
            if (stored.Playlist.AllowDuplicateTracks || !await dbContext.PlaylistEntries.AsNoTracking()
                    .AnyAsync(item => item.PlaylistId == stored.PlaylistId && item.Id != stored.Id
                        && item.TrackId == recordingId, cancellationToken)) return false;
            var links = await dbContext.ServicePlaylistMappings.AsNoTracking()
                .Where(link => link.UserId == account.UserId && link.PlaylistId == stored.PlaylistId
                    && link.Service == "youtube" && link.State == "active").ToListAsync(cancellationToken);
            return links.Any(link => PlaylistCanonicalReconciliationService.ProtectsRecoveryRows(link, [stored]));
        }
    }

    private static string[] VerifiedIsrcs(IEnumerable<ProviderCatalogItem> sources, DateTimeOffset now)
        => sources.Where(source => ProviderCatalogPolicy.IsVerified(source, now))
            .Select(source => TrackIdentityResolver.NormalizeIsrc(ProviderCatalogPolicy.ReadFacts(source, now)?.Isrc))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    internal static PlaylistDestinationMatchAssessment Assess(
        ObservationInput evidence, IReadOnlyList<TrackMatchSearchCandidate> candidates, TrackMatchingOptions options)
    {
        var assessment = TrackMatchDecisionEngine.Evaluate(evidence, candidates, options);
        var decision = assessment.Decision;
        var ranked = decision.AcceptedCandidate is { Candidate.CandidateSource: "youtube" } selected
            ? assessment.Ranked.OrderByDescending(item => item == selected).ToArray() : assessment.Ranked;
        return new PlaylistDestinationMatchAssessment(ranked, decision.AcceptedCandidate,
            decision.AcceptedCandidate is not null ? "A matching recording was found."
                : assessment.Ranked.Count == 0 ? "No results were found on this platform."
                : DescribeCandidate(assessment.Ranked[0], options) ?? decision.ResolutionNotes);
    }

    internal static string? DescribeCandidate(TrackMatchScoredCandidate candidate, TrackMatchingOptions options)
    {
        if (candidate.IsPromotional)
            return candidate.AutoMatchEligibilityReason;
        if (candidate.ObservationMetadata.HasConflictingArtistEvidence || candidate.CandidateMetadata.HasConflictingArtistEvidence)
            return "The source has conflicting artist credits.";
        if (!candidate.HasCompatibleSemantics)
            return "This result has a different version or playback speed.";
        if (!candidate.IsAutoMatchEligible && !candidate.HasEquivalentArtistCredits
            && candidate.AutoMatchEligibilityReason.Contains("artist credits", StringComparison.OrdinalIgnoreCase))
        {
            var sourceCredits = candidate.ObservationMetadata.DisplayArtist ?? candidate.ObservationArtist;
            var resultCredits = candidate.Candidate.ArtistCredits.Count > 0
                ? string.Join(", ", candidate.Candidate.ArtistCredits)
                : candidate.Candidate.Artist ?? candidate.CandidateMetadata.DisplayArtist;
            return string.IsNullOrWhiteSpace(sourceCredits) || string.IsNullOrWhiteSpace(resultCredits)
                ? "The artist credits differ."
                : $"Source credits {sourceCredits}; this result credits {resultCredits}.";
        }
        if (candidate.Score < options.AutoMatchThreshold)
            return "Similarity is below the automatic matching threshold.";
        return null;
    }

    internal static IReadOnlyList<TrackMatchScoredCandidate> DistinctReviewCandidates(
        IReadOnlyList<TrackMatchScoredCandidate> ranked, TrackMatchingOptions options, int limit = 10)
    {
        return TrackMatchClusterer.BuildClusters(ranked, options.ClusterDurationToleranceSeconds)
            .Select(cluster => cluster.Representative).Take(limit).ToArray();
    }
}

internal sealed record PlaylistDestinationMatchAssessment(
    IReadOnlyList<TrackMatchScoredCandidate> Ranked,
    TrackMatchScoredCandidate? Accepted,
    string Reason);
