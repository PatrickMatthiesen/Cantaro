using System.Text.Json;
using Cantaro.Api.Models;
using Cantaro.Api.Services;
using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Cantaro.Api.Controllers;

internal sealed class PlatformOAuthState
{
    public required int UserId { get; set; }
    public required string PlatformId { get; set; }
    public required string ReturnUrl { get; set; }
    public string? FrontendOrigin { get; set; }
    public string? RedirectUri { get; set; }
    public required string Trigger { get; set; }
    public required long CreatedAtTicksUtc { get; set; }
}

public sealed record DisconnectPlatformRequest(IReadOnlyList<PlaylistDisconnectChoice> Links);

[ApiController]
[Route("api/platforms/{platformId}")]
[Authorize]
public class PlatformsController : ControllerBase
{
    private readonly IPlatformRegistry _platformRegistry;
    private readonly UserManager<User> _userManager;
    private readonly ILogger<PlatformsController> _logger;
    private readonly IDataProtector _stateProtector;
    private readonly IFrontendUrlResolver _urlResolver;
    private readonly PlaylistLinkLifecycleService _playlistLifecycle;

    public PlatformsController(
        IPlatformRegistry platformRegistry,
        UserManager<User> userManager,
        ILogger<PlatformsController> logger,
        IDataProtectionProvider dataProtectionProvider,
        IFrontendUrlResolver urlResolver,
        PlaylistLinkLifecycleService playlistLifecycle)
    {
        _platformRegistry = platformRegistry;
        _userManager = userManager;
        _logger = logger;
        _stateProtector = dataProtectionProvider.CreateProtector("Platform.OAuth.State");
        _urlResolver = urlResolver;
        _playlistLifecycle = playlistLifecycle;
    }

    [HttpGet("status")]
    public async Task<ActionResult<ConnectedAccountDto>> GetStatus(string platformId, CancellationToken cancellationToken)
    {
        if (!_platformRegistry.IsSupported(platformId))
        {
            return NotFound(new { error = $"Platform '{platformId}' is not implemented" });
        }

        var platform = _platformRegistry.GetRequired(platformId);
        var userId = GetCurrentUserId();
        var account = await platform.GetConnectedAccountAsync(userId, cancellationToken);
        var needsReconnect = string.Equals(account?.ConnectionState, "reconnect_required", StringComparison.Ordinal);
        var isConnected = account is not null && account.ConnectionState != "disconnected";

        return Ok(new ConnectedAccountDto
        {
            IsConnected = isConnected,
            DisplayName = account?.DisplayName,
            ExternalAccountId = account?.ExternalAccountId,
            ConnectedAt = account?.CreatedAt,
            PlatformId = platform.PlatformId,
            ConnectionState = account?.ConnectionState ?? "disconnected",
            NeedsReconnect = needsReconnect
        });
    }

    [HttpGet("connect")]
    public async Task<ActionResult> Connect(string platformId, [FromQuery] string? route = null, [FromQuery] string? trigger = null)
    {
        if (!_platformRegistry.IsSupported(platformId))
        {
            return NotFound(new { error = $"Platform '{platformId}' is not implemented" });
        }

        var normalizedPlatformId = platformId.ToLowerInvariant();
        var platform = _platformRegistry.GetRequired(normalizedPlatformId);
        var userId = GetCurrentUserId();
        var safeReturnRoute = SanitizeReturnUrl(route, defaultPath: $"/music/platforms/{normalizedPlatformId}");

        var statePayload = new PlatformOAuthState
        {
            UserId = userId,
            PlatformId = normalizedPlatformId,
            ReturnUrl = safeReturnRoute,
            FrontendOrigin = _urlResolver.GetFrontendUrl(),
            Trigger = string.IsNullOrWhiteSpace(trigger) ? "platform-manager" : trigger,
            CreatedAtTicksUtc = DateTime.UtcNow.Ticks
        };

        try
        {
            var redirectUri = platform.ResolveRedirectUri(
                _urlResolver.GetCallbackUrls($"api/platforms/{normalizedPlatformId}/callback"));
            statePayload.RedirectUri = redirectUri;
            var state = _stateProtector.Protect(JsonSerializer.Serialize(statePayload));
            var authUrl = platform.GetAuthorizationUrl(redirectUri, state);
            return Redirect(authUrl);
        }
        catch (PlatformApiException ex)
        {
            return PlatformError(ex);
        }
    }

