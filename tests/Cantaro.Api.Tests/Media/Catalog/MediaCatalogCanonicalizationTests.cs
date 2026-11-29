using Cantaro.Api.Data;
using System.Data.Common;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests.Media.Catalog;

public sealed class MediaCatalogCanonicalizationTests
{
    [Fact]
    public async Task ResolveAsync_LeavesNewCatalogRowsForCallerToSave()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var details = new MediaProviderTitleDetails
        {
            ProviderId = "anilist", ProviderMediaId = "211778", Title = "New title", MediaKind = MediaKinds.Anime,
            PrimaryProgressDimension = MediaProgressDimensions.Episode, ReleaseStatusDimension = MediaProgressDimensions.Episode
        };
        var resolved = await Canonicalizer(options).ResolveAsync(db, [new(details)], DateTimeOffset.UtcNow, default);

        Assert.Equal(1, resolved.CreatedTitles);
        Assert.Empty(await db.MediaTitles.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MediaProviderLinks.AsNoTracking().ToListAsync());
        await db.SaveChangesAsync();
        Assert.Equal(Assert.Single(resolved.Links.Values).MediaTitleId, (await db.MediaTitles.SingleAsync()).Id);
    }

    [Fact]
    public async Task ResolveAsync_FullDetailsReuseDiscoveryAndRefreshExistingReferencesWithoutChangingTheirProvenance()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var catalog = Canonicalizer(options);
        var summary = new MediaCatalogSearchCandidate("anilist", new CachedMediaProviderSearchResult(
            "211778", "Summary title", MediaKinds.Anime, null, 2026)
        {
            CrossReferences = [new("myanimelist", "anime:10", "https://example.test/old")]
        });
        var discovered = await catalog.CanonicalizeAsync([summary], default);
        var originalReference = await db.MediaProviderLinks.AsNoTracking().SingleAsync(link => link.Provider == "myanimelist");
        Assert.Equal(MediaMappingSources.Automatic, originalReference.LinkSource);
        Assert.Null(originalReference.Confidence);

        var later = DateTimeOffset.UtcNow.AddMinutes(1);
        var details = new MediaProviderTitleDetails
        {
            ProviderId = "anilist", ProviderMediaId = "211778", Title = "Detailed title", MediaKind = MediaKinds.Anime,
            Synopsis = "Full synopsis", PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode,
            CrossReferences = [new() { ProviderId = "myanimelist", ProviderMediaId = "anime:10", ExternalUrl = "https://example.test/current" }]
        };
        var resolved = await catalog.ResolveAsync(db, [new(details)], later, default);
        Assert.Equal(0, resolved.CreatedTitles);
        Assert.Equal(Assert.Single(discovered.Values), Assert.Single(resolved.Links.Values).MediaTitleId);
        Assert.Equal("Summary title", (await db.MediaTitles.AsNoTracking().SingleAsync()).CanonicalTitle);
        await db.SaveChangesAsync();

        var title = await db.MediaTitles.AsNoTracking().SingleAsync();
        Assert.Equal("Detailed title", title.CanonicalTitle);
        Assert.Equal("Full synopsis", title.Synopsis);
        var reference = await db.MediaProviderLinks.AsNoTracking().SingleAsync(link => link.Provider == "myanimelist");
        Assert.Equal("https://example.test/current", reference.ExternalUrl);
        Assert.Equal(later, reference.LastVerifiedAt);
        Assert.Equal(later, reference.UpdatedAt);
        Assert.Equal(MediaMappingSources.Automatic, reference.LinkSource);
        Assert.Null(reference.Confidence);
    }

    [Fact]
    public void Identity_NormalizesProviderButPreservesExternalIdCase()
    {
        var identity = MediaCatalogIdentity.Create(" AniList ", "  AbC-42  ");

        Assert.Equal("anilist", identity.ProviderId);
        Assert.Equal("AbC-42", identity.ProviderMediaId);
    }

    [Theory]
    [InlineData(" anime:00042 ", "anime:42")]
    [InlineData("tv:00042", "tv:42")]
    [InlineData("movie:00042", "movie:42")]
    [InlineData("anime:0", "anime:0")]
    [InlineData("ANIME:00042", "ANIME:00042")]
    public void Identity_NormalizesOnlyValidTypedSimklIds(string externalId, string expected)
    {
        Assert.Equal(expected, MediaCatalogIdentity.Create(" SIMKL ", externalId).ProviderMediaId);
    }

    [Fact]
    public async Task CanonicalizeAsync_WritesCanonicalSimklIdsAndReusesLegacyAliasWithoutRenamingIt()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var legacy = MakeTitle("Legacy title");
        db.AddRange(legacy, MakeLink(legacy, "simkl", "anime:00042"));
        await db.SaveChangesAsync();

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("simkl", "anime:42", "Legacy title"),
            Candidate("anilist", "500", "New title", "simkl", "anime:00043"),
            Candidate("simkl", "anime:043", "New title")
        ], default);

        Assert.Equal(legacy.Id, ids[Key("simkl", "42")]);
        Assert.Equal(ids[Key("anilist", "500")], ids[Key("simkl", "43")]);
        Assert.Equal(["anime:00042", "anime:43"], await db.MediaProviderLinks.AsNoTracking()
            .Where(link => link.Provider == "simkl").OrderBy(link => link.ExternalId).Select(link => link.ExternalId).ToArrayAsync());
    }

    [Fact]
    public async Task CanonicalizeAsync_OmitsAmbiguousSimklIdentityAndItsCrossReferences()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var canonical = MakeTitle("Canonical row");
        var legacy = MakeTitle("Alias row");
        db.AddRange(canonical, legacy, MakeLink(canonical, "simkl", "anime:42"), MakeLink(legacy, "simkl", "anime:00042"));
        await db.SaveChangesAsync();

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("simkl", "42", "Ambiguous result", "anilist", "500"),
            Candidate("anilist", "500", "Standalone AniList result", "simkl", "anime:0042")
        ], default);

        var resolved = Assert.Single(ids);
        Assert.Equal(Key("anilist", "500"), resolved.Key);
        Assert.NotEqual(canonical.Id, resolved.Value);
        Assert.NotEqual(legacy.Id, resolved.Value);
        Assert.Equal(3, await db.MediaTitles.CountAsync());
        Assert.Equal(2, await db.MediaProviderLinks.CountAsync(link => link.Provider == "simkl"));
    }

    [Fact]
    public async Task CanonicalizeAsync_IsolatesHeldSimklIdentityInBothReferenceDirections()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var safe = Candidate("anilist", "501", "Special 1", "simkl", "1883416");
        var held = Candidate("simkl", "1883416", "Both specials", "anilist", "501");
        var canonicalizer = Canonicalizer(options);

        var singleResult = await canonicalizer.CanonicalizeAsync([safe], default);
        Assert.Equal("anilist", (await db.MediaProviderLinks.SingleAsync()).Provider);

        var bothResults = await canonicalizer.CanonicalizeAsync([held, safe], default);
        Assert.Equal(singleResult[Key("anilist", "501")], bothResults[Key("anilist", "501")]);
        Assert.NotEqual(bothResults[Key("anilist", "501")], bothResults[Key("simkl", "1883416")]);
        Assert.Equal(2, await db.MediaTitles.CountAsync());
        Assert.Equal(2, await db.MediaProviderLinks.CountAsync());
    }

    [Fact]
    public async Task CanonicalizeAsync_LeavesTheProviderSlotOccupiedByALegacyHeldLink()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var original = MakeTitle("Special 1");
        db.AddRange(original, MakeLink(original, "anilist", "501"), MakeLink(original, "simkl", "anime:1883416"));
        await db.SaveChangesAsync();

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("simkl", "1883416", "Both specials", "anilist", "999"),
            Candidate("anilist", "999", "Other special"),
            Candidate("simkl", "42", "Other SIMKL record", "anilist", "501")
        ], default);

        Assert.Equal(original.Id, ids[Key("simkl", "1883416")]);
        Assert.NotEqual(original.Id, ids[Key("anilist", "999")]);
        Assert.NotEqual(original.Id, ids[Key("simkl", "42")]);
        Assert.Equal(2, await db.MediaProviderLinks.CountAsync(link => link.MediaTitleId == original.Id));
    }

    [Fact]
    public async Task CanonicalizeAsync_PreservesBothVerifiedSlimePartLinks()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        const string simklTitle = "That Time I Got Reincarnated as a Slime";
        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("simkl", "1060335", simklTitle, "anilist", "108511"),
            Candidate("simkl", "1301569", simklTitle, "anilist", "116742"),
            Candidate("anilist", "108511", "Season 2 Part 1", "myanimelist", "39551"),
            Candidate("anilist", "116742", "Season 2 Part 2", "myanimelist", "41487"),
            Candidate("myanimelist", "39551", "Season 2 Part 1"),
            Candidate("myanimelist", "41487", "Season 2 Part 2")
        ], default);

        var first = ids[Key("simkl", "1060335")];
        var second = ids[Key("simkl", "1301569")];
        Assert.NotEqual(first, second);
        Assert.Equal(first, ids[Key("anilist", "108511")]);
        Assert.Equal(first, ids[Key("myanimelist", "39551")]);
        Assert.Equal(second, ids[Key("anilist", "116742")]);
        Assert.Equal(second, ids[Key("myanimelist", "41487")]);
        Assert.Equal(6, await db.MediaProviderLinks.CountAsync());
    }

    [Fact]
    public async Task CanonicalizeAsync_MergesTransitiveCrossReferencesIndependentOfCandidateOrder()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var candidates = new[]
        {
            Candidate("simkl", "sim-1", "World's Strongest Witch", "anilist", "ani-1"),
            Candidate("myanimelist", "mal-1", "The World's Strongest Witch"),
            Candidate("anilist", "ani-1", "The World's Strongest Witch", "myanimelist", "mal-1")
        };

        var first = await Canonicalizer(options).CanonicalizeAsync(candidates, default);
        var second = await Canonicalizer(options).CanonicalizeAsync(candidates.Reverse().ToArray(), default);

        Assert.Single(first.Values.Distinct());
        Assert.Equal(first, second);
        Assert.Equal(1, await db.MediaTitles.CountAsync());
        Assert.Equal(new[] { "anilist", "myanimelist", "simkl" },
            await db.MediaProviderLinks.OrderBy(link => link.Provider).Select(link => link.Provider).ToArrayAsync());
        var title = await db.MediaTitles.SingleAsync();
        Assert.Equal("The World's Strongest Witch", title.CanonicalTitle);
    }

    [Fact]
    public async Task CanonicalizeAsync_DoesNotMergeSameTitleWithoutIdentityEvidence()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("anilist", "1", "Same title"), Candidate("simkl", "2", "Same title")
        ], default);

        Assert.Equal(2, ids.Values.Distinct().Count());
        Assert.Equal(2, await db.MediaTitles.CountAsync());
    }

    [Fact]
    public async Task CanonicalizeAsync_DoesNotArbitrarilyAssignSharedCrossReferenceWhenComponentHasTwoSameProviderPrimaries()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("anilist", "ani-1", "First", "myanimelist", "mal-1"),
            Candidate("anilist", "ani-2", "Second", "myanimelist", "mal-1")
        ], default);

        Assert.Equal(2, ids.Values.Distinct().Count());
        Assert.Equal(2, await db.MediaTitles.CountAsync());
        Assert.Equal(new[] { "ani-1", "ani-2" }, await db.MediaProviderLinks.OrderBy(link => link.ExternalId)
            .Select(link => link.ExternalId).ToArrayAsync());
        Assert.DoesNotContain(await db.MediaProviderLinks.ToListAsync(), link => link.Provider == "myanimelist");
    }

    [Fact]
    public async Task CanonicalizeAsync_AnchoredIdentityConflictCreatesSeparatePrimaryWithoutCrossReferences()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var existing = MakeTitle("Existing");
        db.AddRange(existing, MakeLink(existing, "anilist", "ani-1"), MakeLink(existing, "simkl", "anime:old"));
        await db.SaveChangesAsync();

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("simkl", "sim-1", "Candidate", "anilist", "ani-1"),
            Candidate("anilist", "ani-1", "Existing")
        ], default);

        Assert.NotEqual(existing.Id, ids[Key("simkl", "sim-1")]);
        Assert.Equal(existing.Id, ids[MediaCatalogIdentity.Create("anilist", "ani-1")]);
        Assert.Equal(2, await db.MediaTitles.CountAsync());
    }

    [Fact]
    public async Task CanonicalizeAsync_DoesNotMergeDifferentMediaKinds()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            Candidate("anilist", "ani-1", "Same", "myanimelist", "mal-1", kind: MediaKinds.Anime),
            Candidate("myanimelist", "mal-1", "Same", kind: MediaKinds.Manga)
        ], default);

        Assert.Equal(2, ids.Values.Distinct().Count());
    }

    [Fact]
    public async Task CanonicalizeAsync_UsesExistingIdentityAndFillsOnlyMissingMetadata()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var title = MakeTitle("Curated name");
        title.Synopsis = "Keep this synopsis";
        title.PosterUrl = "https://example.test/curated.jpg";
        title.EpisodeCount = 12;
        title.Format = "tv";
        var link = MakeLink(title, "anilist", "ani-1");
        db.AddRange(title, link);
        await db.SaveChangesAsync();

        var ids = await Canonicalizer(options).CanonicalizeAsync([
            WithResult(Candidate("anilist", "ani-1", "Provider title", "simkl", "sim-1"),
                synopsis: "Provider synopsis", poster: "https://example.test/provider.jpg", count: 24),
            Candidate("simkl", "sim-1", "Other provider title")
        ], default);

        Assert.Equal(title.Id, ids[Key("simkl", "sim-1")]);
        db.ChangeTracker.Clear();
        var reloaded = await db.MediaTitles.SingleAsync();
        Assert.Equal("Curated name", reloaded.CanonicalTitle);
        Assert.Equal("Keep this synopsis", reloaded.Synopsis);
        Assert.Equal("https://example.test/curated.jpg", reloaded.PosterUrl);
        Assert.Equal(12, reloaded.EpisodeCount);
        Assert.Equal("tv", reloaded.Format);
    }

    [Fact]
    public async Task CanonicalizeAsync_CreatesCatalogOnlyRowsAndBoundsDatabaseCommandsForTwentyResults()
    {
        var counter = new CommandCounter();
        var (db, connection, options) = await CreateDbAsync(counter);
        await using var _ = connection;
        await using var __ = db;
        var candidates = Enumerable.Range(1, 20)
            .Select(index => Candidate("simkl", $"sim-{index}", $"Title {index}")).ToArray();

        counter.Commands = 0;
        var ids = await Canonicalizer(options).CanonicalizeAsync(candidates, default);
        // SQLite emits one INSERT each for a title, provider link, alias and projected word.
        // Preloading reads remain bounded independently of the number of titles.
        var persistenceCommands = counter.Commands;

        Assert.Equal(20, ids.Values.Distinct().Count());
        Assert.Equal(20, await db.MediaTitles.CountAsync());
        Assert.Equal(20, await db.MediaProviderLinks.CountAsync());
        Assert.Equal(20, await db.MediaTitleAliases.CountAsync());
        var aliasWordCount = await db.MediaTitleAliasWords.CountAsync();
        Assert.Equal(40, aliasWordCount);
        Assert.Empty(await db.MediaLibraryEntries.ToListAsync());
        Assert.Empty(await db.MediaLibraryProviderBindings.ToListAsync());
        Assert.InRange(persistenceCommands - aliasWordCount, 60, 62);
        counter.Commands = 0;
        await Canonicalizer(options).CanonicalizeAsync(candidates, default);
        Assert.InRange(counter.Commands, 1, 2);
    }

    [Fact]
    public async Task CanonicalizeAsync_HonorsCancellationBeforeAccessingDatabase()
    {
        var (db, connection, options) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Canonicalizer(options).CanonicalizeAsync([Candidate("simkl", "1", "Title")], cancellation.Token));
        Assert.Empty(await db.MediaTitles.ToListAsync());
    }

    private static MediaCatalogCanonicalizationService Canonicalizer(DbContextOptions<ApplicationDbContext> options)
        => new(options, NullLogger<MediaCatalogCanonicalizationService>.Instance);

    private static MediaCatalogSearchCandidate Candidate(string provider, string id, string title,
        string? crossProvider = null, string? crossId = null, string kind = MediaKinds.Anime)
        => new(provider, new CachedMediaProviderSearchResult(StoredId(provider, id), title, kind, null, 2026)
        {
            PrimaryProgressDimension = kind == MediaKinds.Manga ? MediaProgressDimensions.Chapter : MediaProgressDimensions.Episode,
            ReleaseStatusDimension = kind == MediaKinds.Manga ? MediaProgressDimensions.Chapter : MediaProgressDimensions.Episode,
            CrossReferences = crossProvider is null ? [] : [new(crossProvider, StoredId(crossProvider, crossId!), null)]
        });

    private static MediaCatalogIdentity Key(string provider, string id) => MediaCatalogIdentity.Create(provider, StoredId(provider, id));

    private static string StoredId(string provider, string id) =>
        (provider is "simkl" or "myanimelist") && !id.Contains(':', StringComparison.Ordinal) ? $"anime:{id}" : id;

    private static MediaCatalogSearchCandidate WithResult(MediaCatalogSearchCandidate candidate,
        string? synopsis = null, string? poster = null, int? count = null)
        => candidate with { Result = candidate.Result with { Synopsis = synopsis, PosterUrl = poster, EpisodeCount = count } };

    private static async Task<(ApplicationDbContext Db, SqliteConnection Connection, DbContextOptions<ApplicationDbContext> Options)>
        CreateDbAsync(CommandCounter? counter = null)
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var builder = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection);
        if (counter is not null) builder.AddInterceptors(counter);
        var options = builder.Options;
        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (db, connection, options);
    }

    private static MediaTitle MakeTitle(string title) => new()
    {
        Id = Guid.NewGuid(), CanonicalTitle = title, MediaKind = MediaKinds.Anime,
        PrimaryProgressDimension = MediaProgressDimensions.Episode,
        ReleaseStatusDimension = MediaProgressDimensions.Episode,
        SupportsEpisodeProgress = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    private static MediaProviderLink MakeLink(MediaTitle title, string provider, string id) => new()
    {
        Id = Guid.NewGuid(), MediaTitleId = title.Id, Provider = provider, ExternalId = id,
        LinkSource = MediaMappingSources.Imported, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Commands { get; set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Commands++; return base.ReaderExecutingAsync(command, eventData, result, cancellationToken); }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Commands++; return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken); }
    }
}
