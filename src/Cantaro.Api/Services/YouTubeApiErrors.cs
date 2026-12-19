using Google;
using Google.Apis.Requests;

namespace Cantaro.Api.Services;

internal static class YouTubeApiErrors
{
    internal static async Task<T> ExecuteAsync<T>(
        IClientServiceRequest<T> request, CancellationToken cancellationToken, bool playlistRequest = false)
    {
        try
        {
            return await request.ExecuteAsync(cancellationToken);
        }
        catch (GoogleApiException ex)
        {
            throw Classify(ex, playlistRequest);
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw Unavailable(ex);
        }
    }

    internal static PlatformApiException Classify(GoogleApiException ex, bool playlistRequest = false)
    {
        var status = (int)ex.HttpStatusCode;
        var dailyQuota = HasReason(ex, "quotaExceeded", "dailyLimitExceeded", "dailyLimitExceededUnreg");
        if (dailyQuota || status == 429 || HasReason(ex, "userRateLimitExceeded", "rateLimitExceeded", "servingLimitExceeded"))
            return new("youtube_rate_limited", "YouTube's API quota is exhausted. Retry synchronization later.",
                429, dailyQuota ? UntilQuotaReset(DateTimeOffset.UtcNow) : TimeSpan.FromMinutes(1), ex);
        if (status is 0 or 408 || status >= 500 || HasReason(ex, "backendError", "internalError"))
            return Unavailable(ex);
        if (HasReason(ex, "playlistItemNotFound", "itemNotFound", "videoNotFound", "channelNotFound"))
            return ItemMissing(ex);
        if (HasReason(ex, "playlistNotFound") || (status == 404 && playlistRequest))
            return Missing(ex);
        if (status == 404)
            return ItemMissing(ex);
        if (HasReason(ex, "manualSortRequired"))
            return new("youtube_manual_sort_required", "Set the YouTube playlist order to Manual, then retry synchronization.",
                422, innerException: ex);
        if (status is 401 or 403)
            return new("destination_unavailable", "Reconnect YouTube and confirm that the selected playlist is still yours.",
                status, innerException: ex);
        return new("youtube_playlist_rejected", "YouTube rejected the request. Check the playlist and video permissions.",
            status is >= 400 and < 500 ? status : 422, innerException: ex);
    }

    internal static PlatformApiException Missing(Exception? ex = null) => new(
        "youtube_playlist_unavailable", "YouTube could not find the requested playlist or item.", 404, innerException: ex);

    internal static PlatformApiException Unavailable(Exception ex) => new(
        "youtube_unavailable", "YouTube is temporarily unavailable. Retry synchronization later.", 503, innerException: ex);

    private static PlatformApiException ItemMissing(Exception ex) => new(
        "youtube_item_unavailable", "YouTube could not find a requested video or playlist item.", 422, innerException: ex);

    internal static TimeSpan UntilQuotaReset(DateTimeOffset now)
    {
        var pacificTime = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var midnight = TimeZoneInfo.ConvertTime(now, pacificTime).Date.AddDays(1);
        return TimeZoneInfo.ConvertTimeToUtc(midnight, pacificTime) - now;
    }

    private static bool HasReason(GoogleApiException ex, params string[] reasons)
        => reasons.Any(reason => ex.Error?.Errors?.Any(error => error.Reason == reason) == true
            || ex.Message.Contains(reason, StringComparison.OrdinalIgnoreCase));
}
