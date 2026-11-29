using System.Text.Json;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SimklJsonTests
{
    [Fact]
    public void SearchMapping_PreservesCrossProviderIdsWithoutDetailLookup()
    {
        using var json = JsonDocument.Parse("""{"title":"Example","title_en":"Example","title_romaji":"Example JP","anime_type":"tv","year":2026,"ids":{"simkl":3103152,"mal":"1234","anilist":"211778"},"all_titles":["Example","Alias"]}""");
        var result = SimklJson.MapSearchResult(json.RootElement, MediaKinds.Anime)!;

        Assert.Equal("anime:3103152", result.ProviderMediaId);
        Assert.Equal("tv", result.Format);
        Assert.Equal("https://simkl.com/anime/3103152/", result.ExternalUrl);
        Assert.Contains(result.CrossReferences, x => x.ProviderId == "anilist" && x.ProviderMediaId == "211778");
        Assert.Contains(result.CrossReferences, x => x.ProviderId == "myanimelist" && x.ProviderMediaId == "anime:1234");
        Assert.Contains("Alias", result.Synonyms);
    }

    [Fact]
    public void LibraryMapping_PreservesSkippedEpisodeAndSpecial()
    {
        using var json = JsonDocument.Parse("""
            {"shows":[{"status":"watching","watched_episodes_count":4,"total_episodes_count":20,
              "user_rating":8,"show":{"title":"Example","year":2020,"ids":{"simkl":123,"imdb":"tt1234567"}},
              "seasons":[{"number":0,"episodes":[{"number":1}]},
                         {"number":1,"episodes":[{"number":1},{"number":2}]},
                         {"number":2,"episodes":[{"number":3}]}]}]}
            """);
        var item = Assert.Single(SimklJson.MapLibraryItems(json.RootElement));
        Assert.Equal("tv:123", item.ProviderMediaId);
        Assert.Equal(MediaKinds.Series, item.MediaKind);
        Assert.Contains(item.CrossReferences, reference => reference.ProviderId == "imdb" && reference.ProviderMediaId == "tt1234567");
        Assert.Equal(80m, item.Score);
        Assert.Contains(item.WatchedEpisodes!, x => x.SeasonNumber == 0 && x.EpisodeNumber == 1);
        Assert.Contains(item.WatchedEpisodes!, x => x.SeasonNumber == 2 && x.EpisodeNumber == 3);
        Assert.Equal(0, item.ProgressEpisodes); // TV prefix awaits the complete episode catalog.
        Assert.True(item.HasNonContiguousProgress);
    }

    [Fact]
    public void CatalogComputesContiguousPrefixWithoutFillingGap()
    {
        using var json = JsonDocument.Parse("""
            {"shows":[{"status":"watching","watched_episodes_count":3,
              "show":{"title":"Example","ids":{"simkl":123}},
              "seasons":[{"number":1,"episodes":[{"number":1},{"number":2}]},
                         {"number":2,"episodes":[{"number":2}]}]}]}
            """);
        using var catalog = JsonDocument.Parse("""
            [{"season":1,"episode":1},{"season":1,"episode":2},
             {"season":2,"episode":1},{"season":2,"episode":2}]
            """);
        var item = Assert.Single(SimklJson.MapLibraryItems(json.RootElement));
        SimklJson.ApplyCatalog(item, SimklJson.MapEpisodeCatalog(catalog.RootElement, "tv"));
        Assert.Equal(2, item.ProgressEpisodes);
        Assert.True(item.HasNonContiguousProgress);
        Assert.Equal(3, item.WatchedEpisodes!.Count);
    }

    [Fact]
    public void CatalogPreservesEvidenceOfIncompleteHistoryEvenWhenListedEpisodesAreContiguous()
    {
        using var json = JsonDocument.Parse("""
            {"shows":[{"status":"watching","watched_episodes_count":2,
              "show":{"title":"Example","ids":{"simkl":123}},
              "seasons":[{"number":1,"episodes":[{"number":1}]}]}]}
            """);
        var item = Assert.Single(SimklJson.MapLibraryItems(json.RootElement));
        SimklJson.ApplyCatalog(item, [new() { SeasonNumber = 1, EpisodeNumber = 1 }]);

        Assert.Equal(1, item.ProgressEpisodes);
        Assert.True(item.HasIncompleteSimklWatchHistory);
        Assert.True(item.HasNonContiguousProgress);
    }

    [Fact]
    public void CatalogSeparatesSpecialsWithoutInventingOverallNumbers()
    {
        using var catalog = JsonDocument.Parse("""
            [{"season":1,"episode":1,"title":"Pilot"},
             {"type":"special","episode":2,"title":"Behind the Scenes"},
             {"season":0,"episode":1,"title":"Holiday Special"},
             {"season":2,"episode":1,"title":"Return"}]
            """);

        var result = SimklJson.MapEpisodeCatalogSnapshot(catalog.RootElement, "tv");

        Assert.Equal([(1, 1), (2, 1)], result.RegularEpisodes.Select(item => (item.SeasonNumber, item.EpisodeNumber)));
        Assert.Equal([1, 2], result.Specials.Select(item => item.EpisodeNumber));
        Assert.Equal(["Holiday Special", "Behind the Scenes"], result.Specials.Select(item => item.Title));
        Assert.All(result.Specials, item => Assert.Equal(0, item.SeasonNumber));
    }

    [Fact]
    public void EpisodeEnvelopeAddressesExactSeasonAndEpisode()
    {
        var payload = JsonSerializer.Serialize(SimklJson.EpisodeEnvelope(new SimklIdentity("tv", 123),
            [new MediaProviderWatchedEpisode { SeasonNumber = 2, EpisodeNumber = 3 }]));
        Assert.Contains("\"shows\"", payload);
        Assert.Contains("\"number\":2", payload);
        Assert.Contains("\"number\":3", payload);
        Assert.DoesNotContain("\"number\":1", payload);
    }

    [Fact]
    public void AnimeLibraryUsesShowObjectAndWritesFlatEpisodesToShowsBucket()
    {
        using var json = JsonDocument.Parse("""
            {"anime":[{"status":"watching","watched_episodes_count":2,
              "show":{"title":"Anime","ids":{"simkl":456,"mal":"12","anilist":"34"}},
              "seasons":[{"number":1,"episodes":[{"number":1},{"number":3}]}]}]}
            """);
        var item = Assert.Single(SimklJson.MapLibraryItems(json.RootElement));
        Assert.Equal("anime:456", item.ProviderMediaId);
        Assert.Equal(1, item.ProgressEpisodes);
        Assert.True(item.HasNonContiguousProgress);
        Assert.Contains(item.CrossReferences, x => x.ProviderId == "myanimelist" && x.ProviderMediaId == "anime:12");
        var payload = JsonSerializer.Serialize(SimklJson.EpisodeEnvelope(new SimklIdentity("anime", 456),
            [new MediaProviderWatchedEpisode { SeasonNumber = 1, EpisodeNumber = 2 }]));
        Assert.Contains("\"shows\"", payload);
        Assert.Contains("\"episodes\":[{\"number\":2}]", payload);
        Assert.DoesNotContain("\"seasons\"", payload);
    }

    [Theory]
    [InlineData("anime", "tv", "{\"kitsu\":1,\"imdb\":\"tt0213338\"}", "series", "kitsu:1")]
    [InlineData("anime", "movie", "{\"kitsu\":2,\"imdb\":\"tt0275277\"}", "movie", "kitsu:2")]
    [InlineData("anime", "tv", "{\"kitsu\":\"bad:id\",\"imdb\":\"tt0213338\"}", "series", "tt0213338")]
    [InlineData("tv", null, "{\"imdb\":\"tt1520211\"}", "series", "tt1520211")]
    [InlineData("movie", null, "{\"imdb\":\"tt0133093\"}", "movie", "tt0133093")]
    public void DetailsMapValidatedStremioTarget(
        string type,
        string? animeType,
        string ids,
        string expectedType,
        string expectedId)
    {
        using var json = JsonDocument.Parse($$"""
            {"title":"Example","anime_type":{{JsonSerializer.Serialize(animeType)}},"ids":{{ids}}}
            """);

        var target = SimklJson.MapDetails(json.RootElement, type, 123).StremioTarget;

        Assert.NotNull(target);
        Assert.Equal(expectedType, target.Type);
        Assert.Equal(expectedId, target.Id);
    }

    [Fact]
    public void DetailsRetainKitsuAndImdbStremioTargets()
    {
        using var json = JsonDocument.Parse("""
            {"title":"Example","anime_type":"tv","ids":{"kitsu":1,"imdb":"tt0213338"}}
            """);

        var details = SimklJson.MapDetails(json.RootElement, "anime", 123);

        Assert.Equal(
            [("series", "kitsu:1"), ("series", "tt0213338")],
            details.StremioTargets.Select(target => (target.Type, target.Id)));
        Assert.Equal("kitsu:1", details.StremioTarget?.Id);
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("movie")]
    public void DetailsExposeImdbAsACatalogCrossReference(string type)
    {
        using var json = JsonDocument.Parse("""{"title":"Example","ids":{"imdb":"tt0213338"}}""");
        var reference = Assert.Single(SimklJson.MapDetails(json.RootElement, type, 123).CrossReferences);
        Assert.Equal("imdb", reference.ProviderId);
        Assert.Equal("tt0213338", reference.ProviderMediaId);
    }

    [Theory]
    [InlineData("movie", " tt0275277 ", "tt0275277")]
    [InlineData("movie", "tt0275277?autoplay=1", null)]
    [InlineData("tv", "tt0213338", null)]
    [InlineData(null, "tt0275277", null)]
    public void AnimeMappingsExposeOnlyValidatedImdbMovieCrossReferences(
        string? animeType,
        string imdbId,
        string? expectedImdbId)
    {
        using var json = JsonDocument.Parse($$"""
            {
              "anime": [{
                "show": {
                  "title": "Example",
                  "anime_type": {{JsonSerializer.Serialize(animeType)}},
                  "ids": {"simkl":123,"mal":"12","anilist":"34","imdb":{{JsonSerializer.Serialize(imdbId)}} }
                }
              }]
            }
            """);
        var media = json.RootElement.GetProperty("anime")[0].GetProperty("show");

        var item = Assert.Single(SimklJson.MapLibraryItems(json.RootElement));
        var search = SimklJson.MapSearchResult(media, MediaKinds.Anime);
        Assert.NotNull(search);
        var details = SimklJson.MapDetails(media, "anime", 123);

        foreach (var references in new[] { item.CrossReferences, search.CrossReferences, details.CrossReferences })
        {
            Assert.Contains(references, reference => reference.ProviderId == "myanimelist" && reference.ProviderMediaId == "anime:12");
            Assert.Contains(references, reference => reference.ProviderId == "anilist" && reference.ProviderMediaId == "34");
            var imdb = references.Where(reference => reference.ProviderId == "imdb");
            if (expectedImdbId is null)
            {
                Assert.Empty(imdb);
                continue;
            }

            var reference = Assert.Single(imdb);
            Assert.Equal(expectedImdbId, reference.ProviderMediaId);
            Assert.Equal($"https://www.imdb.com/title/{expectedImdbId}/", reference.ExternalUrl);
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"imdb\":\"tt123?autoplay=1\"}")]
    [InlineData("{\"imdb\":\"https://imdb.com/title/tt123\"}")]
    [InlineData("{\"kitsu\":\"1:1\",\"imdb\":\"also-bad\"}")]
    public void DetailsRejectMalformedOrMissingStremioIds(string ids)
    {
        using var json = JsonDocument.Parse($$"""
            {"title":"Example","anime_type":"tv","ids":{{ids}}}
            """);

        Assert.Null(SimklJson.MapDetails(json.RootElement, "anime", 123).StremioTarget);
        Assert.Empty(SimklJson.MapDetails(json.RootElement, "anime", 123).StremioTargets);
    }
}
