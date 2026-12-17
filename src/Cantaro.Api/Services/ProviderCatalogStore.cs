using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>Persists provider facts independently of the caller's playlist transaction.</summary>
public sealed class ProviderCatalogStore(IServiceScopeFactory scopes, TimeProvider clock)
{
    // Public availability changes are detected on the next provider verification.
    // These leases bound exposure when a later verification cannot reach the provider.
    private static readonly IReadOnlyDictionary<string, TimeSpan> Freshness = new Dictionary<string, TimeSpan>(StringComparer.Ordinal)
    {
        ["spotify"] = TimeSpan.FromDays(30),
        ["youtube"] = TimeSpan.FromDays(7),
        ["musicbrainz"] = TimeSpan.FromDays(90)
    };

    internal async Task<ProviderCatalogItem> RecordVerifiedAsync(
        string sourceType, string externalId, string verificationMethod,
        ProviderCatalogFacts facts, CancellationToken ct)
        => (await RecordVerifiedBatchAsync(sourceType, verificationMethod, [(externalId, facts)], [], ct)).Single();

    internal async Task<IReadOnlyList<ProviderCatalogItem>> RecordVerifiedBatchAsync(
        string sourceType, string verificationMethod,
        IReadOnlyCollection<(string ExternalId, ProviderCatalogFacts Facts)> verified,
        IReadOnlyCollection<string> withdrawn, CancellationToken ct)
    {
        if (!CatalogVerificationMethods.Matches(sourceType, verificationMethod))
            throw new ArgumentException("The verification method does not match the provider.", nameof(verificationMethod));
        if (verified.Any(item => string.IsNullOrWhiteSpace(item.ExternalId) || string.IsNullOrWhiteSpace(item.Facts.Title)))
            throw new ArgumentException("A provider item needs an ID and title.", nameof(verified));

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sqlite = db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
        var now = clock.GetUtcNow();
        var expires = now + Freshness[sourceType];
        object verifiedAt = sqlite ? now.UtcTicks : now;
        object revalidateAfter = sqlite ? expires.UtcTicks : expires;
        var results = new List<ProviderCatalogItem>(verified.Count);
        foreach (var batch in verified.OrderBy(item => item.ExternalId, StringComparer.Ordinal).Chunk(50))
        {
            var args = new List<object?> { sourceType, verificationMethod, verifiedAt, revalidateAfter };
            var values = new List<string>(batch.Length);
            foreach (var (externalId, facts) in batch)
            {
                var sanitized = Sanitize(facts);
                var normalized = ProviderCatalogNormalizedFacts.FromFacts(sanitized);
                var offset = args.Count;
                args.AddRange([Guid.NewGuid(), externalId, JsonSerializer.Serialize(sanitized), normalized.Title,
                    normalized.Artist, normalized.Isrc, normalized.MusicBrainzRecordingId]);
                // FromSqlRaw binds each placeholder as a parameter. Only the placeholder indexes are generated.
                values.Add($"({{{offset}}}, {{0}}, {{{offset + 1}}}, {{{offset + 2}}}, {{{offset + 3}}}, {{{offset + 4}}}, {{{offset + 5}}}, {{{offset + 6}}}, {{1}}, {{2}}, {{3}}, {(int)CatalogVisibility.Public}, 1, {(int)RecordingAssociationState.Unknown}, 0, {(int)TrackSourcePresentationKind.Unknown})");
            }
            var sql = """
                INSERT INTO "ProviderCatalogItems"
                    ("Id", "SourceType", "ExternalId", "FactsJson", "NormalizedTitle", "NormalizedArtist", "NormalizedIsrc", "NormalizedMusicBrainzRecordingId", "VerificationMethod", "VerifiedAt", "RevalidateAfter", "VisibilityState", "Revision", "AssociationState", "AssociationRevision", "PresentationKind")
                VALUES
                """ + " " + string.Join(", ", values) + "\n" + """
                ON CONFLICT ("SourceType", "ExternalId") DO UPDATE SET
                    "Revision" = CASE
                        WHEN "ProviderCatalogItems"."FactsJson" <> EXCLUDED."FactsJson"
                          OR "ProviderCatalogItems"."VisibilityState" <> EXCLUDED."VisibilityState"
                        THEN "ProviderCatalogItems"."Revision" + 1
                        ELSE "ProviderCatalogItems"."Revision"
                    END,
                    "FactsJson" = EXCLUDED."FactsJson",
                    "NormalizedTitle" = EXCLUDED."NormalizedTitle",
                    "NormalizedArtist" = EXCLUDED."NormalizedArtist",
                    "NormalizedIsrc" = EXCLUDED."NormalizedIsrc",
                    "NormalizedMusicBrainzRecordingId" = EXCLUDED."NormalizedMusicBrainzRecordingId",
                    "VerificationMethod" = EXCLUDED."VerificationMethod",
                    "VerifiedAt" = EXCLUDED."VerifiedAt",
                    "RevalidateAfter" = EXCLUDED."RevalidateAfter",
                    "VisibilityState" = EXCLUDED."VisibilityState"
                RETURNING *
                """;
            results.AddRange(await db.ProviderCatalogItems.FromSqlRaw(sql, args.ToArray()!)
                .AsNoTracking().ToListAsync(ct));
        }
        await WithdrawAsync(db, sourceType, withdrawn, now, ct);
        return results;
    }

