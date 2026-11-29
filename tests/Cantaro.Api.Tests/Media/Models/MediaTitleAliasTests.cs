using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Cantaro.Api.Tests.Media.Models;

public sealed class MediaTitleAliasTests
{
    [Fact]
    public async Task SqliteSaveChangesKeepsAliasesInSyncWithTitleEdits()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        var title = CreateTitle();
        await using (var seed = new ApplicationDbContext(options))
        {
            await seed.Database.EnsureCreatedAsync();
            seed.MediaTitles.Add(title);
            seed.SaveChanges();
            await AssertOriginalAliasesAsync(seed, title);
            await AssertWordsAsync(seed, title.Id, "star", "season", "2", "(cour", "3)", "étoile");
        }

        await using var update = new ApplicationDbContext(options);
        var trackedTitle = await update.MediaTitles.SingleAsync();
        trackedTitle.CanonicalTitle = "Étoile — Alternate";
        trackedTitle.Synonyms.RemoveAll(synonym => synonym.Equals("Star Season 2 (Cour 3)", StringComparison.OrdinalIgnoreCase));
        trackedTitle.Synonyms.Add("Star Season 2 (Part 4)");
        await update.SaveChangesAsync();
        Assert.Equal(
            [("star season 2 (part 4)", "star season 2"), ("étoile alternate", null), ("étoile season 2", null)],
            await ReadAliasesAsync(update, title.Id));
        await AssertWordsAsync(update, title.Id, "star", "season", "2", "(part", "4)", "étoile", "alternate");

