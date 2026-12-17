using System.Net;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cantaro.Api.Tests;

public sealed class SimklMediaProviderTests
{
    [PostgresFact]
    public async Task AccountActivityDoesNotChangeAnUnrelatedItemsRemoteTimestamp()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-21T00:00:00Z","tv_shows":{},"movies":{},"anime":{}}"""),
            "/sync/all-items/shows" or "/sync/all-items/anime" => Json("{}"),
            "/sync/all-items/movies" => Json("""
                {"movies":[{"status":"completed","last_watched_at":"2020-01-01T00:00:00Z",
                  "user_rated_at":"2021-01-01T00:00:00Z","movie":{"title":"Old film","ids":{"simkl":456}}}]}
                """),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var imported = await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        var movie = Assert.Single(imported.Items);
        Assert.Equal(DateTimeOffset.Parse("2021-01-01T00:00:00Z"), movie.LastRemoteUpdateAt);
    }

    [PostgresFact]
    public async Task UnversionedSnapshotIsRebuiltEvenWhenActivityCursorIsUnchanged()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-21T00:00:00Z","tv_shows":{},"movies":{},"anime":{}}"""),
            "/sync/all-items/shows" or "/sync/all-items/anime" => Json("{}"),
            "/sync/all-items/movies" => Json("""
                {"movies":[{"status":"completed","last_watched_at":"2020-01-01T00:00:00Z",
                  "movie":{"title":"Old film","ids":{"simkl":456}}}]}
                """),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();
        var oldSnapshot = new MediaProviderLibrarySnapshot
        {
            ConnectedServiceAccountId = account.Id,
            Cursor = """{"all":"2026-09-21T00:00:00Z","removed":{}}""",
            ItemsJson = """{"movie:456":{"providerMediaId":"movie:456","title":"Old film","mediaKind":"movie","status":"completed","primaryProgressDimension":"completion_only","releaseStatusDimension":"completion_only","lastRemoteUpdateAt":"2026-09-21T00:00:00Z"}}"""
        };
        fixture.Db.MediaProviderLibrarySnapshots.Add(oldSnapshot);
        await fixture.Db.SaveChangesAsync();

        var imported = await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);

        Assert.Equal(DateTimeOffset.Parse("2020-01-01T00:00:00Z"), Assert.Single(imported.Items).LastRemoteUpdateAt);
        Assert.Contains("/sync/all-items/movies", fixture.Handler.Paths);
        Assert.DoesNotContain("/sync/all-items", fixture.Handler.Paths);
        await fixture.Db.Entry(oldSnapshot).ReloadAsync();
        Assert.Contains("\"formatVersion\":1", oldSnapshot.Cursor);
        var callsAfterRebuild = fixture.Handler.Paths.Count;
        await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        Assert.Equal(callsAfterRebuild + 1, fixture.Handler.Paths.Count);
        Assert.Equal("/sync/activities", fixture.Handler.Paths.Last());
    }

    [PostgresFact]
    public async Task FreshSyncReadRecoversFromSameTimestampHistoryConflictWithoutUpdatingSnapshot()
    {
        var episode = 1;
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z"}"""),
            "/sync/all-items/shows" or "/sync/all-items/movies" => Json("{}"),
            "/sync/all-items/anime" => Json($$$"""
                {"anime":[{"status":"watching","updated_at":"2026-09-01T00:00:00Z",
                  "show":{"title":"Anime","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":{{{episode}}}}]}]}]}
                """),
            "/sync/history/remove" => Json("{}"),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var imported = Assert.Single((await fixture.Provider.ImportLibraryAsync(1, default)).Items);
        var original = await fixture.Db.MediaProviderLibrarySnapshots.AsNoTracking().SingleAsync();
        var request = new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = imported.ProviderMediaId,
            Status = imported.Status,
            UpdateStatus = false,
            UpdateScore = false,
            WatchedEpisodes = [],
            LastKnownRemoteUpdateAt = imported.LastRemoteUpdateAt,
            ConfirmedSimklWatchHistory = imported.WatchedEpisodes!.Select(SimklJson.WatchHistoryKey).ToArray()
        };

        episode = 2;
        var callsBeforeConflict = fixture.Handler.Paths.Count;
        var conflict = await Assert.ThrowsAsync<PlatformApiException>(
            () => fixture.Provider.SyncLibraryStateAsync(1, request, default));
        Assert.Equal("platform_sync_conflict", conflict.Code);
        Assert.Equal(["/sync/all-items/anime"], fixture.Handler.Paths.Skip(callsBeforeConflict));
        Assert.Contains("date_from=", fixture.Handler.Uris[callsBeforeConflict].Query);

        var callsBeforePreview = fixture.Handler.Paths.Count;
        var fresh = Assert.Single((await fixture.Provider.ReadLibraryForSyncAsync(1, default)).Items);
        Assert.Equal(["/sync/all-items/shows", "/sync/all-items/movies", "/sync/all-items/anime"],
            fixture.Handler.Paths.Skip(callsBeforePreview));
        Assert.Equal(imported.LastRemoteUpdateAt, fresh.LastRemoteUpdateAt);
        Assert.Equal("1:2", SimklJson.EpisodeKey(Assert.Single(fresh.WatchedEpisodes!)));
        request.ConfirmedSimklWatchHistory = fresh.WatchedEpisodes!.Select(SimklJson.WatchHistoryKey).ToArray();
        var callsBeforeWrite = fixture.Handler.Paths.Count;
        await fixture.Provider.SyncLibraryStateAsync(1, request, default);
        Assert.Equal(["/sync/all-items/anime", "/sync/history/remove"], fixture.Handler.Paths.Skip(callsBeforeWrite));
        Assert.Contains("\"episodes\":[{\"number\":2}]", fixture.Handler.Bodies[^1]);

        var callsBeforeImport = fixture.Handler.Paths.Count;
        var cached = Assert.Single((await fixture.Provider.ImportLibraryAsync(1, default)).Items);
        Assert.Equal(["/sync/activities"], fixture.Handler.Paths.Skip(callsBeforeImport));
        Assert.Equal("1:1", SimklJson.EpisodeKey(Assert.Single(cached.WatchedEpisodes!)));
        var persisted = await fixture.Db.MediaProviderLibrarySnapshots.AsNoTracking().SingleAsync();
        Assert.Equal(original.Cursor, persisted.Cursor);
        Assert.Equal(original.ItemsJson, persisted.ItemsJson);
        Assert.Equal(original.UpdatedAt, persisted.UpdatedAt);
    }

    [PostgresFact]
    public async Task ImportUsesActivitiesAndMergesDeltaWithoutLosingOtherTitles()
    {
        var revision = 1;
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("{\"all\":\"2026-09-0" + revision + "T00:00:00Z\",\"tv_shows\":{\"removed_from_list\":\"2026-09-0" + (revision >= 3 ? 3 : 1) + "T00:00:00Z\"},\"movies\":{},\"anime\":{}}"),
            "/sync/all-items/shows" => Json("""
                {"shows":[{"status":"watching","watched_episodes_count":2,"show":{"title":"Show","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":1},{"number":3}]}]}]}
                """),
            "/sync/all-items/movies" => Json("""
                {"movies":[{"status":"completed","movie":{"title":"Film","ids":{"simkl":456}}}]}
                """),
            "/sync/all-items/anime" => Json("{}"),
            "/tv/episodes/123" => Json("""
                [{"season":1,"episode":1},{"season":1,"episode":2},{"season":1,"episode":3}]
                """),
            "/sync/all-items" when request.RequestUri.Query.Contains("simkl_ids_only") => Json("""
                {"movies":[{"ids":{"simkl":456}}]}
                """),
            "/sync/all-items" when revision >= 3 => Json("{}"),
            "/sync/all-items" => Json("""
                {"shows":[{"status":"completed","watched_episodes_count":3,"show":{"title":"Show","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":1},{"number":2},{"number":3}]}]}]}
                """),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });

        var initial = await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        Assert.Equal(2, initial.Items.Count);
        var show = Assert.Single(initial.Items, x => x.ProviderMediaId == "tv:123");
        Assert.Equal(1, show.ProgressEpisodes);
        Assert.True(show.HasNonContiguousProgress);
        var episodeRequestIndex = fixture.Handler.Paths.IndexOf("/tv/episodes/123");
        Assert.True(episodeRequestIndex >= 0);
        Assert.Equal("Bearer access-token", fixture.Handler.Authorizations[episodeRequestIndex]);
        var callsAfterInitial = fixture.Handler.Paths.Count;
        await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        Assert.Equal(callsAfterInitial + 1, fixture.Handler.Paths.Count);
        Assert.Equal("/sync/activities", fixture.Handler.Paths.Last());

        revision = 2;
        var updated = await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        Assert.Equal(2, updated.Items.Count);
        Assert.Contains(updated.Items, x => x.ProviderMediaId == "movie:456");
        show = Assert.Single(updated.Items, x => x.ProviderMediaId == "tv:123");
        Assert.Equal(3, show.ProgressEpisodes);
        Assert.False(show.HasNonContiguousProgress);
        Assert.Contains(fixture.Handler.Uris, x => x.AbsolutePath == "/sync/all-items" && x.Query.Contains("date_from="));

        revision = 3;
        var afterRemoval = await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        Assert.Single(afterRemoval.Items);
        Assert.Equal("movie:456", afterRemoval.Items[0].ProviderMediaId);
        Assert.Contains(fixture.Handler.Uris, x => x.AbsolutePath == "/sync/all-items" && x.Query.Contains("simkl_ids_only"));
    }

    [PostgresFact]
    public async Task FreshReadsReuseKnownCatalogsAndRefreshUnknownEpisodes()
    {
        using var cache = new SimklEpisodeCatalogCache();
        var firstShowWatched = 1;
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/all-items/shows" => Json($$$"""
                {"shows":[
                  {"status":"watching","watched_episodes_count":{{{firstShowWatched}}},"show":{"title":"First","ids":{"simkl":123}},
                   "seasons":[{"number":1,"episodes":[{"number":1}{{{(firstShowWatched == 2 ? ",{\"number\":2}" : "")}}}]}]},
                  {"status":"watching","watched_episodes_count":1,"show":{"title":"Second","ids":{"simkl":456}},
                   "seasons":[{"number":1,"episodes":[{"number":1}]}]}
                ]}
                """),
            "/sync/all-items/movies" or "/sync/all-items/anime" => Json("{}"),
            "/tv/episodes/123" when firstShowWatched == 2 => Json("""[{"season":1,"episode":1},{"season":1,"episode":2}]"""),
            "/tv/episodes/123" or "/tv/episodes/456" => Json("""[{"season":1,"episode":1}]"""),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        }, episodeCatalogCache: cache);

        await fixture.Provider.ReadLibraryForSyncAsync(1, default);
        await fixture.Provider.ReadLibraryForSyncAsync(1, default);
        Assert.Single(fixture.Handler.Paths, path => path == "/tv/episodes/123");
        Assert.Single(fixture.Handler.Paths, path => path == "/tv/episodes/456");

        firstShowWatched = 2;
        var updated = await fixture.Provider.ReadLibraryForSyncAsync(1, default);
        Assert.Equal(2, Assert.Single(updated.Items, item => item.ProviderMediaId == "tv:123").ProgressEpisodes);
        Assert.Equal(2, fixture.Handler.Paths.Count(path => path == "/tv/episodes/123"));
        Assert.Single(fixture.Handler.Paths, path => path == "/tv/episodes/456");
    }

    [PostgresFact]
    public async Task ProgressAddsNextEpisodeWithoutRemovingWatchedEpisodeAhead()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""
                {"all":"2026-09-01T00:00:00Z","tv_shows":{},"movies":{},"anime":{}}
                """),
            "/sync/all-items/shows" => Json("""
                {"shows":[{"status":"watching","watched_episodes_count":2,"show":{"title":"Show","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":1},{"number":3}]}]}]}
                """),
            "/sync/all-items/movies" or "/sync/all-items/anime" => Json("{}"),
            "/tv/episodes/123" => Json("""
                [{"season":1,"episode":1},{"season":1,"episode":2},{"season":1,"episode":3}]
                """),
            "/sync/history" => Json("""
                {"added":{"episodes":1,"statuses":[{"response":{"status":"watching"}}]},"not_found":{"shows":[],"episodes":[]}}
                """),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var result = await fixture.Provider.UpdateProgressAsync(1,
            new MediaProgressUpdateRequest { ProviderMediaId = "tv:123", ProgressEpisodes = 2 }, CancellationToken.None);
        Assert.Equal(2, result.AppliedProgressEpisodes);
        Assert.Equal(MediaLibraryStatuses.Current, result.AppliedStatus);
        Assert.DoesNotContain("/sync/history/remove", fixture.Handler.Paths);
        var body = Assert.Single(fixture.Handler.Bodies, x => x.Contains("\"shows\""));
        Assert.Contains("\"number\":2", body);
        Assert.DoesNotContain("\"number\":3", body);
    }

    [PostgresFact]
    public async Task TitleDetailsUsesConnectedBearerToken()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/tv/123" => Json("""{"title":"Show","ids":{"simkl":123},"total_episodes":12}"""),
            "/tv/episodes/123" => Json("""[{"season":1,"episode":1,"title":"Pilot"},{"season":2,"episode":1,"title":"Premiere"}]"""),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var details = await fixture.Provider.GetTitleDetailsAsync(1, "tv:123", CancellationToken.None);
        Assert.Equal("Show", details?.Title);
        Assert.Equal("https://simkl.com/tv/123/", details?.ExternalUrl);
        Assert.Equal([(1, 1), (2, 1)], details?.EpisodeCatalog?.Select(item => (item.SeasonNumber, item.EpisodeNumber)));
        Assert.Equal(["Pilot", "Premiere"], details?.EpisodeCatalog?.Select(item => item.Title));
        var catalogRequest = Assert.Single(fixture.Handler.Uris, uri => uri.AbsolutePath == "/tv/episodes/123");
        Assert.Contains("extended=full", catalogRequest.Query);
        var detailsRequest = Assert.Single(fixture.Handler.Uris, uri => uri.AbsolutePath == "/tv/123");
        Assert.Contains("extended=full", detailsRequest.Query);
        Assert.All(fixture.Handler.Authorizations, authorization => Assert.Equal("Bearer access-token", authorization));
    }

    [PostgresFact]
    public async Task TitleDetailsRemainAvailableWhenEpisodeCatalogRefreshFails()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/tv/123" => Json("""{"title":"Show","ids":{"simkl":123},"total_episodes":12}"""),
            "/tv/episodes/123" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });

        var details = await fixture.Provider.GetTitleDetailsAsync(1, "tv:123", CancellationToken.None);

        Assert.Equal("Show", details?.Title);
        Assert.Null(details?.EpisodeCatalog);
        Assert.Null(details?.SpecialEpisodeCatalog);
    }

    [PostgresFact]
    public async Task AnimeTitleDetailsUseAccountIndependentAniListAvailability()
    {
        var enricher = new StubAniListAvailabilityEnricher
        {
            Availability =
            [
                new MediaProviderAvailabilityLink
                {
                    ServiceId = "netflix",
                    DisplayName = "Netflix",
                    Url = "https://www.netflix.com/title/80001305",
                    AvailabilityKind = "streaming"
                }
            ]
        };
        await using var fixture = await Fixture.CreateAsync(
            request => request.RequestUri!.AbsolutePath == "/anime/123"
                ? Json("""{"title":"Cowboy Bebop","anime_type":"tv","ids":{"simkl":123,"anilist":1,"mal":1,"kitsu":1}}""")
                : throw new InvalidOperationException(request.RequestUri!.AbsolutePath),
            enricher);

        var details = await fixture.Provider.GetTitleDetailsAsync(1, "anime:123", CancellationToken.None);

        var availability = Assert.Single(details!.AvailabilityLinks);
        Assert.Equal("https://simkl.com/anime/123/", details.ExternalUrl);
        Assert.Equal("netflix", availability.ServiceId);
        Assert.True(details.AvailabilityRefreshSucceeded);
        Assert.Equal(1, enricher.CallCount);
        Assert.Contains(enricher.LastCrossReferences!, reference =>
            reference.ProviderId == MediaObservationSiteIdentifiers.AniList
            && reference.ProviderMediaId == "1");
    }

    [PostgresFact]
    public async Task HeldAnimeTitleDetailsSkipAniListAvailability()
    {
        var enricher = new StubAniListAvailabilityEnricher { Availability = [] };
        await using var fixture = await Fixture.CreateAsync(
            request => request.RequestUri!.AbsolutePath == "/anime/1883416"
                ? Json("""{"title":"Combined anime","anime_type":"tv","total_episodes":24,"ids":{"simkl":1883416,"anilist":1}}""")
                : throw new InvalidOperationException(request.RequestUri!.AbsolutePath),
            enricher);

        var details = Assert.IsType<MediaProviderTitleDetails>(
            await fixture.Provider.GetTitleDetailsAsync(1, "anime:01883416", CancellationToken.None));

        Assert.Equal("anime:1883416", details.ProviderMediaId);
        Assert.Equal("Combined anime", details.Title);
        Assert.Equal(24, details.EpisodeCount);
        Assert.Empty(details.AvailabilityLinks);
        Assert.False(details.AvailabilityRefreshSucceeded);
        Assert.Equal(0, enricher.CallCount);
    }

    [PostgresFact]
    public async Task AnimeAvailabilityFailurePreservesCachedSnapshot()
    {
        var enricher = new StubAniListAvailabilityEnricher
        {
            Exception = new HttpRequestException("AniList unavailable")
        };
        await using var fixture = await Fixture.CreateAsync(
            request => request.RequestUri!.AbsolutePath == "/anime/123"
                ? Json("""{"title":"Cowboy Bebop","anime_type":"tv","ids":{"simkl":123,"anilist":1}}""")
                : throw new InvalidOperationException(request.RequestUri!.AbsolutePath),
            enricher);
        var title = new MediaTitle
        {
            Id = Guid.NewGuid(),
            CanonicalTitle = "Cowboy Bebop",
            MediaKind = MediaKinds.Anime,
            PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode
        };
        fixture.Db.MediaTitles.Add(title);
        fixture.Db.MediaProviderLinks.Add(new MediaProviderLink
        {
            Id = Guid.NewGuid(),
            MediaTitleId = title.Id,
            Provider = MediaObservationSiteIdentifiers.Simkl,
            ExternalId = "anime:123",
            LinkSource = MediaMappingSources.Imported,
            AvailabilitySnapshot = MediaProviderAvailabilitySnapshotCodec.Serialize(
            [
                new MediaProviderAvailabilityLink
                {
                    ServiceId = "netflix",
                    DisplayName = "Netflix",
                    Url = "https://www.netflix.com/title/80001305",
                    AvailabilityKind = "streaming"
                }
            ])
        });
        await fixture.Db.SaveChangesAsync();

        var details = await fixture.Provider.GetTitleDetailsAsync(1, "anime:123", CancellationToken.None);

        Assert.Equal("Cowboy Bebop", details?.Title);
        Assert.Equal("netflix", Assert.Single(details!.AvailabilityLinks).ServiceId);
        Assert.False(details.AvailabilityRefreshSucceeded);
    }

    [PostgresFact]
    public async Task ReleaseMetadataDoesNotCallOptionalAvailabilityEnrichment()
    {
        var enricher = new StubAniListAvailabilityEnricher();
        await using var fixture = await Fixture.CreateAsync(
            request => request.RequestUri!.AbsolutePath == "/anime/123"
                ? Json("""{"title":"Cowboy Bebop","anime_type":"tv","ids":{"simkl":123,"anilist":1},"total_episodes":26}""")
                : throw new InvalidOperationException(request.RequestUri!.AbsolutePath),
            enricher);

        var metadata = await fixture.Provider.GetReleaseMetadataAsync(1, "anime:123", CancellationToken.None);

        Assert.Equal(26, metadata?.TotalKnownCount);
        Assert.Equal(0, enricher.CallCount);
    }

    [PostgresFact]
    public async Task CompletedWriteRecordsProviderResolvedWatchingStatus()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath == "/sync/add-to-list"
            ? Json("""
                {"added":{"shows":[{"to":"watching","ids":{"simkl":123}}]},"not_found":{"shows":[]}}
                """) : throw new InvalidOperationException(request.RequestUri!.AbsolutePath));
        var result = await fixture.Provider.UpdateStatusAsync(1,
            new MediaStatusUpdateRequest { ProviderMediaId = "tv:123", Status = MediaLibraryStatuses.Completed }, CancellationToken.None);
        Assert.Equal(MediaLibraryStatuses.Current, result.AppliedStatus);
        Assert.Contains("\"to\":\"completed\"", Assert.Single(fixture.Handler.Bodies));
    }

    [PostgresFact]
    public async Task WholeStateSyncDoesNotOverwriteHistoryResolvedWatchingStatus()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z","tv_shows":{},"movies":{},"anime":{}}"""),
            "/sync/all-items/shows" => Json("""
                {"shows":[{"status":"watching","watched_episodes_count":1,"show":{"title":"Show","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":1}]}]}]}
                """),
            "/sync/all-items/movies" or "/sync/all-items/anime" => Json("{}"),
            "/tv/episodes/123" => Json("""[{"season":1,"episode":1},{"season":1,"episode":2}]"""),
            "/sync/history" => Json("""
                {"added":{"episodes":1,"statuses":[{"response":{"status":"watching"}}]},"not_found":{"shows":[],"episodes":[]}}
                """),
            "/sync/ratings/remove" => Json("""{"not_found":{"shows":[]}}"""),
            "/sync/add-to-list" => throw new InvalidOperationException("History status must not be overwritten."),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var result = await fixture.Provider.SyncLibraryStateAsync(1, new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = "tv:123", Status = MediaLibraryStatuses.Completed, ProgressEpisodes = 2
        }, CancellationToken.None);
        Assert.Equal(MediaLibraryStatuses.Current, result.AppliedStatus);
        Assert.DoesNotContain("/sync/add-to-list", fixture.Handler.Paths);
    }

    [PostgresFact]
    public async Task SyncExpectingMissingAliasRejectsExistingCanonicalItemBeforeMutation()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z"}"""),
            "/sync/all-items/anime" => Json("""
                {"anime":[{"status":"completed","updated_at":"2026-09-01T00:00:00Z","show":{"title":"Anime","ids":{"simkl":123}}}]}
                """),
            "/sync/all-items/shows" or "/sync/all-items/movies" => Json("{}"),
            "/sync/add-to-list" or "/sync/ratings" => Json("""{"not_found":{"anime":[]}}"""),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var request = new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = "anime:00123",
            Status = MediaLibraryStatuses.Planned,
            UpdateProgress = false,
            Score = 80m,
            ExpectMissingRemote = true
        };

        var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
            fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None));

        Assert.Equal("platform_sync_conflict", exception.Code);
        Assert.Equal(409, exception.StatusCode);
        Assert.Contains("/sync/all-items/anime", fixture.Handler.Paths);
        Assert.All(fixture.Handler.Methods, method => Assert.Equal(HttpMethod.Get, method));
    }

    [PostgresTheory]
    [InlineData("anime:123", "episode-added")]
    [InlineData("anime:00123", "episode-added")]
    [InlineData("anime:123", "count-mismatch")]
    [InlineData("anime:123", "rewatched")]
    [InlineData("anime:123", "version-changed")]
    [InlineData("anime:123", "item-removed")]
    [InlineData("anime:123", "item-added")]
    public async Task ConfirmedProgressSyncRejectsChangesAfterPreview(string providerMediaId, string change)
    {
        var animeReads = 0;
        HttpResponseMessage ReadAnime()
        {
            var repeatedRead = ++animeReads > 1;
            if (repeatedRead ? change == "item-removed" : change == "item-added")
                return Json("{}");

            var version = repeatedRead && change == "version-changed" ? 2 : 1;
            var addedEpisode = repeatedRead && change == "episode-added"
                ? """,{"number":4}""" : "";
            var count = repeatedRead && (change is "episode-added" or "count-mismatch") ? 4 : 3;
            var watchedDay = repeatedRead && change == "rewatched" ? 30 : 29;
            return Json($$$"""
                {"anime":[{"status":"watching","updated_at":"2026-09-0{{{version}}}T00:00:00Z",
                  "watched_episodes_count":{{{count}}},"user_rated_at":"2026-09-01T00:00:00Z",
                  "last_watched_at":"2026-08-{{{watchedDay}}}T00:00:00Z",
                  "show":{"title":"Anime","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":1},{"number":2},
                    {"number":3,"watched_at":"2026-08-{{{watchedDay}}}T00:00:00Z"}{{{addedEpisode}}}]}]}]}
                """);
        }

        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z"}"""),
            "/sync/all-items/shows" or "/sync/all-items/movies" => Json("{}"),
            "/sync/all-items/anime" => ReadAnime(),
            "/sync/history" or "/sync/history/remove" or "/sync/add-to-list" or "/sync/ratings" => Json("{}"),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var preview = await fixture.Provider.ReadLibraryForSyncAsync(1, CancellationToken.None);
        var previousItem = preview.Items.SingleOrDefault();

        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();
        var request = new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = providerMediaId,
            Status = MediaLibraryStatuses.Planned,
            Score = 80m,
            WatchedEpisodes = [new() { EpisodeNumber = 1 }, new() { EpisodeNumber = 2 }],
            LastKnownRemoteUpdateAt = previousItem?.LastRemoteUpdateAt,
            ConfirmedSimklWatchHistory = previousItem?.WatchedEpisodes?.Select(SimklJson.WatchHistoryKey).ToArray(),
            ExpectMissingRemote = previousItem is null,
            WriteAccount = MediaProviderWriteAccount.From(account)
        };

        var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
            fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None));

        Assert.Equal("platform_sync_conflict", exception.Code);
        Assert.Equal(409, exception.StatusCode);
        Assert.Equal(change == "item-removed" ? 3 : 2, animeReads);
        if (change == "item-removed")
        {
            Assert.Contains("date_from=", fixture.Handler.Uris[^2].Query);
            Assert.DoesNotContain("date_from=", fixture.Handler.Uris[^1].Query);
        }
        Assert.All(fixture.Handler.Methods, method => Assert.Equal(HttpMethod.Get, method));
    }

    [PostgresTheory]
    [InlineData("unchanged")]
    [InlineData("same-timestamp-edit")]
    [InlineData("legacy")]
    public async Task VersionedProgressSyncRequiresConfirmedWatchHistoryBeforeWriting(string scenario)
    {
        // The same-timestamp edit differs from the confirmed keys alone.
        var addedEpisode = scenario == "same-timestamp-edit" ? """,{"number":4}""" : "";
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z"}"""),
            "/sync/all-items/shows" or "/sync/all-items/movies" => Json("{}"),
            "/sync/all-items/anime" => Json($$$"""
                {"anime":[{"status":"watching","updated_at":"2026-09-01T00:00:00Z",
                  "show":{"title":"Anime","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{"number":1},{"number":2},{"number":3}{{{addedEpisode}}}]}]}]}
                """),
            "/anime/episodes/123" => Json("""[{"episode":1},{"episode":2},{"episode":3},{"episode":4}]"""),
            "/sync/history/remove" or "/sync/add-to-list" or "/sync/ratings" => Json("{}"),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var request = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>("""
            {"providerMediaId":"anime:123","status":"planned","score":80,"progressEpisodes":1,
             "lastKnownRemoteUpdateAt":"2026-09-01T00:00:00Z"}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        if (scenario != "legacy")
            request.ConfirmedSimklWatchHistory = ["1:1@", "1:2@", "1:3@"];

        if (scenario == "unchanged")
        {
            await fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None);
            var removeIndex = fixture.Handler.Paths.IndexOf("/sync/history/remove");
            Assert.True(removeIndex >= 0);
            Assert.Equal(HttpMethod.Post, fixture.Handler.Methods[removeIndex]);
            Assert.Contains("\"episodes\":[{\"number\":2},{\"number\":3}]", fixture.Handler.Bodies[removeIndex]);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
                fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None));
            Assert.Equal("platform_sync_conflict", exception.Code);
            Assert.Equal(409, exception.StatusCode);
            Assert.Contains("Create a new preview", exception.Message);
            Assert.All(fixture.Handler.Methods, method => Assert.Equal(HttpMethod.Get, method));
        }

        Assert.Single(fixture.Handler.Paths, path => path == "/sync/all-items/anime");
    }

    [PostgresTheory]
    [InlineData("movie:123", false)]
    [InlineData("movie:00123", false)]
    [InlineData("movie:123", true)]
    [InlineData("movie:00123", true)]
    public async Task StatusOnlySyncUsesLiveStateInsteadOfTheSavedSnapshot(string providerMediaId, bool changedAfterApply)
    {
        var version = 1;
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json($$$$"""{"all":"2026-09-0{{{{version}}}}T00:00:00Z","movies":{}}"""),
            "/sync/all-items/movies" when version == 1 => Json("""
                {"movies":[{"status":"plantowatch","updated_at":"2026-09-01T00:00:00Z","movie":{"title":"Movie","ids":{"simkl":123}}}]}
                """),
            "/sync/all-items/movies" => Json($$$$"""
                {"movies":[{"status":"completed","updated_at":"2026-09-0{{{{version}}}}T00:00:00Z","movie":{"title":"Movie","ids":{"simkl":123}}}]}
                """),
            "/sync/all-items/shows" or "/sync/all-items/anime" => Json("{}"),
            "/sync/add-to-list" => Json("""{"not_found":{"movies":[]}}"""),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        var callsBeforeWrite = fixture.Handler.Paths.Count;
        version = changedAfterApply ? 3 : 2;
        var request = new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = providerMediaId, Status = MediaLibraryStatuses.Planned,
            UpdateProgress = false, UpdateScore = false,
            LastKnownRemoteUpdateAt = new DateTimeOffset(2026, 9, 2, 0, 0, 0, TimeSpan.Zero)
        };
        if (changedAfterApply)
        {
            var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
                fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None));
            Assert.Equal("platform_sync_conflict", exception.Code);
            Assert.Equal(409, exception.StatusCode);
            Assert.Equal(["/sync/all-items/movies"], fixture.Handler.Paths.Skip(callsBeforeWrite));
            return;
        }

        var result = await fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None);
        Assert.Equal(MediaLibraryStatuses.Planned, result.AppliedStatus);
        Assert.Equal(["/sync/all-items/movies", "/sync/add-to-list"], fixture.Handler.Paths.Skip(callsBeforeWrite));
        Assert.Contains("\"to\":\"plantowatch\"", fixture.Handler.Bodies[^1]);
    }

    [PostgresTheory]
    [InlineData("anime:123", "retry")]
    [InlineData("anime:00123", "retry")]
    [InlineData("anime:123", "changed-before-retry")]
    [InlineData("anime:00123", "changed-before-retry")]
    [InlineData("anime:123", "episode-edit")]
    [InlineData("anime:123", "unversioned")]
    public async Task SyncResumesScoreOnlyAfterAVerifiedWatchWrite(string providerMediaId, string scenario)
    {
        var remoteVersion = 0;
        var scoreAttempts = 0;
        HttpResponseMessage AddToList()
        {
            remoteVersion = 2;
            return Json("""{"not_found":{"anime":[]}}""");
        }

        HttpResponseMessage ReadAnime()
        {
            if (scenario == "unversioned")
            {
                return Json("""{"anime":[{"status":"plantowatch","show":{"title":"Anime","ids":{"simkl":123}}}]}""");
            }
            var episodes = scenario == "episode-edit" ? """{"number":2}""" : "";
            return Json($$$$"""
                {"anime":[{"status":"plantowatch","updated_at":"2026-09-0{{{{remoteVersion}}}}T00:00:00Z",
                  "show":{"title":"Anime","ids":{"simkl":123}},
                  "seasons":[{"number":1,"episodes":[{{{{episodes}}}}]}]}]}
                """);
        }

        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z"}"""),
            "/sync/all-items/anime" when remoteVersion > 0 => ReadAnime(),
            "/sync/all-items/shows" or "/sync/all-items/movies" or "/sync/all-items/anime" => Json("{}"),
            "/sync/add-to-list" => AddToList(),
            "/sync/ratings" when ++scoreAttempts == 1 => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/sync/ratings" => Json("""{"not_found":{"anime":[]}}"""),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        var callsBeforeWrite = fixture.Handler.Paths.Count;
        string? persisted = null;
        var request = new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = providerMediaId, Status = MediaLibraryStatuses.Planned,
            UpdateProgress = false, Score = 80m, ExpectMissingRemote = true
        };
        request.SaveCheckpointAsync = _ =>
        {
            persisted = JsonSerializer.Serialize(request);
            return Task.CompletedTask;
        };

        if (scenario is "episode-edit" or "unversioned")
        {
            var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
                fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None));
            Assert.Equal("platform_sync_conflict", exception.Code);
            Assert.Equal(0, scoreAttempts);
            Assert.Null(persisted);
            Assert.Equal(["/sync/all-items/anime", "/sync/add-to-list", "/sync/all-items/anime"],
                fixture.Handler.Paths.Skip(callsBeforeWrite));
            return;
        }

        await Assert.ThrowsAsync<SimklRequestException>(() =>
            fixture.Provider.SyncLibraryStateAsync(1, request, CancellationToken.None));
        var retry = JsonSerializer.Deserialize<MediaLibraryStateSyncRequest>(Assert.IsType<string>(persisted))!;
        Assert.Equal(providerMediaId, retry.ProviderMediaId);
        Assert.Equal(new DateTimeOffset(2026, 9, 2, 0, 0, 0, TimeSpan.Zero), retry.SimklWatchWrite?.RemoteVersion);
        if (scenario == "changed-before-retry")
        {
            remoteVersion = 3;
            var exception = await Assert.ThrowsAsync<PlatformApiException>(() =>
                fixture.Provider.SyncLibraryStateAsync(1, retry, CancellationToken.None));
            Assert.Equal("platform_sync_conflict", exception.Code);
            Assert.Equal(1, scoreAttempts);
        }
        else
        {
            var result = await fixture.Provider.SyncLibraryStateAsync(1, retry, CancellationToken.None);
            Assert.Equal(MediaLibraryStatuses.Planned, result.AppliedStatus);
            Assert.Equal(2, scoreAttempts);
        }
        Assert.Single(fixture.Handler.Paths, path => path == "/sync/add-to-list");
        Assert.Equal(3, fixture.Handler.Paths.Skip(callsBeforeWrite).Count(path => path == "/sync/all-items/anime"));
        Assert.DoesNotContain(fixture.Handler.Paths.Skip(callsBeforeWrite), path => path is
            "/sync/activities" or "/sync/all-items" or "/sync/all-items/shows" or "/sync/all-items/movies");
    }

    [PostgresFact]
    public async Task ScoreOnlySyncDoesNotRewriteStatusOrHistory()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath == "/sync/ratings/remove"
            ? Json("""{"not_found":{"shows":[]}}""")
            : throw new InvalidOperationException(request.RequestUri!.AbsolutePath));
        await fixture.Provider.SyncLibraryStateAsync(1, new MediaLibraryStateSyncRequest
        {
            ProviderMediaId = "tv:123", Status = MediaLibraryStatuses.Completed,
            UpdateStatus = false, UpdateProgress = false, Score = null
        }, CancellationToken.None);
        Assert.Equal(["/sync/ratings/remove"], fixture.Handler.Paths);
    }

    [PostgresFact]
    public async Task UnauthorizedReadRefreshesAndRetriesOnce()
    {
        var activities = 0;
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/sync/activities" when activities++ == 0 => new HttpResponseMessage(HttpStatusCode.Unauthorized),
            "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z","tv_shows":{},"movies":{},"anime":{}}"""),
            "/oauth2/token" => Json("""
                {"access_token":"new-token","refresh_token":"refresh-token","expires_in":604800,"scope":"media:read media:write"}
                """),
            "/sync/all-items/shows" or "/sync/all-items/movies" or "/sync/all-items/anime" => Json("{}"),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        await fixture.Provider.ImportLibraryAsync(1, CancellationToken.None);
        Assert.Equal(2, activities);
        Assert.Contains("Bearer new-token", fixture.Handler.Authorizations);
        Assert.Equal(1, fixture.Handler.Paths.Count(x => x == "/oauth2/token"));
    }

    [PostgresFact]
    public async Task UnauthorizedWrite_DoesNotReplayAgainstReplacementAccount()
    {
        Fixture? current = null;
        await using var fixture = await Fixture.CreateAsync(request =>
        {
            Assert.Equal("/sync/ratings", request.RequestUri!.AbsolutePath);
            ReplaceAccount(current!.Db);
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });
        current = fixture;
        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => fixture.Provider.UpdateScoreAsync(1,
            new MediaScoreUpdateRequest
            {
                ProviderMediaId = "anime:9",
                Score = 80,
                WriteAccount = MediaProviderWriteAccount.From(account)
            }, default));

        Assert.Equal("platform_account_changed", failure.Code);
        Assert.Equal(["/sync/ratings"], fixture.Handler.Paths);
        Assert.Equal(["Bearer access-token"], fixture.Handler.Authorizations);
    }

    [PostgresFact]
    public async Task ExpiredWrite_CannotSaveRefreshResponseOverReplacementAccount()
    {
        Fixture? current = null;
        await using var fixture = await Fixture.CreateAsync(request =>
        {
            Assert.Equal("/oauth2/token", request.RequestUri!.AbsolutePath);
            ReplaceAccount(current!.Db);
            return Json("""{"access_token":"stale-refresh-result","refresh_token":"stale-refresh","expires_in":604800,"scope":"media:write"}""");
        });
        current = fixture;
        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();
        account.TokenExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await fixture.Db.SaveChangesAsync();
        var replacementCredential = account.EncryptedRefreshToken;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => fixture.Provider.UpdateScoreAsync(1,
            new MediaScoreUpdateRequest
            {
                ProviderMediaId = "anime:9",
                Score = 80,
                WriteAccount = MediaProviderWriteAccount.From(account)
            }, default));

        Assert.Equal("platform_account_changed", failure.Code);
        Assert.Equal(["/oauth2/token"], fixture.Handler.Paths);
        await fixture.Db.Entry(account).ReloadAsync();
        Assert.Equal("2", account.ExternalAccountId);
        Assert.Equal(replacementCredential, account.EncryptedAccessToken);
    }

    [PostgresFact]
    public async Task LibraryStateWrite_DoesNotSendScoreAfterAccountReplacement()
    {
        Fixture? current = null;
        await using var fixture = await Fixture.CreateAsync(request =>
        {
            Assert.Equal("/sync/add-to-list", request.RequestUri!.AbsolutePath);
            ReplaceAccount(current!.Db);
            return Json("{}");
        });
        current = fixture;
        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => fixture.Provider.SyncLibraryStateAsync(1,
            new MediaLibraryStateSyncRequest
            {
                ProviderMediaId = "anime:9",
                Status = MediaLibraryStatuses.Current,
                Score = 80,
                WriteAccount = MediaProviderWriteAccount.From(account)
            }, default));

        Assert.Equal("platform_account_changed", failure.Code);
        Assert.Equal(["/sync/add-to-list"], fixture.Handler.Paths);
    }

    [PostgresTheory]
    [InlineData(true, "/sync/activities")]
    [InlineData(false, "/sync/activities")]
    [InlineData(true, "/sync/all-items")]
    [InlineData(false, "/sync/all-items")]
    public async Task LibraryImportCannotReadOrOverwriteReplacementSnapshot(bool useCapturedAccount, string switchOnRequest)
    {
        const string replacementCursor = """{"formatVersion":1,"all":"2026-09-02T00:00:00Z","removed":{}}""";
        const string replacementItems = """{"movie:222":{"providerMediaId":"movie:222","title":"Replacement","mediaKind":"movie","status":"completed"}}""";
        var warmSnapshot = false;
        ApplicationDbContext? db = null;
        await using var fixture = await Fixture.CreateAsync(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (warmSnapshot && path == switchOnRequest)
            {
                ReplaceAccount(db!);
                using var replacement = PlaylistReadIngestion.CreateContext(db!);
                replacement.MediaProviderLibrarySnapshots.ExecuteUpdate(set => set
                    .SetProperty(snapshot => snapshot.Cursor, replacementCursor)
                    .SetProperty(snapshot => snapshot.ItemsJson, replacementItems));
            }
            return path switch
            {
                "/sync/activities" when warmSnapshot => Json("""{"all":"2026-09-02T00:00:00Z"}"""),
                "/sync/activities" => Json("""{"all":"2026-09-01T00:00:00Z"}"""),
                "/sync/all-items/shows" or "/sync/all-items/movies" or "/sync/all-items/anime" => Json("{}"),
                "/sync/all-items" => Json("""
                    {"movies":[{"status":"completed","movie":{"title":"Original","ids":{"simkl":111}}}]}
                    """),
                _ => throw new InvalidOperationException(path)
            };
        });
        db = fixture.Db;
        var account = MediaProviderWriteAccount.From(await db.ConnectedServiceAccounts.SingleAsync());
        await fixture.Provider.ImportLibraryAsync(1, default);
        warmSnapshot = true;
        var callsBeforeImport = fixture.Handler.Paths.Count;

        var failure = await Assert.ThrowsAsync<PlatformApiException>(() => useCapturedAccount
            ? fixture.Provider.ImportLibraryAsync(account, default)
            : fixture.Provider.ImportLibraryAsync(1, default));

        Assert.Equal("platform_account_changed", failure.Code);
        string[] expectedPaths = switchOnRequest == "/sync/activities"
            ? ["/sync/activities"]
            : ["/sync/activities", "/sync/all-items"];
        Assert.Equal(expectedPaths, fixture.Handler.Paths.Skip(callsBeforeImport));
        Assert.All(fixture.Handler.Authorizations.Skip(callsBeforeImport), authorization => Assert.Equal("Bearer access-token", authorization));
        var saved = await db.MediaProviderLibrarySnapshots.AsNoTracking().SingleAsync();
        Assert.Equal(replacementCursor, saved.Cursor);
        Assert.Equal(replacementItems, saved.ItemsJson);
    }

    private static void ReplaceAccount(ApplicationDbContext db)
    {
        using var reauthentication = PlaylistReadIngestion.CreateContext(db);
        reauthentication.ConnectedServiceAccounts.ExecuteUpdate(set => set
            .SetProperty(item => item.ExternalAccountId, "2")
            .SetProperty(item => item.EncryptedAccessToken, item => item.EncryptedRefreshToken)
            .SetProperty(item => item.TokenExpiresAt, DateTime.UtcNow.AddHours(1))
            .SetProperty(item => item.TokenVersion, item => item.TokenVersion + 1));
    }

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReconnectingOnlyDetachesBindingsAndCancelsQueuedWritesOnAccountSwitch(int externalAccountId)
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath switch
        {
            "/oauth2/token" => Json("""
                {"access_token":"new-token","refresh_token":"new-refresh","expires_in":604800,"scope":"media:read media:write"}
                """),
            "/users/settings" => Json($$$"""{"user":{"name":"new user"},"account":{"id":{{{externalAccountId}}}}}"""),
            "/oauth2/revoke" => Json("{}"),
            _ => throw new InvalidOperationException(request.RequestUri!.AbsolutePath)
        });
        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();
        var title = new MediaTitle { Id = Guid.NewGuid(), CanonicalTitle = "Show", MediaKind = MediaKinds.Series,
            PrimaryProgressDimension = MediaProgressDimensions.Episode,
            ReleaseStatusDimension = MediaProgressDimensions.Episode };
        var entry = new MediaLibraryEntry { Id = Guid.NewGuid(), UserId = 1, MediaTitleId = title.Id,
            Status = MediaLibraryStatuses.Current };
        var link = new MediaProviderLink { Id = Guid.NewGuid(), MediaTitleId = title.Id, Provider = "simkl",
            ExternalId = "tv:123", LinkSource = MediaMappingSources.Imported };
        var binding = new MediaLibraryProviderBinding { Id = Guid.NewGuid(), MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = link.Id, ConnectedServiceAccountId = account.Id, ProviderAccountId = "1" };
        fixture.Db.MediaTitles.Add(title);
        fixture.Db.MediaLibraryEntries.Add(entry);
        fixture.Db.MediaProviderLinks.Add(link);
        fixture.Db.MediaLibraryProviderBindings.Add(binding);
        fixture.Db.MediaProviderOperations.Add(new MediaProviderOperation { Id = Guid.NewGuid(),
            MediaLibraryProviderBindingId = binding.Id, OperationType = MediaProviderOperationTypes.UpdateStatus,
            PayloadJson = "{}", Status = MediaProviderOperationStatuses.Pending });
        fixture.Db.MediaProviderLibrarySnapshots.Add(new MediaProviderLibrarySnapshot
        { ConnectedServiceAccountId = account.Id, Cursor = "old", ItemsJson = "{}" });
        await fixture.Db.SaveChangesAsync();

        var connected = await fixture.Provider.ExchangeCodeAndSaveAsync(1, "code", "https://cantaro.test/callback", "verifier", CancellationToken.None);
        Assert.Equal(account.Id, connected.Id);
        Assert.Equal(account.TokenVersion + 1, connected.TokenVersion);
        var savedBinding = await fixture.Db.MediaLibraryProviderBindings.AsNoTracking().SingleAsync();
        if (externalAccountId == 1)
        {
            Assert.Equal("1", connected.ExternalAccountId);
            Assert.Equal(account.Id, savedBinding.ConnectedServiceAccountId);
            Assert.Single(await fixture.Db.MediaProviderOperations.ToListAsync());
            Assert.Single(await fixture.Db.MediaProviderLibrarySnapshots.ToListAsync());
            Assert.DoesNotContain("/oauth2/revoke", fixture.Handler.Paths);
        }
        else
        {
            Assert.Equal("2", connected.ExternalAccountId);
            Assert.Null(savedBinding.ConnectedServiceAccountId);
            Assert.Empty(await fixture.Db.MediaProviderOperations.ToListAsync());
            Assert.Empty(await fixture.Db.MediaProviderLibrarySnapshots.ToListAsync());
            Assert.Single(fixture.Handler.Paths, path => path == "/oauth2/revoke");
        }
    }

    [PostgresFact]
    public async Task RejectedRefreshMarksAccountForReconnect()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath == "/oauth2/token"
            ? new HttpResponseMessage(HttpStatusCode.BadRequest)
            : throw new InvalidOperationException(request.RequestUri!.AbsolutePath));
        var account = await fixture.Db.ConnectedServiceAccounts.SingleAsync();
        account.TokenExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await fixture.Db.SaveChangesAsync();
        await Assert.ThrowsAsync<PlatformReconnectRequiredException>(() => fixture.Provider.ImportLibraryAsync(1, CancellationToken.None));
        await fixture.Db.Entry(account).ReloadAsync();
        Assert.Equal("reconnect_required", account.ConnectionState);
        Assert.Equal("token_refresh_rejected", account.ReconnectReason);
    }

    [PostgresFact]
    public async Task ReadOnlyGrantCannotConnect()
    {
        await using var fixture = await Fixture.CreateAsync(request => request.RequestUri!.AbsolutePath == "/oauth2/token"
            ? Json("""{"access_token":"read-token","refresh_token":"refresh-token","expires_in":604800,"scope":"media:read"}""")
            : throw new InvalidOperationException(request.RequestUri!.AbsolutePath));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Provider.ExchangeCodeAndSaveAsync(
            1, "code", "https://cantaro.test/callback", "verifier", CancellationToken.None));
        Assert.Contains("media:write", error.Message);
        Assert.DoesNotContain("/users/settings", fixture.Handler.Paths);
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly PostgresTestSchema _schema;
        public ApplicationDbContext Db { get; }
        public SimklMediaProvider Provider { get; }
        public Handler Handler { get; }

        private Fixture(PostgresTestSchema schema, ApplicationDbContext db, SimklMediaProvider provider, Handler handler)
        { _schema = schema; Db = db; Provider = provider; Handler = handler; }

        public static async Task<Fixture> CreateAsync(
            Func<HttpRequestMessage, HttpResponseMessage> respond,
            IAniListAvailabilityEnricher? availabilityEnricher = null,
            SimklEpisodeCatalogCache? episodeCatalogCache = null)
        {
            var schema = await PostgresTestSchema.CreateAsync();
            var db = schema.Db;
            var encryption = new TokenEncryptionService(new EphemeralDataProtectionProvider());
            db.Users.Add(TestUserFactory.Create(1, "simkl-1@example.com"));
            db.ConnectedServiceAccounts.Add(new ConnectedServiceAccount
            {
                UserId = 1, Service = "simkl", ExternalAccountId = "1", DisplayName = "Simkl user",
                EncryptedAccessToken = encryption.Encrypt("access-token"),
                EncryptedRefreshToken = encryption.Encrypt("refresh-token"),
                TokenExpiresAt = DateTime.UtcNow.AddHours(1), RefreshTokenExpiresAt = DateTime.UtcNow.AddDays(90),
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
            var handler = new Handler(respond);
            var api = new SimklApiClient(new HttpClient(handler), Options.Create(new SimklOptions { ClientId = "client" }));
            return new Fixture(
                schema,
                db,
                new SimklMediaProvider(
                    db,
                    api,
                    encryption,
                    new SimklTokenRefreshGate(),
                    new SimklImportGate(),
                    availabilityEnricher ?? new StubAniListAvailabilityEnricher(),
                    episodeCatalogCache),
                handler);
        }

        public ValueTask DisposeAsync() => _schema.DisposeAsync();
    }

    private sealed class StubAniListAvailabilityEnricher : IAniListAvailabilityEnricher
    {
        public IReadOnlyList<MediaProviderAvailabilityLink>? Availability { get; init; }
        public Exception? Exception { get; init; }
        public IReadOnlyList<MediaProviderCrossReference>? LastCrossReferences { get; private set; }
        public int CallCount { get; private set; }

        public Task<IReadOnlyList<MediaProviderAvailabilityLink>?> GetAvailabilityAsync(
            IReadOnlyList<MediaProviderCrossReference> crossReferences,
            CancellationToken cancellationToken)
        {
            CallCount++;
            LastCrossReferences = crossReferences;
            if (Exception is not null) throw Exception;
            return Task.FromResult(Availability);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpMethod> Methods { get; } = [];
        public List<string> Paths { get; } = [];
        public List<Uri> Uris { get; } = [];
        public List<string> Bodies { get; } = [];
        public List<string?> Authorizations { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Paths)
            {
                Methods.Add(request.Method);
                Paths.Add(request.RequestUri!.AbsolutePath);
                Uris.Add(request.RequestUri);
                Bodies.Add(body);
                Authorizations.Add(request.Headers.Authorization?.ToString());
            }
            return respond(request);
        }
    }
}
