using System.Data.Common;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Cantaro.Api.Tests;

public class MediaLibraryQueryServiceTests
{
    [Fact]
    public async Task GetMediaTitleAsync_ReturnsGlobalTitleWithoutViewerState()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var title = MakeTitle("One Piece");
        var link = MakeLink(title, "anilist", "21");
        db.AddRange(title, link);
        await db.SaveChangesAsync();

        var service = new MediaLibraryQueryService(db);
        var result = await service.GetMediaTitleAsync(title.Id, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(title.Id, result.Id);
        Assert.Equal("One Piece", result.CanonicalTitle);
        Assert.Equal("21", Assert.Single(result.ProviderLinks).ExternalId);
        Assert.Empty(db.MediaLibraryEntries);
    }

    [Fact]
    public async Task GetViewerStateAsync_IsOptionalAndScopedToUser()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var firstUser = TestUserFactory.Create(301, "first@example.test");
        var secondUser = TestUserFactory.Create(302, "second@example.test");
        var title = MakeTitle("Frieren");
        var entry = MakeEntry(firstUser.Id, title, progress: 7);
        db.AddRange(firstUser, secondUser, title, entry);
        await db.SaveChangesAsync();

        var service = new MediaLibraryQueryService(db);

        var ownerState = await service.GetViewerStateAsync(firstUser.Id, title.Id, CancellationToken.None);
        var otherState = await service.GetViewerStateAsync(secondUser.Id, title.Id, CancellationToken.None);

