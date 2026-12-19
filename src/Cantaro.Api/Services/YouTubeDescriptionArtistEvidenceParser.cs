using System.Text.RegularExpressions;

namespace Cantaro.Api.Services;

public sealed record YouTubeDescriptionArtistCredit(
    string Title,
    string Artist,
    string EvidenceLine,
    int LineNumber);

public sealed record YouTubeDescriptionArtistEvidence(
    IReadOnlyList<YouTubeDescriptionArtistCredit> Credits,
    bool HasConflictingAttributions);

/// <summary>
/// Extracts recording-artist evidence only when a description explicitly attributes
/// an exact title anchor. This is evidence for matching, not an identity decision.
/// </summary>
public static class YouTubeDescriptionArtistEvidenceParser
{
    private static readonly Regex TitleSeparatorRegex = new(@"\s+[-–—]\s+", RegexOptions.CultureInvariant);
    private static readonly Regex HeadingArtistRegex = new(
        @"^(?:featured artist|artist|performed by|vocals performed by|cover artist)\s*:\s*(?<artist>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CoverArtistHeadingRegex = new(
        @"^cover artist\s*:\s*(?<artist>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ByAttributionRegex = new(
        @"^(?<title>.+?)\s+by\s+(?<artist>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ExcludedSectionRegex = new(
        @"^(?:lyrics|tracklist|timestamps|previous\b|related\b|recommended\b|production credits\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ExcludedParagraphRegex = new(
        @"^(?:artwork|follow)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ExcludedLineRegex = new(
        @"^(?:listen|check out|also|subscribe|support|written|produced|mixed|mastered|video|artwork|original|cover of|remix of|official audio|official video|lyrics)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PromotionalDirectiveRegex = new(
        @"^(?:download|share)\s+(?<credit>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PromotionalEndingRegex = new(
        @"\s+(?:out now|with your friends)[!.?…\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ArtistNoiseRegex = new(
        @"\b(?:follow|subscribe|artwork|lyrics|check out|previous|listen|written by|produced by|official audio|official video|original mix|cover|remix of)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static YouTubeDescriptionArtistEvidence Extract(
        string? rawTitle,
        string? description,
        IEnumerable<string?>? additionalTitleAnchors = null)
    {
        if (string.IsNullOrWhiteSpace(rawTitle) || string.IsNullOrWhiteSpace(description))
        {
            return new([], false);
        }

        var firstSegment = Regex.Split(rawTitle, @"\s*(?:\|\||\||/{2,})\s*")[0];
        var anchors = BuildAnchors(rawTitle, firstSegment, additionalTitleAnchors);
        if (anchors.Count == 0)
        {
            return new([], false);
        }

        var normalizedRawTitle = TrackTextNormalizer.Normalize(Clean(rawTitle));
        var normalizedFirstSegment = TrackTextNormalizer.Normalize(Clean(firstSegment));
        var originalSemantics = TrackMetadataParser.ExtractTitleSemantics(rawTitle);
        var lines = description.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var found = new List<YouTubeDescriptionArtistCredit>();
        var inlineCredits = new List<YouTubeDescriptionArtistCredit>(2);
        var excludedSection = false;
        var excludedParagraph = false;

        for (var index = 0; index < lines.Length && index < 1000; index++)
        {
            var line = Clean(lines[index]);
            if (line.Length == 0)
            {
                excludedParagraph = false;
                continue;
            }

            if (ExcludedSectionRegex.IsMatch(line))
            {
                excludedSection = true;
                continue;
            }

            if (ExcludedParagraphRegex.IsMatch(line))
            {
                excludedParagraph = true;
                continue;
            }

            if (excludedSection || excludedParagraph || line.Length > 200
                || line.Contains("http", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ExcludedLineRegex.IsMatch(line))
            {
                continue;
            }

            inlineCredits.Clear();

            // A cover artist heading names the performer of the cover itself. It is
            // useful when the description discusses a source composer separately and
            // does not repeat the recording title next to each credit.
            var coverArtist = CoverArtistHeadingRegex.Match(line);
            if (coverArtist.Success
                && originalSemantics.VersionMarkers.Contains("cover", StringComparer.Ordinal))
            {
                TryAdd(inlineCredits, rawTitle, coverArtist.Groups["artist"].Value, line, index);
            }

            // A repeated video title supplies no independent performer credit.
            var normalizedLine = TrackTextNormalizer.Normalize(line);
            if (normalizedLine != normalizedRawTitle && normalizedLine != normalizedFirstSegment)
            {
                var parts = TitleSeparatorRegex.Split(line);
                if (parts.Length == 2)
                {
                    var firstIsTitle = MatchesTitleAnchor(parts[0]);
                    var secondIsTitle = MatchesTitleAnchor(parts[1]);
                    if (secondIsTitle && IsPromotionalTitleEcho(parts[0]))
                    {
                        continue;
                    }

                    if (firstIsTitle != secondIsTitle)
                    {
                        var titleIndex = firstIsTitle ? 0 : 1;
                        TryAdd(inlineCredits, parts[titleIndex], parts[1 - titleIndex], line, index);
                    }
                }

                var byAttribution = ByAttributionRegex.Match(line);
                if (byAttribution.Success)
                {
                    TryAdd(inlineCredits, byAttribution.Groups["title"].Value, byAttribution.Groups["artist"].Value, line, index);
                }
            }

            if (inlineCredits.Count == 1)
            {
                found.Add(inlineCredits[0]);
            }

            var heading = Regex.Replace(line, @"^(?:song|track|title)\s*:\s*", "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (!MatchesAnchor(heading))
            {
                continue;
            }

            for (var next = index + 1; next <= Math.Min(index + 4, lines.Length - 1); next++)
            {
                var creditLine = Clean(lines[next]);
                if (creditLine.Length == 0)
                {
                    continue;
                }

                var match = HeadingArtistRegex.Match(creditLine);
                if (!match.Success)
                {
                    break;
                }

                TryAdd(found, heading, match.Groups["artist"].Value, $"{line} / {creditLine}", index);
            }
        }

        var distinct = found
            .DistinctBy(credit => (
                TrackTextNormalizer.Normalize(credit.Title),
                string.Join("|", TrackMetadataParser.Parse(credit.Title, credit.Artist).ArtistCredits)))
            .ToArray();
        var artistFamilies = distinct
            .Select(credit => string.Join("|", TrackMetadataParser.Parse(credit.Title, credit.Artist).ArtistCredits))
            .Where(credits => !string.IsNullOrWhiteSpace(credits))
            .Distinct(StringComparer.Ordinal)
            .Count();

        return new(distinct, artistFamilies > 1);

        bool MatchesAnchor(string title) => anchors.Contains(TrackTextNormalizer.Normalize(Clean(title)));

        bool MatchesTitleAnchor(string title) => MatchesAnchor(title)
            || MatchesAnchor(TrackMetadataParser.Parse(Clean(title), null).SearchTitle);

        bool IsPromotionalTitleEcho(string leadingPart)
        {
            var directive = PromotionalDirectiveRegex.Match(leadingPart);
            if (!directive.Success)
            {
                return false;
            }

            // Download and Share can also be part of an artist name. Require the
            // directive to repeat the leading part of the published video title.
            var separator = TitleSeparatorRegex.Match(firstSegment);
            return separator.Success
                && TrackTextNormalizer.Normalize(directive.Groups["credit"].Value)
                    == TrackTextNormalizer.Normalize(firstSegment[..separator.Index]);
        }

        void TryAdd(List<YouTubeDescriptionArtistCredit> credits, string title, string artist, string evidenceLine, int lineIndex)
        {
            title = Clean(title);
            artist = Clean(artist);
            if (!MatchesTitleAnchor(title) || artist.Length is < 2 or > 100
                || string.IsNullOrWhiteSpace(TrackTextNormalizer.Normalize(artist))
                || artist.Contains(':')
                || artist.Contains('/')
                || ArtistNoiseRegex.IsMatch(artist))
            {
                return;
            }

            // Title parsing can discard the promotional suffix with a featured
            // artist credit. An exact anchor can legitimately end in these words.
            if (PromotionalEndingRegex.IsMatch(title) && !MatchesAnchor(title))
            {
                return;
            }

            var proposedSemantics = TrackMetadataParser.ExtractTitleSemantics(title);
            if (proposedSemantics.VersionMarkers.Except(originalSemantics.VersionMarkers).Any()
                || proposedSemantics.PlaybackModifiers.Except(originalSemantics.PlaybackModifiers).Any())
            {
                return;
            }

            var parsedArtist = TrackMetadataParser.Parse(title, artist).ArtistCredits;
            if (parsedArtist.Count == 0)
            {
                return;
            }

            credits.Add(new(title, artist, evidenceLine, lineIndex + 1));
        }
    }

    private static HashSet<string> BuildAnchors(string rawTitle, string firstSegment, IEnumerable<string?>? additionalTitleAnchors)
    {
        var variants = new List<string>
        {
            firstSegment,
            TrackMetadataParser.Parse(firstSegment, null).SearchTitle,
            TrackMetadataParser.Parse(rawTitle, null).SearchTitle
        };
        variants.AddRange(TitleSeparatorRegex.Split(firstSegment));
        if (additionalTitleAnchors is not null)
        {
            variants.AddRange(additionalTitleAnchors
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!));
        }

        return variants
            .Select(value => TrackTextNormalizer.Normalize(Clean(value ?? string.Empty)))
            .Where(value => value.Length > 1)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string Clean(string value) => Regex.Replace(value.Trim(), @"^[^\p{L}\p{Nd}(]+", "")
        .Trim().Trim('"', '\'', '“', '”', '‘', '’');
}
