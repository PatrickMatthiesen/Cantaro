using System.Data;
using System.Data.Common;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed class CantaroSearchService(
    ApplicationDbContext dbContext,
    IMediaProviderRegistry mediaProviderRegistry,
    MediaProviderSearchCache mediaProviderSearchCache,
    MediaCatalogCanonicalizationService catalogCanonicalizationService,
    ILogger<CantaroSearchService> logger,
    IServiceScopeFactory? serviceScopeFactory = null)
{
    public const int DefaultLimitPerGroup = 6;
    public const int MaximumLimitPerGroup = 20;
    public const int MaximumQueryLength = 200;

    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly IMediaProviderRegistry _mediaProviderRegistry = mediaProviderRegistry;
    private readonly MediaProviderSearchCache _mediaProviderSearchCache = mediaProviderSearchCache;
    private readonly MediaCatalogCanonicalizationService _catalogCanonicalizationService = catalogCanonicalizationService;
    private readonly ILogger<CantaroSearchService> _logger = logger;
    private readonly IServiceScopeFactory? _serviceScopeFactory = serviceScopeFactory;

    public async Task<SearchResponseDto> SearchAsync(
        int userId,
        string query,
        int limitPerGroup,
        bool includeDiscovery,
        CancellationToken cancellationToken)
    {
        var normalizedQuery = query.Trim();
        var normalizedLower = normalizedQuery.ToLowerInvariant();
        var queryTokens = normalizedLower.Split(
            ' ',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var limit = Math.Clamp(limitPerGroup, 1, MaximumLimitPerGroup);

        var songs = await ExecuteGroupAsync(
            "songs",
            () => SearchSongsAsync(userId, normalizedLower, queryTokens, limit, cancellationToken),
            cancellationToken);
        var playlists = await ExecuteGroupAsync(
            "playlists",
            () => SearchPlaylistsAsync(userId, normalizedLower, queryTokens, limit, cancellationToken),
            cancellationToken);
        var media = await ExecuteGroupAsync(
            "media",
            () => SearchMediaAsync(
                userId,
                normalizedQuery,
                normalizedLower,
                queryTokens,
                limit,
                includeDiscovery,
                cancellationToken),
            cancellationToken);

        return new SearchResponseDto
        {
            Query = normalizedQuery,
            Groups = new SearchGroupsDto
            {
                Songs = songs,
                Artists = new SearchGroupDto
                {
                    Status = SearchGroupStatuses.Unavailable,
                    Items = [],
                    Message = "Artist search will be available when artist detail pages are implemented."
                },
                Playlists = playlists,
                Media = media
            }
        };
    }

    private async Task<SearchGroupDto> SearchSongsAsync(
        int userId, string query, string[] queryTokens, int limit, CancellationToken cancellationToken)
    {
        if (!_dbContext.Database.IsRelational() || _dbContext.Database.CurrentTransaction is not null)
            return await SearchSongsCoreAsync(userId, query, queryTokens, limit, cancellationToken);

        // Keep the validated detached observations and their ranked results on
        // one snapshot, even if a match is changed by another request.
        return await _dbContext.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            var isolation = _dbContext.Database.IsNpgsql() ? IsolationLevel.RepeatableRead : IsolationLevel.Serializable;
            await using var transaction = await _dbContext.Database.BeginTransactionAsync(isolation, cancellationToken);
            var result = await SearchSongsCoreAsync(userId, query, queryTokens, limit, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        });
    }

    private async Task<SearchGroupDto> SearchSongsCoreAsync(
        int userId,
        string query,
        string[] queryTokens,
        int limit,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var normalizedQuery = TrackTextNormalizer.Normalize(query);
        var normalizedTokens = queryTokens.Select(TrackTextNormalizer.Normalize).Where(token => token.Length > 0).ToArray();
        var providerKeyCollation = _dbContext.Database.IsNpgsql() ? "C" : "BINARY";
        var currentPublicSources = ProviderCatalogPolicy.CurrentSources(_dbContext.ProviderCatalogItems.AsNoTracking(), now);
        var ownedInputs = ObservationInput.Eligible(_dbContext.TrackObservations.AsNoTracking(), now)
            .Where(input => input.OwnerUserId == userId);
        var detachedIds = await OwnedDetachedTrackInput.FindSearchIdsAsync(_dbContext, userId, now,
            input => input.InputKind == ObservationInputKind.Public
                ? normalizedTokens.Length > 0
                    && normalizedTokens.All(token =>
                        input.ProviderCatalogItem!.NormalizedTitle != null && input.ProviderCatalogItem.NormalizedTitle.Contains(token)
                        || input.ProviderCatalogItem.NormalizedArtist != null && input.ProviderCatalogItem.NormalizedArtist.Contains(token))
                : queryTokens.All(token =>
                    input.Title != null && input.Title.ToLower().Contains(token)
                    || input.Artist != null && input.Artist.ToLower().Contains(token)),
            cancellationToken);
        var entryRankSources = from entry in _dbContext.PlaylistEntries.AsNoTracking()
            join input in ownedInputs on entry.TrackObservationId equals (Guid?)input.Id
            where entry.Playlist!.UserId == userId
            select new
            {
                entry.Id, entry.TrackId, Priority = 0, Source = "", ExternalId = "",
                IsPublic = input.InputKind == ObservationInputKind.Public,
                Title = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedTitle : input.Title,
                Artist = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedArtist : input.Artist
            };
        var anchorRankSources = OwnedCandidateAnchorInput.Eligible(_dbContext, userId, now).Select(input => new
        {
            input.Id, TrackId = input.AnchorTrackId, Priority = 1, Source = input.CandidateSource, input.ExternalId,
            IsPublic = input.ProviderCatalogItemId != null,
            Title = input.ProviderCatalogItemId != null ? input.ProviderCatalogItem!.NormalizedTitle : input.Title,
            Artist = input.ProviderCatalogItemId != null ? input.ProviderCatalogItem!.NormalizedArtist : input.Artist
        });
        var rankDisplaySources = entryRankSources.Concat(anchorRankSources);
        if (detachedIds.Length > 0)
        {
            var detachedRankSources = ownedInputs.Where(input => detachedIds.Contains(input.Id)).Select(input => new
            {
                input.Id, input.TrackId, Priority = 2, Source = input.SourceType, input.ExternalId,
                IsPublic = input.InputKind == ObservationInputKind.Public,
                Title = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedTitle : input.Title,
                Artist = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedArtist : input.Artist
            });
            rankDisplaySources = rankDisplaySources.Concat(detachedRankSources);
        }
        var ownedSources = rankDisplaySources.Where(entry => entry.IsPublic
            ? normalizedTokens.Length > 0 && normalizedTokens.All(token =>
                (entry.Title != null && entry.Title.Contains(token))
                || (entry.Artist != null && entry.Artist.Contains(token)))
            : queryTokens.All(token =>
                (entry.Title != null && entry.Title.ToLower().Contains(token))
                || (entry.Artist != null && entry.Artist.ToLower().Contains(token))))
            .Select(entry => new
            {
                entry.Id, entry.TrackId, entry.Priority, entry.Source, entry.ExternalId,
                entry.Title, entry.Artist,
                Rank = entry.Title != null && entry.Title.ToLower() == (entry.IsPublic ? normalizedQuery : query) ? 0
                    : entry.Title != null && entry.Title.ToLower().StartsWith(entry.IsPublic ? normalizedQuery : query) ? 1
                    : entry.Title != null && entry.Title.ToLower().Contains(entry.IsPublic ? normalizedQuery : query) ? 2
                    : entry.Artist != null && entry.Artist.ToLower() == (entry.IsPublic ? normalizedQuery : query) ? 3
                    : entry.Artist != null && entry.Artist.ToLower().StartsWith(entry.IsPublic ? normalizedQuery : query) ? 4 : 5
            });
        var matchingTrackQuery = _dbContext.Tracks.AsNoTracking()
            .Where(track => track.PlaylistEntries.Any(entry => entry.Playlist!.UserId == userId))
            .Where(track =>
                (normalizedTokens.Length > 0 && currentPublicSources.Any(source =>
                    source.TrackId == track.Id
                    && normalizedTokens.All(token =>
                        (source.NormalizedTitle != null && source.NormalizedTitle.Contains(token))
                        || (source.NormalizedArtist != null && source.NormalizedArtist.Contains(token)))))
                || ownedSources.Any(entry => entry.TrackId == track.Id))
            .Select(track => new
            {
                track.Id,
                PublicSourceId = currentPublicSources.Where(source => source.TrackId == track.Id)
                    .OrderBy(source => EF.Functions.Collate(source.SourceType, providerKeyCollation))
                    .ThenBy(source => EF.Functions.Collate(source.ExternalId, providerKeyCollation))
                    .Select(source => (Guid?)source.Id).FirstOrDefault(),
                OwnedRank = ownedSources.Where(entry => entry.TrackId == track.Id)
                    .OrderBy(entry => entry.Rank).Select(entry => (int?)entry.Rank).FirstOrDefault(),
                OwnedTitle = ownedSources.Where(entry => entry.TrackId == track.Id)
                    .OrderBy(entry => entry.Rank).ThenBy(entry => entry.Priority)
                    .ThenBy(entry => EF.Functions.Collate(entry.Source, providerKeyCollation))
                    .ThenBy(entry => EF.Functions.Collate(entry.ExternalId, providerKeyCollation)).ThenBy(entry => entry.Id)
                    .Select(entry => entry.Title).FirstOrDefault()
            });

        var candidates = await (
                from track in matchingTrackQuery
                join publicSource in _dbContext.ProviderCatalogItems.AsNoTracking()
                    on track.PublicSourceId equals (Guid?)publicSource.Id into publicGroup
                from publicSource in publicGroup.DefaultIfEmpty()
                select new
                {
                    track.Id,
                    track.PublicSourceId,
                    PublicTitle = publicSource != null ? publicSource.NormalizedTitle : null,
                    PublicArtist = publicSource != null ? publicSource.NormalizedArtist : null,
                    track.OwnedTitle,
                    HasOwnedMatch = track.OwnedRank != null,
                    OwnedRank = track.OwnedRank ?? 5
                })
            .Select(candidate => new
            {
                candidate.Id,
                candidate.PublicSourceId,
                candidate.PublicTitle,
                candidate.PublicArtist,
                candidate.OwnedTitle,
                candidate.HasOwnedMatch,
                candidate.OwnedRank,
                PublicMatches = normalizedTokens.Length > 0 && normalizedTokens.All(token =>
                    (candidate.PublicTitle != null && candidate.PublicTitle.Contains(token))
                    || (candidate.PublicArtist != null && candidate.PublicArtist.Contains(token))),
                PublicRank = candidate.PublicTitle != null && candidate.PublicTitle == normalizedQuery ? 0
                    : candidate.PublicTitle != null && candidate.PublicTitle.StartsWith(normalizedQuery) ? 1
                    : candidate.PublicTitle != null && candidate.PublicTitle.Contains(normalizedQuery) ? 2
                    : candidate.PublicArtist != null && candidate.PublicArtist == normalizedQuery ? 3
                    : candidate.PublicArtist != null && candidate.PublicArtist.StartsWith(normalizedQuery) ? 4 : 5
            })
            .Where(candidate => candidate.PublicMatches || candidate.HasOwnedMatch)
            .OrderBy(candidate => candidate.PublicRank < candidate.OwnedRank ? candidate.PublicRank : candidate.OwnedRank)
            .ThenBy(candidate => !candidate.PublicMatches || candidate.OwnedRank < candidate.PublicRank
                ? candidate.OwnedTitle : candidate.PublicTitle)
            .ThenBy(candidate => candidate.Id)
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = candidates.Count > limit;
        var pageCandidates = candidates.Take(limit).ToList();
        var publicDisplayIds = pageCandidates
            .Where(candidate => candidate.PublicMatches && candidate.PublicRank <= candidate.OwnedRank && candidate.PublicSourceId != null)
            .Select(candidate => candidate.PublicSourceId!.Value)
            .Distinct()
            .ToArray();
        var publicFactsById = publicDisplayIds.Length == 0
            ? new Dictionary<Guid, string?>()
            : await _dbContext.ProviderCatalogItems.AsNoTracking()
                .Where(item => publicDisplayIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, item => (string?)item.FactsJson, cancellationToken);

        var ownedDisplayTrackIds = pageCandidates
            .Where(candidate => !candidate.PublicMatches || candidate.OwnedRank < candidate.PublicRank)
            .Select(candidate => candidate.Id)
            .Distinct()
            .ToArray();
        Dictionary<Guid, OwnedSongDisplay> ownedDisplayByTrackId;
        if (ownedDisplayTrackIds.Length == 0)
        {
            ownedDisplayByTrackId = new Dictionary<Guid, OwnedSongDisplay>();
        }
        else
        {
            var entryDisplaySources = from entry in _dbContext.PlaylistEntries.AsNoTracking()
                join input in ownedInputs on entry.TrackObservationId equals (Guid?)input.Id
                where entry.Playlist!.UserId == userId
                    && entry.TrackId != null
                    && ownedDisplayTrackIds.Contains(entry.TrackId.Value)
                select new
                {
                    entry.Id, TrackId = entry.TrackId!.Value, Priority = 0, Source = "", ExternalId = "",
                    IsPublic = input.InputKind == ObservationInputKind.Public,
                    Title = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedTitle : input.Title,
                    Artist = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedArtist : input.Artist,
                    Artwork = input.InputKind == ObservationInputKind.Private ? input.ThumbnailUrl : null,
                    Facts = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.FactsJson : null
                };
            var anchorDisplaySources = OwnedCandidateAnchorInput.Eligible(_dbContext, userId, now)
                .Where(input => input.AnchorTrackId != null && ownedDisplayTrackIds.Contains(input.AnchorTrackId.Value))
                .Select(input => new
                {
                    input.Id, TrackId = input.AnchorTrackId!.Value, Priority = 1, Source = input.CandidateSource, input.ExternalId,
                    IsPublic = input.ProviderCatalogItemId != null,
                    Title = input.ProviderCatalogItemId != null ? input.ProviderCatalogItem!.NormalizedTitle : input.Title,
                    Artist = input.ProviderCatalogItemId != null ? input.ProviderCatalogItem!.NormalizedArtist : input.Artist,
                    Artwork = (string?)null,
                    Facts = input.ProviderCatalogItemId != null ? input.ProviderCatalogItem!.FactsJson : null
                });
            var ownedDisplayUnion = entryDisplaySources.Concat(anchorDisplaySources);
            if (detachedIds.Length > 0)
            {
                var detachedDisplaySources = ownedInputs
                    .Where(input => detachedIds.Contains(input.Id)
                        && input.TrackId != null
                        && ownedDisplayTrackIds.Contains(input.TrackId.Value))
                    .Select(input => new
                    {
                        input.Id, TrackId = input.TrackId!.Value, Priority = 2, Source = input.SourceType, input.ExternalId,
                        IsPublic = input.InputKind == ObservationInputKind.Public,
                        Title = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedTitle : input.Title,
                        Artist = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.NormalizedArtist : input.Artist,
                        Artwork = input.InputKind == ObservationInputKind.Private ? input.ThumbnailUrl : null,
                        Facts = input.InputKind == ObservationInputKind.Public ? input.ProviderCatalogItem!.FactsJson : null
                    });
                ownedDisplayUnion = ownedDisplayUnion.Concat(detachedDisplaySources);
            }

            var matchingOwnedDisplays = await ownedDisplayUnion
                .Where(entry => entry.IsPublic
                    ? normalizedTokens.Length > 0 && normalizedTokens.All(token =>
                        (entry.Title != null && entry.Title.Contains(token))
                        || (entry.Artist != null && entry.Artist.Contains(token)))
                    : queryTokens.All(token =>
                        (entry.Title != null && entry.Title.ToLower().Contains(token))
                        || (entry.Artist != null && entry.Artist.ToLower().Contains(token))))
                .Select(entry => new OwnedSongDisplay(
                    entry.TrackId,
                    entry.Id,
                    entry.Title != null && entry.Title.ToLower() == (entry.IsPublic ? normalizedQuery : query) ? 0
                        : entry.Title != null && entry.Title.ToLower().StartsWith(entry.IsPublic ? normalizedQuery : query) ? 1
                        : entry.Title != null && entry.Title.ToLower().Contains(entry.IsPublic ? normalizedQuery : query) ? 2
                        : entry.Artist != null && entry.Artist.ToLower() == (entry.IsPublic ? normalizedQuery : query) ? 3
                        : entry.Artist != null && entry.Artist.ToLower().StartsWith(entry.IsPublic ? normalizedQuery : query) ? 4 : 5,
                    entry.Priority,
                    entry.Source,
                    entry.ExternalId,
                    entry.Title,
                    entry.Artist,
                    entry.Artwork,
                    entry.Facts))
                .ToListAsync(cancellationToken);

            ownedDisplayByTrackId = matchingOwnedDisplays
                .GroupBy(entry => entry.TrackId)
                .ToDictionary(
                    group => group.Key,
                    group => group
                        .OrderBy(entry => entry.Rank)
                        .ThenBy(entry => entry.Priority)
                        .ThenBy(entry => entry.Source, StringComparer.Ordinal)
                        .ThenBy(entry => entry.ExternalId, StringComparer.Ordinal)
                        .ThenBy(entry => entry.Id)
                        .First());
        }

        var items = pageCandidates.Select(candidate =>
        {
            var useOwned = !candidate.PublicMatches || candidate.OwnedRank < candidate.PublicRank;
            var ownedDisplay = useOwned ? ownedDisplayByTrackId.GetValueOrDefault(candidate.Id) : null;
            var displayFacts = useOwned
                ? ownedDisplay?.Facts
                : candidate.PublicSourceId is { } publicId ? publicFactsById.GetValueOrDefault(publicId) : null;
            ProviderCatalogFacts? facts = null;
            try
            {
                if (displayFacts is not null)
                    facts = JsonSerializer.Deserialize<ProviderCatalogFacts>(displayFacts);
            }
            catch (JsonException) { }
            if (string.IsNullOrWhiteSpace(facts?.Title)) facts = null;
            return new SearchResultDto
            {
                EntityType = "song",
                Id = $"track:{candidate.Id}",
                Title = facts?.Title ?? (useOwned ? ownedDisplay?.Title ?? candidate.OwnedTitle : candidate.PublicTitle) ?? "Unknown song",
                Subtitle = facts?.Artist ?? (facts?.ArtistCredits.Count > 0
                    ? string.Join(", ", facts.ArtistCredits.Select(credit => credit.Name)) : null) ?? (useOwned ? ownedDisplay?.Artist : candidate.PublicArtist),
                Detail = facts?.Albums.FirstOrDefault(album => !string.IsNullOrWhiteSpace(album)),
                ArtworkUrl = facts?.ThumbnailUrl ?? (useOwned ? ownedDisplay?.Artwork : null),
                CanonicalRoute = $"/music/songs/{Uri.EscapeDataString($"track:{candidate.Id}")}"
            };
        }).ToList();

        return Successful(items, hasMore);
    }

    private async Task<SearchGroupDto> SearchPlaylistsAsync(
        int userId,
        string query,
        string[] queryTokens,
        int limit,
        CancellationToken cancellationToken)
    {
        var candidates = await _dbContext.Playlists
            .AsNoTracking()
            .Where(playlist => playlist.UserId == userId)
            .Where(playlist => queryTokens.All(token =>
                playlist.Name.ToLower().Contains(token)
                || (playlist.Description != null && playlist.Description.ToLower().Contains(token))))
            .OrderBy(playlist =>
                playlist.Name.ToLower() == query ? 0 :
                playlist.Name.ToLower().StartsWith(query) ? 1 :
                playlist.Name.ToLower().Contains(query) ? 2 : 3)
            .ThenBy(playlist => playlist.Name)
            .ThenBy(playlist => playlist.Id)
            .Select(playlist => new
            {
                playlist.Id,
                playlist.Name,
                playlist.Description,
                EntryCount = playlist.Entries.Count
            })
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = candidates.Count > limit;
        var items = candidates.Take(limit).Select(playlist => new SearchResultDto
        {
            EntityType = "playlist",
            Id = playlist.Id.ToString(),
            Title = playlist.Name,
            Subtitle = playlist.Description,
            Detail = playlist.EntryCount == 1 ? "1 song" : $"{playlist.EntryCount} songs",
            CanonicalRoute = $"/music/playlists/{playlist.Id}"
        }).ToList();

        return Successful(items, hasMore);
    }

    private async Task<SearchGroupDto> SearchMediaAsync(
        int userId,
        string displayQuery,
        string query,
        string[] queryTokens,
        int limit,
        bool includeDiscovery,
        CancellationToken cancellationToken)
    {
        var connectedProviderIds = await GetConnectedProviderIdsAsync(userId, cancellationToken);
        var canonicalCandidates = await _dbContext.MediaTitles
            .AsNoTracking()
            .Where(title =>
                title.LibraryEntries.Any(entry => entry.UserId == userId)
                || title.ProviderLinks.Any(link => connectedProviderIds.Contains(link.Provider)))
            .Where(title => queryTokens.All(token =>
                title.CanonicalTitle.ToLower().Contains(token)
                || (title.OriginalTitle != null && title.OriginalTitle.ToLower().Contains(token))
                || (title.SortTitle != null && title.SortTitle.ToLower().Contains(token))
                || title.Synonyms.Any(synonym => synonym.ToLower().Contains(token))))
            .OrderBy(title =>
                title.CanonicalTitle.ToLower() == query ? 0 :
                title.CanonicalTitle.ToLower().StartsWith(query) ? 1 :
                title.CanonicalTitle.ToLower().Contains(query) ? 2 :
                title.OriginalTitle != null && title.OriginalTitle.ToLower() == query ? 3 :
                title.OriginalTitle != null && title.OriginalTitle.ToLower().StartsWith(query) ? 4 : 5)
            .ThenBy(title => title.CanonicalTitle)
            .ThenBy(title => title.Id)
            .Select(title => new CanonicalMediaCandidate(
                title.Id,
                title.CanonicalTitle,
                title.MediaKind,
                title.StartYear,
                title.PosterUrl))
            .Take(limit + 1)
            .ToListAsync(cancellationToken);

        var hasMore = canonicalCandidates.Count > limit;
        var items = await BuildCanonicalMediaItemsAsync(
            userId,
            canonicalCandidates.Take(limit).ToList(),
            connectedProviderIds,
            cancellationToken);

        if (!includeDiscovery)
        {
            return Successful(items, hasMore);
        }

        var discovery = await DiscoverProviderMediaAsync(
            userId,
            displayQuery,
            limit,
            connectedProviderIds,
            cancellationToken);

        IReadOnlyDictionary<MediaCatalogIdentity, Guid> canonicalIds;
        try
        {
            canonicalIds = await _catalogCanonicalizationService.CanonicalizeAsync(
                discovery.Results.Select(item => new MediaCatalogSearchCandidate(item.ProviderId, item.Result)).ToArray(),
                cancellationToken);
        }
        catch (Exception exception) when (exception is DbUpdateException or DbException or TimeoutException)
        {
            _logger.LogWarning(exception, "Media discovery catalog persistence failed.");
            return new SearchGroupDto
            {
                Status = items.Count > 0 ? SearchGroupStatuses.Ok : SearchGroupStatuses.Failed,
                Items = items,
                HasMore = hasMore,
                Message = "Discovered media could not be saved. Try the search again."
            };
        }

        var linkedTitleIds = canonicalIds.Values.Distinct().ToList();
        var firstDiscoveryPositionByCanonicalId = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var position = 0; position < discovery.Results.Count; position++)
        {
            var discovered = discovery.Results[position];
            var identity = MediaCatalogIdentity.Create(discovered.ProviderId, discovered.Result.ProviderMediaId);
            if (canonicalIds.TryGetValue(identity, out var titleId))
            {
                firstDiscoveryPositionByCanonicalId.TryAdd($"media-title:{titleId}", position);
            }
        }

        var prioritizedItems = items
            .Where(item => item.IsInLibrary == true || !firstDiscoveryPositionByCanonicalId.ContainsKey(item.Id))
            .ToList();
        var mergedCandidates = new List<SearchResultDto>(prioritizedItems);
        var seenCanonicalIds = prioritizedItems
            .Select(item => item.Id)
            .Where(id => id.StartsWith("media-title:", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        var linkedTitles = linkedTitleIds.Count == 0
            ? []
            : await _dbContext.MediaTitles
                .AsNoTracking()
                .Where(title => linkedTitleIds.Contains(title.Id))
                .Select(title => new CanonicalMediaCandidate(
                    title.Id,
                    title.CanonicalTitle,
                    title.MediaKind,
                    title.StartYear,
                    title.PosterUrl))
                .ToListAsync(cancellationToken);
        var linkedItems = await BuildCanonicalMediaItemsAsync(
            userId,
            linkedTitles,
            connectedProviderIds,
            cancellationToken);
        foreach (var linkedItem in linkedItems
            .OrderBy(item => item.Title.ToLowerInvariant() == query ? 0 :
                item.Title.ToLowerInvariant().StartsWith(query, StringComparison.Ordinal) ? 1 :
                item.Title.ToLowerInvariant().Contains(query, StringComparison.Ordinal) ? 2 : 5)
            .ThenBy(item => firstDiscoveryPositionByCanonicalId.GetValueOrDefault(item.Id, int.MaxValue)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (seenCanonicalIds.Add(linkedItem.Id)) mergedCandidates.Add(linkedItem);
        }

        hasMore = hasMore || mergedCandidates.Count > limit || discovery.HasMore;
        var allProvidersFailed = discovery.ConnectedProviderCount > 0
            && discovery.FailedProviderCount == discovery.ConnectedProviderCount;
        if (mergedCandidates.Count == 0 && allProvidersFailed)
        {
            return new SearchGroupDto
            {
                Status = SearchGroupStatuses.Failed,
                Items = [],
                Message = "Connected media providers could not be searched."
            };
        }

        var result = Successful(mergedCandidates.Take(limit).ToList(), hasMore);
        if (discovery.FailedProviderCount > 0)
        {
            result = new SearchGroupDto
            {
                Status = result.Status,
                Items = result.Items,
                HasMore = result.HasMore,
                Message = discovery.FailedProviderCount == 1
                    ? "One connected media provider could not be searched."
                    : $"{discovery.FailedProviderCount} connected media providers could not be searched."
            };
        }

        return result;
    }

    private async Task<List<SearchResultDto>> BuildCanonicalMediaItemsAsync(
        int userId,
        IReadOnlyList<CanonicalMediaCandidate> candidates,
        IReadOnlyCollection<string> connectedProviderIds,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        var titleIds = candidates.Select(candidate => candidate.Id).Distinct().ToList();
        var libraryEntries = await _dbContext.MediaLibraryEntries
            .AsNoTracking()
            .Where(entry => entry.UserId == userId && titleIds.Contains(entry.MediaTitleId))
            .Select(entry => new MediaLibrarySearchState(
                entry.MediaTitleId,
                entry.Id,
                entry.Status,
                entry.ProviderBindings.Any(binding => binding.ConnectedServiceAccountId != null),
                entry.UpdatedAt))
            .ToListAsync(cancellationToken);
        var libraryStateByTitle = libraryEntries
            .GroupBy(entry => entry.MediaTitleId)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderByDescending(entry => entry.IsConnected)
                    .ThenByDescending(entry => entry.UpdatedAt)
                    .ThenBy(entry => entry.LibraryEntryId)
                    .First());

        return candidates.Select(candidate =>
        {
            libraryStateByTitle.TryGetValue(candidate.Id, out var libraryState);
            var route = $"/media/{candidate.Id}";

            return new SearchResultDto
            {
                EntityType = "media",
                Id = $"media-title:{candidate.Id}",
                Title = candidate.CanonicalTitle,
                Subtitle = BuildMediaSubtitle(candidate.MediaKind, candidate.StartYear),
                Detail = libraryState?.Status,
                ArtworkUrl = candidate.PosterUrl,
                CanonicalRoute = route,
                MediaKind = candidate.MediaKind,
                IsInLibrary = libraryState is not null,
                LibraryStatus = libraryState?.Status
            };
        }).ToList();
    }

    private async Task<ProviderDiscoveryResult> DiscoverProviderMediaAsync(
        int userId,
        string query,
        int limit,
        IReadOnlyList<string> connectedProviderIds,
        CancellationToken cancellationToken)
    {
        if (connectedProviderIds.Count == 0)
        {
            return new ProviderDiscoveryResult([], 0, 0, false);
        }

        var providerLimit = Math.Min(limit + 1, MaximumLimitPerGroup + 1);
        ProviderSearchOutcome[] outcomes;
        if (connectedProviderIds.Count > 1 && _serviceScopeFactory is not null)
        {
            outcomes = await Task.WhenAll(connectedProviderIds.Select(providerId =>
                SearchSingleProviderAsync(userId, providerId, query, providerLimit, useDedicatedScope: true, cancellationToken)));
        }
        else
        {
            outcomes = new ProviderSearchOutcome[connectedProviderIds.Count];
            for (var index = 0; index < connectedProviderIds.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                outcomes[index] = await SearchSingleProviderAsync(
                    userId,
                    connectedProviderIds[index],
                    query,
                    providerLimit,
                    useDedicatedScope: false,
                    cancellationToken);
            }
        }

        var results = new List<ProviderDiscoveryItem>();
        var failedProviderCount = 0;
        var hasMore = false;
        foreach (var outcome in outcomes)
        {
            if (outcome.Failed)
            {
                failedProviderCount++;
                continue;
            }

            hasMore |= outcome.Results.Count > limit;
            foreach (var result in outcome.Results)
            {
                results.Add(new ProviderDiscoveryItem(outcome.ProviderId, result));
            }
        }

        return new ProviderDiscoveryResult(
            results,
            connectedProviderIds.Count,
            failedProviderCount,
            hasMore);
    }

    private async Task<ProviderSearchOutcome> SearchSingleProviderAsync(
        int userId,
        string providerId,
        string query,
        int providerLimit,
        bool useDedicatedScope,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (!_mediaProviderSearchCache.TryGet(
                userId,
                providerId,
                query,
                providerLimit,
                out var providerResults))
            {
                IReadOnlyList<MediaProviderSearchResult> resultsFromProvider;
                if (useDedicatedScope && _serviceScopeFactory is not null)
                {
                    await using var scope = _serviceScopeFactory.CreateAsyncScope();
                    var scopedRegistry = scope.ServiceProvider.GetRequiredService<IMediaProviderRegistry>();
                    resultsFromProvider = await scopedRegistry.GetRequired(providerId).SearchAsync(
                        userId,
                        new MediaCatalogSearchRequest
                        {
                            Query = query,
                            Limit = providerLimit
                        },
                        cancellationToken);
                }
                else
                {
                    resultsFromProvider = await _mediaProviderRegistry.GetRequired(providerId).SearchAsync(
                        userId,
                        new MediaCatalogSearchRequest
                        {
                            Query = query,
                            Limit = providerLimit
                        },
                        cancellationToken);
                }

                providerResults = MediaProviderSearchCache.CreatePublicProjection(resultsFromProvider);
                _mediaProviderSearchCache.Set(userId, providerId, query, providerLimit, providerResults);
            }

            return new ProviderSearchOutcome(providerId, providerResults, Failed: false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            _logger.LogWarning(
                exception,
                "Connected media provider {ProviderId} search failed.",
                providerId);
            return new ProviderSearchOutcome(providerId, [], Failed: true);
        }
    }

    private async Task<List<string>> GetConnectedProviderIdsAsync(
        int userId,
        CancellationToken cancellationToken)
    {
        var supportedProviderIds = _mediaProviderRegistry
            .GetSupportedProviderIds()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connectedServices = await _dbContext.ConnectedServiceAccounts
            .AsNoTracking()
            .Where(account =>
                account.UserId == userId
                && account.ConnectionState == "connected")
            .Select(account => account.Service)
            .ToListAsync(cancellationToken);

        return connectedServices
            .Where(supportedProviderIds.Contains)
            .Select(service => _mediaProviderRegistry.GetRequired(service).ProviderId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(providerId => providerId)
            .ToList();
    }

    private async Task<SearchGroupDto> ExecuteGroupAsync(
        string groupName,
        Func<Task<SearchGroupDto>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is DbException or TimeoutException)
        {
            _logger.LogWarning(exception, "Cantaro search group {SearchGroup} failed.", groupName);
            return new SearchGroupDto
            {
                Status = SearchGroupStatuses.Failed,
                Items = [],
                Message = "This result group is temporarily unavailable."
            };
        }
    }

    private static SearchGroupDto Successful(IReadOnlyList<SearchResultDto> items, bool hasMore) => new()
    {
        Status = SearchGroupStatuses.Ok,
        Items = items,
        HasMore = hasMore
    };

    private static string BuildMediaSubtitle(string mediaKind, int? startYear) =>
        startYear is null ? mediaKind : $"{mediaKind} · {startYear}";

    private sealed record CanonicalMediaCandidate(
        Guid Id,
        string CanonicalTitle,
        string MediaKind,
        int? StartYear,
        string? PosterUrl);

    private sealed record MediaLibrarySearchState(
        Guid MediaTitleId,
        Guid LibraryEntryId,
        string Status,
        bool IsConnected,
        DateTimeOffset UpdatedAt);

    private sealed record OwnedSongDisplay(
        Guid TrackId,
        Guid Id,
        int Rank,
        int Priority,
        string Source,
        string ExternalId,
        string? Title,
        string? Artist,
        string? Artwork,
        string? Facts);

    private sealed record ProviderSearchOutcome(
        string ProviderId,
        IReadOnlyList<CachedMediaProviderSearchResult> Results,
        bool Failed);

    private sealed record ProviderDiscoveryItem(
        string ProviderId,
        CachedMediaProviderSearchResult Result);

    private sealed record ProviderDiscoveryResult(
        IReadOnlyList<ProviderDiscoveryItem> Results,
        int ConnectedProviderCount,
        int FailedProviderCount,
        bool HasMore);
}
