using System.Security.Claims;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public class MediaLibraryLinkServiceTests
{
    [Fact]
    public async Task LinkProviderAsync_RequiresViewerStateForTitle()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (_, title) = await SeedAsync(db, 401, addToLibrary: false);

        var result = await MakeService(db).LinkProviderAsync(
            401, title.Id, "anilist", "99999", true, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.EntryNotFound, result.Kind);
        Assert.Empty(db.MediaProviderLinks);
    }

    [Fact]
    public async Task LinkProviderAsync_CreatesCanonicalProviderIdentity()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 402);

        var result = await MakeService(db).LinkProviderAsync(
            user.Id, title.Id, " AniList ", " 154587 ", true, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.Success, result.Kind);
        var link = await db.MediaProviderLinks.SingleAsync();
        Assert.Equal(title.Id, link.MediaTitleId);
        Assert.Equal("anilist", link.Provider);
        Assert.Equal("154587", link.ExternalId);
        Assert.Equal(MediaMappingSources.UserConfirmed, link.LinkSource);
    }

    [Fact]
    public async Task LinkProviderAsync_UsesCanonicalSimklIdForNewLinks()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 402);

        var result = await MakeService(db).LinkProviderAsync(user.Id, title.Id, " SIMKL ", " anime:00042 ", true, default);

        Assert.Equal(MediaLinkResultKind.Success, result.Kind);
        Assert.Equal("anime:42", (await db.MediaProviderLinks.AsNoTracking().SingleAsync()).ExternalId);
    }

    [Fact]
    public async Task LinkProviderAsync_PreservesLegacySimklAliasAndDetectsItsOwner()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, other) = await SeedAsync(db, 402);
        var (owner, title) = await SeedAsync(db, 403);
        db.Add(MakeLink(title, "simkl", "anime:00042"));
        await db.SaveChangesAsync();
        var service = MakeService(db);

        var conflict = await service.LinkProviderAsync(user.Id, other.Id, "simkl", "anime:42", true, default);
        var existing = await service.LinkProviderAsync(owner.Id, title.Id, "simkl", "anime:0042", true, default);

        Assert.Equal(MediaLinkResultKind.ConflictingTitle, conflict.Kind);
        Assert.Equal(title.Id, conflict.ConflictingMediaTitleId);
        Assert.Equal(MediaLinkResultKind.AlreadyLinked, existing.Kind);
        Assert.Equal("anime:00042", (await db.MediaProviderLinks.AsNoTracking().SingleAsync()).ExternalId);
    }

    [Fact]
    public async Task LinkProviderAsync_RejectsAmbiguousSimklAliasWithoutSelectingAnOwner()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 402);
        var other = MakeTitle("Other title");
        db.AddRange(other, MakeLink(title, "simkl", "anime:42"), MakeLink(other, "simkl", "anime:00042"));
        await db.SaveChangesAsync();

        var result = await MakeService(db).LinkProviderAsync(user.Id, title.Id, "simkl", "anime:42", true, default);

        Assert.Equal(MediaLinkResultKind.AmbiguousIdentity, result.Kind);
        Assert.Null(result.ConflictingMediaTitleId);
        Assert.Equal(2, await db.MediaProviderLinks.CountAsync());
    }

    [Fact]
    public async Task LinkProviderAsync_RejectsAddingOtherProviderToHeldOnlyTitleAndAllowsUnlink()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 402);
        db.Add(MakeLink(title, "simkl", "anime:01883416"));
        await db.SaveChangesAsync();
        var service = MakeService(db);

        var blocked = await service.LinkProviderAsync(user.Id, title.Id, "anilist", "42", true, default);
        var existing = await service.LinkProviderAsync(user.Id, title.Id, "simkl", "anime:01883416", true, default);

        Assert.Equal(MediaLinkResultKind.SyncHeld, blocked.Kind);
        Assert.Equal(MediaLinkResultKind.AlreadyLinked, existing.Kind);
        Assert.Null((await db.MediaProviderLinks.AsNoTracking().SingleAsync()).LastVerifiedAt);
        Assert.Equal(MediaLinkResultKind.Success, (await service.UnlinkProviderAsync(user.Id, title.Id, "simkl", default)).Kind);
        Assert.Empty(await db.MediaProviderLinks.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task LinkProviderAsync_PreservesManualLinkingOnLegacyMixedTitle()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 402);
        db.AddRange(MakeLink(title, "simkl", "anime:1883416"), MakeLink(title, "anilist", "42"));
        await db.SaveChangesAsync();
        var service = MakeService(db);

        var existing = await service.LinkProviderAsync(user.Id, title.Id, "anilist", "42", false, default);
        var added = await service.LinkProviderAsync(user.Id, title.Id, "myanimelist", "anime:42", false, default);

        Assert.Equal(MediaLinkResultKind.AlreadyLinked, existing.Kind);
        Assert.Equal(MediaLinkResultKind.Success, added.Kind);
        Assert.Equal(3, await db.MediaProviderLinks.CountAsync());
    }

    [Theory]
    [InlineData(" anime:1771537 ")]
    [InlineData(" anime:01771537 ")]
    public async Task LinkProviderAsync_RejectsReplacingAStandaloneIdentityWithAHeldSimklItem(string providerMediaId)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 407);
        db.Add(MakeLink(title, "simkl", "anime:1301569"));
        await db.SaveChangesAsync();

        var result = await MakeService(db).LinkProviderAsync(
            user.Id, title.Id, " SIMKL ", providerMediaId, true, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.SyncHeld, result.Kind);
        Assert.Equal("anime:1301569", (await db.MediaProviderLinks.AsNoTracking().SingleAsync()).ExternalId);
    }

    [Fact]
    public async Task LinkProviderAsync_RejectsIdentityOwnedByAnotherTitle()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 403);
        var other = MakeTitle("Other title");
        db.AddRange(other, MakeLink(other, "anilist", "42"));
        await db.SaveChangesAsync();

        var result = await MakeService(db).LinkProviderAsync(
            user.Id, title.Id, "anilist", "42", true, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.ConflictingTitle, result.Kind);
        Assert.Equal(other.Id, result.ConflictingMediaTitleId);
    }

    [Fact]
    public async Task LinkProviderAsync_RequiresConfirmationBeforeReplacingIdentity()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 404);
        db.Add(MakeLink(title, "anilist", "old"));
        await db.SaveChangesAsync();

        var result = await MakeService(db).LinkProviderAsync(
            user.Id, title.Id, "anilist", "new", false, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.ReplacementConfirmationRequired, result.Kind);
        Assert.Equal("old", result.CurrentProviderMediaId);
    }

    [Fact]
    public async Task LinkProviderAsync_DoesNotReplaceIdentityUsedByProviderBinding()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 405);
        var entry = await db.MediaLibraryEntries.SingleAsync();
        var link = MakeLink(title, "anilist", "old");
        db.Add(link);
        db.Add(new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = link.Id,
            ProviderAccountId = "viewer-405",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var result = await MakeService(db).LinkProviderAsync(
            user.Id, title.Id, "anilist", "new", true, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.LinkInUse, result.Kind);
        Assert.Equal("old", (await db.MediaProviderLinks.SingleAsync()).ExternalId);
    }

    [Fact]
    public async Task LinkProviderAsync_ReplacingSimklClearsOldIdentityMetadataFromLibrary()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 405);
        var oldLink = MakeLink(title, "simkl", "anime:01883416");
        var aniListLink = MakeLink(title, "anilist", "42");
        var verifiedAt = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        oldLink.ExternalUrl = "https://simkl.com/anime/1883416";
        oldLink.AvailabilitySnapshot = MediaProviderAvailabilitySnapshotCodec.Serialize(
        [
            new MediaProviderAvailabilityLink
            {
                ServiceId = "netflix", DisplayName = "Netflix", Url = "https://www.netflix.com/title/80001305",
                AvailabilityKind = "streaming"
            }
        ]);
        oldLink.AvailabilityLastVerifiedAt = verifiedAt;
        oldLink.SpecialEpisodeCatalogSnapshot = """[{"SpecialEpisodeNumber":1,"Title":"Old special"}]""";
        oldLink.EpisodeCatalogLastVerifiedAt = verifiedAt;
        oldLink.LastVerifiedAt = verifiedAt;
        aniListLink.ExternalUrl = "https://anilist.co/anime/42";
        aniListLink.AvailabilitySnapshot = "[]";
        aniListLink.AvailabilityLastVerifiedAt = verifiedAt;
        var episode = new MediaEpisode
        {
            Id = Guid.NewGuid(), MediaTitleId = title.Id, EpisodeNumber = 1, Title = "Canonical episode"
        };
        var oldCoordinate = new MediaEpisodeProviderContent
        {
            Id = Guid.NewGuid(), MediaEpisodeId = episode.Id, Provider = "simkl", ProviderSeriesId = oldLink.ExternalId,
            ProviderSeasonNumber = 2, ProviderEpisodeNumber = 1, ProviderSequenceNumber = 1
        };
        var entry = await db.MediaLibraryEntries.SingleAsync();
        entry.ProgressEpisodes = 1;
        db.AddRange(oldLink, aniListLink, episode, oldCoordinate);
        await db.SaveChangesAsync();

        var result = await MakeService(db).LinkProviderAsync(user.Id, title.Id, "simkl", "anime:42", true, default);

        Assert.Equal(MediaLinkResultKind.Success, result.Kind);
        var replacedLink = await db.MediaProviderLinks.AsNoTracking().SingleAsync(link => link.Id == oldLink.Id);
        Assert.Equal("anime:42", replacedLink.ExternalId);
        Assert.Null(replacedLink.ExternalUrl);
        Assert.Null(replacedLink.AvailabilitySnapshot);
        Assert.Null(replacedLink.AvailabilityLastVerifiedAt);
        Assert.Null(replacedLink.SpecialEpisodeCatalogSnapshot);
        Assert.Null(replacedLink.EpisodeCatalogLastVerifiedAt);
        Assert.Equal("[]", (await db.MediaProviderLinks.AsNoTracking().SingleAsync(link => link.Id == aniListLink.Id)).AvailabilitySnapshot);

        var query = new MediaLibraryQueryService(db);
        var libraryTitle = Assert.IsType<MediaTitleDetailDto>(await query.GetMediaTitleAsync(title.Id, default));
        var simkl = Assert.Single(libraryTitle.ProviderLinks, link => link.Provider == "simkl");
        Assert.Equal("anime:42", simkl.ExternalId);
        Assert.Null(simkl.ExternalUrl);
        Assert.Empty(simkl.AvailabilityLinks);
        Assert.Null(simkl.AvailabilityLastVerifiedAt);
        var aniList = Assert.Single(libraryTitle.ProviderLinks, link => link.Provider == "anilist");
        Assert.Equal(aniListLink.ExternalUrl, aniList.ExternalUrl);
        Assert.Equal(verifiedAt, aniList.AvailabilityLastVerifiedAt);
        Assert.Equal(1, (await query.GetViewerStateAsync(user.Id, title.Id, default))?.ProgressEpisodes);

        var episodeService = new MediaEpisodeIdentityService(
            db,
            new MediaProviderSeasonMappingService(db, NullLogger<MediaProviderSeasonMappingService>.Instance),
            NullLogger<MediaEpisodeIdentityService>.Instance);
        var catalog = Assert.IsType<MediaEpisodeCatalogDto>(await episodeService.GetEpisodeCatalogAsync(title.Id, default));
        Assert.Empty(catalog.Specials);
        var canonicalEpisode = Assert.Single(catalog.Episodes);
        Assert.Equal("Canonical episode", canonicalEpisode.Title);
        Assert.Null(canonicalEpisode.SeasonNumber);
        Assert.Equal(oldCoordinate.Id, (await db.MediaEpisodeProviderContents.AsNoTracking().SingleAsync()).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelinkAniList_InvalidatesAffectedRelationsAndDiscardsInFlightGraph(bool unlinkFirst)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 407);
        var predecessor = MakeTitle("Predecessor");
        var successor = MakeTitle("Successor");
        var otherProviderNeighbor = MakeTitle("Other provider neighbor");
        var rootLink = MakeLink(title, "anilist", "100");
        var predecessorLink = MakeLink(predecessor, "anilist", "200");
        var successorLink = MakeLink(successor, "anilist", "300");
        var unaffectedLink = MakeLink(otherProviderNeighbor, "anilist", "500");
        var snapshotId = Guid.NewGuid();
        var verifiedAt = DateTimeOffset.UtcNow;
        foreach (var link in new[] { rootLink, predecessorLink, successorLink, unaffectedLink })
        {
            link.RelationsLastVerifiedAt = verifiedAt;
            link.RelationsSnapshotId = snapshotId;
        }
        rootLink.ExternalUrl = "https://anilist.co/anime/100";
        var untouchedAniListRelation = MakeRelation(predecessor, successor, "anilist");
        var otherProviderRelation = MakeRelation(otherProviderNeighbor, title, "simkl");
        db.AddRange(predecessor, successor, otherProviderNeighbor, rootLink, predecessorLink, successorLink, unaffectedLink,
            MakeRelation(predecessor, title, "anilist"), MakeRelation(title, successor, "anilist"),
            untouchedAniListRelation, otherProviderRelation);
        await db.SaveChangesAsync();

        var service = MakeService(db);
        var provider = new RelinkingRelationProvider(async token =>
        {
            if (unlinkFirst)
            {
                Assert.Equal(MediaLinkResultKind.Success,
                    (await service.UnlinkProviderAsync(user.Id, title.Id, "anilist", token)).Kind);
            }

            Assert.Equal(MediaLinkResultKind.Success,
                (await service.LinkProviderAsync(user.Id, title.Id, " AniList ", "400", true, token)).Kind);
        });
        var sync = new MediaTitleRelationSyncService(db, NullLogger<MediaTitleRelationSyncService>.Instance);
        var stale = await sync.SyncAsync(user.Id, provider, "100", CancellationToken.None);

        Assert.Null(stale.RootMediaTitleId);
        var links = await db.MediaProviderLinks.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(links, link => link.ExternalId == "100");
        var relinked = Assert.Single(links, link => link.MediaTitleId == title.Id);
        Assert.Equal("400", relinked.ExternalId);
        Assert.Null(relinked.ExternalUrl);
        Assert.Null(relinked.RelationsLastVerifiedAt);
        Assert.Null(relinked.RelationsSnapshotId);
        foreach (var neighbor in new[] { predecessor, successor })
        {
            var affected = Assert.Single(links, link => link.MediaTitleId == neighbor.Id);
            Assert.Null(affected.RelationsLastVerifiedAt);
            Assert.Null(affected.RelationsSnapshotId);
        }
        var unaffected = Assert.Single(links, link => link.MediaTitleId == otherProviderNeighbor.Id);
        Assert.Equal(verifiedAt, unaffected.RelationsLastVerifiedAt);
        Assert.Equal(snapshotId, unaffected.RelationsSnapshotId);
        var relationIds = await db.MediaTitleRelations.Select(relation => relation.Id).ToListAsync();
        Assert.Equal(2, relationIds.Count);
        Assert.Contains(untouchedAniListRelation.Id, relationIds);
        Assert.Contains(otherProviderRelation.Id, relationIds);
    }

    [Fact]
    public async Task UnlinkProviderAsync_RemovesUnusedCanonicalIdentity()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 406);
        db.Add(MakeLink(title, "anilist", "154587"));
        await db.SaveChangesAsync();

        var result = await MakeService(db).UnlinkProviderAsync(
            user.Id, title.Id, "anilist", CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.Success, result.Kind);
        Assert.Empty(db.MediaProviderLinks);
    }

    [Fact]
    public async Task UnlinkProviderAsync_UsesIsolatedContextWithoutFlushingCallerChanges()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 408);
        db.Add(MakeLink(title, "anilist", "154587"));
        await db.SaveChangesAsync();

        title.CanonicalTitle = "Unsaved caller edit";
        var result = await MakeService(db).UnlinkProviderAsync(
            user.Id, title.Id, "anilist", CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.Success, result.Kind);
        Assert.Empty(await db.MediaProviderLinks.AsNoTracking().ToListAsync());
        Assert.Equal("Title 408", (await db.MediaTitles.AsNoTracking().SingleAsync()).CanonicalTitle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelinkAniList_DiscardsInFlightGraphWhenDownstreamNodeIsUnlinkedOrReplaced(bool unlinkOnly)
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, titleA) = await SeedAsync(db, 409);
        var titleB = MakeTitle("Middle");
        var titleC = MakeTitle("Downstream");
        var linkA = MakeLink(titleA, "anilist", "100");
        var linkB = MakeLink(titleB, "anilist", "200");
        var linkC = MakeLink(titleC, "anilist", "300");
        var snapshotId = Guid.NewGuid();
        var verifiedAt = DateTimeOffset.UtcNow.AddHours(-12);
        foreach (var link in new[] { linkA, linkB, linkC })
        {
            link.LastVerifiedAt = verifiedAt;
            link.RelationsLastVerifiedAt = verifiedAt;
            link.RelationsSnapshotId = snapshotId;
        }
        db.AddRange(
            titleB,
            titleC,
            new MediaLibraryEntry
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                MediaTitleId = titleC.Id,
                Status = MediaLibraryStatuses.Planned,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            },
            linkA,
            linkB,
            linkC,
            MakeRelation(titleA, titleB, "anilist"),
            MakeRelation(titleB, titleC, "anilist"));
        await db.SaveChangesAsync();

        var tracker = new MediaProviderLinkMutationTracker();
        var linkService = MakeService(db, tracker);
        var sync = new MediaTitleRelationSyncService(db, NullLogger<MediaTitleRelationSyncService>.Instance, tracker);
        var provider = new ChainRelationProvider(async token =>
        {
            if (unlinkOnly)
            {
                Assert.Equal(MediaLinkResultKind.Success,
                    (await linkService.UnlinkProviderAsync(user.Id, titleC.Id, "anilist", token)).Kind);
            }
            else
            {
                Assert.Equal(MediaLinkResultKind.Success,
                    (await linkService.LinkProviderAsync(user.Id, titleC.Id, "anilist", "400", true, token)).Kind);
            }
        });

        var stale = await sync.SyncAsync(user.Id, provider, "100", CancellationToken.None);

        Assert.Null(stale.RootMediaTitleId);
        Assert.Equal(3, await db.MediaTitles.AsNoTracking().CountAsync());
        Assert.DoesNotContain(await db.MediaProviderLinks.AsNoTracking().ToListAsync(), link => link.ExternalId == "300");

        var freshProvider = new ChainRelationProvider(_ => Task.CompletedTask);
        var fresh = await sync.SyncAsync(user.Id, freshProvider, "100", CancellationToken.None);
        Assert.Equal(titleA.Id, fresh.RootMediaTitleId);
        Assert.True(fresh.IsComplete);
        Assert.Contains(await db.MediaProviderLinks.AsNoTracking().ToListAsync(), link => link.ExternalId == "300");
    }

    [Fact]
    public async Task GetFranchise_DoesNotRecreateRootLinkWhenUnlinkedBeforeSyncRuns()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var (user, title) = await SeedAsync(db, 410);
        db.Add(MakeLink(title, "anilist", "100"));
        await db.SaveChangesAsync();

        var linkService = MakeService(db);
        var sync = new MediaTitleRelationSyncService(db, NullLogger<MediaTitleRelationSyncService>.Instance);
        var graphService = new MediaFranchiseGraphService(db);
        var provider = new RelinkingRelationProvider(_ => Task.CompletedTask);
        var registry = new UnlinkingProviderRegistry(provider, () =>
            linkService.UnlinkProviderAsync(user.Id, title.Id, "anilist", CancellationToken.None).GetAwaiter().GetResult());
        using var userManager = CreateUserManager(db);
        var controller = new MediaFranchiseController(
            db,
            graphService,
            new MediaRelationGraphRefreshQueue(),
            sync,
            registry,
            userManager,
            NullLogger<MediaFranchiseController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                        new Claim(ClaimTypes.Name, user.UserName!)
                    ], "Test"))
                }
            }
        };

        var action = await controller.GetFranchise(title.Id, CancellationToken.None);

        Assert.IsType<OkObjectResult>(action.Result);
        Assert.Single(await db.MediaTitles.AsNoTracking().ToListAsync());
        Assert.Empty(await db.MediaProviderLinks.AsNoTracking().ToListAsync());
    }

    private static MediaLibraryLinkService MakeService(
        ApplicationDbContext db,
        MediaProviderLinkMutationTracker? tracker = null) =>
        new(db, NullLogger<MediaLibraryLinkService>.Instance, tracker);

    private static UserManager<User> CreateUserManager(ApplicationDbContext db) => new(
        new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db),
        Options.Create(new IdentityOptions()),
        new PasswordHasher<User>(),
        [],
        [],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        null!,
        NullLogger<UserManager<User>>.Instance);

    private static async Task<(ApplicationDbContext Db, SqliteConnection Connection)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }

    private static async Task<(User User, MediaTitle Title)> SeedAsync(
        ApplicationDbContext db,
        int userId,
        bool addToLibrary = true)
    {
        var user = TestUserFactory.Create(userId, $"viewer-{userId}@example.test");
        var title = MakeTitle($"Title {userId}");
        db.AddRange(user, title);
        if (addToLibrary)
        {
            db.Add(new MediaLibraryEntry
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                MediaTitleId = title.Id,
                Status = MediaLibraryStatuses.Planned,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        await db.SaveChangesAsync();
        return (user, title);
    }

    private static MediaTitle MakeTitle(string name) => new()
    {
        Id = Guid.NewGuid(),
        CanonicalTitle = name,
        SortTitle = name,
        MediaKind = MediaKinds.Anime,
        SupportsEpisodeProgress = true,
        PrimaryProgressDimension = MediaProgressDimensions.Episode,
        ReleaseStatusDimension = MediaProgressDimensions.Episode,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static MediaProviderLink MakeLink(MediaTitle title, string provider, string externalId) => new()
    {
        Id = Guid.NewGuid(),
        MediaTitleId = title.Id,
        Provider = provider,
        ExternalId = externalId,
        LinkSource = MediaMappingSources.Imported,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static MediaTitleRelation MakeRelation(MediaTitle source, MediaTitle target, string provider) => new()
    {
        Id = Guid.NewGuid(),
        MediaTitleId = source.Id,
        RelatedMediaTitleId = target.Id,
        SourceProvider = provider,
        RelationType = MediaRelationTypes.Sequel,
        FirstSeenAt = DateTimeOffset.UtcNow,
        LastVerifiedAt = DateTimeOffset.UtcNow
    };

    private sealed class RelinkingRelationProvider(Func<CancellationToken, Task> relink) : IMediaProvider, IMediaRelationGraphProvider
    {
        public string ProviderId => "anilist";

        public async Task<MediaProviderRelationGraphSnapshot> GetRelationGraphAsync(
            int userId, string providerMediaId, CancellationToken cancellationToken)
        {
            await relink(cancellationToken);
            return new MediaProviderRelationGraphSnapshot
            {
                ProviderId = ProviderId,
                RootProviderMediaId = providerMediaId,
                Nodes = [new MediaProviderRelationGraphNode
                {
                    ProviderMediaId = providerMediaId,
                    Title = "Old AniList identity",
                    MediaKind = MediaKinds.Anime
                }],
                Edges = [],
                RefreshedProviderMediaIds = [providerMediaId],
                IsComplete = true
            };
        }

        public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public string GetAuthorizationUrl(string redirectUri, string state, string codeChallenge) => throw new NotSupportedException();
        public Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode, string redirectUri, string codeVerifier, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task DisconnectAsync(int userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderLibraryImportResult> ImportLibraryAsync(int userId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<MediaProviderSearchResult>> SearchAsync(int userId, MediaCatalogSearchRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderTitleDetails?> GetTitleDetailsAsync(int userId, string providerMediaId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderMutationResult> UpdateProgressAsync(int userId, MediaProgressUpdateRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderMutationResult> UpdateStatusAsync(int userId, MediaStatusUpdateRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaProviderMutationResult> UpdateScoreAsync(int userId, MediaScoreUpdateRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<MediaReleaseMetadata?> GetReleaseMetadataAsync(int userId, string providerMediaId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class ChainRelationProvider(Func<CancellationToken, Task> onFetch) : IMediaRelationGraphProvider
    {
        public string ProviderId => "anilist";

        public async Task<MediaProviderRelationGraphSnapshot> GetRelationGraphAsync(
            int userId, string providerMediaId, CancellationToken cancellationToken)
        {
            await onFetch(cancellationToken);
            return new MediaProviderRelationGraphSnapshot
            {
                ProviderId = ProviderId,
                RootProviderMediaId = "100",
                Nodes =
                [
                    new MediaProviderRelationGraphNode { ProviderMediaId = "100", Title = "Root", MediaKind = MediaKinds.Anime },
                    new MediaProviderRelationGraphNode { ProviderMediaId = "200", Title = "Middle", MediaKind = MediaKinds.Anime },
                    new MediaProviderRelationGraphNode { ProviderMediaId = "300", Title = "Downstream", MediaKind = MediaKinds.Anime }
                ],
                Edges =
                [
                    new MediaProviderRelationGraphEdge { MediaProviderMediaId = "100", RelatedProviderMediaId = "200", RelationType = MediaRelationTypes.Sequel },
                    new MediaProviderRelationGraphEdge { MediaProviderMediaId = "200", RelatedProviderMediaId = "300", RelationType = MediaRelationTypes.Sequel }
                ],
                RefreshedProviderMediaIds = ["100", "200", "300"],
                IsComplete = true
            };
        }
    }

    private sealed class UnlinkingProviderRegistry(IMediaProvider provider, Action onGetRequired) : IMediaProviderRegistry
    {
        public IReadOnlyCollection<IMediaProvider> GetAll() => [provider];
        public IReadOnlyCollection<string> GetSupportedProviderIds() => [provider.ProviderId];
        public bool IsSupported(string providerId) => string.Equals(providerId, provider.ProviderId, StringComparison.OrdinalIgnoreCase);
        public IMediaProvider GetRequired(string providerId)
        {
            onGetRequired();
            return provider;
        }
    }
}
