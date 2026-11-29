using System.Text.Json;
using System.Security.Claims;
using Cantaro.Api.Controllers;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public class MediaLibraryApiTests
{
    [Fact]
    public void CanonicalTitleAndOptionalViewerEndpoints_ArePublicWhileLibraryRequiresAuthentication()
    {
        var controllerType = typeof(MediaTitlesController);
        Assert.NotNull(controllerType.GetMethod(nameof(MediaTitlesController.GetTitle))!
            .GetCustomAttributes(typeof(AllowAnonymousAttribute), true).SingleOrDefault());
        Assert.NotNull(controllerType.GetMethod(nameof(MediaTitlesController.GetEpisodes))!
            .GetCustomAttributes(typeof(AllowAnonymousAttribute), true).SingleOrDefault());
        Assert.NotNull(controllerType.GetMethod(nameof(MediaTitlesController.GetViewerState))!
            .GetCustomAttributes(typeof(AllowAnonymousAttribute), true).SingleOrDefault());
        Assert.NotNull(typeof(MediaLibraryController)
            .GetCustomAttributes(typeof(AuthorizeAttribute), true).SingleOrDefault());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetEpisodes_AnonymousReturnsPlaybackAndLanguagesWithoutWatchMetadata(bool standalone)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Titles.ControllerContext.HttpContext.User = new ClaimsPrincipal();
        var title = fixture.MakeTitle("Public playback");
        title.IsCompletionOnly = standalone;
        title.SupportsEpisodeProgress = !standalone;
        var now = DateTimeOffset.UtcNow;
        fixture.Db.AddRange(title, new MediaProviderEpisode
        {
            Provider = "crunchyroll", ProviderEpisodeId = "PUBLIC1", ProviderUrlPath = "/watch/PUBLIC1",
            ProviderSeriesId = "PUBLICSERIES", SeenCount = 7, FirstSeenAt = now.AddMinutes(-1), LastSeenAt = now,
            AvailableSubtitleLanguageCodes = ["en"], AvailableAudioLanguageCodes = ["ja"]
        }, new MediaProviderEpisodeMapping
        {
            Provider = "crunchyroll", ProviderEpisodeId = "PUBLIC1", MediaTitleId = title.Id,
            MappingSource = MediaProviderSeasonMappingSources.Manual, CanonicalEpisodeNumber = standalone ? null : 1
        });
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Titles.GetEpisodes(title.Id, default);
        var catalog = Assert.IsType<MediaEpisodeCatalogDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        var destination = standalone ? Assert.Single(catalog.StandaloneDestinations)
            : Assert.Single(Assert.Single(catalog.Episodes).Destinations);
        Assert.Equal("https://www.crunchyroll.com/watch/PUBLIC1", destination.Url);
        Assert.Equal(["en"], destination.AvailableSubtitleLanguageCodes);
        Assert.Equal(["ja"], destination.AvailableAudioLanguageCodes);
        var json = JsonSerializer.Serialize(catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("firstSeenAt", json);
        Assert.DoesNotContain("lastSeenAt", json);
        Assert.DoesNotContain("seenCount", json);
    }

    [Theory]
    [InlineData(" anime:01883416 ", false)]
    [InlineData(" anime:037089 ", true)]
    public async Task GetEpisodes_OnlyIncludesCoordinatesAndSpecialsFromUsableSimklLinks(
        string rawSimklId, bool usable)
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Titles.ControllerContext.HttpContext.User = new ClaimsPrincipal();
        var title = fixture.MakeTitle("Public playback");
        var episode = new MediaEpisode { MediaTitle = title, EpisodeNumber = 1, Title = "First episode" };
        fixture.Db.AddRange(episode, new MediaProviderLink
        {
            MediaTitle = title, Provider = "simkl", ExternalId = rawSimklId,
            LinkSource = MediaMappingSources.Imported, LastVerifiedAt = DateTimeOffset.UtcNow,
            SpecialEpisodeCatalogSnapshot = """[{"SpecialEpisodeNumber":1,"Title":"Special"}]"""
        }, new MediaEpisodeProviderContent
        {
            MediaEpisode = episode, Provider = "simkl", ProviderSeriesId = rawSimklId,
            ProviderSequenceNumber = 1, ProviderSeasonNumber = 2, ProviderEpisodeNumber = 1
        });
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Titles.GetEpisodes(title.Id, default);
        var catalog = Assert.IsType<MediaEpisodeCatalogDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        var publishedEpisode = Assert.Single(catalog.Episodes);
        Assert.Equal(1, publishedEpisode.EpisodeNumber);
        Assert.Equal("First episode", publishedEpisode.Title);
        Assert.Equal(usable ? 2 : (int?)null, publishedEpisode.SeasonNumber);
        Assert.Equal(usable ? 1 : (int?)null, publishedEpisode.SeasonEpisodeNumber);
        Assert.Equal(usable ? 1 : 0, catalog.Specials.Count);
    }

    [Fact]
    public async Task GetTitle_ReturnsCanonicalMediaWithoutLibraryEntry()
    {
        await using var fixture = await Fixture.CreateAsync();
        var title = fixture.MakeTitle("One Piece");
        title.Synonyms = ["ワンピース", "Wan Pīsu"];
        fixture.Db.Add(title);
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Titles.GetTitle(title.Id, CancellationToken.None);

        var dto = Assert.IsType<MediaTitleDetailDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(title.Id, dto.Id);
        Assert.Equal("One Piece", dto.CanonicalTitle);
        Assert.Equal(["ワンピース", "Wan Pīsu"], dto.Synonyms);
        Assert.Empty(fixture.Db.MediaLibraryEntries);
    }

    [Fact]
    public async Task GetViewerState_ReturnsJsonNullWhenTitleIsNotInUsersLibrary()
    {
        await using var fixture = await Fixture.CreateAsync();
        var title = fixture.MakeTitle("Untracked");
        fixture.Db.Add(title);
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Titles.GetViewerState(title.Id, CancellationToken.None);

        var json = Assert.IsType<JsonResult>(result.Result);
        Assert.Equal(StatusCodes.Status200OK, json.StatusCode);
        Assert.Null(json.Value);
    }

    [Fact]
    public async Task GetViewerState_ReturnsJsonNullForAnonymousVisitor()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Titles.ControllerContext.HttpContext.User = new ClaimsPrincipal();

        var result = await fixture.Titles.GetViewerState(Guid.NewGuid(), CancellationToken.None);

        var json = Assert.IsType<JsonResult>(result.Result);
        Assert.Equal(StatusCodes.Status200OK, json.StatusCode);
        Assert.Null(json.Value);
    }

    [Fact]
    public async Task LibraryAndViewerState_UseCanonicalMediaTitleId()
    {
        await using var fixture = await Fixture.CreateAsync();
        var title = fixture.MakeTitle("Tracked");
        var entry = new MediaLibraryEntry
        {
            Id = Guid.NewGuid(),
            UserId = fixture.UserId,
            MediaTitleId = title.Id,
            Status = MediaLibraryStatuses.Current,
            ProgressEpisodes = 3,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        fixture.Db.AddRange(title, entry);
        await fixture.Db.SaveChangesAsync();

        var viewerResult = await fixture.Titles.GetViewerState(title.Id, CancellationToken.None);
        var viewer = Assert.IsType<MediaViewerStateDto>(Assert.IsType<JsonResult>(viewerResult.Result).Value);
        var libraryResult = await fixture.Library.GetLibrary(
            null, null, null, null, null, null, cancellationToken: CancellationToken.None);
        var page = Assert.IsType<MediaLibraryPageDto>(Assert.IsType<OkObjectResult>(libraryResult.Result).Value);

        Assert.Equal(entry.Id, viewer.Id);
        Assert.Equal(title.Id, viewer.MediaTitleId);
        Assert.Equal(title.Id, Assert.Single(page.Items).MediaTitleId);
    }

    [Fact]
    public async Task GetLibrary_ForwardsCollectionAndFormatFilters()
    {
        await using var fixture = await Fixture.CreateAsync();
        var book = fixture.MakeTitle("Book");
        book.MediaKind = MediaKinds.Manga;
        book.Format = "NOVEL";
        var manga = fixture.MakeTitle("Manga");
        manga.MediaKind = MediaKinds.Manga;
        manga.Format = "MANGA";
        var animeNovel = fixture.MakeTitle("Anime novel");
        animeNovel.Format = "NOVEL";
        fixture.Db.AddRange(book, manga, animeNovel);
        foreach (var title in new[] { book, manga, animeNovel })
        {
            fixture.Db.Add(new MediaLibraryEntry
            {
                Id = Guid.NewGuid(),
                UserId = fixture.UserId,
                MediaTitleId = title.Id,
                Status = MediaLibraryStatuses.Current,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Library.GetLibrary(
            null, null, null, null, null, null,
            collection: "books", format: "novel", cancellationToken: CancellationToken.None);
        var page = Assert.IsType<MediaLibraryPageDto>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Equal(1, page.TotalCount);
        Assert.Equal(book.Id, Assert.Single(page.Items).MediaTitleId);
        Assert.Equal("NOVEL", page.Items[0].Format);
    }

    [Fact]
    public async Task AddToLibrary_CreatesOnlyViewerStateWithoutProviderBinding()
    {
        await using var fixture = await Fixture.CreateAsync();
        var title = fixture.MakeTitle("Local tracking");
        fixture.Db.Add(title);
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.Titles.AddToLibrary(
            title.Id,
            new MediaViewerStateCreateDto { Status = MediaLibraryStatuses.Planned },
            CancellationToken.None);

        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        var state = Assert.IsType<MediaViewerStateDto>(created.Value);
        Assert.Equal(title.Id, state.MediaTitleId);
        Assert.Equal(MediaLibraryStatuses.Planned, state.Status);
        Assert.Equal(0, state.ProgressEpisodes);
        Assert.Empty(state.ProviderBindings);
        Assert.Empty(fixture.Db.MediaLibraryProviderBindings);
    }

    [Fact]
    public async Task AddToLibrary_PublishesLibraryInvalidation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var title = fixture.MakeTitle("Notify other tabs");
        fixture.Db.Add(title);
        await fixture.Db.SaveChangesAsync();
        var reader = fixture.EventHub.Subscribe(fixture.UserId, out var subscriptionId);

        try
        {
            await fixture.Titles.AddToLibrary(
                title.Id,
                new MediaViewerStateCreateDto { Status = MediaLibraryStatuses.Planned },
                CancellationToken.None);

            Assert.True(reader.TryRead(out var libraryEvent));
            Assert.NotNull(libraryEvent);
        }
        finally
        {
            fixture.EventHub.Unsubscribe(fixture.UserId, subscriptionId);
        }
    }

    [Fact]
    public async Task LibraryEventStream_StartsWithCatchupAndCleansUpAfterCancellation()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        await using var stream = fixture.Library
            .ReadEvents(fixture.UserId, cancellation.Token)
            .GetAsyncEnumerator();

        Assert.True(await stream.MoveNextAsync());
        Assert.Equal("library-changed", stream.Current.EventType);
        Assert.NotNull(stream.Current.Data);
        Assert.Equal(1, fixture.EventHub.GetSubscriberCount(fixture.UserId));

        var pendingMove = stream.MoveNextAsync().AsTask();
        await Task.Yield();
        cancellation.Cancel();

        Assert.False(await pendingMove);
        Assert.Equal(0, fixture.EventHub.GetSubscriberCount(fixture.UserId));
    }

    [Fact]
    public async Task AddToLibrary_IsIdempotentForUserAndTitle()
    {
        await using var fixture = await Fixture.CreateAsync();
        var title = fixture.MakeTitle("One state");
        fixture.Db.Add(title);
        await fixture.Db.SaveChangesAsync();
        var request = new MediaViewerStateCreateDto { Status = MediaLibraryStatuses.Current };

        await fixture.Titles.AddToLibrary(title.Id, request, CancellationToken.None);
        var second = await fixture.Titles.AddToLibrary(title.Id, request, CancellationToken.None);

        Assert.IsType<OkObjectResult>(second.Result);
        Assert.Equal(1, await fixture.Db.MediaLibraryEntries.CountAsync());
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Fixture(SqliteConnection connection, ApplicationDbContext db, UserManager<User> manager, int userId)
        {
            _connection = connection;
            Db = db;
            UserId = userId;
            EventHub = new MediaLibraryEventHub();
            var query = new MediaLibraryQueryService(db);
            Library = new MediaLibraryController(query, EventHub, manager);
            Titles = new MediaTitlesController(
                db,
                query,
                new MediaEpisodeIdentityService(
                    db,
                    new MediaProviderSeasonMappingService(
                        db,
                        NullLogger<MediaProviderSeasonMappingService>.Instance),
                    NullLogger<MediaEpisodeIdentityService>.Instance),
                new MediaLibraryLinkService(db, NullLogger<MediaLibraryLinkService>.Instance),
                EventHub,
                manager);
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "Test"));
            Library.ControllerContext = new() { HttpContext = new DefaultHttpContext { User = principal } };
            Titles.ControllerContext = new() { HttpContext = new DefaultHttpContext { User = principal } };
        }

        public ApplicationDbContext Db { get; }
        public MediaLibraryController Library { get; }
        public MediaTitlesController Titles { get; }
        public MediaLibraryEventHub EventHub { get; }
        public int UserId { get; }

        public static async Task<Fixture> CreateAsync()
        {
            const int userId = 501;
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection).Options);
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(TestUserFactory.Create(userId, "media-api@example.test"));
            await db.SaveChangesAsync();
            return new Fixture(connection, db, CreateUserManager(db), userId);
        }

        public MediaTitle MakeTitle(string name) => new()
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

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private static UserManager<User> CreateUserManager(ApplicationDbContext db)
    {
        var store = new UserStore<User, IdentityRole<int>, ApplicationDbContext, int>(db);
        return new UserManager<User>(
            store,
            Options.Create(new IdentityOptions()),
            new PasswordHasher<User>(),
            [],
            [],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<UserManager<User>>.Instance);
    }
}
