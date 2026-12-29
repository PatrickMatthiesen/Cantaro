using Cantaro.Api.Configuration;

namespace Cantaro.Api.Services;

internal readonly record struct ParsedMatchCandidate(TrackMatchSearchCandidate Candidate,
    IReadOnlyList<ParsedTrackMetadata> Hypotheses, YouTubeCandidatePresentation? Upload = null);

internal static class TrackMatchScorer
{
    public static TrackMatchScoredCandidate Score(
        ObservationInput observation,
        TrackMatchSearchCandidate candidate,
        TrackMatchingOptions options)
        => Score(observation, ParseCandidate(candidate), options,
            TrackObservationParser.ParseSearchHypotheses(observation));

    internal static TrackMatchScoredCandidate Score(
        ObservationInput observation, ParsedMatchCandidate prepared, TrackMatchingOptions options,
        IReadOnlyList<ParsedTrackMetadata> observationHypotheses)
    {
        var promotionalResult = prepared.Upload?.IsPromotion(observation, prepared.Candidate.Artist, observationHypotheses) == true;
        return observationHypotheses.SelectMany(parsedObservation => prepared.Hypotheses
                .Select(parsedCandidate => Score(observation, prepared, options, parsedObservation, parsedCandidate, promotionalResult)))
            .OrderByDescending(result => result.IsAutoMatchEligible)
            .ThenByDescending(result => result.Score)
            .First();
    }

    internal static ParsedMatchCandidate ParseCandidate(TrackMatchSearchCandidate candidate)
    {
        if (candidate.CandidateSource != "youtube")
            return new(candidate, [TrackMetadataParser.Parse(candidate.Title, candidate.Artist, parseArtistFromTitle: false)]);
        // A stored candidate can be compared with every song in a playlist.
        // Read its upload metadata and inspect its original title only once.
        var metadata = ObservationInput.ReadOperationMetadata(candidate.RawMetadata);
        var hypotheses = TrackObservationParser.ParseSearchHypotheses(new ObservationInput
        {
            SourceType = "youtube", ExternalId = candidate.ExternalId, Title = candidate.Title,
            Artist = candidate.Artist, DurationSeconds = candidate.DurationSeconds,
            Metadata = metadata
        });
        var title = string.IsNullOrWhiteSpace(metadata.OriginalTitle) ? candidate.Title : metadata.OriginalTitle;
        return new(candidate, hypotheses, new YouTubeCandidatePresentation(title, metadata.ChannelTitle));
    }

