using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cantaro.Api.Services;

public static partial class TrackTextNormalizer
{
    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var lettersAndSpacingMarks = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                lettersAndSpacingMarks.Append(character);
            }
        }

        var normalized = lettersAndSpacingMarks.ToString().Normalize(NormalizationForm.FormC);
        normalized = BracketedNoiseRegex().Replace(normalized, " ");
        normalized = NoiseTokenRegex().Replace(normalized, " ");
        normalized = NonLetterOrDigitRegex().Replace(normalized, " ");
        normalized = WhitespaceRegex().Replace(normalized, " ").Trim();

        return normalized;
    }

    public static decimal CalculateSimilarity(string? left, string? right)
    {
        var normalizedLeft = Normalize(left);
        var normalizedRight = Normalize(right);

        if (string.IsNullOrEmpty(normalizedLeft) || string.IsNullOrEmpty(normalizedRight))
        {
            return 0m;
        }

        if (AreNormalizedTitlesEquivalent(normalizedLeft, normalizedRight))
        {
            return 1m;
        }

        if (normalizedLeft.Contains(normalizedRight, StringComparison.Ordinal) ||
            normalizedRight.Contains(normalizedLeft, StringComparison.Ordinal))
        {
            return 0.9m;
        }

        var leftWords = normalizedLeft.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var rightWords = normalizedRight.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (leftWords.Length == 0 || rightWords.Length == 0)
        {
            return 0m;
        }

        var leftSet = leftWords.ToHashSet(StringComparer.Ordinal);
        var rightSet = rightWords.ToHashSet(StringComparer.Ordinal);
        var intersection = leftSet.Intersect(rightSet, StringComparer.Ordinal).Count();
        var union = leftSet.Union(rightSet, StringComparer.Ordinal).Count();

        if (union == 0)
        {
            return 0m;
        }

        return Math.Round((decimal)intersection / union, 3, MidpointRounding.AwayFromZero);
    }

    public static bool AreEquivalentTitles(string? left, string? right)
    {
        var normalizedLeft = Normalize(left);
        var normalizedRight = Normalize(right);
        return AreNormalizedTitlesEquivalent(normalizedLeft, normalizedRight);
    }

    internal static bool AreEquivalentProviderTitleFormats(string left, string right)
    {
        // Keep the entire parsed title, including bracketed text, for these comparisons.
        left = WhitespaceRegex().Replace(left, " ").Trim();
        right = WhitespaceRegex().Replace(right, " ").Trim();
        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(
                InternalAmpersandRegex().Replace(left, "and"),
                InternalAmpersandRegex().Replace(right, "and"),
                StringComparison.OrdinalIgnoreCase)
            || HasEquivalentSoundtrackCredit(left, right)
            || HasEquivalentSoundtrackCredit(right, left);
    }

    private static bool HasEquivalentSoundtrackCredit(string parenthesizedTitle, string dashTitle)
    {
        var credit = ParenthesizedSoundtrackCreditRegex().Match(parenthesizedTitle);
        if (!credit.Success || credit.Index == 0)
        {
            return false;
        }

        var title = parenthesizedTitle[..credit.Index].TrimEnd();
        if (!dashTitle.StartsWith(title, StringComparison.OrdinalIgnoreCase)
            || dashTitle.Length <= title.Length + 3)
        {
            return false;
        }

        return dashTitle.AsSpan(title.Length, 3) is " - " or " \u2013 " or " \u2014 "
            && dashTitle.AsSpan(title.Length + 3).Equals(credit.Groups["credit"].ValueSpan.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool AreNormalizedTitlesEquivalent(string normalizedLeft, string normalizedRight)
    {
        if (string.IsNullOrEmpty(normalizedLeft) || string.IsNullOrEmpty(normalizedRight))
        {
            return false;
        }

        if (string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal))
        {
            return true;
        }

        var leftHasSpaces = normalizedLeft.Contains(' ');
        var rightHasSpaces = normalizedRight.Contains(' ');
        return leftHasSpaces != rightHasSpaces
            && string.Equals(
                normalizedLeft.Replace(" ", string.Empty, StringComparison.Ordinal),
                normalizedRight.Replace(" ", string.Empty, StringComparison.Ordinal),
                StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\[(.*?)\]|\((.*?)\)", RegexOptions.Compiled)]
    private static partial Regex BracketedNoiseRegex();

    [GeneratedRegex(@"\b(official|video|audio|lyrics|lyric|hd|hq|remaster|remastered)\b", RegexOptions.Compiled)]
    private static partial Regex NoiseTokenRegex();

    [GeneratedRegex(@"[^\p{L}\p{Nd}\s]", RegexOptions.Compiled)]
    private static partial Regex NonLetterOrDigitRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"(?<=[\p{L}\p{M}\p{N}] )&(?= [\p{L}\p{N}])")]
    private static partial Regex InternalAmpersandRegex();

    [GeneratedRegex(@"\((?<credit>[^()]*\bfrom [^()]+)\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParenthesizedSoundtrackCreditRegex();
}
