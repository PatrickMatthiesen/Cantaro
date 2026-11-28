using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
            user.Id, title.Id, " AniList ", "154587", true, CancellationToken.None);

        Assert.Equal(MediaLinkResultKind.Success, result.Kind);
        var link = await db.MediaProviderLinks.SingleAsync();
        Assert.Equal(title.Id, link.MediaTitleId);
        Assert.Equal("anilist", link.Provider);
        Assert.Equal("154587", link.ExternalId);
        Assert.Equal(MediaMappingSources.UserConfirmed, link.LinkSource);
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

    private static MediaLibraryLinkService MakeService(ApplicationDbContext db) =>
        new(db, NullLogger<MediaLibraryLinkService>.Instance);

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

    private sealed class RelinkingRelationProvider(Func<CancellationToken, Task> relink) : IMediaRelationGraphProvider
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
    }
}
