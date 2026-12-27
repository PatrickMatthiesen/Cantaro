using System.Text;
using System.Text.RegularExpressions;

namespace Cantaro.Api.Services;

public sealed class ParsedTrackMetadata
{
    public required string DisplayTitle { get; init; }
    public string? DisplayArtist { get; init; }
    public required string SearchTitle { get; init; }
    public string? SearchArtist { get; init; }
    public bool ParsedArtistFromTitle { get; init; }
    public IReadOnlyList<string> ArtistCredits { get; init; } = [];
    public IReadOnlyList<string> VersionMarkers { get; init; } = [];
    public IReadOnlyList<string> PlaybackModifiers { get; init; } = [];
    public IReadOnlyList<string> PresentationMarkers { get; init; } = [];
    public bool HasConflictingArtistEvidence { get; init; }
    public bool IsDescriptionArtistEvidence { get; init; }
    public string? ArtistEvidenceLine { get; init; }
}

internal sealed class ParsedTitleSemantics
{
    public IReadOnlyList<string> VersionMarkers { get; init; } = [];
    public IReadOnlyList<string> PlaybackModifiers { get; init; } = [];
    public IReadOnlyList<string> PresentationMarkers { get; init; } = [];
}

public static partial class TrackMetadataParser
{
    private static readonly string[] ArtistTitleSeparators = [" - ", " \u2013 ", " \u2014 "];

    public static ParsedTrackMetadata Parse(
        string? rawTitle,
        string? rawArtist,
        bool parseArtistFromTitle = true) =>
        Parse(rawTitle, rawArtist, parseArtistFromTitle, rawArtist, out _);

    internal static ParsedTrackMetadata Parse(
        string? rawTitle,
        string? rawArtist,
        bool parseArtistFromTitle,
        string? uploader,
        out bool hasExplicitArtistFirstEvidence)
    {
        var title = rawTitle ?? string.Empty;
        var hasYouTubeAttributionFormat = false;
        if (parseArtistFromTitle)
        {
            var normalizedTitle = NormalizeYouTubeArtistTitle(title, uploader);
            hasYouTubeAttributionFormat = !string.Equals(title, normalizedTitle, StringComparison.Ordinal);
            title = normalizedTitle;
        }

        string? titleWithoutAttribution = null;
        title = StripTrailingYouTubePromotion(title);
        var embeddedContextTitle = StripEmbeddedWorkContext(title);
        var cleanedTitle = StripTrailingSoundtrackContext(
            StripTrailingContextSegments(CleanupTitle(embeddedContextTitle ?? title)));
        cleanedTitle = StripTrailingDashVersionContext(cleanedTitle, rawArtist, parseArtistFromTitle, out var trailingRemixMarker);
        var isTopicChannel = IsTopicChannel(rawArtist);
        var cleanedArtist = CleanupArtist(rawArtist);
        var decoratedAttribution = parseArtistFromTitle
            ? ExtractDecoratedArtistTitle(cleanedTitle, cleanedArtist)
            : (Title: cleanedTitle, Artist: (string?)null);
        cleanedTitle = decoratedAttribution.Title;

        var displayTitle = cleanedTitle;
        string? parsedArtist = decoratedAttribution.Artist;
        var featuredArtists = ExtractFeaturedArtistNames(title);
        IReadOnlyList<string> bracketedCollaborators = [];
        hasExplicitArtistFirstEvidence = false;

        foreach (var separator in parseArtistFromTitle ? ArtistTitleSeparators : [])
        {
            var separatorIndex = cleanedTitle.IndexOf(separator, StringComparison.Ordinal);
            if (separatorIndex <= 0)
            {
                continue;
            }

            var candidateArtist = CleanupArtist(cleanedTitle[..separatorIndex]);
            var candidateTitle = CleanupTitle(cleanedTitle[(separatorIndex + separator.Length)..]);
            if (!IsLikelyArtistAttribution(candidateArtist) || string.IsNullOrWhiteSpace(candidateTitle))
            {
                continue;
            }

            parsedArtist = candidateArtist;
            displayTitle = StripTrailingContextSegments(candidateTitle);
            var normalizedTitle = NormalizeDashes(title);
            var attributionIndex = normalizedTitle.IndexOf(separator, StringComparison.Ordinal);
            if (attributionIndex > 0
                && string.Equals(CleanupArtist(normalizedTitle[..attributionIndex]), candidateArtist, StringComparison.Ordinal))
            {
                titleWithoutAttribution = normalizedTitle[(attributionIndex + separator.Length)..];
            }
            bracketedCollaborators = ExtractBracketedCollaborators(
                displayTitle, candidateArtist!, uploader, hasYouTubeAttributionFormat);
            hasExplicitArtistFirstEvidence = hasYouTubeAttributionFormat || bracketedCollaborators.Count > 0
                || (!string.Equals(displayTitle, uploader?.Trim(), StringComparison.OrdinalIgnoreCase)
                    && (ExtractFeaturedArtistNames(candidateArtist).Count > 0
                        || !IsLikelyArtistSegment(candidateArtist)));
            break;
        }

        displayTitle = StripPlaybackModifiers(displayTitle);
        if (parsedArtist == null && isTopicChannel && displayTitle.Contains('|', StringComparison.Ordinal))
        {
            displayTitle = CleanupWhitespace(displayTitle.Split('|', 2, StringSplitOptions.TrimEntries)[0]);
        }

        displayTitle = CleanupWhitespace(displayTitle.Trim(' ', '-', '|'));
        if (string.IsNullOrWhiteSpace(displayTitle))
        {
            displayTitle = cleanedTitle;
        }

        var baseDisplayArtist = parsedArtist ?? cleanedArtist;
        var additionalCredits = featuredArtists.Concat(bracketedCollaborators).ToArray();
        var displayArtist = AppendFeaturedArtists(baseDisplayArtist, additionalCredits);
        var searchTitle = CleanupWhitespace(StripFeaturedArtists(displayTitle) ?? displayTitle);
        if (embeddedContextTitle is not null)
        {
            searchTitle = NormalizeEmbeddedContextTitleForSearch(searchTitle);
        }
        if (string.IsNullOrWhiteSpace(searchTitle))
        {
            searchTitle = displayTitle;
        }

        var searchArtist = CleanupArtist(displayArtist);
        var artistCredits = BuildObservationArtistCredits(baseDisplayArtist, additionalCredits);
        var titleSemantics = ExtractTitleSemantics(title, titleWithoutAttribution,
            trailingRemixMarker is null ? [] : [trailingRemixMarker]);

        return new ParsedTrackMetadata
        {
            DisplayTitle = displayTitle,
            DisplayArtist = displayArtist,
            SearchTitle = searchTitle,
            SearchArtist = searchArtist,
            ParsedArtistFromTitle = parsedArtist != null,
            ArtistCredits = artistCredits,
            VersionMarkers = titleSemantics.VersionMarkers,
            PlaybackModifiers = titleSemantics.PlaybackModifiers,
            PresentationMarkers = titleSemantics.PresentationMarkers
        };
    }

