using System.Text.RegularExpressions;

namespace Cantaro.Api.Services;

internal sealed partial class YouTubeCandidatePresentation(string title, string? channelTitle)
{
    private readonly Match _promotionalSuffix = PromotionalSuffixRegex().Match(title);

    internal const string PromotionalReason = "This YouTube result is labeled as a trailer, teaser, or promotional clip.";

    private const string Label =
        @"(?:(?:official|stadium|album|song|track|single|(?:music\s+)?video)\s+)*"
        + @"(?:teaser(?:\s+trailer)?|trailer|promo|promo(?:tional)?\s+(?:clip|video)|preview|snippet|sneak[\s-]+peek)(?:\s*#?\d+)?";

    internal bool IsPromotion(
        ObservationInput observation, string? artist, IReadOnlyList<ParsedTrackMetadata> observationHypotheses)
    {
        var suffix = _promotionalSuffix;
        if (!suffix.Success || suffix.Index == 0) return false;

        var prefix = title[..suffix.Index].Trim();
        var parsedPrefix = TrackMetadataParser.Parse(prefix, artist).SearchTitle;
        var label = suffix.Groups["label"].Value;
        var observedTitle = TrackObservationDisplayFormatter.GetStoredQueueTitle(observation, observation.Metadata);
        // Compare with bracket text intact so a descriptor that belongs to the catalog title
        // itself, such as "Song (Teaser)", is not treated as an added upload label.
        var literalTitle = PreserveBracketText(observedTitle);
        if (TrackTextNormalizer.AreEquivalentTitles(literalTitle, PreserveBracketText($"{parsedPrefix} {label}"))
            || TrackTextNormalizer.AreEquivalentTitles(literalTitle, PreserveBracketText($"{prefix} {label}")))
            return false;

        // A bare suffix needs an independently matching base title. A delimited label is
        // stronger evidence, except when the prefix is simply the artist attribution.
        return observationHypotheses.Any(parsed => TrackTextNormalizer.AreEquivalentTitles(parsed.SearchTitle, parsedPrefix)
                || TrackTextNormalizer.AreEquivalentTitles(parsed.SearchTitle, prefix))
            || suffix.Groups["delimited"].Success && !TrackTextNormalizer.AreEquivalentTitles(prefix, artist);
    }

    private static string PreserveBracketText(string title) =>
        title.Replace('(', ' ').Replace(')', ' ').Replace('[', ' ').Replace(']', ' ');

    // "Song music lyrics" and "Song" can describe the same recording. Do not
    // strip "music" globally, or change the title that the owner sees.
    internal static string FamilyTitle(TrackMatchScoredCandidate scored)
    {
        var title = scored.CandidateMetadata.SearchTitle;
        if (scored.HasEquivalentArtistCredits && UploadLabelRegex().Match(title) is { Success: true } label
            && TrackTextNormalizer.AreEquivalentTitles(title[..label.Index], scored.ObservationMetadata.SearchTitle))
            return scored.ObservationMetadata.SearchTitle;
        return title;
    }

    // Rank only already equivalent recordings. An upload label on its own
    // says nothing about who released the song.
    internal bool HasArtistReleaseEvidence(TrackMatchScoredCandidate scored)
    {
        if (!scored.HasEquivalentArtistCredits || !TrackTextNormalizer.AreEquivalentTitles(
            scored.CandidateMetadata.SearchTitle, scored.ObservationMetadata.SearchTitle)) return false;
        if (string.IsNullOrWhiteSpace(channelTitle)) return false;
        var channel = Compact(channelTitle);
        var labeled = scored.CandidateMetadata.PresentationMarkers.Contains("official-video")
            || OfficialAudioRegex().IsMatch(title);
        foreach (var credit in scored.CandidateMetadata.ArtistCredits)
        {
            var artist = Compact(credit);
            if (artist.Length == 0) continue;
            if (channel.Equals(artist + "VEVO", StringComparison.OrdinalIgnoreCase)
                || channelTitle.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)
                    && channel.Equals(artist + "Topic", StringComparison.OrdinalIgnoreCase)
                || labeled && channel.Equals(artist, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;

        // Keep words like "Lyrics" and "Fan" in channel names.
        static string Compact(string name) => string.Concat(name.Where(char.IsLetterOrDigit));
    }

    [GeneratedRegex(@"\s+(?:official\s+)?music\s+(?:lyrics?(?:\s+video)?|video)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UploadLabelRegex();

    [GeneratedRegex(@"\bofficial\s+(?:audio|lyrics?(?:\s+video)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OfficialAudioRegex();

    [GeneratedRegex(
        @"(?:(?<delimited>\s*[\[(|:（【]\s*|\s+[-\u2011-\u2014]\s+)|\s+)(?<label>" + Label
        + @")(?:\s*[\])）】])?(?=\s*(?:\([^()\r\n]*\)|\[[^\[\]\r\n]*\])*\s*$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PromotionalSuffixRegex();
}
