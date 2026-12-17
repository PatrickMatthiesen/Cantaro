using System.Text.RegularExpressions;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>
/// Generates and ranks MediaTitle candidates for a MediaObservation.
/// Conservative by design: prefers explicit no-match over false positives.
/// </summary>
public class MediaObservationMatchingService(
    ApplicationDbContext dbContext,
    MediaProviderSeasonMappingService seasonMappingService,
    MediaRelationGraphRefreshQueue relationGraphRefreshQueue,
    ILogger<MediaObservationMatchingService> logger)
{
    private const decimal HighConfidenceThreshold = 0.85m;
    private const decimal LowConfidenceThreshold = 0.40m;
    private const int MaxTitleSuggestions = 50;
    private const int MaxIndexedCatalogTitles = 100;
    private const int MaxTitleWordProbes = 10;

    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly MediaProviderSeasonMappingService _seasonMappingService = seasonMappingService;
    private readonly MediaRelationGraphRefreshQueue _relationGraphRefreshQueue = relationGraphRefreshQueue;
    private readonly ILogger<MediaObservationMatchingService> _logger = logger;

    /// <summary>
    /// Runs candidate generation for the given observation and updates its
    /// MatchStatus, Candidates, and related fields. Saves changes.
    /// </summary>
    public async Task<MediaObservation> ProcessObservationAsync(
        Guid observationId,
        CancellationToken cancellationToken)
    {
        var observation = await _dbContext.MediaObservations
            .Include(o => o.Candidates)
            .Include(o => o.Episodes)
            .FirstOrDefaultAsync(o => o.Id == observationId, cancellationToken)
            ?? throw new InvalidOperationException($"MediaObservation {observationId} was not found.");

        return await ProcessObservationAsync(observation, cancellationToken);
    }

    internal async Task<MediaObservation> ProcessObservationAsync(
        MediaObservation observation,
        CancellationToken cancellationToken,
        bool reconsiderAutomaticMapping = false)
    {
        observation.MatchAttemptCount++;
        observation.LastMatchAttemptedAt = DateTimeOffset.UtcNow;
        observation.LastMatchError = null;
        observation.EpisodeOffset = null;
        observation.ResolvedProgress = null;

        try
        {
            if (MediaProviderSeasonMappingService.IsSupported(observation.SiteIdentifier))
            {
                // Run the read-only candidate search outside the global advisory lock when not
                // already inside an enclosing transaction, then re-verify mappings/coordinates
                // inside the lock before writing shared mappings or saving the observation.
                var prefetched = _dbContext.Database.CurrentTransaction is null
                    ? await PrefetchCandidateSearchAsync()
                    : null;
                return await _seasonMappingService.WithWriteAsync(() => MatchAsync(prefetched), cancellationToken);
            }

            return await MatchAsync(null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DbUpdateException
            and not System.Data.Common.DbException)
        {
            _logger.LogError("Candidate generation failed for MediaObservation {ObservationId}; failure type {FailureType}.",
                observation.Id, ex.GetType().Name);
            observation.LastMatchError = "Candidate generation failed.";
            observation.MatchStatus = MediaObservationStatuses.Pending;
            await SaveMatchAsync();
        }

        return observation;

        bool IsManualCoverageOverride(
            ProviderEpisodeResolution? mapping,
            List<MappedProviderEpisode>? coverage) =>
            coverage is not null && coverage.All(item => item.MappingSource == MediaProviderSeasonMappingSources.Manual)
            && (mapping is null || coverage.Any(item => item.MediaTitleId != mapping.Title.Id));

        bool CanUseExistingMapping(ProviderEpisodeResolution? mapping) =>
            mapping is not null && (mapping.Source == MediaProviderSeasonMappingSources.Manual
                || (!observation.IsCatalogObservation && !reconsiderAutomaticMapping));

        async Task<PrefetchedCandidateSearch?> PrefetchCandidateSearchAsync()
        {
            var mapping = await _seasonMappingService.ResolveAsync(observation, cancellationToken);
            var coverage = await MediaProviderSeasonMappingService.GetCatalogCoverageAsync(_dbContext, observation, cancellationToken);
            if (IsManualCoverageOverride(mapping, coverage) || CanUseExistingMapping(mapping))
            {
                return null;
            }

            var coordinates = await _seasonMappingService.GetCoordinatesAsync(observation, cancellationToken);
            var evaluation = await GenerateIndependentCandidatesAsync(observation, coordinates, coverage, cancellationToken);
            if (evaluation.IndexedSearchOverflow
                || evaluation.SeasonPlan is not null
                || (coverage is not null && (mapping is null || coverage.Any(item => item.MediaTitleId != mapping.Title.Id))))
            {
                return new PrefetchedCandidateSearch(coordinates, coverage, evaluation, null);
            }

            var orderedIndependent = OrderCandidates(evaluation.Candidates);
            var top = orderedIndependent.FirstOrDefault();
            var independentlyMatched = evaluation.SuggestionsComplete && top?.Score >= HighConfidenceThreshold
                && (orderedIndependent.Count == 1 || top.Score > orderedIndependent[1].Score);
            if (independentlyMatched || mapping is not null
                || top?.CandidateSource == MediaObservationCandidateSources.ProviderLinkExact)
            {
                return new PrefetchedCandidateSearch(coordinates, coverage, evaluation, null);
            }

            var librarySearch = await EvaluateLibraryCandidatesAsync(
                observation, coordinates, evaluation.PreferredExactIds, cancellationToken);
            return new PrefetchedCandidateSearch(coordinates, coverage, evaluation, librarySearch);
        }

        async Task<MediaObservation> MatchAsync(PrefetchedCandidateSearch? prefetched)
        {
            var mapping = await _seasonMappingService.ResolveAsync(observation, cancellationToken);
            var coverage = await MediaProviderSeasonMappingService.GetCatalogCoverageAsync(_dbContext, observation, cancellationToken);
            if (IsManualCoverageOverride(mapping, coverage))
            {
                MarkCatalogMatched();
                await SaveMatchAsync();
                return observation;
            }

            if (CanUseExistingMapping(mapping))
            {
                await ApplyExistingMappingAsync(mapping!);
            }
            else
            {
                var coordinates = await _seasonMappingService.GetCoordinatesAsync(observation, cancellationToken);
                var canReusePrefetch = prefetched is not null
                    && prefetched.Coordinates == coordinates
                    && CoverageEquals(prefetched.Coverage, coverage)
                    // Catalog metadata, exact links, and continuity can change while waiting for the lock.
                    // Recompute any decision that could establish a shared mapping.
                    && prefetched.Evaluation.SeasonPlan is null
                    && !prefetched.Evaluation.Candidates.Any(candidate => candidate.Score >= HighConfidenceThreshold);
                var evaluation = canReusePrefetch
                    ? prefetched!.Evaluation
                    : await GenerateIndependentCandidatesAsync(observation, coordinates, coverage, cancellationToken);
                var independent = canReusePrefetch
                    ? evaluation.Candidates.Select(CloneCandidate).ToList()
                    : evaluation.Candidates;
                if (evaluation.IndexedSearchOverflow)
                {
                    observation.ResetMatch();
                    observation.MatchStatus = MediaObservationStatuses.Ambiguous;
                    observation.ResolutionNotes = "Too many catalog titles share this alias. Review the match.";
                    ReplaceCandidates(observation, []);
                    await SaveMatchAsync();
                    return observation;
                }
                if (evaluation.SeasonPlan is { } plan)
                {
                    var ranges = plan.Ranges;
                    var agreesWithMapping = ranges.Count != 1 || mapping is null
                        || (mapping.Title.Id == ranges[0].MediaTitleId && mapping.EpisodeOffset == ranges[0].Offset);
                    var completeScan = ranges.Sum(range => (long)range.End - range.Start + 1)
                        == observation.Episodes.Select(episode => episode.EpisodeNumber).Distinct().Count();
                    if (ranges.Count > 0 && (completeScan && !plan.CoverageOnly
                        ? agreesWithMapping && await _seasonMappingService.EstablishSplitSeasonAsync(
                            observation, coordinates, ranges, cancellationToken)
                        : MatchesCatalogCoverage(observation, coverage, ranges)))
                    {
                        MarkCatalogMatched(ranges.Count == 1 ? ranges[0] : null);
                    }
                    else
                    {
                        SetAmbiguousSeason(independent);
                    }
                    await SaveMatchAsync();
                    return observation;
                }

                if (coverage is not null
                    && (mapping is null || coverage.Any(item => item.MediaTitleId != mapping.Title.Id)))
                {
                    MarkCatalogMatched();
                    await SaveMatchAsync();
                    return observation;
                }

                var orderedIndependent = OrderCandidates(independent);
                var top = orderedIndependent.FirstOrDefault();
                var independentlyMatched = evaluation.SuggestionsComplete && top?.Score >= HighConfidenceThreshold
                    && (orderedIndependent.Count == 1 || top.Score > orderedIndependent[1].Score);

                if (!independentlyMatched && mapping is not null)
                {
                    await ApplyExistingMappingAsync(mapping);
                }
                else
                {
                    var library = new List<MediaObservationCandidate>();
                    var libraryContinuities = new Dictionary<Guid, ContinuityComponent>();
                    var librarySearchComplete = true;
                    if (!independentlyMatched && top?.CandidateSource != MediaObservationCandidateSources.ProviderLinkExact)
                    {
                        var librarySearch = canReusePrefetch && prefetched!.LibrarySearch is not null
                            ? prefetched.LibrarySearch
                            : await EvaluateLibraryCandidatesAsync(
                                observation, coordinates, evaluation.PreferredExactIds, cancellationToken);
                        librarySearchComplete = librarySearch.Complete;
                        libraryContinuities = librarySearch.Continuities;
                        library = canReusePrefetch && prefetched!.LibrarySearch is not null
                            ? librarySearch.Candidates.Select(CloneCandidate).ToList()
                            : librarySearch.Candidates;
                    }
                    var privateMatch = library.FirstOrDefault();
                    if (!evaluation.SuggestionsComplete || !librarySearchComplete
                        || observation.IsCatalogObservation || privateMatch?.Score < HighConfidenceThreshold
                        || privateMatch?.Score < top?.Score
                        || (library.Count > 1 && privateMatch?.Score == library[1].Score))
                    {
                        privateMatch = null;
                    }

                    var candidates = independentlyMatched ? orderedIndependent : OrderCandidates(
                        privateMatch is null ? MergeCandidates(independent, library) :
                            MergeCandidates([privateMatch, .. independent], library));
                    if (privateMatch is not null)
                    {
                        candidates.Remove(privateMatch);
                        candidates.Insert(0, privateMatch);
                    }
                    ApplyMatchDecision(observation, candidates, independentlyMatched || privateMatch is not null);

                    if (observation.MatchStatus == MediaObservationStatuses.Matched
                        && observation.MediaTitleId is { } titleId)
                    {
                        var title = await _dbContext.MediaTitles.FindAsync([titleId], cancellationToken);
                        observation.MediaTitle = title;
                        var continuities = privateMatch is null ? evaluation.Continuities : libraryContinuities;
                        observation.EpisodeOffset = continuities.TryGetValue(titleId, out var component)
                            ? GetCandidateEpisodeOffset(component, titleId, ReadEpisodeEvidence(observation, coordinates))?.EpisodeOffset
                            : null;
                        var rawNumber = coordinates.EpisodeNumber;
                        if (rawNumber is null && MediaObservationProgressService.TryParseProgressHint(observation.ProgressHint, out var hint))
                        {
                            rawNumber = hint;
                        }

                        rawNumber ??= title?.EpisodeCount == 1 && string.Equals(title.Format, "ova", StringComparison.OrdinalIgnoreCase)
                            ? 1 : null;
                        var progress = (long?)rawNumber + (observation.EpisodeOffset ?? 0);
                        observation.ResolvedProgress = title?.IsCompletionOnly != true && progress is > 0 and <= int.MaxValue
                            ? (int)progress : null;
                        if (independentlyMatched && title is not null)
                        {
                            await EstablishMappingAsync(observation, title, observation.EpisodeOffset ?? 0,
                                MediaProviderSeasonMappingSources.Automatic, top!.Score, cancellationToken);
                            var effective = await _seasonMappingService.ResolveAsync(observation, cancellationToken);
                            if (effective is not null)
                            {
                                ApplyMapping(observation, effective);
                                await SaveMatchAsync();
                                return observation;
                            }
                        }
                    }
                    ReplaceCandidates(observation, candidates);
                }
            }

            await SaveMatchAsync();
            return observation;
        }

        void MarkCatalogMatched(SplitSeasonRange? range = null)
        {
            observation.ResetMatch();
            observation.MatchStatus = MediaObservationStatuses.Matched;
            observation.MediaTitleId = range?.MediaTitleId;
            observation.EpisodeOffset = range?.Offset;
            ReplaceCandidates(observation, []);
        }

        void SetAmbiguousSeason(List<MediaObservationCandidate> candidates)
        {
            observation.ResetMatch();
            observation.MatchStatus = MediaObservationStatuses.Ambiguous;
            observation.ResolutionNotes = "The catalog evidence does not establish one set of episode ranges for this season.";
            ReplaceCandidates(observation, OrderCandidates(candidates));
        }

        Task SaveMatchAsync()
        {
            observation.Touch(DateTimeOffset.UtcNow);
            return _dbContext.SaveChangesAsync(cancellationToken);
        }

        async Task ApplyExistingMappingAsync(ProviderEpisodeResolution mapping)
        {
            ApplyMapping(observation, mapping);
            if (mapping.Direct)
            {
                await EstablishDirectSuccessorAsync(observation, mapping.Title, mapping.EpisodeNumber, cancellationToken);
            }
        }
    }

    internal async Task<bool> EstablishMappingAsync(MediaObservation observation, MediaTitle title, int offset,
        string source, decimal confidence, CancellationToken cancellationToken)
    {
        var provider = observation.SiteIdentifier;
        if (!MediaProviderSeasonMappingService.IsSupported(provider))
        {
            return false;
        }

        if (title.IsCompletionOnly && observation.IsCatalogObservation && observation.Episodes.Count == 1)
        {
            await _seasonMappingService.EstablishCatalogDirectMappingsAsync(observation, title, offset, source,
                cancellationToken);
            return false;
        }

        // A catalog review can edit only the season identified by the reviewed scan.
        var coordinates = observation.IsCatalogObservation && source == MediaProviderSeasonMappingSources.Manual
            ? MediaProviderSeasonMappingService.GetObservedCoordinates(observation)
            : await _seasonMappingService.GetCoordinatesAsync(observation, cancellationToken);
        if (source == MediaProviderSeasonMappingSources.Automatic
            && (!observation.IsCatalogObservation || observation.Episodes.Count == 1)
            && coordinates.ConflictsWithEpisode(MediaProviderSeasonMappingService.GetObservedCoordinates(observation)))
        {
            return false;
        }

        var episodeId = MediaProviderSeasonMappingService.NormalizeId(observation.SiteMediaId);
        var hasWatchEpisode = !observation.IsCatalogObservation &&
            MediaDestinationUrlPolicy.TryNormalizePath(provider, observation.ObservedUrl, episodeId, out _);
        if (!hasWatchEpisode && observation.Episodes.Count == 0)
        {
            return false;
        }

        if (CanEstablishSeason(title, coordinates, hasWatchEpisode, observation))
        {
            return await _seasonMappingService.WithWriteAsync(async () =>
            {
                var (start, end) = await GetSeasonBoundsAsync(observation, title, coordinates, offset, cancellationToken);
                var mapping = await _seasonMappingService.EstablishAsync(provider, coordinates.SeriesId, coordinates.SeasonId,
                    coordinates.SeasonNumber, title.Id, offset, source, confidence, cancellationToken,
                    observation.SeasonTitle, start, end, observation.ObservedAt);
                if (mapping is not null && source == MediaProviderSeasonMappingSources.Manual)
                {
                    if (observation.IsCatalogObservation)
                    {
                        var episodeIds = observation.Episodes
                            .Select(episode => MediaProviderSeasonMappingService.NormalizeId(episode.ProviderEpisodeId))
                            .OfType<string>().Distinct().ToArray();
                        await _seasonMappingService.RemoveCoveredDirectMappingsAsync(mapping, episodeIds, cancellationToken);
                    }
                    else if (IsCanonicalEpisodeNumber(title,
                        MediaProviderSeasonMappingService.CanonicalNumber(mapping, coordinates.EpisodeNumber)))
                    {
                        await _dbContext.MediaProviderEpisodeMappings
                            .Where(row => row.Provider == provider && row.ProviderEpisodeId == episodeId)
                            .ExecuteDeleteAsync(cancellationToken);
                    }
                }
                return mapping is not null;
            }, cancellationToken);
        }
        else if (observation.IsCatalogObservation && !title.IsCompletionOnly)
        {
            await _seasonMappingService.EstablishCatalogDirectMappingsAsync(observation, title, offset, source,
                cancellationToken);
        }
        else if (hasWatchEpisode && (title.IsCompletionOnly || observation.ResolvedProgress is > 0))
        {
            if (!title.IsCompletionOnly && !IsCanonicalEpisodeNumber(title, observation.ResolvedProgress))
            {
                return false;
            }
            var written = await _seasonMappingService.EstablishDirectAsync(provider, episodeId!, title.Id,
                title.IsCompletionOnly ? null : observation.ResolvedProgress, source, cancellationToken, observation.ObservedAt);
            if (written)
            {
                await EstablishDirectSuccessorAsync(observation, title, observation.ResolvedProgress, cancellationToken);
            }
            return written;
        }
        return false;
    }

    private async Task EstablishDirectSuccessorAsync(MediaObservation observation, MediaTitle title,
        int? canonicalEpisode, CancellationToken cancellationToken)
    {
        var next = (long?)canonicalEpisode + 1;
        if (title.IsCompletionOnly || next is not { } nextNumber || !IsCanonicalEpisodeNumber(title, nextNumber)
            || await _seasonMappingService.GetSuccessorCoordinatesAsync(observation, cancellationToken) is not { } successor)
        {
            return;
        }

        var provider = observation.SiteIdentifier;
        var nextId = MediaProviderSeasonMappingService.NormalizeId(observation.NextEpisodeProviderId)!;
        var successorCoordinates = successor.Effective;
        var season = await _seasonMappingService.ResolveSeasonAsync(provider, successorCoordinates, cancellationToken);
        if (season is not null
            && MediaProviderSeasonMappingService.CanonicalNumber(season, successorCoordinates.EpisodeNumber) is { } mappedNumber
            && (season.MediaTitleId != title.Id || mappedNumber != nextNumber))
        {
            return;
        }

        await _seasonMappingService.EstablishDirectAsync(provider, nextId, title.Id, (int)nextNumber,
            MediaProviderSeasonMappingSources.Automatic, cancellationToken, observation.ObservedAt);
    }

    internal static bool IsCanonicalEpisodeNumber(MediaTitle title, long? number) =>
        number is > 0 and <= int.MaxValue && (title.EpisodeCount is not > 0 || number <= title.EpisodeCount);

    private static bool CanEstablishSeason(MediaTitle title, ProviderEpisodeCoordinates coordinates,
        bool hasWatchEpisode, MediaObservation observation) =>
        (hasWatchEpisode || observation.Episodes.Count > 0)
        && coordinates.SeriesId is not null
        && MediaProviderSeasonMappingService.SeasonKey(coordinates.SeasonId, coordinates.SeasonNumber) is not null
        && !title.IsCompletionOnly && (coordinates.EpisodeNumber is > 0 || !hasWatchEpisode);

    private async Task<(int? Start, int? End)> GetSeasonBoundsAsync(MediaObservation observation, MediaTitle title,
        ProviderEpisodeCoordinates coordinates, int offset, CancellationToken cancellationToken)
    {
        var evidence = ReadEpisodeEvidence(observation, coordinates);
        if (observation.SeasonTitle is not null
            && TryReadEpisodeRange(observation.SeasonTitle, out var rangeStart, out var rangeEnd)
            && evidence?.LowestEpisodeNumber >= rangeStart
            && (rangeEnd is null || evidence.HighestEpisodeNumber <= rangeEnd))
        {
            return (rangeStart, rangeEnd);
        }

        var existing = await _seasonMappingService.FindAsync(observation.SiteIdentifier, coordinates, cancellationToken);
        if (existing is not null
            && existing.ProviderSeasonKey == MediaProviderSeasonMappingService.SeasonKey(coordinates.SeasonId, coordinates.SeasonNumber)
            && (offset >= 0 || (existing.ProviderEpisodeStart is not null || existing.ProviderEpisodeEnd is not null)
                || MediaProviderSeasonMappingService.CanonicalNumber(existing, evidence?.HighestEpisodeNumber) is not null))
        {
            return (existing.ProviderEpisodeStart, existing.ProviderEpisodeEnd);
        }

        var first = 1L - offset;
        if (offset < 0 && first <= int.MaxValue)
        {
            var last = title.EpisodeCount is > 0 ? first + title.EpisodeCount - 1 : null;
            return ((int)first, last <= int.MaxValue ? (int?)last : null);
        }
        return (null, null);
    }

    internal void ApplyMapping(MediaObservation observation, ProviderEpisodeResolution mapping)
    {
        var title = _dbContext.MediaTitles.Local.FirstOrDefault(item => item.Id == mapping.Title.Id);
        if (title is null)
        {
            title = mapping.Title;
            // The detached resolution can include a mapping whose tracked copy is already present.
            _dbContext.Entry(title).State = EntityState.Unchanged;
        }
        var candidate = new MediaObservationCandidate
        {
            Id = Guid.NewGuid(), MediaObservationId = observation.Id,
            CandidateSource = mapping.Direct ? MediaObservationCandidateSources.ProviderEpisodeMappingExact
                : MediaObservationCandidateSources.ProviderSeasonMappingExact,
            MediaTitleId = title.Id, Title = title.CanonicalTitle, MediaKind = title.MediaKind,
            Score = 1m, Explanation = "Established provider mapping.", CreatedAt = DateTimeOffset.UtcNow
        };
        ReplaceCandidates(observation, [candidate]);
        ApplyMatchDecision(observation, [candidate], canAutoMatch: true);
        observation.MediaTitle = title;
        observation.EpisodeOffset = mapping.EpisodeOffset ?? (mapping.EpisodeNumber - observation.EpisodeNumber);
        observation.ResolvedProgress = mapping.EpisodeNumber;
    }

    internal static bool UsedSharedMapping(MediaObservation observation) =>
        observation.Candidates.Any(candidate => candidate.Id == observation.AcceptedCandidateId
            && candidate.CandidateSource is MediaObservationCandidateSources.ProviderSeasonMappingExact
                or MediaObservationCandidateSources.ProviderEpisodeMappingExact);

    private void ReplaceCandidates(MediaObservation observation, IReadOnlyCollection<MediaObservationCandidate> candidates)
    {
        _dbContext.MediaObservationCandidates.RemoveRange(observation.Candidates.ToList());
        observation.Candidates.Clear();
        _dbContext.MediaObservationCandidates.AddRange(candidates);
    }

    private async Task<CandidateEvaluation> GenerateIndependentCandidatesAsync(
        MediaObservation observation,
        ProviderEpisodeCoordinates coordinates, List<MappedProviderEpisode>? coverage, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(observation.SiteMediaId))
        {
            var exact = await FindByProviderLinkAsync(observation, observation.SiteMediaId, cancellationToken);
            if (exact.Count > 0)
            {
                return new(exact, new Dictionary<Guid, ContinuityComponent>(), null);
            }
        }

        var queryTitles = GetCandidateQueryTitles(observation);
        var seasonAliases = observation.IsCatalogObservation && MediaProviderSeasonMappingService.IsSupported(observation.SiteIdentifier)
            ? GetSplitSeasonAliases(observation, coordinates) : [];
        var submittedAliases = queryTitles.Select(NormalizeTitle).ToHashSet(StringComparer.Ordinal);
        submittedAliases.Remove(string.Empty);
        var variants = submittedAliases.Concat(seasonAliases).ToHashSet(StringComparer.Ordinal);
        if (coordinates.SeasonNumber is > 0 && !string.IsNullOrWhiteSpace(observation.SeriesTitle))
        {
            var series = NormalizeTitle(observation.SeriesTitle);
            variants.Add(FormattableString.Invariant($"{series} season {coordinates.SeasonNumber}"));
            variants.Add(FormattableString.Invariant($"{series} {coordinates.SeasonNumber}"));
        }
        variants.Remove(string.Empty);

        var aliases = variants.ToArray();
        var aliasKeys = aliases.Select(MediaTitleAlias.LookupKey).ToArray();
        var splitAliases = seasonAliases.ToArray();
        var splitKeys = splitAliases.Select(MediaTitleAlias.LookupKey).ToArray();
        var catalogIds = await _dbContext.MediaTitleAliases.AsNoTracking()
            .Where(alias => (aliasKeys.Contains(alias.NormalizedKey) && aliases.Contains(alias.NormalizedTitle))
                || (alias.SeasonFamilyKey != null && splitKeys.Contains(alias.SeasonFamilyKey)
                    && splitAliases.Contains(alias.SeasonFamily!)))
            .Select(alias => alias.MediaTitleId).Distinct().OrderBy(id => id)
            .Take(MaxIndexedCatalogTitles + 1).ToListAsync(cancellationToken);
        if (catalogIds.Count > MaxIndexedCatalogTitles)
        {
            return new([], [], null, IndexedSearchOverflow: true);
        }
        var catalog = catalogIds.Count == 0 ? [] : await _dbContext.MediaTitles.AsNoTracking()
            .Where(title => catalogIds.Contains(title.Id)).ToListAsync(cancellationToken);
        catalog = catalog.Where(title => IsCompatibleWithObservationSource(observation, title)).ToList();
        var indexedIds = catalog.Where(title => GetNormalizedTitles(title).Any(variants.Contains))
            .Select(title => title.Id).ToHashSet();
        var normalizedObservedTitle = NormalizeTitle(observation.ObservedTitle);
        var normalizedSeriesTitle = NormalizeTitle(observation.SeriesTitle ?? string.Empty);
        var exactIds = catalog.Where(title => GetNormalizedTitles(title).Any(submittedAliases.Contains)
                || IsExplicitNumberedSeasonAliasMatch(coordinates, normalizedObservedTitle, normalizedSeriesTitle, title))
            .Select(title => title.Id).ToHashSet();
        var anchors = seasonAliases.Count > 0
            ? catalog.Where(title => IsTvAnime(title) && GetNormalizedTitles(title).Any(alias =>
                    seasonAliases.Contains(alias) || ReadSplitPart(alias) is (var family, 1) && seasonAliases.Contains(family))
                && !GetSplitPartNumbers(title, seasonAliases).Any(number => number > 1)).ToList()
            : [];
        var families = anchors.ToDictionary(title => title.Id, title => GetSeasonFamilyAliases(title, observation, seasonAliases));
        catalog.RemoveAll(title => !indexedIds.Contains(title.Id) && !families.ContainsKey(title.Id));
        var continuities = await LoadCandidateContinuitiesAsync(
            observation, coordinates, catalog, catalog, queryTitles, cancellationToken);
        var candidates = ScoreCatalog();
        var seasonPlan = await EvaluateSeasonRangesAsync(observation, anchors, families, continuities, coverage, cancellationToken);
        var suggestionsComplete = true;
        var preferredExactIds = seasonPlan is null
            ? candidates.Where(candidate => candidate.Score >= HighConfidenceThreshold && exactIds.Contains(candidate.MediaTitleId))
                .Select(candidate => candidate.MediaTitleId).ToArray()
            : [];
        if (seasonPlan?.Ranges is [{ } single])
        {
            var title = continuities[single.MediaTitleId].Titles[single.MediaTitleId];
            candidates =
            [
                new MediaObservationCandidate
                {
                    Id = Guid.NewGuid(), MediaObservationId = observation.Id, MediaTitleId = title.Id,
                    CandidateSource = MediaObservationCandidateSources.CatalogTitleSearch, Title = title.CanonicalTitle,
                    MediaKind = title.MediaKind, Score = 0.95m, Explanation = "Verified season and episode range.",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ];
        }
        else if (preferredExactIds.Length > 0)
        {
            // Apply exact precedence after episode eligibility, including continuity candidates.
            candidates.RemoveAll(candidate => !exactIds.Contains(candidate.MediaTitleId));
        }
        else if (seasonPlan is null)
        {
            var (suggestions, complete) = await FindCatalogSuggestionsAsync(observation, queryTitles,
                catalog.Select(title => title.Id).ToHashSet(), cancellationToken);
            suggestionsComplete = complete;
            var missing = suggestions.Where(title => !continuities.ContainsKey(title.Id)).ToList();
            var additional = await LoadCandidateContinuitiesAsync(
                observation, coordinates, missing, [], queryTitles, cancellationToken);
            foreach (var (id, component) in additional)
            {
                continuities.TryAdd(id, component);
            }
            catalog.AddRange(suggestions);
            candidates = ScoreCatalog();
        }
        return new(candidates, continuities, seasonPlan, suggestionsComplete,
            preferredExactIds.Length == 0 ? null : preferredExactIds);

        List<MediaObservationCandidate> ScoreCatalog() => ScoreTitleCandidates(observation, coordinates,
            catalog.Concat(catalog.Where(title => continuities.ContainsKey(title.Id))
                .SelectMany(title => continuities[title.Id].Titles.Values)),
            queryTitles, MediaObservationCandidateSources.CatalogTitleSearch, continuities);
    }

    private async Task<Dictionary<Guid, ContinuityComponent>> LoadCandidateContinuitiesAsync(
        MediaObservation observation, ProviderEpisodeCoordinates coordinates, List<MediaTitle> titles,
        List<MediaTitle> exactTitles, IReadOnlyList<string> queryTitles, CancellationToken cancellationToken)
    {
        if (titles.Count == 0 || (ReadEpisodeEvidence(observation, coordinates) is null && !observation.IsCatalogObservation))
        {
            return [];
        }

        var continuities = await LoadContinuitiesAsync(titles.Select(title => title.Id).Distinct().ToArray(), cancellationToken);
        var queries = queryTitles.Select(NormalizeTitle).ToArray();
        var refreshIds = exactTitles.Concat(titles.Where(title =>
                queries.Any(query => ComputeTitleScore(query, title) >= HighConfidenceThreshold)))
            .Where(title => continuities.ContainsKey(title.Id))
            .SelectMany(title => continuities[title.Id].Titles.Keys).Distinct().ToArray();
        if (refreshIds.Length > 0)
        {
            await QueueMissingRelationGraphsAsync(observation.UserId, refreshIds, cancellationToken);
        }
        return continuities;
    }

    private async Task<(List<MediaTitle> Titles, bool Complete)> FindCatalogSuggestionsAsync(
        MediaObservation observation, IReadOnlyList<string> queryTitles, IReadOnlySet<Guid> indexedTitleIds,
        CancellationToken cancellationToken)
    {
        var normalizedQueries = queryTitles.Select(NormalizeTitle).ToArray();
        var words = new HashSet<string>(StringComparer.Ordinal);
        var matchingIds = new HashSet<Guid>();
        var complete = true;
        foreach (var query in normalizedQueries)
        {
            var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
            if (tokens.Length == 0)
            {
                continue;
            }
            // A title missing all n probes can score at most (wordCount - n) / wordCount.
            // Use the suggestion threshold because cumulative episode evidence can raise that score.
            var needed = (int)Math.Floor(tokens.Length * (1 - LowConfidenceThreshold)) + 1;
            complete &= needed <= MaxTitleWordProbes;
            words.UnionWith(tokens.OrderBy(token => token is "a" or "an" or "the" or "of" or "and" or "in" or "to" or "for")
                .Take(Math.Min(needed, MaxTitleWordProbes)));
        }
        foreach (var word in words)
        {
            var wordKey = MediaTitleAlias.LookupKey(word);
            var ids = await _dbContext.MediaTitleAliasWords.AsNoTracking()
                .Where(aliasWord => aliasWord.WordKey == wordKey).OrderBy(aliasWord => aliasWord.MediaTitleId)
                .Select(aliasWord => aliasWord.MediaTitleId).Take(MaxTitleSuggestions + 1).ToListAsync(cancellationToken);
            complete &= ids.Count <= MaxTitleSuggestions;
            matchingIds.UnionWith(ids.Take(MaxTitleSuggestions));
        }
        matchingIds.ExceptWith(indexedTitleIds);
        if (matchingIds.Count == 0)
        {
            return ([], complete);
        }

        var candidateIds = matchingIds.ToArray();
        var names = await _dbContext.MediaTitles.AsNoTracking()
            .Where(title => candidateIds.Contains(title.Id))
            .Select(title => new MediaTitle
            {
                Id = title.Id, CanonicalTitle = title.CanonicalTitle, OriginalTitle = title.OriginalTitle,
                Synonyms = title.Synonyms, MediaKind = title.MediaKind, Format = title.Format,
                PrimaryProgressDimension = title.PrimaryProgressDimension,
                ReleaseStatusDimension = title.ReleaseStatusDimension
            }).ToListAsync(cancellationToken);
        var ranked = names.Where(title => IsCompatibleWithObservationSource(observation, title))
            .Select(title => (title.Id, Score: normalizedQueries.Max(query => ComputeTitleScore(query, title))))
            .Where(item => item.Score >= LowConfidenceThreshold)
            .OrderByDescending(item => item.Score).ThenBy(item => item.Id)
            .Take(MaxTitleSuggestions + 1).ToList();
        var selected = ranked.Take(MaxTitleSuggestions).Select(item => item.Id).ToArray();
        var suggestions = await _dbContext.MediaTitles.AsNoTracking().Where(title => selected.Contains(title.Id))
            .ToListAsync(cancellationToken);
        return (suggestions, complete && ranked.Count <= MaxTitleSuggestions);
    }

    private static List<MediaObservationCandidate> OrderCandidates(IEnumerable<MediaObservationCandidate> candidates) =>
        candidates.Where(candidate => candidate.Score >= LowConfidenceThreshold)
            .OrderByDescending(candidate => candidate.Score).Take(10).ToList();

    private async Task<List<MediaObservationCandidate>> FindByProviderLinkAsync(
        MediaObservation observation,
        string siteMediaId,
        CancellationToken cancellationToken)
    {
        // Map site identifier → provider ID convention.
        var provider = MapSiteToProvider(observation.SiteIdentifier);
        if (provider is null)
        {
            return [];
        }

        var providerMediaIds = GetProviderMediaIdCandidates(provider, siteMediaId, observation.ObservedUrl);
        var links = await _dbContext.MediaProviderLinks
            .AsNoTracking()
            .Include(l => l.MediaTitle)
            .Where(link => link.Provider == provider && providerMediaIds.Contains(link.ExternalId))
            .ToListAsync(cancellationToken);

        return links
            .Where(link => link.MediaTitle is not null)
            .Select(link =>
            {
                _logger.LogDebug(
                    "Exact provider link match for observation {ObservationId}: {Provider}/{ProviderMediaId} → MediaTitle {MediaTitleId}.",
                    observation.Id,
                    provider,
                    link.ExternalId,
                    link.MediaTitleId);
                return new MediaObservationCandidate
                {
                    Id = Guid.NewGuid(),
                    MediaObservationId = observation.Id,
                    CandidateSource = MediaObservationCandidateSources.ProviderLinkExact,
                    MediaTitleId = link.MediaTitleId,
                    Provider = provider,
                    ProviderMediaId = link.ExternalId,
                    Title = link.MediaTitle!.CanonicalTitle,
                    MediaKind = link.MediaTitle.MediaKind,
                    Score = 0.97m,
                    Explanation = $"Exact provider link match: {provider}/{link.ExternalId}",
                    CreatedAt = DateTimeOffset.UtcNow
                };
            })
            .ToList();
    }

    internal static IReadOnlyList<string> GetProviderMediaIdCandidates(
        string provider,
        string siteMediaId,
        string observedUrl)
    {
        var normalizedId = siteMediaId.Trim();
        if (provider != MediaObservationSiteIdentifiers.MyAnimeList)
        {
            return [normalizedId];
        }

        if (normalizedId.StartsWith("anime:", StringComparison.OrdinalIgnoreCase))
        {
            return [$"anime:{normalizedId[6..]}" ];
        }

        if (normalizedId.StartsWith("manga:", StringComparison.OrdinalIgnoreCase))
        {
            return [$"manga:{normalizedId[6..]}" ];
        }

        if (Uri.TryCreate(observedUrl, UriKind.Absolute, out var uri))
        {
            var firstSegment = uri.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            if (firstSegment is "anime" or "manga")
            {
                return [$"{firstSegment}:{normalizedId}"];
            }
        }

        // A bare MAL number is ambiguous because anime and manga use separate ID
        // namespaces. Query both; equal exact matches remain ambiguous for review.
        return [$"anime:{normalizedId}", $"manga:{normalizedId}"];
    }

    private async Task<List<MediaTitle>> FindLibraryTitlesAsync(
        MediaObservation observation, IReadOnlyList<string> queryTitles, Guid[]? preferredExactIds,
        CancellationToken cancellationToken)
    {
        if (queryTitles.Count == 0)
        {
            return [];
        }

        var entries = _dbContext.MediaLibraryEntries.AsNoTracking().Where(entry => entry.UserId == observation.UserId);
        if (preferredExactIds is not null)
        {
            entries = entries.Where(entry => preferredExactIds.Contains(entry.MediaTitleId));
        }
        var titles = await entries
            .Select(entry => entry.MediaTitle!).Distinct().ToListAsync(cancellationToken);
        var aliases = queryTitles.Select(NormalizeTitle).ToArray();
        return titles.Where(title => IsCompatibleWithObservationSource(observation, title))
            .Select(title => (Title: title, Score: aliases.Max(alias => ComputeTitleScore(alias, title))))
            .Where(item => item.Score >= LowConfidenceThreshold)
            .OrderByDescending(item => item.Score).ThenBy(item => item.Title.Id).Take(MaxTitleSuggestions + 1)
            .Select(item => item.Title).ToList();
    }

    private static HashSet<string> GetSplitSeasonAliases(MediaObservation observation, ProviderEpisodeCoordinates coordinates)
    {
        var aliases = new HashSet<string>(StringComparer.Ordinal);
        if (coordinates.SeriesId is null
            || MediaProviderSeasonMappingService.SeasonKey(coordinates.SeasonId, coordinates.SeasonNumber) is null)
        {
            return aliases;
        }

        var series = NormalizeTitle(observation.SeriesTitle ?? string.Empty);
        var observed = NormalizeTitle(observation.ObservedTitle);
        var season = NormalizeTitle(observation.SeasonTitle ?? string.Empty);
        if (ReadSplitPart(observed) is not null || ReadSplitPart(season) is not null)
        {
            return aliases;
        }

        if (observed.Length > 0 && (series.Length > 0 ? observed != series : HasExplicitSeasonQualifier(observed)))
        {
            aliases.Add(observed);
        }

        if (series.Length > 0 && season.StartsWith(series + " ", StringComparison.Ordinal))
        {
            aliases.Add(season);
        }

        if (series.Length > 0 && coordinates.SeasonNumber is > 0)
        {
            var qualifier = FormattableString.Invariant($"season {coordinates.SeasonNumber}");
            var numberedTitle = $"{series} {qualifier}";
            if (season == qualifier || season == numberedTitle || observed == numberedTitle)
            {
                aliases.Remove(qualifier);
                aliases.Add(numberedTitle);
                aliases.Add(coordinates.SeasonNumber == 1
                    ? series : FormattableString.Invariant($"{series} {coordinates.SeasonNumber}"));
            }
            else if (coordinates.SeasonNumber == 1 && (season.Length == 0 || season == series))
            {
                aliases.Add(series);
            }
        }

        return aliases;
    }

    private static HashSet<string> GetSeasonFamilyAliases(
        MediaTitle title, MediaObservation observation, IReadOnlySet<string> seasonAliases)
    {
        var series = NormalizeTitle(observation.SeriesTitle ?? string.Empty);
        return GetNormalizedTitles(title)
            .Select(alias => ReadSplitPart(alias) is (var family, 1) ? family : alias)
            .Where(alias => alias != series || seasonAliases.Contains(alias))
            .ToHashSet(StringComparer.Ordinal);
    }

    private async Task<SeasonRangePlan?> EvaluateSeasonRangesAsync(
        MediaObservation observation, List<MediaTitle> anchors, Dictionary<Guid, HashSet<string>> families,
        Dictionary<Guid, ContinuityComponent> continuities, List<MappedProviderEpisode>? coverage,
        CancellationToken cancellationToken)
    {
        foreach (var anchor in anchors)
        {
            if (continuities.TryGetValue(anchor.Id, out var component) && component.IsVerified)
            {
                ExpandSeasonFamily(component, anchor.Id, families[anchor.Id]);
            }
        }

        var allFamilies = families.Values.SelectMany(names => names).Distinct().ToArray();
        var familyKeys = allFamilies.Select(MediaTitleAlias.LookupKey).ToArray();
        var partIds = allFamilies.Length == 0 ? [] : await _dbContext.MediaTitleAliases.AsNoTracking()
            .Where(alias => alias.SeasonFamilyKey != null && familyKeys.Contains(alias.SeasonFamilyKey)
                && allFamilies.Contains(alias.SeasonFamily!))
            .Select(alias => alias.MediaTitleId).Distinct().OrderBy(id => id)
            .Take(MaxIndexedCatalogTitles + 1).ToListAsync(cancellationToken);
        if (partIds.Count > MaxIndexedCatalogTitles)
        {
            return new([]);
        }
        var parts = partIds.Count == 0 ? [] : await _dbContext.MediaTitles.AsNoTracking()
            .Where(title => partIds.Contains(title.Id)).ToListAsync(cancellationToken);

        var hasParts = false;
        foreach (var anchor in anchors)
        {
            if (!continuities.TryGetValue(anchor.Id, out var component))
            {
                continue;
            }

            var family = families[anchor.Id];
            var laterParts = component.Titles.Values.Concat(parts)
                .Where(title => title.Id != anchor.Id && IsTvAnime(title)
                    && GetSplitPartNumbers(title, family).Any(number => number > 1))
                .Select(title => title.Id).Distinct().ToArray();
            if (laterParts.Length == 0)
            {
                continue;
            }

            hasParts = true;
            if (!component.IsVerified || laterParts.Any(id => !component.Titles.ContainsKey(id)))
            {
                await QueueMissingRelationGraphsAsync(observation.UserId,
                    component.Titles.Keys.Union(laterParts).ToArray(), cancellationToken,
                    component.NeedsSnapshotRefresh ? anchor.Id : null);
            }
            else if (anchors.Count == 1)
            {
                return FitSeasonRanges(observation, component, anchor.Id, family, coverage) ?? new([]);
            }
        }

        return hasParts ? new([]) : null;
    }

    private static void ExpandSeasonFamily(ContinuityComponent component, Guid anchorId, HashSet<string> family)
    {
        var number = 2;
        foreach (var title in component.OrderedTitleIds.SkipWhile(id => id != anchorId).Skip(1)
            .Select(id => component.Titles[id]).Where(IsTvAnime))
        {
            var aliases = GetNormalizedTitles(title).Select(ReadSplitPart).OfType<(string Season, int Number)>().ToArray();
            if (!GetSplitPartNumbers(title, family).SetEquals([number]))
            {
                break;
            }
            family.UnionWith(aliases.Where(alias => alias.Number == number).Select(alias => alias.Season));
            number++;
        }
    }

    private static long? GetSplitAbsoluteStart(ContinuityComponent component, Guid anchorId)
    {
        if (!component.IsComplete || !component.OrderedTitleIds.Contains(anchorId))
        {
            return null;
        }

        return GetPrecedingTvEpisodeCount(component, anchorId) + 1;
    }

    private static SeasonRangePlan? FitSeasonRanges(MediaObservation observation,
        ContinuityComponent component, Guid anchorId, IReadOnlySet<string> familyAliases, List<MappedProviderEpisode>? coverage)
    {
        var tvTitles = component.OrderedTitleIds.Select(id => component.Titles[id]).Where(IsTvAnime).ToList();
        var anchorIndex = tvTitles.FindIndex(title => title.Id == anchorId);
        var partNumbers = tvTitles.Select(title => GetSplitPartNumbers(title, familyAliases)).ToList();
        if (anchorIndex < 0 || partNumbers.Take(anchorIndex).Any(parts => parts.Count > 0))
        {
            return null;
        }

        var lastPartIndex = anchorIndex;
        while (lastPartIndex + 1 < tvTitles.Count
            && partNumbers[lastPartIndex + 1].SetEquals([lastPartIndex - anchorIndex + 2]))
        {
            lastPartIndex++;
        }

        if (lastPartIndex == anchorIndex || partNumbers.Skip(lastPartIndex + 1).Any(parts => parts.Count > 0)
            || observation.Episodes.Any(episode => !IsRegularCatalogEpisode(observation.SiteIdentifier, episode)))
        {
            return null;
        }

        if (observation.Episodes.Count == 0)
        {
            return null;
        }

        var first = observation.Episodes.Min(episode => episode.EpisodeNumber);
        var last = observation.Episodes.Max(episode => episode.EpisodeNumber);
        var season = tvTitles.GetRange(anchorIndex, lastPartIndex - anchorIndex + 1);
        var interveningTitles = component.OrderedTitleIds.SkipWhile(id => id != anchorId)
            .TakeWhile(id => id != season[^1].Id).Select(id => component.Titles[id]);
        if (interveningTitles.Any(title => !IsTvAnime(title) && !IsOva(title))
            || season.Any(title => title.EpisodeCount is not > 0
            || !MediaProviderSeasonMappingService.IsCompatibleTarget(title, numbered: true)))
        {
            return null;
        }

        var local = FindSlice(1);
        var movieBreaksSeason = component.IncomingMovieEdges is { Count: > 0 } movieEdges
            && (movieEdges.Contains(season[^1].Id) || interveningTitles.Any(title => movieEdges.Contains(title.Id)));
        var absoluteStart = movieBreaksSeason ? null : GetSplitAbsoluteStart(component, anchorId);
        if (absoluteStart is null && first != 1)
        {
            return local.Count > 0 && MatchesCatalogCoverage(observation, coverage, local)
                ? new(local, CoverageOnly: true) : null;
        }
        var absolute = absoluteStart is > 1 ? FindSlice(absoluteStart.Value) : [];
        if (local.Count > 0 && absolute.Count > 0)
        {
            var localCovered = MatchesCatalogCoverage(observation, coverage, local);
            var absoluteCovered = MatchesCatalogCoverage(observation, coverage, absolute);
            return localCovered == absoluteCovered ? null
                : new(localCovered ? local : absolute, CoverageOnly: true);
        }

        return new(local.Count > 0 ? local : absolute);

        List<SplitSeasonRange> FindSlice(long start)
        {
            if (first < start)
            {
                return [];
            }

            var result = new List<SplitSeasonRange>();
            foreach (var title in season)
            {
                var end = start + title.EpisodeCount!.Value - 1;
                if (end >= first && start <= last && end <= int.MaxValue)
                {
                    result.Add(new(title.Id, (int)start, (int)end));
                }
                if (end >= last)
                {
                    return result;
                }
                start = end + 1;
            }
            return [];
        }
    }

    private static bool IsRegularCatalogEpisode(string provider, MediaObservationEpisode episode) =>
        episode.EpisodeNumber > 0
        && MediaDestinationUrlPolicy.TryNormalizePath(provider, episode.ProviderUrl,
            MediaProviderSeasonMappingService.NormalizeId(episode.ProviderEpisodeId), out _)
        && !IsExcludedCatalogEpisodeTitle(episode.EpisodeTitle);

    internal static bool IsExcludedCatalogEpisodeTitle(string? title) =>
        Regex.IsMatch(title ?? string.Empty, @"\brecap\b|\b(?:episode|ep|e)[\s_-]*\d+\.\d+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool MatchesCatalogCoverage(MediaObservation observation, List<MappedProviderEpisode>? coverage,
        IReadOnlyList<SplitSeasonRange> ranges)
    {
        if (coverage is null)
        {
            return false;
        }
        var byId = coverage.ToDictionary(item => item.Episode.ProviderEpisodeId, StringComparer.Ordinal);
        return observation.Episodes.All(episode =>
            MediaProviderSeasonMappingService.NormalizeId(episode.ProviderEpisodeId) is { } id
            && byId.TryGetValue(id, out var mapped)
            && ranges.Any(range => episode.EpisodeNumber >= range.Start && episode.EpisodeNumber <= range.End
                && mapped.MediaTitleId == range.MediaTitleId && mapped.EpisodeNumber == episode.EpisodeNumber + range.Offset));
    }

    private static HashSet<int> GetSplitPartNumbers(MediaTitle title, IReadOnlySet<string> seasonAliases) =>
        GetNormalizedTitles(title).Select(ReadSplitPart)
            .Where(part => part.HasValue && seasonAliases.Contains(part.Value.Season))
            .Select(part => part!.Value.Number)
            .ToHashSet();

    private static (string Season, int Number)? ReadSplitPart(string normalizedTitle) =>
        MediaTitleAlias.ReadSeasonPart(normalizedTitle);

    private static List<MediaObservationCandidate> ScoreTitleCandidates(
        MediaObservation observation,
        ProviderEpisodeCoordinates coordinates,
        IEnumerable<MediaTitle> titles,
        IReadOnlyList<string> queryTitles,
        string source,
        IReadOnlyDictionary<Guid, ContinuityComponent> continuities)
    {
        var result = new List<MediaObservationCandidate>();
        var candidateTitles = titles.DistinctBy(title => title.Id).ToList();
        var normalizedQueries = queryTitles
            .Select(NormalizeTitle)
            .Where(query => !string.IsNullOrWhiteSpace(query))
            .ToList();
        var catalogEvidence = ReadEpisodeEvidence(observation, coordinates);
        var hasProviderSeasonContext = coordinates.SeasonId is not null || coordinates.SeasonNumber is > 0;
        var normalizedObservedTitle = NormalizeTitle(observation.ObservedTitle);
        var normalizedSeriesTitle = NormalizeTitle(observation.SeriesTitle ?? string.Empty);
        var hasSeasonSpecificObservedTitle = hasProviderSeasonContext
            && !string.IsNullOrWhiteSpace(normalizedObservedTitle)
            && (string.IsNullOrWhiteSpace(normalizedSeriesTitle)
                ? HasExplicitSeasonQualifier(normalizedObservedTitle)
                : !string.Equals(normalizedObservedTitle, normalizedSeriesTitle, StringComparison.Ordinal));
        var strongSeasonTitleIds = candidateTitles
            .Where(title => IsCompatibleWithObservationSource(observation, title))
            .Where(title => HasStrongSeasonTitleEvidence(
                hasProviderSeasonContext,
                hasSeasonSpecificObservedTitle,
                observation,
                coordinates,
                normalizedObservedTitle,
                normalizedSeriesTitle,
                title,
                catalogEvidence))
            .Select(title => title.Id)
            .ToHashSet();
        foreach (var title in candidateTitles)
        {
            if (!IsCompatibleWithObservationSource(observation, title))
            {
                continue;
            }

            var offsetEvidence = continuities.TryGetValue(title.Id, out var component)
                ? GetCandidateEpisodeOffset(component, title.Id, catalogEvidence)
                : null;
            if (catalogEvidence?.HighestEpisodeNumber is > 0
                && title.EpisodeCount is > 0 && offsetEvidence is null)
            {
                continue;
            }

            var score = normalizedQueries
                .Select(query => ComputeTitleScore(query, title))
                .DefaultIfEmpty(0m)
                .Max();
            var hasStrongSeasonTitleEvidence = strongSeasonTitleIds.Contains(title.Id);

            if (hasStrongSeasonTitleEvidence)
            {
                // Strong evidence is an exact provider-to-catalog equivalence,
                // even when their surface forms differ (for example,
                // "Dr. STONE Season 2" and the AniList synonym "Dr. STONE 2").
                score = Math.Max(score, 0.95m);
            }

            if (catalogEvidence?.HighestEpisodeNumber is > 0
                && offsetEvidence is { EpisodeOffset: < 0 }
                && score >= LowConfidenceThreshold)
            {
                score = Math.Max(score, Math.Min(0.94m, score + 0.45m));
            }

            if (offsetEvidence?.IsAmbiguous == true
                && !hasStrongSeasonTitleEvidence)
            {
                // Title text may discover a franchise candidate, but it cannot
                // establish which provider season maps to which graph node.
                score = Math.Min(score, HighConfidenceThreshold - 0.01m);
            }

            if (hasProviderSeasonContext
                && catalogEvidence?.HighestEpisodeNumber is > 0
                && title.EpisodeCount is null
                && !hasStrongSeasonTitleEvidence)
            {
                // Unknown bounds cannot prove that provider episode numbers map
                // into this canonical title, so do not establish a mapping yet.
                score = Math.Min(score, HighConfidenceThreshold - 0.01m);
            }

            if (hasProviderSeasonContext
                && strongSeasonTitleIds.Count > 0
                && !hasStrongSeasonTitleEvidence)
            {
                // A provider's base series title is useful for discovering the
                // franchise, but it must not outrank the season-specific title.
                // Season ordinals alone are not stable enough to identify a
                // canonical graph node.
                score = Math.Min(score, HighConfidenceThreshold - 0.01m);
            }

            if (score < 0.01m)
            {
                continue;
            }

            result.Add(new MediaObservationCandidate
            {
                Id = Guid.NewGuid(),
                MediaObservationId = observation.Id,
                CandidateSource = source,
                MediaTitleId = title.Id,
                Title = title.CanonicalTitle,
                MediaKind = title.MediaKind,
                Score = score,
                Explanation = offsetEvidence is { } episodeEvidence
                    ? $"Title and episode-range evidence ({source}, offset {episodeEvidence.EpisodeOffset}): {score:P0}"
                    : $"Title similarity ({source}): {score:P0}",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        return result;
    }

    private static List<string> GetCandidateQueryTitles(MediaObservation observation)
    {
        var titles = new List<string>();
        AddTitle(titles, observation.SeriesTitle);
        AddTitle(titles, observation.ObservedTitle);
        return titles;
    }

    private static CatalogEvidence? ReadEpisodeEvidence(MediaObservation observation, ProviderEpisodeCoordinates coordinates)
    {
        if (!string.Equals(
                observation.SiteIdentifier,
                MediaObservationSiteIdentifiers.Crunchyroll,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var episodeNumbers = observation.Episodes
            .Where(episode => episode.EpisodeNumber > 0)
            .Select(episode => episode.EpisodeNumber)
            .ToList();
        if (coordinates.EpisodeNumber is > 0)
        {
            episodeNumbers.Add(coordinates.EpisodeNumber.Value);
        }

        var lowestEpisodeNumber = episodeNumbers.Count > 0 ? episodeNumbers.Min() : (int?)null;
        var highestEpisodeNumber = episodeNumbers.Count > 0 ? episodeNumbers.Max() : (int?)null;
        return highestEpisodeNumber > 0 || coordinates.SeasonNumber is > 0
            ? new CatalogEvidence(coordinates.SeasonNumber, lowestEpisodeNumber, highestEpisodeNumber)
            : null;
    }

    private static CandidateOffsetEvidence? GetCandidateEpisodeOffset(
        ContinuityComponent continuity, Guid candidateId, CatalogEvidence? evidence)
    {
        if (evidence?.LowestEpisodeNumber is not > 0 || evidence.HighestEpisodeNumber is not > 0
            || !continuity.Titles.TryGetValue(candidateId, out var title) || title.EpisodeCount is not > 0)
        {
            return null;
        }

        var directFits = evidence.HighestEpisodeNumber.Value <= title.EpisodeCount.Value;
        var offset = directFits ? 0 : TryGetCumulativeOffset(continuity, candidateId, evidence);
        if (offset is null)
        {
            return null;
        }

        var multipleViableTitles = continuity.Titles.Values.Count(item =>
            (!IsTvAnime(title) || IsTvAnime(item))
            && item.EpisodeCount is > 0 && evidence.HighestEpisodeNumber.Value <= item.EpisodeCount.Value) > 1;
        return new(offset.Value, !continuity.IsComplete || (directFits && multipleViableTitles));
    }

    private async Task QueueMissingRelationGraphsAsync(
        int userId,
        IReadOnlyCollection<Guid> mediaTitleIds,
        CancellationToken cancellationToken,
        Guid? repairAnchor = null)
    {
        var missingLinks = await _dbContext.MediaProviderLinks
            .AsNoTracking()
            .Where(link => mediaTitleIds.Contains(link.MediaTitleId)
                && link.Provider == "anilist"
                && (link.RelationsLastVerifiedAt == null || link.MediaTitleId == repairAnchor))
            .Select(link => new { link.ExternalId, link.MediaTitleId, link.RelationsSnapshotId })
            .ToListAsync(cancellationToken);
        foreach (var link in missingLinks)
        {
            _relationGraphRefreshQueue.Enqueue(userId, "anilist", link.ExternalId,
                repairSnapshot: link.MediaTitleId == repairAnchor,
                expectedSnapshotId: link.RelationsSnapshotId);
        }
    }

    private static int? TryGetCumulativeOffset(
        ContinuityComponent continuity,
        Guid candidateId,
        CatalogEvidence evidence)
    {
        if (!continuity.IsComplete || !IsTvAnime(continuity.Titles.GetValueOrDefault(candidateId)))
        {
            return null;
        }

        if (!continuity.OrderedTitleIds.Contains(candidateId)
            || GetPrecedingTvEpisodeCount(continuity, candidateId) is not { } precedingCount)
        {
            return null;
        }

        var localLowest = evidence.LowestEpisodeNumber!.Value - precedingCount;
        var localHighest = evidence.HighestEpisodeNumber!.Value - precedingCount;
        var candidateCount = continuity.Titles[candidateId].EpisodeCount!.Value;
        return localLowest > 0 && localHighest <= candidateCount ? -(int)precedingCount : null;
    }

    private static long? GetPrecedingTvEpisodeCount(ContinuityComponent component, Guid titleId)
    {
        long count = 0;
        foreach (var id in component.OrderedTitleIds)
        {
            if (component.IncomingMovieEdges?.Contains(id) == true)
            {
                return null;
            }
            if (id == titleId)
            {
                return count;
            }
            var predecessor = component.Titles[id];
            if (IsOva(predecessor))
            {
                continue;
            }
            if (!IsTvAnime(predecessor) || predecessor.EpisodeCount is not > 0)
            {
                return null;
            }
            count += predecessor.EpisodeCount.Value;
        }
        return null;
    }

    private async Task<Dictionary<Guid, ContinuityComponent>> LoadContinuitiesAsync(
        IReadOnlyCollection<Guid> seedTitleIds,
        CancellationToken cancellationToken)
    {
        const int maxNeighborsPerComponent = 50;
        var seeds = seedTitleIds.ToHashSet();
        var groups = seeds.ToDictionary(id => id, id => new HashSet<Guid> { id });
        var frontier = seeds.ToHashSet();
        var relationsById = new Dictionary<Guid, MediaTitleRelation>();

        while (frontier.Count > 0)
        {
            var frontierIds = frontier.Where(id => NeighborCount(groups[id]) <= maxNeighborsPerComponent).ToArray();
            if (frontierIds.Length == 0)
            {
                break;
            }
            var relations = await _dbContext.MediaTitleRelations
                .AsNoTracking()
                .Where(relation => relation.SourceProvider == "anilist"
                    && (relation.RelationType == MediaRelationTypes.Prequel
                        || relation.RelationType == MediaRelationTypes.Sequel)
                    && (frontierIds.Contains(relation.MediaTitleId)
                        || frontierIds.Contains(relation.RelatedMediaTitleId))
                    && relation.MediaTitle!.MediaKind == MediaKinds.Anime
                    && relation.RelatedMediaTitle!.MediaKind == MediaKinds.Anime
                    && relation.MediaTitle.Format!.ToLower() != MediaFormats.Movie
                    && relation.RelatedMediaTitle.Format!.ToLower() != MediaFormats.Movie)
                .ToListAsync(cancellationToken);
            frontier.Clear();
            foreach (var relation in relations)
            {
                relationsById[relation.Id] = relation;
                Visit(relation.MediaTitleId, relation.RelatedMediaTitleId);
            }
        }

        var titleIds = groups.Keys.ToArray();
        // Movies stay outside the TV graph. An incoming movie still makes cumulative numbering uncertain.
        var incomingMovieEdges = (await _dbContext.MediaTitleRelations.AsNoTracking()
            .Where(relation => relation.SourceProvider == "anilist"
                && ((relation.RelationType == MediaRelationTypes.Prequel && titleIds.Contains(relation.MediaTitleId)
                        && (relation.RelatedMediaTitle!.MediaKind == MediaKinds.Movie
                            || relation.RelatedMediaTitle.Format!.ToLower() == MediaFormats.Movie))
                    || (relation.RelationType == MediaRelationTypes.Sequel && titleIds.Contains(relation.RelatedMediaTitleId)
                        && (relation.MediaTitle!.MediaKind == MediaKinds.Movie
                            || relation.MediaTitle.Format!.ToLower() == MediaFormats.Movie))))
            .Select(relation => relation.RelationType == MediaRelationTypes.Prequel
                ? relation.MediaTitleId : relation.RelatedMediaTitleId)
            .Distinct().ToListAsync(cancellationToken)).ToHashSet();
        // A discovered edge at the boundary marks only its own component truncated.
        var boundary = relationsById.Values.SelectMany(relation => new[]
            {
                (Inside: relation.MediaTitleId, Outside: relation.RelatedMediaTitleId),
                (Inside: relation.RelatedMediaTitleId, Outside: relation.MediaTitleId)
            })
            .Where(edge => !groups.ContainsKey(edge.Outside)).Select(edge => edge.Inside).ToHashSet();
        var titles = await _dbContext.MediaTitles
            .AsNoTracking()
            .Where(title => titleIds.Contains(title.Id))
            .ToDictionaryAsync(title => title.Id, cancellationToken);
        var aniListLinks = await _dbContext.MediaProviderLinks
            .AsNoTracking()
            .Where(link => titleIds.Contains(link.MediaTitleId)
                && link.Provider == "anilist")
            .Select(link => new
            {
                link.MediaTitleId,
                link.RelationsLastVerifiedAt,
                link.RelationsSnapshotId
            })
            .ToListAsync(cancellationToken);
        var linkedTitleIds = aniListLinks.Select(link => link.MediaTitleId).ToHashSet();
        var selectedRelations = relationsById.Values
            .Where(relation => IsContinuityTitle(titles.GetValueOrDefault(relation.MediaTitleId))
                && IsContinuityTitle(titles.GetValueOrDefault(relation.RelatedMediaTitleId)))
            .ToList();
        var edges = selectedRelations
            .Select(relation => relation.RelationType == MediaRelationTypes.Prequel
                ? (Earlier: relation.RelatedMediaTitleId, Later: relation.MediaTitleId)
                : (Earlier: relation.MediaTitleId, Later: relation.RelatedMediaTitleId))
            .Distinct()
            .ToList();
        var result = new Dictionary<Guid, ContinuityComponent>();
        var remaining = titleIds.ToHashSet();
        while (remaining.Count > 0)
        {
            var componentIds = new HashSet<Guid> { remaining.First() };
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var edge in edges)
                {
                    if ((componentIds.Contains(edge.Earlier) && componentIds.Add(edge.Later))
                        || (componentIds.Contains(edge.Later) && componentIds.Add(edge.Earlier)))
                    {
                        changed = true;
                    }
                }
            }
            remaining.ExceptWith(componentIds);
            var componentEdges = edges
                .Where(edge => componentIds.Contains(edge.Earlier) && componentIds.Contains(edge.Later))
                .ToList();
            var componentTitles = titles
                .Where(item => componentIds.Contains(item.Key))
                .ToDictionary(item => item.Key, item => item.Value);
            var componentLinks = aniListLinks.Where(link => componentIds.Contains(link.MediaTitleId)).ToList();
            var componentSnapshotIds = componentLinks
                .Where(link => link.RelationsLastVerifiedAt is not null && link.RelationsSnapshotId is not null)
                .Select(link => link.RelationsSnapshotId!.Value)
                .Distinct()
                .ToList();
            var sourcesShareSnapshot = componentSnapshotIds.Count == 1
                && componentIds.All(id => !linkedTitleIds.Contains(id)
                    || componentLinks.Any(link => link.MediaTitleId == id
                        && link.RelationsSnapshotId == componentSnapshotIds[0]));
            var linksByTitle = componentLinks.ToLookup(link => link.MediaTitleId);
            var hasAllLinks = componentLinks.Count == componentIds.Count
                && componentIds.All(id => linksByTitle[id].Count() == 1)
                && componentLinks.All(link => link.RelationsLastVerifiedAt is not null);
            var edgesMatchSnapshot = hasAllLinks && selectedRelations
                .Where(relation => componentIds.Contains(relation.MediaTitleId))
                .All(relation => relation.LastVerifiedAt == linksByTitle[relation.MediaTitleId].Single().RelationsLastVerifiedAt);
            var truncated = NeighborCount(componentIds) > maxNeighborsPerComponent || componentIds.Overlaps(boundary);
            var verified = sourcesShareSnapshot && edgesMatchSnapshot && !truncated;
            var usesBridge = componentEdges.Count > 0 && componentTitles.Values.Any(title => !IsTvAnime(title));
            var component = BuildContinuityComponent(
                componentIds,
                componentEdges,
                componentTitles,
                !truncated && sourcesShareSnapshot && (!usesBridge || verified));
            component = component with
            {
                IsComplete = component.IsComplete && !truncated,
                IsVerified = component.IsComplete && verified,
                NeedsSnapshotRefresh = hasAllLinks && (!sourcesShareSnapshot || !edgesMatchSnapshot),
                IncomingMovieEdges = incomingMovieEdges
            };
            foreach (var id in componentIds)
            {
                result[id] = component;
            }
        }

        return result;

        void Visit(Guid left, Guid right)
        {
            if (!groups.TryGetValue(left, out var group))
            {
                (left, right) = (right, left);
                group = groups[left];
            }

            if (groups.TryGetValue(right, out var other))
            {
                if (ReferenceEquals(group, other))
                {
                    return;
                }
                if (group.Count < other.Count)
                {
                    (group, other) = (other, group);
                }
                group.UnionWith(other);
                foreach (var id in other)
                {
                    groups[id] = group;
                }
            }
            else if (NeighborCount(group) < maxNeighborsPerComponent)
            {
                group.Add(right);
                groups.Add(right, group);
                frontier.Add(right);
            }
        }

        int NeighborCount(IEnumerable<Guid> component) => component.Count(id => !seeds.Contains(id));
    }

    private static ContinuityComponent BuildContinuityComponent(
        IReadOnlyCollection<Guid> componentIds,
        IReadOnlyCollection<(Guid Earlier, Guid Later)> edges,
        IReadOnlyDictionary<Guid, MediaTitle> titles,
        bool sourcesVerified)
    {
        if (edges.Count == 0)
        {
            return new ContinuityComponent([componentIds.Single()], titles, true);
        }

        var previousByNode = edges.GroupBy(edge => edge.Later)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.Earlier).Distinct().ToList());
        var nextByNode = edges.GroupBy(edge => edge.Earlier)
            .ToDictionary(group => group.Key, group => group.Select(edge => edge.Later).Distinct().ToList());
        if (previousByNode.Values.Any(values => values.Count != 1)
            || nextByNode.Values.Any(values => values.Count != 1))
        {
            return new ContinuityComponent([], titles, false);
        }

        var allEdgeTitleIds = edges.SelectMany(edge => new[] { edge.Earlier, edge.Later }).ToHashSet();
        var starts = allEdgeTitleIds.Where(id => !previousByNode.ContainsKey(id)).ToList();
        if (starts.Count != 1)
        {
            return new ContinuityComponent([], titles, false);
        }

        var ordered = new List<Guid>();
        var seen = new HashSet<Guid>();
        var current = starts[0];
        while (seen.Add(current))
        {
            ordered.Add(current);
            if (!nextByNode.TryGetValue(current, out var next))
            {
                break;
            }
            current = next[0];
        }

        var complete = seen.Count == allEdgeTitleIds.Count && sourcesVerified;
        return new ContinuityComponent(ordered, titles, complete);
    }

    private static bool IsTvAnime(MediaTitle? title)
        => title is not null
            && string.Equals(title.MediaKind, MediaKinds.Anime, StringComparison.Ordinal)
            && string.Equals(title.Format, "TV", StringComparison.OrdinalIgnoreCase);

    private static bool IsMovie(MediaTitle? title) =>
        title?.MediaKind == MediaKinds.Movie || string.Equals(title?.Format, MediaFormats.Movie, StringComparison.OrdinalIgnoreCase);

    private static bool IsOva(MediaTitle title) => string.Equals(title.Format, MediaFormats.Ova, StringComparison.OrdinalIgnoreCase);

    private static bool IsContinuityTitle(MediaTitle? title) => title?.MediaKind == MediaKinds.Anime && !IsMovie(title);

    private static void AddTitle(List<string> titles, string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var normalized = title.Trim();
        if (!titles.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            titles.Add(normalized);
        }
    }

    private static decimal ComputeTitleScore(string observedNorm, MediaTitle title)
    {
        var normalizedTitles = GetNormalizedTitles(title);
        var bestScore = normalizedTitles
            .Select(candidate => JaccardWordSimilarity(observedNorm, candidate))
            .DefaultIfEmpty(0m)
            .Max();

        // Exact match bonus.
        if (normalizedTitles.Contains(observedNorm, StringComparer.Ordinal))
        {
            bestScore = Math.Min(1.0m, bestScore + 0.05m);
        }

        return Math.Round(bestScore, 4);
    }

    private static bool IsExactTitleMatch(string observedNorm, MediaTitle title)
        => GetNormalizedTitles(title).Contains(observedNorm, StringComparer.Ordinal);

    private static bool HasStrongSeasonTitleEvidence(
        bool hasProviderSeasonContext,
        bool hasSeasonSpecificObservedTitle,
        MediaObservation observation,
        ProviderEpisodeCoordinates coordinates,
        string normalizedObservedTitle,
        string normalizedSeriesTitle,
        MediaTitle title,
        CatalogEvidence? catalogEvidence)
        => hasProviderSeasonContext
            && ((hasSeasonSpecificObservedTitle && IsExactTitleMatch(normalizedObservedTitle, title))
                || IsFirstSeasonBaseTitleMatch(
                    coordinates,
                    normalizedObservedTitle,
                    normalizedSeriesTitle,
                    title)
                || IsExplicitNumberedSeasonAliasMatch(
                    coordinates,
                    normalizedObservedTitle,
                    normalizedSeriesTitle,
                    title)
                || IsEpisodeRangeSegmentMatch(
                    observation,
                    coordinates,
                    normalizedObservedTitle,
                    normalizedSeriesTitle,
                    title,
                    catalogEvidence));

    private static bool IsFirstSeasonBaseTitleMatch(
        ProviderEpisodeCoordinates coordinates,
        string normalizedObservedTitle,
        string normalizedSeriesTitle,
        MediaTitle title)
    {
        if (coordinates.SeasonNumber != 1
            || !IsTvAnime(title)
            || string.IsNullOrWhiteSpace(normalizedSeriesTitle)
            || !IsExactTitleMatch(normalizedSeriesTitle, title))
        {
            return false;
        }

        return TryRemoveSeasonOneSuffix(normalizedObservedTitle, out var observedBaseTitle)
            && string.Equals(observedBaseTitle, normalizedSeriesTitle, StringComparison.Ordinal);
    }

    private static bool HasExplicitSeasonQualifier(string normalizedTitle)
        => normalizedTitle.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains("season", StringComparer.Ordinal);

    private static bool IsExplicitNumberedSeasonAliasMatch(
        ProviderEpisodeCoordinates coordinates,
        string normalizedObservedTitle,
        string normalizedSeriesTitle,
        MediaTitle title)
    {
        if (coordinates.SeasonNumber is not > 1
            || !IsTvAnime(title)
            || string.IsNullOrWhiteSpace(normalizedSeriesTitle))
        {
            return false;
        }

        var seasonNumber = coordinates.SeasonNumber.Value;
        var providerSeasonTitle = $"{normalizedSeriesTitle} season {seasonNumber}";
        if (!string.Equals(normalizedObservedTitle, providerSeasonTitle, StringComparison.Ordinal))
        {
            return false;
        }

        var numberedCatalogAlias = $"{normalizedSeriesTitle} {seasonNumber}";
        return GetNormalizedTitles(title).Contains(numberedCatalogAlias, StringComparer.Ordinal);
    }

    private static bool IsEpisodeRangeSegmentMatch(
        MediaObservation observation,
        ProviderEpisodeCoordinates coordinates,
        string normalizedObservedTitle,
        string normalizedSeriesTitle,
        MediaTitle title,
        CatalogEvidence? catalogEvidence)
    {
        if (coordinates.SeasonId is null
            || string.IsNullOrWhiteSpace(observation.SeasonTitle)
            || catalogEvidence?.LowestEpisodeNumber is not > 0
            || catalogEvidence.HighestEpisodeNumber is not > 0
            || !IsTvAnime(title)
            || string.IsNullOrWhiteSpace(normalizedSeriesTitle)
            || !IsExactTitleMatch(normalizedSeriesTitle, title))
        {
            return false;
        }

        var reconstructedObservedTitle = NormalizeTitle(
            $"{observation.SeriesTitle} {observation.SeasonTitle}");
        if (!string.Equals(normalizedObservedTitle, reconstructedObservedTitle, StringComparison.Ordinal)
            || !TryReadEpisodeRange(observation.SeasonTitle, out var rangeStart, out var rangeEnd))
        {
            return false;
        }

        return catalogEvidence.LowestEpisodeNumber.Value >= rangeStart
            && (rangeEnd is null || catalogEvidence.HighestEpisodeNumber.Value <= rangeEnd.Value);
    }

    private static bool TryReadEpisodeRange(
        string seasonTitle,
        out int rangeStart,
        out int? rangeEnd)
    {
        rangeStart = 0;
        rangeEnd = null;

        var openParen = seasonTitle.LastIndexOf('(');
        var closeParen = seasonTitle.LastIndexOf(')');
        if (openParen < 0 || closeParen != seasonTitle.Length - 1 || closeParen <= openParen + 1)
        {
            return false;
        }

        var rangeParts = seasonTitle[(openParen + 1)..closeParen]
            .Split('-', 2, StringSplitOptions.TrimEntries);
        if (rangeParts.Length != 2
            || !int.TryParse(rangeParts[0], out rangeStart)
            || rangeStart <= 0)
        {
            return false;
        }

        if (string.Equals(rangeParts[1], "current", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!int.TryParse(rangeParts[1], out var parsedEnd) || parsedEnd < rangeStart)
        {
            rangeStart = 0;
            return false;
        }

        rangeEnd = parsedEnd;
        return true;
    }

    private static bool TryRemoveSeasonOneSuffix(string normalizedTitle, out string baseTitle)
    {
        const string seasonOneSuffix = " season 1";
        if (normalizedTitle.EndsWith(seasonOneSuffix, StringComparison.Ordinal))
        {
            baseTitle = normalizedTitle[..^seasonOneSuffix.Length].TrimEnd();
            return !string.IsNullOrWhiteSpace(baseTitle);
        }

        baseTitle = string.Empty;
        return false;
    }

    private static IReadOnlyList<string> GetNormalizedTitles(MediaTitle title)
    {
        var titles = new List<string>();
        AddTitle(titles, title.CanonicalTitle);
        AddTitle(titles, title.OriginalTitle);
        foreach (var synonym in title.Synonyms)
        {
            AddTitle(titles, synonym);
        }

        return titles.Select(NormalizeTitle).ToList();
    }

    private static bool IsCompatibleWithObservationSource(
        MediaObservation observation,
        MediaTitle title)
        => !MediaObservationSiteIdentifiers.IsStreamingService(observation.SiteIdentifier)
            || IsStreamingCompatibleTitle(title);

    internal static bool IsStreamingCompatibleTitle(MediaTitle title)
        => !(string.Equals(title.MediaKind, MediaKinds.Manga, StringComparison.OrdinalIgnoreCase)
                || string.Equals(title.Format, MediaFormats.Manga, StringComparison.OrdinalIgnoreCase)
                || string.Equals(title.Format, MediaFormats.Novel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(title.Format, MediaFormats.OneShot, StringComparison.OrdinalIgnoreCase)
                || string.Equals(title.PrimaryProgressDimension, MediaProgressDimensions.Chapter, StringComparison.OrdinalIgnoreCase)
                || string.Equals(title.PrimaryProgressDimension, MediaProgressDimensions.Volume, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Jaccard similarity on word sets: |A ∩ B| / |A ∪ B|.
    /// </summary>
    private static decimal JaccardWordSimilarity(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return 0m;
        }

        var setA = new HashSet<string>(a.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        var setB = new HashSet<string>(b.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

        var intersection = setA.Intersect(setB).Count();
        var union = setA.Union(setB).Count();

        return union == 0 ? 0m : (decimal)intersection / union;
    }

    private static string NormalizeTitle(string title) => MediaTitleAlias.Normalize(title);

    private static IEnumerable<MediaObservationCandidate> MergeCandidates(
        IEnumerable<MediaObservationCandidate> independent, IEnumerable<MediaObservationCandidate> library)
        => independent.Concat(library).GroupBy(candidate => candidate.MediaTitleId)
            .Select(group => group.OrderByDescending(candidate => candidate.Score).First());

    private static void ApplyMatchDecision(
        MediaObservation observation,
        List<MediaObservationCandidate> candidates, bool canAutoMatch)
    {
        if (candidates.Count == 0)
        {
            observation.MatchStatus = MediaObservationStatuses.NoMatch;
            observation.ResolutionNotes = "No candidates found.";
            observation.MediaTitleId = null;
            observation.MediaTitle = null;
            observation.AcceptedCandidateId = null;
            return;
        }

        var top = candidates[0];

        if (canAutoMatch && top.Score >= HighConfidenceThreshold)
        {
            // High-confidence single match: auto-accept.
            top.IsAccepted = true;
            observation.MatchStatus = MediaObservationStatuses.Matched;
            observation.MediaTitleId = top.MediaTitleId;
            observation.AcceptedCandidateId = top.Id;
            observation.ResolutionNotes = $"Automatically matched (score {top.Score:P0}): {top.Explanation}";
            return;
        }

        if (candidates.Count > 1)
        {
            observation.MatchStatus = MediaObservationStatuses.Ambiguous;
            observation.ResolutionNotes = $"Multiple candidates; top score {top.Score:P0}. Review required.";
        }
        else
        {
            observation.MatchStatus = MediaObservationStatuses.Ambiguous;
            observation.ResolutionNotes = $"Single low-confidence candidate (score {top.Score:P0}). Review required.";
        }

        observation.MediaTitleId = null;
        observation.MediaTitle = null;
        observation.AcceptedCandidateId = null;
    }

    private static string? MapSiteToProvider(string siteIdentifier)
    {
        return siteIdentifier.ToLowerInvariant() switch
        {
            MediaObservationSiteIdentifiers.AniList => "anilist",
            MediaObservationSiteIdentifiers.MyAnimeList => "myanimelist",
            _ => null
        };
    }

    private async Task<LibraryCandidateSearch> EvaluateLibraryCandidatesAsync(
        MediaObservation observation,
        ProviderEpisodeCoordinates coordinates,
        Guid[]? preferredExactIds,
        CancellationToken cancellationToken)
    {
        var queryTitles = GetCandidateQueryTitles(observation);
        var libraryTitles = await FindLibraryTitlesAsync(
            observation, queryTitles, preferredExactIds, cancellationToken);
        var librarySearchComplete = libraryTitles.Count <= MaxTitleSuggestions;
        if (!librarySearchComplete)
        {
            // An omitted title could tie the best episode-eligible candidate.
            libraryTitles.RemoveAt(MaxTitleSuggestions);
        }

        var libraryContinuities = await LoadCandidateContinuitiesAsync(
            observation, coordinates, libraryTitles, [], queryTitles, cancellationToken);
        var library = OrderCandidates(ScoreTitleCandidates(observation, coordinates, libraryTitles,
            queryTitles, MediaObservationCandidateSources.LibraryTitleSearch, libraryContinuities));
        return new LibraryCandidateSearch(library, libraryContinuities, librarySearchComplete);
    }

    private static bool CoverageEquals(
        List<MappedProviderEpisode>? left,
        List<MappedProviderEpisode>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a.MediaTitleId != b.MediaTitleId
                || a.EpisodeNumber != b.EpisodeNumber
                || !string.Equals(a.MappingSource, b.MappingSource, StringComparison.Ordinal)
                || !string.Equals(a.Episode.ProviderEpisodeId, b.Episode.ProviderEpisodeId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static MediaObservationCandidate CloneCandidate(MediaObservationCandidate source) => new()
    {
        Id = Guid.NewGuid(),
        MediaObservationId = source.MediaObservationId,
        CandidateSource = source.CandidateSource,
        MediaTitleId = source.MediaTitleId,
        Provider = source.Provider,
        ProviderMediaId = source.ProviderMediaId,
        Title = source.Title,
        MediaKind = source.MediaKind,
        Score = source.Score,
        Explanation = source.Explanation,
        CreatedAt = source.CreatedAt
    };

    private sealed record LibraryCandidateSearch(
        List<MediaObservationCandidate> Candidates,
        Dictionary<Guid, ContinuityComponent> Continuities,
        bool Complete);

    private sealed record PrefetchedCandidateSearch(
        ProviderEpisodeCoordinates Coordinates,
        List<MappedProviderEpisode>? Coverage,
        CandidateEvaluation Evaluation,
        LibraryCandidateSearch? LibrarySearch);

    private sealed record CatalogEvidence(
        int? SeasonNumber,
        int? LowestEpisodeNumber,
        int? HighestEpisodeNumber);

    private sealed record CandidateOffsetEvidence(int EpisodeOffset, bool IsAmbiguous);

    private sealed record CandidateEvaluation(
        List<MediaObservationCandidate> Candidates,
        Dictionary<Guid, ContinuityComponent> Continuities,
        SeasonRangePlan? SeasonPlan,
        bool SuggestionsComplete = true,
        Guid[]? PreferredExactIds = null,
        bool IndexedSearchOverflow = false);

    private sealed record SeasonRangePlan(IReadOnlyList<SplitSeasonRange> Ranges, bool CoverageOnly = false);

    private sealed record ContinuityComponent(
        IReadOnlyList<Guid> OrderedTitleIds,
        IReadOnlyDictionary<Guid, MediaTitle> Titles,
        bool IsComplete,
        bool IsVerified = false,
        bool NeedsSnapshotRefresh = false,
        IReadOnlySet<Guid>? IncomingMovieEdges = null);
}
