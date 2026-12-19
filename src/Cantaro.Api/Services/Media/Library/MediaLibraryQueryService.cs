using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public class MediaLibraryQueryOptions
{
    public string? Query { get; set; }
    public string? Status { get; set; }
    public string? MediaKind { get; set; }
    public string? Collection { get; set; }
    public string? Format { get; set; }
    public string? Provider { get; set; }
    public string? ProviderListName { get; set; }
    public string SortBy { get; set; } = "updatedAt";
    public string SortDir { get; set; } = "desc";
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 25;
}

public class MediaLibraryQueryService(ApplicationDbContext dbContext)
{
    private readonly ApplicationDbContext _dbContext = dbContext;

    public async Task<MediaLibraryPageDto> GetLibraryAsync(
        int userId,
        MediaLibraryQueryOptions options,
        CancellationToken cancellationToken)
    {
        var query = _dbContext.MediaLibraryEntries
            .AsNoTracking()
            .Where(entry => entry.UserId == userId);

        if (!string.IsNullOrWhiteSpace(options.Query))
        {
            var searchTerm = options.Query.Trim().ToLowerInvariant();
            query = query.Where(entry =>
                (entry.MediaTitle != null
                    && (entry.MediaTitle.CanonicalTitle.ToLower().Contains(searchTerm)
                        || (entry.MediaTitle.OriginalTitle != null && entry.MediaTitle.OriginalTitle.ToLower().Contains(searchTerm))
                        || (entry.MediaTitle.SortTitle != null && entry.MediaTitle.SortTitle.ToLower().Contains(searchTerm))))
                || entry.ProviderBindings.Any(binding =>
                    binding.MediaProviderLink != null
                    && binding.MediaProviderLink.ExternalId.ToLower().Contains(searchTerm)));
        }

        if (!string.IsNullOrWhiteSpace(options.Status))
        {
            query = query.Where(entry => entry.Status == options.Status);
        }

        if (!string.IsNullOrWhiteSpace(options.MediaKind))
        {
            query = query.Where(entry => entry.MediaTitle != null && entry.MediaTitle.MediaKind == options.MediaKind);
        }

        if (!string.IsNullOrWhiteSpace(options.Collection))
        {
            query = options.Collection.Trim().ToLowerInvariant() switch
            {
                "film-tv" => query.Where(entry => entry.MediaTitle != null
                    && (entry.MediaTitle.MediaKind == MediaKinds.Anime
                        || entry.MediaTitle.MediaKind == MediaKinds.Movie
                        || entry.MediaTitle.MediaKind == MediaKinds.Series)),
                "anime" => query.Where(entry => entry.MediaTitle != null
                    && entry.MediaTitle.MediaKind == MediaKinds.Anime),
                "manga" => query.Where(entry => entry.MediaTitle != null
                    && (entry.MediaTitle.MediaKind == "oneShot"
                        || (entry.MediaTitle.MediaKind == MediaKinds.Manga
                            && (entry.MediaTitle.Format == null
                                || entry.MediaTitle.Format.ToLower() != MediaFormats.Novel)))),
                "books" => query.Where(entry => entry.MediaTitle != null
                    && (entry.MediaTitle.MediaKind == "lightNovel"
                        || (entry.MediaTitle.MediaKind == MediaKinds.Manga
                            && entry.MediaTitle.Format != null
                            && entry.MediaTitle.Format.ToLower() == MediaFormats.Novel))),
                _ => query.Where(_ => false)
            };
        }

        if (!string.IsNullOrWhiteSpace(options.Format))
        {
            var format = options.Format.Trim().ToLowerInvariant();
            query = query.Where(entry => entry.MediaTitle != null
                && entry.MediaTitle.Format != null
                && entry.MediaTitle.Format.ToLower() == format);
        }

        if (!string.IsNullOrWhiteSpace(options.Provider))
        {
            query = query.Where(entry => entry.ProviderBindings.Any(binding =>
                binding.MediaProviderLink != null && binding.MediaProviderLink.Provider == options.Provider));
        }

        var availableProviderListNames = await query
            .SelectMany(entry => entry.ProviderBindings)
            .SelectMany(binding => binding.ProviderListMemberships)
            .Select(membership => membership.Name)
            .Distinct()
            .OrderBy(name => name)
            .ToListAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.ProviderListName))
        {
            query = query.Where(entry => entry.ProviderBindings.Any(binding =>
                binding.ProviderListMemberships.Any(membership => membership.Name == options.ProviderListName)));
        }

        var totalCount = await query.CountAsync(cancellationToken);
        var page = Math.Max(1, options.Page);
        var pageSize = Math.Clamp(options.PageSize, 1, 100);
        var skip = (int)Math.Min((long)(page - 1) * pageSize, int.MaxValue);

        List<MediaLibraryEntry> entries;
        if (totalCount == 0 || skip >= totalCount)
        {
            entries = [];
        }
        else
        {
            var pageQuery = query
                .AsSplitQuery()
                .Include(entry => entry.MediaTitle)
                .Include(entry => entry.ProviderBindings)
                    .ThenInclude(binding => binding.MediaProviderLink)
                .Include(entry => entry.ProviderBindings)
                    .ThenInclude(binding => binding.ProviderListMemberships);

            if (string.Equals(_dbContext.Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
            {
                var allFiltered = await pageQuery.ToListAsync(cancellationToken);
                entries = ApplyEnumerableSort(allFiltered, options.SortBy, options.SortDir)
                    .Skip(skip)
                    .Take(pageSize)
                    .ToList();
            }
            else
            {
                entries = await ApplyQueryableSort(pageQuery, options.SortBy, options.SortDir)
                    .Skip(skip)
                    .Take(pageSize)
                    .ToListAsync(cancellationToken);
            }
        }

        var titleIds = entries.Select(entry => entry.MediaTitleId).Distinct().ToArray();
        var availableCounts = await GetAvailableReleasedCountsAsync(userId, titleIds, cancellationToken);

        return new MediaLibraryPageDto
        {
            Items = entries
                .Select(entry => MapListItem(entry, availableCounts.GetValueOrDefault(entry.MediaTitleId)))
                .ToList(),
            AvailableProviderListNames = availableProviderListNames,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize,
            TotalPages = totalCount == 0 ? 0 : (int)Math.Ceiling((double)totalCount / pageSize)
        };
    }

    public async Task<MediaTitleDetailDto?> GetMediaTitleAsync(
        Guid mediaTitleId,
        CancellationToken cancellationToken)
    {
        var title = await _dbContext.MediaTitles
            .AsNoTracking()
            .Include(item => item.ProviderLinks)
            .FirstOrDefaultAsync(item => item.Id == mediaTitleId, cancellationToken);
        return title is null ? null : MapTitle(title);
    }

    public async Task<MediaViewerStateDto?> GetViewerStateAsync(
        int userId,
        Guid mediaTitleId,
        CancellationToken cancellationToken)
    {
        var entry = await _dbContext.MediaLibraryEntries
            .AsNoTracking()
            .AsSplitQuery()
            .Include(item => item.ProviderBindings)
                .ThenInclude(binding => binding.MediaProviderLink)
            .Include(item => item.ProviderBindings)
                .ThenInclude(binding => binding.ProviderListMemberships)
            .FirstOrDefaultAsync(
                item => item.UserId == userId && item.MediaTitleId == mediaTitleId,
                cancellationToken);
        return entry is null ? null : MapViewerState(entry);
    }

    private static IEnumerable<MediaLibraryEntry> ApplyEnumerableSort(
        IEnumerable<MediaLibraryEntry> entries,
        string sortBy,
        string sortDir)
    {
        var descending = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        return sortBy.ToLowerInvariant() switch
        {
            "title" => descending
                ? entries.OrderByDescending(entry => entry.MediaTitle?.CanonicalTitle ?? string.Empty)
                : entries.OrderBy(entry => entry.MediaTitle?.CanonicalTitle ?? string.Empty),
            "status" => descending
                ? entries.OrderByDescending(entry => entry.Status).ThenByDescending(entry => entry.UpdatedAt).ThenByDescending(entry => entry.Id)
                : entries.OrderBy(entry => entry.Status).ThenByDescending(entry => entry.UpdatedAt),
            "progress" => descending
                ? entries.OrderByDescending(entry => entry.ProgressEpisodes ?? entry.ProgressChapters ?? entry.ProgressVolumes)
                : entries.OrderBy(entry => entry.ProgressEpisodes ?? entry.ProgressChapters ?? entry.ProgressVolumes),
            _ => descending
                ? entries.OrderByDescending(entry => entry.UpdatedAt)
                : entries.OrderBy(entry => entry.UpdatedAt)
        };
    }

    private static IQueryable<MediaLibraryEntry> ApplyQueryableSort(
        IQueryable<MediaLibraryEntry> entries,
        string sortBy,
        string sortDir)
    {
        var descending = string.Equals(sortDir, "desc", StringComparison.OrdinalIgnoreCase);
        return sortBy.ToLowerInvariant() switch
        {
            "title" => descending
                ? entries.OrderByDescending(entry => entry.MediaTitle!.CanonicalTitle).ThenByDescending(entry => entry.Id)
                : entries.OrderBy(entry => entry.MediaTitle!.CanonicalTitle).ThenBy(entry => entry.Id),
            "status" => descending
                ? entries.OrderByDescending(entry => entry.Status).ThenByDescending(entry => entry.UpdatedAt).ThenByDescending(entry => entry.Id)
                : entries.OrderBy(entry => entry.Status).ThenByDescending(entry => entry.UpdatedAt).ThenBy(entry => entry.Id),
            "progress" => descending
                ? entries.OrderByDescending(entry => entry.ProgressEpisodes ?? entry.ProgressChapters ?? entry.ProgressVolumes ?? -1)
                    .ThenByDescending(entry => entry.UpdatedAt).ThenByDescending(entry => entry.Id)
                : entries.OrderBy(entry => entry.ProgressEpisodes ?? entry.ProgressChapters ?? entry.ProgressVolumes ?? -1)
                    .ThenByDescending(entry => entry.UpdatedAt).ThenBy(entry => entry.Id),
            _ => descending
                ? entries.OrderByDescending(entry => entry.UpdatedAt).ThenByDescending(entry => entry.Id)
                : entries.OrderBy(entry => entry.UpdatedAt).ThenBy(entry => entry.Id)
        };
    }

    private static MediaLibraryListItemDto MapListItem(MediaLibraryEntry entry, int? availableReleasedCount)
    {
        var title = entry.MediaTitle!;
        var primaryBinding = entry.ProviderBindings
            .OrderByDescending(binding => binding.ConnectedServiceAccountId is not null)
            .ThenByDescending(binding => binding.UpdatedAt)
            .FirstOrDefault();

        return new MediaLibraryListItemDto
        {
            Id = entry.Id,
            MediaTitleId = entry.MediaTitleId,
            CanonicalTitle = title.CanonicalTitle,
            OriginalTitle = title.OriginalTitle,
            PosterUrl = title.PosterUrl,
            MediaKind = title.MediaKind,
            Format = title.Format,
            Status = entry.Status,
            Score = entry.Score,
            ProgressEpisodes = entry.ProgressEpisodes,
            ProgressChapters = entry.ProgressChapters,
            ProgressVolumes = entry.ProgressVolumes,
            EpisodeCount = title.EpisodeCount,
            ChapterCount = title.ChapterCount,
            VolumeCount = title.VolumeCount,
            ReleasedCount = title.ReleasedCount,
            TotalKnownCount = title.TotalKnownCount,
            AvailableReleasedCount = availableReleasedCount,
            PrimaryProgressDimension = title.PrimaryProgressDimension,
            Provider = primaryBinding?.MediaProviderLink?.Provider ?? string.Empty,
            ProviderMediaId = primaryBinding?.MediaProviderLink?.ExternalId ?? string.Empty,
            ProviderListNames = entry.ProviderBindings
                .SelectMany(binding => binding.ProviderListMemberships)
                .Select(membership => membership.Name)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToList(),
            IsConnected = entry.ProviderBindings.Any(binding => binding.ConnectedServiceAccountId is not null),
            NextReleaseAt = title.NextReleaseAt,
            NextReleaseLabel = title.NextReleaseLabel,
            LastSyncedAt = entry.ProviderBindings.Max(binding => binding.LastSyncedAt),
            UpdatedAt = entry.UpdatedAt
        };
    }

    private static MediaTitleDetailDto MapTitle(MediaTitle title)
    {
        return new MediaTitleDetailDto
        {
            Id = title.Id,
            CanonicalTitle = title.CanonicalTitle,
            OriginalTitle = title.OriginalTitle,
            Synonyms = title.Synonyms,
            MediaKind = title.MediaKind,
            Format = title.Format,
            Synopsis = title.Synopsis,
            PosterUrl = title.PosterUrl,
            BackgroundUrl = title.BackgroundUrl,
            StartYear = title.StartYear,
            EpisodeCount = title.EpisodeCount,
            ChapterCount = title.ChapterCount,
            VolumeCount = title.VolumeCount,
            ReleasedCount = title.ReleasedCount,
            TotalKnownCount = title.TotalKnownCount,
            NextReleaseAt = title.NextReleaseAt,
            NextReleaseLabel = title.NextReleaseLabel,
            PrimaryProgressDimension = title.PrimaryProgressDimension,
            ReleaseStatusDimension = title.ReleaseStatusDimension,
            UpdatedAt = title.UpdatedAt,
            ProviderLinks = title.ProviderLinks
                .OrderBy(link => link.Provider, StringComparer.Ordinal)
                .Select(MapProviderLink)
                .ToList()
        };
    }

    private static MediaProviderLinkSummaryDto MapProviderLink(MediaProviderLink link)
    {
        var isSyncHeld = MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId);
        return new MediaProviderLinkSummaryDto
        {
            Id = link.Id,
            Provider = link.Provider,
            ExternalId = link.ExternalId,
            ExternalUrl = link.ExternalUrl,
            LinkSource = link.LinkSource,
            LastVerifiedAt = link.LastVerifiedAt,
            AvailabilityLinks = isSyncHeld ? [] : MediaProviderAvailabilitySnapshotCodec.Deserialize(link.AvailabilitySnapshot)
                .Select(MapAvailabilityLink).ToList(),
            AvailabilityLastVerifiedAt = isSyncHeld ? null : link.AvailabilityLastVerifiedAt
        };
    }

    private static MediaProviderAvailabilityLinkDto MapAvailabilityLink(MediaProviderAvailabilityLink link)
        => new()
        {
            ServiceId = link.ServiceId,
            DisplayName = link.DisplayName,
            Url = link.Url,
            AvailabilityKind = link.AvailabilityKind,
            Notes = link.Notes,
            IconUrl = link.IconUrl
        };

    private static MediaViewerStateDto MapViewerState(MediaLibraryEntry entry)
    {
        return new MediaViewerStateDto
        {
            Id = entry.Id,
            MediaTitleId = entry.MediaTitleId,
            Status = entry.Status,
            Score = entry.Score,
            ProgressEpisodes = entry.ProgressEpisodes,
            ProgressChapters = entry.ProgressChapters,
            ProgressVolumes = entry.ProgressVolumes,
            LastLocalEditAt = entry.LastLocalEditAt,
            UpdatedAt = entry.UpdatedAt,
            ProviderBindings = entry.ProviderBindings
                .Where(binding => binding.MediaProviderLink is not null)
                .OrderBy(binding => binding.MediaProviderLink!.Provider, StringComparer.Ordinal)
                .Select(binding => new MediaViewerProviderBindingDto
                {
                    Id = binding.Id,
                    Provider = binding.MediaProviderLink!.Provider,
                    ProviderMediaId = binding.MediaProviderLink.ExternalId,
                    ProviderLibraryEntryId = binding.ProviderLibraryEntryId,
                    ProviderListNames = binding.ProviderListMemberships
                        .Select(membership => membership.Name)
                        .OrderBy(name => name, StringComparer.Ordinal)
                        .ToList(),
                    IsConnected = binding.ConnectedServiceAccountId is not null,
                    LastSyncedAt = binding.LastSyncedAt,
                    LastRemoteUpdateAt = binding.LastRemoteUpdateAt
                })
                .ToList()
        };
    }

    private async Task<Dictionary<Guid, int?>> GetAvailableReleasedCountsAsync(
        int userId, Guid[] titleIds, CancellationToken cancellationToken)
    {
        if (titleIds.Length == 0)
        {
            return [];
        }

        var preferredTrack = await _dbContext.UserSettings
            .AsNoTracking()
            .Where(settings => settings.UserId == userId)
            .Select(settings => settings.PreferredMediaReleaseTrack)
            .SingleOrDefaultAsync(cancellationToken);
        if (!MediaReleaseTrackPreferences.TryNormalize(preferredTrack, out var track))
        {
            track = MediaReleaseTrackPreferences.Default;
        }

        var prefersDub = track.StartsWith("dub:", StringComparison.Ordinal);
        var languageCode = track[4..].ToLowerInvariant();
        var releases = await _dbContext.MediaEpisodes
            .AsNoTracking()
            .Where(episode => titleIds.Contains(episode.MediaTitleId))
            .GroupBy(episode => episode.MediaTitleId)
            .Select(group => new
            {
                MediaTitleId = group.Key,
                Subtitle = group.Max(episode => episode.AvailableSubtitleLanguageCodes.Any(code => code.ToLower() == languageCode)
                    ? (int?)episode.EpisodeNumber : null),
                Audio = group.Max(episode => prefersDub && episode.AvailableAudioLanguageCodes.Any(code => code.ToLower() == languageCode)
                    ? (int?)episode.EpisodeNumber : null)
            })
            .ToDictionaryAsync(row => row.MediaTitleId, row => new ReleasedEpisodeCounts(row.Subtitle, row.Audio), cancellationToken);

        var mappedEpisodes = await MediaProviderSeasonMappingService.GetMappedEpisodesAsync(_dbContext, titleIds, cancellationToken);
        foreach (var item in mappedEpisodes)
        {
            var counts = releases.GetValueOrDefault(item.MediaTitleId);
            var number = item.EpisodeNumber ?? 1;
            if ((counts.Subtitle is null || number > counts.Subtitle)
                && item.Episode.AvailableSubtitleLanguageCodes.Contains(languageCode, StringComparer.OrdinalIgnoreCase))
            {
                counts = counts with { Subtitle = number };
            }
            if (prefersDub && (counts.Audio is null || number > counts.Audio)
                && item.Episode.AvailableAudioLanguageCodes.Contains(languageCode, StringComparer.OrdinalIgnoreCase))
            {
                counts = counts with { Audio = number };
            }
            releases[item.MediaTitleId] = counts;
        }

        return releases.ToDictionary(row => row.Key, row => row.Value.Audio ?? row.Value.Subtitle);
    }

    private readonly record struct ReleasedEpisodeCounts(int? Subtitle, int? Audio);
}
