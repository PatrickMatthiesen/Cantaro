using System.Text.RegularExpressions;
using Cantaro.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal static class MediaProviderIdentitySafety
{
    internal const string HoldReason = "This SIMKL item combines multiple titles. Cantaro needs episode ownership before it can link or sync this item.";
    internal const string IdentityConflictReason = "This SIMKL item is linked to multiple Cantaro titles. Cantaro cannot determine which title to sync.";

    internal static bool IsSyncHeld(string provider, string externalId) =>
        string.Equals(provider.Trim(), "simkl", StringComparison.OrdinalIgnoreCase)
        && SimklJson.TryParseId(externalId, out var identity)
        && identity is { Type: "anime", Id: 1883416 or 1771537 };

    internal static async Task<string[]> FindSimklAliasIdsAsync(
        ApplicationDbContext db,
        IReadOnlyCollection<MediaCatalogIdentity> identities,
        CancellationToken cancellationToken)
    {
        var normalizedIds = identities.Where(identity => identity.ProviderId == "simkl"
                && SimklJson.TryParseId(identity.ProviderMediaId, out _))
            .Select(identity => identity.ProviderMediaId).ToHashSet(StringComparer.Ordinal);
        if (normalizedIds.Count == 0) return [];

        var links = db.MediaProviderLinks.AsNoTracking().Where(link => link.Provider == "simkl");
        if (db.Database.IsNpgsql())
        {
            // Canonical IDs can use the existing provider and external ID index. Load only potential aliases.
            links = links.Where(link => !Regex.IsMatch(link.ExternalId, "^(anime|tv|movie):[1-9][0-9]*$"));
        }
        var storedIds = await links.Select(link => link.ExternalId).ToListAsync(cancellationToken);
        return storedIds.Where(rawId => !normalizedIds.Contains(rawId)
            && SimklJson.TryParseId(rawId, out var parsed) && normalizedIds.Contains(parsed.ProviderMediaId)).ToArray();
    }
}