    [HttpGet("callback")]
    [AllowAnonymous]
    public async Task<ActionResult> Callback(
        string platformId,
        [FromQuery] string? code,
        [FromQuery] string? state,
        [FromQuery] string? error,
        CancellationToken cancellationToken)
    {
        var normalizedPlatformId = platformId.ToLowerInvariant();
        var frontendUrl = _urlResolver.GetFrontendUrl();
        var defaultPlatformPath = $"/music/platforms/{normalizedPlatformId}";

        if (!_platformRegistry.IsSupported(normalizedPlatformId))
        {
            return Redirect($"{frontendUrl}/?error=platform_not_supported");
        }

        var platform = _platformRegistry.GetRequired(normalizedPlatformId);

        if (string.IsNullOrWhiteSpace(state))
        {
            return Redirect($"{frontendUrl}{defaultPlatformPath}?error=invalid_callback");
        }

        try
        {
            var stateData = _stateProtector.Unprotect(state);
            var payload = JsonSerializer.Deserialize<PlatformOAuthState>(stateData);

            if (payload is null || payload.UserId <= 0 || !string.Equals(payload.PlatformId, normalizedPlatformId, StringComparison.OrdinalIgnoreCase))
            {
                return Redirect($"{frontendUrl}{defaultPlatformPath}?error=invalid_state");
            }

            var createdAt = new DateTime(payload.CreatedAtTicksUtc, DateTimeKind.Utc);
            if (DateTime.UtcNow - createdAt > TimeSpan.FromMinutes(10))
            {
                _logger.LogWarning("{Platform} OAuth state expired for user {UserId}", normalizedPlatformId, payload.UserId);
                return Redirect($"{frontendUrl}{defaultPlatformPath}?error=state_expired");
            }

            frontendUrl = GetSafeStateOrigin(payload.FrontendOrigin) ?? frontendUrl;
            if (!string.IsNullOrWhiteSpace(error))
            {
                _logger.LogWarning("{Platform} OAuth error: {Error}", normalizedPlatformId, error);
                return Redirect($"{frontendUrl}{defaultPlatformPath}?error=oauth_denied");
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                return Redirect($"{frontendUrl}{defaultPlatformPath}?error=invalid_callback");
            }

            if (int.TryParse(_userManager.GetUserId(User), out var currentUserId) && currentUserId != payload.UserId)
            {
                _logger.LogWarning("State userId {StateUserId} doesn't match authenticated user {ActualUserId}", payload.UserId, currentUserId);
                return Redirect($"{frontendUrl}{defaultPlatformPath}?error=user_mismatch");
            }

            var returnUrl = SanitizeReturnUrl(payload.ReturnUrl, defaultPath: defaultPlatformPath);
            var redirectUri = payload.RedirectUri ?? platform.ResolveRedirectUri(
                _urlResolver.GetCallbackUrls($"api/platforms/{normalizedPlatformId}/callback"));

            await platform.ExchangeCodeAndSaveAsync(payload.UserId, code, redirectUri, cancellationToken);

            _logger.LogInformation("Successfully connected {Platform} account for user {UserId}", normalizedPlatformId, payload.UserId);

            var separator = returnUrl.Contains('?') ? '&' : '?';
            return Redirect($"{frontendUrl}{returnUrl}{separator}connected=true&platform={normalizedPlatformId}&trigger={Uri.EscapeDataString(payload.Trigger)}");
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            _logger.LogWarning(ex, "Invalid or tampered platform OAuth state");
            return Redirect($"{frontendUrl}{defaultPlatformPath}?error=invalid_state");
        }
        catch (PlatformApiException ex)
        {
            _logger.LogWarning(ex, "{Platform} authorization failed with {Code}", normalizedPlatformId, ex.Code);
            return Redirect($"{frontendUrl}{defaultPlatformPath}?error={Uri.EscapeDataString(ex.Code)}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to exchange {Platform} authorization code", normalizedPlatformId);
            return Redirect($"{frontendUrl}{defaultPlatformPath}?error=exchange_failed");
        }
    }

