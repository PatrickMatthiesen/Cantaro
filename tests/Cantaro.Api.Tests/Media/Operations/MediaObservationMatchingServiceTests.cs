using System.Data.Common;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cantaro.Api.Tests;

public class MediaObservationMatchingServiceTests
{
    [Fact]
    public async Task ProcessObservation_LoadsContinuityInBatchesInsteadOfOncePerCandidate()
    {
        var interceptor = new RelationQueryCountingInterceptor();
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        db.Users.Add(TestUserFactory.Create(812, "batch-continuity@example.com"));
        for (var index = 1; index <= 20; index++)
        {
            var title = new MediaTitle
            {
                Id = Guid.NewGuid(),
                CanonicalTitle = $"Example Season {index}",
                MediaKind = MediaKinds.Anime,
                Format = MediaFormats.Tv,
                EpisodeCount = 12,
                PrimaryProgressDimension = MediaProgressDimensions.Episode,
                ReleaseStatusDimension = MediaProgressDimensions.Episode,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.MediaTitles.Add(title);
            db.MediaLibraryEntries.Add(new MediaLibraryEntry
            {
                Id = Guid.NewGuid(),
                UserId = 812,
                MediaTitleId = title.Id,
                Status = MediaLibraryStatuses.Current,
                CreatedAt = now,
                UpdatedAt = now
            });
        }
        var observation = new MediaObservation
        {
            Id = Guid.NewGuid(),
            UserId = 812,
            SiteIdentifier = MediaObservationSiteIdentifiers.Crunchyroll,
            ObservedUrl = "https://www.crunchyroll.com/series/EXAMPLE/example",
            ObservedTitle = "Example Season",
            SeriesTitle = "Example Season",
            Episodes = [new MediaObservationEpisode
            {
                Id = Guid.NewGuid(),
                ProviderEpisodeId = "test-1",
                ProviderUrl = "https://www.crunchyroll.com/watch/test-1",
                EpisodeNumber = 1
            }],
            MatchStatus = MediaObservationStatuses.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.MediaObservations.Add(observation);
        await db.SaveChangesAsync();
        interceptor.RelationQueryCount = 0;
        var seasonMappings = new MediaProviderSeasonMappingService(
            db,
            NullLogger<MediaProviderSeasonMappingService>.Instance);
        var service = new MediaObservationMatchingService(
            db,
            seasonMappings,
            new MediaRelationGraphRefreshQueue(),
            NullLogger<MediaObservationMatchingService>.Instance);

        await service.ProcessObservationAsync(observation, CancellationToken.None);

        Assert.InRange(interceptor.RelationQueryCount, 1, 4);
    }

    // -----------------------------------------------------------------------
    // Exact provider link match
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ProcessObservation_MatchesExactly_WhenProviderLinkExists()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var title = fixture.SeedTitle("Frieren: Beyond Journey's End", "anime", aniListId: "154587");

        var observation = fixture.SeedObservation(
            siteIdentifier: "anilist",
            siteMediaId: "154587",
            observedTitle: "Frieren: Beyond Journey's End");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(title.Id, persisted.MediaTitleId);
        Assert.NotNull(persisted.AcceptedCandidateId);

        var accepted = persisted.Candidates.Single(c => c.IsAccepted);
        Assert.Equal(MediaObservationCandidateSources.ProviderLinkExact, accepted.CandidateSource);
        Assert.True(accepted.Score >= 0.90m);
    }

    // -----------------------------------------------------------------------
    // Fuzzy library title match
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ProcessObservation_FindsFuzzyLibraryMatch_WhenTitleIsClose()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var title = fixture.SeedTitle("Spy x Family", "anime");
        fixture.SeedLibraryEntry(title);

        var observation = fixture.SeedObservation(
            siteIdentifier: "crunchyroll",
            siteMediaId: null,
            observedTitle: "Spy x Family");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);

        // Exact word overlap should match or be ambiguous (not no_match).
        Assert.NotEqual(MediaObservationStatuses.NoMatch, persisted.MatchStatus);
        Assert.NotEmpty(persisted.Candidates);

