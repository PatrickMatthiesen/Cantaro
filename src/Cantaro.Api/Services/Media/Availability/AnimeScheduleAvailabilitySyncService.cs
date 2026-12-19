using System.Globalization;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed class AnimeScheduleAvailabilitySyncService(
    ApplicationDbContext dbContext,
    AnimeScheduleApiClient apiClient,
    ILogger<AnimeScheduleAvailabilitySyncService> logger)
{
    private const int AnimeSchedulePageSize = 18;
    private const int TimetableLookbackWeeks = 26;
    private const string EnglishLanguageCode = "en";
    private static readonly SemaphoreSlim SyncGate = new(1, 1);
    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly AnimeScheduleApiClient _apiClient = apiClient;
    private readonly ILogger<AnimeScheduleAvailabilitySyncService> _logger = logger;

    public Task<int> SyncUserLibraryAsync(int userId, CancellationToken cancellationToken) =>
        SyncLibrariesAsync(userId, cancellationToken);

    public Task<int> SyncAllLibrariesAsync(CancellationToken cancellationToken) =>
        SyncLibrariesAsync(null, cancellationToken);

    private async Task<int> SyncLibrariesAsync(int? userId, CancellationToken cancellationToken)
    {
        if (!_apiClient.IsConfigured)
        {
            return 0;
        }

        await SyncGate.WaitAsync(cancellationToken);
        try
        {
            var linkedTitles = await LoadLinkedTitlesAsync(userId, cancellationToken);
            return await SyncLinkedTitlesAsync(linkedTitles, userId, cancellationToken);
        }
        finally
        {
            SyncGate.Release();
        }
    }

    private async Task<List<LinkedTitle>> LoadLinkedTitlesAsync(
        int? userId,
        CancellationToken cancellationToken)
    {
        var entries = _dbContext.MediaLibraryEntries
            .AsNoTracking()
            .Where(entry => entry.MediaTitle!.MediaKind == MediaKinds.Anime);
        if (userId is not null)
        {
            entries = entries.Where(entry => entry.UserId == userId.Value);
        }

        return await entries
            .SelectMany(entry => entry.MediaTitle!.ProviderLinks)
            .Where(link => link.Provider == "anilist")
            .Select(link => new LinkedTitle(link.MediaTitleId, link.ExternalId))
            .Distinct()
            .ToListAsync(cancellationToken);
    }

    private async Task<int> SyncLinkedTitlesAsync(
        IReadOnlyCollection<LinkedTitle> linkedTitles,
        int? userId,
        CancellationToken cancellationToken)
    {
        if (linkedTitles.Count == 0)
        {
            return 0;
        }

        var titleIds = linkedTitles.Select(title => title.MediaTitleId).Distinct().ToArray();
        var knownEpisodeCounts = await _dbContext.MediaTitles
            .AsNoTracking()
            .Where(title => titleIds.Contains(title.Id))
            .Select(title => new { title.Id, title.EpisodeCount })
            .ToDictionaryAsync(title => title.Id, title => title.EpisodeCount, cancellationToken);
        var schedulesByRoute = await LoadSchedulesAsync(
            linkedTitles,
            knownEpisodeCounts,
            cancellationToken);
        if (schedulesByRoute.Count == 0)
        {
            return 0;
        }

        var now = DateTimeOffset.UtcNow;
        var scheduledTitleIds = schedulesByRoute.Values.Select(schedule => schedule.MediaTitleId).Distinct().ToArray();
        var existingCoverage = await ReadExistingTrackCoverageAsync(scheduledTitleIds, cancellationToken);
        var releasedCounts = existingCoverage.ToDictionary(entry => entry.Key, entry => entry.Value.MaxEpisode);
        ApplyFinishedTitleCounts(schedulesByRoute.Values, releasedCounts);

        if (schedulesByRoute.Values.Any(schedule => !IsFinished(schedule.Anime)))
        {
            var currentTimetable = await _apiClient.GetTimetableAsync(null, null, cancellationToken);
            ApplyTimetableCounts(currentTimetable, schedulesByRoute, releasedCounts, now);

            await ResolveMissingRunningTrackCountsAsync(
                schedulesByRoute,
                releasedCounts,
                now,
                cancellationToken);
        }

        var dirtyReleasedCounts = releasedCounts
            .Where(entry => !existingCoverage.TryGetValue(entry.Key, out var coverage)
                || entry.Value > coverage.MaxEpisode
                || coverage.Count < entry.Value)
            .ToDictionary(entry => entry.Key, entry => entry.Value);

        var changed = dirtyReleasedCounts.Count == 0
            ? 0
            : await MediaProviderSeasonMappingService.WithWriteAsync(_dbContext, async () =>
            {
                _dbContext.ChangeTracker.Clear();
                var updated = await ApplyReleasedCountsAsync(dirtyReleasedCounts, now, cancellationToken);
                if (updated > 0)
                {
                    await _dbContext.SaveChangesAsync(cancellationToken);
                }
                return updated;
            }, cancellationToken);

        _logger.LogInformation(
            "Updated language availability on {EpisodeCount} episodes from AnimeSchedule for {SyncScope}.",
            changed,
            userId is null ? "all libraries" : $"user {userId.Value}");
        return changed;
    }

    private async Task<Dictionary<string, TitleSchedule>> LoadSchedulesAsync(
        IReadOnlyCollection<LinkedTitle> linkedTitles,
        IReadOnlyDictionary<Guid, int?> knownEpisodeCounts,
        CancellationToken cancellationToken)
    {
        var schedulesByRoute = new Dictionary<string, TitleSchedule>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in linkedTitles.Chunk(AnimeSchedulePageSize))
        {
            var page = await _apiClient.GetAnimeByAniListIdsAsync(
                chunk.Select(title => title.AniListId).ToArray(),
                cancellationToken);
            foreach (var anime in page?.Anime ?? [])
            {
                var aniListId = ReadAniListId(anime.Websites.AniList);
                var linkedTitle = aniListId is null
                    ? null
                    : chunk.FirstOrDefault(title => title.AniListId == aniListId);
                if (linkedTitle is not null)
                {
                    schedulesByRoute[anime.Route] = new TitleSchedule(
                        linkedTitle.MediaTitleId,
                        anime,
                        knownEpisodeCounts.GetValueOrDefault(linkedTitle.MediaTitleId));
                }
            }
        }

        return schedulesByRoute;
    }

    private async Task<Dictionary<TrackKey, TrackCoverage>> ReadExistingTrackCoverageAsync(
        Guid[] titleIds, CancellationToken cancellationToken)
    {
        var maxima = await _dbContext.MediaEpisodes.AsNoTracking()
            .Where(episode => titleIds.Contains(episode.MediaTitleId))
            .GroupBy(episode => episode.MediaTitleId)
            .Select(group => new
            {
                TitleId = group.Key,
                SubMax = group.Max(episode => episode.AvailableSubtitleLanguageCodes.Any(code => code.ToLower() == EnglishLanguageCode)
                    ? (int?)episode.EpisodeNumber : null),
                SubCount = group.Count(episode => episode.AvailableSubtitleLanguageCodes.Any(code => code.ToLower() == EnglishLanguageCode)),
                DubMax = group.Max(episode => episode.AvailableAudioLanguageCodes.Any(code => code.ToLower() == EnglishLanguageCode)
                    ? (int?)episode.EpisodeNumber : null),
                DubCount = group.Count(episode => episode.AvailableAudioLanguageCodes.Any(code => code.ToLower() == EnglishLanguageCode))
            }).ToListAsync(cancellationToken);
        var coverage = new Dictionary<TrackKey, TrackCoverage>();
        foreach (var title in maxima)
        {
            if (title.SubMax is { } sub)
            {
                coverage[new TrackKey(title.TitleId, "sub")] = new TrackCoverage(sub, title.SubCount);
            }
            if (title.DubMax is { } dub)
            {
                coverage[new TrackKey(title.TitleId, "dub")] = new TrackCoverage(dub, title.DubCount);
            }
        }

        return coverage;
    }

    private static void ApplyFinishedTitleCounts(
        IEnumerable<TitleSchedule> schedules,
        IDictionary<TrackKey, int> releasedCounts)
    {
        foreach (var schedule in schedules.Where(schedule => IsFinished(schedule.Anime)))
        {
            var episodeCount = ResolveEpisodeCount(schedule);
            if (episodeCount is null or <= 0)
            {
                continue;
            }

            if (TrackExists(schedule.Anime, "sub"))
            {
                SetMaximum(releasedCounts, new TrackKey(schedule.MediaTitleId, "sub"), episodeCount.Value);
            }

            if (TrackExists(schedule.Anime, "dub"))
            {
                SetMaximum(releasedCounts, new TrackKey(schedule.MediaTitleId, "dub"), episodeCount.Value);
            }
        }
    }

    private async Task ResolveMissingRunningTrackCountsAsync(
        IReadOnlyDictionary<string, TitleSchedule> schedulesByRoute,
        IDictionary<TrackKey, int> releasedCounts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var unresolved = schedulesByRoute.Values
            .Where(schedule => !IsFinished(schedule.Anime))
            .SelectMany(schedule => new[] { "sub", "dub" }
                .Where(track => TrackExists(schedule.Anime, track))
                .Select(track => new
                {
                    Key = new TrackKey(schedule.MediaTitleId, track),
                    Schedule = schedule,
                    SearchStart = ResolveTrackSearchStart(schedule.Anime, track)
                }))
            .Where(item => !releasedCounts.ContainsKey(item.Key))
            .ToDictionary(item => item.Key, item => (item.Schedule, item.SearchStart));
        if (unresolved.Count == 0)
        {
            return;
        }

        var currentWeekStart = StartOfIsoWeek(now.UtcDateTime.Date);
        var earliestWeek = currentWeekStart.AddDays(-7 * TimetableLookbackWeeks);
        for (var cursor = currentWeekStart.AddDays(-7);
             cursor >= earliestWeek && unresolved.Count > 0 && unresolved.Values.Any(item => cursor >= item.SearchStart.UtcDateTime.Date);
             cursor = cursor.AddDays(-7))
        {
            var year = ISOWeek.GetYear(cursor);
            var week = ISOWeek.GetWeekOfYear(cursor);
            var timetable = await _apiClient.GetTimetableAsync(year, week, cancellationToken);
            ApplyTimetableCounts(timetable, schedulesByRoute, releasedCounts, now);

            foreach (var key in unresolved.Keys.ToArray())
            {
                if (releasedCounts.ContainsKey(key)
                    || cursor < unresolved[key].SearchStart.UtcDateTime.Date)
                {
                    unresolved.Remove(key);
                }
            }
        }
    }

    private static void ApplyTimetableCounts(
        IReadOnlyList<AnimeScheduleTimetableEntry>? timetable,
        IReadOnlyDictionary<string, TitleSchedule> schedulesByRoute,
        IDictionary<TrackKey, int> releasedCounts,
        DateTimeOffset now)
    {
        foreach (var entry in timetable ?? [])
        {
            if (!schedulesByRoute.TryGetValue(entry.Route, out var schedule)
                || entry.EpisodeNumber <= 0
                || entry.AirType is not ("sub" or "dub"))
            {
                continue;
            }

            var releasedThrough = ResolveReleasedThrough(entry, now);
            var episodeCount = ResolveEpisodeCount(schedule);
            if (episodeCount is > 0)
            {
                releasedThrough = Math.Min(releasedThrough, episodeCount.Value);
            }

            if (releasedThrough > 0)
            {
                SetMaximum(
                    releasedCounts,
                    new TrackKey(schedule.MediaTitleId, entry.AirType),
                    releasedThrough);
            }
        }
    }

    private async Task<int> ApplyReleasedCountsAsync(
        IReadOnlyDictionary<TrackKey, int> releasedCounts,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (releasedCounts.Count == 0) return 0;

        var titleIds = releasedCounts.Keys.Select(key => key.MediaTitleId).Distinct().ToArray();
        var maxReleased = releasedCounts.Values.Max();
        var existing = await _dbContext.MediaEpisodes.AsNoTracking()
            .Where(episode => titleIds.Contains(episode.MediaTitleId) && episode.EpisodeNumber <= maxReleased)
            .Select(episode => new
            {
                episode.Id, episode.MediaTitleId, episode.EpisodeNumber,
                HasSub = episode.AvailableSubtitleLanguageCodes.Any(code => code.ToLower() == EnglishLanguageCode),
                HasDub = episode.AvailableAudioLanguageCodes.Any(code => code.ToLower() == EnglishLanguageCode)
            }).ToListAsync(cancellationToken);
        var existingByNumber = existing.ToDictionary(episode => (episode.MediaTitleId, episode.EpisodeNumber));
        var changedIds = existing.Where(episode =>
                !episode.HasSub && episode.EpisodeNumber <= releasedCounts.GetValueOrDefault(new TrackKey(episode.MediaTitleId, "sub"))
                || !episode.HasDub && episode.EpisodeNumber <= releasedCounts.GetValueOrDefault(new TrackKey(episode.MediaTitleId, "dub")))
            .Select(episode => episode.Id).ToArray();
        var trackedById = changedIds.Length == 0 ? [] : await _dbContext.MediaEpisodes
            .Where(episode => changedIds.Contains(episode.Id)).ToDictionaryAsync(episode => episode.Id, cancellationToken);
        var added = new Dictionary<(Guid, int), MediaEpisode>();
        var changed = 0;

        foreach (var (track, releasedThrough) in releasedCounts)
        {
            for (var episodeNumber = 1; episodeNumber <= releasedThrough; episodeNumber++)
            {
                var key = (track.MediaTitleId, episodeNumber);
                MediaEpisode episode;
                if (existingByNumber.TryGetValue(key, out var saved))
                {
                    if ((track.AirType == "dub" ? saved.HasDub : saved.HasSub)
                        || !trackedById.TryGetValue(saved.Id, out episode!)) continue;
                }
                else if (!added.TryGetValue(key, out episode!))
                {
                    episode = new MediaEpisode
                    {
                        Id = Guid.NewGuid(),
                        MediaTitleId = track.MediaTitleId,
                        EpisodeNumber = episodeNumber,
                        CreatedAt = now,
                        UpdatedAt = now
                    };
                    _dbContext.MediaEpisodes.Add(episode);
                    added[key] = episode;
                }

                var languageCodes = track.AirType == "dub"
                    ? episode.AvailableAudioLanguageCodes
                    : episode.AvailableSubtitleLanguageCodes;
                if (languageCodes.Contains(EnglishLanguageCode, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (track.AirType == "dub")
                {
                    episode.AvailableAudioLanguageCodes = [.. languageCodes, EnglishLanguageCode];
                }
                else
                {
                    episode.AvailableSubtitleLanguageCodes = [.. languageCodes, EnglishLanguageCode];
                }

                episode.UpdatedAt = now;
                changed++;
            }
        }

        return changed;
    }

    private static int ResolveReleasedThrough(
        AnimeScheduleTimetableEntry entry,
        DateTimeOffset now)
    {
        if (string.Equals(entry.AiringStatus, "aired", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.AiringStatus, "airing", StringComparison.OrdinalIgnoreCase))
        {
            return entry.EpisodeNumber;
        }

        if (string.Equals(entry.AiringStatus, "unaired", StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.AiringStatus, "delayed-air", StringComparison.OrdinalIgnoreCase))
        {
            return entry.EpisodeNumber - 1;
        }

        return entry.EpisodeDate <= now
            ? entry.EpisodeNumber
            : entry.EpisodeNumber - 1;
    }

    private static bool IsFinished(AnimeScheduleAnime anime) =>
        string.Equals(anime.Status, "Finished", StringComparison.OrdinalIgnoreCase);

    private static bool TrackExists(AnimeScheduleAnime anime, string airType)
    {
        var trackPremier = airType == "dub" ? anime.DubPremier : anime.SubPremier;
        if (IsMeaningfulDate(trackPremier))
        {
            return true;
        }

        var trackTime = airType == "dub" ? anime.DubTime : anime.SubTime;
        return trackTime.TimeOfDay != TimeSpan.Zero
            && trackTime.TimeOfDay != anime.JpnTime.TimeOfDay;
    }

    private static DateTimeOffset ResolveTrackSearchStart(
        AnimeScheduleAnime anime,
        string airType)
    {
        var trackPremier = airType == "dub" ? anime.DubPremier : anime.SubPremier;
        if (IsMeaningfulDate(trackPremier))
        {
            return trackPremier;
        }

        return IsMeaningfulDate(anime.Premier)
            ? anime.Premier
            : DateTimeOffset.MinValue;
    }

    private static bool IsMeaningfulDate(DateTimeOffset value) => value.Year > 1;

    private static int? ResolveEpisodeCount(TitleSchedule schedule) =>
        schedule.Anime.Episodes is > 0
            ? schedule.Anime.Episodes
            : schedule.KnownEpisodeCount;

    private static DateTime StartOfIsoWeek(DateTime date)
    {
        var daysSinceMonday = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-daysSinceMonday);
    }

    private static void SetMaximum(
        IDictionary<TrackKey, int> counts,
        TrackKey key,
        int value)
    {
        if (!counts.TryGetValue(key, out var existing) || value > existing)
        {
            counts[key] = value;
        }
    }

    private static string? ReadAniListId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var normalizedUrl = url.Contains("://", StringComparison.Ordinal)
            ? url
            : $"https://{url.TrimStart('/')}";
        if (!Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, "anilist.co", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var animeIndex = Array.FindIndex(segments, segment =>
            string.Equals(segment, "anime", StringComparison.OrdinalIgnoreCase));
        return animeIndex >= 0 && animeIndex + 1 < segments.Length
            ? segments[animeIndex + 1]
            : null;
    }

    private sealed record LinkedTitle(Guid MediaTitleId, string AniListId);

    private sealed record TitleSchedule(
        Guid MediaTitleId,
        AnimeScheduleAnime Anime,
        int? KnownEpisodeCount);

    private readonly record struct TrackKey(Guid MediaTitleId, string AirType);

    private readonly record struct TrackCoverage(int MaxEpisode, int Count);
}
