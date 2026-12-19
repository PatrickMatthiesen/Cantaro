using System.Globalization;

namespace Cantaro.Api.Services;

internal static class ProviderCatalogFreshness
{
    public static ReadOnlySpan<int> IntervalDays => [1, 7, 30, 90, 180, 365];

    public static int MaximumDays(string sourceType, DateTimeOffset now, DateTimeOffset? providerDate)
    {
        var days = (now - providerDate)?.TotalDays switch
        {
            null => 7,
            < 7 => 1,
            < 30 => 7,
            < 90 => 30,
            < 365 => 90,
            < 730 => 180,
            _ => 365
        };
        return sourceType is "spotify" or "youtube" ? Math.Min(days, 30) : days;
    }

    public static DateTimeOffset? ParseReleaseDate(string? value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
            : null;
}