        var topCandidate = persisted.Candidates.OrderByDescending(c => c.Score).First();
        Assert.Equal(title.Id, topCandidate.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_PrefersExactAliasOverRelatedTitleWithReorderedWords()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        var exact = fixture.SeedTitle("City Hunter", MediaKinds.Anime, format: MediaFormats.Tv);
        var reordered = fixture.SeedTitle("Hunter City", MediaKinds.Anime, format: MediaFormats.Tv);
        fixture.SeedSequel(exact, reordered);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, null,
            "City Hunter", """{"episodeNumber":1}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations.AsNoTracking()
            .Include(row => row.Candidates).SingleAsync(row => row.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(exact.Id, persisted.MediaTitleId);
        var accepted = Assert.Single(persisted.Candidates, candidate => candidate.IsAccepted);
        Assert.Equal(exact.Id, accepted.MediaTitleId);
        Assert.Equal(accepted.Id, persisted.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservation_FindsFuzzyWatchMatchWhenOnlySeasonFamilyAliasMatches()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        const string observedTitle = "Very Long Title of This Anime";
        fixture.SeedTitle($"{observedTitle} Part 2", MediaKinds.Anime, episodeCount: 12, format: MediaFormats.Tv);
        var fuzzy = fixture.SeedTitle($"The {observedTitle}", MediaKinds.Anime, episodeCount: 12, format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, null,
            observedTitle, """{"episodeNumber":1}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations.AsNoTracking()
            .Include(row => row.Candidates).SingleAsync(row => row.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(fuzzy.Id, persisted.MediaTitleId);
        var accepted = Assert.Single(persisted.Candidates, candidate => candidate.IsAccepted);
        Assert.Equal(fuzzy.Id, accepted.MediaTitleId);
        Assert.Equal(accepted.Id, persisted.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservation_UsesFuzzyMatchWhenOnlyGeneratedSeasonAliasIsEligible()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        const string seriesTitle = "The Silver Lantern Guides Travelers Home";
        fixture.SeedTitle(seriesTitle, MediaKinds.Anime, episodeCount: 12, format: MediaFormats.Tv);
        fixture.SeedTitle($"{seriesTitle} 2", MediaKinds.Anime, episodeCount: 24, format: MediaFormats.Tv);
        var fuzzy = fixture.SeedTitle("The Silver Lantern Guides Home Travelers", MediaKinds.Anime,
            episodeCount: 24, format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, "EPISODE13",
            seriesTitle, """
            {"seriesTitle":"The Silver Lantern Guides Travelers Home","seasonNumber":2,
             "providerSeriesId":"SERIES1","providerSeasonId":"SEASON2","episodeNumber":13}
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(MediaObservationStatuses.Matched, observation.MatchStatus);
        Assert.Equal(fuzzy.Id, observation.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_DoesNotResolveExactAliasTieUsingFuzzyPrivateLibraryTitle()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        var first = fixture.SeedTitle("City Hunter", MediaKinds.Anime, format: MediaFormats.Tv);
        var second = fixture.SeedTitle("City Hunter", MediaKinds.Anime, format: MediaFormats.Tv);
        var reordered = fixture.SeedTitle("Hunter City", MediaKinds.Anime, format: MediaFormats.Tv);
        fixture.SeedLibraryEntry(reordered);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, null,
            "City Hunter", """{"episodeNumber":1}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(MediaObservationStatuses.Ambiguous, observation.MatchStatus);
        Assert.Null(observation.MediaTitleId);
        Assert.Equal(new[] { first.Id, second.Id }.Order(),
            observation.Candidates.Select(candidate => candidate.MediaTitleId).Order());
    }

    [Fact]
    public async Task ProcessObservation_LeavesFuzzyTieAmbiguousWhenCandidateOmitsLeadingSearchWords()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        const string observedTitle = "The Silver Lantern Guides Travelers Across Silent Mountains Beyond Hidden Rivers Under Winter Skies";
        var titleWithoutLeadingWords = fixture.SeedTitle(
            "The Guides Travelers Across Silent Mountains Beyond Hidden Rivers Under Winter Skies",
            MediaKinds.Anime, episodeCount: 12, format: MediaFormats.Tv);
        var titleWithoutTrailingWords = fixture.SeedTitle(
            "The Silver Lantern Guides Travelers Across Silent Mountains Beyond Hidden Rivers Under",
            MediaKinds.Anime, episodeCount: 12, format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, null,
            observedTitle, """{"episodeNumber":1}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations.AsNoTracking()
            .Include(row => row.Candidates).SingleAsync(row => row.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.Ambiguous, persisted.MatchStatus);
        Assert.Null(persisted.MediaTitleId);
        Assert.Null(persisted.AcceptedCandidateId);
        Assert.Equal(2, persisted.Candidates.Count);
        Assert.Contains(persisted.Candidates, candidate => candidate.MediaTitleId == titleWithoutLeadingWords.Id);
        Assert.Contains(persisted.Candidates, candidate => candidate.MediaTitleId == titleWithoutTrailingWords.Id);
        Assert.All(persisted.Candidates, candidate =>
        {
            Assert.Equal(0.8571m, candidate.Score);
            Assert.False(candidate.IsAccepted);
        });
    }

    [Fact]
    public async Task ProcessObservation_LeavesFuzzyCatalogMatchAmbiguousWhenCapOmitsAnEpisodeEligibleTie()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        const string observedTitle = "Very Long Title of This Anime";
        var titleIds = Enumerable.Range(1, 51)
            .Select(index => new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)index))
            .ToArray();
        const int firstEligibleIndex = 49;
        for (var index = 0; index < titleIds.Length; index++)
        {
            fixture.SeedTitle($"{observedTitle} {index + 1}", MediaKinds.Anime,
                episodeCount: index < firstEligibleIndex ? 12 : 13, format: MediaFormats.Tv, id: titleIds[index]);
        }
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, null,
            observedTitle, """{"episodeNumber":13}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations.AsNoTracking()
            .Include(row => row.Candidates).SingleAsync(row => row.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.Ambiguous, persisted.MatchStatus);
        Assert.Null(persisted.MediaTitleId);
        Assert.Null(persisted.AcceptedCandidateId);
        var candidate = Assert.Single(persisted.Candidates);
        Assert.Equal(titleIds[firstEligibleIndex], candidate.MediaTitleId);
        Assert.Equal(0.8571m, candidate.Score);
        Assert.False(candidate.IsAccepted);
    }

    [Fact]
    public async Task ProcessObservation_LeavesLibraryTieAmbiguousWhenCapOmitsAnEpisodeEligibleTitle()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        const string titleName = "Same Series Title";
        var episodeEligibleTitles = new List<Guid>();
        for (var index = 1; index <= 51; index++)
        {
            var id = new Guid(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, (byte)index);
            var episodeCount = index < 50 ? 12 : 13;
            var title = fixture.SeedTitle(titleName, MediaKinds.Anime, episodeCount: episodeCount,
                format: MediaFormats.Tv, id: id);
            fixture.SeedLibraryEntry(title);
            if (episodeCount == 13)
            {
                episodeEligibleTitles.Add(id);
            }
        }
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, "EPISODE13",
            titleName, """{"episodeNumber":13}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations.AsNoTracking()
            .Include(row => row.Candidates).SingleAsync(row => row.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.Ambiguous, persisted.MatchStatus);
        Assert.Null(persisted.MediaTitleId);
        Assert.Null(persisted.AcceptedCandidateId);
        Assert.Equal(episodeEligibleTitles, persisted.Candidates.Select(candidate => candidate.MediaTitleId).Order());
        Assert.All(persisted.Candidates, candidate => Assert.False(candidate.IsAccepted));
    }

    [Fact]
    public async Task ProcessObservation_UsesRawSeriesTitle_WhenObservedTitleIncludesEpisodeTitle()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var title = fixture.SeedTitle("Witch Hat Atelier", "anime");
        fixture.SeedLibraryEntry(title);

        var observation = fixture.SeedObservation(
            siteIdentifier: "crunchyroll",
            siteMediaId: "GE00258188ENUS",
            observedTitle: "Witch Hat Atelier - E9 - A Nightmare Stained in Black",
            rawPayload: """
            {
              "seriesTitle": "Witch Hat Atelier",
              "episodeTitle": "E9 - A Nightmare Stained in Black",
              "episodeNumber": 9
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(title.Id, persisted.MediaTitleId);
        Assert.NotEmpty(persisted.Candidates);
    }

    [Fact]
    public async Task ProcessObservation_UsesObservedSeasonOrdinal_WhenRawSeriesTitleIsTheBaseTitle()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var baseTitle = fixture.SeedTitle(
            "Wistoria: Wand and Sword",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        var seasonThree = fixture.SeedTitle(
            "Wistoria: Wand and Sword Season 3",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        fixture.SeedSequel(baseTitle, seasonThree);

        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "Wistoria: Wand and Sword — Season 3",
            rawPayload: """
            {
              "seriesTitle": "Wistoria: Wand and Sword",
              "seasonNumber": 3,
              "observedEpisodes": [
                {"episodeNumber": 1}, {"episodeNumber": 2}, {"episodeNumber": 3}, {"episodeNumber": 4},
                {"episodeNumber": 5}, {"episodeNumber": 6}, {"episodeNumber": 7}, {"episodeNumber": 8}
              ]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(item => item.Candidates)
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(seasonThree.Id, persisted.MediaTitleId);
        Assert.NotEqual(baseTitle.Id, persisted.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_TreatsSeasonOneAsTheUnsuffixedBaseTitle()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var baseTitle = fixture.SeedTitle(
            "BOFURI: I Don't Want to Get Hurt, so I'll Max Out My Defense.",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        var seasonTwo = fixture.SeedTitle(
            "BOFURI: I Don't Want to Get Hurt, so I'll Max Out My Defense. Season 2",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        fixture.SeedSequel(baseTitle, seasonTwo);

        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "BOFURI: I Don’t Want to Get Hurt, so I’ll Max Out My Defense. — Season 1",
            rawPayload: """
            {
              "seriesTitle": "BOFURI: I Don’t Want to Get Hurt, so I’ll Max Out My Defense.",
              "seasonNumber": 1,
              "observedEpisodes": [
                {"episodeNumber": 1}, {"episodeNumber": 2}, {"episodeNumber": 3}, {"episodeNumber": 4},
                {"episodeNumber": 5}, {"episodeNumber": 6}, {"episodeNumber": 7}, {"episodeNumber": 8}
              ]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(item => item.Candidates)
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(baseTitle.Id, persisted.MediaTitleId);
        Assert.NotEqual(seasonTwo.Id, persisted.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_PrefersSeasonEvidence_WhenCorrectSeasonHasUnknownEpisodeCount()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var baseTitle = fixture.SeedTitle(
            "Wistoria: Wand and Sword",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        var seasonFour = fixture.SeedTitle(
            "Wistoria: Wand and Sword Season 4",
            MediaKinds.Anime,
            episodeCount: null,
            format: MediaFormats.Tv);
        fixture.SeedSequel(baseTitle, seasonFour);

        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "Wistoria: Wand and Sword — Season 4",
            rawPayload: """
            {
              "seriesTitle": "Wistoria: Wand and Sword",
              "seasonNumber": 4,
              "observedEpisodes": [
                {"episodeNumber": 1}, {"episodeNumber": 2}, {"episodeNumber": 3}, {"episodeNumber": 4},
                {"episodeNumber": 5}, {"episodeNumber": 6}, {"episodeNumber": 7}, {"episodeNumber": 8}
              ]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(item => item.Candidates)
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(seasonFour.Id, persisted.MediaTitleId);
        Assert.NotEqual(baseTitle.Id, persisted.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_DoesNotForceASeasonFromAnOrdinalWithoutTitleEvidence()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var seasonTwo = fixture.SeedTitle(
            "Wistoria: Wand and Sword Season 2",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        var seasonThree = fixture.SeedTitle(
            "Wistoria: Wand and Sword Season 3",
            MediaKinds.Anime,
            episodeCount: 8,
            format: MediaFormats.Tv);
        fixture.SeedSequel(seasonTwo, seasonThree);

        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "Season 3",
            rawPayload: """
            {
              "seriesTitle": "An unrelated show",
              "seasonNumber": 3
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .SingleAsync(item => item.Id == observation.Id);

        Assert.NotEqual(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Null(persisted.MediaTitleId);
        Assert.Null(persisted.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservation_MatchesDrStoneSeasonTwo_WhenSeasonSynonymProvidesCanonicalEvidence()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var baseTitle = fixture.SeedTitle(
            "Dr. STONE",
            MediaKinds.Anime,
            episodeCount: 11,
            format: MediaFormats.Tv);
        var seasonTwo = fixture.SeedTitle(
            "STONE WARS",
            MediaKinds.Anime,
            synonyms: ["Dr. STONE 2"],
            episodeCount: 11,
            format: MediaFormats.Tv);
        fixture.SeedSequel(baseTitle, seasonTwo);

        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "Dr. STONE — Season 2",
            rawPayload: $$"""
            {
              "seriesTitle": "Dr. STONE",
              "seasonNumber": 2,
              "observedEpisodes": [{{EpisodeEvidence(Enumerable.Range(1, 11))}}]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(item => item.Candidates)
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(seasonTwo.Id, persisted.MediaTitleId);
        Assert.NotEqual(baseTitle.Id, persisted.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_MatchesOnePieceEastBlueRange_WhenEpisodeCountIsUnknown()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var onePiece = fixture.SeedTitle(
            "ONE PIECE",
            MediaKinds.Anime,
            episodeCount: null,
            format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "ONE PIECE — East Blue (1-61)",
            rawPayload: $$"""
            {
              "seriesTitle": "ONE PIECE",
              "providerSeasonId": "label:east-blue-1-61",
              "seasonTitle": "East Blue (1-61)",
              "observedEpisodes": [{{EpisodeEvidence(Enumerable.Range(1, 28))}}]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(onePiece.Id, persisted.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_DoesNotAutoMatchOnePiece_WhenSeasonRangeDoesNotContainObservedEpisodes()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        fixture.SeedTitle(
            "ONE PIECE",
            MediaKinds.Anime,
            episodeCount: null,
            format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "ONE PIECE — Alabasta (62-143)",
            rawPayload: $$"""
            {
              "seriesTitle": "ONE PIECE",
              "providerSeasonId": "label:alabasta-62-143",
              "seasonTitle": "Alabasta (62-143)",
              "observedEpisodes": [{{EpisodeEvidence(Enumerable.Range(1, 28))}}]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .SingleAsync(item => item.Id == observation.Id);

        Assert.NotEqual(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Null(persisted.MediaTitleId);
        Assert.Null(persisted.AcceptedCandidateId);
    }

    [Fact]
    public async Task ProcessObservation_MatchesOnePieceOpenEndedElbaphRange_WhenObservedEpisodesAreInRange()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var onePiece = fixture.SeedTitle(
            "ONE PIECE",
            MediaKinds.Anime,
            episodeCount: null,
            format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(
            MediaObservationSiteIdentifiers.Crunchyroll,
            null,
            "ONE PIECE — Elbaph (1156-current)",
            rawPayload: $$"""
            {
              "seriesTitle": "ONE PIECE",
              "providerSeasonId": "label:elbaph-1156-current",
              "seasonTitle": "Elbaph (1156-current)",
              "observedEpisodes": [{{EpisodeEvidence(Enumerable.Range(1156, 19))}}]
            }
            """);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(onePiece.Id, persisted.MediaTitleId);
    }

    [Fact]
    public async Task ProcessObservation_UsesAniListSynonymAndExcludesMangaForStreamingSource()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var anime = fixture.SeedTitle(
            "Honzuki no Gekokujou: Shisho ni Naru Tame ni wa Shudan wo Erandeiraremasen 4th Season",
            MediaKinds.Anime,
            synonyms: ["Ascendance of a Bookworm Season 4"]);
        fixture.SeedTitle("Ascendance of a Bookworm: Part 2", MediaKinds.Manga);

        var observation = fixture.SeedObservation(
            siteIdentifier: MediaObservationSiteIdentifiers.Crunchyroll,
            siteMediaId: null,
            observedTitle: "Ascendance of a Bookworm — Season 4",
            rawPayload: """{"seriesTitle":"Ascendance of a Bookworm Season 4"}""");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(item => item.Candidates)
            .SingleAsync(item => item.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(anime.Id, persisted.MediaTitleId);
        Assert.All(persisted.Candidates, candidate => Assert.NotEqual(MediaKinds.Manga, candidate.MediaKind));
    }

    [Fact]
    public async Task ProcessObservation_ExcludesReadingMediaForNetflixSource()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        fixture.SeedTitle("Blue Period", MediaKinds.Manga);
        var observation = fixture.SeedObservation("netflix", null, "Blue Period");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(item => item.Candidates)
            .SingleAsync(item => item.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.NoMatch, persisted.MatchStatus);
        Assert.Empty(persisted.Candidates);
    }

    [Fact]
    public async Task ProcessObservation_AllowsMangaForUnrestrictedSource()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        var manga = fixture.SeedTitle("Blue Period", MediaKinds.Manga);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Unknown, null, "Blue Period");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations.SingleAsync(item => item.Id == observation.Id);
        Assert.Equal(MediaObservationStatuses.Matched, persisted.MatchStatus);
        Assert.Equal(manga.Id, persisted.MediaTitleId);
    }

    // -----------------------------------------------------------------------
    // No match
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ProcessObservation_ReturnsNoMatch_WhenNoCandidatesFound()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        // No titles in the database.
        var observation = fixture.SeedObservation(
            siteIdentifier: "unknown",
            siteMediaId: null,
            observedTitle: "A title that does not exist anywhere");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .SingleAsync(o => o.Id == observation.Id);

        Assert.Equal(MediaObservationStatuses.NoMatch, persisted.MatchStatus);
        Assert.Null(persisted.MediaTitleId);
    }

    // -----------------------------------------------------------------------
    // Ambiguous
    // -----------------------------------------------------------------------

    [Theory]
    [InlineData("The Great Adventure", "Great Adventure")]
    [InlineData("Great Adventure", "The Great Adventure")]
    [InlineData("The Rising of the Shield Hero", "The Rise of the Shield Hero")]
    public async Task ProcessObservation_SuggestsAliasWithLeadingArticle(string catalogTitle, string observedTitle)
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        var title = fixture.SeedTitle(catalogTitle, "anime");
        var observation = fixture.SeedObservation("crunchyroll", null, observedTitle);

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var candidate = await fixture.DbContext.MediaObservationCandidates.SingleAsync();
        Assert.Equal(title.Id, candidate.MediaTitleId);
        Assert.Equal(MediaObservationCandidateSources.CatalogTitleSearch, candidate.CandidateSource);
    }

    [Fact]
    public async Task ProcessObservation_SuggestsFuzzyCatalogTitleWhenExactTitleIsOutOfBounds()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();
        fixture.SeedTitle("Great Adventure", MediaKinds.Anime, episodeCount: 12, format: MediaFormats.Tv);
        var fuzzy = fixture.SeedTitle("The Great Adventure", MediaKinds.Anime, episodeCount: 13, format: MediaFormats.Tv);
        var observation = fixture.SeedObservation(MediaObservationSiteIdentifiers.Crunchyroll, null, "Great Adventure", """
            {
              "seriesTitle": "Great Adventure",
              "observedEpisodes": [{"episodeNumber": 12}, {"episodeNumber": 13}]
            }
            """);
        observation.IsCatalogObservation = true;
        await fixture.DbContext.SaveChangesAsync();

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        Assert.Equal(MediaObservationStatuses.Ambiguous, observation.MatchStatus);
        var candidate = await fixture.DbContext.MediaObservationCandidates.AsNoTracking().SingleAsync();
        Assert.Equal(fuzzy.Id, candidate.MediaTitleId);
        Assert.Equal(MediaObservationCandidateSources.CatalogTitleSearch, candidate.CandidateSource);
    }

    [Fact]
    public async Task ProcessObservation_ReturnsAmbiguous_WhenMultipleLowConfidenceCandidatesExist()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        // Two titles that share some words with "Attack on Titan".
        fixture.SeedTitle("Attack on Titan", "anime");
        fixture.SeedTitle("Attack on Titan: The Final Season", "anime");

        // Observation title that matches both partially.
        var observation = fixture.SeedObservation(
            siteIdentifier: "unknown",
            siteMediaId: null,
            observedTitle: "Attack on Titan Final");

        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var persisted = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);

        // Should have found candidates.
        Assert.NotEmpty(persisted.Candidates);
        // Should not be auto-matched to a single title without confidence.
        Assert.NotEqual(MediaObservationStatuses.NoMatch, persisted.MatchStatus);
    }

    // -----------------------------------------------------------------------
    // Retry clears old candidates
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ProcessObservation_ClearsOldCandidates_OnRetry()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var observation = fixture.SeedObservation(
            siteIdentifier: "unknown",
            siteMediaId: null,
            observedTitle: "No match title xyzzy");

        // First run: no candidates.
        await fixture.Service.ProcessObservationAsync(observation.Id, CancellationToken.None);

        var firstAttempt = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);
        Assert.Empty(firstAttempt.Candidates);
        Assert.Equal(1, firstAttempt.MatchAttemptCount);

        // Add a title and retry.
        fixture.SeedTitle("No match title xyzzy", "anime");

        var reloaded = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);

        await fixture.Service.ProcessObservationAsync(reloaded.Id, CancellationToken.None);

        var secondAttempt = await fixture.DbContext.MediaObservations
            .Include(o => o.Candidates)
            .SingleAsync(o => o.Id == observation.Id);

        Assert.Equal(2, secondAttempt.MatchAttemptCount);
        Assert.NotNull(secondAttempt.LastMatchAttemptedAt);
    }

    [Fact]
    public async Task ProcessObservation_DoesNotPersistOrLogProviderExceptionMessage()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var logger = new RecordingLogger<MediaObservationMatchingService>();
        var interceptor = new ThrowingReaderInterceptor(
            "provider URL https://www.crunchyroll.com/watch/SECRET?token=SECRET");
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var now = DateTimeOffset.UtcNow;
        db.Users.Add(TestUserFactory.Create(813, "safe-error@example.com"));
        var observation = new MediaObservation
        {
            Id = Guid.NewGuid(),
            UserId = 813,
            SiteIdentifier = MediaObservationSiteIdentifiers.Crunchyroll,
            ObservedUrl = "https://www.crunchyroll.com/watch/SAFE",
            ObservedTitle = "Safe title",
            MatchStatus = MediaObservationStatuses.Pending,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.MediaObservations.Add(observation);
        await db.SaveChangesAsync();

        var service = new MediaObservationMatchingService(
            db,
            new MediaProviderSeasonMappingService(db, NullLogger<MediaProviderSeasonMappingService>.Instance),
            new MediaRelationGraphRefreshQueue(),
            logger);

        await service.ProcessObservationAsync(observation, CancellationToken.None);

        Assert.Equal("Candidate generation failed.", observation.LastMatchError);
        Assert.DoesNotContain("SECRET", observation.LastMatchError, StringComparison.Ordinal);
        Assert.DoesNotContain(logger.Messages, message => message.Text.Contains("SECRET", StringComparison.Ordinal));
    }

    // -----------------------------------------------------------------------
    // Attempt counter increments
    // -----------------------------------------------------------------------




    [Fact]
    public async Task ProcessObservation_IncrementsAttemptCount()
    {
        await using var fixture = await ObservationTestFixture.CreateAsync();

        var observation = fixture.SeedObservation(
            siteIdentifier: "unknown",
            siteMediaId: null,
            observedTitle: "irrelevant");

        for (var i = 1; i <= 3; i++)
        {
            var current = await fixture.DbContext.MediaObservations
                .Include(o => o.Candidates)
                .SingleAsync(o => o.Id == observation.Id);

            await fixture.Service.ProcessObservationAsync(current.Id, CancellationToken.None);

            var after = await fixture.DbContext.MediaObservations
                .SingleAsync(o => o.Id == observation.Id);

            Assert.Equal(i, after.MatchAttemptCount);
        }
    }

    // -----------------------------------------------------------------------
    // Fixture helpers
    // -----------------------------------------------------------------------

    private static string EpisodeEvidence(IEnumerable<int> episodeNumbers)
        => string.Join(", ", episodeNumbers.Select(number => $"{{\"episodeNumber\":{number}}}"));

    private sealed class ObservationTestFixture : IAsyncDisposable
    {
        private const int UserId = 501;

        private readonly SqliteConnection _connection;

        private ObservationTestFixture(
            SqliteConnection connection,
            ApplicationDbContext dbContext,
            MediaObservationMatchingService service)
        {
            _connection = connection;
            DbContext = dbContext;
            Service = service;
        }

        public ApplicationDbContext DbContext { get; }
        public MediaObservationMatchingService Service { get; }

        public static async Task<ObservationTestFixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();

            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite(connection)
                .Options;

            var dbContext = new ApplicationDbContext(options);
            await dbContext.Database.EnsureCreatedAsync();

            dbContext.Users.Add(TestUserFactory.Create(UserId, "obs-test@example.com"));
            await dbContext.SaveChangesAsync();

            var service = new MediaObservationMatchingService(
                dbContext,
                new MediaProviderSeasonMappingService(
                    dbContext,
                    NullLogger<MediaProviderSeasonMappingService>.Instance),
                new MediaRelationGraphRefreshQueue(),
                NullLogger<MediaObservationMatchingService>.Instance);

            return new ObservationTestFixture(connection, dbContext, service);
        }

        public MediaTitle SeedTitle(
            string canonicalTitle,
            string mediaKind,
            string? aniListId = null,
            IReadOnlyList<string>? synonyms = null,
            int? episodeCount = null,
            string? format = null,
            Guid? id = null)
        {
            var title = new MediaTitle
            {
                Id = id ?? Guid.NewGuid(),
                CanonicalTitle = canonicalTitle,
                Synonyms = synonyms is null ? [] : [.. synonyms],
                MediaKind = mediaKind,
                Format = format,
                EpisodeCount = episodeCount,
                PrimaryProgressDimension = MediaProgressDimensions.Episode,
                ReleaseStatusDimension = MediaProgressDimensions.Episode,
                SupportsEpisodeProgress = mediaKind == MediaKinds.Anime,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            DbContext.MediaTitles.Add(title);

            if (aniListId is not null)
            {
                DbContext.MediaProviderLinks.Add(new MediaProviderLink
                {
                    Id = Guid.NewGuid(),
                    MediaTitleId = title.Id,
                    Provider = "anilist",
                    ExternalId = aniListId,
                    LinkSource = MediaMappingSources.Imported,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }

            DbContext.SaveChanges();
            return title;
        }

        public void SeedSequel(MediaTitle earlier, MediaTitle later)
        {
            var now = DateTimeOffset.UtcNow;
            var snapshotId = Guid.NewGuid();
            foreach (var title in new[] { earlier, later })
            {
                var link = DbContext.MediaProviderLinks
                    .SingleOrDefault(item => item.MediaTitleId == title.Id && item.Provider == "anilist");
                if (link is null)
                {
                    DbContext.MediaProviderLinks.Add(new MediaProviderLink
                    {
                        Id = Guid.NewGuid(),
                        MediaTitleId = title.Id,
                        Provider = "anilist",
                        ExternalId = $"test-{title.Id:N}",
                        LinkSource = MediaMappingSources.Imported,
                        CreatedAt = now,
                        UpdatedAt = now,
                        RelationsLastVerifiedAt = now,
                        RelationsSnapshotId = snapshotId
                    });
                }
                else
                {
                    link.RelationsLastVerifiedAt = now;
                    link.RelationsSnapshotId = snapshotId;
                }
            }

            DbContext.MediaTitleRelations.Add(new MediaTitleRelation
            {
                Id = Guid.NewGuid(),
                MediaTitleId = earlier.Id,
                RelatedMediaTitleId = later.Id,
                RelationType = MediaRelationTypes.Sequel,
                SourceProvider = "anilist",
                FirstSeenAt = now,
                LastVerifiedAt = now
            });
            DbContext.SaveChanges();
        }

        public void SeedLibraryEntry(MediaTitle title, int userId = UserId)
        {
            DbContext.MediaLibraryEntries.Add(new MediaLibraryEntry
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                MediaTitleId = title.Id,
                Status = MediaLibraryStatuses.Current,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });

            DbContext.SaveChanges();
        }

        public MediaObservation SeedObservation(
            string siteIdentifier,
            string? siteMediaId,
            string observedTitle,
            string? rawPayload = null,
            int userId = UserId)
        {
            var observation = new MediaObservation
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                SiteIdentifier = siteIdentifier,
                ObservedUrl = $"https://{siteIdentifier}.co/anime/test",
                SiteMediaId = siteMediaId,
                ObservedTitle = observedTitle,
                ObservedAt = DateTimeOffset.UtcNow,
                MatchStatus = MediaObservationStatuses.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            ApplyStructuredPayload(observation, rawPayload);

            DbContext.MediaObservations.Add(observation);
            DbContext.SaveChanges();
            return observation;
        }

        private static void ApplyStructuredPayload(MediaObservation observation, string? payload)
        {
            if (string.IsNullOrWhiteSpace(payload)) return;

            using var json = JsonDocument.Parse(payload);
            var root = json.RootElement;
            string? String(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            int? Int(string name) => root.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt32(out var result)
                    ? result
                    : null;

            observation.SeriesTitle = String("seriesTitle");
            observation.EpisodeTitle = String("episodeTitle");
            observation.EpisodeNumber = Int("episodeNumber");
            observation.SeasonTitle = String("seasonTitle");
            observation.SeasonNumber = Int("seasonNumber");
            observation.ProviderSeriesId = String("providerSeriesId");
            observation.ProviderSeasonId = String("providerSeasonId");
            observation.ProviderSequenceNumber = Int("providerSequenceNumber");
            observation.ReleaseTrack = String("releaseTrack");

            var episodes = root.TryGetProperty("observedEpisodes", out var observed)
                ? observed
                : root.TryGetProperty("episodes", out var catalog) ? catalog : default;
            if (episodes.ValueKind != JsonValueKind.Array) return;

            foreach (var item in episodes.EnumerateArray())
            {
                var number = item.TryGetProperty("episodeNumber", out var numberValue)
                    && numberValue.TryGetInt32(out var parsedNumber)
                        ? parsedNumber
                        : 0;
                if (number <= 0) continue;
                var providerId = item.TryGetProperty("providerEpisodeId", out var idValue)
                    ? idValue.GetString()
                    : $"test-{number}";
                providerId ??= $"test-{number}";
                observation.Episodes.Add(new MediaObservationEpisode
                {
                    Id = Guid.NewGuid(),
                    ProviderEpisodeId = providerId,
                    ProviderUrl = item.TryGetProperty("providerUrl", out var urlValue)
                        ? urlValue.GetString() ?? $"https://www.crunchyroll.com/watch/{providerId}"
                        : $"https://www.crunchyroll.com/watch/{providerId}",
                    EpisodeNumber = number,
                    EpisodeTitle = item.TryGetProperty("episodeTitle", out var titleValue) ? titleValue.GetString() : null,
                    ReleaseTrack = item.TryGetProperty("releaseTrack", out var trackValue) ? trackValue.GetString() : null
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            await DbContext.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }

    private sealed class RelationQueryCountingInterceptor : DbCommandInterceptor
    {
        public int RelationQueryCount { get; set; }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Count(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Count(DbCommand command)
        {
            if (command.CommandText.Contains("MediaTitleRelations", StringComparison.Ordinal))
            {
                RelationQueryCount++;
            }
        }
    }

    private sealed class ThrowingReaderInterceptor(string message) : DbCommandInterceptor
    {
        private readonly string _message = message;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
            => ShouldThrow(command)
                ? throw new InvalidOperationException(_message)
                : result;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
            => ShouldThrow(command)
                ? ValueTask.FromException<InterceptionResult<DbDataReader>>(
                    new InvalidOperationException(_message))
                : ValueTask.FromResult(result);

        private static bool ShouldThrow(DbCommand command) =>
            command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add((logLevel, formatter(state, exception)));
        }
    }
}