    internal async Task<ProviderCatalogItem?> FindAsync(string sourceType, string externalId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.ProviderCatalogItems.AsNoTracking()
            .SingleOrDefaultAsync(item => item.SourceType == sourceType && item.ExternalId == externalId, ct);
    }

    internal async Task<IReadOnlyList<ProviderCatalogItem>> FindManyAsync(
        string sourceType, IReadOnlyCollection<string> externalIds, CancellationToken ct)
    {
        if (externalIds.Count == 0) return [];
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.ProviderCatalogItems.AsNoTracking()
            .Where(item => item.SourceType == sourceType && externalIds.Contains(item.ExternalId))
            .ToListAsync(ct);
    }

    internal async Task MarkWithdrawnAsync(string sourceType, string externalId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await WithdrawAsync(db, sourceType, [externalId], clock.GetUtcNow(), ct);
    }

    private static async Task WithdrawAsync(ApplicationDbContext db, string sourceType,
        IReadOnlyCollection<string> externalIds, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var ids in externalIds.Chunk(256))
            await db.ProviderCatalogItems.Where(item => item.SourceType == sourceType && ids.Contains(item.ExternalId))
                .ExecuteUpdateAsync(set => set
                    .SetProperty(item => item.Revision,
                        item => item.VisibilityState == CatalogVisibility.Withdrawn ? item.Revision : item.Revision + 1)
                    .SetProperty(item => item.VisibilityState, CatalogVisibility.Withdrawn)
                    .SetProperty(item => item.RevalidateAfter, now), ct);
    }

    private static ProviderCatalogFacts Sanitize(ProviderCatalogFacts facts) => new()
    {
        Title = facts.Title.Trim(), Artist = Clean(facts.Artist),
        Albums = facts.Albums.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).Distinct(StringComparer.Ordinal).ToArray(),
        ThumbnailUrl = CleanUrl(facts.ThumbnailUrl), ProviderUrl = CleanUrl(facts.ProviderUrl),
        DurationSeconds = facts.DurationSeconds is >= 0 ? facts.DurationSeconds : null,
        Isrc = Clean(facts.Isrc), MusicBrainzRecordingId = Clean(facts.MusicBrainzRecordingId),
        ArtistCredits = facts.ArtistCredits.Where(credit => !string.IsNullOrWhiteSpace(credit.Name))
            .Select(credit => credit with { RawMetadata = null }).ToArray(),
        VersionFlags = facts.VersionFlags,
        OriginalTitle = Clean(facts.OriginalTitle), ChannelTitle = Clean(facts.ChannelTitle),
        ChannelId = Clean(facts.ChannelId), Description = Clean(facts.Description),
        CategoryId = Clean(facts.CategoryId),
        TopicCategories = facts.TopicCategories.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim()).Distinct(StringComparer.Ordinal).ToArray()
    };

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? CleanUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
}
