using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Cantaro.Api.Services;

public sealed class MediaTitleRelationSyncService(
    ApplicationDbContext dbContext,
    ILogger<MediaTitleRelationSyncService> logger,
    MediaProviderLinkMutationTracker? linkMutationTracker = null)
{
    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly ILogger<MediaTitleRelationSyncService> _logger = logger;
    private readonly MediaProviderLinkMutationTracker? _linkMutationTracker = linkMutationTracker;

    internal sealed record RefreshRoot(Guid LinkId, Guid MediaTitleId, Guid? SnapshotId, DateTimeOffset? LastVerifiedAt);

    internal Task<RefreshRoot?> FindRootAsync(
        string providerId,
        string providerMediaId,
        CancellationToken cancellationToken) =>
        FindRootAsync(_dbContext, providerId, providerMediaId, cancellationToken);

    private static Task<RefreshRoot?> FindRootAsync(
        ApplicationDbContext db,
        string providerId,
        string providerMediaId,
        CancellationToken cancellationToken) =>
        db.MediaProviderLinks
            .AsNoTracking()
            .Where(link => link.Provider == providerId && link.ExternalId == providerMediaId)
            .Select(link => new RefreshRoot(
                link.Id, link.MediaTitleId, link.RelationsSnapshotId, link.RelationsLastVerifiedAt))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<MediaTitleRelationSyncResult> SyncAsync(
        int userId,
        IMediaRelationGraphProvider provider,
        string providerMediaId,
        CancellationToken cancellationToken)
    {
        var root = await FindRootAsync(provider.ProviderId, providerMediaId, cancellationToken);
        return await SyncAsync(userId, provider, providerMediaId, root, cancellationToken);
    }

    internal async Task<MediaTitleRelationSyncResult> SyncAsync(
        int userId,
        IMediaRelationGraphProvider provider,
        string providerMediaId,
        RefreshRoot? expectedRoot,
        CancellationToken cancellationToken)
    {
        var mutationVersion = _linkMutationTracker?.CurrentVersion ?? 0;
        var fetchStartedAt = MediaObservationLifecycleService.NormalizeObservedAt(null, DateTimeOffset.UtcNow);
        var snapshot = await provider.GetRelationGraphAsync(
            userId,
            providerMediaId,
            cancellationToken);
        if (!string.Equals(snapshot.ProviderId, provider.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Relation graph provider '{provider.ProviderId}' returned a '{snapshot.ProviderId}' snapshot.");
        }

        return await ExecuteWriteWithRetryAsync(async db =>
        {
            var currentRoot = await FindRootAsync(db, provider.ProviderId, providerMediaId, cancellationToken);
            if (currentRoot != expectedRoot)
            {
                return new MediaTitleRelationSyncResult();
            }

            // Persistence also updates metadata for nodes seen only as relation targets.
            var nodeIds = snapshot.Nodes
                .Where(node => !string.IsNullOrWhiteSpace(node.ProviderMediaId))
                .Select(node => node.ProviderMediaId)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (_linkMutationTracker?.HasRemovalSince(snapshot.ProviderId, nodeIds, mutationVersion) == true)
            {
                return new MediaTitleRelationSyncResult();
            }

            var verificationTimes = await db.MediaProviderLinks
                .Where(link => link.Provider == snapshot.ProviderId && nodeIds.Contains(link.ExternalId))
                .Select(link => new { link.LastVerifiedAt, link.RelationsLastVerifiedAt }).ToListAsync(cancellationToken);
            if (verificationTimes.Any(link => link.LastVerifiedAt >= fetchStartedAt
                    || link.RelationsLastVerifiedAt >= fetchStartedAt))
            {
                return new MediaTitleRelationSyncResult();
            }

            return await PersistSnapshotAsync(db, snapshot, cancellationToken);
        }, cancellationToken);
    }

    internal Task<MediaTitleRelationSyncResult> PersistAsync(
        MediaProviderRelationGraphSnapshot snapshot,
        CancellationToken cancellationToken) =>
        ExecuteWriteWithRetryAsync(
            db => PersistSnapshotAsync(db, snapshot, cancellationToken), cancellationToken);

    private async Task<MediaTitleRelationSyncResult> ExecuteWriteWithRetryAsync(
        Func<ApplicationDbContext, Task<MediaTitleRelationSyncResult>> write,
        CancellationToken cancellationToken)
    {
        if (_dbContext.Database.CurrentTransaction is not null)
        {
            return await write(_dbContext);
        }

        var options = (DbContextOptions<ApplicationDbContext>)_dbContext.GetService<IDbContextOptions>();
        for (var attempt = 0; ; attempt++)
        {
            await using var db = new ApplicationDbContext(options);
            try
            {
                return await MediaProviderSeasonMappingService.WithWriteAsync(
                    db, () => write(db), cancellationToken);
            }
            catch (DbUpdateException exception) when (attempt < 2
                && MediaCatalogCanonicalizationService.IsIdentityRace(exception))
            {
                _logger.LogDebug(
                    exception,
                    "Retrying relation graph persistence after a catalog identity race, attempt {Attempt}.",
                    attempt + 1);
            }
            catch (DbUpdateConcurrencyException exception) when (attempt < 2)
            {
                _logger.LogDebug(
                    exception,
                    "Retrying relation graph persistence after a concurrent media title update, attempt {Attempt}.",
                    attempt + 1);
            }
        }
    }

    private async Task<MediaTitleRelationSyncResult> PersistSnapshotAsync(
        ApplicationDbContext db,
        MediaProviderRelationGraphSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var relationSnapshotId = Guid.NewGuid();
        var nodesByProviderId = snapshot.Nodes
            .Where(node => !string.IsNullOrWhiteSpace(node.ProviderMediaId))
            .GroupBy(node => node.ProviderMediaId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var providerMediaIds = nodesByProviderId.Keys.ToList();
        var existingLinks = await db.MediaProviderLinks
            .Include(link => link.MediaTitle)
            .Where(link => link.Provider == snapshot.ProviderId
                && providerMediaIds.Contains(link.ExternalId))
            .ToDictionaryAsync(link => link.ExternalId, StringComparer.Ordinal, cancellationToken);
        var titlesByProviderId = new Dictionary<string, MediaTitle>(StringComparer.Ordinal);
        var createdTitles = 0;

        foreach (var (externalId, node) in nodesByProviderId)
        {
            if (!existingLinks.TryGetValue(externalId, out var link))
            {
                var title = CreateTitle(node, now);
                link = new MediaProviderLink
                {
                    Id = Guid.NewGuid(),
                    MediaTitleId = title.Id,
                    Provider = snapshot.ProviderId,
                    ExternalId = externalId,
                    ExternalUrl = node.ExternalUrl,
                    LinkSource = MediaMappingSources.Automatic,
                    LastVerifiedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                    MediaTitle = title
                };
                db.MediaTitles.Add(title);
                db.MediaProviderLinks.Add(link);
                existingLinks[externalId] = link;
                createdTitles++;
            }
            else if (link.MediaTitle is { } existingTitle)
            {
                ApplyNode(existingTitle, node, now);
                link.ExternalUrl = node.ExternalUrl ?? link.ExternalUrl;
                link.LastVerifiedAt = now;
                link.UpdatedAt = now;
            }

            if (link.MediaTitle is not null)
            {
                titlesByProviderId[externalId] = link.MediaTitle;
            }
        }

        var sourceTitleIds = snapshot.RefreshedProviderMediaIds
            .Where(titlesByProviderId.ContainsKey)
            .Select(id => titlesByProviderId[id].Id)
            .Distinct()
            .ToList();
        foreach (var providerMediaId in snapshot.RefreshedProviderMediaIds)
        {
            if (existingLinks.TryGetValue(providerMediaId, out var refreshedLink))
            {
                refreshedLink.RelationsLastVerifiedAt = now;
                refreshedLink.RelationsSnapshotId = relationSnapshotId;
            }
        }

        var existingRelations = await db.MediaTitleRelations
            .Where(relation => relation.SourceProvider == snapshot.ProviderId
                && sourceTitleIds.Contains(relation.MediaTitleId))
            .ToListAsync(cancellationToken);
        var existingRelationsByKey = existingRelations.ToDictionary(RelationKey, StringComparer.Ordinal);
        var desiredKeys = new HashSet<string>(StringComparer.Ordinal);
        var createdRelations = 0;

        foreach (var edge in snapshot.Edges)
        {
            if (!titlesByProviderId.TryGetValue(edge.MediaProviderMediaId, out var sourceTitle)
                || !titlesByProviderId.TryGetValue(edge.RelatedProviderMediaId, out var relatedTitle)
                || sourceTitle.Id == relatedTitle.Id
                || string.IsNullOrWhiteSpace(edge.RelationType))
            {
                continue;
            }

            var relationType = edge.RelationType.Trim().ToLowerInvariant();
            var key = RelationKey(
                sourceTitle.Id,
                relatedTitle.Id,
                relationType,
                snapshot.ProviderId);
            desiredKeys.Add(key);
            if (existingRelationsByKey.TryGetValue(key, out var existingRelation))
            {
                existingRelation.SourceRelationId = edge.SourceRelationId ?? existingRelation.SourceRelationId;
                existingRelation.LastVerifiedAt = now;
                continue;
            }

            db.MediaTitleRelations.Add(new MediaTitleRelation
            {
                Id = Guid.NewGuid(),
                MediaTitleId = sourceTitle.Id,
                RelatedMediaTitleId = relatedTitle.Id,
                RelationType = relationType,
                SourceProvider = snapshot.ProviderId,
                SourceRelationId = edge.SourceRelationId,
                FirstSeenAt = now,
                LastVerifiedAt = now
            });
            createdRelations++;
        }

        // RefreshedProviderMediaIds means each listed source's complete outgoing
        // collection was read. A traversal can be globally truncated while
        // those individual source snapshots are still safe to prune.
        var staleRelations = existingRelations
            .Where(relation => !desiredKeys.Contains(RelationKey(relation)))
            .ToList();
        db.MediaTitleRelations.RemoveRange(staleRelations);
        var removedRelations = staleRelations.Count;

        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Synchronized {Provider} relation graph rooted at {ProviderMediaId}: {NodeCount} nodes, {EdgeCount} edges, complete={IsComplete}.",
            snapshot.ProviderId,
            snapshot.RootProviderMediaId,
            nodesByProviderId.Count,
            desiredKeys.Count,
            snapshot.IsComplete);

        return new MediaTitleRelationSyncResult
        {
            RootMediaTitleId = titlesByProviderId.TryGetValue(snapshot.RootProviderMediaId, out var root)
                ? root.Id
                : null,
            CreatedTitles = createdTitles,
            CreatedRelations = createdRelations,
            RemovedRelations = removedRelations,
            IsComplete = snapshot.IsComplete
        };
    }

    private static MediaTitle CreateTitle(MediaProviderRelationGraphNode node, DateTimeOffset now)
    {
        var dimensions = GetDimensions(node.MediaKind);
        return new MediaTitle
        {
            Id = Guid.NewGuid(),
            CanonicalTitle = node.Title,
            SortTitle = node.Title,
            OriginalTitle = node.NativeTitle,
            Synonyms = [.. node.Synonyms],
            MediaKind = node.MediaKind,
            Format = node.Format,
            Synopsis = node.Synopsis,
            PosterUrl = node.PosterUrl,
            BackgroundUrl = node.BackgroundUrl,
            StartYear = node.StartYear,
            EpisodeCount = node.EpisodeCount,
            ChapterCount = node.ChapterCount,
            VolumeCount = node.VolumeCount,
            SupportsEpisodeProgress = dimensions.Primary == MediaProgressDimensions.Episode,
            SupportsChapterProgress = dimensions.Primary == MediaProgressDimensions.Chapter,
            SupportsVolumeProgress = dimensions.Primary == MediaProgressDimensions.Volume,
            IsCompletionOnly = dimensions.Primary == MediaProgressDimensions.CompletionOnly,
            PrimaryProgressDimension = dimensions.Primary,
            ReleaseStatusDimension = dimensions.Release,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private static void ApplyNode(
        MediaTitle title,
        MediaProviderRelationGraphNode node,
        DateTimeOffset now)
    {
        var dimensions = GetDimensions(node.MediaKind);
        var nextOriginalTitle = node.NativeTitle ?? title.OriginalTitle;
        var nextFormat = node.Format ?? title.Format;
        var nextSynopsis = node.Synopsis ?? title.Synopsis;
        var nextPosterUrl = node.PosterUrl ?? title.PosterUrl;
        var nextBackgroundUrl = node.BackgroundUrl ?? title.BackgroundUrl;
        var nextStartYear = node.StartYear ?? title.StartYear;
        var nextEpisodeCount = node.EpisodeCount ?? title.EpisodeCount;
        var nextChapterCount = node.ChapterCount ?? title.ChapterCount;
        var nextVolumeCount = node.VolumeCount ?? title.VolumeCount;
        var nextSupportsEpisodeProgress = dimensions.Primary == MediaProgressDimensions.Episode;
        var nextSupportsChapterProgress = dimensions.Primary == MediaProgressDimensions.Chapter;
        var nextSupportsVolumeProgress = dimensions.Primary == MediaProgressDimensions.Volume;
        var nextIsCompletionOnly = dimensions.Primary == MediaProgressDimensions.CompletionOnly;
        var synonymsChanged = !title.Synonyms.SequenceEqual(node.Synonyms, StringComparer.Ordinal);

        var changed = !string.Equals(title.CanonicalTitle, node.Title, StringComparison.Ordinal)
            || !string.Equals(title.SortTitle, node.Title, StringComparison.Ordinal)
            || !string.Equals(title.OriginalTitle, nextOriginalTitle, StringComparison.Ordinal)
            || synonymsChanged
            || !string.Equals(title.MediaKind, node.MediaKind, StringComparison.Ordinal)
            || !string.Equals(title.Format, nextFormat, StringComparison.Ordinal)
            || !string.Equals(title.Synopsis, nextSynopsis, StringComparison.Ordinal)
            || !string.Equals(title.PosterUrl, nextPosterUrl, StringComparison.Ordinal)
            || !string.Equals(title.BackgroundUrl, nextBackgroundUrl, StringComparison.Ordinal)
            || title.StartYear != nextStartYear
            || title.EpisodeCount != nextEpisodeCount
            || title.ChapterCount != nextChapterCount
            || title.VolumeCount != nextVolumeCount
            || title.SupportsEpisodeProgress != nextSupportsEpisodeProgress
            || title.SupportsChapterProgress != nextSupportsChapterProgress
            || title.SupportsVolumeProgress != nextSupportsVolumeProgress
            || title.IsCompletionOnly != nextIsCompletionOnly
            || !string.Equals(title.PrimaryProgressDimension, dimensions.Primary, StringComparison.Ordinal)
            || !string.Equals(title.ReleaseStatusDimension, dimensions.Release, StringComparison.Ordinal);

        if (!changed)
        {
            return;
        }

        title.CanonicalTitle = node.Title;
        title.SortTitle = node.Title;
        title.OriginalTitle = nextOriginalTitle;
        if (synonymsChanged)
        {
            title.Synonyms = [.. node.Synonyms];
        }
        title.MediaKind = node.MediaKind;
        title.Format = nextFormat;
        title.Synopsis = nextSynopsis;
        title.PosterUrl = nextPosterUrl;
        title.BackgroundUrl = nextBackgroundUrl;
        title.StartYear = nextStartYear;
        title.EpisodeCount = nextEpisodeCount;
        title.ChapterCount = nextChapterCount;
        title.VolumeCount = nextVolumeCount;
        title.SupportsEpisodeProgress = nextSupportsEpisodeProgress;
        title.SupportsChapterProgress = nextSupportsChapterProgress;
        title.SupportsVolumeProgress = nextSupportsVolumeProgress;
        title.IsCompletionOnly = nextIsCompletionOnly;
        title.PrimaryProgressDimension = dimensions.Primary;
        title.ReleaseStatusDimension = dimensions.Release;
        title.UpdatedAt = now;
    }

    private static (string Primary, string Release) GetDimensions(string mediaKind)
    {
        return mediaKind switch
        {
            MediaKinds.Anime => (MediaProgressDimensions.Episode, MediaProgressDimensions.Episode),
            MediaKinds.Manga => (MediaProgressDimensions.Chapter, MediaProgressDimensions.Chapter),
            _ => (MediaProgressDimensions.Unavailable, MediaProgressDimensions.Unavailable)
        };
    }

    private static string RelationKey(MediaTitleRelation relation)
        => RelationKey(
            relation.MediaTitleId,
            relation.RelatedMediaTitleId,
            relation.RelationType,
            relation.SourceProvider);

    private static string RelationKey(
        Guid mediaTitleId,
        Guid relatedMediaTitleId,
        string relationType,
        string sourceProvider)
        => $"{mediaTitleId:N}:{relatedMediaTitleId:N}:{relationType}:{sourceProvider}";
}
