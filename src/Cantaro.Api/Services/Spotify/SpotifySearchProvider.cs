using System.Text.RegularExpressions;
using Cantaro.Api.Configuration;
using Cantaro.Api.Models;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services.Spotify;

public sealed partial class SpotifySearchProvider(
    SpotifyApiClient apiClient,
    SpotifyCatalogTokenProvider tokenProvider,
    IOptions<TrackMatchingOptions>? matchingOptions = null,
    SpotifySearchCache? searchCache = null,
    TimeProvider? timeProvider = null,
    ProviderCatalogAcquisition? catalogAcquisition = null) : ITrackMetadataSearchProvider
{
    private const int ResultLimit = 10;
    private readonly TrackMatchingOptions _matchingOptions = matchingOptions?.Value ?? new();

    public Task<IReadOnlyList<TrackMatchSearchCandidate>> SearchAsync(
        ObservationInput observation,
        CancellationToken cancellationToken) =>
        SearchCoreAsync(observation, enrichArtists: true, cancellationToken);

    public Task<IReadOnlyList<TrackMatchSearchCandidate>> SearchForPlaylistAsync(
        ObservationInput observation,
        CancellationToken cancellationToken) =>
        SearchCoreAsync(observation, enrichArtists: false, cancellationToken);

    private async Task<IReadOnlyList<TrackMatchSearchCandidate>> SearchCoreAsync(
        ObservationInput observation,
        bool enrichArtists,
        CancellationToken cancellationToken)
    {
        var hypotheses = TrackObservationParser.ParseSearchHypotheses(observation);
        var parsed = hypotheses[0];
        if (!tokenProvider.IsConfigured)
        {
            return [];
        }

        var metadata = TrackObservationParser.ReadMetadata(observation);
        var isrc = TrackIdentityResolver.NormalizeIsrc(metadata?.Isrc);
        var tracks = new List<SpotifyTrackSnapshot>();
        TrackMatchAssessment? assessment = null;
        int? enrichmentLimit = null;
        if (!string.IsNullOrWhiteSpace(isrc))
        {
            var isrcTracks = await SearchTracksAsync($"isrc:{isrc}", cancellationToken);
            var isrcMatches = isrcTracks
                .Where(track => string.Equals(
                    TrackIdentityResolver.NormalizeIsrc(track.Isrc), isrc, StringComparison.Ordinal))
                .ToArray();
            if (isrcMatches.Length > 0)
            {
                tracks.AddRange(isrcMatches);
                assessment = AssessTracks();
                if (HasUsableResult(assessment))
                    return await CreateCandidatesAsync(isrcMatches);
                enrichmentLimit = CountDistinctTracks();
            }
        }

        var searchTitle = parsed.SearchTitle ?? observation.Title;
        if (string.IsNullOrWhiteSpace(searchTitle))
        {
            return await CreateCandidatesAsync(tracks);
        }

        var queries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var searchHypotheses = hypotheses.Take(4).ToArray();
        for (var index = 0; index < searchHypotheses.Length; index++)
        {
            var hypothesis = searchHypotheses[index];
            var query = $"track:{Quote(hypothesis.SearchTitle)}";
            var hypothesisArtist = GetPrimaryArtist(hypothesis);
            if (!string.IsNullOrWhiteSpace(hypothesisArtist)) query += $" artist:{Quote(hypothesisArtist)}";
            if (!queries.Add(query)) continue;
            tracks.AddRange(await SearchTracksAsync(query, cancellationToken));
            assessment = AssessTracks();
            var accepted = assessment.Decision.AcceptedCandidate;
            if (accepted is not null && CanStopBeforeRemainingQueries(
                observation, metadata, isrc, searchHypotheses, index, accepted))
            {
                return await CreateCandidatesAsync(tracks.DistinctBy(track => track.Id).ToArray());
            }
        }

        if (!HasUsableResult(assessment))
        {
            var titleOnlyQuery = $"track:{Quote(searchTitle)}";
            if (GetPrimaryArtist(parsed) is not null && queries.Add(titleOnlyQuery))
            {
                await AddFallbackTracksAsync(titleOnlyQuery);
            }

            var decoratedTitleQuery = GetDecoratedTitleQuery(
                observation.Title, metadata?.OriginalTitle, searchHypotheses, queries);
            if (decoratedTitleQuery is not null && !HasUsableResult(AssessTracks()))
            {
                await AddFallbackTracksAsync(decoratedTitleQuery);
            }
        }

        return await CreateCandidatesAsync(tracks.DistinctBy(track => track.Id).ToArray());

        TrackMatchAssessment AssessTracks() => TrackMatchDecisionEngine.Evaluate(
            observation, ToCandidates(tracks.DistinctBy(track => track.Id)), _matchingOptions);

        int CountDistinctTracks() => tracks.Select(track => track.Id).Distinct(StringComparer.Ordinal).Count();

        async Task AddFallbackTracksAsync(string query)
        {
            if (tracks.Count > 0) enrichmentLimit ??= CountDistinctTracks();
            tracks.AddRange(await SearchTracksAsync(query, cancellationToken));
        }

        async Task<IReadOnlyList<TrackMatchSearchCandidate>> CreateCandidatesAsync(
            IReadOnlyList<SpotifyTrackSnapshot> matches)
        {
            if (enrichArtists)
            {
                // Preserve artist lookups for the tracks returned by the existing search path.
                if (enrichmentLimit is { } limit && limit < matches.Count)
                {
                    var enriched = await ToEnrichedCandidatesAsync(matches.Take(limit).ToArray(), cancellationToken);
                    return [.. enriched, .. ToCandidates(matches.Skip(limit))];
                }
                return await ToEnrichedCandidatesAsync(matches, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ToCandidates(matches);
        }
    }

    private bool HasUsableResult(TrackMatchAssessment? assessment) =>
        // A plausible recording can still require review against another recording.
        // A broader query cannot resolve that ambiguity by dropping the competitors.
        assessment?.Ranked.Any(candidate =>
            candidate.IsAutoMatchEligible && candidate.Score >= _matchingOptions.AutoMatchThreshold) == true;

    private static bool CanStopBeforeRemainingQueries(
        ObservationInput observation,
        TrackObservationMetadata? metadata,
        string? isrc,
        IReadOnlyList<ParsedTrackMetadata> hypotheses,
        int currentIndex,
        TrackMatchScoredCandidate accepted)
    {
        var remaining = hypotheses.Skip(currentIndex + 1).ToArray();
        if (remaining.Length == 0 || remaining.All(other =>
            TrackTextNormalizer.AreEquivalentTitles(hypotheses[currentIndex].SearchTitle, other.SearchTitle)
            && hypotheses[currentIndex].ArtistCredits.SequenceEqual(other.ArtistCredits, StringComparer.Ordinal)))
        {
            return true;
        }

        if (hypotheses[currentIndex].IsDescriptionArtistEvidence
            || (isrc is not null && isrc == TrackIdentityResolver.NormalizeIsrc(accepted.Candidate.Isrc)))
        {
            return true;
        }

        var sourceArtist = metadata?.SearchArtist ?? observation.Artist;
        return !string.IsNullOrWhiteSpace(sourceArtist)
            && TrackTextNormalizer.Normalize(sourceArtist) == TrackTextNormalizer.Normalize(accepted.Candidate.Artist)
            && remaining.All(other => !TrackTextNormalizer.AreEquivalentTitles(sourceArtist, other.SearchTitle));
    }

    private async Task<IReadOnlyList<SpotifyTrackSnapshot>> SearchTracksAsync(
        string query, CancellationToken cancellationToken)
    {
        async Task<IReadOnlyList<SpotifyTrackSnapshot>> SearchCatalogAsync(CancellationToken ct)
        {
            var token = await tokenProvider.GetAccessTokenAsync(ct)
                ?? throw new InvalidOperationException("Spotify catalog token is unavailable.");
            return await apiClient.SearchTrackCreditsAsync(token, query, ResultLimit, ct);
        }

        if (searchCache is not null)
            return await searchCache.GetOrSearchAsync(query, ResultLimit, SearchCatalogAsync, cancellationToken, catalogAcquisition);

        var tracks = await SearchCatalogAsync(cancellationToken);
        if (catalogAcquisition is null) return tracks;
        var verified = await catalogAcquisition.RecordSpotifySearchResponseAsync(tracks, null, cancellationToken);
        return (await catalogAcquisition.ValidateSpotifySearchSnapshotsAsync(verified, cancellationToken)).Current;
    }

    private async Task<IReadOnlyList<TrackMatchSearchCandidate>> ToEnrichedCandidatesAsync(
        IReadOnlyList<SpotifyTrackSnapshot> tracks, CancellationToken cancellationToken)
    {
        if (tracks.Any(track => track.ArtistIdentities.Any(credit =>
            credit.Provider == SpotifyService.ServiceName && !string.IsNullOrWhiteSpace(credit.ExternalId))))
        {
            try
            {
                // Bound optional preparation too: token refresh can wait on its
                // semaphore or a long Retry-After even when tracks are cached.
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), timeProvider ?? TimeProvider.System);
                using var optional = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
                if (!await apiClient.IsCoolingDownAsync(optional.Token))
                {
                    var token = await tokenProvider.GetAccessTokenAsync(optional.Token);
                    if (token is not null)
                    {
                        tracks = await apiClient.EnrichArtistMetadataAsync(token, tracks, cancellationToken);
                        if (catalogAcquisition is not null)
                            await catalogAcquisition.RecordSpotifyArtistArtworkAsync(tracks, cancellationToken);
                    }
                }
            }
            catch (Exception ex) when (SpotifyApiClient.IsOptionalArtistFailure(ex, cancellationToken))
            {
                // A cached track search remains useful if optional enrichment
                // cannot obtain a catalog token.
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return ToCandidates(tracks);
    }

    private static IReadOnlyList<TrackMatchSearchCandidate> ToCandidates(
        IEnumerable<SpotifyTrackSnapshot> tracks) => tracks.Select(track => new TrackMatchSearchCandidate
    {
        CandidateSource = SpotifyService.ServiceName,
        ExternalId = track.Id,
        Title = track.Name,
        Artist = track.Artist,
        ArtistCredits = track.ArtistNames,
        ArtistIdentities = track.ArtistIdentities,
        Isrc = track.Isrc,
        DurationSeconds = track.DurationSeconds,
        ProviderCatalogItemId = track.ProviderCatalogItemId,
        ProviderCatalogRevision = track.ProviderCatalogRevision,
        Explanation = "Suggested by Spotify catalog search."
    }).ToArray();

    private static string Quote(string value) => $"\"{value.Replace("\"", string.Empty, StringComparison.Ordinal).Trim()}\"";

    private static string? GetDecoratedTitleQuery(
        string title,
        string? originalTitle,
        IReadOnlyList<ParsedTrackMetadata> hypotheses,
        HashSet<string> queries)
    {
        var excludedTitle = NonSingleTrackRegex();
        if (excludedTitle.IsMatch(title) || (originalTitle is not null && excludedTitle.IsMatch(originalTitle)))
            return null;

        foreach (var hypothesis in hypotheses)
        {
            var artist = GetPrimaryArtist(hypothesis);
            var suffix = TrailingTitleSuffixRegex().Match(hypothesis.SearchTitle);
            if (artist is null || !suffix.Success || suffix.Index == 0)
            {
                continue;
            }

            var decoration = SearchableTitleSuffixRegex().Match(suffix.Groups["suffix"].Value.Trim());
            if (!decoration.Success)
                continue;

            var featured = decoration.Groups["featured"];
            if (featured.Success)
            {
                var credits = TrackMetadataParser.Parse(null, featured.Value, parseArtistFromTitle: false).ArtistCredits;
                if (credits.Count == 0 || !credits.All(hypothesis.ArtistCredits.Contains))
                    continue;
            }

            // Use the shorter title for retrieval only. Assess candidates against the original observation.
            var coreTitle = hypothesis.SearchTitle[..suffix.Index];
            var query = $"track:{Quote(coreTitle)} artist:{Quote(artist)}";
            if (!queries.Contains(query))
                return query;
        }

        return null;
    }

    [GeneratedRegex(@"(?:\((?<suffix>[^()]*)\)|\[(?<suffix>[^\[\]]*)\]|（(?<suffix>[^（）]*)）)\s*$",
        RegexOptions.CultureInvariant)]
    private static partial Regex TrailingTitleSuffixRegex();

    [GeneratedRegex(@"^(?:(?:(?:with|feat\.?|ft\.?|featuring)\s+|w/\s*)(?<featured>.+)|live(?:\s+(?:version|recording)|\s+(?:at|from|in)\s+.+)?|(?:.+\s+)?remix|.+\s+(?:opening|ending)\s+theme(?:\s+song)?)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SearchableTitleSuffixRegex();

    [GeneratedRegex(@"\b(?:mash[\s-]*ups?|(?:continuous|full)(?:[\s-]+dj)?[\s-]+mix(?:es)?|(?:full|live|dj)[\s-]+sets?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NonSingleTrackRegex();

    private static string? GetPrimaryArtist(ParsedTrackMetadata parsed)
    {
        var queryArtist = TrackMetadataParser.StripFeaturedArtists(parsed.DisplayArtist ?? parsed.SearchArtist);
        if (string.IsNullOrWhiteSpace(queryArtist))
        {
            return null;
        }

        return queryArtist
            .Split([",", " & ", " and ", " × ", " x "], 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
    }
}
