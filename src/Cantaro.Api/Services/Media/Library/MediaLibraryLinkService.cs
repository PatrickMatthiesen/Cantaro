using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Cantaro.Api.Services;

public enum MediaLinkResultKind
{
    Success,
    EntryNotFound,
    AlreadyLinked,
    ConflictingTitle,
    ReplacementConfirmationRequired,
    LinkInUse,
    ProviderLinkNotFound,
    SyncHeld,
    AmbiguousIdentity
}

public class MediaLinkResult
{
    public MediaLinkResultKind Kind { get; init; }
    public Guid? ConflictingMediaTitleId { get; init; }
    public string? ConflictingCanonicalTitle { get; init; }
    public string? CurrentProviderMediaId { get; init; }

    public static MediaLinkResult Success() => new() { Kind = MediaLinkResultKind.Success };
    public static MediaLinkResult AlreadyLinked() => new() { Kind = MediaLinkResultKind.AlreadyLinked };
    public static MediaLinkResult EntryNotFound() => new() { Kind = MediaLinkResultKind.EntryNotFound };
    public static MediaLinkResult ProviderLinkNotFound() => new() { Kind = MediaLinkResultKind.ProviderLinkNotFound };
    public static MediaLinkResult ReplacementRequired(string currentProviderMediaId) => new()
    {
        Kind = MediaLinkResultKind.ReplacementConfirmationRequired,
        CurrentProviderMediaId = currentProviderMediaId
    };
    public static MediaLinkResult LinkInUse(string currentProviderMediaId) => new()
    {
        Kind = MediaLinkResultKind.LinkInUse,
        CurrentProviderMediaId = currentProviderMediaId
    };
    public static MediaLinkResult Conflict(Guid conflictingId, string conflictingTitle) => new()
    {
        Kind = MediaLinkResultKind.ConflictingTitle,
        ConflictingMediaTitleId = conflictingId,
        ConflictingCanonicalTitle = conflictingTitle
    };
}