    internal static ParsedTitleSemantics ExtractTitleSemantics(
        string? value, IReadOnlyList<string>? parsedVersionMarkers = null) =>
        ExtractTitleSemantics(value, null,
            parsedVersionMarkers?.Where(marker => marker.StartsWith("remix:", StringComparison.Ordinal)) ?? []);

    private static ParsedTitleSemantics ExtractTitleSemantics(
        string? value, string? titleWithoutAttribution, IEnumerable<string> parsedRemixMarkers)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return new ParsedTitleSemantics();
        }

        var normalizedValue = NormalizeSemanticsTitle(value);
        var versionTitle = titleWithoutAttribution is null
            ? normalizedValue
            : NormalizeSemanticsTitle(titleWithoutAttribution);
        var versionMarkers = ExtractMarkers(versionTitle, VersionMarkerRegex()).Concat(parsedRemixMarkers).ToList();
        foreach (Match segment in BracketedSegmentRegex().Matches(versionTitle))
        {
            var context = segment.Groups["text"].Value.Trim();
            if (string.Equals(context, "vip", StringComparison.OrdinalIgnoreCase))
            {
                versionMarkers.Add("vip-mix");
            }
            else
            {
                AddVersionContext(versionMarkers, context);
                if (GetNamedRemixMarker(context) is { } remixMarker)
                {
                    versionMarkers.Add(remixMarker);
                }
            }
        }

        var unbracketedTitle = BracketedSegmentRegex().Replace(versionTitle, " ");
        // The text after a quoted title can be promotional copy. End the title's
        // version context at its closing quote and scan the rest independently.
        unbracketedTitle = AttributedQuotedTitleRegex().Replace(unbracketedTitle, "${title} | ");
        foreach (var segment in VersionContextSeparatorRegex().Split(unbracketedTitle).Skip(1))
        {
            AddVersionContext(versionMarkers, segment.Trim().TrimEnd('-').TrimEnd());
        }

        if (LiveVersionContextRegex().IsMatch(versionTitle))
        {
            versionMarkers.Add("live");
        }

        if (SourceVersionContextRegex().IsMatch(normalizedValue))
        {
            versionMarkers.Add("source-context");
        }

        return new ParsedTitleSemantics
        {
            VersionMarkers = versionMarkers
                .Distinct(StringComparer.Ordinal)
                .OrderBy(marker => marker, StringComparer.Ordinal)
                .ToArray(),
            PlaybackModifiers = ExtractMarkers(normalizedValue, PlaybackModifierRegex()),
            PresentationMarkers = ExtractMarkers(normalizedValue, PresentationMarkerRegex())
        };
    }

    private static string NormalizeSemanticsTitle(string value) =>
        NormalizeDashes(StripTrailingYouTubePromotion(value))
            .Replace('（', '(')
            .Replace('）', ')');

    internal static string NormalizeArtistCredit(string value) =>
        TrackTextNormalizer.Normalize(Regex.Replace(value, @"\(([\p{L}\p{Nd}])\)(?=[\p{L}\p{Nd}])", "$1 "));

    internal static IReadOnlyList<string> NormalizeArtistCredits(IEnumerable<string?> credits)
    {
        return credits
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => NormalizeArtistCredit(value!))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();
    }

    internal static bool HaveEquivalentArtistCredits(
        ParsedTrackMetadata observation,
        ParsedTrackMetadata candidate,
        IEnumerable<string?> candidateCredits)
    {
        var normalizedCandidateCredits = NormalizeArtistCredits(candidateCredits);
        if (normalizedCandidateCredits.Count > 0)
        {
            return observation.ArtistCredits.Count > 0
                && observation.ArtistCredits.SequenceEqual(normalizedCandidateCredits, StringComparer.Ordinal);
        }
        if (normalizedCandidateCredits.Count == 0)
        {
            normalizedCandidateCredits = candidate.ArtistCredits;
        }

        if (observation.ArtistCredits.Count > 0
            && observation.ArtistCredits.SequenceEqual(normalizedCandidateCredits, StringComparer.Ordinal))
        {
            return true;
        }

        var observationArtist = TrackTextNormalizer.Normalize(observation.DisplayArtist ?? observation.SearchArtist);
        var candidateArtist = TrackTextNormalizer.Normalize(candidate.DisplayArtist ?? candidate.SearchArtist);
        return !string.IsNullOrWhiteSpace(observationArtist)
            && string.Equals(observationArtist, candidateArtist, StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> BuildObservationArtistCredits(
        string? artist,
        IReadOnlyList<string> featuredArtists)
    {
        var credits = SplitArtistCollaborators(StripFeaturedArtists(artist)).Cast<string?>().ToList();
        credits.AddRange(ExtractFeaturedArtistNames(artist));
        credits.AddRange(featuredArtists);

        return NormalizeArtistCredits(credits);
    }

    internal static IReadOnlyList<string> SplitArtistCollaborators(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return [];
        }

        return ArtistCollaboratorSeparatorRegex().Split(artist)
            .Select(CleanupArtist)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    private static IReadOnlyList<string> ExtractBracketedCollaborators(
        string title,
        string artist,
        string? uploader,
        bool hasYouTubeAttributionFormat)
    {
        if (string.IsNullOrWhiteSpace(uploader))
        {
            return [];
        }

        var match = TrailingCollaboratorRegex().Match(title);
        if (!match.Success || string.IsNullOrWhiteSpace(title[..match.Index]))
        {
            return [];
        }

        var creditedArtists = SplitArtistCollaborators(StripFeaturedArtists(artist));
        var collaborators = SplitArtistCollaborators(match.Groups["artists"].Value);
        var allCreditsAlreadyListed = collaborators.All(
            name => creditedArtists.Contains(name, StringComparer.OrdinalIgnoreCase));
        // The channel or existing credits must corroborate the artist-first attribution.
        if (collaborators.Count == 0 || (!allCreditsAlreadyListed && !hasYouTubeAttributionFormat
            && !creditedArtists.Contains(uploader.Trim(), StringComparer.OrdinalIgnoreCase)))
        {
            return [];
        }

        var allowsSingleName = match.Groups["shorthand"].Success;
        return collaborators.All(name => creditedArtists.Contains(name, StringComparer.OrdinalIgnoreCase)
            || (IsLikelyArtistSegment(name)
                && CollaboratorNameRegex().IsMatch(name)
                && (allowsSingleName || name.Contains(' '))
                && !name.StartsWith("or ", StringComparison.OrdinalIgnoreCase)
                && !HasRecordingDescriptor(name)
                && !BracketedRecordingContextRegex().IsMatch(name)
                && !PlaybackModifierRegex().IsMatch(name)))
            ? collaborators
            : [];
    }

    internal static IReadOnlyList<string> ExtractFeaturedArtistNames(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return [];
        }

        var balancedParentheticalMatches = FindFeaturedParentheticalCredits(title);
        var titleWithoutParentheticalFeatures = StripFeaturedParentheticalSegments(title);
        var regexMatches = FeaturedArtistCaptureRegex().Matches(titleWithoutParentheticalFeatures)
            .SelectMany(match => match.Groups["artists"].Value
                .Split([",", " & ", " and "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();

        return regexMatches.Concat(balancedParentheticalMatches)
            .Select(CleanupArtist)
            .Where(artist => !string.IsNullOrWhiteSpace(artist))
            .Select(artist => artist!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> FindFeaturedParentheticalCredits(string title)
    {
        var credits = new List<string>();
        for (var index = 0; index < title.Length; index++)
        {
            if (title[index] is not ('(' or '[' or '（'))
            {
                continue;
            }

            var end = FindMatchingBracket(title, index);
            if (end <= index + 1)
            {
                continue;
            }

            var content = title[(index + 1)..end].Trim();
            var prefix = FeaturedPrefixRegex().Match(content);
            if (!prefix.Success)
            {
                continue;
            }

            credits.AddRange(content[prefix.Length..]
                .Split([",", " & ", " and "], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
            index = end;
        }

        return credits;
    }

    private static int FindMatchingBracket(string value, int start)
    {
        var expectedClosers = new Stack<char>();
        for (var index = start; index < value.Length; index++)
        {
            switch (value[index])
            {
                case '(':
                    expectedClosers.Push(')');
                    break;
                case '[':
                    expectedClosers.Push(']');
                    break;
                case '（':
                    expectedClosers.Push('）');
                    break;
                case ')' or ']' or '）':
                    if (expectedClosers.Count == 0 || expectedClosers.Pop() != value[index])
                    {
                        return -1;
                    }

                    if (expectedClosers.Count == 0)
                    {
                        return index;
                    }

                    break;
            }
        }

        return -1;
    }

    private static string? AppendFeaturedArtists(string? artist, IReadOnlyList<string> featuredArtists)
    {
        if (featuredArtists.Count == 0)
        {
            return artist;
        }

        var additions = featuredArtists
            .Where(featured => string.IsNullOrWhiteSpace(artist)
                || !TrackTextNormalizer.Normalize(artist).Contains(
                    TrackTextNormalizer.Normalize(featured),
                    StringComparison.Ordinal))
            .ToArray();
        if (additions.Length == 0)
        {
            return artist;
        }

        return string.IsNullOrWhiteSpace(artist)
            ? string.Join(", ", additions)
            : $"{artist}, {string.Join(", ", additions)}";
    }

    private static string CleanupTitle(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var cleaned = NormalizeDashes(value);
        cleaned = StripBracketedNoise(cleaned);
        cleaned = StripPlaybackModifiers(cleaned);
        return CleanupWhitespace(cleaned.Trim(' ', '-', '|'));
    }

    private static string? CleanupArtist(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var cleaned = NormalizeDashes(value);
        cleaned = TopicSuffixRegex().Replace(cleaned, string.Empty);
        cleaned = StripBracketedNoise(cleaned);
        cleaned = CleanupWhitespace(cleaned.Trim(' ', '-', '|'));
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static bool IsTopicChannel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return TopicSuffixRegex().IsMatch(NormalizeDashes(value));
    }

    private static (string Title, string? Artist) ExtractDecoratedArtistTitle(
        string title,
        string? suppliedArtist)
    {
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(suppliedArtist))
        {
            return (title, null);
        }

        if (title.StartsWith('【'))
        {
            var closingBracket = title.IndexOf('】');
            if (closingBracket > 1)
            {
                var taggedArtist = CleanupArtist(title[1..closingBracket]);
                if (IsSuppliedArtist(taggedArtist, suppliedArtist))
                {
                    return (title[(closingBracket + 1)..].Trim(), taggedArtist);
                }
            }
        }

        var openingQuote = title.IndexOf('「');
        var closingQuote = openingQuote < 0 ? -1 : title.IndexOf('」', openingQuote + 1);
        if (openingQuote > 0 && closingQuote > openingQuote + 1)
        {
            var taggedArtist = CleanupArtist(title[..openingQuote]);
            if (IsSuppliedArtist(taggedArtist, suppliedArtist))
            {
                return (title[(openingQuote + 1)..closingQuote].Trim(), taggedArtist);
            }
        }

        return (title, null);
    }

    private static bool IsSuppliedArtist(string? taggedArtist, string suppliedArtist)
    {
        var normalizedTag = TrackTextNormalizer.Normalize(taggedArtist);
        var normalizedSuppliedArtist = TrackTextNormalizer.Normalize(suppliedArtist);
        return !string.IsNullOrWhiteSpace(normalizedTag)
            && (string.Equals(normalizedTag, normalizedSuppliedArtist, StringComparison.Ordinal)
                || normalizedSuppliedArtist.StartsWith($"{normalizedTag} ", StringComparison.Ordinal));
    }

    private static string NormalizeDashes(string value) => SpacedDashRegex().Replace(value, "-")
        .Replace("\u2013", "-", StringComparison.Ordinal)
        .Replace("\u2014", "-", StringComparison.Ordinal);

    private static string NormalizeYouTubeArtistTitle(string title, string? uploader)
    {
        if (string.IsNullOrWhiteSpace(uploader))
        {
            return title;
        }

        uploader = uploader.Trim();
        var genreRelease = YouTubeGenreReleaseRegex().Match(title);
        if (genreRelease.Success)
        {
            var publisher = genreRelease.Groups["publisher"].Value;
            if (string.Equals(uploader, publisher, StringComparison.OrdinalIgnoreCase)
                || uploader.StartsWith(publisher + " ", StringComparison.OrdinalIgnoreCase))
            {
                var attribution = genreRelease.Groups["attribution"].Value;
                var separator = attribution.IndexOf(" - ", StringComparison.Ordinal);
                if (separator > 0 && IsLikelyArtistAttribution(CleanupArtist(attribution[..separator])))
                {
                    return attribution;
                }
            }
        }

        // A missing space is ambiguous unless the uploader is one of the credits before the dash.
        var dash = NormalizeDashes(title).IndexOf("- ", StringComparison.Ordinal);
        var hasArtistTitleSeparator = false;
        if (dash > 0 && !string.IsNullOrWhiteSpace(title[(dash + 2)..]))
        {
            var artist = CleanupArtist(title[..dash]);
            if (IsLikelyArtistAttribution(artist))
            {
                hasArtistTitleSeparator = char.IsWhiteSpace(title[dash - 1]);
                if (!hasArtistTitleSeparator && title[dash] == '-' && title[dash - 1] != '-'
                    && (string.Equals(artist, uploader, StringComparison.OrdinalIgnoreCase)
                        || SplitArtistCollaborators(StripFeaturedArtists(artist))
                            .Contains(uploader, StringComparer.OrdinalIgnoreCase)))
                {
                    title = title.Insert(dash, " ");
                    hasArtistTitleSeparator = true;
                }
            }
        }

        var pipe = title.LastIndexOf(" | ", StringComparison.Ordinal);
        return hasArtistTitleSeparator && pipe > dash + 2
            && string.Equals(title[(pipe + 3)..].Trim(), uploader, StringComparison.OrdinalIgnoreCase)
            ? title[..pipe]
            : title;
    }

    private static string StripTrailingYouTubePromotion(string value)
    {
        while (TrailingYouTubePromotionRegex().Match(value) is { Success: true } match)
        {
            var title = value[..match.Index].TrimEnd();
            if (title.Length == 0
                || title[^1] is '-' or '|' or '\u2011' or '\u2012' or '\u2013' or '\u2014'
                || (match.Groups["audio"].Success && TrailingFeaturedPrefixRegex().IsMatch(title)))
            {
                break;
            }

            value = title;
        }

        return value;
    }

    private static string StripBracketedNoise(string value)
    {
        return BracketedSegmentRegex().Replace(value, match =>
        {
            var text = match.Groups["text"].Value;
            if (!NoiseContentRegex().IsMatch(text)
                || RecordingDescriptorRegex().IsMatch(text)
                || VersionMarkerRegex().IsMatch(text)
                || PlaybackModifierRegex().IsMatch(text)
                || BracketedRecordingContextRegex().IsMatch(text)
                || FeaturedArtistCaptureRegex().IsMatch(text))
            {
                return match.Value;
            }

            return " ";
        });
    }

    private static string StripTrailingContextSegments(string value)
    {
        var segments = value
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (segments.Length <= 1)
        {
            return value;
        }

        return segments.Skip(1).Any(segment => NoiseContentRegex().IsMatch(segment))
            ? segments[0]
            : value;
    }

    /// <summary>
    /// Removes a trailing work or franchise name from title forms such as
    /// "Song | Cover Description - Series: Subtitle". The context is only
    /// recognized when a pipe-delimited title precedes the dash and the suffix
    /// has a clear work-title marker, so ordinary "Artist - Song" titles remain intact.
    /// </summary>
    internal static string? StripEmbeddedWorkContext(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = NormalizeDashes(value);
        var pipeIndex = normalized.IndexOf('|');
        var separatorIndex = normalized.LastIndexOf(" - ", StringComparison.Ordinal);
        if (pipeIndex <= 0 || separatorIndex <= pipeIndex)
        {
            return null;
        }

        var suffix = normalized[(separatorIndex + 3)..].Trim();
        var descriptor = normalized[(pipeIndex + 1)..separatorIndex].Trim();
        if (!HasRecordingDescriptor(descriptor) || !HasClearWorkTitleMarker(suffix))
        {
            return null;
        }

        var title = normalized[..separatorIndex].Trim();
        return string.IsNullOrWhiteSpace(title) ? null : title;
    }

    private static string NormalizeEmbeddedContextTitleForSearch(string value)
    {
        return CleanupWhitespace(Regex.Replace(value, @"\s*\|\s*", " - "));
    }

    private static bool HasClearWorkTitleMarker(string value)
    {
        return value.Contains(':')
            || value.Any(character => character is >= '\u3040' and <= '\u30ff'
                or >= '\u3400' and <= '\u9fff');
    }

    private static bool HasRecordingDescriptor(string value)
    {
        return RecordingDescriptorRegex().IsMatch(value);
    }

    internal static string StripTrailingSoundtrackContext(string value)
    {
        var cleaned = value;
        while (!string.IsNullOrWhiteSpace(cleaned))
        {
            var bracketedMatch = TrailingBracketedContextRegex().Match(cleaned);
            if (bracketedMatch.Success && SoundtrackContextRegex().IsMatch(bracketedMatch.Groups["context"].Value.Trim()))
            {
                cleaned = cleaned[..bracketedMatch.Index].TrimEnd();
                continue;
            }

            var removedSuffix = false;
            foreach (var separator in ArtistTitleSeparators.Append(" | "))
            {
                var separatorIndex = cleaned.LastIndexOf(separator, StringComparison.Ordinal);
                if (separatorIndex <= 0)
                {
                    continue;
                }

                var context = cleaned[(separatorIndex + separator.Length)..].Trim();
                if (!SoundtrackContextRegex().IsMatch(context))
                {
                    continue;
                }

                cleaned = cleaned[..separatorIndex].TrimEnd();
                removedSuffix = true;
                break;
            }

            if (!removedSuffix)
            {
                break;
            }
        }

        return CleanupWhitespace(cleaned.Trim(' ', '-', '|'));
    }

    private static string StripTrailingDashVersionContext(
        string value,
        string? suppliedArtist,
        bool parseArtistFromTitle,
        out string? namedRemixMarker)
    {
        namedRemixMarker = null;
        var separators = DashVersionSeparatorRegex().Matches(value);
        var separator = separators.LastOrDefault();
        if (separator is null || separator.Index <= 0)
        {
            return value;
        }

        var prefix = value[..separator.Index].Trim();
        var suffix = value[(separator.Index + separator.Length)..].Trim();
        var hasSuppliedArtist = !string.IsNullOrWhiteSpace(suppliedArtist);
        // A single dash after the known performer can introduce a song title such as "TV Size".
        var introducesTitle = parseArtistFromTitle && separators.Count == 1 && hasSuppliedArtist
            && IsSuppliedArtist(CleanupArtist(prefix), suppliedArtist!);
        if (TvSizeVersionRegex().IsMatch(suffix))
        {
            return introducesTitle ? value : prefix;
        }

        if (!hasSuppliedArtist)
        {
            return value;
        }

        if (!introducesTitle)
        {
            namedRemixMarker = GetNamedRemixMarker(StripFeaturedArtists(suffix)?.Trim() ?? suffix);
        }

        return IsKnownVersionMarker(suffix) || LiveVersionSuffixRegex().IsMatch(suffix)
            || GetNamedVersionMarker(suffix) is not null || namedRemixMarker is not null
            ? prefix
            : value;
    }

    private static string? GetNamedRemixMarker(string context)
    {
        var remix = NamedRemixSuffixRegex().Match(context);
        if (!remix.Success || FeaturedPrefixRegex().IsMatch(context) || NoiseContentRegex().IsMatch(context))
        {
            return null;
        }

        var name = CleanupWhitespace(remix.Groups["name"].Value.Normalize(NormalizationForm.FormKC).ToLowerInvariant());
        return IsKnownVersionMarker(name) || name is "club" or "dance" or "live" or "original" or "vip"
            ? null
            : $"remix:{name}";
    }

    private static void AddVersionContext(List<string> markers, string context)
    {
        if (TvSizeVersionRegex().IsMatch(context))
        {
            markers.Add("tv-size");
            return;
        }

        var liveVersion = LiveVersionSuffixRegex().Match(context);
        if (liveVersion.Success)
        {
            markers.Add("live");
            AddLiveLabel("live-venue", liveVersion.Groups["venue"].Value);
            AddLiveLabel("live-event", liveVersion.Groups["event"].Value);
            return;
        }

        var marker = GetNamedVersionMarker(context);
        if (marker is not null)
        {
            markers.Add(marker);
        }

        void AddLiveLabel(string kind, string label)
        {
            var normalized = NonLabelCharacterRegex().Replace(
                label.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), " ").Trim();
            if (normalized.Length > 0)
            {
                markers.Add($"{kind}:{normalized}");
            }
        }
    }

    private static string? GetNamedVersionMarker(string context)
    {
        var namedVersion = NamedVersionSuffixRegex().Match(context);
        if (!namedVersion.Success || FeaturedPrefixRegex().IsMatch(context) || NoiseContentRegex().IsMatch(context))
        {
            return null;
        }

        var name = namedVersion.Groups["name"].Value;
        if (string.Equals(name, "vip", StringComparison.OrdinalIgnoreCase))
        {
            return "vip-mix";
        }

        // Existing markers already identify versions such as "Acoustic Version" and "Radio Edit".
        return IsKnownVersionMarker(name) ? null : $"version:{TrackTextNormalizer.Normalize(name)}";
    }

    private static bool IsKnownVersionMarker(string value)
    {
        var marker = VersionMarkerRegex().Match(value);
        return marker.Success && marker.Index == 0 && marker.Length == value.Length;
    }

    private static string StripPlaybackModifiers(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return CleanupWhitespace(PlaybackModifierRegex().Replace(value, " "));
    }

    internal static string? StripFeaturedArtists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        var cleaned = StripFeaturedParentheticalSegments(value);
        cleaned = FeaturedInlineRegex().Replace(cleaned, " ");
        cleaned = CleanupWhitespace(cleaned);
        return string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
    }

    private static string StripFeaturedParentheticalSegments(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] is '(' or '[' or '（')
            {
                var end = FindMatchingBracket(value, index);
                if (end > index + 1
                    && FeaturedPrefixRegex().IsMatch(value[(index + 1)..end].Trim()))
                {
                    builder.Append(' ');
                    index = end;
                    continue;
                }
            }

            builder.Append(value[index]);
        }

        return builder.ToString();
    }

    private static bool IsLikelyArtistAttribution(string? value)
    {
        if (value is null || value.Contains('|', StringComparison.Ordinal) || value.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var baseArtist = StripFeaturedArtists(value);
        if (IsLikelyArtistSegment(baseArtist))
        {
            return true;
        }

        if (baseArtist?.Contains(" & ", StringComparison.Ordinal) != true)
        {
            return false;
        }

        var collaborators = SplitArtistCollaborators(baseArtist);
        return collaborators.Count > 1 && collaborators.All(IsLikelyArtistSegment);
    }

    private static bool IsLikelyArtistSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (value.Contains('|', StringComparison.Ordinal) || value.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (NoiseContentRegex().IsMatch(value))
        {
            return false;
        }

        var wordCount = value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
        return wordCount is > 0 and <= 6;
    }

    private static string CleanupWhitespace(string value) => WhitespaceRegex().Replace(value, " ").Trim();

    private static IReadOnlyList<string> ExtractMarkers(string value, Regex regex)
    {
        return regex.Matches(value)
            .Select(match => NormalizeMarker(match.Value))
            .Where(match => !string.IsNullOrWhiteSpace(match))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(match => match, StringComparer.Ordinal)
            .ToArray();
    }

    private static string NormalizeMarker(string value)
    {
        var marker = CleanupWhitespace(value.ToLowerInvariant());
        if (marker.Contains("remaster", StringComparison.Ordinal)) return "remaster";
        if (marker.Contains("radio", StringComparison.Ordinal)) return "radio-edit";
        if (marker.Contains("vip", StringComparison.Ordinal)) return "vip-mix";
        if (marker.Contains("extended", StringComparison.Ordinal)) return "extended-mix";
        if (marker.Contains("club", StringComparison.Ordinal)) return "club-mix";
        if (marker.Contains("original", StringComparison.Ordinal)) return "original-mix";
        if (marker.Contains("remix", StringComparison.Ordinal)) return "remix";
        if (marker.Contains("official", StringComparison.Ordinal) && marker.Contains("video", StringComparison.Ordinal)) return "official-video";
        if (marker.Contains("lyric", StringComparison.Ordinal) && marker.Contains("video", StringComparison.Ordinal)) return "lyric-video";
        return marker;
    }

    [GeneratedRegex(@"(?<=\s)[\u2011\u2012](?=\s)")]
    private static partial Regex SpacedDashRegex();

    [GeneratedRegex(@"(?:\s*\[\s*(?:premiere|exclusive(?:\s+premiere)?)\s*\]|\s*【\s*official\s+mv\s*】|(?<audio>\s+official\s+audio))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingYouTubePromotionRegex();

    [GeneratedRegex(@"^\s*\[(?:trance|drumstep)\] - (?<attribution>.+) \[(?<publisher>[^\[\]\r\n]+?) Release\]\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex YouTubeGenreReleaseRegex();

    [GeneratedRegex(@"\b(?:feat|ft|featuring)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingFeaturedPrefixRegex();

    [GeneratedRegex(@"\((?<text>[^()\r\n]*)\)|\[(?<text>[^\[\]\r\n]*)\]|（(?<text>[^（）\r\n]*)）")]
    private static partial Regex BracketedSegmentRegex();

    [GeneratedRegex(@"[\[(](?<context>[^\])]+)[\])]\s*$")]
    private static partial Regex TrailingBracketedContextRegex();

    [GeneratedRegex(@"^(?:OST|(?i:(?:original|official)(?:\s+motion\s+picture)?\s+soundtrack|video\s+game\s+soundtrack))$")]
    private static partial Regex SoundtrackContextRegex();

    [GeneratedRegex(@"\b(official|video|audio|lyrics|lyric|visualizer|hq|hd|copyright\s*free|future\s*bass|ncs|worlds\s+\d{4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoiseContentRegex();

    [GeneratedRegex(@"\blive\b|^\s*from\s+", RegexOptions.IgnoreCase)]
    private static partial Regex BracketedRecordingContextRegex();

    [GeneratedRegex(@"\b(speed\s*up|sped\s*up|nightcore|slowed(?:\s*\+\s*reverb)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlaybackModifierRegex();

    [GeneratedRegex(@"\b(intro\s+dirty|acoustic|remix(?:ed)?|remaster(?:ed)?|instrumental|karaoke|demo|dirty|clean|intro|outro|radio(?:\s+(?:edit|version))?|vip\s+mix|extended(?:\s+mix)?|club\s+mix|original\s+mix|acapella|stripped|cover|mashup|edit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VersionMarkerRegex();

    [GeneratedRegex(@"(?:[\[(]\s*live(?:\s+(?:version|recording|at|from|in)\b[^\])]*)?\s*[\])]|(?:^|\s[-|]\s)live(?:\s+(?:version|recording))?\s*$|\blive\s+(?:version|recording)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex LiveVersionContextRegex();

    [GeneratedRegex("""^(?:["“](?<event>[^"”]+)["”]\s+)?live(?:\s+(?:version|recording)\.?|\s+(?:at|from|in)\s+(?<venue>\S.*))?$""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LiveVersionSuffixRegex();

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}]+")]
    private static partial Regex NonLabelCharacterRegex();

    [GeneratedRegex(@"^[^「\r\n()\[\]|]+「(?<title>[^」\r\n]+)」")]
    private static partial Regex AttributedQuotedTitleRegex();

    [GeneratedRegex(@"\s+-\s*(?=[^\s-])")]
    private static partial Regex DashVersionSeparatorRegex();

    [GeneratedRegex(@"\s+-\s*(?=[^\s-])|\|")]
    private static partial Regex VersionContextSeparatorRegex();

    [GeneratedRegex(@"^tv(?:\s+|[-\u2010\u2011])size$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TvSizeVersionRegex();

    [GeneratedRegex(@"^(?<name>[\p{L}\p{N}][\p{L}\p{M}\p{N}\s.'’\-]*?)\s+(?:version|ver)\.?$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedVersionSuffixRegex();

    [GeneratedRegex(@"^(?<name>[\p{L}\p{N}][^()\[\]|/\r\n]*?)\s+remix$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedRemixSuffixRegex();

    [GeneratedRegex(@"[\[(]\s*from\s+[^\])]+[\])]|(?:\s[-|]\sfrom\s+.+$)|〈[^〉]*(?:アニメMV|主題歌)[^〉]*〉", RegexOptions.IgnoreCase)]
    private static partial Regex SourceVersionContextRegex();

    [GeneratedRegex(@"\b(official\s+(?:music\s+)?video|lyric(?:s)?\s+video|visualizer)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PresentationMarkerRegex();

    [GeneratedRegex(@"\b(?:feat|ft|featuring)\.?\s+(?<artists>.*?)(?=\s+[-\u2011-\u2014]\s+|[\[\]()（）【】|]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex FeaturedArtistCaptureRegex();

    [GeneratedRegex(@"\s*(?:,|&|\band\b)\s*|\s+[x×]\s+", RegexOptions.IgnoreCase)]
    private static partial Regex ArtistCollaboratorSeparatorRegex();

    [GeneratedRegex(@"\s*\((?:with|(?<shorthand>w/))\s+(?<artists>[^()\r\n]+)\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingCollaboratorRegex();

    [GeneratedRegex(@"^\p{Lu}[\p{L}\p{M}\p{Nd}.'’\-]*(?: \p{Lu}[\p{L}\p{M}\p{Nd}.'’\-]*)*$")]
    private static partial Regex CollaboratorNameRegex();

    [GeneratedRegex(@"^(?:feat|ft|featuring)\.?\s+", RegexOptions.IgnoreCase)]
    private static partial Regex FeaturedPrefixRegex();

    [GeneratedRegex(@"\s+\b(feat|ft|featuring)\.?\s+.+$", RegexOptions.IgnoreCase)]
    private static partial Regex FeaturedInlineRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\b(cover|remix|arrangement|arranged|instrumental|acoustic|version|edit|mix)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RecordingDescriptorRegex();

    [GeneratedRegex(@"\s*-\s*topic$", RegexOptions.IgnoreCase)]
    private static partial Regex TopicSuffixRegex();
}
