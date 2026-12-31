using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cantaro.Api.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cantaro.Api.Services.Spotify;

public interface ISpotifyRetryDelay
{
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}

public sealed class SpotifyRetryDelay : ISpotifyRetryDelay
{
    public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        => Task.Delay(delay, cancellationToken);
}

public sealed class SpotifyApiClient
{
    private const int PageSize = 50;
    private const int MaxRateLimitRetries = 3;
    private const int MaxArtistMetadataRequests = 50;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly SpotifyOptions _options;
    private readonly ISpotifyRetryDelay _retryDelay;
    private readonly SpotifyCooldown _cooldown;
    private readonly ILogger<SpotifyApiClient> _logger;

    internal SpotifyApiClient(
        HttpClient httpClient,
        IOptions<SpotifyOptions> options,
        ISpotifyRetryDelay retryDelay)
        : this(httpClient, options, retryDelay, new SpotifyCooldown(TimeProvider.System))
    {
    }

    public SpotifyApiClient(
        HttpClient httpClient,
        IOptions<SpotifyOptions> options,
        ISpotifyRetryDelay retryDelay,
        SpotifyCooldown cooldown,
        ILogger<SpotifyApiClient>? logger = null)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _retryDelay = retryDelay;
        _cooldown = cooldown;
        _logger = logger ?? NullLogger<SpotifyApiClient>.Instance;
    }

    public Task<SpotifyTokenResponse> ExchangeCodeAsync(
        string code,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        return SendTokenRequestAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri
            },
            cancellationToken);
    }

    public Task<SpotifyTokenResponse> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken)
    {
        return SendTokenRequestAsync(
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            },
            cancellationToken);
    }

    public Task<SpotifyTokenResponse> GetClientCredentialsTokenAsync(CancellationToken cancellationToken)
        => GetClientCredentialsTokenAsync(cancellationToken, retryRateLimit: true);

    internal Task<SpotifyTokenResponse> GetClientCredentialsTokenAsync(CancellationToken cancellationToken,
        bool retryRateLimit)
    {
        return SendTokenRequestAsync(
            new Dictionary<string, string> { ["grant_type"] = "client_credentials" },
            cancellationToken, retryRateLimit);
    }

    public Task<SpotifyProfileResponse> GetProfileAsync(string accessToken, CancellationToken cancellationToken)
        => GetAsync<SpotifyProfileResponse>("/v1/me", accessToken, cancellationToken);

    public async Task<SpotifyTrackSnapshot?> GetTrackAsync(string accessToken, string trackId, CancellationToken cancellationToken)
    {
        var item = await GetAsync<SpotifyItemResponse>(
            $"/v1/tracks/{Uri.EscapeDataString(trackId)}", accessToken, cancellationToken);
        return item.Type == "track" && item.Id == trackId && !string.IsNullOrWhiteSpace(item.Name)
            ? ToTrackSnapshot(item, addedAt: null, position: 0)
            : null;
    }

    internal async Task<SpotifyCreatedPlaylist> CreateUnlistedPlaylistAsync(
        string accessToken, string name, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/me/playlists");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(
            JsonSerializer.Serialize(new { name, @public = false }),
            Encoding.UTF8,
            "application/json");

        // The server may create the playlist before a response is lost. Do not retry
        // this POST; the caller reports an unknown outcome instead.
        var recordSuccess = await _cooldown.AcquireAsync(cancellationToken);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await CreateApiExceptionAsync(response, cancellationToken);

        if (recordSuccess) await _cooldown.RecordSuccessAsync(cancellationToken);
        var created = await DeserializeAsync<SpotifyPlaylistResponse>(response, cancellationToken);
        return created is null
            ? throw new PlatformApiException("spotify_playlist_creation_unknown",
                "Spotify may have created the playlist, but Cantaro did not receive its details. Check Spotify before trying again.",
                StatusCodes.Status409Conflict)
            : new SpotifyCreatedPlaylist(created.Id, created.Owner?.Id, created.IsPublic);
    }

    public async Task<IReadOnlyList<SpotifyTrackSnapshot>> SearchTracksAsync(
        string accessToken,
        string query,
        int limit,
        CancellationToken cancellationToken)
        => await EnrichArtistMetadataAsync(accessToken,
            await SearchTrackCreditsAsync(accessToken, query, limit, cancellationToken), cancellationToken);

    // Matching can issue several queries. Finish those required reads before any
    // optional artist lookup can establish a shared Spotify cooldown.
    internal async Task<IReadOnlyList<SpotifyTrackSnapshot>> SearchTrackCreditsAsync(
        string accessToken, string query, int limit, CancellationToken cancellationToken)
    {
        var boundedLimit = Math.Clamp(limit, 1, 50);
        var response = await GetAsync<SpotifySearchResponse>(
            $"/v1/search?type=track&limit={boundedLimit}&q={Uri.EscapeDataString(query)}",
            accessToken,
            cancellationToken);

        return response.Tracks?.Items
            .Select((item, index) => ToTrackSnapshot(item, addedAt: null, index))
            .Where(item => item != null)
            .Select(item => item!)
            .ToArray() ?? [];
    }

    public async Task<IReadOnlyList<SpotifyPlaylistSnapshot>> GetPlaylistsAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        var playlists = new List<SpotifyPlaylistSnapshot>();
        var offset = 0;

        while (true)
        {
            var page = await GetAsync<SpotifyPage<SpotifyPlaylistResponse>>(
                $"/v1/me/playlists?limit={PageSize}&offset={offset}",
                accessToken,
                cancellationToken);

            foreach (var item in page.Items)
            {
                if (item?.Id is not { Length: > 0 } id || item.Name is not { Length: > 0 } name)
                {
                    continue;
                }

                playlists.Add(new SpotifyPlaylistSnapshot(
                    id,
                    name,
                    item.Description,
                    item.Owner?.DisplayName,
                    item.Images?.FirstOrDefault()?.Url,
                    item.ExternalUrls?.Spotify ?? $"https://open.spotify.com/playlist/{id}",
                    item.SnapshotId,
                    item.ItemsReference?.Total ?? 0));
            }

            if (string.IsNullOrWhiteSpace(page.Next))
            {
                return playlists;
            }

            offset += PageSize;
        }
    }

    public async Task<IReadOnlyList<SpotifyTrackSnapshot>> GetPlaylistItemsAsync(
        string accessToken,
        string playlistId,
        CancellationToken cancellationToken)
    {
        var tracks = new List<SpotifyTrackSnapshot>();
        var offset = 0;

        while (true)
        {
            var page = await GetAsync<SpotifyPage<SpotifyPlaylistItemResponse>>(
                $"/v1/playlists/{Uri.EscapeDataString(playlistId)}/items?limit={PageSize}&offset={offset}",
                accessToken,
                cancellationToken);

            foreach (var envelope in page.Items)
            {
                var item = envelope?.Item;
                if (envelope is null
                    || envelope.IsLocal
                    || item?.Type is not "track"
                    || item.Id is not { Length: > 0 } id
                    || item.Name is not { Length: > 0 } name)
                {
                    continue;
                }

                tracks.Add(ToTrackSnapshot(item, envelope.AddedAt, tracks.Count)!);
            }

            if (string.IsNullOrWhiteSpace(page.Next))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return tracks;
            }

            offset += PageSize;
        }
    }

    internal async Task<SpotifyPlaylistResponse> GetPlaylistWriteMetadataAsync(
        string accessToken, string playlistId, CancellationToken cancellationToken)
    {
        var playlist = await GetAsync<SpotifyPlaylistResponse>(
            $"/v1/playlists/{Uri.EscapeDataString(playlistId)}?fields=id,name,snapshot_id,owner(id),public,collaborative",
            accessToken,
            cancellationToken);
        if (!string.Equals(playlist.Id, playlistId, StringComparison.Ordinal))
        {
            throw new PlatformApiException(
                "spotify_playlist_invalid_response",
                "Spotify returned the wrong playlist.",
                StatusCodes.Status502BadGateway);
        }

        return playlist;
    }

    internal async Task<SpotifySyncReadSnapshot> GetPlaylistSyncReadSnapshotAsync(
        string accessToken, string playlistId, CancellationToken cancellationToken)
    {
        var playlist = await GetAsync<SpotifyPlaylistResponse>(
            $"/v1/playlists/{Uri.EscapeDataString(playlistId)}", accessToken, cancellationToken);
        if (playlist.Id != playlistId || string.IsNullOrWhiteSpace(playlist.Name))
            throw new PlatformApiException("spotify_playlist_invalid_response",
                "Spotify returned incomplete playlist details.", StatusCodes.Status502BadGateway);

        var items = new List<SpotifySyncReadItem>();
        var incomplete = false;
        int? total = null;
        var offset = 0;
        var pageCount = 0;
        while (true)
        {
            if (++pageCount > 120)
                throw new PlatformApiException("spotify_playlist_incomplete_response",
                    "Spotify playlist has too many pages to read completely.", StatusCodes.Status502BadGateway);
            var page = await GetAsync<SpotifyPlaylistWritePage>(
                $"/v1/playlists/{Uri.EscapeDataString(playlistId)}/items?limit={PageSize}&offset={offset}&additional_types=episode",
                accessToken, cancellationToken);
            if (page.Items is null || page.Total is null || page.Total < 0
                || total is not null && page.Total != total || page.Offset is not null && page.Offset != offset
                || items.Count + page.Items.Count > page.Total
                || (page.Items.Count == 0 && !string.IsNullOrWhiteSpace(page.Next)))
                throw new PlatformApiException("spotify_playlist_incomplete_response",
                    "Spotify returned an incomplete playlist page.", StatusCodes.Status502BadGateway);
            total = page.Total;

            foreach (var envelope in page.Items)
            {
                var position = items.Count;
                var track = envelope is { IsLocal: false, Item: { Type: "track", Id: { Length: > 0 }, Name: { Length: > 0 } } item }
                    ? ToTrackSnapshot(item, envelope.AddedAt, position)
                    : null;
                if (track is null) incomplete = true;
                items.Add(new SpotifySyncReadItem(position, track));
            }

            if (string.IsNullOrWhiteSpace(page.Next))
            {
                if (items.Count != page.Total)
                    throw new PlatformApiException("spotify_playlist_incomplete_response",
                        "Spotify returned fewer playlist items than reported.", StatusCodes.Status502BadGateway);
                var after = await GetAsync<SpotifyPlaylistResponse>(
                    $"/v1/playlists/{Uri.EscapeDataString(playlistId)}", accessToken, cancellationToken);
                var stable = after.Id == playlist.Id && after.Name == playlist.Name
                    && !string.IsNullOrWhiteSpace(playlist.SnapshotId)
                    && after.SnapshotId == playlist.SnapshotId;
                cancellationToken.ThrowIfCancellationRequested();
                return new SpotifySyncReadSnapshot(playlistId, playlist.Name, playlist.SnapshotId,
                    playlist.Owner?.Id, playlist.IsPublic, playlist.IsCollaborative, items, !incomplete && stable, stable,
                    after.Images?.FirstOrDefault()?.Url);
            }
            offset += PageSize;
        }
    }

    internal Task<string> ReplacePlaylistItemsAsync(
        string accessToken,
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSend = null,
        Func<Task>? onRejected = null)
        => SendPlaylistUrisAsync(HttpMethod.Put, accessToken, playlistId, trackIds, cancellationToken, beforeSend,
            onRejected: onRejected);

    internal Task<string> AddPlaylistItemsAsync(
        string accessToken,
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSend = null,
        int? position = null,
        Func<Task>? onRejected = null)
        => SendPlaylistUrisAsync(HttpMethod.Post, accessToken, playlistId, trackIds, cancellationToken, beforeSend,
            position, onRejected);

    internal Task<string> MovePlaylistRangeAsync(
        string accessToken, string playlistId, int position, int rangeLength, int insertBefore, string snapshotId,
        Func<CancellationToken, Task> beforeSend, CancellationToken cancellationToken)
        => SendPlaylistMutationAsync(HttpMethod.Put, accessToken, playlistId,
            new { range_start = position, range_length = rangeLength, insert_before = insertBefore, snapshot_id = snapshotId },
            cancellationToken, beforeSend);

    internal Task<string> RemovePlaylistItemsAsync(
        string accessToken, string playlistId, IReadOnlyList<string> trackIds, string snapshotId,
        Func<CancellationToken, Task> beforeSend, CancellationToken cancellationToken)
    {
        if (trackIds.Count is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(trackIds), "Spotify removals require 1 to 100 items.");

        return SendPlaylistMutationAsync(HttpMethod.Delete, accessToken, playlistId,
            new { items = trackIds.Select(id => new { uri = $"spotify:track:{id}" }).ToArray(), snapshot_id = snapshotId },
            cancellationToken, beforeSend);
    }

    internal async Task RenamePlaylistAsync(
        string accessToken, string playlistId, string name, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put,
            $"/v1/playlists/{Uri.EscapeDataString(playlistId)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(JsonSerializer.Serialize(new { name }), Encoding.UTF8, "application/json");
        var recordSuccess = await _cooldown.AcquireAsync(cancellationToken);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw await CreateApiExceptionAsync(response, cancellationToken);
        if (recordSuccess) await _cooldown.RecordSuccessAsync(cancellationToken);
    }

    private Task<string> SendPlaylistUrisAsync(
        HttpMethod method,
        string accessToken,
        string playlistId,
        IReadOnlyList<string> trackIds,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSend = null,
        int? position = null,
        Func<Task>? onRejected = null)
    {
        if (trackIds.Count > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(trackIds), "Spotify accepts at most 100 items per write.");
        }

        var uris = trackIds.Select(id => $"spotify:track:{id}").ToArray();
        object body = position is { } index ? new { uris, position = index } : new { uris };
        return SendPlaylistMutationAsync(method, accessToken, playlistId, body, cancellationToken, beforeSend, onRejected);
    }

    private async Task<string> SendPlaylistMutationAsync<TBody>(
        HttpMethod method, string accessToken, string playlistId, TBody body,
        CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSend, Func<Task>? onRejected = null)
    {
        using var request = new HttpRequestMessage(
            method,
            $"/v1/playlists/{Uri.EscapeDataString(playlistId)}/items");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = new StringContent(
            JsonSerializer.Serialize(body),
            Encoding.UTF8,
            "application/json");
        // Mutations are not retried here. A job retry starts with a fresh playlist read.
        var recordSuccess = await _cooldown.AcquireAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (beforeSend is not null) await beforeSend(cancellationToken);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            try
            {
                throw await CreateApiExceptionAsync(response, cancellationToken);
            }
            finally
            {
                // Only an explicit rejection from the mutation response can release
                // the send marker. The error body may be missing or unreadable.
                if (onRejected is not null && response.StatusCode is HttpStatusCode.BadRequest
                    or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
                    or HttpStatusCode.TooManyRequests)
                    await onRejected();
            }
        }
        if (recordSuccess) await _cooldown.RecordSuccessAsync(cancellationToken);
        var mutation = await DeserializeAsync<SpotifyPlaylistResponse>(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(mutation?.SnapshotId))
            throw new PlatformApiException("spotify_playlist_write_unknown",
                "Spotify returned no snapshot for the playlist write. Cantaro could not verify the outcome.", 409);
        return mutation.SnapshotId;
    }

    private static SpotifyTrackSnapshot? ToTrackSnapshot(SpotifyItemResponse? item, DateTimeOffset? addedAt, int position)
    {
        if (item?.Type is not "track"
            || item.Id is not { Length: > 0 } id
            || item.Name is not { Length: > 0 } name)
        {
            return null;
        }

        var artistNames = item.Artists
            .Select(candidate => candidate.Name?.Trim())
            .Where(candidate => !string.IsNullOrWhiteSpace(candidate))
            .Select(candidate => candidate!)
            .ToArray();
        var artist = string.Join(", ", artistNames);
        return new SpotifyTrackSnapshot(
            id, name, string.IsNullOrWhiteSpace(artist) ? "Unknown artist" : artist, artistNames,
            item.Album?.Name, item.Album?.Images.FirstOrDefault()?.Url,
            item.ExternalUrls?.Spotify ?? $"https://open.spotify.com/track/{id}",
            item.Album?.ExternalUrls?.Spotify, item.ExternalIds?.Isrc,
            Math.Max(0, item.DurationMs / 1000), addedAt, position)
        {
            AlbumReleaseDate = item.Album is { ReleaseDatePrecision: "day" or null } album
                ? ProviderCatalogFreshness.ParseReleaseDate(album.ReleaseDate) : null,
            ArtistIdentities = item.Artists.Where(a => !string.IsNullOrWhiteSpace(a.Name))
                .Select(a => new ArtistCreditMetadata
                {
                    Name = a.Name!, Provider = SpotifyService.ServiceName, ExternalId = a.Id,
                    ProfileUrl = a.ExternalUrls?.Spotify,
                    ArtworkUrl = a.Images?.FirstOrDefault(image => !string.IsNullOrWhiteSpace(image?.Url))?.Url,
                    RawMetadata = JsonSerializer.Serialize(a, JsonOptions)
                }).ToArray()
        };
    }

    internal async Task<IReadOnlyList<SpotifyTrackSnapshot>> EnrichArtistMetadataAsync(
        string accessToken, IReadOnlyList<SpotifyTrackSnapshot> tracks, CancellationToken cancellationToken)
    {
        // Operation-local successes and misses must not carry an account's
        // authorization failures into another user's search.
        var artists = new Dictionary<string, SpotifyArtistResponse?>(StringComparer.Ordinal);
        var stopLookups = false;
        var enriched = new List<SpotifyTrackSnapshot>(tracks.Count);
        foreach (var track in tracks)
        {
            var credits = new List<ArtistCreditMetadata>(track.ArtistIdentities.Count);
            foreach (var credit in track.ArtistIdentities)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = credit.ExternalId;
                SpotifyArtistResponse? artist = null;
                if (!string.IsNullOrWhiteSpace(id) && credit.Provider == SpotifyService.ServiceName)
                {
                    if (!artists.TryGetValue(id, out artist) && !stopLookups
                        && artists.Count < MaxArtistMetadataRequests)
                    {
                        artists[id] = null;
                        try
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                            timeout.CancelAfter(TimeSpan.FromSeconds(5));
                            var response = await GetAsync<SpotifyArtistResponse>(
                                $"/v1/artists/{Uri.EscapeDataString(id)}", accessToken, timeout.Token);
                            if (response.Id == id)
                                artists[id] = artist = response;
                        }
                        catch (Exception ex) when (IsOptionalArtistFailure(ex, cancellationToken))
                        {
                            // Keep a missing artist local to its ID. Access errors,
                            // cooldowns and outages stop all optional work in this operation.
                            stopLookups = ex is not PlatformApiException { StatusCode: StatusCodes.Status404NotFound };
                        }
                    }
                }

                credits.Add(artist is null ? credit : credit with
                {
                    ProfileUrl = string.IsNullOrWhiteSpace(artist.ExternalUrls?.Spotify)
                        ? credit.ProfileUrl : artist.ExternalUrls.Spotify,
                    ArtworkUrl = artist.Images?.FirstOrDefault(image => !string.IsNullOrWhiteSpace(image?.Url))?.Url
                        ?? credit.ArtworkUrl,
                    RawMetadata = JsonSerializer.Serialize(new
                    {
                        credit = credit.RawMetadata,
                        artist
                    }, JsonOptions)
                });
            }
            enriched.Add(track with { ArtistIdentities = credits });
        }
        cancellationToken.ThrowIfCancellationRequested();
        return enriched;
    }

    internal async Task<bool> IsCoolingDownAsync(CancellationToken cancellationToken)
        => await _cooldown.GetNotBeforeAsync(cancellationToken) is not null;

    internal static bool IsOptionalArtistFailure(Exception exception, CancellationToken cancellationToken)
        => !cancellationToken.IsCancellationRequested
            && exception is PlatformApiException or HttpRequestException or IOException or JsonException or OperationCanceledException;

    private async Task<T> GetAsync<T>(string requestUri, string accessToken, CancellationToken cancellationToken)
    {
        var recordSuccess = await _cooldown.AcquireAsync(cancellationToken);
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw await CreateApiExceptionAsync(response, cancellationToken);
        }

        if (recordSuccess) await _cooldown.RecordSuccessAsync(cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            ?? throw new PlatformApiException(
                "spotify_invalid_response",
                "Spotify returned an empty or malformed response.",
                StatusCodes.Status502BadGateway);
    }

    private async Task<SpotifyTokenResponse> SendTokenRequestAsync(
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken, bool retryRateLimit = true)
    {
        if (string.IsNullOrWhiteSpace(_options.ClientId) || string.IsNullOrWhiteSpace(_options.ClientSecret))
        {
            throw new PlatformApiException(
                "spotify_not_configured",
                "Spotify OAuth is not configured.",
                StatusCodes.Status503ServiceUnavailable);
        }

        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ClientId}:{_options.ClientSecret}"));
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://accounts.spotify.com/api/token");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            request.Content = new FormUrlEncodedContent(values);

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && retryRateLimit && attempt < MaxRateLimitRetries)
            {
                await _retryDelay.DelayAsync(GetRetryAfter(response, attempt), cancellationToken);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var payload = await DeserializeAsync<SpotifyTokenErrorResponse>(response, cancellationToken);
                var code = string.IsNullOrWhiteSpace(payload?.Error) ? "spotify_token_error" : payload.Error;
                var retryAfter = response.StatusCode == HttpStatusCode.TooManyRequests
                    ? GetRetryAfter(response, MaxRateLimitRetries)
                    : (TimeSpan?)null;
                throw new PlatformApiException(
                    code,
                    payload?.Description ?? "Spotify rejected the authorization token request.",
                    (int)response.StatusCode,
                    retryAfter);
            }

            var token = await DeserializeAsync<SpotifyTokenResponse>(response, cancellationToken);
            return token is { AccessToken.Length: > 0 }
                ? token
                : throw new PlatformApiException(
                    "spotify_invalid_token_response",
                    "Spotify returned an invalid token response.",
                    StatusCodes.Status502BadGateway);
        }
    }

    private async Task<PlatformApiException> CreateApiExceptionAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        TimeSpan? retryAfter = null;
        SpotifyErrorEnvelope? payload = null;
        try
        {
            payload = await DeserializeAsync<SpotifyErrorEnvelope>(response, cancellationToken);
        }
        catch (Exception ex) when (response.StatusCode == HttpStatusCode.TooManyRequests
            && ex is OperationCanceledException or HttpRequestException or IOException)
        {
            // The headers already establish a definite rejection. Losing the
            // optional error body must not turn it into an unknown write outcome.
        }
        finally
        {
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                // A caller cancelling its request must not erase a limit already
                // received from Spotify. Bound the independent persistence work.
                using var persistenceTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var limit = await _cooldown.RecordAsync(response.Headers.RetryAfter,
                    payload?.Error?.Reason, persistenceTimeout.Token);
                retryAfter = limit.RetryAfter;
                _logger.LogWarning(
                    "Spotify Web API returned 429: Reason={Reason}, RetryAfterHeader={RetryAfterHeader}, RetryAt={RetryAt}, EffectiveDelaySeconds={EffectiveDelaySeconds}, FallbackCount={FallbackCount}, Persisted={Persisted}",
                    payload?.Error?.Reason ?? "unspecified",
                    response.Headers.RetryAfter?.ToString() ?? "missing or invalid",
                    limit.NotBefore, limit.RetryAfter.TotalSeconds, limit.FallbackCount, limit.Persisted);
                if (!limit.Persisted)
                    _logger.LogError("Spotify cooldown persistence failed. This API instance will still block requests until {RetryAt}, but other instances may not know this deadline.", limit.NotBefore);
            }
        }
        var upstream = payload?.Error;
        var statusCode = (int)response.StatusCode;
        var code = upstream?.Reason switch
        {
            "QUOTA_EXCEEDED" => "spotify_quota_exceeded",
            _ when response.StatusCode == HttpStatusCode.TooManyRequests => "spotify_rate_limited",
            _ when response.StatusCode == HttpStatusCode.Unauthorized => "spotify_unauthorized",
            _ when response.StatusCode == HttpStatusCode.Forbidden => "spotify_forbidden",
            _ => "spotify_api_error"
        };

        return new PlatformApiException(
            code,
            upstream?.Message ?? $"Spotify request failed with HTTP {statusCode}.",
            statusCode,
            retryAfter);
    }

    private static TimeSpan GetRetryAfter(HttpResponseMessage response, int attempt)
    {
        var exponential = TimeSpan.FromSeconds(Math.Pow(2, attempt));
        var delta = response.Headers.RetryAfter?.Delta;
        if (delta is { } explicitDelta)
        {
            return explicitDelta > exponential ? explicitDelta : exponential;
        }

        if (response.Headers.RetryAfter?.Date is { } retryAt)
        {
            var dateDelay = retryAt - DateTimeOffset.UtcNow;
            return dateDelay > exponential ? dateDelay : exponential;
        }

        if (response.Headers.TryGetValues("Retry-After", out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            var parsed = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return parsed > exponential ? parsed : exponential;
        }

        return exponential;
    }

    private static async Task<T?> DeserializeAsync<T>(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
