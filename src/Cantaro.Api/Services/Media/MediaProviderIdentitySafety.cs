namespace Cantaro.Api.Services;

internal static class MediaProviderIdentitySafety
{
    internal const string HoldReason = "This SIMKL item combines multiple titles. Cantaro needs episode ownership before it can link or sync this item.";

    internal static bool IsSyncHeld(string provider, string externalId) =>
        string.Equals(provider.Trim(), "simkl", StringComparison.OrdinalIgnoreCase)
        && SimklJson.TryParseId(externalId.Trim(), out var identity)
        && identity is { Type: "anime", Id: 1883416 or 1771537 };
}