    internal static string? GetSafeStateOrigin(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || uri.UserInfo.Length != 0
            || uri.AbsolutePath != "/"
            || uri.Query.Length != 0
            || uri.Fragment.Length != 0)
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }

    [HttpGet("disconnect/preview")]
    public async Task<ActionResult<PlaylistDisconnectPreview>> DisconnectPreview(
        string platformId, CancellationToken cancellationToken)
    {
        if (!_platformRegistry.IsSupported(platformId))
            return NotFound(new { error = $"Platform '{platformId}' is not implemented" });
        try
        {
            return Ok(await _playlistLifecycle.PreviewDisconnectAsync(
                GetCurrentUserId(), platformId.ToLowerInvariant(), cancellationToken));
        }
        catch (PlatformApiException ex) { return PlatformError(ex); }
    }

    [HttpPost("disconnect")]
    public async Task<ActionResult> Disconnect(
        string platformId, [FromBody] DisconnectPlatformRequest request, CancellationToken cancellationToken)
    {
        if (!_platformRegistry.IsSupported(platformId))
            return NotFound(new { error = $"Platform '{platformId}' is not implemented" });
        var userId = GetCurrentUserId();
        try
        {
            await _playlistLifecycle.DisconnectAsync(userId, platformId.ToLowerInvariant(),
                request.Links, cancellationToken);
        }
        catch (PlatformApiException ex) { return PlatformError(ex); }
        _logger.LogInformation("Disconnected {Platform} account for user {UserId}", platformId, userId);

        return Ok(new { disconnected = true });
    }

    [HttpGet("playlists")]
    public async Task<ActionResult<List<PlatformPlaylistDto>>> GetPlaylists(
        string platformId,
        CancellationToken cancellationToken)
    {
        if (!_platformRegistry.IsSupported(platformId))
        {
            return NotFound(new { error = $"Platform '{platformId}' is not implemented" });
        }

        try
        {
            var platform = _platformRegistry.GetRequired(platformId);
            var userId = GetCurrentUserId();
            var account = await platform.GetConnectedAccountAsync(userId, cancellationToken);
            if (account is null || account.ConnectionState != "connected")
            {
                return BadRequest(new { error = $"Connect {platformId} before loading playlists." });
            }

            var context = new PlatformAccountContext(userId, account.Id, account.ExternalAccountId);
            var playlists = await platform.GetPlaylistsAsync(context, cancellationToken);
            // A reconnect can replace the provider identity in the same row during the read.
            var current = await platform.GetConnectedAccountAsync(userId, cancellationToken);
            if (current?.ConnectionState != "connected" || current.Id != context.ConnectedServiceAccountId
                || current.ExternalAccountId != context.ExpectedExternalAccountId)
            {
                return Conflict(new { error = "The connected account changed. Reload the playlists." });
            }

            var key = PlatformPlaylistDto.AccountKey(account.Id, account.ExternalAccountId);
            foreach (var playlist in playlists) playlist.ArtworkAccountKey = key;
            return Ok(playlists);
        }
        catch (PlatformApiException ex)
        {
            return PlatformError(ex);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (TokenResponseException ex) when (IsInvalidGrant(ex))
        {
            _logger.LogWarning(ex, "{Platform} token is expired or revoked for playlist fetch", platformId);
            return Conflict(new
            {
                code = "platform_reconnect_required",
                error = "Your YouTube connection expired. Reconnect YouTube to continue browsing playlists."
            });
        }
    }

    [HttpGet("playlists/{playlistId}/songs")]
    public async Task<ActionResult<List<PlatformSongDto>>> GetPlaylistSongs(
        string platformId,
        string playlistId,
        CancellationToken cancellationToken)
    {
        if (!_platformRegistry.IsSupported(platformId))
        {
            return NotFound(new { error = $"Platform '{platformId}' is not implemented" });
        }

        var platform = _platformRegistry.GetRequired(platformId);
        if (!platform.TryValidatePlaylistId(playlistId, out var validationError))
        {
            return BadRequest(new { error = validationError });
        }

        try
        {
            var userId = GetCurrentUserId();
            var account = await platform.GetConnectedAccountAsync(userId, cancellationToken);
            if (account is null || account.ConnectionState != "connected")
                return BadRequest(new { error = $"Connect {platformId} before loading playlist songs." });
            var items = await platform.GetPlaylistSongsAsync(userId, playlistId, cancellationToken);
            return Ok(items);
        }
        catch (PlatformApiException ex)
        {
            return PlatformError(ex);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (TokenResponseException ex) when (IsInvalidGrant(ex))
        {
            _logger.LogWarning(ex, "{Platform} token is expired or revoked for playlist item fetch", platformId);
            return Conflict(new
            {
                code = "platform_reconnect_required",
                error = "Your YouTube connection expired. Reconnect YouTube to continue browsing playlists."
            });
        }
    }

    private int GetCurrentUserId()
    {
        var value = _userManager.GetUserId(User);
        if (!int.TryParse(value, out var userId))
        {
            throw new UnauthorizedAccessException("User not authenticated");
        }

        return userId;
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

    private static bool IsInvalidGrant(TokenResponseException exception)
    {
        return string.Equals(exception.Error?.Error, "invalid_grant", StringComparison.OrdinalIgnoreCase);
    }

    private ObjectResult PlatformError(PlatformApiException exception)
    {
        _logger.LogWarning(
            exception,
            "Platform request failed with {Code} and HTTP {StatusCode}",
            exception.Code,
            exception.StatusCode);

        if (exception.RetryAfter is { } retryAfter)
        {
            Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
        }

        return StatusCode(exception.StatusCode, new
        {
            code = exception.Code,
            error = exception.Message,
            retryAfterSeconds = exception.RetryAfter is null
                ? (int?)null
                : Math.Max(1, (int)Math.Ceiling(exception.RetryAfter.Value.TotalSeconds))
        });
    }
}
