using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Cantaro.Api.Controllers;

internal sealed class MediaProviderOAuthState
{
    public required int UserId { get; set; }
    public required string ProviderId { get; set; }
    public required string ReturnUrl { get; set; }
    public required string Trigger { get; set; }
    public required string CodeVerifier { get; set; }
    public required long CreatedAtTicksUtc { get; set; }
}

[ApiController]
[Route("api/media")]
[Authorize]
public class MediaProvidersController(
    ApplicationDbContext dbContext,
    IMediaProviderRegistry mediaProviderRegistry,
    MediaLibraryImportQueue mediaLibraryImportQueue,
    MediaProviderOperationProcessor mediaProviderOperationProcessor,
    MediaLibraryEventHub mediaLibraryEventHub,
    MediaEpisodeIdentityService mediaEpisodeIdentityService,
    IAioStreamsAnimeEnricher aioStreamsAnimeEnricher,
    MediaCatalogCanonicalizationService catalogService,
    UserManager<User> userManager,
    ILogger<MediaProvidersController> logger,
    IDataProtectionProvider dataProtectionProvider,
    IFrontendUrlResolver urlResolver) : ControllerBase
{
    private readonly ApplicationDbContext _dbContext = dbContext;
    private readonly IMediaProviderRegistry _mediaProviderRegistry = mediaProviderRegistry;
    private readonly MediaLibraryImportQueue _mediaLibraryImportQueue = mediaLibraryImportQueue;
    private readonly MediaProviderOperationProcessor _mediaProviderOperationProcessor = mediaProviderOperationProcessor;
    private readonly MediaLibraryEventHub _mediaLibraryEventHub = mediaLibraryEventHub;
    private readonly MediaEpisodeIdentityService _mediaEpisodeIdentityService = mediaEpisodeIdentityService;
    private readonly IAioStreamsAnimeEnricher _aioStreamsAnimeEnricher = aioStreamsAnimeEnricher;
    private readonly MediaCatalogCanonicalizationService _catalogService = catalogService;
    private readonly UserManager<User> _userManager = userManager;
    private readonly ILogger<MediaProvidersController> _logger = logger;
    private readonly IDataProtector _stateProtector = dataProtectionProvider.CreateProtector("MediaProvider.OAuth.State");
    private readonly IFrontendUrlResolver _urlResolver = urlResolver;

    [HttpGet("providers/{providerId}/status")]
    public async Task<ActionResult<MediaProviderAccountStatusDto>> GetStatus(string providerId, CancellationToken cancellationToken)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        var userId = await GetCurrentUserIdAsync();
        var provider = _mediaProviderRegistry.GetRequired(providerId);
        var account = await provider.GetConnectedAccountAsync(userId, cancellationToken);

        return Ok(new MediaProviderAccountStatusDto
        {
            ProviderId = provider.ProviderId,
            IsConnected = account is not null && account.ConnectionState != "disconnected",
            ConnectionState = account?.ConnectionState ?? "disconnected",
            NeedsReconnect = account?.ConnectionState == "reconnect_required",
            DisplayName = account?.DisplayName,
            ExternalAccountId = account?.ExternalAccountId,
            ConnectedAt = account?.CreatedAt
        });
    }

    [HttpGet("providers/{providerId}/connect")]
    public async Task<ActionResult> Connect(string providerId, [FromQuery] string? route = null, [FromQuery] string? trigger = null)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        var normalizedProviderId = providerId.ToLowerInvariant();
        var userId = await GetCurrentUserIdAsync();
        var safeReturnRoute = SanitizeReturnUrl(route, "/");
        var codeVerifier = MediaProviderPkce.GenerateCodeVerifier();

        var state = new MediaProviderOAuthState
        {
            UserId = userId,
            ProviderId = normalizedProviderId,
            ReturnUrl = safeReturnRoute,
            Trigger = string.IsNullOrWhiteSpace(trigger) ? "media-provider-connect" : trigger,
            CodeVerifier = codeVerifier,
            CreatedAtTicksUtc = DateTime.UtcNow.Ticks
        };

        var protectedState = _stateProtector.Protect(JsonSerializer.Serialize(state));

        try
        {
            var provider = _mediaProviderRegistry.GetRequired(normalizedProviderId);
            var codeChallenge = provider.BuildCodeChallenge(codeVerifier);
            var redirectUri = provider.ResolveRedirectUri(
                _urlResolver.GetCallbackUrls($"api/media/providers/{normalizedProviderId}/callback"));
            var authorizationUrl = provider.GetAuthorizationUrl(redirectUri, protectedState, codeChallenge);
            return Redirect(authorizationUrl);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Media provider {ProviderId} is not configured for OAuth connect.", normalizedProviderId);
            var frontendUrl = _urlResolver.GetFrontendUrl();
            var separator = safeReturnRoute.Contains('?') ? '&' : '?';
            return Redirect($"{frontendUrl}{safeReturnRoute}{separator}error=provider_not_configured&provider={normalizedProviderId}");
        }
    }

    [HttpGet("providers/{providerId}/callback")]
    [AllowAnonymous]
    public async Task<ActionResult> Callback(string providerId, [FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error, CancellationToken cancellationToken)
    {
        var normalizedProviderId = providerId.ToLowerInvariant();
        var frontendUrl = _urlResolver.GetFrontendUrl();

        if (!_mediaProviderRegistry.IsSupported(normalizedProviderId))
        {
            return Redirect($"{frontendUrl}/?error=media_provider_not_supported");
        }

        if (!string.IsNullOrWhiteSpace(error))
        {
            return Redirect($"{frontendUrl}/?error=oauth_denied&provider={normalizedProviderId}");
        }

        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
        {
            return Redirect($"{frontendUrl}/?error=invalid_callback&provider={normalizedProviderId}");
        }

        try
        {
            var payloadJson = _stateProtector.Unprotect(state);
            var payload = JsonSerializer.Deserialize<MediaProviderOAuthState>(payloadJson);
            if (payload is null || payload.UserId <= 0 || !string.Equals(payload.ProviderId, normalizedProviderId, StringComparison.OrdinalIgnoreCase))
            {
                return Redirect($"{frontendUrl}/?error=invalid_state&provider={normalizedProviderId}");
            }

            var createdAt = new DateTime(payload.CreatedAtTicksUtc, DateTimeKind.Utc);
            if (DateTime.UtcNow - createdAt > TimeSpan.FromMinutes(10))
            {
                return Redirect($"{frontendUrl}/?error=state_expired&provider={normalizedProviderId}");
            }

            var provider = _mediaProviderRegistry.GetRequired(normalizedProviderId);
            var redirectUri = provider.ResolveRedirectUri(
                _urlResolver.GetCallbackUrls($"api/media/providers/{normalizedProviderId}/callback"));
            await provider.ExchangeCodeAndSaveAsync(payload.UserId, code, redirectUri, payload.CodeVerifier, cancellationToken);

            var separator = payload.ReturnUrl.Contains('?') ? '&' : '?';
            return Redirect($"{frontendUrl}{payload.ReturnUrl}{separator}connected=true&provider={normalizedProviderId}&trigger={Uri.EscapeDataString(payload.Trigger)}");
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Media provider {ProviderId} callback failed.", normalizedProviderId);
            return Redirect($"{frontendUrl}/?error=exchange_failed&provider={normalizedProviderId}");
        }
    }

    [HttpPost("providers/{providerId}/disconnect")]
    public async Task<ActionResult> Disconnect(string providerId, CancellationToken cancellationToken)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        var userId = await GetCurrentUserIdAsync();
        var provider = _mediaProviderRegistry.GetRequired(providerId);
        await provider.DisconnectAsync(userId, cancellationToken);
        return Ok(new { message = $"{provider.ProviderId} disconnected" });
    }

    [HttpPost("providers/{providerId}/import")]
    public async Task<ActionResult<MediaImportRequestDto>> Import(string providerId, CancellationToken cancellationToken)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        var userId = await GetCurrentUserIdAsync();
        var provider = _mediaProviderRegistry.GetRequired(providerId);
        var account = await provider.GetConnectedAccountAsync(userId, cancellationToken);
        if (account is null)
        {
            return BadRequest(new { error = $"{provider.ProviderId} is not connected." });
        }

        if (account.ConnectionState == "reconnect_required")
        {
            return Conflict(new { code = "platform_reconnect_required" });
        }

        var workItem = await _mediaLibraryImportQueue.EnqueueAsync(userId, provider.ProviderId, cancellationToken);

        return Accepted(new MediaImportRequestDto
        {
            ProviderId = workItem.ProviderId,
            ImportId = workItem.ImportId,
            Status = "queued"
        });
    }

    [HttpGet("providers/{providerId}/import/events")]
    public async Task<IResult> StreamImportEvents(
        string providerId,
        [FromQuery] Guid? importId,
        CancellationToken cancellationToken)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return TypedResults.NotFound();
        }

        var userId = await GetCurrentUserIdAsync();
        return TypedResults.ServerSentEvents(
            ReadImportEvents(providerId, userId, importId, cancellationToken));
    }

    private async IAsyncEnumerable<SseItem<MediaLibraryImportEventDto>> ReadImportEvents(
        string providerId,
        int userId,
        Guid? importId,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var reader = _mediaLibraryImportQueue.Subscribe(userId, out var subscriptionId);

        try
        {
            if (importId.HasValue
                && _mediaLibraryImportQueue.TryGetLatestEvent(importId.Value, out var latestEvent)
                && latestEvent is not null
                && string.Equals(latestEvent.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                yield return new SseItem<MediaLibraryImportEventDto>(latestEvent);
                if (IsTerminalImportStatus(latestEvent.Status))
                {
                    yield break;
                }
            }

            await foreach (var importEvent in reader.ReadAllAsync(cancellationToken))
            {
                if (!string.Equals(importEvent.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (importId.HasValue && importEvent.ImportId != importId.Value)
                {
                    continue;
                }

                yield return new SseItem<MediaLibraryImportEventDto>(importEvent);
                if (importId.HasValue && IsTerminalImportStatus(importEvent.Status))
                {
                    yield break;
                }
            }
        }
        finally
        {
            _mediaLibraryImportQueue.Unsubscribe(userId, subscriptionId);
        }
    }

    private static bool IsTerminalImportStatus(string status)
    {
        return status is "completed" or "failed" or "reconnect_required";
    }

    [HttpGet("providers/{providerId}/search")]
    public async Task<ActionResult<IReadOnlyList<MediaProviderSearchResultDto>>> Search(
        string providerId,
        [FromQuery] string query,
        [FromQuery] List<string>? mediaKinds,
        [FromQuery] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return BadRequest(new { error = "Search query is required." });
        }

        var userId = await GetCurrentUserIdAsync();
        var provider = _mediaProviderRegistry.GetRequired(providerId);
        var results = await provider.SearchAsync(
            userId,
            new MediaCatalogSearchRequest
            {
                Query = query,
                MediaKinds = mediaKinds ?? [],
                Limit = Math.Clamp(limit, 1, 50)
            },
            cancellationToken);

        var libraryStates = await GetLibraryStatesAsync(userId, provider.ProviderId, results.Select(result => result.ProviderMediaId), cancellationToken);

        return Ok(results.Select(result => MapSearchResult(result, libraryStates)).ToList());
    }

    [HttpGet("providers/{providerId}/titles/{providerMediaId}")]
    public async Task<ActionResult<MediaProviderTitleDetailsDto>> GetTitleDetails(string providerId, string providerMediaId, CancellationToken cancellationToken)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        var userId = await GetCurrentUserIdAsync();
        var provider = _mediaProviderRegistry.GetRequired(providerId);
        var identity = MediaCatalogIdentity.Create(provider.ProviderId, providerMediaId);
        providerMediaId = identity.ProviderMediaId;
        var isSyncHeld = MediaProviderIdentitySafety.IsSyncHeld(identity.ProviderId, providerMediaId);
        var aliases = await MediaProviderIdentitySafety.FindSimklAliasIdsAsync(_dbContext, [identity], cancellationToken);
        var cachedLinks = await _dbContext.MediaProviderLinks
            .AsNoTracking()
            .Include(link => link.MediaTitle)
            .Where(link => link.Provider == identity.ProviderId
                && (link.ExternalId == providerMediaId || aliases.Contains(link.ExternalId)))
            .Take(2)
            .ToListAsync(cancellationToken);
        if (cachedLinks.Count > 1)
        {
            return Conflict(new { error = MediaProviderIdentitySafety.IdentityConflictReason });
        }
        var cachedLink = cachedLinks.SingleOrDefault();
        MediaProviderTitleDetails? details;
        try
        {
            details = await provider.GetTitleDetailsAsync(userId, providerMediaId, cancellationToken);
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested
            && cachedLink?.MediaTitle is not null
            && cachedLink.AvailabilitySnapshot is not null)
        {
            _logger.LogWarning(
                ex,
                "Provider {ProviderId} title details for {ProviderMediaId} failed. Serving cached title details.",
                provider.ProviderId,
                providerMediaId);
            var cachedLibraryState = await GetLibraryStateAsync(userId, cachedLink.MediaTitleId, cancellationToken);
            return Ok(MapCachedTitleDetails(cachedLink, providerMediaId, cachedLibraryState, isSyncHeld));
        }
        if (details is null)
        {
            return NotFound();
        }

        if (isSyncHeld)
        {
            details.AvailabilityLinks = [];
            details.AvailabilityRefreshSucceeded = false;
            details.StremioTarget = null;
            details.StremioTargets = [];
            details.AioStreamsIdentityConflict = false;
        }
        else
        {
            await _aioStreamsAnimeEnricher.EnrichAsync(details, cancellationToken);
        }
        var now = DateTimeOffset.UtcNow;
        details.ProviderId = provider.ProviderId;
        details.ProviderMediaId = providerMediaId;
        var titleId = await PersistTitleDetailsAsync(details, now, cancellationToken);
        if (titleId is null)
        {
            return Conflict(new { error = MediaProviderIdentitySafety.IdentityConflictReason });
        }

        var libraryState = await GetLibraryStateAsync(userId, titleId.Value, cancellationToken);
        var cachedSnapshot = isSyncHeld ? null : cachedLink?.AvailabilitySnapshot;
        var availabilityStatus = details.AvailabilityRefreshSucceeded
            ? "fresh"
            : cachedSnapshot is not null ? "stale" : "unavailable";
        var availabilityLastVerifiedAt = details.AvailabilityRefreshSucceeded
            ? now
            : isSyncHeld ? null : cachedLink?.AvailabilityLastVerifiedAt;
        if (!details.AvailabilityRefreshSucceeded && cachedSnapshot is not null
            && cachedLink?.ExternalId != providerMediaId)
        {
            details.AvailabilityLinks = MediaProviderAvailabilitySnapshotCodec.Deserialize(cachedSnapshot);
        }
        return Ok(MapTitleDetails(
            details,
            titleId.Value,
            libraryState,
            availabilityStatus,
            availabilityLastVerifiedAt));
    }

    private async Task<Guid?> PersistTitleDetailsAsync(
        MediaProviderTitleDetails details,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var options = (DbContextOptions<ApplicationDbContext>)_dbContext.GetService<IDbContextOptions>();
        for (var attempt = 0; ; attempt++)
        {
            await using var db = new ApplicationDbContext(options);
            try
            {
                if (details.ProviderId == MediaObservationSiteIdentifiers.Simkl)
                {
                    // Keep the identity lookup and cache write serialized with SIMKL link replacements.
                    return await MediaProviderSeasonMappingService.WithWriteAsync(db, () =>
                    {
                        db.ChangeTracker.Clear();
                        return PersistTitleDetailsCoreAsync(db, details, now, cancellationToken);
                    }, cancellationToken);
                }

                return await PersistTitleDetailsCoreAsync(db, details, now, cancellationToken);
            }
            catch (DbUpdateException exception) when (attempt < 2
                && MediaCatalogCanonicalizationService.IsIdentityRace(exception))
            {
                _logger.LogDebug(exception, "Retrying provider detail hydration after a catalog identity race, attempt {Attempt}.", attempt + 1);
            }
        }
    }

    private async Task<Guid?> PersistTitleDetailsCoreAsync(
        ApplicationDbContext db,
        MediaProviderTitleDetails details,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var resolution = await _catalogService.ResolveAsync(
            db,
            [new MediaCatalogCandidate(details, LinkSource: MediaMappingSources.Imported)],
            now,
            cancellationToken);
        var identity = MediaCatalogIdentity.Create(details.ProviderId, details.ProviderMediaId);
        if (!resolution.Links.TryGetValue(identity, out var providerLink))
        {
            return null;
        }
        var title = providerLink.MediaTitle!;
        if (details.AvailabilityRefreshSucceeded)
        {
            providerLink.AvailabilitySnapshot = MediaProviderAvailabilitySnapshotCodec.Serialize(details.AvailabilityLinks);
            providerLink.AvailabilityLastVerifiedAt = now;
        }
        if (details.EpisodeCatalog is { } episodeCatalog
            && !MediaProviderIdentitySafety.IsSyncHeld(details.ProviderId, details.ProviderMediaId))
        {
            await _mediaEpisodeIdentityService.CacheProviderEpisodeCatalogAsync(
                db,
                title.Id,
                providerLink.Provider,
                providerLink.ExternalId,
                episodeCatalog,
                details.SpecialEpisodeCatalog ?? [],
                details.EpisodeCount,
                cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return title.Id;
    }

    [HttpGet("providers/{providerId}/titles/{providerMediaId}/release")]
    public async Task<ActionResult<MediaReleaseMetadataDto>> GetReleaseMetadata(string providerId, string providerMediaId, CancellationToken cancellationToken)
    {
        if (!_mediaProviderRegistry.IsSupported(providerId))
        {
            return NotFound(new { error = $"Media provider '{providerId}' is not implemented" });
        }

        var userId = await GetCurrentUserIdAsync();
        var provider = _mediaProviderRegistry.GetRequired(providerId);
        var details = await provider.GetReleaseMetadataAsync(userId, providerMediaId, cancellationToken);
        return details is null ? NotFound() : Ok(MapReleaseMetadata(details));
    }

    [HttpPost("titles/{mediaTitleId:guid}/viewer/progress")]
    public async Task<ActionResult> UpdateProgress(Guid mediaTitleId, [FromBody] MediaProgressUpdateDto request, CancellationToken cancellationToken)
    {
        if (request.ProgressEpisodes is null && request.ProgressChapters is null && request.ProgressVolumes is null)
        {
            return BadRequest(new { error = "At least one progress field is required." });
        }

        var userId = await GetCurrentUserIdAsync();
        var entry = await LoadLibraryEntryAsync(mediaTitleId, userId, cancellationToken);
        if (entry is null)
        {
            return NotFound(new { error = "Media library entry not found." });
        }

        var connectedBindings = GetSyncableBindings(entry);
        ApplyLocalProgressUpdate(entry, request);
        if (connectedBindings.Count == 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _mediaLibraryEventHub.Publish(userId);
            return NoContent();
        }

        foreach (var binding in connectedBindings)
        {
            await _mediaProviderOperationProcessor.EnqueueProgressUpdateAsync(
                userId,
                binding,
                new MediaProgressUpdateRequest
                {
                    ProviderMediaId = binding.MediaProviderLink!.ExternalId,
                    ProgressEpisodes = request.ProgressEpisodes,
                    ProgressChapters = request.ProgressChapters,
                    ProgressVolumes = request.ProgressVolumes,
                    LastKnownRemoteUpdateAt = binding.LastRemoteUpdateAt
                },
                cancellationToken,
                deferSave: true);
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
        _mediaLibraryEventHub.Publish(userId);
        return Accepted();
    }

    [HttpPost("titles/{mediaTitleId:guid}/viewer/status")]
    public async Task<ActionResult> UpdateStatus(Guid mediaTitleId, [FromBody] MediaStatusUpdateDto request, CancellationToken cancellationToken)
    {
        var allowedStatuses = new HashSet<string>(StringComparer.Ordinal)
        {
            MediaLibraryStatuses.Current,
            MediaLibraryStatuses.Planned,
            MediaLibraryStatuses.Paused,
            MediaLibraryStatuses.Completed,
            MediaLibraryStatuses.Dropped,
            MediaLibraryStatuses.Repeating
        };

        if (!allowedStatuses.Contains(request.Status))
        {
            return BadRequest(new { error = "Unsupported media status." });
        }

        var userId = await GetCurrentUserIdAsync();
        var entry = await LoadLibraryEntryAsync(mediaTitleId, userId, cancellationToken);
        if (entry is null)
        {
            return NotFound(new { error = "Media library entry not found." });
        }

        var connectedBindings = GetSyncableBindings(entry);
        ApplyLocalStatusUpdate(entry, request);
        if (connectedBindings.Count == 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _mediaLibraryEventHub.Publish(userId);
            return NoContent();
        }

        foreach (var binding in connectedBindings)
        {
            await _mediaProviderOperationProcessor.EnqueueStatusUpdateAsync(
                userId,
                binding,
                new MediaStatusUpdateRequest
                {
                    ProviderMediaId = binding.MediaProviderLink!.ExternalId,
                    Status = request.Status,
                    LastKnownRemoteUpdateAt = binding.LastRemoteUpdateAt
                },
                cancellationToken,
                deferSave: true);
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
        _mediaLibraryEventHub.Publish(userId);
        return Accepted();
    }

    [HttpPost("titles/{mediaTitleId:guid}/viewer/score")]
    public async Task<ActionResult> UpdateScore(Guid mediaTitleId, [FromBody] MediaScoreUpdateDto request, CancellationToken cancellationToken)
    {
        if (request.Score is < 1m or > 100m)
        {
            return BadRequest(new { error = "Score must be null or between 1 and 100." });
        }

        var userId = await GetCurrentUserIdAsync();
        var entry = await LoadLibraryEntryAsync(mediaTitleId, userId, cancellationToken);
        if (entry is null)
        {
            return NotFound(new { error = "Media library entry not found." });
        }

        var connectedBindings = GetSyncableBindings(entry);
        ApplyLocalScoreUpdate(entry, request);
        if (connectedBindings.Count == 0)
        {
            await _dbContext.SaveChangesAsync(cancellationToken);
            _mediaLibraryEventHub.Publish(userId);
            return NoContent();
        }

        foreach (var binding in connectedBindings)
        {
            await _mediaProviderOperationProcessor.EnqueueScoreUpdateAsync(
                userId,
                binding,
                new MediaScoreUpdateRequest
                {
                    ProviderMediaId = binding.MediaProviderLink!.ExternalId,
                    Score = request.Score,
                    LastKnownRemoteUpdateAt = binding.LastRemoteUpdateAt
                },
                cancellationToken,
                deferSave: true);
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
        _mediaLibraryEventHub.Publish(userId);
        return Accepted();
    }

    private static List<MediaLibraryProviderBinding> GetSyncableBindings(MediaLibraryEntry entry) =>
        entry.ProviderBindings.Where(binding => binding.ConnectedServiceAccountId is not null
            && binding.MediaProviderLink is { } link
            && !MediaProviderIdentitySafety.IsSyncHeld(link.Provider, link.ExternalId)).ToList();

    private static void ApplyLocalProgressUpdate(MediaLibraryEntry entry, MediaProgressUpdateDto request)
    {
        var now = DateTimeOffset.UtcNow;
        entry.ProgressEpisodes = request.ProgressEpisodes ?? entry.ProgressEpisodes;
        entry.ProgressChapters = request.ProgressChapters ?? entry.ProgressChapters;
        entry.ProgressVolumes = request.ProgressVolumes ?? entry.ProgressVolumes;
        entry.LastLocalEditAt = now;
        entry.LastMutationSource = MediaMutationSources.UserProgressUpdate;
        entry.UpdatedAt = now;
    }

    private static void ApplyLocalStatusUpdate(MediaLibraryEntry entry, MediaStatusUpdateDto request)
    {
        var now = DateTimeOffset.UtcNow;
        entry.Status = request.Status;
        entry.LastLocalEditAt = now;
        entry.LastMutationSource = MediaMutationSources.UserStatusUpdate;
        entry.UpdatedAt = now;
    }

    private static void ApplyLocalScoreUpdate(MediaLibraryEntry entry, MediaScoreUpdateDto request)
    {
        var now = DateTimeOffset.UtcNow;
        entry.Score = request.Score;
        entry.LastLocalEditAt = now;
        entry.LastMutationSource = MediaMutationSources.UserScoreUpdate;
        entry.UpdatedAt = now;
    }

    private static MediaProviderSearchResultDto MapSearchResult(
        MediaProviderSearchResult result,
        IReadOnlyDictionary<string, MediaCatalogLibraryStateDto> libraryStates)
    {
        return new MediaProviderSearchResultDto
        {
            ProviderId = result.ProviderId,
            ProviderMediaId = result.ProviderMediaId,
            Title = result.Title,
            NativeTitle = result.NativeTitle,
            MediaKind = result.MediaKind,
            Synopsis = result.Synopsis,
            PosterUrl = result.PosterUrl,
            BackgroundUrl = result.BackgroundUrl,
            StartYear = result.StartYear,
            EpisodeCount = result.EpisodeCount,
            ChapterCount = result.ChapterCount,
            VolumeCount = result.VolumeCount,
            PrimaryProgressDimension = result.PrimaryProgressDimension,
            ReleaseStatusDimension = result.ReleaseStatusDimension,
            LibraryState = libraryStates.TryGetValue(result.ProviderMediaId, out var state)
                ? state
                : new MediaCatalogLibraryStateDto()
        };
    }

    private static MediaProviderTitleDetailsDto MapTitleDetails(
        MediaProviderTitleDetails details,
        Guid mediaTitleId,
        MediaCatalogLibraryStateDto? libraryState = null,
        string availabilityStatus = "fresh",
        DateTimeOffset? availabilityLastVerifiedAt = null)
    {
        var stremioTargets = GetStremioTargets(details);
        return new MediaProviderTitleDetailsDto
        {
            MediaTitleId = mediaTitleId,
            ProviderId = details.ProviderId,
            ProviderMediaId = details.ProviderMediaId,
            Title = details.Title,
            NativeTitle = details.NativeTitle,
            MediaKind = details.MediaKind,
            Synopsis = details.Synopsis,
            PosterUrl = details.PosterUrl,
            BackgroundUrl = details.BackgroundUrl,
            StartYear = details.StartYear,
            EpisodeCount = details.EpisodeCount,
            ChapterCount = details.ChapterCount,
            VolumeCount = details.VolumeCount,
            PrimaryProgressDimension = details.PrimaryProgressDimension,
            ReleaseStatusDimension = details.ReleaseStatusDimension,
            AvailabilityStatus = availabilityStatus,
            AvailabilityLastVerifiedAt = availabilityLastVerifiedAt,
            StremioTargets = stremioTargets.Select(MapStremioTarget).ToList(),
            StremioTarget = stremioTargets.FirstOrDefault() is { } stremioTarget
                ? MapStremioTarget(stremioTarget)
                : null,
            AioStreamsIdentityConflict = details.AioStreamsIdentityConflict,
            AvailabilityLinks = details.AvailabilityLinks.Select(link => new MediaProviderAvailabilityLinkDto
            {
                ServiceId = link.ServiceId,
                DisplayName = link.DisplayName,
                Url = link.Url,
                AvailabilityKind = link.AvailabilityKind,
                Notes = link.Notes,
                IconUrl = link.IconUrl
            }).ToList(),
            Characters = details.Characters.Select(character => new MediaProviderCharacterCreditDto
            {
                CharacterId = character.CharacterId,
                Name = character.Name,
                ImageUrl = character.ImageUrl,
                Role = character.Role,
                ProviderUrl = character.ProviderUrl,
                Order = character.Order
            }).ToList(),
            LibraryState = libraryState ?? new MediaCatalogLibraryStateDto()
        };
    }

    private static IReadOnlyList<MediaProviderStremioTarget> GetStremioTargets(MediaProviderTitleDetails details)
        => details.StremioTargets.Count > 0
            ? details.StremioTargets
            : details.StremioTarget is null ? [] : [details.StremioTarget];

    private static MediaProviderStremioTargetDto MapStremioTarget(MediaProviderStremioTarget target)
        => new()
        {
            Type = target.Type,
            Id = target.Id,
            EpisodeMapping = target.EpisodeMapping is null
                ? null
                : new MediaProviderStremioEpisodeMappingDto
                {
                    SeasonNumber = target.EpisodeMapping.SeasonNumber,
                    EpisodeOffset = target.EpisodeMapping.EpisodeOffset
                }
        };

    private static MediaProviderTitleDetailsDto MapCachedTitleDetails(
        MediaProviderLink link,
        string providerMediaId,
        MediaCatalogLibraryStateDto libraryState,
        bool isSyncHeld)
    {
        var title = link.MediaTitle
            ?? throw new InvalidOperationException("Cached provider link is missing its media title.");
        return new MediaProviderTitleDetailsDto
        {
            MediaTitleId = title.Id,
            ProviderId = link.Provider,
            ProviderMediaId = providerMediaId,
            Title = title.CanonicalTitle,
            NativeTitle = title.OriginalTitle,
            MediaKind = title.MediaKind,
            Synopsis = title.Synopsis,
            PosterUrl = title.PosterUrl,
            BackgroundUrl = title.BackgroundUrl,
            StartYear = title.StartYear,
            EpisodeCount = title.EpisodeCount,
            ChapterCount = title.ChapterCount,
            VolumeCount = title.VolumeCount,
            PrimaryProgressDimension = title.PrimaryProgressDimension,
            ReleaseStatusDimension = title.ReleaseStatusDimension,
            AvailabilityStatus = isSyncHeld ? "unavailable" : "stale",
            AvailabilityLastVerifiedAt = isSyncHeld ? null : link.AvailabilityLastVerifiedAt,
            AvailabilityLinks = isSyncHeld ? [] : MediaProviderAvailabilitySnapshotCodec.Deserialize(link.AvailabilitySnapshot)
                .Select(MapAvailabilityLink).ToList(),
            Characters = [],
            LibraryState = libraryState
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

    private static MediaReleaseMetadataDto MapReleaseMetadata(MediaReleaseMetadata metadata)
    {
        return new MediaReleaseMetadataDto
        {
            ProviderId = metadata.ProviderId,
            ProviderMediaId = metadata.ProviderMediaId,
            ReleaseStatusDimension = metadata.ReleaseStatusDimension,
            ReleasedCount = metadata.ReleasedCount,
            TotalKnownCount = metadata.TotalKnownCount,
            NextReleaseAt = metadata.NextReleaseAt,
            NextReleaseLabel = metadata.NextReleaseLabel
        };
    }

    private async Task<MediaLibraryEntry?> LoadLibraryEntryAsync(Guid mediaTitleId, int userId, CancellationToken cancellationToken)
    {
        return await _dbContext.MediaLibraryEntries
            .Include(entry => entry.MediaTitle)
            .Include(entry => entry.ProviderBindings)
                .ThenInclude(binding => binding.MediaProviderLink)
            .FirstOrDefaultAsync(entry => entry.MediaTitleId == mediaTitleId && entry.UserId == userId, cancellationToken);
    }

    private async Task<IReadOnlyDictionary<string, MediaCatalogLibraryStateDto>> GetLibraryStatesAsync(
        int userId,
        string providerId,
        IEnumerable<string> providerMediaIds,
        CancellationToken cancellationToken)
    {
        var requestedIds = providerMediaIds.Distinct(StringComparer.Ordinal).ToDictionary(
            id => id, id => MediaCatalogIdentity.Create(providerId, id), StringComparer.Ordinal);
        if (requestedIds.Count == 0)
        {
            return new Dictionary<string, MediaCatalogLibraryStateDto>(StringComparer.Ordinal);
        }

        var aliases = await MediaProviderIdentitySafety.FindSimklAliasIdsAsync(
            _dbContext, requestedIds.Values, cancellationToken);
        var linkIds = requestedIds.Values.Select(identity => identity.ProviderMediaId).Concat(aliases).Distinct().ToArray();
        var links = await _dbContext.MediaProviderLinks
            .AsNoTracking()
            .Where(link => link.Provider == providerId && linkIds.Contains(link.ExternalId))
            .Select(link => new { link.ExternalId, link.MediaTitleId })
            .ToListAsync(cancellationToken);

        var titlesByIdentity = links.GroupBy(link => MediaCatalogIdentity.Create(providerId, link.ExternalId))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().MediaTitleId);
        var titleIds = titlesByIdentity.Values.Distinct().ToList();
        if (titleIds.Count == 0)
        {
            return new Dictionary<string, MediaCatalogLibraryStateDto>(StringComparer.Ordinal);
        }

        var entriesByTitleId = await _dbContext.MediaLibraryEntries
            .AsNoTracking()
            .Where(entry => entry.UserId == userId && titleIds.Contains(entry.MediaTitleId))
            .ToListAsync(cancellationToken);

        var entries = entriesByTitleId.ToDictionary(entry => entry.MediaTitleId);
        var states = new Dictionary<string, MediaCatalogLibraryStateDto>(StringComparer.Ordinal);
        foreach (var (externalId, identity) in requestedIds)
        {
            if (titlesByIdentity.TryGetValue(identity, out var titleId) && entries.TryGetValue(titleId, out var entry))
            {
                states.Add(externalId, MapLibraryState(entry));
            }
        }
        return states;
    }

    private async Task<MediaCatalogLibraryStateDto> GetLibraryStateAsync(
        int userId,
        Guid mediaTitleId,
        CancellationToken cancellationToken)
    {
        var entry = await _dbContext.MediaLibraryEntries
            .AsNoTracking()
            .SingleOrDefaultAsync(item => item.UserId == userId && item.MediaTitleId == mediaTitleId, cancellationToken);

        return entry is null ? new MediaCatalogLibraryStateDto() : MapLibraryState(entry);
    }

    private static MediaCatalogLibraryStateDto MapLibraryState(MediaLibraryEntry entry)
    {
        return new MediaCatalogLibraryStateDto
        {
            IsInLibrary = true,
            ViewerStateId = entry.Id,
            MediaTitleId = entry.MediaTitleId,
            Status = entry.Status,
            Score = entry.Score,
            ProgressEpisodes = entry.ProgressEpisodes,
            ProgressChapters = entry.ProgressChapters,
            ProgressVolumes = entry.ProgressVolumes
        };
    }

    private async Task<int> GetCurrentUserIdAsync()
    {
        var user = await _userManager.GetUserAsync(User);
        if (user is null)
        {
            throw new UnauthorizedAccessException("User not authenticated");
        }

        return user.Id;
    }

    private static string SanitizeReturnUrl(string? route, string defaultPath)
    {
        if (string.IsNullOrWhiteSpace(route))
        {
            return defaultPath;
        }

        if (!route.StartsWith('/') || route.StartsWith("//") || route.Contains("://") || route.Contains('\\'))
        {
            return defaultPath;
        }

        return route;
    }
}
