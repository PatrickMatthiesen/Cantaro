using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed class MediaProviderInitialSyncChangedException : Exception
{
    public MediaProviderInitialSyncChangedException()
        : base("The Cantaro or provider library changed after the preview was created.")
    {
    }
}

public sealed class MediaProviderInitialSyncNotReadyException(string message) : Exception(message);

public sealed class MediaProviderInitialSyncService(
    ApplicationDbContext dbContext,
    IMediaProviderRegistry mediaProviderRegistry,
    MediaLibraryImportService importService,
    MediaProviderInitialSyncGate initialSyncGate)
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] ActiveOperationStatuses =
    [
        MediaProviderOperationStatuses.Pending,
        MediaProviderOperationStatuses.Processing,
        MediaProviderOperationStatuses.Retrying
    ];

    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly IMediaProviderRegistry _mediaProviderRegistry = mediaProviderRegistry;
    private readonly MediaLibraryImportService _importService = importService;
    private readonly MediaProviderInitialSyncGate _initialSyncGate = initialSyncGate;

    public async Task<MediaProviderInitialSyncPreviewDto> PreviewAsync(
        int userId,
        string providerId,
        CancellationToken cancellationToken)
    {
        using var syncLease = await _initialSyncGate.AcquireAsync(userId, cancellationToken);
        var normalizedProviderId = NormalizeProviderId(providerId);
        var targetProvider = _mediaProviderRegistry.GetRequired(normalizedProviderId);
        var account = await RequireAccountAsync(targetProvider, userId, cancellationToken);

        var operationState = await ReadOperationStateAsync(userId, cancellationToken);
        if (operationState.Active > 0)
        {
            return StatusPreview(
                normalizedProviderId,
                "settling",
                operationState,
                "Cantaro is finishing existing provider updates before comparing the new provider.");
        }

        var targetSnapshot = await targetProvider.ReadLibraryForSyncAsync(userId, cancellationToken);
        var targetPlan = await BuildPlanAsync(userId, account, targetSnapshot, cancellationToken);
        if (targetPlan.CantaroEntryCount == 0 && targetPlan.ProviderOnlyItems.Count > 0)
        {
            return new MediaProviderInitialSyncPreviewDto
            {
                ProviderId = normalizedProviderId,
                Status = "import-required",
                ProviderOnly = targetPlan.ProviderOnlyItems.Count,
                Message = "Cantaro is empty, so this provider library should be imported before anything is synced out.",
                GeneratedAt = DateTimeOffset.UtcNow
            };
        }
        return MapPreview(targetPlan);
    }

    public async Task<MediaProviderInitialSyncResultDto> ApplyAsync(
        int userId,
        string providerId,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        using var syncLease = await _initialSyncGate.AcquireAsync(userId, cancellationToken);
        var normalizedProviderId = NormalizeProviderId(providerId);
        var operationState = await ReadOperationStateAsync(userId, cancellationToken);
        if (operationState.Active > 0)
        {
            throw new MediaProviderInitialSyncNotReadyException(
                "Cantaro is still finishing provider updates. Create a fresh preview before applying this sync.");
        }

        var provider = _mediaProviderRegistry.GetRequired(normalizedProviderId);
        var account = await RequireAccountAsync(provider, userId, cancellationToken);
        var snapshot = await provider.ReadLibraryForSyncAsync(userId, cancellationToken);
        var plan = await BuildPlanAsync(userId, account, snapshot, cancellationToken);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(plan.Fingerprint),
                Encoding.UTF8.GetBytes(fingerprint)))
        {
            throw new MediaProviderInitialSyncChangedException();
        }

        var imports = plan.Matches.Where(match => match.ImportsRemote).ToList();
        if (imports.Count > 0)
        {
            await _importService.ImportAsync(userId, account, new MediaProviderLibraryImportResult
            {
                ProviderId = snapshot.ProviderId,
                ImportedAt = snapshot.ImportedAt,
                Items = imports.Select(match => match.RemoteItem!).ToList()
            }, cancellationToken, fanOutChanges: false,
                expectedTitleIds: imports.ToDictionary(
                    match => MediaCatalogIdentity.Create(snapshot.ProviderId, match.RemoteItem!.ProviderMediaId),
                    match => match.Entry.MediaTitleId));
        }

        var batchId = Guid.NewGuid();
        var queuedOperations = await QueuePlanAsync(account, plan, batchId, cancellationToken);
        await _dbContext.SaveChangesAsync(cancellationToken);

        return new MediaProviderInitialSyncResultDto
        {
            ProviderId = normalizedProviderId,
            Status = queuedOperations > 0 ? "queued" : "completed",
            Added = plan.AddCount,
            Updated = plan.UpdateCount,
            AlreadyAligned = plan.AlignedCount,
            ProviderOnly = plan.ProviderOnlyItems.Count,
            NeedsMatching = plan.UnresolvedEntries.Count,
            QueuedOperations = queuedOperations,
            BatchId = queuedOperations > 0 ? batchId : null,
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    public async Task<MediaProviderInitialSyncProgressDto> GetProgressAsync(
        int userId,
        string providerId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        var normalizedProviderId = NormalizeProviderId(providerId);
        _ = _mediaProviderRegistry.GetRequired(normalizedProviderId);
        var states = await _dbContext.MediaProviderOperations
            .Where(operation => operation.BatchId == batchId
                && operation.MediaLibraryProviderBinding!.MediaLibraryEntry!.UserId == userId
                && operation.MediaLibraryProviderBinding.MediaProviderLink!.Provider == normalizedProviderId)
            .GroupBy(operation => operation.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        var active = states
            .Where(state => ActiveOperationStatuses.Contains(state.Status))
            .Sum(state => state.Count);
        var failed = states
            .Where(state => state.Status == MediaProviderOperationStatuses.Failed)
            .Sum(state => state.Count);

        return new MediaProviderInitialSyncProgressDto
        {
            ProviderId = normalizedProviderId,
            Status = active > 0 ? "running" : failed > 0 ? "failed" : "completed",
            PendingOperations = active,
            FailedOperations = failed,
            CheckedAt = DateTimeOffset.UtcNow
        };
    }

    private async Task<InitialSyncPlan> BuildPlanAsync(
        int userId,
        ConnectedServiceAccount account,
        MediaProviderLibraryImportResult snapshot,
        CancellationToken cancellationToken)
    {
        var providerId = NormalizeProviderId(snapshot.ProviderId);
        var allEntries = await _dbContext.MediaLibraryEntries
            .Include(entry => entry.MediaTitle)
                .ThenInclude(title => title!.ProviderLinks)
            .Include(entry => entry.ProviderBindings)
                .ThenInclude(binding => binding.MediaProviderLink)
            .Include(entry => entry.ProviderBindings)
                .ThenInclude(binding => binding.ProviderListMemberships)
            .Where(entry => entry.UserId == userId)
            .OrderBy(entry => entry.Id)
            .ToListAsync(cancellationToken);

        var provider = _mediaProviderRegistry.GetRequired(providerId);
        var entries = allEntries.Where(entry => provider.SupportsMediaKind(entry.MediaTitle!.MediaKind)).ToList();

        var entriesByTitleId = entries.ToDictionary(entry => entry.MediaTitleId);
        var targetLinks = entries.SelectMany(entry => entry.MediaTitle!.ProviderLinks)
            .Where(link => string.Equals(link.Provider, providerId, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(link => link.MediaTitleId);
        var heldTitleIds = targetLinks.Values
            .Where(link => MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId))
            .Select(link => link.MediaTitleId).ToHashSet();
        var remoteItems = snapshot.Items
            .Where(item => !MediaProviderIdentitySafety.IsSyncHeld(providerId, item.ProviderMediaId))
            .DistinctBy(item => item.ProviderMediaId.Trim(), StringComparer.Ordinal)
            .OrderBy(item => item.ProviderMediaId, StringComparer.Ordinal)
            .ToList();
        var referencesByItem = remoteItems.ToDictionary(item => item, item => item.CrossReferences
            .Where(reference => !string.IsNullOrWhiteSpace(reference.ProviderId)
                && !string.IsNullOrWhiteSpace(reference.ProviderMediaId)
                && !MediaProviderIdentitySafety.IsSyncHeld(reference.ProviderId, reference.ProviderMediaId))
            .Select(reference => MediaCatalogIdentity.Create(reference.ProviderId, reference.ProviderMediaId))
            .Distinct()
            .ToArray());
        var identities = remoteItems.Select(item => MediaCatalogIdentity.Create(providerId, item.ProviderMediaId))
            .Concat(referencesByItem.Values.SelectMany(references => references)).ToHashSet();
        var owners = await ReadIdentityOwnersAsync(identities, cancellationToken);

        var providerOnlyItems = new List<MediaProviderLibraryItem>();
        var blockedTitleIds = new HashSet<Guid>();
        var candidates = new List<(MediaLibraryEntry Entry, MediaProviderLibraryItem Item, bool Exact)>();
        foreach (var item in remoteItems)
        {
            var identity = MediaCatalogIdentity.Create(providerId, item.ProviderMediaId);
            var references = referencesByItem[item];
            var referencedTitles = references.Where(owners.ContainsKey)
                .Select(reference => owners[reference]).Distinct().ToArray();
            var exact = owners.TryGetValue(identity, out var exactTitleId);
            Guid? candidateTitleId = exact ? exactTitleId
                : referencedTitles.Length == 1 ? referencedTitles[0] : null;

            if (candidateTitleId is not { } titleId
                || !entriesByTitleId.TryGetValue(titleId, out var entry)
                || heldTitleIds.Contains(titleId)
                || !string.Equals(entry.MediaTitle!.MediaKind, item.MediaKind, StringComparison.OrdinalIgnoreCase)
                || (targetLinks.TryGetValue(titleId, out var targetLink)
                    && MediaCatalogIdentity.Create(targetLink.Provider, targetLink.ExternalId) != identity)
                || referencedTitles.Any(referencedTitle => referencedTitle != titleId)
                || HasConflictingReferences(entry.MediaTitle!, identity, references))
            {
                // Do not treat a rejected match as remote absence during export.
                blockedTitleIds.UnionWith(referencedTitles);
                if (exact) blockedTitleIds.Add(exactTitleId);
                providerOnlyItems.Add(item);
                continue;
            }

            candidates.Add((entry, item, exact));
        }

        var matches = new List<InitialSyncMatch>();
        var matchedTitleIds = new HashSet<Guid>();
        foreach (var group in candidates.GroupBy(candidate => candidate.Entry.MediaTitleId))
        {
            var preferred = group.SingleOrDefault(candidate => candidate.Exact);
            if (preferred.Item is null && !blockedTitleIds.Contains(group.Key) && group.Count() == 1)
            {
                preferred = group.Single();
            }

            if (preferred.Item is not null)
            {
                matchedTitleIds.Add(group.Key);
                matches.Add(CreateMatch(preferred.Entry, providerId, account.ExternalAccountId, preferred.Item));
            }
            else
            {
                blockedTitleIds.Add(group.Key);
            }

            providerOnlyItems.AddRange(group.Where(candidate => candidate.Item != preferred.Item)
                .Select(candidate => candidate.Item));
        }

        var unresolvedEntries = new List<MediaLibraryEntry>();
        foreach (var entry in entries.Where(entry =>
                     !matchedTitleIds.Contains(entry.MediaTitleId) && !heldTitleIds.Contains(entry.MediaTitleId)))
        {
            if (blockedTitleIds.Contains(entry.MediaTitleId) || !targetLinks.ContainsKey(entry.MediaTitleId))
            {
                unresolvedEntries.Add(entry);
                continue;
            }

            matches.Add(CreateMatch(entry, providerId, account.ExternalAccountId, remoteItem: null));
        }

        await VerifyImportedExportsAsync(userId, account, providerId, matches, cancellationToken);
        return new InitialSyncPlan
        {
            ProviderId = providerId,
            CantaroEntryCount = entries.Count,
            Matches = matches,
            ProviderOnlyItems = providerOnlyItems,
            UnresolvedEntries = unresolvedEntries,
            Fingerprint = CreateFingerprint(entries, snapshot, account, matches, owners)
        };
    }

    private async Task<Dictionary<MediaCatalogIdentity, Guid>> ReadIdentityOwnersAsync(
        HashSet<MediaCatalogIdentity> identities,
        CancellationToken cancellationToken)
    {
        if (identities.Count == 0) return [];

        var providers = identities.Select(identity => identity.ProviderId).Distinct().ToArray();
        var externalIds = identities.Select(identity => identity.ProviderMediaId).Distinct().ToArray();
        var links = await _dbContext.MediaProviderLinks.AsNoTracking()
            .Where(link => providers.Contains(link.Provider) && externalIds.Contains(link.ExternalId))
            .Select(link => new { link.Provider, link.ExternalId, link.MediaTitleId })
            .ToListAsync(cancellationToken);
        return links.Select(link => (Identity: MediaCatalogIdentity.Create(link.Provider, link.ExternalId), link.MediaTitleId))
            .Where(link => identities.Contains(link.Identity))
            .ToDictionary(link => link.Identity, link => link.MediaTitleId);
    }

    private static bool HasConflictingReferences(
        MediaTitle title, MediaCatalogIdentity identity, IReadOnlyList<MediaCatalogIdentity> references)
    {
        var identities = references.Append(identity).Concat(title.ProviderLinks
            .Select(link => MediaCatalogIdentity.Create(link.Provider, link.ExternalId)));
        return identities.Distinct().GroupBy(candidate => candidate.ProviderId).Any(group => group.Count() > 1);
    }

    private async Task VerifyImportedExportsAsync(
        int userId, ConnectedServiceAccount targetAccount, string targetProviderId,
        IReadOnlyList<InitialSyncMatch> matches, CancellationToken cancellationToken)
    {
        var sources = new Dictionary<int, IReadOnlyDictionary<string, MediaProviderLibraryItem>>();
        foreach (var match in matches.Where(match =>
                     match.KeepsRemote && !match.ImportsRemote
                     && match.RemoteItem?.LastRemoteUpdateAt is not null
                     && match.Entry.LastMutationSource == MediaMutationSources.ProviderImport))
        {
            var targetVersion = match.RemoteItem!.LastRemoteUpdateAt!.Value;
            if (match.Entry.ProviderBindings.Any(binding =>
                binding.ProviderAccountId == targetAccount.ExternalAccountId
                && binding.MediaProviderLink?.Provider == targetProviderId
                && binding.MediaProviderLink.ExternalId == match.Request.ProviderMediaId
                && binding.LastRemoteUpdateAt > targetVersion))
            {
                continue;
            }

            var source = match.Entry.ProviderBindings
                .Where(binding => binding.ConnectedServiceAccountId.HasValue
                    && binding.MediaProviderLink?.Provider is "anilist" or "myanimelist"
                    && binding.MediaProviderLink.Provider != targetProviderId
                    && MediaLibraryStateSyncRequest.IsNewerVersion(binding.LastRemoteUpdateAt, targetVersion))
                .OrderByDescending(binding => binding.LastRemoteUpdateAt)
                .ThenBy(binding => binding.Id)
                .FirstOrDefault();
            if (source?.ConnectedServiceAccountId is not { } accountId)
            {
                continue;
            }

            if (!sources.TryGetValue(accountId, out var items))
            {
                items = await ReadSourceItemsAsync(userId, source, cancellationToken);
                sources.Add(accountId, items);
            }

            // A binding can record a version that Cantaro never applied.
            // Require the source to still have that version and the saved state.
            if (items.TryGetValue(source.MediaProviderLink!.ExternalId, out var item)
                && item.LastRemoteUpdateAt == source.LastRemoteUpdateAt
                && !MediaLibraryImportService.HasRemoteStateChange(match.Entry, source, item, preserveScore: false))
            {
                match.Request.VerifiedSourceBindingId = source.Id;
                match.Request.VerifiedSourceVersion = source.LastRemoteUpdateAt;
                match.KeepsRemote = false;
                match.RequiresWrite = true;
            }
        }
    }

    private async Task<IReadOnlyDictionary<string, MediaProviderLibraryItem>> ReadSourceItemsAsync(
        int userId, MediaLibraryProviderBinding source, CancellationToken cancellationToken)
    {
        var provider = _mediaProviderRegistry.GetRequired(source.MediaProviderLink!.Provider);
        var account = await provider.GetConnectedAccountAsync(userId, cancellationToken);
        if (account is null || account.Id != source.ConnectedServiceAccountId || account.ExternalAccountId != source.ProviderAccountId)
        {
            return new Dictionary<string, MediaProviderLibraryItem>();
        }

        try
        {
            var snapshot = await provider.ReadLibraryForSyncAsync(userId, cancellationToken);
            return snapshot.Items.DistinctBy(item => item.ProviderMediaId).ToDictionary(item => item.ProviderMediaId, StringComparer.Ordinal);
        }
        catch (Exception exception) when (exception is PlatformApiException or AniListRequestException
            or MyAnimeListRequestException or HttpRequestException)
        {
            return new Dictionary<string, MediaProviderLibraryItem>();
        }
    }

    private async Task<int> QueuePlanAsync(
        ConnectedServiceAccount account,
        InitialSyncPlan plan,
        Guid? batchId,
        CancellationToken cancellationToken)
    {
        var activeBindingIds = await _dbContext.MediaProviderOperations
            .Where(operation => ActiveOperationStatuses.Contains(operation.Status))
            .Select(operation => operation.MediaLibraryProviderBindingId)
            .ToHashSetAsync(cancellationToken);
        var timestamp = DateTimeOffset.UtcNow;
        var queued = 0;

        foreach (var match in plan.Matches)
        {
            if (match.KeepsRemote)
            {
                continue;
            }

            var link = EnsureProviderLink(match, plan.ProviderId, timestamp);
            var binding = EnsureProviderBinding(match, link, account, timestamp);
            ReplaceProviderListMemberships(binding, match.RemoteItem?.ProviderListNames ?? []);

            if (!match.RequiresWrite)
            {
                binding.LastSyncedAt = timestamp;
                binding.UpdatedAt = timestamp;
                continue;
            }

            if (activeBindingIds.Contains(binding.Id))
            {
                continue;
            }

            _dbContext.MediaProviderOperations.Add(new MediaProviderOperation
            {
                Id = Guid.NewGuid(),
                MediaLibraryProviderBindingId = binding.Id,
                BatchId = batchId,
                OperationType = MediaProviderOperationTypes.SyncLibraryState,
                PayloadJson = JsonSerializer.Serialize(match.Request, SerializerOptions),
                Status = MediaProviderOperationStatuses.Pending,
                AttemptCount = 0,
                NextAttemptAt = timestamp,
                CreatedAt = timestamp,
                UpdatedAt = timestamp,
                MediaLibraryProviderBinding = binding
            });
            activeBindingIds.Add(binding.Id);
            queued++;
        }

        return queued;
    }

    private MediaProviderLink EnsureProviderLink(
        InitialSyncMatch match,
        string providerId,
        DateTimeOffset timestamp)
    {
        var existing = match.Entry.MediaTitle!.ProviderLinks.FirstOrDefault(
            link => string.Equals(link.Provider, providerId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (match.RemoteItem is not null)
            {
                existing.ExternalUrl = match.RemoteItem.ExternalUrl ?? existing.ExternalUrl;
                existing.LastVerifiedAt = timestamp;
                existing.UpdatedAt = timestamp;
            }
            return existing;
        }

        var remoteItem = match.RemoteItem
            ?? throw new InvalidOperationException("A provider link cannot be created without an exact remote identity.");
        var link = new MediaProviderLink
        {
            Id = Guid.NewGuid(),
            MediaTitleId = match.Entry.MediaTitleId,
            Provider = providerId,
            ExternalId = remoteItem.ProviderMediaId,
            ExternalUrl = remoteItem.ExternalUrl,
            Confidence = 1m,
            LinkSource = MediaMappingSources.Imported,
            LastVerifiedAt = timestamp,
            CreatedAt = timestamp,
            UpdatedAt = timestamp,
            MediaTitle = match.Entry.MediaTitle
        };
        match.Entry.MediaTitle.ProviderLinks.Add(link);
        _dbContext.MediaProviderLinks.Add(link);
        return link;
    }

    private MediaLibraryProviderBinding EnsureProviderBinding(
        InitialSyncMatch match,
        MediaProviderLink link,
        ConnectedServiceAccount account,
        DateTimeOffset timestamp)
    {
        var binding = match.Entry.ProviderBindings.FirstOrDefault(candidate =>
            candidate.MediaProviderLinkId == link.Id
            && string.Equals(candidate.ProviderAccountId, account.ExternalAccountId, StringComparison.Ordinal));
        if (binding is null)
        {
            binding = new MediaLibraryProviderBinding
            {
                Id = Guid.NewGuid(),
                MediaLibraryEntryId = match.Entry.Id,
                MediaProviderLinkId = link.Id,
                ConnectedServiceAccountId = account.Id,
                ProviderAccountId = account.ExternalAccountId,
                ProviderLibraryEntryId = match.RemoteItem?.ProviderLibraryEntryId,
                LastRemoteUpdateAt = match.RemoteItem?.LastRemoteUpdateAt,
                CreatedAt = timestamp,
                UpdatedAt = timestamp,
                MediaLibraryEntry = match.Entry,
                MediaProviderLink = link,
                ConnectedServiceAccount = account
            };
            match.Entry.ProviderBindings.Add(binding);
            _dbContext.MediaLibraryProviderBindings.Add(binding);
        }
        else
        {
            binding.ConnectedServiceAccountId = account.Id;
            binding.ConnectedServiceAccount = account;
            binding.ProviderLibraryEntryId = match.RemoteItem?.ProviderLibraryEntryId
                ?? binding.ProviderLibraryEntryId;
            if (match.RemoteItem?.LastRemoteUpdateAt is { } remoteUpdateAt
                && (binding.LastRemoteUpdateAt is null || remoteUpdateAt > binding.LastRemoteUpdateAt))
            {
                binding.LastRemoteUpdateAt = remoteUpdateAt;
            }
            binding.UpdatedAt = timestamp;
        }

        return binding;
    }

    private void ReplaceProviderListMemberships(
        MediaLibraryProviderBinding binding,
        IReadOnlyList<string> providerListNames)
    {
        var desired = providerListNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);
        var removed = binding.ProviderListMemberships
            .Where(membership => !desired.Contains(membership.Name))
            .ToList();
        _dbContext.MediaProviderListMemberships.RemoveRange(removed);

        var existing = binding.ProviderListMemberships
            .Except(removed)
            .Select(membership => membership.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in desired.Where(name => !existing.Contains(name)))
        {
            binding.ProviderListMemberships.Add(new MediaProviderListMembership
            {
                MediaLibraryProviderBindingId = binding.Id,
                Name = name
            });
        }
    }

    private static InitialSyncMatch CreateMatch(
        MediaLibraryEntry entry,
        string providerId,
        string providerAccountId,
        MediaProviderLibraryItem? remoteItem)
    {
        var title = entry.MediaTitle!;
        var providerMediaId = remoteItem?.ProviderMediaId
            ?? title.ProviderLinks.First(link =>
                string.Equals(link.Provider, providerId, StringComparison.OrdinalIgnoreCase)).ExternalId;
        int? progressEpisodes = title.PrimaryProgressDimension == MediaProgressDimensions.Episode
            ? entry.ProgressEpisodes ?? (remoteItem is null ? 0 : null)
            : null;
        var tracksReadingProgress = title.MediaKind == MediaKinds.Manga
            || title.PrimaryProgressDimension is MediaProgressDimensions.Chapter or MediaProgressDimensions.Volume;
        int? progressChapters = tracksReadingProgress ? entry.ProgressChapters ?? (remoteItem is null ? 0 : null) : null;
        int? progressVolumes = tracksReadingProgress ? entry.ProgressVolumes ?? (remoteItem is null ? 0 : null) : null;
        var progressChanged = remoteItem is null
            || progressEpisodes.HasValue && progressEpisodes != (remoteItem.ProgressEpisodes ?? 0)
            || progressChapters.HasValue && progressChapters != (remoteItem.ProgressChapters ?? 0)
            || progressVolumes.HasValue && progressVolumes != (remoteItem.ProgressVolumes ?? 0);
        // Aggregate progress cannot safely describe a provider history with gaps.
        // Only explicit progress edits may replace that history with a watched-through range.
        var updateProgress = progressChanged && remoteItem?.HasNonContiguousProgress != true;
        var binding = entry.ProviderBindings.FirstOrDefault(candidate =>
            candidate.MediaProviderLink?.Provider == providerId
            && candidate.MediaProviderLink.ExternalId == providerMediaId
            && candidate.ProviderAccountId == providerAccountId);
        var statusAligned = remoteItem is not null && (
            string.Equals(entry.Status, remoteItem.Status, StringComparison.Ordinal)
            || binding?.LastRequestedStatus == entry.Status
                && binding.LastAppliedStatus == remoteItem.Status);
        var request = new MediaLibraryStateSyncRequest
        {
            UpdateStatus = !statusAligned,
            UpdateProgress = updateProgress,
            UpdateScore = remoteItem is null || ProjectProviderScore(providerId, entry.Score) != NormalizeScore(remoteItem.Score),
            ProviderMediaId = providerMediaId,
            Status = entry.Status,
            Score = entry.Score,
            ProgressEpisodes = progressEpisodes,
            ProgressChapters = progressChapters,
            ProgressVolumes = progressVolumes,
            LastKnownRemoteUpdateAt = remoteItem?.LastRemoteUpdateAt,
            ExpectMissingRemote = remoteItem is null
        };

        var importsRemote = remoteItem?.LastRemoteUpdateAt is not null
            && MediaLibraryImportService.ShouldApplyRemoteLibraryState(
                entry, binding, remoteItem, providerId, out var recoveringSeenState)
            && MediaLibraryImportService.HasRemoteStateChange(entry, binding, remoteItem, recoveringSeenState);
        var hasChanges = request.UpdateStatus || request.UpdateProgress || request.UpdateScore;
        var keepsRemote = importsRemote || hasChanges && (remoteItem is not null
            ? remoteItem.LastRemoteUpdateAt is not { } remoteUpdateAt
                || !MediaLibraryStateSyncRequest.IsNewerVersion(entry.LastLocalEditAt, remoteUpdateAt)
                || binding?.LastRemoteUpdateAt > remoteUpdateAt
            : binding?.LastRemoteUpdateAt is not null || binding?.LastSyncedAt is not null);

        return new InitialSyncMatch
        {
            Entry = entry,
            RemoteItem = remoteItem,
            Request = request,
            RequiresWrite = hasChanges && !keepsRemote,
            KeepsRemote = keepsRemote,
            ImportsRemote = importsRemote
        };
    }

    private static string CreateFingerprint(
        IReadOnlyList<MediaLibraryEntry> entries,
        MediaProviderLibraryImportResult snapshot,
        ConnectedServiceAccount account,
        IReadOnlyList<InitialSyncMatch> matches,
        IReadOnlyDictionary<MediaCatalogIdentity, Guid> identityOwners)
    {
        var canonical = entries
            .OrderBy(entry => entry.Id)
            .Select(entry => new
            {
                entry.Id,
                entry.MediaTitle!.MediaKind,
                entry.Status,
                Score = NormalizeScore(entry.Score),
                entry.ProgressEpisodes,
                entry.ProgressChapters,
                entry.ProgressVolumes,
                entry.LastLocalEditAt,
                Bindings = entry.ProviderBindings
                    .OrderBy(binding => binding.Id)
                    .Select(binding => new
                    {
                        binding.MediaProviderLinkId, binding.ProviderAccountId, binding.LastRemoteUpdateAt,
                        WasSynced = binding.LastSyncedAt.HasValue, binding.LastRequestedStatus, binding.LastAppliedStatus
                    }),
                ProviderLinks = entry.MediaTitle!.ProviderLinks
                    .OrderBy(link => link.Provider, StringComparer.Ordinal)
                    .ThenBy(link => link.ExternalId, StringComparer.Ordinal)
                    .Select(link => new { Provider = NormalizeProviderId(link.Provider), link.ExternalId })
            });
        var remote = snapshot.Items
            .Where(item => !MediaProviderIdentitySafety.IsSyncHeld(snapshot.ProviderId, item.ProviderMediaId))
            .OrderBy(item => item.ProviderMediaId, StringComparer.Ordinal)
            .Select(item => new
            {
                item.ProviderMediaId,
                item.MediaKind,
                item.Status,
                Score = NormalizeScore(item.Score),
                item.ProgressEpisodes,
                item.ProgressChapters,
                item.ProgressVolumes,
                item.LastRemoteUpdateAt,
                item.HasNonContiguousProgress,
                item.WatchedEpisodes,
                CrossReferences = item.CrossReferences
                    .OrderBy(reference => reference.ProviderId, StringComparer.Ordinal)
                    .ThenBy(reference => reference.ProviderMediaId, StringComparer.Ordinal)
                    .Select(reference => new
                    {
                        ProviderId = NormalizeProviderId(reference.ProviderId),
                        reference.ProviderMediaId
                    })
            });
        var json = JsonSerializer.Serialize(new
        {
            ProviderId = NormalizeProviderId(snapshot.ProviderId),
            AccountId = account.Id,
            account.ExternalAccountId,
            Canonical = canonical,
            Remote = remote,
            IdentityOwners = identityOwners.OrderBy(owner => owner.Key.ProviderId, StringComparer.Ordinal)
                .ThenBy(owner => owner.Key.ProviderMediaId, StringComparer.Ordinal),
            VerifiedExports = matches.Where(match => match.Request.VerifiedSourceBindingId.HasValue)
                .Select(match => new { match.Entry.Id, match.Request.VerifiedSourceBindingId, match.Request.VerifiedSourceVersion })
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    }

    private static MediaProviderInitialSyncPreviewDto MapPreview(InitialSyncPlan plan)
    {
        return new MediaProviderInitialSyncPreviewDto
        {
            ProviderId = plan.ProviderId,
            Status = "ready",
            Fingerprint = plan.Fingerprint,
            WillAdd = plan.AddCount,
            WillUpdate = plan.UpdateCount,
            AlreadyAligned = plan.AlignedCount,
            ProviderOnly = plan.ProviderOnlyItems.Count,
            NeedsMatching = plan.UnresolvedEntries.Count,
            UnresolvedTitles = plan.UnresolvedEntries.Select(entry => new MediaProviderInitialSyncTitleDto
            {
                MediaTitleId = entry.MediaTitleId,
                Title = entry.MediaTitle!.CanonicalTitle,
                MediaKind = entry.MediaTitle.MediaKind
            }).ToList(),
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    private static MediaProviderInitialSyncPreviewDto StatusPreview(
        string providerId,
        string status,
        ProviderOperationState operationState,
        string message)
    {
        return new MediaProviderInitialSyncPreviewDto
        {
            ProviderId = providerId,
            Status = status,
            PendingOperations = operationState.Active,
            Message = message,
            GeneratedAt = DateTimeOffset.UtcNow
        };
    }

    private async Task<ProviderOperationState> ReadOperationStateAsync(
        int userId,
        CancellationToken cancellationToken)
    {
        var states = await _dbContext.MediaProviderOperations
            .Where(operation => operation.MediaLibraryProviderBinding!.MediaLibraryEntry!.UserId == userId)
            .GroupBy(operation => operation.Status)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return new ProviderOperationState(
            states.Where(state => ActiveOperationStatuses.Contains(state.Status)).Sum(state => state.Count));
    }

    private static async Task<ConnectedServiceAccount> RequireAccountAsync(
        IMediaProvider provider,
        int userId,
        CancellationToken cancellationToken)
    {
        return await provider.GetConnectedAccountAsync(userId, cancellationToken)
            ?? throw new InvalidOperationException($"{provider.ProviderId} is not connected.");
    }

    private static string NormalizeProviderId(string providerId)
        => providerId.Trim().ToLowerInvariant();

    private static decimal? NormalizeScore(decimal? score)
        => score is >= 1m and <= 100m ? score : null;

    private static decimal? ProjectProviderScore(string providerId, decimal? score)
    {
        var normalized = NormalizeScore(score);
        if (normalized is null)
        {
            return null;
        }

        if (providerId is MediaObservationSiteIdentifiers.MyAnimeList or MediaObservationSiteIdentifiers.Simkl)
        {
            return Math.Clamp(
                decimal.Round(normalized.Value / 10m, 0, MidpointRounding.AwayFromZero),
                1m,
                10m) * 10m;
        }

        return decimal.Round(normalized.Value, 0, MidpointRounding.AwayFromZero);
    }

    private sealed class InitialSyncPlan
    {
        public required string ProviderId { get; init; }
        public required int CantaroEntryCount { get; init; }
        public required IReadOnlyList<InitialSyncMatch> Matches { get; init; }
        public required IReadOnlyList<MediaProviderLibraryItem> ProviderOnlyItems { get; init; }
        public required IReadOnlyList<MediaLibraryEntry> UnresolvedEntries { get; init; }
        public required string Fingerprint { get; init; }

        public int AddCount => Matches.Count(match => match.RequiresWrite && match.RemoteItem is null);
        public int UpdateCount => Matches.Count(match => match.ImportsRemote || match.RemoteItem is not null && match.RequiresWrite);
        public int AlignedCount => Matches.Count(match => !match.RequiresWrite && !match.KeepsRemote);
    }

    private sealed class InitialSyncMatch
    {
        public required MediaLibraryEntry Entry { get; init; }
        public required MediaProviderLibraryItem? RemoteItem { get; init; }
        public required MediaLibraryStateSyncRequest Request { get; init; }
        public required bool RequiresWrite { get; set; }
        public required bool KeepsRemote { get; set; }
        public required bool ImportsRemote { get; init; }
    }

    private sealed record ProviderOperationState(int Active);
}