        Assert.NotNull(ownerState);
        Assert.Equal(7, ownerState.ProgressEpisodes);
        Assert.Null(otherState);
    }

    [Fact]
    public async Task GetViewerStateAsync_ReturnsProviderBindingsSeparatelyFromTitleLinks()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var now = DateTimeOffset.UtcNow;
        var user = TestUserFactory.Create(303, "viewer@example.test");
        var account = new ConnectedServiceAccount
        {
            Id = 703,
            UserId = user.Id,
            Service = "anilist",
            ExternalAccountId = "viewer-303",
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime
        };
        var title = MakeTitle("Wistoria");
        var link = MakeLink(title, "anilist", "178022");
        var entry = MakeEntry(user.Id, title, progress: 6);
        var binding = new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = link.Id,
            ConnectedServiceAccountId = account.Id,
            ProviderAccountId = account.ExternalAccountId,
            ProviderLibraryEntryId = "list-1",
            LastSyncedAt = now,
            LastRemoteUpdateAt = now.AddMinutes(-1),
            CreatedAt = now,
            UpdatedAt = now,
            ProviderListMemberships = [new() { Name = "Watching" }]
        };
        db.AddRange(user, account, title, link, entry, binding);
        await db.SaveChangesAsync();

        var result = await new MediaLibraryQueryService(db)
            .GetViewerStateAsync(user.Id, title.Id, CancellationToken.None);

        var provider = Assert.Single(Assert.IsType<MediaViewerStateDto>(result).ProviderBindings);
        Assert.Equal("anilist", provider.Provider);
        Assert.Equal("178022", provider.ProviderMediaId);
        Assert.True(provider.IsConnected);
        Assert.Equal(["Watching"], provider.ProviderListNames);
    }

    [Fact]
    public async Task GetLibraryAsync_UsesCanonicalTitleIdAndViewerProgress()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var user = TestUserFactory.Create(304, "library@example.test");
        var alpha = MakeTitle("Alpha");
        var beta = MakeTitle("Beta");
        db.AddRange(user, alpha, beta, MakeEntry(user.Id, alpha, 2), MakeEntry(user.Id, beta, 5));
        await db.SaveChangesAsync();

        var page = await new MediaLibraryQueryService(db).GetLibraryAsync(user.Id, new()
        {
            SortBy = "title",
            SortDir = "asc",
            PageSize = 1
        }, CancellationToken.None);

        Assert.Equal(2, page.TotalCount);
        var item = Assert.Single(page.Items);
        Assert.Equal(alpha.Id, item.MediaTitleId);
        Assert.Equal(2, item.ProgressEpisodes);
        Assert.Equal("Alpha", item.CanonicalTitle);
    }

    [PostgresTheory]
    [InlineData("status")]
    [InlineData("progress")]
    public async Task GetLibraryAsync_OrdersAscendingTiesByEntryIdAcrossPages(string sortBy)
    {
        var commands = new PaginatedQueryRecorder();
        await using var schema = await PostgresTestSchema.CreateAsync(interceptor: commands);
        var db = schema.Db;
        var user = TestUserFactory.Create(320, "library-pagination@example.test");
        var updatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var fixtures = new[]
        {
            (Id: new Guid("00000000-0000-0000-0000-000000000003"), UpdatedAt: updatedAt, Name: "Second"),
            (Id: new Guid("00000000-0000-0000-0000-000000000002"), UpdatedAt: updatedAt, Name: "First"),
            (Id: new Guid("00000000-0000-0000-0000-000000000001"), UpdatedAt: updatedAt.AddDays(-1), Name: "Third")
        };

        db.Add(user);
        foreach (var (id, updated, name) in fixtures)
        {
            var title = MakeTitle(name);
            var link = MakeLink(title, "anilist", name);
            var entry = MakeEntry(user.Id, title, progress: 5);
            entry.Id = id;
            entry.UpdatedAt = updated;
            entry.ProviderBindings.Add(new MediaLibraryProviderBinding
            {
                Id = Guid.NewGuid(),
                MediaProviderLinkId = link.Id,
                ProviderAccountId = "pagination-viewer",
                CreatedAt = updated,
                UpdatedAt = updated,
                ProviderListMemberships = [new() { Name = name }]
            });
            db.AddRange(title, link, entry);
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MediaLibraryQueryService(db);
        var expectedOrder = new[] { fixtures[1], fixtures[0], fixtures[2] };
        for (var index = 0; index < expectedOrder.Length; index++)
        {
            commands.PaginatedQueries.Clear();
            var page = await service.GetLibraryAsync(user.Id, new()
            {
                SortBy = sortBy,
                SortDir = "asc",
                Page = index + 1,
                PageSize = 1
            }, CancellationToken.None);

            Assert.Equal(expectedOrder.Length, page.TotalPages);
            var item = Assert.Single(page.Items);
            Assert.Equal(expectedOrder[index].Id, item.Id);
            Assert.Equal(expectedOrder[index].Name, Assert.Single(item.ProviderListNames));
            Assert.True(commands.PaginatedQueries.Count > 1);
            Assert.All(commands.PaginatedQueries, sql =>
                Assert.Matches("""ORDER BY [^\r\n]+\."UpdatedAt" DESC, \w+\."Id"\s+LIMIT\b""", sql));
        }
    }

    [PostgresFact]
    public async Task GetLibraryAsync_AggregatesCanonicalDubAndSubtitleAvailability()
    {
        await using var schema = await PostgresTestSchema.CreateAsync();
        var db = schema.Db;
        var user = TestUserFactory.Create(319, "release-availability@example.test");
        user.Settings = new UserSettings { PreferredMediaReleaseTrack = "dub:en-US" };
        var dubbed = MakeTitle("Dub available");
        var subtitlesOnly = MakeTitle("Subtitles only");
        db.AddRange(user, dubbed, subtitlesOnly, MakeEntry(user.Id, dubbed, 0), MakeEntry(user.Id, subtitlesOnly, 0));
        db.MediaEpisodes.AddRange(
            new MediaEpisode { MediaTitleId = dubbed.Id, EpisodeNumber = 2, AvailableAudioLanguageCodes = ["EN-us"] },
            new MediaEpisode { MediaTitleId = dubbed.Id, EpisodeNumber = 9, AvailableSubtitleLanguageCodes = ["en-US"] },
            new MediaEpisode { MediaTitleId = subtitlesOnly.Id, EpisodeNumber = 3, AvailableSubtitleLanguageCodes = ["en-us"] },
            new MediaEpisode { MediaTitleId = subtitlesOnly.Id, EpisodeNumber = 10, AvailableAudioLanguageCodes = ["ja"] });
        await db.SaveChangesAsync();

        var page = await new MediaLibraryQueryService(db).GetLibraryAsync(user.Id, new(), default);

        Assert.Equal(2, Assert.Single(page.Items, item => item.MediaTitleId == dubbed.Id).AvailableReleasedCount);
        Assert.Equal(3, Assert.Single(page.Items, item => item.MediaTitleId == subtitlesOnly.Id).AvailableReleasedCount);
    }

    [Fact]
    public async Task GetLibraryAsync_FiltersCollectionsWithoutMixingNovelsAndManga()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var user = TestUserFactory.Create(305, "collections@example.test");
        var otherUser = TestUserFactory.Create(306, "other-collections@example.test");
        var titles = new[]
        {
            MakeTitle("Anime", MediaKinds.Anime, "TV"),
            MakeTitle("Movie", MediaKinds.Movie),
            MakeTitle("Series", MediaKinds.Series),
            MakeTitle("Manga", MediaKinds.Manga, "MANGA"),
            MakeTitle("Unformatted manga", MediaKinds.Manga),
            MakeTitle("Novel", MediaKinds.Manga, "NOVEL"),
            MakeTitle("Legacy one shot", "oneShot"),
            MakeTitle("Legacy light novel", "lightNovel")
        };
        db.AddRange(user, otherUser);
        foreach (var title in titles)
        {
            db.AddRange(title, MakeEntry(user.Id, title, 0));
        }
        db.Add(MakeEntry(otherUser.Id, titles[0], 0));
        await db.SaveChangesAsync();

        var service = new MediaLibraryQueryService(db);
        foreach (var (collection, expectedTitles) in new[]
        {
            ("film-tv", new[] { "Anime", "Movie", "Series" }),
            ("anime", new[] { "Anime" }),
            ("manga", new[] { "Legacy one shot", "Manga", "Unformatted manga" }),
            ("books", new[] { "Legacy light novel", "Novel" })
        })
        {
            var page = await service.GetLibraryAsync(user.Id, new()
            {
                Collection = collection,
                SortBy = "title",
                SortDir = "asc"
            }, CancellationToken.None);

            Assert.Equal(expectedTitles.Length, page.TotalCount);
            Assert.Equal(expectedTitles, page.Items.Select(item => item.CanonicalTitle));
        }

        var firstMangaPage = await service.GetLibraryAsync(user.Id, new()
        {
            Collection = "manga",
            SortBy = "title",
            SortDir = "asc",
            PageSize = 1
        }, CancellationToken.None);
        Assert.Equal(3, firstMangaPage.TotalCount);
        Assert.Equal(3, firstMangaPage.TotalPages);
        Assert.Equal("Legacy one shot", Assert.Single(firstMangaPage.Items).CanonicalTitle);
    }

    [Fact]
    public async Task GetLibraryAsync_FormatIsCaseInsensitiveAndCombinesWithMediaKindAndCollection()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var user = TestUserFactory.Create(307, "formats@example.test");
        var mangaNovel = MakeTitle("Manga novel", MediaKinds.Manga, "NOVEL");
        var mangaOneShot = MakeTitle("Manga one shot", MediaKinds.Manga, "ONE_SHOT");
        var animeNovel = MakeTitle("Anime novel", MediaKinds.Anime, "novel");
        db.AddRange(user, mangaNovel, mangaOneShot, animeNovel,
            MakeEntry(user.Id, mangaNovel, 0),
            MakeEntry(user.Id, mangaOneShot, 0),
            MakeEntry(user.Id, animeNovel, 0));
        await db.SaveChangesAsync();

        var service = new MediaLibraryQueryService(db);
        var allNovels = await service.GetLibraryAsync(user.Id,
            new() { Format = " NoVeL " }, CancellationToken.None);
        Assert.Equal(2, allNovels.TotalCount);
        Assert.All(allNovels.Items, item => Assert.NotNull(item.Format));

        var mangaNovels = await service.GetLibraryAsync(user.Id,
            new() { Collection = "BOOKS", MediaKind = MediaKinds.Manga, Format = "novel" },
            CancellationToken.None);
        Assert.Equal("Manga novel", Assert.Single(mangaNovels.Items).CanonicalTitle);
        Assert.Equal("NOVEL", Assert.Single(mangaNovels.Items).Format);

        var oneShots = await service.GetLibraryAsync(user.Id,
            new() { Collection = "manga", Format = "one_shot" }, CancellationToken.None);
        Assert.Equal("Manga one shot", Assert.Single(oneShots.Items).CanonicalTitle);

        var noMatch = await service.GetLibraryAsync(user.Id,
            new() { Collection = "manga", MediaKind = MediaKinds.Anime }, CancellationToken.None);
        Assert.Empty(noMatch.Items);
        Assert.Equal(0, noMatch.TotalCount);
    }

    [Fact]
    public async Task GetMediaTitleAsync_UsesTypedReleaseMetadata()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var title = MakeTitle("Upcoming");
        title.Format = "TV";
        title.PosterUrl = "https://example.test/poster.jpg";
        title.ReleasedCount = 0;
        title.EpisodeCount = null;
        title.NextReleaseAt = DateTimeOffset.UtcNow.AddDays(2);
        title.NextReleaseLabel = "Episode 1";
        db.Add(title);
        await db.SaveChangesAsync();

        var result = await new MediaLibraryQueryService(db)
            .GetMediaTitleAsync(title.Id, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("TV", result.Format);
        Assert.Equal(0, result.ReleasedCount);
        Assert.Null(result.EpisodeCount);
        Assert.Equal("Episode 1", result.NextReleaseLabel);
    }

    [Fact]
    public async Task GetLibraryAsync_AggregatesAvailableReleasedCountsWithoutTrackingAndHandlesOutOfRangePages()
    {
        var (db, connection) = await CreateDbAsync();
        await using var _ = connection;
        await using var __ = db;
        var user = TestUserFactory.Create(308, "availability@example.test");
        var dubAndSub = MakeTitle("Dub And Sub");
        var subOnly = MakeTitle("Sub Only");
        db.AddRange(
            user,
            new UserSettings { UserId = user.Id, PreferredMediaReleaseTrack = "dub:en" },
            dubAndSub,
            subOnly,
            MakeEntry(user.Id, dubAndSub, 1),
            MakeEntry(user.Id, subOnly, 1),
            new MediaEpisode
            {
                Id = Guid.NewGuid(),
                MediaTitleId = dubAndSub.Id,
                EpisodeNumber = 12,
                AvailableSubtitleLanguageCodes = ["en"],
                AvailableAudioLanguageCodes = ["ja"]
            },
            new MediaEpisode
            {
                Id = Guid.NewGuid(),
                MediaTitleId = dubAndSub.Id,
                EpisodeNumber = 8,
                AvailableSubtitleLanguageCodes = ["en"],
                AvailableAudioLanguageCodes = ["EN"]
            },
            new MediaEpisode
            {
                Id = Guid.NewGuid(),
                MediaTitleId = subOnly.Id,
                EpisodeNumber = 5,
                AvailableSubtitleLanguageCodes = ["en"],
                AvailableAudioLanguageCodes = ["ja"]
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var service = new MediaLibraryQueryService(db);
        var page = await service.GetLibraryAsync(user.Id, new()
        {
            SortBy = "title",
            SortDir = "asc"
        }, CancellationToken.None);

        Assert.Equal(2, page.TotalCount);
        Assert.Equal(8, Assert.Single(page.Items, item => item.MediaTitleId == dubAndSub.Id).AvailableReleasedCount);
        Assert.Equal(5, Assert.Single(page.Items, item => item.MediaTitleId == subOnly.Id).AvailableReleasedCount);
        Assert.Empty(db.ChangeTracker.Entries());

        var emptyPage = await service.GetLibraryAsync(user.Id, new()
        {
            Page = 5,
            PageSize = 10
        }, CancellationToken.None);

        Assert.Equal(2, emptyPage.TotalCount);
        Assert.Empty(emptyPage.Items);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    private sealed class PaginatedQueryRecorder : DbCommandInterceptor
    {
        public List<string> PaginatedQueries { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("LIMIT ", StringComparison.Ordinal)
                && command.CommandText.Contains("\"MediaLibraryEntries\"", StringComparison.Ordinal))
            {
                PaginatedQueries.Add(command.CommandText);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static async Task<(ApplicationDbContext Db, SqliteConnection Connection)> CreateDbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        return (db, connection);
    }

    private static MediaTitle MakeTitle(string name, string mediaKind = MediaKinds.Anime, string? format = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new MediaTitle
        {
            Id = Guid.NewGuid(),
            CanonicalTitle = name,
            SortTitle = name,
            MediaKind = mediaKind,
            Format = format,
            SupportsEpisodeProgress = true,
            PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static MediaProviderLink MakeLink(MediaTitle title, string provider, string externalId)
    {
        var now = DateTimeOffset.UtcNow;
        return new MediaProviderLink
        {
            Id = Guid.NewGuid(),
            MediaTitleId = title.Id,
            Provider = provider,
            ExternalId = externalId,
            LinkSource = MediaMappingSources.Imported,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static MediaLibraryEntry MakeEntry(int userId, MediaTitle title, int progress)
    {
        var now = DateTimeOffset.UtcNow;
        return new MediaLibraryEntry
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            MediaTitleId = title.Id,
            Status = MediaLibraryStatuses.Current,
            ProgressEpisodes = progress,
            CreatedAt = now,
            UpdatedAt = now
        };
    }
}
