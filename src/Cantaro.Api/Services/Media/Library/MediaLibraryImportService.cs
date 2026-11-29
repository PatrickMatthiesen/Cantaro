using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Cantaro.Api.Services;

public class MediaLibraryImportService(
    ApplicationDbContext dbContext,
    MediaLibraryEventHub eventHub,
    MediaCatalogCanonicalizationService catalogCanonicalizationService,
    ILogger<MediaLibraryImportService> logger)
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private readonly DbContextOptions<ApplicationDbContext> _options =
        (DbContextOptions<ApplicationDbContext>)dbContext.GetService<IDbContextOptions>();
    private readonly MediaLibraryEventHub _eventHub = eventHub;
    private readonly MediaCatalogCanonicalizationService _catalogCanonicalizationService = catalogCanonicalizationService;
    private readonly ILogger<MediaLibraryImportService> _logger = logger;

    public Task<MediaLibraryImportPersistenceResult> ImportAsync(
        int userId,
        ConnectedServiceAccount account,
        MediaProviderLibraryImportResult importResult,
        CancellationToken cancellationToken,
        bool fanOutChanges = true,
        IReadOnlyDictionary<MediaCatalogIdentity, Guid>? expectedTitleIds = null) =>
        ImportAsync(userId, MediaProviderWriteAccount.From(account), importResult,
            cancellationToken, fanOutChanges, expectedTitleIds);

    internal async Task<MediaLibraryImportPersistenceResult> ImportAsync(
        int userId,
        MediaProviderWriteAccount account,
        MediaProviderLibraryImportResult importResult,
        CancellationToken cancellationToken,
        bool fanOutChanges = true,
        IReadOnlyDictionary<MediaCatalogIdentity, Guid>? expectedTitleIds = null)
    {
        // SIMKL and confirmed imports share the manual link edit lock from catalog
        // resolution through commit so the resolved links cannot be replaced mid-import.
        var isSimkl = importResult.ProviderId == MediaObservationSiteIdentifiers.Simkl;
        var lockProviderLinks = expectedTitleIds is not null || isSimkl;

        // Import owns its atomic write. A fresh context on every attempt keeps
        // failed inserts out of the caller's tracker and preserves its pending work.
        for (var attempt = 0; ; attempt++)
        {
            await using var db = CreateWriteContext();
            try
            {
                var result = !lockProviderLinks
                    ? await ImportCoreAsync(db, userId, account, importResult, cancellationToken, fanOutChanges, null)
                    : await MediaProviderSeasonMappingService.WithWriteAsync(db, async () =>
                    {
                        // The execution strategy can retry the transaction on this context.
                        db.ChangeTracker.Clear();
                        if (isSimkl)
                        {
                            if (account.UserId != userId || account.Provider != importResult.ProviderId)
                                throw MediaProviderWriteAccount.Changed();

                            // OAuth locks this row before it detaches bindings. Keep the share
                            // lock through commit so the fetched account stays current.
                            if (db.Database.IsNpgsql())
                            {
                                await db.Database.ExecuteSqlInterpolatedAsync($"""
                                    SELECT "Id" FROM "ConnectedServiceAccounts" WHERE "Id" = {account.Id} FOR SHARE
                                    """, cancellationToken);
                            }

                            await account.ReadAsync(db, cancellationToken);
                        }

                        return await ImportCoreAsync(db, userId, account, importResult, cancellationToken,
                            fanOutChanges, expectedTitleIds);
                    }, cancellationToken);
                PublishImport(userId, result.ImportedCount);
                return result;
            }
            catch (DbUpdateException exception) when (attempt < 2
                && MediaCatalogCanonicalizationService.IsIdentityRace(exception))
            {
                _logger.LogDebug(exception, "Retrying media library import after a catalog identity race, attempt {Attempt}.", attempt + 1);
            }
            catch (DbUpdateConcurrencyException exception) when (attempt < 2)
            {
                _logger.LogDebug(exception, "Retrying media library import after a concurrent local edit, attempt {Attempt}.", attempt + 1);
            }
        }
    }

    internal ApplicationDbContext CreateWriteContext() => new LibraryImportContext(_options);

    internal void PublishImport(int userId, int importedCount)
    {
        if (importedCount > 0)
        {
            _eventHub.Publish(userId);
        }
    }

    private sealed class LibraryImportContext(DbContextOptions<ApplicationDbContext> options) : ApplicationDbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);
            // The import's freshness decision must still hold when it writes.
            builder.Entity<MediaLibraryEntry>().Property(entry => entry.LastLocalEditAt).IsConcurrencyToken();
        }
    }

    internal Task<MediaLibraryImportPersistenceResult> ImportCoreAsync(
        ApplicationDbContext db,
        int userId,
        ConnectedServiceAccount account,
        MediaProviderLibraryImportResult importResult,
        CancellationToken cancellationToken,
        bool fanOutChanges,
        IReadOnlyDictionary<MediaCatalogIdentity, Guid>? expectedTitleIds) =>
        ImportCoreAsync(db, userId, MediaProviderWriteAccount.From(account), importResult,
            cancellationToken, fanOutChanges, expectedTitleIds);

    private async Task<MediaLibraryImportPersistenceResult> ImportCoreAsync(
        ApplicationDbContext db,
        int userId,
        MediaProviderWriteAccount account,
        MediaProviderLibraryImportResult importResult,
        CancellationToken cancellationToken,
        bool fanOutChanges,
        IReadOnlyDictionary<MediaCatalogIdentity, Guid>? expectedTitleIds)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = importResult.Items.Where(item =>
            !MediaProviderIdentitySafety.IsSyncHeld(importResult.ProviderId, item.ProviderMediaId)).ToList();
        if (items.Count == 0)
        {
            if (expectedTitleIds is { Count: > 0 })
            {
                throw new MediaProviderInitialSyncChangedException();
            }

            return new MediaLibraryImportPersistenceResult
            {
                ProviderId = importResult.ProviderId,
                ImportedAt = importResult.ImportedAt
            };
        }

        var candidates = items.Select(item => new MediaCatalogCandidate(
            new MediaProviderTitleDetails
            {
                ProviderId = importResult.ProviderId,
                ProviderMediaId = item.ProviderMediaId,
                Title = item.Title,
                ExternalUrl = item.ExternalUrl,
                NativeTitle = item.OriginalTitle ?? item.NativeTitle,
                Synonyms = item.Synonyms,
                MediaKind = item.MediaKind,
                Synopsis = item.Synopsis,
                Format = item.Format,
                PosterUrl = item.PosterUrl,
                BackgroundUrl = item.BackgroundUrl,
                CrossReferences = item.CrossReferences,
                StartYear = item.StartYear,
                EpisodeCount = item.EpisodeCount,
                ChapterCount = item.ChapterCount,
                VolumeCount = item.VolumeCount,
                ReleasedCount = item.ReleasedCount,
                TotalKnownCount = item.TotalKnownCount,
                NextReleaseAt = item.NextReleaseAt,
                NextReleaseLabel = item.NextReleaseLabel,
                PrimaryProgressDimension = item.PrimaryProgressDimension,
                ReleaseStatusDimension = item.ReleaseStatusDimension,
                AvailabilityRefreshSucceeded = false
            }))
            .ToList();
        var catalogResolution = await _catalogCanonicalizationService.ResolveAsync(
            db, candidates, importResult.ImportedAt, cancellationToken);
        var resolvedLinks = catalogResolution.Links;
        if (expectedTitleIds is not null && (resolvedLinks.Count != expectedTitleIds.Count
            || expectedTitleIds.Any(expected => !resolvedLinks.TryGetValue(expected.Key, out var link)
                || link.MediaTitleId != expected.Value)))
        {
            throw new MediaProviderInitialSyncChangedException();
        }

        var linkIds = resolvedLinks.Values.Select(link => link.Id).Distinct().ToArray();
        var existingBindings = await db.MediaLibraryProviderBindings
            .Include(binding => binding.MediaLibraryEntry)
            .Include(binding => binding.MediaProviderLink)
            .Include(binding => binding.ProviderListMemberships)
            .Where(binding => binding.MediaLibraryEntry!.UserId == userId
                && binding.MediaProviderLink!.Provider == importResult.ProviderId
                && binding.ProviderAccountId == account.ExternalId
                && linkIds.Contains(binding.MediaProviderLinkId))
            .ToDictionaryAsync(binding => binding.MediaProviderLinkId, cancellationToken);

        var knownTitleIds = resolvedLinks.Values
            .Select(link => link.MediaTitleId)
            .Distinct()
            .ToList();
        var entriesByTitleId = await db.MediaLibraryEntries
            .Include(entry => entry.ProviderBindings)
                .ThenInclude(binding => binding.MediaProviderLink)
            .Where(entry => entry.UserId == userId && knownTitleIds.Contains(entry.MediaTitleId))
            .ToDictionaryAsync(entry => entry.MediaTitleId, cancellationToken);

        var createdTitles = catalogResolution.CreatedTitles;
        var createdEntries = 0;
        var updatedEntries = 0;
        var createdBindings = 0;
        var importedCount = 0;
        var fanOutOperations = new List<MediaProviderOperation>();

        foreach (var item in items)
        {
            var identity = MediaCatalogIdentity.Create(importResult.ProviderId, item.ProviderMediaId);
            if (!resolvedLinks.TryGetValue(identity, out var link))
            {
                continue;
            }
            importedCount++;

            entriesByTitleId.TryGetValue(link.MediaTitleId, out var entry);
            var entryWasCreated = entry is null;
            if (entry is null)
            {
                entry = CreateLibraryEntry(userId, link.MediaTitleId, item, importResult.ImportedAt);
                db.MediaLibraryEntries.Add(entry);
                entriesByTitleId[link.MediaTitleId] = entry;
                createdEntries++;
            }

            var previousState = CaptureState(entry);
            existingBindings.TryGetValue(link.Id, out var binding);
            var sourceBindingExisted = binding is not null;
            var shouldApplyRemoteState = ShouldApplyRemoteLibraryState(
                entry, binding, item, importResult.ProviderId, out var recoveringSeenState) || entryWasCreated;
            if (binding is null)
            {
                binding = CreateProviderBinding(entry, link, account, item, importResult.ImportedAt);
                db.MediaLibraryProviderBindings.Add(binding);
                existingBindings[link.Id] = binding;
                createdBindings++;
            }
            else
            {
                binding.ConnectedServiceAccountId = account.Id;
                binding.ProviderLibraryEntryId = item.ProviderLibraryEntryId;
                updatedEntries++;
            }

            var preserveNormalizedStatus = shouldApplyRemoteState
                && ShouldPreserveNormalizedStatus(entry, binding, item);
            if (shouldApplyRemoteState && sourceBindingExisted && !preserveNormalizedStatus
                && (binding.LastRequestedStatus is not null || binding.LastAppliedStatus is not null))
            {
                binding.LastRequestedStatus = null;
                binding.LastAppliedStatus = null;
            }
            if (shouldApplyRemoteState)
            {
                ApplyRemoteLibraryState(entry, item, importResult.ImportedAt, preserveNormalizedStatus, recoveringSeenState);
                if (!entryWasCreated && fanOutChanges)
                {
                    fanOutOperations.AddRange(CreateFanOutOperations(
                        entry,
                        binding,
                        previousState,
                        importResult.ImportedAt,
                        allowProgress: !item.HasNonContiguousProgress));
                }
            }

            binding.LastSyncedAt = importResult.ImportedAt;
            if (item.LastRemoteUpdateAt > binding.LastRemoteUpdateAt || binding.LastRemoteUpdateAt is null)
            {
                binding.LastRemoteUpdateAt = item.LastRemoteUpdateAt;
            }
            binding.UpdatedAt = importResult.ImportedAt;

            ReplaceProviderListMemberships(db, binding, item.ProviderListNames);
        }

        db.MediaProviderOperations.AddRange(fanOutOperations);

        await db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Imported {Count} {Provider} media items for user {UserId}. Created titles: {CreatedTitles}, created entries: {CreatedEntries}, created bindings: {CreatedBindings}, updated entries: {UpdatedEntries}",
            importedCount,
            importResult.ProviderId,
            userId,
            createdTitles,
            createdEntries,
            createdBindings,
            updatedEntries);

        return new MediaLibraryImportPersistenceResult
        {
            ProviderId = importResult.ProviderId,
            ImportedCount = importedCount,
            CreatedTitles = createdTitles,
            CreatedEntries = createdEntries,
            UpdatedEntries = updatedEntries,
            ImportedAt = importResult.ImportedAt
        };
    }

    private static MediaLibraryEntry CreateLibraryEntry(
        int userId,
        Guid mediaTitleId,
        MediaProviderLibraryItem item,
        DateTimeOffset timestamp)
    {
        return new MediaLibraryEntry
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            MediaTitleId = mediaTitleId,
            Status = item.Status,
            Score = NormalizeScore(item.Score),
            ProgressEpisodes = ClampEpisodeProgress(item.ProgressEpisodes, item.EpisodeCount),
            ProgressChapters = item.ProgressChapters,
            ProgressVolumes = item.ProgressVolumes,
            LastMutationSource = MediaMutationSources.ProviderImport,
            CreatedAt = timestamp,
            UpdatedAt = timestamp
        };
    }

    private static MediaLibraryProviderBinding CreateProviderBinding(
        MediaLibraryEntry entry,
        MediaProviderLink link,
        MediaProviderWriteAccount account,
        MediaProviderLibraryItem item,
        DateTimeOffset timestamp)
    {
        return new MediaLibraryProviderBinding
        {
            Id = Guid.NewGuid(),
            MediaLibraryEntryId = entry.Id,
            MediaProviderLinkId = link.Id,
            ConnectedServiceAccountId = account.Id,
            ProviderAccountId = account.ExternalId,
            ProviderLibraryEntryId = item.ProviderLibraryEntryId,
            LastSyncedAt = timestamp,
            LastRemoteUpdateAt = item.LastRemoteUpdateAt,
            CreatedAt = timestamp,
            UpdatedAt = timestamp,
            MediaLibraryEntry = entry,
            MediaProviderLink = link
        };
    }

    private static void ReplaceProviderListMemberships(
        ApplicationDbContext db,
        MediaLibraryProviderBinding binding,
        IReadOnlyList<string> providerListNames)
    {
        var desiredNames = providerListNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        var removedMemberships = binding.ProviderListMemberships
            .Where(membership => !desiredNames.Contains(membership.Name))
            .ToList();
        db.MediaProviderListMemberships.RemoveRange(removedMemberships);

        var existingNames = binding.ProviderListMemberships
            .Except(removedMemberships)
            .Select(membership => membership.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in desiredNames.OrderBy(name => name, StringComparer.Ordinal))
        {
            if (!existingNames.Contains(name))
            {
                binding.ProviderListMemberships.Add(new MediaProviderListMembership
                {
                    MediaLibraryProviderBindingId = binding.Id,
                    Name = name
                });
            }
        }
    }

    internal static bool ShouldApplyRemoteLibraryState(
        MediaLibraryEntry entry,
        MediaLibraryProviderBinding? binding,
        MediaProviderLibraryItem item,
        string providerId,
        out bool recoveringSeenState)
    {
        // AniList and MyAnimeList have list-entry versions. A SIMKL activity
        // timestamp alone cannot justify replacing existing state on first link.
        var hasOrderedSource = providerId is "anilist" or "myanimelist"
            && (entry.LastLocalEditAt.HasValue || entry.ProviderBindings.Any(candidate =>
                candidate.Id != binding?.Id && candidate.LastRemoteUpdateAt.HasValue
                && candidate.MediaProviderLink?.Provider is "anilist" or "myanimelist"));
        var previousSourceRemoteUpdateAt = binding?.LastRemoteUpdateAt;
        recoveringSeenState = binding is not null && (hasOrderedSource || providerId == "anilist")
            && item.LastRemoteUpdateAt.HasValue
            && item.LastRemoteUpdateAt == previousSourceRemoteUpdateAt
            && CaptureState(entry) != ReadRemoteWatchState(entry, binding, item);
        if (binding is null && !hasOrderedSource)
        {
            return false;
        }

        var latestKnownUpdateAt = entry.ProviderBindings
            .Where(candidate => candidate.Id != binding?.Id)
            .Select(candidate => candidate.LastRemoteUpdateAt)
            .Append(entry.LastLocalEditAt)
            .Where(timestamp => timestamp.HasValue)
            .Select(timestamp => timestamp!.Value)
            .DefaultIfEmpty()
            .Max();

        if (item.LastRemoteUpdateAt is null)
        {
            return latestKnownUpdateAt == default && previousSourceRemoteUpdateAt is null;
        }

        return item.LastRemoteUpdateAt > latestKnownUpdateAt
            && (entry.LastLocalEditAt is not { } localEditAt
                || item.LastRemoteUpdateAt.Value.ToUnixTimeSeconds() > localEditAt.ToUnixTimeSeconds())
            && (previousSourceRemoteUpdateAt is null
                || item.LastRemoteUpdateAt > previousSourceRemoteUpdateAt
                || recoveringSeenState && item.LastRemoteUpdateAt == previousSourceRemoteUpdateAt);
    }

    internal static bool HasRemoteStateChange(
        MediaLibraryEntry entry, MediaLibraryProviderBinding? binding, MediaProviderLibraryItem item, bool preserveScore)
        => CaptureState(entry) != ReadRemoteWatchState(entry, binding, item) with
        {
            Score = preserveScore ? entry.Score : NormalizeScore(item.Score)
        };

    private static bool ShouldPreserveNormalizedStatus(
        MediaLibraryEntry entry,
        MediaLibraryProviderBinding? binding,
        MediaProviderLibraryItem item)
        => binding?.LastRequestedStatus is not null
            && binding.LastAppliedStatus is not null
            && string.Equals(entry.Status, binding.LastRequestedStatus, StringComparison.Ordinal)
            && string.Equals(item.Status, binding.LastAppliedStatus, StringComparison.Ordinal);

    private static MediaLibraryEntryState CaptureState(MediaLibraryEntry entry)
        => new(
            entry.Status,
            entry.Score,
            entry.ProgressEpisodes,
            entry.ProgressChapters,
            entry.ProgressVolumes);

    private static MediaLibraryEntryState ReadRemoteWatchState(
        MediaLibraryEntry entry, MediaLibraryProviderBinding? binding, MediaProviderLibraryItem item)
        => new(
            ShouldPreserveNormalizedStatus(entry, binding, item) ? entry.Status : item.Status,
            entry.Score,
            ClampEpisodeProgress(item.ProgressEpisodes, item.EpisodeCount),
            item.ProgressChapters,
            item.ProgressVolumes);

    private static IReadOnlyList<MediaProviderOperation> CreateFanOutOperations(
        MediaLibraryEntry entry,
        MediaLibraryProviderBinding sourceBinding,
        MediaLibraryEntryState previousState,
        DateTimeOffset timestamp,
        bool allowProgress)
    {
        var operations = new List<MediaProviderOperation>();
        foreach (var target in entry.ProviderBindings.Where(binding =>
                     binding.Id != sourceBinding.Id
                     && binding.ConnectedServiceAccountId.HasValue
                     && binding.MediaProviderLink is { } link
                     && !MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId)))
        {
            if (!string.Equals(previousState.Status, entry.Status, StringComparison.Ordinal)
                && entry.Status != MediaLibraryStatuses.Unknown)
            {
                operations.Add(CreateOperation(
                    target,
                    MediaProviderOperationTypes.ImportFanOutStatus,
                    new MediaStatusUpdateRequest
                    {
                        ProviderMediaId = target.MediaProviderLink!.ExternalId,
                        Status = entry.Status,
                        LastKnownRemoteUpdateAt = target.LastRemoteUpdateAt
                    },
                    timestamp));
            }

            if (previousState.Score != entry.Score)
            {
                operations.Add(CreateOperation(
                    target,
                    MediaProviderOperationTypes.ImportFanOutScore,
                    new MediaScoreUpdateRequest
                    {
                        ProviderMediaId = target.MediaProviderLink!.ExternalId,
                        Score = entry.Score,
                        LastKnownRemoteUpdateAt = target.LastRemoteUpdateAt
                    },
                    timestamp));
            }

            if (allowProgress && (previousState.ProgressEpisodes != entry.ProgressEpisodes
                || previousState.ProgressChapters != entry.ProgressChapters
                || previousState.ProgressVolumes != entry.ProgressVolumes))
            {
                operations.Add(CreateOperation(
                    target,
                    MediaProviderOperationTypes.ImportFanOutProgress,
                    new MediaProgressUpdateRequest
                    {
                        ProviderMediaId = target.MediaProviderLink!.ExternalId,
                        ProgressEpisodes = entry.ProgressEpisodes,
                        ProgressChapters = entry.ProgressChapters,
                        ProgressVolumes = entry.ProgressVolumes,
                        LastKnownRemoteUpdateAt = target.LastRemoteUpdateAt
                    },
                    timestamp));
            }
        }

        return operations;
    }

    private static MediaProviderOperation CreateOperation<TRequest>(
        MediaLibraryProviderBinding binding,
        string operationType,
        TRequest request,
        DateTimeOffset timestamp)
    {
        return new MediaProviderOperation
        {
            Id = Guid.NewGuid(),
            MediaLibraryProviderBindingId = binding.Id,
            OperationType = operationType,
            PayloadJson = JsonSerializer.Serialize(request, SerializerOptions),
            Status = MediaProviderOperationStatuses.Pending,
            AttemptCount = 0,
            NextAttemptAt = timestamp,
            CreatedAt = timestamp,
            UpdatedAt = timestamp,
            MediaLibraryProviderBinding = binding
        };
    }

    private sealed record MediaLibraryEntryState(
        string Status,
        decimal? Score,
        int? ProgressEpisodes,
        int? ProgressChapters,
        int? ProgressVolumes);

    private static void ApplyRemoteLibraryState(
        MediaLibraryEntry entry,
        MediaProviderLibraryItem item,
        DateTimeOffset timestamp,
        bool preserveNormalizedStatus,
        bool preserveScore)
    {
        if (!preserveNormalizedStatus)
        {
            entry.Status = item.Status;
        }
        // A repeated provider version cannot establish whether its score was
        // already acknowledged at a different precision.
        if (!preserveScore)
        {
            entry.Score = NormalizeScore(item.Score);
        }
        entry.ProgressEpisodes = ClampEpisodeProgress(item.ProgressEpisodes, item.EpisodeCount);
        entry.ProgressChapters = item.ProgressChapters;
        entry.ProgressVolumes = item.ProgressVolumes;
        entry.LastMutationSource = MediaMutationSources.ProviderImport;
        entry.UpdatedAt = timestamp;
    }

    private static int? ClampEpisodeProgress(int? progress, int? episodeCount)
    {
        if (progress is null || episodeCount is null or <= 0)
        {
            return progress;
        }

        return Math.Clamp(progress.Value, 0, episodeCount.Value);
    }

    private static decimal? NormalizeScore(decimal? score)
        => score is >= 1m and <= 100m ? score : null;
}
