using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Cantaro.Api.Controllers;

[ApiController]
[AllowAnonymous]
[Route(AioStreamsWatchState.Route)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AioStreamsWatchStateController(
    ApplicationDbContext db,
    AioStreamsAnimeEnricher anime,
    MediaLibraryEventHub eventHub,
    MediaProviderOperationProcessor operationProcessor,
    TimeProvider clock) : ControllerBase
{
    private static readonly string[] Types = ["anime", "series", "movie"];
    private const int CatalogPageSize = 100;
    private const int CatalogBatchSize = 100;
    private const int MaxGeneratedAnimeEpisodes = 2_000;

    private static readonly (string Id, string Status, string Name)[] StatusCatalogs =
    [
        ("cantaro-watching", MediaLibraryStatuses.Current, "Cantaro Watching"),
        ("cantaro-planning", MediaLibraryStatuses.Planned, "Cantaro Planning"),
        ("cantaro-paused", MediaLibraryStatuses.Paused, "Cantaro Paused"),
        ("cantaro-completed", MediaLibraryStatuses.Completed, "Cantaro Completed"),
        ("cantaro-dropped", MediaLibraryStatuses.Dropped, "Cantaro Dropped"),
        ("cantaro-rewatching", MediaLibraryStatuses.Repeating, "Cantaro Rewatching"),
    ];

    [HttpGet("manifest.json")]
    [EnableCors(AioStreamsWatchState.ManifestCorsPolicy)]
    public async Task<IActionResult> Manifest(CancellationToken cancellationToken)
    {
        if (Request.Query.ContainsKey("viewer")) return NotFound();
        if (await ResolvePairingAsync(cancellationToken) is null) return Unauthorized();

        var catalogs = (from type in Types
                        from catalog in StatusCatalogs
                        select new
                        {
                            type,
                            id = catalog.Id,
                            name = catalog.Name,
                            extra = new[] { new { name = "skip" } }
                        }).ToArray();

        return Ok(new
        {
            id = "com.cantaro.tracker",
            version = "1.0.0",
            name = "Cantaro",
            description = "Sync resume positions, watched history, and library catalogs with your Cantaro account.",
            logo = $"{Request.Scheme}://{Request.Host}{Request.PathBase}/icon-192.png",
            types = Types,
            resources = new object[]
            {
                new { name = "watch_state", types = Types, idPrefixes = new[] { "kitsu:", "tt" } },
                "catalog"
            },
            catalogs,
            watchState = new
            {
                version = 2,
                push = new { events = new[] { "pause", "stop", "played" } },
                pull = new { items = true, watched = true, ttlSeconds = 30 }
            }
        });
    }

    [HttpGet("catalog/{type}/{id}.json")]
    [HttpGet("catalog/{type}/{id}/{extra}.json")]
    [EnableCors(AioStreamsWatchState.ManifestCorsPolicy)]
    public async Task<IActionResult> Catalog(string type, string id, string? extra, CancellationToken cancellationToken)
    {
        if (Request.Query.ContainsKey("viewer")) return NotFound();
        if (await ResolvePairingAsync(cancellationToken) is not { } pairing) return Unauthorized();
        if (!Types.Contains(type, StringComparer.Ordinal)) return NotFound();

        var catalog = Array.Find(StatusCatalogs, item => item.Id == id);
        if (catalog.Id is null) return NotFound();

        var skip = ParseSkip(extra);
        var baseQuery = QueryCatalogEntries(pairing.UserId, catalog.Status, type);
        baseQuery = type == "anime"
            ? baseQuery.Where(entry => entry.MediaTitle!.ProviderLinks.Any(link =>
                link.LastVerifiedAt != null
                && (link.Provider == "imdb" || link.Provider == "simkl"
                    || link.Provider == "anilist" || link.Provider == "myanimelist")))
            : baseQuery.Where(entry => entry.MediaTitle!.ProviderLinks.Any(link =>
                link.LastVerifiedAt != null && link.Provider == "imdb" && link.ExternalId.StartsWith("tt")));
        var orderedQuery = baseQuery
            .OrderByDescending(entry => entry.UpdatedAt)
            .ThenBy(entry => entry.Id)
            .Select(entry => new
            {
                entry.MediaTitleId,
                entry.MediaTitle!.CanonicalTitle,
                entry.MediaTitle.PosterUrl,
                entry.MediaTitle.BackgroundUrl,
                entry.MediaTitle.Synopsis,
                entry.MediaTitle.StartYear,
                Links = entry.MediaTitle.ProviderLinks
                    .Where(link => link.LastVerifiedAt != null)
                    .Select(link => new AnimeProviderLink(link.Provider, link.ExternalId))
                    .ToList()
            });

        var metas = new List<CatalogMeta>();
        var skipped = 0;
        var dbOffset = 0;
        var animeCache = new Dictionary<AnimeProviderLink, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?>();
        var animeEntries = new Dictionary<AnimeEntryRouteKey, BoundAnimeEntry?>();
        while (metas.Count < CatalogPageSize)
        {
            var batch = await orderedQuery
                .Skip(dbOffset)
                .Take(CatalogBatchSize)
                .ToListAsync(cancellationToken);
            if (batch.Count == 0) break;
            dbOffset += batch.Count;

            if (type == "anime")
            {
                var uncachedLinks = batch
                    .Select(entry => SelectAnimeLink(entry.Links))
                    .OfType<AnimeProviderLink>()
                    .Where(link => !animeCache.ContainsKey(link))
                    .Distinct()
                    .ToArray();
                if (uncachedLinks.Length > 0)
                {
                    var (lookedUp, _) = await LookupLinkedAnimeBatchAsync(
                        uncachedLinks, requireDeterminate: false, cancellationToken);
                    foreach (var (link, identity) in lookedUp)
                    {
                        animeCache[link] = identity;
                    }
                }

                var uncachedRoutes = new List<AnimeEntryRoute>();
                var seenKeys = new HashSet<AnimeEntryRouteKey>();
                foreach (var entry in batch)
                {
                    var animeLink = SelectAnimeLink(entry.Links);
                    if (animeLink is null || !animeCache.TryGetValue(animeLink, out var identity)
                        || identity?.Mappings is not { KitsuId: > 0 } mappings
                        || identity.Type is "SPECIAL" or "MOVIE")
                    {
                        continue;
                    }

                    var route = new AnimeEntryRoute(mappings, identity.Imdb?.Id ?? mappings.ImdbId);
                    var key = AnimeEntryRouteKey.From(route);
                    if (!animeEntries.ContainsKey(key) && seenKeys.Add(key))
                    {
                        uncachedRoutes.Add(route);
                    }
                }

                if (uncachedRoutes.Count > 0)
                {
                    var resolvedEntries = await FindAnimeEntriesAsync(pairing.UserId, uncachedRoutes, cancellationToken);
                    foreach (var (key, bound) in resolvedEntries)
                    {
                        animeEntries[key] = bound;
                    }
                }
            }

            foreach (var entry in batch)
            {
                if (metas.Count >= CatalogPageSize) break;

                var imdbId = entry.Links.FirstOrDefault(link => link.Provider == "imdb" && IsImdbId(link.ExternalId))?.ExternalId;
                string? metaId = null;
                int? kitsuId = null;

                if (type == "anime")
                {
                    var animeLink = SelectAnimeLink(entry.Links);
                    if (animeLink is not null && animeCache.TryGetValue(animeLink, out var identity)
                        && identity?.Mappings is { KitsuId: > 0 } mappings)
                    {
                        if (identity.Type is "SPECIAL" or "MOVIE") continue;
                        var route = new AnimeEntryRoute(mappings, identity.Imdb?.Id ?? mappings.ImdbId);
                        var bound = animeEntries.GetValueOrDefault(AnimeEntryRouteKey.From(route));
                        if (bound?.TitleId != entry.MediaTitleId) continue;
                        kitsuId = mappings.KitsuId.Value;
                        metaId = KitsuParent(kitsuId.Value);
                    }

                    metaId ??= imdbId;
                }
                else
                {
                    metaId = imdbId;
                }

                if (metaId is null) continue;
                if (skipped < skip)
                {
                    skipped++;
                    continue;
                }

                var ids = BuildMetaIds(imdbId, kitsuId, entry.Links);
                metas.Add(new CatalogMeta(
                    metaId,
                    type,
                    entry.CanonicalTitle,
                    entry.PosterUrl,
                    entry.BackgroundUrl,
                    entry.Synopsis,
                    entry.StartYear?.ToString(CultureInfo.InvariantCulture),
                    ids.Count > 0 ? ids : null));
            }

            if (batch.Count < CatalogBatchSize) break;
        }

        return Ok(new { metas });
    }

    [HttpPost("watch_state/push/{type}/{videoId}.json")]
    [RequestSizeLimit(16_384)]
    public async Task<IActionResult> Push(string type, string videoId, PlaybackEvent payload, CancellationToken cancellationToken)
    {
        if (Request.Query.ContainsKey("viewer")) return NotFound();
        if (await ResolveUserAsync(cancellationToken) is not { } userId) return Unauthorized();
        if (payload.VideoId != videoId) return NotFound();
        var movie = type == "movie";
        var watchRoute = new WatchRoute(type, payload.MetaId, videoId, payload.Season, payload.Episode);
        var kitsu = TryParseKitsuEpisode(videoId, out var kitsuId, out var kitsuNumber);
        if (kitsu ? type is not ("anime" or "series")
            : !MatchesImdbRoute(watchRoute)) return NotFound();

        if ((payload.Scope is not null && payload.Scope != (movie ? "movie" : "episode"))
            || payload.Event is not ("pause" or "stop" or "played")
            || string.IsNullOrWhiteSpace(payload.Id) || payload.Id.Length > 512 || payload.Id.Contains('\0')
            || payload.MetaId is not { Length: > 0 and <= 256 } || payload.MetaId.Contains('\0')
            || payload.Season is <= 0 || payload.Episode is <= 0
            || payload.At <= 0 || payload.PositionMs is < 0 || payload.DurationMs is <= 0
            || payload.PositionMs > payload.DurationMs) return BadRequest();

        if (kitsu && payload.MetaId == KitsuParent(kitsuId) && !MatchesKitsuNumbering(watchRoute, kitsuNumber))
            return NotFound();

        // An acknowledged retry can be delivered while the metadata API is offline.
        if (await ReceiptMatchesAsync(userId, type, payload, cancellationToken) is { } matches)
            return matches ? NoContent() : NotFound();

        BoundEpisode? episode;
        if (kitsu)
        {
            var (identity, unavailable) = await anime.LookupKitsuAsync(kitsuId, cancellationToken);
            if (unavailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);
            if (ResolveKitsuRoute(watchRoute, kitsuId, kitsuNumber, identity) is not { } route) return NotFound();
            episode = await FindEpisodeAsync(userId, route, cancellationToken);
        }
        else
        {
            (episode, var unavailable) = await FindImdbMediaAsync(userId, watchRoute, cancellationToken);
            if (unavailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (episode is null) return NotFound();

        var played = payload.Event == "played" || payload.Event == "stop" && payload.Played == true;
        var hash = ReadTokenHash()!;
        var result = episode.MissingAnimeEpisode is not null || episode.ImdbTvTitleId is not null
            ? await MediaProviderSeasonMappingService.WithWriteAsync(db, WriteAsync, cancellationToken)
            : await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
                var written = await WriteAsync();
                await transaction.CommitAsync(cancellationToken);
                return written;
            });

        if (!result.Authorized) return Unauthorized();
        if (result.LibraryChanged) eventHub.Publish(userId);
        return result.Accepted ? NoContent() : NotFound();

        async Task<(bool Accepted, bool LibraryChanged, bool Authorized)> WriteAsync()
        {
            // Rotation and disconnect update this row, so neither can finish before an authorized write commits.
            var pairing = await db.Set<AioStreamsPairing>().FromSqlInterpolated($"""
                SELECT * FROM "AioStreamsPairings" WHERE "UserId" = {userId} AND "TokenHash" = {hash} FOR UPDATE
                """).AsNoTracking().ToListAsync(cancellationToken);
            if (pairing.Count == 0) return (false, false, false);

            if ((episode.ImdbTvTitleId != null || episode.MissingAnimeEpisode != null)
                && await ReceiptMatchesAsync(userId, type, payload, cancellationToken) is { } existing)
                return (existing, false, true);

            var bound = episode;
            if (episode.ImdbTvTitleId is { } titleId)
            {
                // The mapping lock covers aliases on other titles. Share locks also cover the
                // current IMDb and SIMKL rows while allowing foreign key checks.
                var lockedLinks = await db.Database.SqlQuery<Guid>($"""
                    SELECT "Id" AS "Value" FROM "MediaProviderLinks"
                    WHERE "MediaTitleId" = {titleId} AND "Provider" IN ('imdb', 'simkl')
                    ORDER BY "Id" FOR SHARE
                    """).ToArrayAsync(cancellationToken);
                if (lockedLinks.Length != 2
                    || await FindVerifiedImdbTvEpisodeIdAsync(userId, episode.EntryId, titleId, watchRoute, cancellationToken)
                        != episode.Id)
                    return (false, false, true);
            }
            else if (episode.MissingAnimeEpisode is { } route)
            {
                // Recheck the binding under the mapping lock before creating an episode for this receipt.
                bound = await FindEpisodeAsync(userId, route, cancellationToken, materializeForEntry: episode.EntryId);
                if (bound is null) return (false, false, true);
            }

            // Serialize played events with library progress updates so contiguous progress cannot lose a write.
            if (played)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT "Id" FROM "MediaLibraryEntries" WHERE "Id" = {bound.EntryId} FOR NO KEY UPDATE
                    """, cancellationToken);
            }

            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AioStreamsWatchEvents"
                    ("MediaLibraryEntryId", "MediaEpisodeId", "EventId", "UserId",
                     "Type", "MetaId", "VideoId", "Season", "Episode", "At", "PositionMs", "DurationMs", "Played")
                VALUES ({bound.EntryId}, {bound.Id}, {payload.Id}, {userId},
                    {type}, {payload.MetaId}, {videoId}, {payload.Season}, {payload.Episode}, {payload.At},
                    {payload.PositionMs}, {payload.DurationMs}, {played})
                ON CONFLICT DO NOTHING
                """, cancellationToken);

            var accepted = inserted > 0;
            if (!accepted)
                accepted = await ReceiptMatchesAsync(userId, type, payload, cancellationToken)
                    ?? await AdoptLegacyReceiptAsync(db.Database.CurrentTransaction!, bound, userId, type, payload, cancellationToken);

            var progressChanged = false;
            var statusChanged = false;
            if (inserted > 0 && played)
            {
                if (movie)
                {
                    statusChanged = await CompleteMovieAsync(bound.EntryId, payload.At, cancellationToken);
                }
                else
                {
                    (progressChanged, statusChanged) = await AdvanceProgressAsync(
                        bound.EntryId, bound.Id, payload.At, cancellationToken);
                }
            }
            if (progressChanged || statusChanged)
                await EnqueueProviderUpdatesAsync(userId, bound.EntryId, progressChanged, statusChanged, cancellationToken);
            return (accepted, progressChanged || statusChanged, true);
        }
    }

    private async Task EnqueueProviderUpdatesAsync(int userId, Guid entryId, bool progressChanged, bool statusChanged,
        CancellationToken cancellationToken)
    {
        var bindings = await db.MediaLibraryProviderBindings.AsNoTracking()
            .Include(binding => binding.MediaProviderLink)
            .Where(binding => binding.MediaLibraryEntryId == entryId
                && binding.ConnectedServiceAccountId != null && binding.MediaProviderLink != null)
            .ToListAsync(cancellationToken);
        if (bindings.Count == 0) return;

        // The progress write uses ExecuteUpdate, so read the value from the transaction.
        var progress = progressChanged ? await db.MediaLibraryEntries.Where(entry => entry.Id == entryId)
            .Select(entry => entry.ProgressEpisodes).SingleAsync(cancellationToken) : null;
        var operations = new List<MediaProviderOperation>(bindings.Count);
        try
        {
            foreach (var binding in bindings)
            {
                var link = binding.MediaProviderLink!;
                if (MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId))
                {
                    continue;
                }

                if (progressChanged)
                {
                    operations.Add(await operationProcessor.EnqueueProgressUpdateAsync(userId, binding, new MediaProgressUpdateRequest
                    {
                        ProviderMediaId = link.ExternalId,
                        ProgressEpisodes = progress,
                        LastKnownRemoteUpdateAt = binding.LastRemoteUpdateAt
                    }, cancellationToken, deferSave: true));
                }
                if (statusChanged)
                {
                    operations.Add(await operationProcessor.EnqueueStatusUpdateAsync(userId, binding, new MediaStatusUpdateRequest
                    {
                        ProviderMediaId = link.ExternalId,
                        Status = MediaLibraryStatuses.Completed,
                        LastKnownRemoteUpdateAt = binding.LastRemoteUpdateAt
                    }, cancellationToken, deferSave: true));
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            // The execution strategy can repeat this transaction after a rollback.
            foreach (var operation in operations)
                db.Entry(operation).State = EntityState.Detached;
        }
    }

    [HttpGet("watch_state/pull.json")]
    public async Task<IActionResult> Pull([FromQuery] string? since, CancellationToken cancellationToken)
    {
        if (Request.Query.ContainsKey("viewer")) return NotFound();
        if (await ResolvePairingAsync(cancellationToken) is not { } pairing) return Unauthorized();
        var userId = pairing.UserId;
        var rows = await (from watch in db.AioStreamsWatchEvents.AsNoTracking()
                          join entry in db.MediaLibraryEntries on watch.MediaLibraryEntryId equals entry.Id
                          join episode in db.MediaEpisodes on watch.MediaEpisodeId equals (Guid?)episode.Id into episodeRows
                          from episode in episodeRows.DefaultIfEmpty()
                          where entry.UserId == userId
                              && watch.UserId == userId && watch.VideoId != null
                              && (episode.MediaTitleId == entry.MediaTitleId
                                  || watch.MediaEpisodeId == null && watch.Type == "movie")
                          let afterReset = entry.AioStreamsProgressResetAt == null
                              || watch.At > entry.AioStreamsProgressResetAt
                          group new { Watch = watch, EpisodeNumber = (int?)episode.EpisodeNumber, AfterReset = afterReset }
                          by new { watch.MediaLibraryEntryId, watch.MediaEpisodeId, entry.MediaTitleId,
                              watch.Type, watch.MetaId, watch.VideoId, watch.Season, watch.Episode,
                              ImdbTvTitleId = entry.MediaTitle!.MediaKind == MediaKinds.Series
                                  && watch.Type == "series" && watch.VideoId!.StartsWith("tt")
                                      ? (Guid?)entry.MediaTitleId : null,
                              EpisodeNumber = (int?)episode.EpisodeNumber, entry.ProgressEpisodes, entry.Status }
                          into events
                          select new
                          {
                              events.Key.MediaEpisodeId,
                              events.Key.MediaLibraryEntryId,
                              events.Key.MediaTitleId,
                              events.Key.EpisodeNumber,
                              Route = new WatchRoute(events.Key.Type, events.Key.MetaId, events.Key.VideoId!,
                                  events.Key.Season, events.Key.Episode),
                              events.Key.ImdbTvTitleId,
                              LibraryPlayed = events.Key.MediaEpisodeId == null
                                  ? events.Key.Status == MediaLibraryStatuses.Completed
                                  : events.Key.ProgressEpisodes >= events.Key.EpisodeNumber,
                              LastPlayedAt = events.Where(e => e.AfterReset && e.Watch.Played).Max(e => (long?)e.Watch.At),
                              Latest = events.Where(e => e.AfterReset && (e.Watch.Played || e.Watch.PositionMs != null))
                                  .OrderByDescending(e => e.Watch.At).ThenByDescending(e => e.Watch.Played)
                                  .ThenByDescending(e => e.Watch.Id)
                                  .Select(e => new
                                  {
                                      Event = e.Watch,
                                      ExternallyCompleted = db.AioStreamsExternalCompletions.Any(completion =>
                                          completion.MediaLibraryEntryId == e.Watch.MediaLibraryEntryId
                                          && (e.Watch.MediaEpisodeId == null
                                              ? completion.FirstEpisode == null && completion.LastEpisode == null
                                              : completion.FirstEpisode <= e.EpisodeNumber
                                                  && e.EpisodeNumber <= completion.LastEpisode)
                                          // The wire timestamp has second precision. Receipt order cannot resolve a tie.
                                          && completion.At >= e.Watch.At)
                                  }).FirstOrDefault()
                          }).ToListAsync(cancellationToken);
        var tvTitleIds = rows.Select(row => row.ImdbTvTitleId).OfType<Guid>().Distinct().ToArray();
        var tvRoutes = (await GetVerifiedImdbTvRoutesAsync(tvTitleIds, cancellationToken))
            .ToDictionary(route => route.MediaEpisodeId,
                route => FormattableString.Invariant($"{route.ImdbId}:{route.Season}:{route.Episode}"));

        var imdbIds = rows.Where(row => row.ImdbTvTitleId is null && MatchesImdbRoute(row.Route))
            .Select(row => row.Route.MetaId!).Distinct().ToArray();
        Dictionary<string, VerifiedImdbEntry> imdbEntries = imdbIds.Length == 0 ? []
            : await QueryVerifiedImdbEntries(userId, imdbIds).ToDictionaryAsync(entry => entry.ImdbId, cancellationToken);

        var imdbAnimeTitleIds = rows
            .Where(row => row.ImdbTvTitleId is null
                && !(row.Route.Type is "anime" or "series" && TryParseKitsuEpisode(row.Route.VideoId, out _, out _))
                && MatchesImdbRoute(row.Route)
                && row.Route.Type != "movie"
                && imdbEntries.TryGetValue(row.Route.MetaId!, out var linked)
                && linked.Id == row.MediaLibraryEntryId && linked.TitleId == row.MediaTitleId
                && linked.Kind == MediaKinds.Anime)
            .Select(row => row.MediaTitleId)
            .Distinct()
            .ToArray();
        var animeLinks = await FindAnimeLinksAsync(imdbAnimeTitleIds, cancellationToken);

        var libraryEntries = pairing.SyncLibraryWatchState
            ? await db.MediaLibraryEntries.AsNoTracking()
                .Where(entry => entry.UserId == userId
                    && (entry.Status == MediaLibraryStatuses.Current || entry.Status == MediaLibraryStatuses.Completed))
                .Select(entry => new
                {
                    entry.Id,
                    entry.MediaTitleId,
                    entry.Status,
                    entry.ProgressEpisodes,
                    entry.LastLocalEditAt,
                    entry.UpdatedAt,
                    entry.MediaTitle!.MediaKind,
                    entry.MediaTitle.Format,
                    entry.MediaTitle.EpisodeCount,
                    LastKnownAnimeEpisode = entry.MediaTitle.MediaKind == MediaKinds.Anime
                        && (entry.MediaTitle.EpisodeCount == null || entry.MediaTitle.EpisodeCount <= 0)
                        ? entry.MediaTitle.Episodes.Max(episode => (int?)episode.EpisodeNumber)
                        : null,
                    Links = entry.MediaTitle.ProviderLinks
                        .Where(link => link.LastVerifiedAt != null)
                        .Select(link => new AnimeProviderLink(link.Provider, link.ExternalId))
                        .ToList()
                })
                .ToListAsync(cancellationToken)
            : [];

        var kitsuIdsToLookup = new HashSet<int>();
        foreach (var row in rows)
        {
            if (row.ImdbTvTitleId is null
                && row.Route.Type is "anime" or "series"
                && TryParseKitsuEpisode(row.Route.VideoId, out var kitsuId, out _))
            {
                kitsuIdsToLookup.Add(kitsuId);
            }
        }

        var linkedAnimeToLookup = new HashSet<AnimeProviderLink>();
        foreach (var link in animeLinks.Values)
        {
            if (link is not null) linkedAnimeToLookup.Add(link);
        }
        foreach (var entry in libraryEntries)
        {
            if (entry.MediaKind == MediaKinds.Anime && entry.Format != MediaFormats.Movie
                && entry.Format != MediaFormats.Special
                && SelectAnimeLink(entry.Links) is { } animeLink)
            {
                linkedAnimeToLookup.Add(animeLink);
            }
        }

        // Successful pulls replace imported state. An outage must not publish an incomplete snapshot.
        var (kitsuIdentities, kitsuUnavailable) = await LookupKitsuBatchAsync(
            kitsuIdsToLookup, requireDeterminate: true, cancellationToken);
        if (kitsuUnavailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var (linkedIdentities, linkedUnavailable) = await LookupLinkedAnimeBatchAsync(
            linkedAnimeToLookup, requireDeterminate: true, cancellationToken);
        if (linkedUnavailable) return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var routesToResolve = new List<AnimeEntryRoute>();
        var routeKeys = new HashSet<AnimeEntryRouteKey>();
        var resolvedRowRoutes = new Dictionary<(Guid EntryId, Guid? EpisodeId, WatchRoute Route), AnimeEpisodeRoute>();
        foreach (var row in rows)
        {
            if (row.ImdbTvTitleId is not null) continue;
            AnimeEpisodeRoute? resolved;
            if (row.Route.Type is "anime" or "series" && TryParseKitsuEpisode(row.Route.VideoId, out var kitsuId, out var kitsuNumber))
            {
                resolved = ResolveKitsuRoute(row.Route, kitsuId, kitsuNumber, kitsuIdentities.GetValueOrDefault(kitsuId));
            }
            else if (MatchesImdbRoute(row.Route)
                && imdbEntries.TryGetValue(row.Route.MetaId!, out var linked)
                && linked.Id == row.MediaLibraryEntryId && linked.TitleId == row.MediaTitleId
                && row.Route.Type != "movie"
                && linked.Kind == MediaKinds.Anime
                && animeLinks.TryGetValue(row.MediaTitleId, out var link) && link is not null)
            {
                resolved = ResolveImdbAnimeRoute(row.Route, row.MediaLibraryEntryId, linkedIdentities.GetValueOrDefault(link));
            }
            else
            {
                continue;
            }

            if (resolved is null || resolved.Number != row.EpisodeNumber) continue;
            resolvedRowRoutes[(row.MediaLibraryEntryId, row.MediaEpisodeId, row.Route)] = resolved;
            var key = AnimeEntryRouteKey.From(resolved.Entry);
            if (routeKeys.Add(key))
            {
                routesToResolve.Add(resolved.Entry);
            }
        }

        foreach (var entry in libraryEntries)
        {
            if (entry.MediaKind != MediaKinds.Anime || entry.Format == MediaFormats.Movie || entry.Format == MediaFormats.Special)
                continue;
            var animeLink = SelectAnimeLink(entry.Links);
            if (animeLink is null) continue;
            var identity = linkedIdentities.GetValueOrDefault(animeLink);
            if (identity?.Mappings is not { KitsuId: > 0 } mappings || identity.Type is "SPECIAL" or "MOVIE")
                continue;
            var route = new AnimeEntryRoute(mappings, identity.Imdb?.Id ?? mappings.ImdbId);
            if (routeKeys.Add(AnimeEntryRouteKey.From(route)))
            {
                routesToResolve.Add(route);
            }
        }

        var animeEntries = await FindAnimeEntriesAsync(userId, routesToResolve, cancellationToken);
        var currentRoutes = new HashSet<(Guid EntryId, Guid? EpisodeId, WatchRoute Route)>();
        foreach (var row in rows)
        {
            var rowKey = (row.MediaLibraryEntryId, row.MediaEpisodeId, row.Route);
            bool isCurrent;
            if (row.ImdbTvTitleId is not null)
            {
                isCurrent = row.MediaEpisodeId is { } id && tvRoutes.GetValueOrDefault(id) == row.Route.VideoId;
            }
            else if (resolvedRowRoutes.TryGetValue(rowKey, out var resolved))
            {
                var bound = animeEntries.GetValueOrDefault(AnimeEntryRouteKey.From(resolved.Entry));
                isCurrent = bound?.Id == row.MediaLibraryEntryId && bound.TitleId == row.MediaTitleId;
            }
            else
            {
                isCurrent = row.Route.Type == "movie"
                    && MatchesImdbRoute(row.Route)
                    && imdbEntries.TryGetValue(row.Route.MetaId!, out var linked)
                    && linked.Id == row.MediaLibraryEntryId && linked.TitleId == row.MediaTitleId
                    && linked.IsMovie && row.EpisodeNumber is null;
            }

            if (isCurrent)
            {
                currentRoutes.Add(rowKey);
            }
        }

        var media = rows.ToLookup(row => (row.MediaLibraryEntryId, row.MediaEpisodeId));
        // A stale route can still have completed its canonical episode.
        var watchedSet = new HashSet<string>(
            media.Where(item => item.Any(row => row.LibraryPlayed || row.LastPlayedAt != null))
                .SelectMany(item => item.Where(row => currentRoutes.Contains((row.MediaLibraryEntryId, row.MediaEpisodeId, row.Route)))
                    .Select(row => row.Route.VideoId)),
            StringComparer.Ordinal);
        var items = media.Select(item => new
            {
                LastPlayedAt = item.Max(row => row.LastPlayedAt),
                Latest = item.Where(row => currentRoutes.Contains((row.MediaLibraryEntryId, row.MediaEpisodeId, row.Route)))
                    .OrderByDescending(row => row.Latest?.Event.At).ThenByDescending(row => row.Latest?.Event.Played)
                    .ThenByDescending(row => row.Latest?.Event.Id).FirstOrDefault()?.Latest
            })
            .Where(item => item.Latest is { ExternallyCompleted: false, Event: { Played: false, PositionMs: > 0 } } latest
                && !(item.LastPlayedAt >= latest.Event.At))
            .Select(item => item.Latest!.Event)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(50)
            .Select(e => new ResumeItem(e.Type!, e.MetaId!, e.VideoId!, e.Season, e.Episode,
                e.At, e.PositionMs!.Value, e.DurationMs)).ToArray();

        SortedDictionary<string, WatchCount>? counts = null;
        List<NextUpItem>? nextUp = null;
        var watchedAnimeRanges = new SortedDictionary<int, int>();
        if (pairing.SyncLibraryWatchState)
        {
            counts = new SortedDictionary<string, WatchCount>(StringComparer.Ordinal);
            nextUp = [];

            var syncTvTitleIds = libraryEntries
                .Where(entry => entry.MediaKind == MediaKinds.Series
                    && entry.Links.Any(link => link.Provider == "imdb" && IsImdbId(link.ExternalId)))
                .Select(entry => entry.MediaTitleId)
                .Distinct()
                .ToArray();
            var syncTvRoutesByTitle = (await GetVerifiedImdbTvRoutesAsync(syncTvTitleIds, cancellationToken))
                .GroupBy(route => route.MediaTitleId)
                .ToDictionary(group => group.Key, group => group.OrderBy(route => route.EpisodeNumber).ToList());

            foreach (var entry in libraryEntries)
            {
                var imdbId = entry.Links.FirstOrDefault(link => link.Provider == "imdb" && IsImdbId(link.ExternalId))?.ExternalId;
                var isMovie = entry.MediaKind == MediaKinds.Movie
                    || (entry.MediaKind == MediaKinds.Anime && entry.Format == MediaFormats.Movie);
                var at = (entry.LastLocalEditAt ?? entry.UpdatedAt).ToUnixTimeSeconds();

                if (isMovie)
                {
                    if (entry.Status == MediaLibraryStatuses.Completed && imdbId is not null)
                        watchedSet.Add(imdbId);
                    continue;
                }

                if (entry.MediaKind == MediaKinds.Series && imdbId is not null)
                {
                    if (!syncTvRoutesByTitle.TryGetValue(entry.MediaTitleId, out var routes) || routes.Count == 0)
                        continue;

                    var total = entry.EpisodeCount is > 0 ? entry.EpisodeCount.Value : 0;
                    var progress = Math.Clamp(entry.ProgressEpisodes ?? 0, 0, total > 0 ? total : int.MaxValue);
                    var completed = entry.Status == MediaLibraryStatuses.Completed;
                    var lastWatchedEpisode = completed ? (total > 0 ? total : int.MaxValue) : progress;
                    foreach (var route in routes.Where(route => route.EpisodeNumber <= lastWatchedEpisode))
                        watchedSet.Add(FormattableString.Invariant($"{route.ImdbId}:{route.Season}:{route.Episode}"));

                    var watchedCount = completed ? (total > 0 ? total : routes.Count) : progress;
                    if (watchedCount > 0 || total > 0)
                        counts[imdbId] = new WatchCount(watchedCount, total);

                    if (entry.Status == MediaLibraryStatuses.Current && (total == 0 || progress < total))
                    {
                        var nextRoute = routes.FirstOrDefault(route => route.EpisodeNumber - 1 == progress);
                        if (nextRoute is not null)
                        {
                            nextUp.Add(new NextUpItem(
                                "series",
                                nextRoute.ImdbId,
                                FormattableString.Invariant($"{nextRoute.ImdbId}:{nextRoute.Season}:{nextRoute.Episode}"),
                                nextRoute.Season,
                                nextRoute.Episode,
                                at));
                        }
                    }
                    continue;
                }

                if (entry.MediaKind == MediaKinds.Anime && entry.Format != MediaFormats.Special)
                {
                    var animeLink = SelectAnimeLink(entry.Links);
                    if (animeLink is null) continue;

                    var identity = linkedIdentities.GetValueOrDefault(animeLink);
                    if (identity?.Mappings is not { KitsuId: > 0 } mappings
                        || identity.Type is "SPECIAL" or "MOVIE") continue;

                    var route = new AnimeEntryRoute(mappings, identity.Imdb?.Id ?? mappings.ImdbId);
                    var bound = animeEntries.GetValueOrDefault(AnimeEntryRouteKey.From(route));
                    if (bound?.Id != entry.Id) continue;

                    var kitsuId = mappings.KitsuId.Value;
                    var kitsuMeta = KitsuParent(kitsuId);
                    var progress = Math.Max(0, entry.ProgressEpisodes ?? 0);
                    var total = entry.EpisodeCount is > 0 ? entry.EpisodeCount.Value : 0;
                    var knownEpisodes = total > 0 ? total : entry.LastKnownAnimeEpisode ?? 0;
                    var watchedCount = entry.Status == MediaLibraryStatuses.Completed ? knownEpisodes : Math.Min(progress, knownEpisodes);
                    watchedCount = Math.Min(watchedCount, MaxGeneratedAnimeEpisodes);

                    if (watchedCount > 0)
                    {
                        watchedAnimeRanges[kitsuId] = Math.Max(watchedAnimeRanges.GetValueOrDefault(kitsuId), watchedCount);
                    }

                    if (watchedCount > 0 || total > 0)
                        counts[kitsuMeta] = new WatchCount(watchedCount, total);

                    if (entry.Status == MediaLibraryStatuses.Current
                        && progress == watchedCount
                        && (total == 0 || progress < total))
                    {
                        var nextEpisode = progress + 1;
                        nextUp.Add(new NextUpItem(
                            "anime",
                            kitsuMeta,
                            FormattableString.Invariant($"kitsu:{kitsuId}:{nextEpisode}"),
                            1,
                            nextEpisode,
                            at));
                    }
                }
            }

            nextUp = [.. nextUp.OrderByDescending(item => item.At).ThenBy(item => item.VideoId, StringComparer.Ordinal)];
        }

        // Hash library anime as ranges so unchanged polls do not expand every episode ID.
        watchedSet.RemoveWhere(id => TryParseKitsuEpisode(id, out var kitsuId, out var episode)
            && episode <= watchedAnimeRanges.GetValueOrDefault(kitsuId)
            && id == FormattableString.Invariant($"kitsu:{kitsuId}:{episode}"));
        var versionSeed = BuildWatchStateVersionSeed(watchedSet.Order(StringComparer.Ordinal), counts, nextUp, watchedAnimeRanges);
        var version = AioStreamsWatchState.HashToken(versionSeed);
        if (since == version)
            return Ok(new { version, items });

        foreach (var (kitsuId, lastWatched) in watchedAnimeRanges)
        {
            for (var episode = 1; episode <= lastWatched; episode++)
                watchedSet.Add(FormattableString.Invariant($"kitsu:{kitsuId}:{episode}"));
        }
        var watched = watchedSet.Order(StringComparer.Ordinal).ToArray();
        var watchedPayload = new WatchedPayload(
            watched.Where(id => !id.Contains(':')).ToArray(),
            watched.Where(id => id.Contains(':')).ToArray(),
            counts is { Count: > 0 } ? counts : null,
            nextUp is { Count: > 0 } ? nextUp.ToArray() : null);
        return Ok(new { version, items, watched = watchedPayload });
    }

    private Task<int?> ResolveUserAsync(CancellationToken cancellationToken)
    {
        var hash = ReadTokenHash();
        return hash is null ? Task.FromResult<int?>(null) : db.Set<AioStreamsPairing>().Where(p => p.TokenHash == hash)
            .Select(p => (int?)p.UserId).SingleOrDefaultAsync(cancellationToken);
    }

    private Task<PairingInfo?> ResolvePairingAsync(CancellationToken cancellationToken)
    {
        var hash = ReadTokenHash();
        return hash is null
            ? Task.FromResult<PairingInfo?>(null)
            : db.Set<AioStreamsPairing>().Where(p => p.TokenHash == hash)
                .Select(p => new PairingInfo(p.UserId, p.SyncLibraryWatchState))
                .SingleOrDefaultAsync(cancellationToken);
    }

    private IQueryable<MediaLibraryEntry> QueryCatalogEntries(int userId, string status, string type)
    {
        var query = db.MediaLibraryEntries.AsNoTracking()
            .Where(entry => entry.UserId == userId && entry.Status == status);
        return type switch
        {
            "movie" => query.Where(entry => entry.MediaTitle!.MediaKind == MediaKinds.Movie
                || (entry.MediaTitle.MediaKind == MediaKinds.Anime && entry.MediaTitle.Format == MediaFormats.Movie)),
            "series" => query.Where(entry => entry.MediaTitle!.MediaKind == MediaKinds.Series),
            "anime" => query.Where(entry => entry.MediaTitle!.MediaKind == MediaKinds.Anime
                && entry.MediaTitle.Format != MediaFormats.Movie && entry.MediaTitle.Format != MediaFormats.Special),
            _ => query.Where(_ => false)
        };
    }

    private static int ParseSkip(string? extra)
    {
        if (string.IsNullOrEmpty(extra)) return 0;
        foreach (var part in extra.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.StartsWith("skip=", StringComparison.Ordinal)
                && int.TryParse(part["skip=".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var skip))
            {
                return skip;
            }
        }

        return 0;
    }

    private static bool IsImdbId(string? id)
        => id is { Length: > 2 and <= 32 }
           && id.StartsWith("tt", StringComparison.Ordinal)
           && id[2..].All(char.IsAsciiDigit);

    private static Dictionary<string, string> BuildMetaIds(
        string? imdbId,
        int? kitsuId,
        IEnumerable<AnimeProviderLink> links)
    {
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        if (imdbId is not null) ids["imdb"] = imdbId;
        if (kitsuId is > 0) ids["kitsu"] = kitsuId.Value.ToString(CultureInfo.InvariantCulture);

        foreach (var (provider, externalId) in links)
        {
            switch (provider)
            {
                case "anilist" when !ids.ContainsKey("anilist") && externalId.Length > 0 && externalId.All(char.IsAsciiDigit):
                    ids["anilist"] = externalId;
                    break;
                case "myanimelist" when !ids.ContainsKey("mal") && TryStripPrefix(externalId, "anime:", out var malId):
                    ids["mal"] = malId;
                    break;
                case "simkl" when !MediaProviderIdentitySafety.IsSyncHeld(provider, externalId)
                    && !ids.ContainsKey("simkl") && SimklJson.TryParseId(externalId, out var simkl):
                    ids["simkl"] = simkl.Id.ToString(CultureInfo.InvariantCulture);
                    break;
            }
        }

        return ids;
    }

    private static bool TryStripPrefix(string value, string prefix, out string digits)
    {
        if (value.StartsWith(prefix, StringComparison.Ordinal))
        {
            var rest = value[prefix.Length..];
            if (rest.Length > 0 && rest.All(char.IsAsciiDigit))
            {
                digits = rest;
                return true;
            }
        }

        digits = "";
        return false;
    }

    private static string BuildWatchStateVersionSeed(
        IEnumerable<string> watched,
        SortedDictionary<string, WatchCount>? counts,
        List<NextUpItem>? nextUp,
        SortedDictionary<int, int> watchedAnimeRanges)
    {
        var lines = watched.ToList();
        if (watchedAnimeRanges.Count > 0)
        {
            lines.Add("--anime-ranges--");
            foreach (var (kitsuId, lastWatched) in watchedAnimeRanges)
                lines.Add(FormattableString.Invariant($"{kitsuId}={lastWatched}"));
        }
        if (counts is { Count: > 0 })
        {
            lines.Add("--counts--");
            foreach (var (key, count) in counts)
                lines.Add(FormattableString.Invariant($"{key}={count.Watched}/{count.Total}"));
        }

        if (nextUp is { Count: > 0 })
        {
            lines.Add("--nextUp--");
            foreach (var item in nextUp)
                lines.Add(FormattableString.Invariant($"{item.Type}|{item.MetaId}|{item.VideoId}|{item.Season}|{item.Episode}|{item.At}"));
        }

        return string.Join('\n', lines);
    }

    private string? ReadTokenHash()
    {
        var token = Request.Query["token"];
        return token.Count == 1 && token[0] is { Length: 43 } value ? AioStreamsWatchState.HashToken(value) : null;
    }

    private Task<bool?> ReceiptMatchesAsync(int userId, string type, PlaybackEvent payload,
        CancellationToken cancellationToken)
        => db.AioStreamsWatchEvents.Where(e => e.UserId == userId && e.EventId == payload.Id)
            .Select(e => (bool?)(e.Type == type && e.MetaId == payload.MetaId && e.VideoId == payload.VideoId
                && e.Season == payload.Season && e.Episode == payload.Episode))
            .SingleOrDefaultAsync(cancellationToken);

    private async Task<bool> AdoptLegacyReceiptAsync(IDbContextTransaction transaction, BoundEpisode episode,
        int userId, string type, PlaybackEvent payload, CancellationToken cancellationToken)
    {
        // A replay supplies routing for a legacy receipt without reapplying its progress.
        const string savepoint = "before_watch_receipt_upgrade";
        await transaction.CreateSavepointAsync(savepoint, cancellationToken);
        try
        {
            var updated = await db.AioStreamsWatchEvents.Where(e => e.MediaLibraryEntryId == episode.EntryId
                    && e.MediaEpisodeId == episode.Id && e.EventId == payload.Id && e.UserId == null)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(e => e.UserId, userId).SetProperty(e => e.Type, type)
                    .SetProperty(e => e.MetaId, payload.MetaId).SetProperty(e => e.VideoId, payload.VideoId)
                    .SetProperty(e => e.Season, payload.Season).SetProperty(e => e.Episode, payload.Episode),
                    cancellationToken);
            if (updated > 0) return true;
        }
        catch (PostgresException exception) when (exception is
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_AioStreamsWatchEvents_UserId_EventId" })
        {
            await transaction.RollbackToSavepointAsync(savepoint, cancellationToken);
        }

        return await ReceiptMatchesAsync(userId, type, payload, cancellationToken) == true;
    }

    private static int? MapImdbEpisode(int? season, int episode, AioStreamsAnimeEnricher.AioStreamsImdbMapping? imdb)
    {
        if (AioStreamsAnimeEnricher.GetImdbEpisodeMapping(imdb) is not { } mapping || season != mapping.SeasonNumber)
            return null;

        var mappedEpisode = episode - mapping.EpisodeOffset;
        return mappedEpisode > 0 && imdb?.NonImdbEpisodes?.Any(number => number <= mappedEpisode) != true
            ? mappedEpisode : null;
    }

    private static string KitsuParent(int kitsuId) => FormattableString.Invariant($"kitsu:{kitsuId}");

    private static bool MatchesKitsuNumbering(WatchRoute route, int kitsuNumber)
        => route.Season is null or 1 && (route.Episode ?? kitsuNumber) == kitsuNumber;

    private static AnimeEpisodeRoute? ResolveKitsuRoute(WatchRoute route, int kitsuId, int kitsuNumber,
        AioStreamsAnimeEnricher.AioStreamsAnimeEntry? identity)
    {
        if (route.MetaId is null || identity?.Mappings is not { } mappings || identity.Type is "SPECIAL" or "MOVIE")
            return null;

        var imdbId = identity.Imdb?.Id ?? mappings.ImdbId;
        var usesImdbParent = route.MetaId != KitsuParent(kitsuId);
        var imdbMapping = AioStreamsAnimeEnricher.GetImdbEpisodeMapping(identity.Imdb);
        var matchesNumbering = usesImdbParent && imdbMapping is not null && route.Season == imdbMapping.SeasonNumber
            ? MapImdbEpisode(route.Season, route.Episode ?? kitsuNumber, identity.Imdb) == kitsuNumber
            : MatchesKitsuNumbering(route, kitsuNumber);
        return matchesNumbering && (!usesImdbParent || route.MetaId == imdbId)
            ? new AnimeEpisodeRoute(kitsuNumber, new AnimeEntryRoute(mappings, imdbId, HasMixedImdbParent: usesImdbParent))
            : null;
    }

    private static bool MatchesImdbRoute(WatchRoute route)
    {
        if (route.MetaId is not { Length: > 2 and <= 32 } id
            || !id.StartsWith("tt", StringComparison.Ordinal)
            || !id[2..].All(char.IsAsciiDigit)) return false;
        return route.Type switch
        {
            "movie" => route.VideoId == id && route.Season is null && route.Episode is null,
            "anime" or "series" => route.Season is > 0 && route.Episode is > 0
                && route.VideoId == FormattableString.Invariant($"{id}:{route.Season}:{route.Episode}"),
            _ => false
        };
    }

    private IQueryable<VerifiedImdbEntry> QueryVerifiedImdbEntries(int userId, string[] imdbIds) =>
        from link in db.MediaProviderLinks
        join entry in db.MediaLibraryEntries on link.MediaTitleId equals entry.MediaTitleId
        where link.Provider == "imdb" && link.LastVerifiedAt != null && imdbIds.Contains(link.ExternalId)
            && entry.UserId == userId
        select new VerifiedImdbEntry(entry.Id, entry.MediaTitleId, entry.MediaTitle!.MediaKind,
            entry.MediaTitle.Format, link.ExternalId);

    private async Task<(BoundEpisode? Episode, bool Unavailable)> FindImdbMediaAsync(int userId, WatchRoute route,
        CancellationToken cancellationToken)
    {
        var linked = await QueryVerifiedImdbEntries(userId, [route.MetaId!]).SingleOrDefaultAsync(cancellationToken);
        if (linked is null) return (null, false);
        if (route.Type == "movie")
            return (linked.IsMovie ? new BoundEpisode(linked.Id, null) : null, false);
        if (linked.Kind == MediaKinds.Anime)
        {
            var link = await FindAnimeLinkAsync(linked.TitleId, cancellationToken);
            if (link is null) return (null, false);
            var (identity, unavailable) = await anime.LookupLinkedAnimeAsync(link.Provider, link.ExternalId, cancellationToken);
            return ResolveImdbAnimeRoute(route, linked.Id, identity) is { } animeRoute
                ? (await FindEpisodeAsync(userId, animeRoute, cancellationToken), false) : (null, unavailable);
        }
        if (route.Type != "series" || linked.Kind != MediaKinds.Series) return (null, false);

        var episodeId = await FindVerifiedImdbTvEpisodeIdAsync(userId, linked.Id, linked.TitleId, route, cancellationToken);
        return (episodeId is { } id ? new BoundEpisode(linked.Id, id, ImdbTvTitleId: linked.TitleId) : null, false);
    }

    private async Task<Guid?> FindVerifiedImdbTvEpisodeIdAsync(int userId, Guid entryId, Guid titleId, WatchRoute watchRoute,
        CancellationToken cancellationToken)
    {
        var routes = await QueryVerifiedImdbTvRoutesAsync([titleId], cancellationToken);
        return await routes
            .Where(candidate => candidate.ImdbId == watchRoute.MetaId && candidate.Season == watchRoute.Season
                && candidate.Episode == watchRoute.Episode
                && db.MediaLibraryEntries.Any(entry => entry.Id == entryId && entry.UserId == userId
                    && entry.MediaTitleId == titleId))
            .Select(candidate => (Guid?)candidate.MediaEpisodeId)
            .SingleOrDefaultAsync(cancellationToken);
    }

    private async Task<List<ImdbTvRoute>> GetVerifiedImdbTvRoutesAsync(Guid[] titleIds, CancellationToken cancellationToken)
    {
        if (titleIds.Length == 0) return [];

        var routes = await QueryVerifiedImdbTvRoutesAsync(titleIds, cancellationToken);
        return await routes.ToListAsync(cancellationToken);
    }

    private async Task<IQueryable<ImdbTvRoute>> QueryVerifiedImdbTvRoutesAsync(
        Guid[] titleIds, CancellationToken cancellationToken)
    {
        var coordinatesQuery = await MediaEpisodeIdentityService.QueryVerifiedSimklEpisodeCoordinatesAsync(
            db, titleIds, cancellationToken);
        return from coordinates in coordinatesQuery
               join link in db.MediaProviderLinks on coordinates.MediaTitleId equals link.MediaTitleId
               where link.Provider == "imdb" && link.LastVerifiedAt != null && link.MediaTitle!.MediaKind == MediaKinds.Series
               select new ImdbTvRoute
               {
                   MediaTitleId = coordinates.MediaTitleId,
                   MediaEpisodeId = coordinates.MediaEpisodeId,
                   EpisodeNumber = coordinates.EpisodeNumber,
                   ImdbId = link.ExternalId,
                   Season = coordinates.SeasonNumber,
                   Episode = coordinates.SeasonEpisodeNumber
               };
    }

    private async Task<AnimeProviderLink?> FindAnimeLinkAsync(Guid titleId, CancellationToken cancellationToken)
    {
        var links = await db.MediaProviderLinks.AsNoTracking()
            .Where(link => link.MediaTitleId == titleId && link.LastVerifiedAt != null)
            .Select(link => new AnimeProviderLink(link.Provider, link.ExternalId)).ToListAsync(cancellationToken);
        return SelectAnimeLink(links);
    }

    private async Task<Dictionary<Guid, AnimeProviderLink?>> FindAnimeLinksAsync(
        Guid[] titleIds, CancellationToken cancellationToken)
    {
        if (titleIds.Length == 0) return [];

        var rows = await db.MediaProviderLinks.AsNoTracking()
            .Where(link => titleIds.Contains(link.MediaTitleId) && link.LastVerifiedAt != null
                && (link.Provider == "simkl" || link.Provider == "anilist" || link.Provider == "myanimelist"))
            .Select(link => new { link.MediaTitleId, link.Provider, link.ExternalId })
            .ToListAsync(cancellationToken);
        var byTitle = rows.GroupBy(row => row.MediaTitleId)
            .ToDictionary(
                group => group.Key,
                group => SelectAnimeLink(group.Select(row => new AnimeProviderLink(row.Provider, row.ExternalId))));
        var result = new Dictionary<Guid, AnimeProviderLink?>(titleIds.Length);
        foreach (var titleId in titleIds)
        {
            result[titleId] = byTitle.GetValueOrDefault(titleId);
        }
        return result;
    }

    private async Task<(Dictionary<int, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?> Results, bool Unavailable)> LookupKitsuBatchAsync(
        IReadOnlyCollection<int> kitsuIds,
        bool requireDeterminate,
        CancellationToken cancellationToken)
    {
        if (kitsuIds.Count == 0) return ([], false);

        var results = new ConcurrentDictionary<int, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?>();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var unavailable = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = AioStreamsAnimeEnricher.MaxConcurrentLookups,
            CancellationToken = linkedCts.Token
        };

        try
        {
            await Parallel.ForEachAsync(kitsuIds, parallelOptions, async (kitsuId, token) =>
            {
                var (identity, isUnavailable) = await anime.LookupKitsuAsync(kitsuId, token, requireDeterminate);
                if (isUnavailable)
                {
                    if (Interlocked.Exchange(ref unavailable, 1) == 0 && requireDeterminate)
                    {
                        await linkedCts.CancelAsync();
                    }
                    return;
                }

                results[kitsuId] = identity;
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref unavailable) == 1)
        {
            return ([], true);
        }

        return Volatile.Read(ref unavailable) == 1
            ? ([], true)
            : (new Dictionary<int, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?>(results), false);
    }

    private async Task<(Dictionary<AnimeProviderLink, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?> Results, bool Unavailable)> LookupLinkedAnimeBatchAsync(
        IReadOnlyCollection<AnimeProviderLink> links,
        bool requireDeterminate,
        CancellationToken cancellationToken)
    {
        if (links.Count == 0) return ([], false);

        var results = new ConcurrentDictionary<AnimeProviderLink, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?>();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var unavailable = 0;
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = AioStreamsAnimeEnricher.MaxConcurrentLookups,
            CancellationToken = linkedCts.Token
        };

        try
        {
            await Parallel.ForEachAsync(links, parallelOptions, async (link, token) =>
            {
                var (identity, isUnavailable) = await anime.LookupLinkedAnimeAsync(
                    link.Provider, link.ExternalId, token, requireDeterminate);
                if (isUnavailable)
                {
                    if (Interlocked.Exchange(ref unavailable, 1) == 0 && requireDeterminate)
                    {
                        await linkedCts.CancelAsync();
                    }
                    if (!requireDeterminate)
                    {
                        results[link] = identity;
                    }
                    return;
                }

                results[link] = identity;
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref unavailable) == 1)
        {
            return ([], true);
        }

        return requireDeterminate && Volatile.Read(ref unavailable) == 1
            ? ([], true)
            : (new Dictionary<AnimeProviderLink, AioStreamsAnimeEnricher.AioStreamsAnimeEntry?>(results), Volatile.Read(ref unavailable) == 1);
    }

    private static AnimeProviderLink? SelectAnimeLink(IEnumerable<AnimeProviderLink> links) =>
        links.Where(link => link.Provider is "simkl" or "anilist" or "myanimelist"
                && !MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId))
            .OrderBy(link => link.Provider != "simkl").ThenBy(link => link.Provider, StringComparer.Ordinal)
            .FirstOrDefault();

    private static AnimeEpisodeRoute? ResolveImdbAnimeRoute(WatchRoute route, Guid entryId,
        AioStreamsAnimeEnricher.AioStreamsAnimeEntry? identity)
    {
        if (identity?.Mappings is not { } mappings || identity.Type is "SPECIAL" or "MOVIE"
            || route.MetaId != (identity.Imdb?.Id ?? mappings.ImdbId)
            || identity.Imdb?.NonImdbEpisodes is null
            || MapImdbEpisode(route.Season, route.Episode!.Value, identity.Imdb) is not { } number)
            return null;

        return new AnimeEpisodeRoute(number, new AnimeEntryRoute(mappings, route.MetaId, entryId));
    }

    private async Task<bool> CompleteMovieAsync(Guid entryId, long playedAt, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return await db.MediaLibraryEntries.Where(entry => entry.Id == entryId && entry.Status != MediaLibraryStatuses.Completed
                && (entry.AioStreamsProgressResetAt == null || playedAt > entry.AioStreamsProgressResetAt))
            .ExecuteUpdateAsync(setters => setters.SetProperty(entry => entry.Status, MediaLibraryStatuses.Completed)
                .SetProperty(entry => entry.LastLocalEditAt, now).SetProperty(entry => entry.UpdatedAt, now)
                .SetProperty(entry => entry.LastMutationSource, MediaMutationSources.AioStreamsWatchState), cancellationToken) > 0;
    }

    private async Task<BoundEpisode?> FindEpisodeAsync(int userId, AnimeEpisodeRoute route,
        CancellationToken cancellationToken, Guid? materializeForEntry = null)
    {
        var entry = await FindAnimeEntryAsync(userId, route.Entry, cancellationToken, route.Number);
        if (entry is null || (materializeForEntry is { } expected && entry.Id != expected)) return null;
        if (entry.EpisodeId is { } episodeId) return new BoundEpisode(entry.Id, episodeId);
        if (materializeForEntry is null) return new BoundEpisode(entry.Id, null, route);

        var number = route.Number;
        var titleId = entry.TitleId;
        var mapped = await MediaProviderSeasonMappingService.GetMappedEpisodesAsync(db, [titleId], cancellationToken);
        if (!mapped.Any(episode => episode.EpisodeNumber == number)) return null;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "MediaEpisodes" ("Id", "MediaTitleId", "EpisodeNumber")
            VALUES ({Guid.NewGuid()}, {titleId}, {number})
            ON CONFLICT ("MediaTitleId", "EpisodeNumber") DO NOTHING
            """, cancellationToken);
        var canonicalId = await db.MediaEpisodes.Where(episode => episode.MediaTitleId == titleId
                && episode.EpisodeNumber == number)
            .Select(episode => episode.Id).SingleAsync(cancellationToken);
        return new BoundEpisode(entry.Id, canonicalId);
    }

    private async Task<Dictionary<AnimeEntryRouteKey, BoundAnimeEntry?>> FindAnimeEntriesAsync(
        int userId,
        IReadOnlyCollection<AnimeEntryRoute> routes,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<AnimeEntryRouteKey, BoundAnimeEntry?>(routes.Count);
        if (routes.Count == 0) return result;

        var parsedRoutes = new List<(AnimeEntryRouteKey Key, AnimeEntryRoute Route, string? Simkl, string? AniList, string? Mal)>(routes.Count);
        var simklIdentities = new List<MediaCatalogIdentity>();
        var anilistIds = new HashSet<string>(StringComparer.Ordinal);
        var malIds = new HashSet<string>(StringComparer.Ordinal);
        var mixedImdbIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var route in routes)
        {
            var key = AnimeEntryRouteKey.From(route);
            if (!result.TryAdd(key, null)) continue;

            var (identity, imdb, _, hasMixedImdbParent) = route;
            var simkl = identity.SimklId is > 0 ? FormattableString.Invariant($"anime:{identity.SimklId.Value}") : null;
            if (simkl is not null && MediaProviderIdentitySafety.IsSyncHeld("simkl", simkl)) simkl = null;
            var anilist = identity.AniListId is > 0 ? identity.AniListId.Value.ToString(CultureInfo.InvariantCulture) : null;
            var mal = identity.MalId is > 0 ? $"anime:{identity.MalId.Value}" : null;

            if (simkl is null && anilist is null && mal is null) continue;

            if (simkl is not null) simklIdentities.Add(new MediaCatalogIdentity("simkl", simkl));
            if (anilist is not null) anilistIds.Add(anilist);
            if (mal is not null) malIds.Add(mal);
            if (hasMixedImdbParent && imdb is not null) mixedImdbIds.Add(imdb);
            parsedRoutes.Add((key, route, simkl, anilist, mal));
        }

        if (parsedRoutes.Count == 0) return result;

        var simklAliasesByCanonical = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (simklIdentities.Count > 0)
        {
            var rawAliases = await MediaProviderIdentitySafety.FindSimklAliasIdsAsync(db, simklIdentities, cancellationToken);
            foreach (var rawAlias in rawAliases)
            {
                if (SimklJson.TryParseId(rawAlias, out var parsed))
                {
                    if (!simklAliasesByCanonical.TryGetValue(parsed.ProviderMediaId, out var list))
                    {
                        list = [];
                        simklAliasesByCanonical[parsed.ProviderMediaId] = list;
                    }
                    list.Add(rawAlias);
                }
            }
        }

        var allSimklIds = simklIdentities
            .Select(identity => identity.ProviderMediaId)
            .Concat(simklAliasesByCanonical.Values.SelectMany(list => list))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var allAniListIds = anilistIds.ToArray();
        var allMalIds = malIds.ToArray();
        var allMixedImdbIds = mixedImdbIds.ToArray();

        var matchedLinks = await db.MediaProviderLinks.AsNoTracking()
            .Where(link =>
                (allSimklIds.Length > 0 && link.Provider == "simkl" && allSimklIds.Contains(link.ExternalId))
                || (allAniListIds.Length > 0 && link.Provider == "anilist" && allAniListIds.Contains(link.ExternalId))
                || (allMalIds.Length > 0 && link.Provider == "myanimelist" && allMalIds.Contains(link.ExternalId))
                || (allMixedImdbIds.Length > 0 && link.Provider == "imdb" && link.LastVerifiedAt != null && allMixedImdbIds.Contains(link.ExternalId)))
            .Select(link => new { link.Provider, link.ExternalId, link.MediaTitleId, Verified = link.LastVerifiedAt != null })
            .ToListAsync(cancellationToken);

        var linksByProviderExternalId = matchedLinks
            .GroupBy(link => (link.Provider, link.ExternalId))
            .ToDictionary(group => group.Key, group => group.ToList());

        var routeCandidates = new List<(AnimeEntryRouteKey Key, AnimeEntryRoute Route, string? Simkl, string? AniList, string? Mal, Guid TitleId)>();
        var candidateTitleIds = new HashSet<Guid>();
        foreach (var item in parsedRoutes)
        {
            Guid? matchedTitleId = null;
            var multipleTitles = false;
            var hasVerified = false;

            void Accumulate(string provider, string externalId)
            {
                if (!linksByProviderExternalId.TryGetValue((provider, externalId), out var matches)) return;
                foreach (var match in matches)
                {
                    if (matchedTitleId is null) matchedTitleId = match.MediaTitleId;
                    else if (matchedTitleId.Value != match.MediaTitleId) multipleTitles = true;
                    if (match.Verified) hasVerified = true;
                }
            }

            if (item.Simkl is not null)
            {
                Accumulate("simkl", item.Simkl);
                if (simklAliasesByCanonical.TryGetValue(item.Simkl, out var aliases))
                {
                    foreach (var alias in aliases) Accumulate("simkl", alias);
                }
            }
            if (item.AniList is not null) Accumulate("anilist", item.AniList);
            if (item.Mal is not null) Accumulate("myanimelist", item.Mal);

            if (matchedTitleId is not { } titleId || multipleTitles || !hasVerified) continue;

            if (item.Route.HasMixedImdbParent && item.Route.Imdb is not null
                && linksByProviderExternalId.TryGetValue(("imdb", item.Route.Imdb), out var imdbMatches)
                && imdbMatches.Any(match => match.Verified && match.MediaTitleId != titleId))
            {
                continue;
            }

            routeCandidates.Add((item.Key, item.Route, item.Simkl, item.AniList, item.Mal, titleId));
            candidateTitleIds.Add(titleId);
        }

        if (candidateTitleIds.Count == 0) return result;

        var titleIdArray = candidateTitleIds.ToArray();
        var allTitleLinks = await db.MediaProviderLinks.AsNoTracking()
            .Where(link => titleIdArray.Contains(link.MediaTitleId)
                && (link.Provider == "simkl" || link.Provider == "anilist"
                    || link.Provider == "myanimelist" || link.Provider == "imdb"))
            .Select(link => new { link.MediaTitleId, link.Provider, link.ExternalId, Verified = link.LastVerifiedAt != null })
            .ToListAsync(cancellationToken);
        var linksByTitle = allTitleLinks.ToLookup(link => link.MediaTitleId);

        var nonConflictingRoutes = new List<(AnimeEntryRouteKey Key, AnimeEntryRoute Route, Guid TitleId)>();
        var finalTitleIds = new HashSet<Guid>();
        foreach (var candidate in routeCandidates)
        {
            var titleLinks = linksByTitle[candidate.TitleId];
            var hasConflict = false;
            var hasVerifiedImdb = candidate.Route.ImdbEntryId is null;
            foreach (var link in titleLinks)
            {
                if (!hasVerifiedImdb && link.Provider == "imdb" && link.ExternalId == candidate.Route.Imdb && link.Verified)
                {
                    hasVerifiedImdb = true;
                }

                var potentiallyConflicting =
                    (candidate.Simkl != null && link.Provider == "simkl")
                    || (candidate.AniList != null && link.Provider == "anilist" && link.ExternalId != candidate.AniList)
                    || (candidate.Mal != null && link.Provider == "myanimelist" && link.ExternalId != candidate.Mal)
                    || (candidate.Route.Imdb != null && link.Provider == "imdb" && link.ExternalId != candidate.Route.Imdb);
                if (!potentiallyConflicting) continue;

                if (!MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId)
                    && !(link.Provider == "simkl" && SimklJson.TryParseId(link.ExternalId, out var parsed)
                        && parsed.ProviderMediaId == candidate.Simkl))
                {
                    hasConflict = true;
                    break;
                }
            }

            if (hasConflict || !hasVerifiedImdb) continue;

            nonConflictingRoutes.Add((candidate.Key, candidate.Route, candidate.TitleId));
            finalTitleIds.Add(candidate.TitleId);
        }

        if (finalTitleIds.Count == 0) return result;

        var finalTitleIdArray = finalTitleIds.ToArray();
        var entriesByTitle = await db.MediaLibraryEntries.AsNoTracking()
            .Where(entry => finalTitleIdArray.Contains(entry.MediaTitleId) && entry.UserId == userId
                && entry.MediaTitle!.MediaKind == MediaKinds.Anime
                && entry.MediaTitle.PrimaryProgressDimension == MediaProgressDimensions.Episode
                && entry.MediaTitle.Format != MediaFormats.Movie && entry.MediaTitle.Format != MediaFormats.Special)
            .Select(entry => new BoundAnimeEntry(entry.Id, entry.MediaTitleId, null))
            .ToDictionaryAsync(entry => entry.TitleId, cancellationToken);

        foreach (var (key, route, titleId) in nonConflictingRoutes)
        {
            if (entriesByTitle.TryGetValue(titleId, out var entry)
                && (route.ImdbEntryId is null || entry.Id == route.ImdbEntryId.Value))
            {
                result[key] = entry;
            }
        }

        return result;
    }

    private async Task<BoundAnimeEntry?> FindAnimeEntryAsync(int userId, AnimeEntryRoute route,
        CancellationToken cancellationToken, int? episodeNumber = null)
    {
        var (identity, imdb, imdbEntryId, hasMixedImdbParent) = route;
        var simkl = identity.SimklId is > 0 ? FormattableString.Invariant($"anime:{identity.SimklId.Value}") : null;
        if (simkl is not null && MediaProviderIdentitySafety.IsSyncHeld("simkl", simkl)) simkl = null;
        string[] simklIds = simkl is null ? [] : [simkl, .. await MediaProviderIdentitySafety.FindSimklAliasIdsAsync(
            db, [new MediaCatalogIdentity("simkl", simkl)], cancellationToken)];
        var anilist = identity.AniListId is > 0 ? identity.AniListId.Value.ToString(CultureInfo.InvariantCulture) : null;
        var mal = identity.MalId is > 0 ? $"anime:{identity.MalId.Value}" : null;
        var matches = db.MediaProviderLinks.Where(link =>
            (simkl != null && link.Provider == "simkl" && simklIds.Contains(link.ExternalId))
            || (anilist != null && link.Provider == "anilist" && link.ExternalId == anilist)
            || (mal != null && link.Provider == "myanimelist" && link.ExternalId == mal));
        var titleIds = await matches.Select(link => link.MediaTitleId).Distinct().Take(2).ToListAsync(cancellationToken);
        if (titleIds.Count != 1 || !await matches.AnyAsync(link => link.LastVerifiedAt != null, cancellationToken)) return null;
        var titleId = titleIds[0];

        if (hasMixedImdbParent && await db.MediaProviderLinks.AnyAsync(link =>
                link.Provider == "imdb" && link.ExternalId == imdb && link.LastVerifiedAt != null
                && link.MediaTitleId != titleId, cancellationToken))
            return null;

        // Local links for the same providers must agree with the anime entry.
        var conflictingLinks = await db.MediaProviderLinks.Where(link => link.MediaTitleId == titleId
            && ((simkl != null && link.Provider == "simkl")
                || (anilist != null && link.Provider == "anilist" && link.ExternalId != anilist)
                || (mal != null && link.Provider == "myanimelist" && link.ExternalId != mal)
                || (imdb != null && link.Provider == "imdb" && link.ExternalId != imdb)))
            .Select(link => new AnimeProviderLink(link.Provider, link.ExternalId)).ToListAsync(cancellationToken);
        if (conflictingLinks.Any(link => !MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId)
                && !(link.Provider == "simkl" && SimklJson.TryParseId(link.ExternalId, out var parsed)
                    && parsed.ProviderMediaId == simkl)))
            return null;

        return await db.MediaLibraryEntries
            .Where(entry => entry.MediaTitleId == titleId && entry.UserId == userId
                && entry.MediaTitle!.MediaKind == MediaKinds.Anime
                && entry.MediaTitle.PrimaryProgressDimension == MediaProgressDimensions.Episode
                && entry.MediaTitle.Format != MediaFormats.Movie && entry.MediaTitle.Format != MediaFormats.Special
                && (imdbEntryId == null || (entry.Id == imdbEntryId && entry.MediaTitle.ProviderLinks.Any(link =>
                    link.Provider == "imdb" && link.ExternalId == imdb && link.LastVerifiedAt != null))))
            .Select(entry => new BoundAnimeEntry(entry.Id, entry.MediaTitleId, episodeNumber == null ? null
                : entry.MediaTitle!.Episodes.Where(episode => episode.EpisodeNumber == episodeNumber)
                    .Select(episode => (Guid?)episode.Id).FirstOrDefault()))
            .SingleOrDefaultAsync(cancellationToken);
    }

    private async Task<(bool ProgressChanged, bool Completed)> AdvanceProgressAsync(Guid entryId, Guid? episodeId, long playedAt,
        CancellationToken cancellationToken)
    {
        var state = await db.MediaLibraryEntries.Where(entry => entry.Id == entryId)
            .Select(entry => new
            {
                Progress = entry.ProgressEpisodes ?? 0,
                entry.AioStreamsProgressResetAt,
                entry.Status,
                entry.MediaTitle!.EpisodeCount
            })
            .SingleAsync(cancellationToken);
        // The wire timestamp has second precision. A manual reset takes precedence in its own second.
        if (playedAt <= state.AioStreamsProgressResetAt) return (false, false);

        var resetAt = state.AioStreamsProgressResetAt;
        var completed = await (from watch in db.AioStreamsWatchEvents
                               join episode in db.MediaEpisodes on watch.MediaEpisodeId equals episode.Id
                               where watch.MediaLibraryEntryId == entryId && watch.Played
                                   && episode.EpisodeNumber > state.Progress && (resetAt == null || watch.At > resetAt)
                               select episode.EpisodeNumber).Distinct().Order().ToListAsync(cancellationToken);
        var next = state.Progress;
        foreach (var number in completed)
        {
            if (number != next + 1) break;
            next = number;
        }

        var progressChanged = next != state.Progress;
        var reachedFinalEpisode = state.EpisodeCount is > 0 && next >= state.EpisodeCount.Value
            && state.Status != MediaLibraryStatuses.Completed
            && (state.Progress < state.EpisodeCount.Value
                || await db.MediaEpisodes.AnyAsync(episode => episode.Id == episodeId
                    && episode.EpisodeNumber == state.EpisodeCount.Value, cancellationToken));
        if (!progressChanged && !reachedFinalEpisode) return (false, false);

        var now = clock.GetUtcNow();
        var updated = await db.MediaLibraryEntries.Where(entry => entry.Id == entryId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(entry => entry.ProgressEpisodes, next)
                .SetProperty(entry => entry.Status, entry => reachedFinalEpisode ? MediaLibraryStatuses.Completed : entry.Status)
                .SetProperty(entry => entry.LastLocalEditAt, now)
                .SetProperty(entry => entry.UpdatedAt, now)
                .SetProperty(entry => entry.LastMutationSource, MediaMutationSources.AioStreamsWatchState),
                cancellationToken) > 0;
        return (updated && progressChanged, updated && reachedFinalEpisode);
    }

    private static bool TryParseKitsuEpisode(string videoId, out int entry, out int episode)
    {
        entry = episode = 0;
        var parts = videoId.Split(':');
        return parts is ["kitsu", var title, var number]
            && int.TryParse(title, NumberStyles.None, CultureInfo.InvariantCulture, out entry) && entry > 0
            && int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out episode) && episode > 0
            && videoId == FormattableString.Invariant($"kitsu:{entry}:{episode}");
    }

    private sealed record WatchRoute(string? Type, string? MetaId, string VideoId, int? Season, int? Episode);

    private sealed record VerifiedImdbEntry(Guid Id, Guid TitleId, string Kind, string? Format, string ImdbId)
    {
        public bool IsMovie => Kind == MediaKinds.Movie || (Kind == MediaKinds.Anime && Format == MediaFormats.Movie);
    }

    private sealed record AnimeProviderLink(string Provider, string ExternalId);

    private sealed record AnimeEntryRoute(AioStreamsAnimeEnricher.AioStreamsMappings Identity,
        string? Imdb, Guid? ImdbEntryId = null, bool HasMixedImdbParent = false);

    private readonly record struct AnimeEntryRouteKey(
        int? SimklId,
        int? AniListId,
        int? MalId,
        string? Imdb,
        Guid? ImdbEntryId,
        bool HasMixedImdbParent)
    {
        public static AnimeEntryRouteKey From(AnimeEntryRoute route) => new(
            route.Identity.SimklId,
            route.Identity.AniListId,
            route.Identity.MalId,
            route.Imdb,
            route.ImdbEntryId,
            route.HasMixedImdbParent);
    }

    private sealed record AnimeEpisodeRoute(int Number, AnimeEntryRoute Entry);

    private sealed record BoundAnimeEntry(Guid Id, Guid TitleId, Guid? EpisodeId);

    private sealed record BoundEpisode(Guid EntryId, Guid? Id, AnimeEpisodeRoute? MissingAnimeEpisode = null,
        Guid? ImdbTvTitleId = null);

    private sealed record PairingInfo(int UserId, bool SyncLibraryWatchState);

    private sealed record CatalogMeta(
        string Id,
        string Type,
        string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Poster,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Background,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReleaseInfo,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Ids);

    private sealed record WatchCount(int Watched, int Total);

    private sealed record NextUpItem(
        string Type,
        string MetaId,
        string VideoId,
        int Season,
        int Episode,
        long At);

    private sealed record WatchedPayload(
        string[] Movies,
        string[] Episodes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SortedDictionary<string, WatchCount>? Counts,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NextUpItem[]? NextUp);

    private sealed class ImdbTvRoute
    {
        public Guid MediaTitleId { get; init; }
        public Guid MediaEpisodeId { get; init; }
        public int EpisodeNumber { get; init; }
        public required string ImdbId { get; init; }
        public int Season { get; init; }
        public int Episode { get; init; }
    }

    private sealed record ResumeItem(
        string Type, string MetaId, string VideoId,
        // AIOStreams falls back to the video ID for omitted coordinates.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Season,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Episode,
        long At, long PositionMs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? DurationMs)
    {
        public bool Played => false;
    }

    public sealed record PlaybackEvent(
        string? Id, string? Event, string? Scope, long At, string? MetaId, string? VideoId,
        int? Season, int? Episode, long? PositionMs, long? DurationMs, bool? Played);
}