    private static TrackMatchScoredCandidate Score(
        ObservationInput observation, ParsedMatchCandidate prepared,
        TrackMatchingOptions options, ParsedTrackMetadata parsedObservation, ParsedTrackMetadata parsedCandidate,
        bool promotionalResult)
    {
        var candidate = prepared.Candidate;
        if (prepared.Upload is not null)
        {
            candidate = new TrackMatchSearchCandidate
            {
                CandidateSource = candidate.CandidateSource, ExternalId = candidate.ExternalId,
                Title = parsedCandidate.DisplayTitle, Artist = parsedCandidate.DisplayArtist,
                ArtistCredits = parsedCandidate.ArtistCredits, DurationSeconds = candidate.DurationSeconds,
                Isrc = candidate.Isrc, MbidRecording = candidate.MbidRecording,
                ArtistMusicBrainzId = candidate.ArtistMusicBrainzId, ArtistSortName = candidate.ArtistSortName,
                ArtistIdentities = candidate.ArtistIdentities,
                Explanation = candidate.Explanation, RawMetadata = candidate.RawMetadata,
                ProviderCatalogItemId = candidate.ProviderCatalogItemId, ProviderCatalogRevision = candidate.ProviderCatalogRevision
            };
        }
        var titleSimilarity = BestSimilarity(candidate.Title, observation.Title, parsedObservation.DisplayTitle, parsedObservation.SearchTitle);
        var artistSimilarity = BestSimilarity(candidate.Artist, observation.Artist, parsedObservation.DisplayArtist, parsedObservation.SearchArtist);
        var exactCredits = TrackMetadataParser.HaveEquivalentArtistCredits(
            parsedObservation,
            parsedCandidate,
            candidate.ArtistCredits);
        if (exactCredits)
        {
            artistSimilarity = 1m;
        }

        var sameNamedMashup = TrackMatchCreditEvidence.IsSameNamedMashup(
            observation, candidate, parsedObservation, parsedCandidate);
        if (sameNamedMashup)
        {
            titleSimilarity = 1m;
            artistSimilarity = 1m;
        }
        var semanticAdjustment = sameNamedMashup ? 0m : ComputeTitleSemanticAdjustment(parsedObservation, parsedCandidate, options);
        var compatibleSemantics = !promotionalResult && (sameNamedMashup
            || (!HaveDifferentMarkers(parsedObservation.VersionMarkers, parsedCandidate.VersionMarkers)
                && !HaveDifferentMarkers(parsedObservation.PlaybackModifiers, parsedCandidate.PlaybackModifiers)));
        var semanticExplanation = promotionalResult ? YouTubeCandidatePresentation.PromotionalReason
            : sameNamedMashup ? string.Empty : BuildSemanticExplanation(parsedObservation, parsedCandidate);
        var durationDifference = observation.DurationSeconds.HasValue && candidate.DurationSeconds.HasValue
            ? observation.DurationSeconds.Value - candidate.DurationSeconds.Value
            : (int?)null;
        var credibleCreditExpansion = HasCredibleCreditExpansion(
            parsedObservation, parsedCandidate, candidate, titleSimilarity);
        var exactTitle = sameNamedMashup || TrackTextNormalizer.AreEquivalentTitles(
            parsedObservation.SearchTitle, parsedCandidate.SearchTitle);
        var compatibleFeaturedCredits = TrackMatchCreditEvidence.HasCompatibleFeaturedCredits(
            observation, parsedObservation, candidate, exactTitle);
        var compatibleCredits = exactCredits || credibleCreditExpansion || compatibleFeaturedCredits || sameNamedMashup;
        if (compatibleFeaturedCredits) artistSimilarity = 1m;
        var conflictingCredits = parsedObservation.HasConflictingArtistEvidence || parsedCandidate.HasConflictingArtistEvidence;
        if (exactCredits && (!exactTitle || titleSimilarity != 1m)
            && (observation.SourceType, candidate.CandidateSource) is ("youtube", "spotify") or ("spotify", "youtube")
            && TrackTextNormalizer.AreEquivalentProviderTitleFormats(parsedObservation.SearchTitle, parsedCandidate.SearchTitle))
        {
            exactTitle = true;
            titleSimilarity = 1m;
        }
        var strongIdentity = exactTitle && compatibleCredits
            && compatibleSemantics && !conflictingCredits;
        var durationScore = observation.DurationSeconds.HasValue && candidate.DurationSeconds.HasValue
            ? TrackDurationSimilarity.Calculate(observation.DurationSeconds.Value, candidate.DurationSeconds.Value, options)
            : 0m;
        // For an otherwise exact identity, duration describes the provider's edit,
        // not whether this is the song. Keep it for diagnostics and tie-breaking.
        var score = strongIdentity
            ? ((titleSimilarity * 0.55m) + (artistSimilarity * 0.30m)) / 0.85m + semanticAdjustment
            : (titleSimilarity * 0.55m) + (artistSimilarity * 0.30m) + (durationScore * 0.15m) + semanticAdjustment;
        var compatibleDuration = durationDifference.HasValue
            && Math.Abs(durationDifference.Value) <= options.AutoMatchDurationToleranceSeconds;
        var sourceMetadata = TrackObservationParser.ReadMetadata(observation);
        var sourceIsrc = TrackIdentityResolver.NormalizeIsrc(sourceMetadata?.Isrc);
        var candidateIsrc = TrackIdentityResolver.NormalizeIsrc(candidate.Isrc);
        var sourceMbid = NormalizeStableId(sourceMetadata?.MbidRecording);
        var candidateMbid = NormalizeStableId(candidate.MbidRecording);
        var conflictingRecordingId = sourceIsrc is not null && candidateIsrc is not null && sourceIsrc != candidateIsrc
            || sourceMbid is not null && candidateMbid is not null && sourceMbid != candidateMbid;
        var isAutoMatchEligible = !conflictingCredits && !conflictingRecordingId
            && compatibleCredits && compatibleSemantics
            && (strongIdentity || compatibleDuration);
        var confirmedRecordingIdentity = (sourceIsrc is not null && sourceIsrc == candidateIsrc
            || sourceMbid is not null && sourceMbid == candidateMbid) && strongIdentity;
        return new TrackMatchScoredCandidate
        {
            Candidate = candidate,
            ObservationTitle = observation.Title,
            ObservationArtist = observation.Artist,
            ObservationMetadata = parsedObservation,
            CandidateMetadata = parsedCandidate,
            TitleSimilarity = titleSimilarity,
            ArtistSimilarity = artistSimilarity,
            DurationScore = durationScore,
            SemanticAdjustment = semanticAdjustment,
            SemanticExplanation = semanticExplanation,
            Score = Math.Round(Math.Clamp(score, 0m, 1m), 3, MidpointRounding.AwayFromZero),
            ObservationDurationSeconds = observation.DurationSeconds,
            DurationDifferenceSeconds = durationDifference.HasValue ? Math.Abs(durationDifference.Value) : null,
            HasEquivalentArtistCredits = exactCredits,
            HasCompatibleSemantics = compatibleSemantics,
            IsPromotional = promotionalResult,
            Upload = prepared.Upload,
            IsAutoMatchEligible = isAutoMatchEligible,
            HasConfirmedRecordingIdentity = confirmedRecordingIdentity,
            AutoMatchEligibilityReason = promotionalResult ? YouTubeCandidatePresentation.PromotionalReason : conflictingCredits
                ? "The source has conflicting artist credits."
                : conflictingRecordingId
                    ? "Stable recording identifiers conflict."
                : isAutoMatchEligible
                    ? strongIdentity
                        ? "Matching title, artist credits and version; duration is not required."
                        : "Compatible artist credits, version and duration support the title match."
                    : !compatibleCredits
                        ? "Automated matching requires all observed artist credits to match the recording."
                        : !compatibleSemantics
                            ? "Automated matching requires compatible version and playback markers."
                            : "The title is not an exact match and lacks supporting duration evidence."
        };
    }

