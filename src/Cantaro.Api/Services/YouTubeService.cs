using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using Google.Apis.YouTube.v3.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using YouTubePlaylist = Google.Apis.YouTube.v3.Data.Playlist;

namespace Cantaro.Api.Services;

internal sealed record YouTubePlaylistItemMappingResult(
    YouTubePlaylistItemDto? Item,
    string? SkipReason,
    long? ProviderPosition);

/// <summary>
/// DTO for YouTube playlist information
/// </summary>
public class YouTubePlaylistDto
{
    public required string Id { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string? ThumbnailUrl { get; set; }
    public int ItemCount { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
}

/// <summary>
/// DTO for YouTube playlist item/video
/// </summary>
public class YouTubePlaylistItemDto
{
    public required string VideoId { get; set; }
    public required string Title { get; set; }
    public string? Description { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? ChannelTitle { get; set; }
    public int Position { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int? DurationSeconds { get; set; }
}

public sealed class YouTubeVideoMetadataDto
{
    public required string VideoId { get; init; }
    public Guid? ProviderCatalogItemId { get; init; }
    public bool IsPublic { get; init; }
    public required string Title { get; init; }
    public string? ChannelTitle { get; init; }
    public string? Description { get; init; }
    public string? ThumbnailUrl { get; init; }
    public string? CategoryId { get; init; }
    public bool LicensedContent { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> TopicCategories { get; init; } = [];
    public int? DurationSeconds { get; init; }
}

/// <summary>
/// Service for YouTube OAuth and API operations
/// </summary>
public class YouTubeService : IYouTubePlaylistClient
{
    internal const string MissingPlaylistItemIdPrefix = "!missing-playlist-item:";

    public static string ResolveRedirectUri(CallbackUrlCandidates callbackUrls)
    {
        var preferred = new Uri(callbackUrls.Preferred);
        if (!preferred.Host.EndsWith(".dev.localhost", StringComparison.OrdinalIgnoreCase))
        {
            return callbackUrls.Preferred;
        }

        // Google accepts localhost redirect hosts but rejects the Aspire-only
        // development subdomain. Keep the same scheme, port, and callback path.
        return new UriBuilder(preferred) { Host = "localhost" }.Uri.AbsoluteUri;
    }

    private readonly IConfiguration _configuration;
    private readonly ApplicationDbContext _dbContext;
    private readonly TokenEncryptionService _tokenEncryption;
    private readonly ILogger<YouTubeService> _logger;
    private readonly ProviderCatalogStore? _catalogStore;
    private readonly Func<ConnectedServiceAccount, CancellationToken, Task<Google.Apis.YouTube.v3.YouTubeService>>? _serviceFactory;
    private static readonly SocketsHttpHandler GoogleTransport = new()
    {
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseCookies = false
    };
    private static readonly Google.Apis.Http.IHttpClientFactory PooledClientFactory = new PooledGoogleClientFactory();
    private static readonly HttpClient RevocationClient = new(GoogleTransport, disposeHandler: false);

    private sealed class PooledGoogleClientFactory : Google.Apis.Http.HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(Google.Apis.Http.CreateHttpClientArgs args)
            => new SharedTransportHandler();
    }

    private sealed class SharedTransportHandler : HttpMessageHandler
    {
        private static readonly HttpMessageInvoker Transport = new(GoogleTransport, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Transport.SendAsync(request, cancellationToken);
    }

    private readonly Google.Apis.Http.IHttpClientFactory _httpClientFactory = PooledClientFactory;
    private readonly TimeProvider _timeProvider = TimeProvider.System;
    private CachedAccessToken? _cachedAccessToken;

    private const string ServiceName = "youtube";

    public YouTubeService(
        IConfiguration configuration,
        ApplicationDbContext dbContext,
        TokenEncryptionService tokenEncryption,
        ILogger<YouTubeService> logger,
        ProviderCatalogStore? catalogStore = null)
    {
        _configuration = configuration;
        _dbContext = dbContext;
        _tokenEncryption = tokenEncryption;
        _logger = logger;
        _catalogStore = catalogStore;
    }

    internal YouTubeService(IConfiguration configuration, ApplicationDbContext dbContext,
        TokenEncryptionService tokenEncryption, ILogger<YouTubeService> logger,
        Func<ConnectedServiceAccount, CancellationToken, Task<Google.Apis.YouTube.v3.YouTubeService>> serviceFactory,
        ProviderCatalogStore? catalogStore = null)
        : this(configuration, dbContext, tokenEncryption, logger, catalogStore)
    {
        _serviceFactory = serviceFactory;
    }

    internal YouTubeService(IConfiguration configuration, ApplicationDbContext dbContext,
        TokenEncryptionService tokenEncryption, ILogger<YouTubeService> logger,
        Google.Apis.Http.IHttpClientFactory httpClientFactory, TimeProvider timeProvider)
        : this(configuration, dbContext, tokenEncryption, logger)
    {
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider;
    }

    private static DateTimeOffset? ParsePublishedAtRaw(string? publishedAtRaw)
    {
        if (string.IsNullOrWhiteSpace(publishedAtRaw))
            return null;

        // Try a forgiving parse; assume UTC when no offset is present and adjust to UTC
        if (DateTimeOffset.TryParse(publishedAtRaw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto;
        }

        // If the API returns an unexpected format, return null rather than throw
        return null;
    }

    public async Task<YouTubeVideoMetadataDto?> GetVideoMetadataAsync(int userId, string videoId, CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(userId);
        if (account is null) return null;
        VideoListResponse response;
        try
        {
            using var youtubeService = await CreateYouTubeServiceAsync(account, cancellationToken);
            var request = youtubeService.Videos.List("snippet,contentDetails,topicDetails,status");
            request.Id = videoId;
            request.MaxResults = 1;
            response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is TokenResponseException or PlatformReconnectRequiredException
            or PlatformApiException { Code: "youtube_unavailable" or "youtube_rate_limited" }
            or PlatformApiException { InnerException: Google.GoogleApiException })
        {
            _logger.LogWarning(ex, "Optional YouTube metadata is unavailable for user {UserId}", userId);
            return null;
        }
        var video = response.Items?.FirstOrDefault();
        if (video?.Id != videoId) return null;

        int? durationSeconds = null;
        if (!string.IsNullOrWhiteSpace(video.ContentDetails?.Duration))
        {
            try { durationSeconds = (int)Math.Round(XmlConvert.ToTimeSpan(video.ContentDetails.Duration).TotalSeconds); }
            catch (FormatException) { }
        }

        ProviderCatalogItem? catalogItem = null;
        if (video.Id == videoId && video.Status?.PrivacyStatus == "public" && video.Snippet?.Title is { Length: > 0 } && _catalogStore != null)
            catalogItem = await StorePublicVideoAsync(video, TrackMetadataParser.Parse(video.Snippet.Title, video.Snippet.ChannelTitle), cancellationToken);
        else if (_catalogStore != null)
            await _catalogStore.MarkWithdrawnAsync("youtube", videoId, cancellationToken);
        return new YouTubeVideoMetadataDto
        {
            VideoId = video.Id,
            ProviderCatalogItemId = catalogItem?.Id,
            IsPublic = video.Status?.PrivacyStatus == "public",
            Title = video.Snippet?.Title ?? videoId,
            ChannelTitle = video.Snippet?.ChannelTitle,
            Description = video.Snippet?.Description,
            ThumbnailUrl = video.Snippet?.Thumbnails?.High?.Url ?? video.Snippet?.Thumbnails?.Default__?.Url,
            CategoryId = video.Snippet?.CategoryId,
            LicensedContent = video.ContentDetails?.LicensedContent ?? false,
            Tags = video.Snippet?.Tags?.ToArray() ?? [],
            TopicCategories = video.TopicDetails?.TopicCategories?.ToArray() ?? [],
            DurationSeconds = durationSeconds
        };
    }

    /// <summary>
    /// Gets the Google OAuth authorization URL for YouTube
    /// </summary>
    public string GetAuthorizationUrl(string redirectUri, string state)
    {
        var clientId = _configuration["YouTube:ClientId"]
            ?? throw new InvalidOperationException("YouTube:ClientId is not configured");

        var scopes = new[]
        {
            "https://www.googleapis.com/auth/youtube.force-ssl",
            "openid",
            "email",
            "profile"
        };

        var url = $"https://accounts.google.com/o/oauth2/v2/auth?" +
            $"client_id={Uri.EscapeDataString(clientId)}&" +
            $"redirect_uri={Uri.EscapeDataString(redirectUri)}&" +
            $"response_type=code&" +
            $"scope={Uri.EscapeDataString(string.Join(" ", scopes))}&" +
            $"access_type=offline&" +
            $"prompt=consent&" +
            $"state={Uri.EscapeDataString(state)}";

        return url;
    }

    private static bool HasPlaylistWriteScope(string? scopes) => (scopes ?? string.Empty)
        .Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Any(scope => scope is "https://www.googleapis.com/auth/youtube" or "https://www.googleapis.com/auth/youtube.force-ssl");

    internal sealed record SyncReadItem(string ExternalId, string PlaylistItemId, string Title, string? Artist,
        string? ThumbnailUrl, int? DurationSeconds, int Position, bool IsAvailable,
        string? Description = null, Guid? ProviderCatalogItemId = null);
    internal sealed record SyncReadSnapshot(string Id, string Name, string? Revision,
        IReadOnlyList<SyncReadItem> Items, bool IsComplete, int UnavailableItemCount, PlaylistReadAccount Account,
        string? ArtworkUrl = null);
    internal sealed record SyncReadCapture(SyncReadSnapshot Snapshot, IReadOnlyDictionary<string, Video> Videos,
        IReadOnlySet<string> RequestedVideoIds);

    internal async Task ValidateSyncAccountAsync(
        PlatformAccountContext accountContext, CancellationToken cancellationToken)
        => _ = await RequireAccountAsync(accountContext, cancellationToken);

    internal async Task<SyncReadSnapshot> GetSyncReadSnapshotAsync(
        PlatformAccountContext accountContext, string playlistId, CancellationToken cancellationToken)
    {
        var captured = await CaptureSyncReadSnapshotAsync(accountContext, playlistId, cancellationToken);
        return captured.Snapshot.IsComplete
            ? await MaterializeSyncReadCatalogAsync(captured, cancellationToken)
            : captured.Snapshot;
    }

    internal async Task<SyncReadCapture> CaptureSyncReadSnapshotAsync(
        PlatformAccountContext accountContext, string playlistId, CancellationToken cancellationToken)
    {
        var account = await RequireAccountAsync(accountContext, cancellationToken);
        var readAccount = CreatePlaylistReadAccount(accountContext, account);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        var before = await ReadPlaylistMetadataAsync(service, playlistId, cancellationToken);
        if (before is null || string.IsNullOrWhiteSpace(before.Snippet?.Title))
            throw YouTubeApiErrors.Missing();

        var scan = await ScanPlaylistItemsAsync(service, playlistId, cancellationToken);
        var after = await ReadPlaylistMetadataAsync(service, playlistId, cancellationToken);
        var complete = IsCompleteSourceScan(scan, before);
        var stable = HasStablePlaylistMetadata(before, after);
        if (complete && !stable && after is not null && HasSourcePlaylistMetadata(after)
            && before.Snippet!.ChannelId == after.Snippet?.ChannelId)
        {
            // Validate one independent traversal from the first page. Never
            // assemble membership from pages observed across two revisions.
            var fresh = await ScanPlaylistItemsAsync(service, playlistId, cancellationToken);
            var confirmation = await ReadPlaylistMetadataAsync(service, playlistId, cancellationToken);
            stable = IsCompleteSourceScan(fresh, after)
                && HasStablePlaylistMetadata(after, confirmation)
                && scan.Items.Select(PlaylistSlotIdentity).SequenceEqual(fresh.Items.Select(PlaylistSlotIdentity));
            if (stable)
            {
                before = after;
                scan = fresh;
            }
        }
        complete &= stable;

        HashSet<string> requestedVideos = complete ? CollectPlaylistVideoIds(scan.Items) : new(StringComparer.Ordinal);
        var videosById = await ReadPlaylistVideosAsync(service, requestedVideos, "snippet,contentDetails,topicDetails,status", cancellationToken);
        var items = scan.Items.Select((item, position) => MapSyncReadItem(item, position, videosById)).ToArray();
        var snapshot = new SyncReadSnapshot(playlistId, before.Snippet!.Title, before.ETag, items, complete,
            items.Count(item => !item.IsAvailable), readAccount, PlaylistArtworkUrl(before));
        return new SyncReadCapture(snapshot, videosById, requestedVideos);
    }

    private static string? PlaylistArtworkUrl(YouTubePlaylist playlist)
        => playlist.Snippet?.Thumbnails?.High?.Url ?? playlist.Snippet?.Thumbnails?.Medium?.Url
            ?? playlist.Snippet?.Thumbnails?.Default__?.Url;

    private static PlaylistReadAccount CreatePlaylistReadAccount(PlatformAccountContext context, ConnectedServiceAccount account)
        => new(context with { ExpectedExternalAccountId = account.ExternalAccountId }, ServiceName,
            account.ExternalAccountId, account.TokenVersion);

    private static bool HasSourcePlaylistMetadata(YouTubePlaylist playlist)
        => !string.IsNullOrWhiteSpace(playlist.ETag) && !string.IsNullOrWhiteSpace(playlist.Snippet?.Title);

    private static bool HasStablePlaylistMetadata(YouTubePlaylist before, YouTubePlaylist? after)
        => after is not null
            && after.ETag == before.ETag
            && after.Snippet?.Title == before.Snippet?.Title
            && after.Snippet?.ChannelId == before.Snippet?.ChannelId
            && after.ContentDetails?.ItemCount == before.ContentDetails?.ItemCount;

    private static bool IsCompleteSourceScan(PlaylistScan scan, YouTubePlaylist metadata)
        => scan.IsStructurallyComplete && metadata.ContentDetails?.ItemCount == scan.Items.Count
            && HasSourcePlaylistMetadata(metadata);

    private static (string? ItemId, string? VideoId, long? Position, string? Privacy) PlaylistSlotIdentity(PlaylistItem? item)
        => (item?.Id, PlaylistVideoId(item), item?.Snippet?.Position, item?.Status?.PrivacyStatus);

    private static SyncReadItem MapSyncReadItem(PlaylistItem? item, int position, IReadOnlyDictionary<string, Video> videos)
    {
        var videoId = PlaylistVideoId(item);
        var foundVideo = videos.TryGetValue(videoId ?? string.Empty, out var video);
        var available = !IsPlaylistItemUnavailable(foundVideo, video?.Status?.PrivacyStatus, item?.Status?.PrivacyStatus);
        var playlistItemId = item?.Id;
        return new SyncReadItem(videoId ?? $"!unavailable:{playlistItemId ?? position.ToString(CultureInfo.InvariantCulture)}",
            playlistItemId ?? $"{MissingPlaylistItemIdPrefix}{position.ToString(CultureInfo.InvariantCulture)}",
            video?.Snippet?.Title ?? item?.Snippet?.Title ?? "Unavailable YouTube item",
            video?.Snippet?.ChannelTitle ?? item?.Snippet?.VideoOwnerChannelTitle,
            video?.Snippet?.Thumbnails?.Medium?.Url ?? video?.Snippet?.Thumbnails?.Default__?.Url,
            available ? ParseVideoDuration(video!.ContentDetails?.Duration) : null,
            position, available, available ? video!.Snippet?.Description : null);
    }

    internal async Task<SyncReadSnapshot> MaterializeSyncReadCatalogAsync(
        SyncReadCapture captured, CancellationToken cancellationToken)
    {
        var snapshot = captured.Snapshot;
        await snapshot.Account.ValidateAsync(_dbContext, cancellationToken);
        if (_catalogStore is null || captured.RequestedVideoIds.Count == 0) return snapshot;

        var verified = new List<(string, ProviderCatalogFacts)>();
        var withdrawn = new List<string>();
        foreach (var id in captured.RequestedVideoIds)
        {
            if (captured.Videos.TryGetValue(id, out var video) && video.Status?.PrivacyStatus == "public"
                && video.Snippet?.Title is { Length: > 0 } title)
                verified.Add((id, PublicVideoFacts(video, TrackMetadataParser.Parse(title, video.Snippet.ChannelTitle))));
            else
                withdrawn.Add(id);
        }
        var stored = await _catalogStore.RecordVerifiedBatchAsync(ServiceName,
            CatalogVerificationMethods.YouTubePublicVideo, verified, withdrawn, cancellationToken);
        var catalogById = stored.ToDictionary(item => item.ExternalId, item => item.Id, StringComparer.Ordinal);
        return snapshot with
        {
            Items = snapshot.Items.Select(item => catalogById.TryGetValue(item.ExternalId, out var catalogId)
                ? item with { ProviderCatalogItemId = catalogId }
                : item).ToArray()
        };
    }

    internal static bool IsPlaylistItemUnavailable(
        bool videoMetadataFound, string? videoPrivacyStatus, string? playlistItemPrivacyStatus)
        => !videoMetadataFound
            || videoPrivacyStatus is not ("public" or "unlisted")
            || string.Equals(playlistItemPrivacyStatus, "private", StringComparison.OrdinalIgnoreCase);

    internal static bool IsPlaylistItemStructurallyReadable(
        long? providerPosition, int expectedPosition, string? playlistItemId, string? title, bool requireTitle = true)
        => providerPosition == expectedPosition
            && !string.IsNullOrWhiteSpace(playlistItemId)
            && (!requireTitle || !string.IsNullOrWhiteSpace(title));

    internal async Task<IReadOnlyList<TrackMatchSearchCandidate>> SearchVideoCandidatesAsync(
        PlatformAccountContext accountContext, ObservationInput evidence, CancellationToken cancellationToken)
    {
        var account = await RequireAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken);
        var request = service.Search.List("snippet");
        var parsedEvidence = TrackObservationParser.Parse(evidence);
        var searchTitle = parsedEvidence.SearchTitle ?? evidence.Title;
        var searchArtist = parsedEvidence.SearchArtist ?? evidence.Artist;
        request.Q = string.Join(" ", new[] { searchTitle, searchArtist }.Where(part => !string.IsNullOrWhiteSpace(part)));
        request.Type = "video";
        request.MaxResults = 10;
        var result = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);
        var ids = result.Items?.Select(item => item.Id?.VideoId)
            .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        if (ids.Length == 0 && !string.IsNullOrWhiteSpace(searchArtist))
        {
            request.Q = searchTitle;
            result = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);
            ids = result.Items?.Select(item => item.Id?.VideoId)
                .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray() ?? [];
        }
        if (ids.Length == 0) return [];
        var videosRequest = service.Videos.List("snippet,contentDetails,topicDetails,status");
        videosRequest.Id = string.Join(',', ids);
        videosRequest.MaxResults = ids.Length;
        var videos = await YouTubeApiErrors.ExecuteAsync(videosRequest, cancellationToken);
        var requestedIds = ids.ToHashSet(StringComparer.Ordinal);
        var returnedVideos = (videos.Items ?? [])
            .Where(video => video?.Id is { } id && requestedIds.Contains(id)).ToArray();
        var publicVideos = returnedVideos
            .Where(video => video.Status?.PrivacyStatus == "public"
                && !string.IsNullOrWhiteSpace(video.Snippet?.Title))
            .Select(video => (Video: video, Parsed: TrackMetadataParser.Parse(video.Snippet!.Title, video.Snippet.ChannelTitle)))
            .ToArray();
        var catalogById = new Dictionary<string, ProviderCatalogItem>(StringComparer.Ordinal);
        if (_catalogStore is not null)
        {
            var publicIds = returnedVideos.Where(video => video.Status?.PrivacyStatus == "public")
                .Select(video => video.Id!).ToHashSet(StringComparer.Ordinal);
            var withdrawnIds = returnedVideos
                .Where(video => video.Status?.PrivacyStatus is "private" or "unlisted"
                    && !publicIds.Contains(video.Id!))
                .Select(video => video.Id!).Distinct(StringComparer.Ordinal).ToArray();
            var verifiedBatch = publicVideos
                .Select(entry => (entry.Video.Id!, PublicVideoFacts(entry.Video, entry.Parsed)))
                .ToArray();
            if (verifiedBatch.Length > 0 || withdrawnIds.Length > 0)
            {
                var stored = await _catalogStore.RecordVerifiedBatchAsync("youtube",
                    CatalogVerificationMethods.YouTubePublicVideo, verifiedBatch, withdrawnIds, cancellationToken);
                foreach (var item in stored) catalogById[item.ExternalId] = item;
            }
        }
        var candidates = new List<TrackMatchSearchCandidate>(publicVideos.Length);
        foreach (var (video, parsed) in publicVideos)
        {
            catalogById.TryGetValue(video.Id!, out var catalogItem);
            candidates.Add(new TrackMatchSearchCandidate
            {
                CandidateSource = "youtube", ExternalId = video.Id!,
                Title = parsed.DisplayTitle,
                Artist = parsed.DisplayArtist ?? video.Snippet!.ChannelTitle,
                ArtistCredits = parsed.ArtistCredits,
                DurationSeconds = ParseVideoDuration(video.ContentDetails?.Duration),
                ProviderCatalogItemId = catalogItem?.Id,
                ProviderCatalogRevision = catalogItem?.Revision,
                RawMetadata = System.Text.Json.JsonSerializer.Serialize(new TrackObservationMetadata
                {
                    SourceType = "youtube", ExternalId = video.Id,
                    Title = parsed.DisplayTitle,
                    Artist = parsed.DisplayArtist ?? video.Snippet.ChannelTitle,
                    OriginalTitle = video.Snippet.Title,
                    OriginalArtist = video.Snippet.ChannelTitle,
                    ChannelTitle = video.Snippet.ChannelTitle,
                    Description = video.Snippet.Description,
                    DurationSeconds = ParseVideoDuration(video.ContentDetails?.Duration)
                })
            });
        }
        return candidates;
    }

    public async Task<ProviderCatalogItem?> GetPublicCatalogItemAsync(
        PlatformAccountContext accountContext, string videoId, CancellationToken cancellationToken)
    {
        if (_catalogStore is null) return null;
        var account = await RequireAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken);
        var request = service.Videos.List("snippet,contentDetails,topicDetails,status");
        request.Id = videoId;
        request.MaxResults = 1;
        var video = (await YouTubeApiErrors.ExecuteAsync(request, cancellationToken)).Items?.SingleOrDefault();
        if (video?.Id != videoId || video.Snippet?.Title is not { Length: > 0 }
            || video.Status?.PrivacyStatus != "public")
        {
            await _catalogStore.MarkWithdrawnAsync("youtube", videoId, cancellationToken);
            return null;
        }
        var parsed = TrackMetadataParser.Parse(video.Snippet.Title, video.Snippet.ChannelTitle);
        return await StorePublicVideoAsync(video, parsed, cancellationToken);
    }

    private Task<ProviderCatalogItem> StorePublicVideoAsync(
        Google.Apis.YouTube.v3.Data.Video video, ParsedTrackMetadata parsed, CancellationToken ct)
        => _catalogStore!.RecordVerifiedAsync("youtube", video.Id!, CatalogVerificationMethods.YouTubePublicVideo,
            PublicVideoFacts(video, parsed), ct);

    private static ProviderCatalogFacts PublicVideoFacts(Video video, ParsedTrackMetadata parsed)
        => new()
            {
                Title = parsed.DisplayTitle, Artist = parsed.DisplayArtist ?? video.Snippet?.ChannelTitle,
                OriginalTitle = video.Snippet?.Title, ChannelTitle = video.Snippet?.ChannelTitle,
                ChannelId = video.Snippet?.ChannelId, Description = video.Snippet?.Description,
                CategoryId = video.Snippet?.CategoryId, TopicCategories = video.TopicDetails?.TopicCategories?.ToArray() ?? [],
                DurationSeconds = ParseVideoDuration(video.ContentDetails?.Duration),
                ProviderDate = DateTimeOffset.TryParseExact(video.Snippet?.PublishedAtRaw,
                    "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var publishedAt) ? publishedAt : null,
                ThumbnailUrl = video.Snippet?.Thumbnails?.High?.Url ?? video.Snippet?.Thumbnails?.Default__?.Url,
                ProviderUrl = $"https://www.youtube.com/watch?v={Uri.EscapeDataString(video.Id!)}",
                ArtistCredits = parsed.ArtistCredits.Select(name => new ArtistCreditMetadata { Name = name }).ToArray(),
                VersionFlags = TrackVersionClassifier.Infer(parsed)
            };

    private static int? ParseVideoDuration(string? duration)
    {
        if (string.IsNullOrWhiteSpace(duration)) return null;
        try { return (int)Math.Round(XmlConvert.ToTimeSpan(duration).TotalSeconds); }
        catch (FormatException) { return null; }
    }

    internal async Task RenamePlaylistForSyncAsync(
        PlatformAccountContext accountContext, string playlistId, string name, CancellationToken cancellationToken,
        string? expectedName = null)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        var read = service.Playlists.List("snippet,status");
        read.Id = playlistId;
        var playlist = (await YouTubeApiErrors.ExecuteAsync(read, cancellationToken, playlistRequest: true)).Items?.SingleOrDefault();
        if (playlist?.Id != playlistId) throw YouTubeApiErrors.Missing();
        if (playlist.Snippet?.ChannelId != account.ExternalAccountId)
            throw new PlatformApiException("youtube_playlist_not_owned", "Only the playlist owner can rename it.", 403);
        if (expectedName is not null && playlist.Snippet.Title != expectedName)
            throw PlaylistWritePreflight.RemoteChanged();
        playlist.Snippet.Title = name;
        await YouTubeApiErrors.ExecuteAsync(service.Playlists.Update(playlist, "snippet"), cancellationToken, playlistRequest: true);
    }

    internal async Task DeletePlaylistForSyncAsync(
        PlatformAccountContext accountContext, string playlistId, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        var read = service.Playlists.List("snippet");
        read.Id = playlistId;
        var playlist = (await YouTubeApiErrors.ExecuteAsync(read, cancellationToken, playlistRequest: true)).Items?.SingleOrDefault();
        if (playlist?.Id != playlistId) throw YouTubeApiErrors.Missing();
        if (playlist.Snippet?.ChannelId != account.ExternalAccountId)
            throw new PlatformApiException("youtube_playlist_not_owned", "Only the playlist owner can delete it.", 403);
        await YouTubeApiErrors.ExecuteAsync(service.Playlists.Delete(playlistId), cancellationToken, playlistRequest: true);
    }

    private async Task<ConnectedServiceAccount> RequireWritableAccountAsync(
        PlatformAccountContext accountContext, CancellationToken cancellationToken)
    {
        var account = await RequireAccountAsync(accountContext, cancellationToken);
        if (account.ConnectionState != "connected" || string.IsNullOrWhiteSpace(account.EncryptedRefreshToken))
            throw new InvalidOperationException("Reconnect the selected YouTube account before editing playlists.");
        if (!HasPlaylistWriteScope(account.Scopes))
            throw new InvalidOperationException("Reconnect YouTube to allow playlist edits.");
        return account;
    }

    async Task IYouTubePlaylistClient.ValidatePlaylistCreationAsync(
        PlatformAccountContext accountContext, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken);
        var request = service.Channels.List("id");
        request.Mine = true;
        request.MaxResults = 50;
        var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);
        if (response.Items?.Any(channel => channel.Id == account.ExternalAccountId) != true)
            throw new InvalidOperationException("The selected YouTube channel changed. Reconnect YouTube before creating a playlist.");
    }