public class MediaLibraryLinkService(
    ApplicationDbContext dbContext,
    ILogger<MediaLibraryLinkService> logger,
    MediaProviderLinkMutationTracker? linkMutationTracker = null)
{
    private const string AniListProvider = "anilist";
    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly ILogger<MediaLibraryLinkService> _logger = logger;
    private readonly MediaProviderLinkMutationTracker? _linkMutationTracker = linkMutationTracker;

    public async Task<MediaLinkResult> LinkProviderAsync(
        int userId,
        Guid mediaTitleId,
        string providerId,
        string providerMediaId,
        bool confirmReplacement,
        CancellationToken cancellationToken)
    {
        var identity = MediaCatalogIdentity.Create(providerId, providerMediaId);
        var options = (DbContextOptions<ApplicationDbContext>)_dbContext.GetService<IDbContextOptions>();
        for (var attempt = 0; ; attempt++)
        {
            await using var db = new ApplicationDbContext(options);
            try
            {
                return await MediaProviderSeasonMappingService.WithWriteAsync(db, () =>
                {
                    db.ChangeTracker.Clear();
                    return LinkProviderCoreAsync(db, userId, mediaTitleId, identity, confirmReplacement, cancellationToken);
                }, cancellationToken);
            }
            catch (DbUpdateException exception) when (attempt < 2
                && MediaCatalogCanonicalizationService.IsIdentityRace(exception))
            {
                _logger.LogDebug(exception, "Retrying manual provider link after a catalog identity race, attempt {Attempt}.", attempt + 1);
            }
        }
    }

    private async Task<MediaLinkResult> LinkProviderCoreAsync(
        ApplicationDbContext db,
        int userId,
        Guid mediaTitleId,
        MediaCatalogIdentity identity,
        bool confirmReplacement,
        CancellationToken cancellationToken)
    {
        var canEdit = await db.MediaLibraryEntries
            .AsNoTracking()
            .AnyAsync(entry => entry.UserId == userId && entry.MediaTitleId == mediaTitleId, cancellationToken);
        if (!canEdit)
        {
            return MediaLinkResult.EntryNotFound();
        }

        var (normalizedProvider, providerMediaId) = identity;
        var aliasIds = await MediaProviderIdentitySafety.FindSimklAliasIdsAsync(db, [identity], cancellationToken);
        var matches = await db.MediaProviderLinks
            .Include(link => link.MediaTitle)
            .Where(link => link.Provider == normalizedProvider
                && (link.ExternalId == providerMediaId || aliasIds.Contains(link.ExternalId)))
            .ToListAsync(cancellationToken);
        if (matches.Select(link => link.MediaTitleId).Distinct().Skip(1).Any())
        {
            return new MediaLinkResult { Kind = MediaLinkResultKind.AmbiguousIdentity };
        }

        var externalIdentity = matches.FirstOrDefault();
        var syncHeld = MediaProviderIdentitySafety.IsSyncHeld(normalizedProvider, providerMediaId);
        if (syncHeld && externalIdentity?.MediaTitleId != mediaTitleId)
        {
            return new MediaLinkResult { Kind = MediaLinkResultKind.SyncHeld };
        }

        var now = DateTimeOffset.UtcNow;
        if (externalIdentity is not null)
        {
            if (externalIdentity.MediaTitleId != mediaTitleId)
            {
                return MediaLinkResult.Conflict(
                    externalIdentity.MediaTitleId,
                    externalIdentity.MediaTitle?.CanonicalTitle ?? externalIdentity.MediaTitleId.ToString());
            }

            if (!syncHeld)
            {
                externalIdentity.LastVerifiedAt = now;
                externalIdentity.UpdatedAt = now;
                await db.SaveChangesAsync(cancellationToken);
            }
            return MediaLinkResult.AlreadyLinked();
        }

        var titleLinks = await db.MediaProviderLinks.Where(link => link.MediaTitleId == mediaTitleId)
            .ToListAsync(cancellationToken);
        if (titleLinks is [var onlyLink] && onlyLink.Provider != normalizedProvider
            && MediaProviderIdentitySafety.IsSyncHeld(onlyLink.Provider, onlyLink.ExternalId))
        {
            return new MediaLinkResult { Kind = MediaLinkResultKind.SyncHeld };
        }

        string? removedAniListExternalId = null;
        var currentLink = titleLinks.SingleOrDefault(link => link.Provider == normalizedProvider);
        if (currentLink is not null)
        {
            if (!confirmReplacement)
            {
                return MediaLinkResult.ReplacementRequired(currentLink.ExternalId);
            }

            var isBound = await db.MediaLibraryProviderBindings
                .AsNoTracking()
                .AnyAsync(binding => binding.MediaProviderLinkId == currentLink.Id, cancellationToken);
            if (isBound)
            {
                return MediaLinkResult.LinkInUse(currentLink.ExternalId);
            }

            if (normalizedProvider == AniListProvider)
            {
                removedAniListExternalId = currentLink.ExternalId;
                await InvalidateAniListRelationsAsync(db, currentLink, cancellationToken);
                currentLink.ExternalUrl = null;
            }
            else if (normalizedProvider == MediaObservationSiteIdentifiers.Simkl)
            {
                // These fields describe the outgoing SIMKL identity. Canonical episode data is stored separately.
                currentLink.ExternalUrl = null;
                currentLink.AvailabilitySnapshot = null;
                currentLink.AvailabilityLastVerifiedAt = null;
                currentLink.SpecialEpisodeCatalogSnapshot = null;
                currentLink.EpisodeCatalogLastVerifiedAt = null;
            }

            currentLink.ExternalId = providerMediaId;
            currentLink.LinkSource = MediaMappingSources.UserConfirmed;
            currentLink.LinkedByUserId = userId;
            currentLink.LastVerifiedAt = now;
            currentLink.UpdatedAt = now;
        }
        else
        {
            db.MediaProviderLinks.Add(new MediaProviderLink
            {
                Id = Guid.NewGuid(),
                MediaTitleId = mediaTitleId,
                Provider = normalizedProvider,
                ExternalId = providerMediaId,
                LinkSource = MediaMappingSources.UserConfirmed,
                LinkedByUserId = userId,
                LastVerifiedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        if (removedAniListExternalId is not null)
        {
            _linkMutationTracker?.RecordRemoval(normalizedProvider, removedAniListExternalId);
        }

        _logger.LogInformation(
            "User {UserId} linked MediaTitle {TitleId} to {Provider}/{ExternalId}.",
            userId,
            mediaTitleId,
            normalizedProvider,
            providerMediaId);
        return MediaLinkResult.Success();
    }

    public async Task<MediaLinkResult> UnlinkProviderAsync(
        int userId,
        Guid mediaTitleId,
        string providerId,
        CancellationToken cancellationToken)
    {
        var normalizedProvider = providerId.Trim().ToLowerInvariant();
        var options = (DbContextOptions<ApplicationDbContext>)_dbContext.GetService<IDbContextOptions>();
        await using var db = new ApplicationDbContext(options);
        return await MediaProviderSeasonMappingService.WithWriteAsync(db, () =>
        {
            db.ChangeTracker.Clear();
            return UnlinkProviderCoreAsync(db, userId, mediaTitleId, normalizedProvider, cancellationToken);
        }, cancellationToken);
    }

    private async Task<MediaLinkResult> UnlinkProviderCoreAsync(
        ApplicationDbContext db,
        int userId,
        Guid mediaTitleId,
        string normalizedProvider,
        CancellationToken cancellationToken)
    {
        var canEdit = await db.MediaLibraryEntries
            .AsNoTracking()
            .AnyAsync(entry => entry.UserId == userId && entry.MediaTitleId == mediaTitleId, cancellationToken);
        if (!canEdit)
        {
            return MediaLinkResult.EntryNotFound();
        }

        var link = await db.MediaProviderLinks
            .FirstOrDefaultAsync(
                item => item.MediaTitleId == mediaTitleId && item.Provider == normalizedProvider,
                cancellationToken);
        if (link is null)
        {
            return MediaLinkResult.ProviderLinkNotFound();
        }

        var isBound = await db.MediaLibraryProviderBindings
            .AsNoTracking()
            .AnyAsync(binding => binding.MediaProviderLinkId == link.Id, cancellationToken);
        if (isBound)
        {
            return MediaLinkResult.LinkInUse(link.ExternalId);
        }

        if (normalizedProvider == AniListProvider)
        {
            await InvalidateAniListRelationsAsync(db, link, cancellationToken);
        }

        db.MediaProviderLinks.Remove(link);
        await db.SaveChangesAsync(cancellationToken);
        if (normalizedProvider == AniListProvider)
        {
            _linkMutationTracker?.RecordRemoval(normalizedProvider, link.ExternalId);
        }

        _logger.LogInformation(
            "User {UserId} unlinked MediaTitle {TitleId} from provider {Provider}.",
            userId,
            mediaTitleId,
            normalizedProvider);
        return MediaLinkResult.Success();
    }

    private static async Task InvalidateAniListRelationsAsync(
        ApplicationDbContext db,
        MediaProviderLink link,
        CancellationToken cancellationToken)
    {
        link.RelationsLastVerifiedAt = null;
        link.RelationsSnapshotId = null;

        var titleId = link.MediaTitleId;
        var staleRelations = await db.MediaTitleRelations
            .Where(relation => relation.SourceProvider == AniListProvider
                && (relation.MediaTitleId == titleId || relation.RelatedMediaTitleId == titleId))
            .ToListAsync(cancellationToken);
        var neighborTitleIds = staleRelations
            .Select(relation => relation.MediaTitleId == titleId ? relation.RelatedMediaTitleId : relation.MediaTitleId)
            .Where(neighborId => neighborId != titleId)
            .Distinct()
            .ToArray();
        if (neighborTitleIds.Length > 0)
        {
            // A detached component must refresh before its new starting title can establish episode ranges.
            var neighborLinks = await db.MediaProviderLinks
                .Where(neighbor => neighbor.Provider == AniListProvider && neighborTitleIds.Contains(neighbor.MediaTitleId))
                .ToListAsync(cancellationToken);
            foreach (var neighbor in neighborLinks)
            {
                neighbor.RelationsLastVerifiedAt = null;
                neighbor.RelationsSnapshotId = null;
            }
        }

        db.MediaTitleRelations.RemoveRange(staleRelations);
    }
}
