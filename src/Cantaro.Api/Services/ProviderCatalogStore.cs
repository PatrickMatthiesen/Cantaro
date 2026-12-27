using System.Text.Json;
using System.Text.Json.Nodes;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services.Spotify;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>Persists provider facts independently of the caller's playlist transaction.</summary>
public sealed class ProviderCatalogStore(IServiceScopeFactory scopes, TimeProvider clock)
{
    internal async Task<ProviderCatalogItem> RecordVerifiedAsync(
        string sourceType, string externalId, string verificationMethod,
        ProviderCatalogFacts facts, CancellationToken ct)
        => (await RecordVerifiedBatchAsync(sourceType, verificationMethod, [(externalId, facts)], [], ct)).Single();

    internal Task<IReadOnlyList<ProviderCatalogItem>> RecordSpotifySearchBatchAsync(
        IReadOnlyCollection<(string ExternalId, ProviderCatalogFacts Facts)> verified, CancellationToken ct)
        => RecordVerifiedBatchAsync(SpotifyService.ServiceName, CatalogVerificationMethods.SpotifyApplication,
            verified, [], ct, preserveWithdrawal: true);

    // Artist lookups run after track searches, including cache hits. Patch only
    // the image on the current credit without renewing or republishing a track.
    internal async Task RecordSpotifyArtistArtworkAsync(IReadOnlyList<SpotifyTrackSnapshot> tracks, CancellationToken ct)
    {
        var enriched = tracks.Where(t => t.ProviderCatalogItemId.HasValue
            && t.ArtistIdentities.Any(c => c.ArtworkUrl != null)).ToArray();
        if (enriched.Length == 0) return;
        var items = await FindManyAsync("spotify", enriched.Select(t => t.Id).ToArray(), ct);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        foreach (var item in items)
        {
            var track = enriched.FirstOrDefault(t => t.ProviderCatalogItemId == item.Id && t.ProviderCatalogRevision == item.Revision);
            if (track == null || ProviderCatalogPolicy.ReadFacts(item, clock.GetUtcNow()) is not { } facts) continue;
            var json = WithSpotifyArtwork(item.FactsJson, facts.ArtistCredits, track.ArtistIdentities, fillMissingOnly: false);
            if (json == item.FactsJson) continue;
            await db.ProviderCatalogItems.Where(c => c.Id == item.Id && c.Revision == item.Revision
                    && c.VisibilityState == CatalogVisibility.Public && c.FactsJson == item.FactsJson)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.FactsJson, json), ct);
        }
    }

    private static string WithSpotifyArtwork(string json, IReadOnlyList<ArtistCreditMetadata> credits,
        IReadOnlyList<ArtistCreditMetadata> images, bool fillMissingOnly)
    {
        JsonNode? updated = null;
        for (var i = 0; i < credits.Count; i++)
        {
            var credit = credits[i];
            if (credit.Provider != "spotify" || string.IsNullOrWhiteSpace(credit.ExternalId)
                || (fillMissingOnly && !string.IsNullOrWhiteSpace(credit.ArtworkUrl))) continue;
            var artist = images.FirstOrDefault(c => c.Provider == "spotify" && c.ExternalId == credit.ExternalId);
            if (CleanUrl(artist?.ArtworkUrl) is not { } url || url == credit.ArtworkUrl) continue;
            updated ??= JsonNode.Parse(json)!;
            updated[nameof(ProviderCatalogFacts.ArtistCredits)]![i]![nameof(credit.ArtworkUrl)] = url;
        }
        return updated?.ToJsonString() ?? json;
    }

    internal Task<IReadOnlyList<ProviderCatalogItem>> RecordVerifiedBatchAsync(
        string sourceType, string verificationMethod,
        IReadOnlyCollection<(string ExternalId, ProviderCatalogFacts Facts)> verified,
        IReadOnlyCollection<string> withdrawn, CancellationToken ct)
        => RecordVerifiedBatchAsync(sourceType, verificationMethod, verified, withdrawn, ct, preserveWithdrawal: false);

    private async Task<IReadOnlyList<ProviderCatalogItem>> RecordVerifiedBatchAsync(
        string sourceType, string verificationMethod,
        IReadOnlyCollection<(string ExternalId, ProviderCatalogFacts Facts)> verified,
        IReadOnlyCollection<string> withdrawn, CancellationToken ct, bool preserveWithdrawal)
    {
        if (!CatalogVerificationMethods.Matches(sourceType, verificationMethod))
            throw new ArgumentException("The verification method does not match the provider.", nameof(verificationMethod));
        if (verified.Any(item => string.IsNullOrWhiteSpace(item.ExternalId) || string.IsNullOrWhiteSpace(item.Facts.Title)))
            throw new ArgumentException("A provider item needs an ID and title.", nameof(verified));

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var sqlite = db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
        var now = clock.GetUtcNow();
        var results = new List<ProviderCatalogItem>(verified.Count);
        foreach (var batch in verified.OrderBy(item => item.ExternalId, StringComparer.Ordinal).Chunk(50))
        {
            var pending = batch.Select(item =>
            {
                var sanitized = Sanitize(item.Facts);
                return new CatalogWrite(item.ExternalId, JsonSerializer.Serialize(sanitized),
                    ProviderCatalogNormalizedFacts.FromFacts(sanitized),
                    now.AddDays(ProviderCatalogFreshness.MaximumDays(sourceType, now, item.Facts.ProviderDate)));
            }).ToArray();
            while (pending.Length > 0)
            {
                var updated = await UpsertAsync(db, sourceType, verificationMethod, pending, now, sqlite,
                    preserveWithdrawal, ct);
                results.AddRange(updated);
                if (updated.Count == pending.Length) break;

                // A differing payload needs a semantic comparison against the row used by the upsert.
                // Re-read and compare again if another writer changed that payload in the meantime.
                var remaining = pending.Select(item => item.ExternalId)
                    .Except(updated.Select(item => item.ExternalId), StringComparer.Ordinal).ToArray();
                var existing = await db.ProviderCatalogItems.AsNoTracking()
                    .Where(item => item.SourceType == sourceType && remaining.Contains(item.ExternalId))
                    .Select(item => new { item.ExternalId, item.FactsJson, item.VisibilityState })
                    .ToDictionaryAsync(item => item.ExternalId, StringComparer.Ordinal, ct);
                var remainingIds = remaining.ToHashSet(StringComparer.Ordinal);
                pending = pending.Where(item => remainingIds.Contains(item.ExternalId))
                    .Where(item => !preserveWithdrawal || existing.GetValueOrDefault(item.ExternalId)?.VisibilityState
                        != CatalogVisibility.Withdrawn)
                    .Select(item => item with { PreviousFactsJson = existing.GetValueOrDefault(item.ExternalId)?.FactsJson })
                    .ToArray();
            }
        }
        await WithdrawAsync(db, sourceType, withdrawn, now, ct);
        return results.OrderBy(item => item.ExternalId, StringComparer.Ordinal).ToArray();
    }

    private sealed record CatalogWrite(string ExternalId, string FactsJson, ProviderCatalogNormalizedFacts Normalized,
        DateTimeOffset MaximumDeadline, string? PreviousFactsJson = null);

    private static Task<List<ProviderCatalogItem>> UpsertAsync(ApplicationDbContext db, string sourceType,
        string verificationMethod, CatalogWrite[] batch, DateTimeOffset now, bool sqlite, bool preserveWithdrawal,
        CancellationToken ct)
    {
        var args = new List<object?> { sourceType, verificationMethod, TimestampParameter(now, sqlite) };
        var values = new List<string>(batch.Length);
        var comparisons = new List<string>(batch.Length);
        foreach (var item in batch)
        {
            var offset = args.Count;
            args.AddRange([Guid.NewGuid(), item.ExternalId, item.FactsJson, item.Normalized.Title,
                item.Normalized.Artist, item.Normalized.Isrc, item.Normalized.MusicBrainzRecordingId,
                TimestampParameter(item.MaximumDeadline, sqlite)]);
            // FromSqlRaw binds each placeholder as a parameter. Only the placeholder indexes are generated.
            values.Add($"({{{offset}}}, {{0}}, {{{offset + 1}}}, {{{offset + 2}}}, {{{offset + 3}}}, {{{offset + 4}}}, {{{offset + 5}}}, {{{offset + 6}}}, {{1}}, {{2}}, {{{offset + 7}}}, {(int)CatalogVisibility.Public}, 1, {(int)RecordingAssociationState.Unknown}, 0, {(int)TrackSourcePresentationKind.Unknown})");
            if (item.PreviousFactsJson is not { } previous) continue;

            var comparisonOffset = args.Count;
            args.Add(previous);
            var unchanged = ProviderCatalogFacts.HaveSameSpotifyRecordingEvidence(previous, item.FactsJson);
            args.Add(unchanged);
            args.Add(unchanged ? WithSpotifyArtwork(item.FactsJson,
                JsonSerializer.Deserialize<ProviderCatalogFacts>(item.FactsJson)!.ArtistCredits,
                JsonSerializer.Deserialize<ProviderCatalogFacts>(previous)!.ArtistCredits, fillMissingOnly: true) : item.FactsJson);
            comparisons.Add($"({{{offset + 1}}}, {{{offset + 2}}}, {{{comparisonOffset}}}, {{{comparisonOffset + 1}}}, {{{comparisonOffset + 2}}})");
        }

        const string provenanceChanged = """
            (existing."VisibilityState" <> EXCLUDED."VisibilityState"
                OR existing."VerificationMethod" IS NULL
                OR existing."VerificationMethod" <> EXCLUDED."VerificationMethod")
            """;
        const string matchingComparison = """
            FROM compared
            WHERE compared.external_id = EXCLUDED."ExternalId"
                AND compared.current_facts = EXCLUDED."FactsJson"
                AND compared.previous_facts = existing."FactsJson"
            """;
        var comparisonCte = comparisons.Count == 0 ? "" : """
            WITH compared(external_id, current_facts, previous_facts, unchanged, merged_facts) AS (VALUES
            """ + " " + string.Join(", ", comparisons) + ")\n";
        var compared = comparisons.Count == 0 ? "FALSE" : $"EXISTS (SELECT 1 {matchingComparison})";
        var sameEvidence = comparisons.Count == 0 ? "FALSE" : $"EXISTS (SELECT 1 {matchingComparison} AND compared.unchanged)";
        // A simplified track response omits artist images. Only carry them
        // forward if the row still has the exact public provenance we compared.
        var storedFacts = comparisons.Count == 0 ? "EXCLUDED.\"FactsJson\"" : $$"""
            COALESCE((SELECT compared.merged_facts {{matchingComparison}} AND NOT {{provenanceChanged}}), EXCLUDED."FactsJson")
            """;
        var revalidationSql = RevalidationSql(args, now, sqlite, storedFacts);
        // Other providers keep their existing facts revision and association revalidation flow.
        var comparisonGuard = sourceType == SpotifyService.ServiceName
            ? $"""({provenanceChanged} OR existing."FactsJson" = EXCLUDED."FactsJson" OR {compared})"""
            : "TRUE";
        // Search results cannot restore a withdrawal, even if it raced with this refresh.
        var searchGuard = preserveWithdrawal ? $"""AND existing."VisibilityState" <> {(int)CatalogVisibility.Withdrawn}""" : "";
        var sql = comparisonCte + """
                INSERT INTO "ProviderCatalogItems" AS existing
                    ("Id", "SourceType", "ExternalId", "FactsJson", "NormalizedTitle", "NormalizedArtist", "NormalizedIsrc", "NormalizedMusicBrainzRecordingId", "VerificationMethod", "VerifiedAt", "RevalidateAfter", "VisibilityState", "Revision", "AssociationState", "AssociationRevision", "PresentationKind")
                VALUES
                """ + " " + string.Join(", ", values) + "\n" + $$"""
                ON CONFLICT ("SourceType", "ExternalId") DO UPDATE SET
                    "Revision" = CASE
                        WHEN {{provenanceChanged}}
                            OR (existing."FactsJson" <> EXCLUDED."FactsJson" AND NOT {{sameEvidence}})
                        THEN existing."Revision" + 1
                        ELSE existing."Revision"
                    END,
                    "FactsJson" = {{storedFacts}},
                    "NormalizedTitle" = EXCLUDED."NormalizedTitle",
                    "NormalizedArtist" = EXCLUDED."NormalizedArtist",
                    "NormalizedIsrc" = EXCLUDED."NormalizedIsrc",
                    "NormalizedMusicBrainzRecordingId" = EXCLUDED."NormalizedMusicBrainzRecordingId",
                    "VerificationMethod" = EXCLUDED."VerificationMethod",
                    "VerifiedAt" = EXCLUDED."VerifiedAt",
                    "RevalidateAfter" =
                """ + " " + revalidationSql + "," + "\n" + $$"""
                    "VisibilityState" = EXCLUDED."VisibilityState"
                WHERE {{comparisonGuard}} {{searchGuard}}
                RETURNING *
                """;
        return db.ProviderCatalogItems.FromSqlRaw(sql, args.ToArray()!).AsNoTracking().ToListAsync(ct);
    }

    private static object TimestampParameter(DateTimeOffset value, bool sqlite) => sqlite ? value.UtcTicks : value;

    private static string RevalidationSql(List<object?> parameters, DateTimeOffset now, bool sqlite, string storedFacts)
    {
        // Compute the next interval from the row being updated, atomically with the facts comparison.
        // SQLite stores these timestamps as UTC ticks. PostgreSQL stores them as timestamptz.
        const string previousDuration = """(existing."RevalidateAfter" - existing."VerifiedAt")""";
        var duration = sqlite ? previousDuration : $"EXTRACT(EPOCH FROM {previousDuration})";
        var minimum = sqlite ? "min" : "LEAST";
        var intervals = ProviderCatalogFreshness.IntervalDays;
        var firstDeadline = $"{{{parameters.Count}}}";
        var tiers = new List<string>(intervals.Length - 1);
        // An early verification keeps its tier. A due verification skips the previous tier.
        foreach (var days in intervals[..^1])
        {
            var deadline = $"{{{parameters.Count}}}";
            parameters.Add(TimestampParameter(now.AddDays(days), sqlite));
            var threshold = $"{{{parameters.Count}}}";
            var interval = TimeSpan.FromDays(days);
            parameters.Add(sqlite ? interval.Ticks : (long)interval.TotalSeconds);
            tiers.Add($$"""
                WHEN {{duration}} < {{threshold}}
                    OR ({{duration}} = {{threshold}} AND existing."RevalidateAfter" > EXCLUDED."VerifiedAt")
                THEN {{deadline}}
                """);
        }

        return $$"""
            CASE
                WHEN existing."FactsJson" <> {{storedFacts}}
                    OR existing."VisibilityState" <> EXCLUDED."VisibilityState" THEN {{firstDeadline}}
                WHEN existing."VerificationMethod" IS NULL
                    OR existing."VerificationMethod" <> EXCLUDED."VerificationMethod"
                    OR existing."VerifiedAt" IS NULL
                    OR existing."RevalidateAfter" IS NULL OR existing."RevalidateAfter" <= existing."VerifiedAt"
                    THEN EXCLUDED."RevalidateAfter"
                ELSE {{minimum}}(EXCLUDED."RevalidateAfter", CASE
                    {{string.Join("\n", tiers)}}
                    ELSE EXCLUDED."RevalidateAfter"
                END)
            END
            """;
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