    async Task<string> IYouTubePlaylistClient.CreatePrivatePlaylistAsync(
        PlatformAccountContext accountContext, string name, CancellationToken cancellationToken)
    {
        Google.Apis.YouTube.v3.YouTubeService service;
        try
        {
            var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
            service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (PlatformApiException ex)
        {
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                ex.Message, ex.StatusCode, ex.RetryAfter, ex);
        }
        catch (Exception ex)
        {
            // ExecuteAsync has not started, so creation definitely did not happen.
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                "YouTube playlist creation could not start. Check the connection and retry.",
                ex is InvalidOperationException or OperationCanceledException ? 409 : 503,
                innerException: ex);
        }
        using var ownedService = service;
        if (cancellationToken.IsCancellationRequested)
            throw new PlatformApiException("youtube_playlist_creation_rejected",
                "YouTube playlist creation was cancelled before the request was sent.", 409);
        var playlist = new Google.Apis.YouTube.v3.Data.Playlist
        {
            Snippet = new PlaylistSnippet { Title = name },
            Status = new PlaylistStatus { PrivacyStatus = "private" }
        };
        Google.Apis.YouTube.v3.Data.Playlist created;
        try { created = await service.Playlists.Insert(playlist, "snippet,status").ExecuteAsync(cancellationToken); }
        catch (PlatformReconnectRequiredException ex) when (ex.InnerException is HttpRequestException
            { StatusCode: System.Net.HttpStatusCode.Unauthorized })
        {
            throw new PlatformApiException("youtube_playlist_creation_rejected", ex.Message,
                StatusCodes.Status401Unauthorized, innerException: ex);
        }
        return !string.IsNullOrWhiteSpace(created.Id)
            && created.Status?.PrivacyStatus == "private"
            ? created.Id
            : throw new InvalidOperationException("YouTube did not confirm the private playlist and its ID.");
    }

    async Task IYouTubePlaylistClient.ValidateWritablePlaylistAsync(
        PlatformAccountContext accountContext, string playlistId, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken);
        await ReadOwnedPlaylistAsync(service, account, playlistId, cancellationToken);
    }

    async Task<IReadOnlyList<YouTubeWritablePlaylistItem>> IYouTubePlaylistClient.GetPlaylistWritePreflightAsync(
        PlatformAccountContext accountContext, string playlistId, PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        var readAccount = CreatePlaylistReadAccount(accountContext, account);
        if (expected.CapturedAccount is { } capturedAccount && capturedAccount != readAccount)
            throw PlaylistWritePreflight.RemoteChanged();
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        var before = await ReadOwnedPlaylistAsync(service, account, playlistId, cancellationToken);
        ValidateExpectedPlaylist(before, expected);
        var items = await ReadWriteSlotsAsync(service, playlistId, expected, cancellationToken);

        // Video availability can change without a playlist revision change.
        var requestedVideos = CollectPlaylistVideoIds(items);
        var videos = await ReadPlaylistVideosAsync(service, requestedVideos, "id,status", cancellationToken);
        var after = await ReadOwnedPlaylistAsync(service, account, playlistId, cancellationToken);
        ValidateExpectedPlaylist(after, expected);
        await readAccount.ValidateAsync(_dbContext, cancellationToken);
        return items.Select((item, position) =>
        {
            var id = PlaylistVideoId(item);
            var found = videos.TryGetValue(id ?? string.Empty, out var video);
            return new YouTubeWritablePlaylistItem(item!.Id, id, position,
                !IsPlaylistItemUnavailable(found, video?.Status?.PrivacyStatus, item.Status?.PrivacyStatus));
        }).ToArray();
    }

    private static async Task<IReadOnlyList<PlaylistItem?>> ReadWriteSlotsAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string playlistId, PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken)
    {
        var scan = await ScanPlaylistItemsAsync(service, playlistId, cancellationToken, requireTitle: false);
        if (!scan.IsStructurallyComplete || scan.Items.Count != expected.Tracks.Count)
            throw IncompletePlaylistSnapshot();
        return scan.Items;
    }

    internal async Task VerifyRecentPlaylistAsync(
        PlatformAccountContext accountContext, string playlistId, PlaylistRemoteSnapshot expected,
        IReadOnlyList<YouTubeWritablePlaylistItem>? editTargets, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        var readAccount = CreatePlaylistReadAccount(accountContext, account);
        if (expected.CapturedAccount != readAccount)
            throw PlaylistWritePreflight.RemoteChanged();

        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        if (editTargets is null)
        {
            // An append needs the identity of every existing item but edits none of them.
            // The complete confirmation read will refresh video availability.
            var slots = await ReadWriteSlotsAsync(service, playlistId, expected, cancellationToken);
            for (var index = 0; index < slots.Count; index++)
            {
                var item = slots[index]!;
                var track = expected.Tracks[index];
                if (item.Id != track.RemoteItemId || (PlaylistVideoId(item) ?? $"!unavailable:{item.Id}") != track.ExternalId
                    || (track.IsAvailable && string.Equals(item.Status?.PrivacyStatus, "private", StringComparison.OrdinalIgnoreCase)))
                    throw PlaylistWritePreflight.RemoteChanged();
            }
        }
        else await VerifyEditTargetsAsync(service, playlistId, editTargets, cancellationToken);

        var playlist = await ReadOwnedPlaylistAsync(service, account, playlistId, cancellationToken);
        ValidateExpectedPlaylist(playlist, expected);
        await readAccount.ValidateAsync(_dbContext, cancellationToken);
    }

    private const string WriteSlotFields =
        "nextPageToken,items(id,snippet(playlistId,position,resourceId/videoId),contentDetails/videoId,status/privacyStatus)";

    private static async Task VerifyEditTargetsAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string playlistId,
        IReadOnlyList<YouTubeWritablePlaylistItem> targets, CancellationToken cancellationToken)
    {
        var items = new List<PlaylistItem>(targets.Count);
        foreach (var batch in targets.Chunk(50))
        {
            var remaining = batch.ToDictionary(item => item.Id, StringComparer.Ordinal);
            var request = service.PlaylistItems.List("id,snippet,contentDetails,status");
            request.Id = string.Join(',', remaining.Keys);
            request.MaxResults = batch.Length;
            request.Fields = WriteSlotFields;
            var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);
            if (response.Items is not { } batchItems || !string.IsNullOrWhiteSpace(response.NextPageToken))
                throw PlaylistWritePreflight.RemoteChanged();
            foreach (var item in batchItems)
            {
                if (item?.Id is not { } id || !remaining.Remove(id, out var target)
                    || item.Snippet?.PlaylistId != playlistId || item.Snippet.Position != target.Position
                    || PlaylistVideoId(item) != target.VideoId)
                    throw PlaylistWritePreflight.RemoteChanged();
                items.Add(item);
            }
            if (remaining.Count != 0) throw PlaylistWritePreflight.RemoteChanged();
        }

        // Privacy changes independently of playlist metadata. Verify the target
        // videos, then check for playlist changes before the first mutation.
        var videos = await ReadPlaylistVideosAsync(service, CollectPlaylistVideoIds(items), "id,status", cancellationToken);
        foreach (var item in items)
        {
            var found = videos.TryGetValue(PlaylistVideoId(item) ?? string.Empty, out var video);
            if (IsPlaylistItemUnavailable(found, video?.Status?.PrivacyStatus, item.Status?.PrivacyStatus))
                throw PlaylistWritePreflight.RemoteChanged();
        }
    }

    internal sealed record OwnedPlaylistMetadata(
        string Name, string Revision, long ItemCount, PlaylistReadAccount Account, string? ArtworkUrl);

    internal async Task<OwnedPlaylistMetadata> GetOwnedPlaylistMetadataAsync(
        PlatformAccountContext accountContext, string playlistId, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        var playlist = await ReadOwnedPlaylistAsync(service, account, playlistId, cancellationToken);
        if (!HasSourcePlaylistMetadata(playlist) || playlist.ContentDetails?.ItemCount is not { } itemCount)
            throw IncompletePlaylistSnapshot();

        var readAccount = CreatePlaylistReadAccount(accountContext, account);
        await readAccount.ValidateAsync(_dbContext, cancellationToken);
        return new(playlist.Snippet.Title, playlist.ETag, itemCount, readAccount, PlaylistArtworkUrl(playlist));
    }

    private static async Task<YouTubePlaylist?> ReadPlaylistMetadataAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string playlistId, CancellationToken cancellationToken)
    {
        var request = service.Playlists.List("snippet,contentDetails");
        request.Id = playlistId;
        var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken, playlistRequest: true);
        var playlist = response.Items is { Count: 1 } ? response.Items[0] : null;
        return playlist?.Id == playlistId ? playlist : null;
    }

    private static async Task<YouTubePlaylist> ReadOwnedPlaylistAsync(
        Google.Apis.YouTube.v3.YouTubeService service, ConnectedServiceAccount account, string playlistId,
        CancellationToken cancellationToken)
    {
        var playlist = await ReadPlaylistMetadataAsync(service, playlistId, cancellationToken)
            ?? throw YouTubeApiErrors.Missing();
        if (playlist.Snippet?.ChannelId != account.ExternalAccountId)
            throw new PlatformApiException("destination_unavailable", "The selected YouTube account does not own this playlist.", 409);
        return playlist;
    }

    private static void ValidateExpectedPlaylist(YouTubePlaylist playlist, PlaylistRemoteSnapshot expected)
    {
        if (playlist.Snippet?.Title != expected.Name || playlist.ETag != expected.Revision
            || playlist.ContentDetails?.ItemCount != expected.Tracks.Count)
            throw PlaylistWritePreflight.RemoteChanged();
    }

    private sealed record PlaylistScan(IReadOnlyList<PlaylistItem?> Items, bool IsStructurallyComplete);

    private static async Task<PlaylistScan> ScanPlaylistItemsAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string playlistId, CancellationToken cancellationToken,
        bool requireTitle = true)
    {
        var items = new List<PlaylistItem?>();
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        var seenItemIds = new HashSet<string>(StringComparer.Ordinal);
        var complete = true;
        string? pageToken = null;
        do
        {
            if (seenTokens.Count >= 120)
                throw IncompletePlaylistSnapshot();
            var request = service.PlaylistItems.List("id,snippet,contentDetails,status");
            request.PlaylistId = playlistId;
            request.MaxResults = 50;
            request.PageToken = pageToken;
            if (!requireTitle) request.Fields = WriteSlotFields;
            var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken, playlistRequest: true);
            foreach (var item in response.Items ?? throw IncompletePlaylistSnapshot())
            {
                if (!IsPlaylistItemStructurallyReadable(item?.Snippet?.Position, items.Count, item?.Id, item?.Snippet?.Title, requireTitle)
                    || !seenItemIds.Add(item!.Id)
                    || (item.Snippet.PlaylistId is { } itemPlaylistId && itemPlaylistId != playlistId))
                    complete = false;
                items.Add(item);
            }
            pageToken = response.NextPageToken;
            if (!string.IsNullOrWhiteSpace(pageToken) && !seenTokens.Add(pageToken))
                throw IncompletePlaylistSnapshot();
        } while (!string.IsNullOrWhiteSpace(pageToken));

        return new(items, complete);
    }

    private static string? PlaylistVideoId(PlaylistItem? item)
    {
        var id = item?.ContentDetails?.VideoId ?? item?.Snippet?.ResourceId?.VideoId;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static HashSet<string> CollectPlaylistVideoIds(IReadOnlyList<PlaylistItem?> items)
        => items.Select(PlaylistVideoId).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static async Task<IReadOnlyDictionary<string, Video>> ReadPlaylistVideosAsync(
        Google.Apis.YouTube.v3.YouTubeService service, IReadOnlySet<string> videoIds, string parts,
        CancellationToken cancellationToken)
    {
        var videos = new ConcurrentDictionary<string, Video>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(videoIds.Chunk(50), new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken
        }, async (ids, ct) =>
        {
            var request = service.Videos.List(parts);
            request.Id = string.Join(',', ids);
            var response = await YouTubeApiErrors.ExecuteAsync(request, ct);
            foreach (var video in response.Items ?? throw IncompletePlaylistSnapshot())
            {
                if (video?.Id is { } id && ids.Contains(id, StringComparer.Ordinal))
                    videos[id] = video;
            }
        });
        return videos;
    }

    private static PlatformApiException IncompletePlaylistSnapshot() => new(
        "youtube_playlist_incomplete_response", "YouTube returned an incomplete playlist snapshot. Retry synchronization.", 502);

    Task<IYouTubePlaylistWriteSession> IYouTubePlaylistClient.OpenWriteSessionAsync(
        PlatformAccountContext accountContext, CancellationToken cancellationToken)
        => OpenPlaylistWriteSessionAsync(accountContext, null, cancellationToken);

    internal async Task<IYouTubePlaylistWriteSession> OpenPlaylistWriteSessionAsync(
        PlatformAccountContext accountContext, PlaylistReadAccount? capturedAccount, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        if (capturedAccount is not null && CreatePlaylistReadAccount(accountContext, account) != capturedAccount)
            throw PlaylistWritePreflight.RemoteChanged();
        var authorization = await CreateYouTubeServiceWithExpiryAsync(account, cancellationToken,
            disableAutomaticRetries: true, allowCredentialReload: false);
        return new YouTubeWriteSession(this, account, authorization);
    }

    async Task<string> IYouTubePlaylistClient.InsertPlaylistItemAsync(
        PlatformAccountContext accountContext, string playlistId, string videoId, long? position,
        CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        return await InsertPlaylistItemCoreAsync(service, playlistId, videoId, position, cancellationToken);
    }

    async Task IYouTubePlaylistClient.MovePlaylistItemAsync(
        PlatformAccountContext accountContext, string playlistId, YouTubeWritablePlaylistItem item,
        long position, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        await MovePlaylistItemCoreAsync(service, playlistId, item, position, cancellationToken);
    }

    async Task IYouTubePlaylistClient.DeletePlaylistItemAsync(
        PlatformAccountContext accountContext, string itemId, CancellationToken cancellationToken)
    {
        var account = await RequireWritableAccountAsync(accountContext, cancellationToken);
        using var service = await CreateYouTubeServiceAsync(account, cancellationToken, disableAutomaticRetries: true);
        await DeletePlaylistItemCoreAsync(service, itemId, cancellationToken);
    }

    private static async Task<string> InsertPlaylistItemCoreAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string playlistId, string videoId, long? position,
        CancellationToken cancellationToken)
    {
        var item = new PlaylistItem
        {
            Snippet = new PlaylistItemSnippet
            {
                PlaylistId = playlistId,
                Position = position,
                ResourceId = new ResourceId { Kind = "youtube#video", VideoId = videoId }
            }
        };
        var inserted = await YouTubeApiErrors.ExecuteAsync(service.PlaylistItems.Insert(item, "snippet"), cancellationToken);
        return inserted.Id ?? throw new InvalidOperationException("YouTube inserted a playlist item without returning its ID.");
    }

    private static async Task MovePlaylistItemCoreAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string playlistId, YouTubeWritablePlaylistItem item,
        long position, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(item.VideoId))
            throw new InvalidOperationException("Cannot move a YouTube item without a video ID.");
        var body = new PlaylistItem
        {
            Id = item.Id,
            Snippet = new PlaylistItemSnippet
            {
                PlaylistId = playlistId,
                Position = position,
                ResourceId = new ResourceId { Kind = "youtube#video", VideoId = item.VideoId }
            }
        };
        var moved = await YouTubeApiErrors.ExecuteAsync(service.PlaylistItems.Update(body, "snippet"), cancellationToken);
        if (moved?.Id != item.Id || moved.Snippet?.PlaylistId != playlistId
            || moved.Snippet.Position != position || PlaylistVideoId(moved) != item.VideoId)
            throw new PlatformApiException("youtube_playlist_write_unknown",
                "YouTube did not confirm the requested playlist move. Cantaro could not verify the outcome.", 409);
    }

    private static Task DeletePlaylistItemCoreAsync(
        Google.Apis.YouTube.v3.YouTubeService service, string itemId, CancellationToken cancellationToken)
        => YouTubeApiErrors.ExecuteAsync(service.PlaylistItems.Delete(itemId), cancellationToken);

    private sealed class YouTubeWriteSession(YouTubeService owner, ConnectedServiceAccount account,
        (Google.Apis.YouTube.v3.YouTubeService Client, DateTimeOffset? ExpiresAt) authorization)
        : IYouTubePlaylistWriteSession
    {
        private (Google.Apis.YouTube.v3.YouTubeService Client, DateTimeOffset? ExpiresAt) _authorization = authorization;

        public async Task<string> InsertPlaylistItemAsync(
            string playlistId, string videoId, long? position, CancellationToken cancellationToken)
        {
            var service = await GetClientForMutationAsync(cancellationToken);
            return await InsertPlaylistItemCoreAsync(service, playlistId, videoId, position, cancellationToken);
        }

        public async Task MovePlaylistItemAsync(
            string playlistId, YouTubeWritablePlaylistItem item, long position, CancellationToken cancellationToken)
        {
            var service = await GetClientForMutationAsync(cancellationToken);
            await MovePlaylistItemCoreAsync(service, playlistId, item, position, cancellationToken);
        }

        public async Task DeletePlaylistItemAsync(string itemId, CancellationToken cancellationToken)
        {
            var service = await GetClientForMutationAsync(cancellationToken);
            await DeletePlaylistItemCoreAsync(service, itemId, cancellationToken);
        }

        private async Task<Google.Apis.YouTube.v3.YouTubeService> GetClientForMutationAsync(
            CancellationToken cancellationToken)
        {
            await ValidateAccountAsync(cancellationToken);
            if (_authorization.ExpiresAt is { } expiresAt && !IsAccessTokenFresh(expiresAt, owner._timeProvider.GetUtcNow()))
            {
                var replacement = await owner.CreateYouTubeServiceWithExpiryAsync(account, cancellationToken,
                    disableAutomaticRetries: true, allowCredentialReload: false);
                _authorization.Client.Dispose();
                _authorization = replacement;
                await ValidateAccountAsync(cancellationToken);
            }

            return _authorization.Client;
        }

        private async Task ValidateAccountAsync(CancellationToken cancellationToken)
        {
            var isCurrent = await owner._dbContext.ConnectedServiceAccounts.AnyAsync(current =>
                current.Id == account.Id && current.UserId == account.UserId && current.Service == ServiceName
                && current.ExternalAccountId == account.ExternalAccountId && current.TokenVersion == account.TokenVersion
                && current.ConnectionState == "connected" && current.Scopes == account.Scopes
                && !string.IsNullOrWhiteSpace(current.EncryptedRefreshToken), cancellationToken);
            if (!isCurrent)
                // Earlier requests may have succeeded. Keep the pending write receipt for recovery.
                throw new PlatformApiException("youtube_credentials_changed", "YouTube credentials changed. Retry the sync.", 503);
        }

        public ValueTask DisposeAsync()
        {
            _authorization.Client.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// Exchanges authorization code for tokens and saves the connected account
    /// </summary>
    public async Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(
        int userId,
        string authorizationCode,
        string redirectUri)
    {
        var clientId = _configuration["YouTube:ClientId"]
            ?? throw new InvalidOperationException("YouTube:ClientId is not configured");
        var clientSecret = _configuration["YouTube:ClientSecret"]
            ?? throw new InvalidOperationException("YouTube:ClientSecret is not configured");

        using var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = clientId,
                ClientSecret = clientSecret
            },
            HttpClientFactory = _httpClientFactory
        });

        var tokenResponse = await flow.ExchangeCodeForTokenAsync(
            userId.ToString(),
            authorizationCode,
            redirectUri,
            CancellationToken.None);

        // Get user info from Google
        var credential = new UserCredential(flow, userId.ToString(), tokenResponse);
        using var youtubeService = new Google.Apis.YouTube.v3.YouTubeService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "Cantaro",
            HttpClientFactory = _httpClientFactory
        });

        // Get the authenticated user's channel
        var channelRequest = youtubeService.Channels.List("snippet");
        channelRequest.Mine = true;
        var channelResponse = await channelRequest.ExecuteAsync();
        var channel = channelResponse.Items?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(channel?.Id))
        {
            throw new PlatformApiException("youtube_channel_missing_id",
                "YouTube did not return a stable channel ID. No playlist links were changed.",
                StatusCodes.Status502BadGateway);
        }

        var displayName = channel.Snippet?.Title ?? "Unknown";

        // Check if account already exists
        var existingAccount = await _dbContext.ConnectedServiceAccounts
            .FirstOrDefaultAsync(a => a.UserId == userId && a.Service == ServiceName);

        if (existingAccount != null)
        {
            if (string.IsNullOrWhiteSpace(tokenResponse.RefreshToken)
                && (existingAccount.ConnectionState != "connected"
                    || string.IsNullOrWhiteSpace(existingAccount.EncryptedRefreshToken)
                    || !string.Equals(existingAccount.ExternalAccountId, channel.Id, StringComparison.Ordinal)))
            {
                throw new PlatformApiException("youtube_refresh_token_missing",
                    "YouTube did not provide a refresh token. Reconnect YouTube with account access before syncing.",
                    StatusCodes.Status409Conflict);
            }

            existingAccount.ExternalAccountId = channel.Id;
            existingAccount.DisplayName = displayName;
            // Only update refresh token if we received a new one
            if (!string.IsNullOrWhiteSpace(tokenResponse.RefreshToken))
            {
                existingAccount.EncryptedRefreshToken = _tokenEncryption.Encrypt(tokenResponse.RefreshToken);
                _logger.LogInformation("Updated refresh token for YouTube account of user {UserId}", userId);
            }
            else
            {
                _logger.LogDebug("No new refresh token received for user {UserId}, keeping existing token", userId);
            }
            existingAccount.Scopes = tokenResponse.Scope;
            existingAccount.TokenExpiresAt = tokenResponse.IssuedUtc.AddSeconds(tokenResponse.ExpiresInSeconds ?? 3600);
            existingAccount.ConnectionState = "connected";
            existingAccount.ReconnectRequiredAt = null;
            existingAccount.ReconnectReason = null;
            var expectedVersion = existingAccount.TokenVersion;
            existingAccount.UpdatedAt = DateTime.UtcNow;
            var oldBindings = _dbContext.ServicePlaylistMappings.Where(mapping => mapping.UserId == userId
                && mapping.Service == ServiceName && mapping.ConnectedServiceAccountId == existingAccount.Id
                && mapping.ExternalAccountId != channel.Id);
            var accountQuery = _dbContext.ConnectedServiceAccounts.Where(item => item.Id == existingAccount.Id
                && (!string.IsNullOrWhiteSpace(tokenResponse.RefreshToken)
                    || (item.TokenVersion == expectedVersion && item.ConnectionState == "connected")));
            var updated = await PlaylistSourceRetirement.SaveAsync(_dbContext, oldBindings, CancellationToken.None,
                () => accountQuery.ExecuteUpdateAsync(set => set
                    .SetProperty(item => item.ExternalAccountId, existingAccount.ExternalAccountId)
                    .SetProperty(item => item.DisplayName, existingAccount.DisplayName)
                    .SetProperty(item => item.EncryptedRefreshToken, existingAccount.EncryptedRefreshToken)
                    .SetProperty(item => item.Scopes, existingAccount.Scopes)
                    .SetProperty(item => item.TokenExpiresAt, existingAccount.TokenExpiresAt)
                    .SetProperty(item => item.ConnectionState, "connected")
                    .SetProperty(item => item.ReconnectRequiredAt, (DateTime?)null)
                    .SetProperty(item => item.ReconnectReason, (string?)null)
                    .SetProperty(item => item.TokenVersion, item => item.TokenVersion + 1)
                    .SetProperty(item => item.UpdatedAt, existingAccount.UpdatedAt)));
            if (updated != 1)
                throw new PlatformReconnectRequiredException("YouTube did not provide a replacement refresh token. Reconnect YouTube to continue.");
            await _dbContext.Entry(existingAccount).ReloadAsync();
        }
        else
        {
            // For new accounts, refresh token is required for background sync
            if (string.IsNullOrWhiteSpace(tokenResponse.RefreshToken))
            {
                throw new InvalidOperationException("No refresh token received from Google. User may need to revoke access at https://myaccount.google.com/permissions and reconnect.");
            }

            existingAccount = new ConnectedServiceAccount
            {
                UserId = userId,
                Service = ServiceName,
                ExternalAccountId = channel.Id,
                DisplayName = displayName,
                EncryptedRefreshToken = _tokenEncryption.Encrypt(tokenResponse.RefreshToken),
                Scopes = tokenResponse.Scope,
                TokenExpiresAt = tokenResponse.IssuedUtc.AddSeconds(tokenResponse.ExpiresInSeconds ?? 3600),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _dbContext.ConnectedServiceAccounts.Add(existingAccount);
        }

        await _dbContext.SaveChangesAsync();
        await RestoreMappingsForConnectedAccountAsync(existingAccount);
        return existingAccount;
    }

    private async Task RestoreMappingsForConnectedAccountAsync(ConnectedServiceAccount account)
    {
        var mappings = await _dbContext.ServicePlaylistMappings
            .Where(mapping => mapping.ConnectedServiceAccountId == account.Id
                && mapping.UserId == account.UserId && mapping.Service == ServiceName)
            .ToListAsync();
        foreach (var mapping in mappings)
        {
            if (!string.Equals(mapping.ExternalAccountId, account.ExternalAccountId, StringComparison.Ordinal))
            {
                if (mapping.State is "active" or "paused")
                {
                    mapping.State = "paused";
                    mapping.LastError = "account_changed";
                    mapping.NextAttemptAt = null;
                }
            }
            else if (mapping.State == "paused" && mapping.LastError is "account_disconnected" or "account_changed")
            {
                mapping.State = "active";
                mapping.LastError = null;
            }
        }

        await _dbContext.SaveChangesAsync();
    }

    /// <summary>
    /// Gets the connected YouTube account for a user, or null if not connected
    /// </summary>
    public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId)
        => GetConnectedAccountAsync(userId, CancellationToken.None);

    private Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId, CancellationToken cancellationToken)
        => _dbContext.ConnectedServiceAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.UserId == userId && a.Service == ServiceName, cancellationToken);

    private async Task<ConnectedServiceAccount> RequireAccountAsync(
        PlatformAccountContext accountContext,
        CancellationToken cancellationToken)
    {
        return await _dbContext.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(
                account => account.Id == accountContext.ConnectedServiceAccountId
                    && account.UserId == accountContext.UserId
                    && account.Service == ServiceName
                    && (accountContext.ExpectedExternalAccountId == null
                        || account.ExternalAccountId == accountContext.ExpectedExternalAccountId),
                cancellationToken)
            ?? throw new InvalidOperationException("The selected YouTube account has changed or is no longer connected.");
    }

    /// <summary>
    /// Disconnects a YouTube account for a user
    /// </summary>
    public async Task DisconnectAsync(int userId)
    {
        var account = await _dbContext.ConnectedServiceAccounts
            .FirstOrDefaultAsync(a => a.UserId == userId && a.Service == ServiceName);

        if (account != null)
        {
            // Revoke the token with Google before deleting locally
            if (!string.IsNullOrEmpty(account.EncryptedRefreshToken))
            {
                try
                {
                    var refreshToken = _tokenEncryption.Decrypt(account.EncryptedRefreshToken);
                    using var response = await RevocationClient.PostAsync($"https://oauth2.googleapis.com/revoke?token={Uri.EscapeDataString(refreshToken)}", null);
                    _logger.LogInformation("Revoked YouTube token for user {UserId}", userId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to revoke YouTube token for user {UserId}", userId);
                    // Continue with local deletion even if revocation fails
                }
            }

            var accountMappings = _dbContext.ServicePlaylistMappings
                .Where(mapping => mapping.ConnectedServiceAccountId == account.Id
                    && mapping.UserId == userId && mapping.Service == ServiceName);
            var mappings = await accountMappings.ToListAsync();
            foreach (var mapping in mappings.Where(mapping => mapping.State == "active"))
            {
                mapping.State = "paused";
                mapping.LastError = "account_disconnected";
                mapping.NextAttemptAt = null;
            }

            account.EncryptedAccessToken = null;
            account.EncryptedRefreshToken = null;
            account.TokenExpiresAt = null;
            account.RefreshTokenExpiresAt = null;
            account.Scopes = null;
            account.TokenVersion++;
            account.TokenRefreshLeaseId = null;
            account.TokenRefreshLeaseExpiresAt = null;
            account.ConnectionState = "disconnected";
            account.ReconnectRequiredAt = null;
            account.ReconnectReason = null;
            account.UpdatedAt = DateTime.UtcNow;
            await PlaylistSourceRetirement.SaveAsync(_dbContext, accountMappings, CancellationToken.None);
        }
    }

    /// <summary>
    /// Gets the user's YouTube playlists
    /// </summary>
    public async Task<List<YouTubePlaylistDto>> GetPlaylistsAsync(int userId)
    {
        var account = await GetConnectedAccountAsync(userId)
            ?? throw new InvalidOperationException("YouTube account not connected");
        return await GetPlaylistsAsync(
            new PlatformAccountContext(userId, account.Id),
            CancellationToken.None);
    }

    public async Task<List<YouTubePlaylistDto>> GetPlaylistsAsync(
        PlatformAccountContext accountContext,
        CancellationToken cancellationToken)
    {
        var account = await RequireAccountAsync(accountContext, cancellationToken);
        var userId = accountContext.UserId;

        using var youtubeService = await CreateYouTubeServiceAsync(account, cancellationToken);
        var playlists = new List<YouTubePlaylistDto>();
        string? nextPageToken = null;
        const int maxPages = 20; // Limit to ~1000 playlists to prevent runaway requests
        int pageCount = 0;

        do
        {
            if (++pageCount > maxPages)
            {
                _logger.LogWarning("Hit max page limit ({MaxPages}) fetching playlists for user {UserId}", maxPages, userId);
                break;
            }

            var request = youtubeService.Playlists.List("snippet,contentDetails");
            request.Mine = true;
            request.MaxResults = 50;
            request.PageToken = nextPageToken;

            var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);

            if (response.Items != null)
            {
                foreach (var playlist in response.Items)
                {
                    if (playlist == null)
                    {
                        _logger.LogWarning("Encountered null playlist item for user {UserId}", userId);
                        continue;
                    }

                    if (playlist.Snippet == null)
                    {
                        _logger.LogWarning("Encountered playlist with null snippet for user {UserId}, playlist ID {PlaylistId}", userId, playlist.Id);
                        continue;
                    }

                    playlists.Add(new YouTubePlaylistDto
                    {
                        Id = playlist.Id,
                        Title = playlist.Snippet.Title,
                        Description = playlist.Snippet.Description,
                        ThumbnailUrl = playlist.Snippet.Thumbnails?.Medium?.Url
                            ?? playlist.Snippet.Thumbnails?.Default__?.Url,
                        ItemCount = (int)(playlist.ContentDetails?.ItemCount ?? 0),
                        PublishedAt = ParsePublishedAtRaw(playlist.Snippet?.PublishedAtRaw)
                    });
                }
            }

            nextPageToken = response.NextPageToken;
        } while (!string.IsNullOrEmpty(nextPageToken));

        return playlists;
    }

    /// <summary>
    /// Gets items in a YouTube playlist
    /// </summary>
    public Task<List<YouTubePlaylistItemDto>> GetPlaylistItemsAsync(int userId, string playlistId)
        => GetPlaylistItemsAsync(userId, playlistId, CancellationToken.None);

    public async Task<List<YouTubePlaylistItemDto>> GetPlaylistItemsAsync(
        int userId,
        string playlistId,
        CancellationToken cancellationToken)
    {
        var account = await GetConnectedAccountAsync(userId, cancellationToken)
            ?? throw new InvalidOperationException("YouTube account not connected");
        return await GetPlaylistItemsAsync(
            new PlatformAccountContext(userId, account.Id),
            playlistId,
            cancellationToken);
    }

    public async Task<List<YouTubePlaylistItemDto>> GetPlaylistItemsAsync(
        PlatformAccountContext accountContext,
        string playlistId,
        CancellationToken cancellationToken)
    {
        var account = await RequireAccountAsync(accountContext, cancellationToken);
        var userId = accountContext.UserId;

        using var youtubeService = await CreateYouTubeServiceAsync(account, cancellationToken);
        var items = new List<YouTubePlaylistItemDto>();
        string? nextPageToken = null;
        const int maxPages = 40; // Limit to ~2000 items to prevent runaway requests
        int pageCount = 0;

        do
        {
            if (++pageCount > maxPages)
            {
                _logger.LogWarning("Hit max page limit ({MaxPages}) fetching playlist items for user {UserId}, playlist {PlaylistId}", maxPages, userId, playlistId);
                break;
            }

            var request = youtubeService.PlaylistItems.List("snippet,contentDetails,status");
            request.PlaylistId = playlistId;
            request.MaxResults = 50;
            request.PageToken = nextPageToken;

            var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken, playlistRequest: true);

            if (response.Items != null)
            {
                var videoIds = response.Items
                    .Select(item => item?.ContentDetails?.VideoId)
                    .Where(videoId => !string.IsNullOrWhiteSpace(videoId))
                    .Cast<string>()
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                var availableVideos = await GetAvailableVideosAsync(youtubeService, videoIds, cancellationToken);

                foreach (var item in response.Items)
                {
                    var mapping = MapAvailablePlaylistItem(item, availableVideos);
                    if (mapping.Item == null)
                    {
                        _logger.LogInformation(
                            "Skipping YouTube playlist item at position {Position} in playlist {PlaylistId}: {Reason}",
                            mapping.ProviderPosition,
                            playlistId,
                            mapping.SkipReason);
                        continue;
                    }

                    items.Add(mapping.Item);
                }
            }

            nextPageToken = response.NextPageToken;
        } while (!string.IsNullOrEmpty(nextPageToken));

        return CompactPlaylistPositions(items);
    }

    internal static List<YouTubePlaylistItemDto> CompactPlaylistPositions(
        IEnumerable<YouTubePlaylistItemDto> items)
    {
        var orderedItems = items.OrderBy(item => item.Position).ToList();
        for (var index = 0; index < orderedItems.Count; index++)
        {
            orderedItems[index].Position = index;
        }

        return orderedItems;
    }

    internal static YouTubePlaylistItemMappingResult MapAvailablePlaylistItem(
        PlaylistItem? item,
        IReadOnlyDictionary<string, AvailableVideoMetadata> availableVideos)
    {
        if (item?.Snippet == null)
        {
            return new(null, item == null ? "missing_item" : "missing_snippet", null);
        }

        var position = item.Snippet.Position;
        if (string.IsNullOrWhiteSpace(item.ContentDetails?.VideoId))
        {
            return new(null, "missing_video_id", position);
        }

        if (string.Equals(item.Status?.PrivacyStatus, "private", StringComparison.OrdinalIgnoreCase))
        {
            return new(null, "private", position);
        }

        var videoId = item.ContentDetails.VideoId;
        if (!availableVideos.TryGetValue(videoId, out var video))
        {
            return new(null, "provider_unavailable", position);
        }

        return new(
            new YouTubePlaylistItemDto
            {
                VideoId = videoId,
                Title = item.Snippet.Title,
                Description = video.Description,
                ThumbnailUrl = item.Snippet.Thumbnails?.Medium?.Url
                    ?? item.Snippet.Thumbnails?.Default__?.Url,
                ChannelTitle = item.Snippet.VideoOwnerChannelTitle,
                Position = (int)(position ?? 0),
                PublishedAt = ParsePublishedAtRaw(item.Snippet.PublishedAtRaw),
                DurationSeconds = video.DurationSeconds
            },
            null,
            position);
    }

    private async Task<Dictionary<string, AvailableVideoMetadata>> GetAvailableVideosAsync(
        Google.Apis.YouTube.v3.YouTubeService youtubeService,
        IReadOnlyCollection<string> videoIds, CancellationToken cancellationToken)
    {
        if (videoIds.Count == 0)
        {
            return [];
        }

        var request = youtubeService.Videos.List("snippet,contentDetails,topicDetails,status");
        request.Id = string.Join(",", videoIds);
        request.MaxResults = videoIds.Count;

        var response = await YouTubeApiErrors.ExecuteAsync(request, cancellationToken);
        var availableVideos = new Dictionary<string, AvailableVideoMetadata>(StringComparer.Ordinal);

        if (response.Items == null)
        {
            return availableVideos;
        }

        foreach (var video in response.Items)
        {
            if (string.IsNullOrWhiteSpace(video.Id)
                || string.Equals(video.Status?.PrivacyStatus, "private", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int? durationSeconds = null;
            if (!string.IsNullOrWhiteSpace(video.ContentDetails?.Duration))
            {
                try
                {
                    var duration = XmlConvert.ToTimeSpan(video.ContentDetails.Duration);
                    durationSeconds = (int)Math.Round(duration.TotalSeconds, MidpointRounding.AwayFromZero);
                }
                catch (FormatException ex)
                {
                    _logger.LogWarning(ex, "Failed to parse YouTube duration '{Duration}' for video {VideoId}", video.ContentDetails.Duration, video.Id);
                }
            }

            availableVideos[video.Id] = new AvailableVideoMetadata(
                durationSeconds, video.Snippet?.Description);
        }

        return availableVideos;
    }

    internal sealed record AvailableVideoMetadata(int? DurationSeconds, string? Description);

    internal async Task<Google.Apis.YouTube.v3.YouTubeService> CreateYouTubeServiceAsync(
        ConnectedServiceAccount account, CancellationToken cancellationToken = default,
        bool disableAutomaticRetries = false, bool allowCredentialReload = true)
        => (await CreateYouTubeServiceWithExpiryAsync(account, cancellationToken, disableAutomaticRetries,
            allowCredentialReload)).Client;

    private async Task<(Google.Apis.YouTube.v3.YouTubeService Client, DateTimeOffset? ExpiresAt)> CreateYouTubeServiceWithExpiryAsync(
        ConnectedServiceAccount account, CancellationToken cancellationToken,
        bool disableAutomaticRetries, bool allowCredentialReload)
    {
        if (_cachedAccessToken is { } cached && (cached.Account != AccessTokenAccount.From(account)
            || account.ConnectionState != "connected"))
            _cachedAccessToken = null;
        ProviderReconnectState.RequireUsable(account);
        var expectedExternalId = account.ExternalAccountId;
        try
        {
            return await CreateAuthorizedServiceAsync(account, cancellationToken, disableAutomaticRetries, allowCredentialReload);
        }
        catch (TokenResponseException ex) when (ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests)
        {
            throw new PlatformApiException("youtube_rate_limited", "YouTube is limiting authentication requests. Retry synchronization later.",
                429, TimeSpan.FromMinutes(1), ex);
        }
        catch (TokenResponseException ex) when (ex.Error?.Error is "temporarily_unavailable" or "server_error"
            || (int?)ex.StatusCode is 408 or >= 500)
        {
            throw YouTubeApiErrors.Unavailable(ex);
        }
        catch (HttpRequestException ex)
        {
            throw YouTubeApiErrors.Unavailable(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && ex is TaskCanceledException)
        {
            throw YouTubeApiErrors.Unavailable(ex);
        }
        catch (TokenResponseException ex) when (ex.Error?.Error == "invalid_grant")
        {
            if (await ProviderReconnectState.MarkAsync(_dbContext, account, "refresh_token_invalid", cancellationToken))
                throw new PlatformReconnectRequiredException("Reconnect YouTube to continue.", ex);
            account = await ReloadConnectedAccountAsync(account, expectedExternalId, cancellationToken);
            if (!allowCredentialReload)
                throw new PlatformApiException("youtube_credentials_changed", "YouTube credentials changed. Retry the sync.", 503);
            return await CreateYouTubeServiceWithExpiryAsync(account, cancellationToken, disableAutomaticRetries,
                allowCredentialReload: false);
        }
    }

    private async Task<ConnectedServiceAccount> ReloadConnectedAccountAsync(
        ConnectedServiceAccount account, string expectedExternalId, CancellationToken ct)
    {
        var reloaded = await _dbContext.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == account.Id && row.UserId == account.UserId && row.Service == ServiceName, ct);
        if (reloaded is null || reloaded.ConnectionState == "disconnected")
            throw new PlatformApiException("account_not_connected",
                "The connected YouTube account is no longer connected.", 409);
        if (reloaded.ExternalAccountId != expectedExternalId)
            throw new PlatformApiException("platform_account_changed",
                "The connected YouTube account changed. Retry from the current account.", 409);
        return reloaded;
    }

    private async Task<(Google.Apis.YouTube.v3.YouTubeService Client, DateTimeOffset? ExpiresAt)> CreateAuthorizedServiceAsync(
        ConnectedServiceAccount account, CancellationToken cancellationToken, bool disableAutomaticRetries, bool allowCredentialReload)
    {
        if (_serviceFactory is not null) return (await _serviceFactory(account, cancellationToken), null);
        if (string.IsNullOrEmpty(account.EncryptedRefreshToken)
            || account.RefreshTokenExpiresAt <= _timeProvider.GetUtcNow().UtcDateTime)
        {
            _cachedAccessToken = null;
            var expectedExternalId = account.ExternalAccountId;
            if (await ProviderReconnectState.MarkAsync(_dbContext, account, "refresh_token_missing", cancellationToken))
                throw new PlatformReconnectRequiredException("Reconnect YouTube to continue.");
            account = await ReloadConnectedAccountAsync(account, expectedExternalId, cancellationToken);
            if (!allowCredentialReload)
                throw new PlatformApiException("youtube_credentials_changed", "YouTube credentials changed. Retry the sync.", 503);
            return await CreateYouTubeServiceWithExpiryAsync(account, cancellationToken, disableAutomaticRetries,
                allowCredentialReload: false);
        }
        var accessToken = await GetAccessTokenAsync(account, cancellationToken);
        var initializer = new BaseClientService.Initializer
        {
            HttpClientInitializer = GoogleCredential.FromAccessToken(accessToken.Value),
            ApplicationName = "Cantaro",
            // An insert can succeed before its response is lost. The next job attempt
            // rereads the playlist; an SDK retry here could create a duplicate video.
            DefaultExponentialBackOffPolicy = disableAutomaticRetries
                ? Google.Apis.Http.ExponentialBackOffPolicy.None
                : Google.Apis.Http.ExponentialBackOffPolicy.UnsuccessfulResponse503
        };
        initializer.HttpClientFactory = _httpClientFactory;
        var service = new Google.Apis.YouTube.v3.YouTubeService(initializer);
        service.HttpClient.MessageHandler.AddUnsuccessfulResponseHandler(new AccessRejectionHandler(
            ct =>
            {
                if (ReferenceEquals(_cachedAccessToken, accessToken)) _cachedAccessToken = null;
                return ProviderReconnectState.MarkOrAlreadyRequiredAsync(_dbContext, account, "access_token_rejected", ct);
            }));
        return (service, accessToken.ExpiresAt);
    }

    private static bool IsAccessTokenFresh(DateTimeOffset expiresAt, DateTimeOffset now)
        => expiresAt > now.AddMinutes(1);

    private async Task<CachedAccessToken> GetAccessTokenAsync(ConnectedServiceAccount account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        var identity = AccessTokenAccount.From(account);
        if (_cachedAccessToken is { } cached && cached.Account == identity && IsAccessTokenFresh(cached.ExpiresAt, now))
            return cached;

        _cachedAccessToken = null;
        var initializer = new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets
            {
                ClientId = _configuration["YouTube:ClientId"]
                    ?? throw new InvalidOperationException("YouTube:ClientId is not configured"),
                ClientSecret = _configuration["YouTube:ClientSecret"]
                    ?? throw new InvalidOperationException("YouTube:ClientSecret is not configured")
            }
        };
        initializer.HttpClientFactory = _httpClientFactory;
        using var flow = new GoogleAuthorizationCodeFlow(initializer);
        var token = await flow.RefreshTokenAsync(account.Id.ToString(CultureInfo.InvariantCulture),
            _tokenEncryption.Decrypt(account.EncryptedRefreshToken!), cancellationToken);
        if (string.IsNullOrWhiteSpace(token.AccessToken))
            throw new PlatformApiException("youtube_unavailable", "YouTube did not return an access token. Retry synchronization later.", 503);

        var expiresAt = now.AddSeconds(Math.Clamp(token.ExpiresInSeconds ?? 0, 0, 3600));
        return _cachedAccessToken = new(identity, token.AccessToken, expiresAt);
    }

    private sealed record CachedAccessToken(AccessTokenAccount Account, string Value, DateTimeOffset ExpiresAt);

    private readonly record struct AccessTokenAccount(int UserId, int AccountId, string ExternalAccountId, long Version)
    {
        public static AccessTokenAccount From(ConnectedServiceAccount account)
            => new(account.UserId, account.Id, account.ExternalAccountId, account.TokenVersion);
    }

    internal sealed class AccessRejectionHandler(Func<CancellationToken, Task<bool>> markRejected)
        : Google.Apis.Http.IHttpUnsuccessfulResponseHandler
    {
        private readonly object _rejectionLock = new();
        private Task<bool>? _rejection;

        public async Task<bool> HandleResponseAsync(Google.Apis.Http.HandleUnsuccessfulResponseArgs args)
        {
            if (args.Response.StatusCode != System.Net.HttpStatusCode.Unauthorized)
                return false;

            Task<bool> rejection;
            // Concurrent video responses share one reconnect check for this access token.
            lock (_rejectionLock)
                rejection = _rejection ??= markRejected(args.CancellationToken);

            if (await rejection)
                throw new PlatformReconnectRequiredException("Reconnect YouTube to continue.",
                    new HttpRequestException("YouTube rejected the request as unauthorized.", null, args.Response.StatusCode));
            return false;
        }
    }

}