    private static bool HasCredibleCreditExpansion(
        ParsedTrackMetadata observation,
        ParsedTrackMetadata parsedCandidate,
        TrackMatchSearchCandidate candidate,
        decimal titleSimilarity)
    {
        if (titleSimilarity != 1m
            || string.IsNullOrWhiteSpace(candidate.Isrc)
            || observation.ArtistCredits.Count == 0)
        {
            return false;
        }

        var candidateCredits = TrackMetadataParser.NormalizeArtistCredits(candidate.ArtistCredits);
        if (candidateCredits.Count == 0)
        {
            candidateCredits = parsedCandidate.ArtistCredits;
        }

        if (candidateCredits.Count < observation.ArtistCredits.Count) return false;
        var unmatched = observation.ArtistCredits
            .Where(credit => !candidateCredits.Contains(credit, StringComparer.Ordinal)).ToArray();
        if (unmatched.Length == 0) return true;

        // A parenthesized initial can be omitted from a catalog credit, for
        // example "(G)I-DLE" and "i-dle". Require corroborating exact credits;
        // this is not a general fuzzy artist-name comparison.
        if (unmatched.Length != 1 || observation.ArtistCredits.Count < 2) return false;
        foreach (System.Text.RegularExpressions.Match alias in System.Text.RegularExpressions.Regex.Matches(
            observation.DisplayArtist ?? "", @"(?<![\p{L}\p{Nd}])\(([\p{L}\p{Nd}])\)([\p{L}\p{Nd}][^,&]*)(?=,|&|$)"))
        {
            var full = TrackMetadataParser.NormalizeArtistCredits([alias.Value]).SingleOrDefault();
            var shortened = TrackTextNormalizer.Normalize(alias.Groups[2].Value);
            if (full == unmatched[0] && candidateCredits.Contains(shortened, StringComparer.Ordinal)) return true;
        }
        return false;
    }

    internal static decimal BestSimilarity(string? candidateValue, params string?[] values)
    {
        if (string.IsNullOrWhiteSpace(candidateValue))
        {
            return 0m;
        }

        var best = 0m;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            best = Math.Max(best, TrackTextNormalizer.CalculateSimilarity(value, candidateValue));
        }

        return best;
    }

    internal static decimal ComputeTitleSemanticAdjustment(ParsedTrackMetadata observation, ParsedTrackMetadata candidate, TrackMatchingOptions options)
    {
        if (HaveDifferentMarkers(observation.PlaybackModifiers, candidate.PlaybackModifiers))
        {
            return options.PlaybackModifierMismatchPenalty;
        }

        if (HaveDifferentMarkers(observation.VersionMarkers, candidate.VersionMarkers))
        {
            return options.VersionMismatchPenalty;
        }

        return observation.VersionMarkers.Count > 0 && HaveSameMarkers(observation.VersionMarkers, candidate.VersionMarkers)
            ? options.VersionMarkerMatchBonus
            : 0m;
    }

    internal static string BuildSemanticExplanation(ParsedTrackMetadata observation, ParsedTrackMetadata candidate)
    {
        if (HaveDifferentMarkers(observation.PlaybackModifiers, candidate.PlaybackModifiers))
        {
            return $"Playback modifiers differ: observation [{string.Join(", ", observation.PlaybackModifiers.DefaultIfEmpty("none"))}], candidate [{string.Join(", ", candidate.PlaybackModifiers.DefaultIfEmpty("none"))}].";
        }

        if (HaveDifferentMarkers(observation.VersionMarkers, candidate.VersionMarkers))
        {
            return $"Version markers differ: observation [{string.Join(", ", observation.VersionMarkers.DefaultIfEmpty("none"))}], candidate [{string.Join(", ", candidate.VersionMarkers.DefaultIfEmpty("none"))}].";
        }

        return string.Empty;
    }

    internal static bool HaveDifferentMarkers(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        return !HaveSameMarkers(left, right) && (left.Count > 0 || right.Count > 0);
    }

    internal static bool HaveSameMarkers(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        return left.OrderBy(marker => marker, StringComparer.Ordinal)
            .SequenceEqual(right.OrderBy(marker => marker, StringComparer.Ordinal), StringComparer.Ordinal);
    }

    private static string? NormalizeStableId(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
}
