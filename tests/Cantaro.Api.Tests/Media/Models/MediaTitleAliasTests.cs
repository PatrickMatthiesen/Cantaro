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

        await update.MediaTitles.ExecuteDeleteAsync();
        Assert.Empty(await ReadAliasesAsync(update, title.Id));
    }

    [PostgresFact]
    public async Task PostgresMigrationBackfillsAliasesAndTriggerHandlesBulkTitleEdits()
    {
        await using var schema = await PostgresTestSchema.CreateAsync(createTables: false);
        var db = schema.Db;
        await db.GetService<IMigrator>().MigrateAsync("20261123070044_AddAioStreamsProgressReset");
        var title = CreateTitle();
        db.MediaTitles.Add(title);
        await db.SaveChangesAsync();

        await db.GetService<IMigrator>().MigrateAsync("20261128164550_AddMediaTitleAliases");
        await AssertOriginalAliasesAsync(db, title);

        await db.MediaTitles.Where(item => item.Id == title.Id).ExecuteUpdateAsync(setters => setters
            .SetProperty(item => item.OriginalTitle, "Alias (Part 5)")
            .SetProperty(item => item.Synonyms, new List<string> { "Title Part 2147483648", "Name Cour 7\n" }));
        Assert.Equal(
            [("alias (part 5)", "alias"), ("name cour 7\n", "name"), ("title part 2147483648", null), ("étoile season 2", null)],
            await ReadAliasesAsync(db, title.Id));

        var inserted = CreateTitle();
        db.MediaTitles.Add(inserted);
        await db.SaveChangesAsync();
        await AssertOriginalAliasesAsync(db, inserted);

        await db.MediaTitles.ExecuteDeleteAsync();
        Assert.Empty(await db.MediaTitleAliases.ToListAsync());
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
}
