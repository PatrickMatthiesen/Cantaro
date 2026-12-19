using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services.Spotify;

public sealed class SpotifyPlaylistWriter(
    ApplicationDbContext dbContext,
    SpotifyApiClient apiClient,
    SpotifyTokenManager tokenManager) : ISpotifyPlaylistBatchWriter
{
    private const int WriteBatchSize = 100;

    public string PlatformId => SpotifyService.ServiceName;

    public Task ValidateCreationAsync(
        PlatformAccountContext account, CancellationToken cancellationToken)
        => WithAuthorizedRetryAsync(
            account,
            ValidateCreationAccessAsync,
            cancellationToken);

    public async Task<string> CreatePlaylistAsync(
        PlatformAccountContext account, string name, CancellationToken cancellationToken)
    {
        string accessToken = string.Empty;
        SpotifyProfileResponse profile = null!;
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            await WithAuthorizedRetryAsync(
                account,
                async (tokenValue, connectedAccount, ct) =>
                {
                    RequirePrivateWriteScope(connectedAccount);
                    var fetchedProfile = await apiClient.GetProfileAsync(tokenValue, ct);
                    if (!string.Equals(fetchedProfile.AccountId ?? fetchedProfile.Id, connectedAccount.ExternalAccountId, StringComparison.Ordinal))
                        throw new PlatformApiException("spotify_account_changed",
                            "The connected Spotify account changed. Reconnect Spotify before creating a playlist.", 409);
                    accessToken = tokenValue;
                    profile = fetchedProfile;
                },
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (ArgumentException ex)
        {
            throw new PlatformApiException("spotify_playlist_creation_rejected",
                "The Cantaro playlist needs a name before Spotify can create it.",
                400, innerException: ex);
        }
        catch (PlatformApiException ex)
        {
            // No create request has been sent, so orchestration may release its reservation.
            throw CreationRejected(ex);
        }
        catch (HttpRequestException ex)
        {
            throw CreationRejected(new PlatformApiException("spotify_unavailable",
                "Spotify is unavailable. Retry synchronization later.",
                StatusCodes.Status503ServiceUnavailable, innerException: ex));
        }
        catch (OperationCanceledException ex)
        {
            throw CreationRejected(new PlatformApiException("spotify_creation_cancelled",
                "Spotify playlist creation was cancelled before the request was sent.",
                409, innerException: ex));
        }

        try
        {
            var created = await apiClient.CreateUnlistedPlaylistAsync(accessToken, name, cancellationToken);
            if (string.IsNullOrWhiteSpace(created.Id)
                || created.Id.Length > 100
                || !created.Id.All(char.IsLetterOrDigit)
                || string.IsNullOrWhiteSpace(profile.Id)
                || !string.Equals(created.OwnerId, profile.Id, StringComparison.Ordinal))
            {
                throw CreationOutcomeUnknown();
            }

            // Spotify's public flag describes profile publication, not access privacy.
            // A differing flag must not discard the ID of a successfully created copy.
            return created.Id;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw CreationOutcomeUnknown(ex);
        }
        catch (HttpRequestException ex)
        {
            throw CreationOutcomeUnknown(ex);
        }
        catch (PlatformApiException ex) when (ex.StatusCode >= 500 || ex.StatusCode == 408)
        {
            throw CreationOutcomeUnknown(ex);
        }
        catch (PlatformApiException ex) when (ex.Code != "spotify_playlist_creation_unknown"
            && ex.StatusCode is >= 400 and < 500)
        {
            throw CreationRejected(ex);
        }
    }

    public Task ValidateDestinationAsync(
        PlatformAccountContext account,
        string playlistId,
        CancellationToken cancellationToken)
        => WithAuthorizedRetryAsync(
            account,
            (accessToken, connectedAccount, ct) => ValidateMetadataAsync(
                accessToken, connectedAccount, playlistId, ct),
            cancellationToken);

    public Task ReconcileAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken)
        => ReconcileCoreAsync(account, playlistId, trackIds, expected, null, null, cancellationToken);

    Task ISpotifyPlaylistBatchWriter.ReconcileBatchesAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        int? resumeOffset,
        Func<int, string, Task> checkpoint,
        CancellationToken cancellationToken)
        => ReconcileCoreAsync(account, playlistId, trackIds, expected, resumeOffset, checkpoint, cancellationToken);

    private Task ReconcileCoreAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        int? resumeOffset,
        Func<int, string, Task>? checkpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ValidateId(playlistId, "playlist");
        foreach (var trackId in trackIds)
        {
            ValidateId(trackId, "track");
        }

        var mutationStarted = false;
        return WithAuthorizedRetryAsync(
            account,
            async (accessToken, connectedAccount, ct) =>
            {
                var preflight = await ValidateMetadataAsync(accessToken, connectedAccount, playlistId, ct);
                // Spotify's snapshot ID identifies a playlist's ordered items.
                if (!expected.IsComplete || expected.Id != preflight.Id || expected.Name != preflight.Name
                    || string.IsNullOrWhiteSpace(expected.Revision) || expected.Revision != preflight.SnapshotId)
                    throw PlaylistWritePreflight.RemoteChanged();

                var currentIds = expected.Tracks.Select(item => item.ExternalId);
                if (resumeOffset is { } offset && (offset < 0 || offset > trackIds.Count
                    || expected.Tracks.Count != offset || expected.Tracks.Any(item => !item.IsAvailable)
                    || !currentIds.SequenceEqual(trackIds.Take(offset), StringComparer.Ordinal)))
                    throw PlaylistWritePreflight.RemoteChanged();

                if (currentIds.SequenceEqual(trackIds, StringComparer.Ordinal))
                {
                    return;
                }

                mutationStarted = true;
                var written = resumeOffset ?? 0;
                if (resumeOffset is null)
                {
                    var firstBatch = trackIds.Take(WriteBatchSize).ToArray();
                    var snapshot = await apiClient.ReplacePlaylistItemsAsync(accessToken, playlistId, firstBatch, ct);
                    written = firstBatch.Length;
                    if (checkpoint is not null) await checkpoint(written, snapshot);
                }
                foreach (var batch in trackIds.Skip(written).Chunk(WriteBatchSize))
                {
                    var snapshot = await apiClient.AddPlaylistItemsAsync(accessToken, playlistId, batch, ct);
                    written += batch.Length;
                    if (checkpoint is not null) await checkpoint(written, snapshot);
                }
            },
            cancellationToken,
            canRetry: () => !mutationStarted);
    }

    private async Task<SpotifyPlaylistResponse> ValidateMetadataAsync(
        string accessToken,
        ConnectedServiceAccount account,
        string playlistId,
        CancellationToken cancellationToken)
    {
        ValidateId(playlistId, "playlist");
        var profile = await apiClient.GetProfileAsync(accessToken, cancellationToken);
        var profileId = profile.AccountId ?? profile.Id;
        if (!string.Equals(profileId, account.ExternalAccountId, StringComparison.Ordinal))
        {
            throw new PlatformApiException(
                "spotify_account_changed",
                "The connected Spotify account changed. Reconnect Spotify before syncing playlists.",
                StatusCodes.Status409Conflict);
        }

        var playlist = await apiClient.GetPlaylistWriteMetadataAsync(
            accessToken,
            playlistId,
            cancellationToken);
        if ((string.IsNullOrWhiteSpace(profile.Id) || !string.Equals(playlist.Owner?.Id, profile.Id, StringComparison.Ordinal))
            && !playlist.IsCollaborative)
        {
            throw new PlatformApiException(
                "spotify_playlist_not_writable",
                "The linked Spotify playlist is no longer writable by the connected account.",
                StatusCodes.Status403Forbidden);
        }

        var requiredScope = playlist.IsPublic == true
            ? "playlist-modify-public"
            : "playlist-modify-private";
        var scopes = (account.Scopes ?? string.Empty)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains(requiredScope, StringComparer.Ordinal))
        {
            throw new PlatformApiException(
                "spotify_write_scope_required",
                $"Reconnect Spotify and grant {requiredScope} to sync this playlist from Cantaro.",
                StatusCodes.Status409Conflict);
        }

        return playlist;
    }

    private async Task ValidateCreationAccessAsync(
        string accessToken, ConnectedServiceAccount account, CancellationToken cancellationToken)
    {
        RequirePrivateWriteScope(account);
        var profile = await apiClient.GetProfileAsync(accessToken, cancellationToken);
        if (!string.Equals(profile.AccountId ?? profile.Id, account.ExternalAccountId, StringComparison.Ordinal))
        {
            throw new PlatformApiException(
                "spotify_account_changed",
                "The connected Spotify account changed. Reconnect Spotify before creating a playlist.",
                StatusCodes.Status409Conflict);
        }
    }

    private static void RequirePrivateWriteScope(ConnectedServiceAccount account)
    {
        var scopes = (account.Scopes ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!scopes.Contains("playlist-modify-private", StringComparer.Ordinal)
            || !scopes.Contains("playlist-read-private", StringComparer.Ordinal))
        {
            throw new PlatformApiException(
                "spotify_write_scope_required",
                "Reconnect Spotify to allow Cantaro to create and sync playlists.",
                StatusCodes.Status409Conflict);
        }
    }

    private static PlatformApiException CreationOutcomeUnknown(Exception? exception = null) => new(
        "spotify_playlist_creation_unknown",
        "Spotify may have created the playlist, but Cantaro did not receive its ID. Check Spotify before trying again.",
        StatusCodes.Status409Conflict,
        innerException: exception);

    private static PlatformApiException CreationRejected(PlatformApiException ex) => new(
        ex.Code == "spotify_quota_exceeded" ? ex.Code : "spotify_playlist_creation_rejected",
        ex.Message, ex.StatusCode, ex.RetryAfter, ex);

    private async Task WithAuthorizedRetryAsync(
        PlatformAccountContext context,
        Func<string, ConnectedServiceAccount, CancellationToken, Task> operation,
        CancellationToken cancellationToken,
        Func<bool>? canRetry = null)
    {
        var token = await tokenManager.GetFreshAccessTokenSnapshotAsync(context, false, cancellationToken);
        var account = await ReadActiveAccountAsync(context, token.Version, cancellationToken);
        try
        {
            await operation(token.Value, account, cancellationToken);
        }
        catch (PlatformApiException ex) when (ex.StatusCode == StatusCodes.Status401Unauthorized)
        {
            token = await tokenManager.GetFreshAccessTokenSnapshotAsync(context, true, cancellationToken);
            if (canRetry?.Invoke() == false) throw;
            account = await ReadActiveAccountAsync(context, token.Version, cancellationToken);
            try
            {
                // Retry authorization only during preflight.
                await operation(token.Value, account, cancellationToken);
            }
            catch (PlatformApiException retryException) when (
                retryException.StatusCode == StatusCodes.Status401Unauthorized)
            {
                var invalidated = await tokenManager.MarkReconnectRequiredAsync(
                    context,
                    token.Version,
                    "access_token_rejected",
                    cancellationToken);
                if (invalidated)
                {
                    throw new PlatformReconnectRequiredException(
                        "Spotify rejected the refreshed connection. Reconnect Spotify to continue.",
                        retryException);
                }
                if (canRetry?.Invoke() == false) throw;

                // A concurrent refresh or reconnection replaced the rejected token.
                // Give that generation one attempt after reading provider state again.
                var newest = await tokenManager.GetFreshAccessTokenSnapshotAsync(
                    context,
                    false,
                    cancellationToken);
                var latestAccount = await ReadActiveAccountAsync(context, newest.Version, cancellationToken);
                await operation(newest.Value, latestAccount, cancellationToken);
            }
        }
    }

    private async Task<ConnectedServiceAccount> ReadActiveAccountAsync(
        PlatformAccountContext context,
        long tokenVersion,
        CancellationToken cancellationToken)
    {
        var account = await dbContext.ConnectedServiceAccounts
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == context.ConnectedServiceAccountId
                && candidate.UserId == context.UserId
                && candidate.Service == SpotifyService.ServiceName,
                cancellationToken);
        if (account is null || account.ConnectionState != "connected")
        {
            throw new PlatformApiException(
                "spotify_not_connected",
                "The selected Spotify account is no longer connected. Reconnect Spotify to continue.",
                StatusCodes.Status409Conflict);
        }
        if (account.TokenVersion != tokenVersion
            || (context.ExpectedExternalAccountId is { } expectedAccountId
                && !string.Equals(account.ExternalAccountId, expectedAccountId, StringComparison.Ordinal)))
        {
            throw new PlatformApiException(
                "spotify_account_changed",
                "The destination account changed. Reconnect the original Spotify account before syncing.",
                StatusCodes.Status409Conflict);
        }
        return account;
    }

    private static void ValidateId(string? id, string kind)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 100 || !id.All(char.IsLetterOrDigit))
        {
            throw new PlatformApiException(
                "spotify_invalid_id",
                $"Invalid Spotify {kind} ID format.",
                StatusCodes.Status400BadRequest);
        }
    }
}