        await update.MediaTitles.ExecuteDeleteAsync();
        Assert.Empty(await ReadAliasesAsync(update, title.Id));
        Assert.Empty(await update.MediaTitleAliasWords.ToListAsync());
    }

    [Fact]
    public async Task SqliteTitleEditRebuildsProjectionsAfterConcurrencyRetry()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var retrying = new ApplicationDbContext(options);
        await retrying.Database.EnsureCreatedAsync();
        var title = CreateTitle();
        title.CanonicalTitle = "Original";
        retrying.MediaTitles.Add(title);
        await retrying.SaveChangesAsync();

        await using var winner = new ApplicationDbContext(options);
        var currentTitle = await winner.MediaTitles.SingleAsync();
        currentTitle.CanonicalTitle = "Current";
        winner.SaveChanges();

        title.CanonicalTitle = "Stale";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => retrying.SaveChangesAsync());
        await AssertWordsAsync(winner, title.Id, "current", "star", "season", "2", "(cour", "3)", "étoile");

        await retrying.Entry(title).ReloadAsync();
        title.CanonicalTitle = "Original";
        await retrying.SaveChangesAsync();
        await AssertWordsAsync(retrying, title.Id, "original", "star", "season", "2", "(cour", "3)", "étoile");
        Assert.Equal(
            [("original", null), ("star season 2 (cour 3)", "star season 2"), ("étoile season 2", null)],
            await ReadAliasesAsync(retrying, title.Id));
    }

    [PostgresFact]
    public async Task PostgresMigrationAndSaveChangesPreserveOversizedAliases()
    {
        await using var schema = await PostgresTestSchema.CreateAsync(createTables: false, reusable: false);
        var db = schema.Db;
        await db.GetService<IMigrator>().MigrateAsync("20261123070044_AddAioStreamsProgressReset");
        var title = CreateTitle();
        var longSynonym = string.Concat(Enumerable.Range(1, 100).Select(number =>
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(BitConverter.GetBytes(number)))));
        title.Synonyms.Add($"\t{longSynonym} Part 3\t");
        const string mixedWhitespace = "Alias:\tWith\u00A0Wide\u3000Spaces Part 3\n'";
        title.Synonyms.Add(mixedWhitespace);
        await PostgresTestSchema.InsertLegacyMediaTitlesAsync(db, title);

        await db.GetService<IMigrator>().MigrateAsync("20261129120000_AddMediaTitleAliases");
        var expectedFamily = MediaTitleAlias.Normalize(longSynonym);
        var normalized = $"{expectedFamily} part 3";
        var key = MediaTitleAlias.LookupKey(normalized);
        var oversized = await db.MediaTitleAliases.SingleAsync(alias => alias.NormalizedKey == key
            && alias.NormalizedTitle == normalized);
        Assert.Equal(expectedFamily, oversized.SeasonFamily);
        Assert.Equal(MediaTitleAlias.LookupKey(expectedFamily), oversized.SeasonFamilyKey);
        var backfilled = await db.MediaTitleAliases.SingleAsync(alias => alias.NormalizedTitle == "alias with wide spaces part 3");
        Assert.Equal(MediaTitleAlias.Normalize(mixedWhitespace), backfilled.NormalizedTitle);
        Assert.Equal("alias with wide spaces", backfilled.SeasonFamily);
        Assert.Equal(MediaTitleAlias.LookupKey(backfilled.SeasonFamily!), backfilled.SeasonFamilyKey);

        await db.GetService<IMigrator>().MigrateAsync();
        await AssertWordsAsync(db, title.Id,
            "étoile", "season", "2", "star", "(cour", "3)", expectedFamily, "part", "3", "alias", "with", "wide", "spaces");

        var tracked = await db.MediaTitles.SingleAsync(item => item.Id == title.Id);
        tracked.OriginalTitle = "Alias (Part 5)";
        tracked.Synonyms = ["Title Part 2147483648", "Name Cour 7\n", $"\t{longSynonym} Part 4\t"];
        await db.SaveChangesAsync();
        var aliases = await ReadAliasesAsync(db, title.Id);
        Assert.Contains(($"{expectedFamily} part 4", expectedFamily), aliases);
        Assert.Contains(("alias (part 5)", "alias"), aliases);
        Assert.Contains(("name cour 7", "name"), aliases);
        Assert.Contains(("title part 2147483648", null), aliases);
        Assert.DoesNotContain((normalized, expectedFamily), aliases);
        await AssertWordsAsync(db, title.Id,
            "étoile", "season", "2", "alias", "(part", "5)", "title", "part", "2147483648", "name", "cour", "7", expectedFamily, "4");

        var inserted = CreateTitle();
        db.MediaTitles.Add(inserted);
        await db.SaveChangesAsync();
        await AssertOriginalAliasesAsync(db, inserted);
        await AssertWordsAsync(db, inserted.Id, "star", "season", "2", "(cour", "3)", "étoile");

        var seasonKey = MediaTitleAlias.LookupKey("season");
        var matchingTitles = await db.MediaTitleAliasWords.Where(word => word.WordKey == seasonKey)
            .OrderBy(word => word.MediaTitleId)
            .Select(word => word.MediaTitleId)
            .Take(3)
            .ToListAsync();
        Assert.Equal(new[] { title.Id, inserted.Id }.Order(), matchingTitles);

        await db.MediaTitles.ExecuteDeleteAsync();
        Assert.Empty(await db.MediaTitleAliases.ToListAsync());
        Assert.Empty(await db.MediaTitleAliasWords.ToListAsync());
    }

    private static MediaTitle CreateTitle() => new()
    {
        Id = Guid.NewGuid(),
        CanonicalTitle = "ÉTOILE: Season-2",
        OriginalTitle = "Étoile Season 2",
        Synonyms = ["Star Season 2 (Cour 3)", "Star Season 2 (cour 3)", "  .—  ", "\t\u2002"],
        MediaKind = "anime",
        PrimaryProgressDimension = "episode",
        ReleaseStatusDimension = "episode"
    };

    private static async Task AssertOriginalAliasesAsync(ApplicationDbContext db, MediaTitle title) =>
        Assert.Equal(
            [("star season 2 (cour 3)", "star season 2"), ("étoile season 2", null)],
            await ReadAliasesAsync(db, title.Id));

    private static async Task<(string Title, string? SeasonFamily)[]> ReadAliasesAsync(ApplicationDbContext db, Guid titleId)
    {
        var aliases = await db.MediaTitleAliases.Where(alias => alias.MediaTitleId == titleId)
            .OrderBy(alias => alias.NormalizedTitle)
            .Select(alias => new { alias.NormalizedTitle, alias.SeasonFamily })
            .ToListAsync();
        return aliases.Select(alias => (alias.NormalizedTitle, alias.SeasonFamily)).ToArray();
    }

    private static async Task AssertWordsAsync(ApplicationDbContext db, Guid titleId, params string[] words)
    {
        var keys = await db.MediaTitleAliasWords.Where(word => word.MediaTitleId == titleId)
            .Select(word => word.WordKey)
            .ToListAsync();
        Assert.Equal(words.Select(MediaTitleAlias.LookupKey).Order(StringComparer.Ordinal), keys.Order(StringComparer.Ordinal));
    }
}
