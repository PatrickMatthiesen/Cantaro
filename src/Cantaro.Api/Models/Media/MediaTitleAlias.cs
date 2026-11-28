using System.Globalization;
using System.Text.RegularExpressions;

namespace Cantaro.Api.Models;

public partial class MediaTitleAlias
{
    public Guid MediaTitleId { get; set; }
    public required string NormalizedTitle { get; set; }
    public string? SeasonFamily { get; set; }
    public MediaTitle MediaTitle { get; set; } = null!;

    public static string Normalize(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var chars = title.ToLowerInvariant()
            .Replace(":", " ", StringComparison.Ordinal)
            .Replace(".", " ", StringComparison.Ordinal)
            .Replace("-", " ", StringComparison.Ordinal)
            .Replace("—", " ", StringComparison.Ordinal)
            .Replace("–", " ", StringComparison.Ordinal)
            .Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("’", string.Empty, StringComparison.Ordinal)
            .Replace("‘", string.Empty, StringComparison.Ordinal)
            .Replace("\"", string.Empty, StringComparison.Ordinal);

        return string.Join(' ', chars.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    public static (string Season, int Number)? ReadSeasonPart(string normalizedTitle)
    {
        var match = SeasonPartPattern().Match(normalizedTitle);
        return match.Success && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.None,
            CultureInfo.InvariantCulture, out var number)
            ? (match.Groups[1].Value, number)
            : null;
    }

    [GeneratedRegex(@"^(.+?) \(?(?:part|cour) ([1-9][0-9]*)\)?$")]
    private static partial Regex SeasonPartPattern();
}
