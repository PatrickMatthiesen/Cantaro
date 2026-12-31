using System.Globalization;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services.Spotify;

public sealed class SpotifyPlaylistWriter(
    ApplicationDbContext dbContext,
    SpotifyApiClient apiClient,
    SpotifyTokenManager tokenManager) : ISpotifyPlaylistBatchWriter, IPlaylistInsertWriter, IPlaylistSlotWriter
{
    private const int WriteBatchSize = ISpotifyPlaylistBatchWriter.BatchSize;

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

    Task<string> IPlaylistAppendWriter.AppendAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> additions,
        PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSend)
        => AddCoreAsync(account, playlistId, additions, null, expected, cancellationToken, beforeSend);

    Task<string> IPlaylistInsertWriter.InsertAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> additions,
        int position,
        PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task> beforeSend)
    {
        ArgumentNullException.ThrowIfNull(beforeSend);
        return AddCoreAsync(account, playlistId, additions, position, expected, cancellationToken, beforeSend);
    }

    private async Task<string> AddCoreAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> additions,
        int? position,
        PlaylistRemoteSnapshot expected,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeSend)
    {
        ArgumentNullException.ThrowIfNull(additions);
        ArgumentNullException.ThrowIfNull(expected);
        ValidateId(playlistId, "playlist");
        if (additions.Count is < 1 or > WriteBatchSize)
            throw new ArgumentOutOfRangeException(nameof(additions), "Spotify additions require 1 to 100 tracks.");

        var batch = additions.ToArray();
        var additionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in batch)
        {
            ValidateId(id, "track");
            if (!additionIds.Add(id))
                throw new ArgumentException("Spotify addition track IDs must be distinct.", nameof(additions));
        }

        ValidatePinnedSnapshot(account, playlistId, expected);
        if (position is { } index)
        {
            if (index < 0 || index >= expected.Tracks.Count
                || expected.Tracks.Any(item => IsProtectedSlot(item) || !additionIds.Add(item.ExternalId)))
                throw PlaylistWritePreflight.RemoteChanged();
        }
        else if (expected.Tracks.Any(item => additionIds.Contains(item.ExternalId)))
            throw PlaylistWritePreflight.RemoteChanged();

        string successor = null!;
        var mutationStarted = false;
        await WithAuthorizedRetryAsync(
            account,
            async (accessToken, connectedAccount, ct) =>
            {
                await ValidateSnapshotMetadataAsync(accessToken, connectedAccount, playlistId, expected, ct);
                successor = await apiClient.AddPlaylistItemsAsync(accessToken, playlistId, batch, ct,
                    async sendCt =>
                    {
                        await ReadActiveAccountAsync(account, connectedAccount.TokenVersion, sendCt);
                        mutationStarted = true;
                        if (beforeSend is not null) await beforeSend(sendCt);
                    }, position);
                RequireSuccessor(expected.Revision!, successor);
            },
            cancellationToken,
            canRetry: () => !mutationStarted);
        return successor;
    }

    private static void ValidatePinnedSnapshot(
        PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected)
    {
        if (string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId))
            throw new PlatformApiException("spotify_account_changed", "Spotify playlist edits require the original connected account.", 409);
        ValidateSnapshot(account, playlistId, expected);
    }

    private static void ValidateSnapshot(
        PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected)
    {
        if (!expected.IsComplete || expected.Id != playlistId || string.IsNullOrWhiteSpace(expected.Revision)
            || expected.UnavailableItemCount != expected.Tracks.Count(item => !item.IsAvailable)
            || (expected.CapturedAccount is { } captured && (captured.Context != account
                || captured.Service != SpotifyService.ServiceName || captured.ExternalAccountId != account.ExpectedExternalAccountId)))
            throw PlaylistWritePreflight.RemoteChanged();
        for (var index = 0; index < expected.Tracks.Count; index++)
        {
            var item = expected.Tracks[index];
            var validId = IsSpotifyId(item.ExternalId) || (!item.IsAvailable
                && item.ExternalId == $"!unavailable:{index.ToString(CultureInfo.InvariantCulture)}");
            if (item.Position != index || !validId)
                throw PlaylistWritePreflight.RemoteChanged();
        }
    }

    private async Task ValidateSnapshotMetadataAsync(string accessToken, ConnectedServiceAccount account,
        string playlistId, PlaylistRemoteSnapshot expected, CancellationToken ct)
    {
        var metadata = await ValidateMetadataAsync(accessToken, account, playlistId, ct);
        if (expected.Name != metadata.Name || expected.Revision != metadata.SnapshotId)
            throw PlaylistWritePreflight.RemoteChanged();
    }

    private static void RequireSuccessor(string snapshot, string successor)
    {
        if (successor == snapshot)
            throw new PlatformApiException("spotify_playlist_write_unknown",
                "Spotify returned the previous snapshot for the playlist write. Cantaro could not verify the outcome.", 409);
    }

    private static bool IsSpotifyId(string? id)
        => id is { Length: > 0 and <= 100 } && id.All(char.IsAsciiLetterOrDigit);

    private static bool IsProtectedSlot(PlaylistRemoteTrack item)
        => !item.IsAvailable || item.ReadScope is { Held: not null } or { DeferredSpotify: not null };

    Task IPlaylistSlotWriter.ApplyEditsAsync(
        PlatformAccountContext account, string playlistId, PlaylistRemoteSnapshot expected,
        IReadOnlyList<PlaylistSlotEdit> edits, Func<CancellationToken, Task> beforeSend,
        Func<int, string?, CancellationToken, Task> checkpoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(edits);
        ArgumentNullException.ThrowIfNull(beforeSend);
        ArgumentNullException.ThrowIfNull(checkpoint);
        ValidateId(playlistId, "playlist");
        ValidatePinnedSnapshot(account, playlistId, expected);

        var sequence = edits.ToArray();
        if (sequence.Length == 0) return Task.CompletedTask;
        var batches = PlanSlotBatches(expected.Tracks.Select(item => item.ExternalId).ToArray(), sequence,
            index => IsProtectedSlot(expected.Tracks[index])) ?? throw PlaylistWritePreflight.RemoteChanged();
        var mutationStarted = false;
        return WithAuthorizedRetryAsync(account, async (accessToken, connectedAccount, operationCt) =>
        {
            await ValidateSnapshotMetadataAsync(accessToken, connectedAccount, playlistId, expected, operationCt);
            var snapshot = expected.Revision!;
            foreach (var batch in batches)
            {
                var successor = batch.Move is { } move
                    ? await apiClient.MovePlaylistRangeAsync(accessToken, playlistId,
                        move.Start, move.Length, move.InsertBefore, snapshot, PrepareSendAsync, operationCt)
                    : await apiClient.RemovePlaylistItemsAsync(accessToken, playlistId,
                        batch.Removals, snapshot, PrepareSendAsync, operationCt);

                RequireSuccessor(snapshot, successor);
                await checkpoint(batch.End, successor, operationCt);
                snapshot = successor;
            }

            async Task PrepareSendAsync(CancellationToken sendCt)
            {
                await ReadActiveAccountAsync(account, connectedAccount.TokenVersion, sendCt);
                if (mutationStarted) return;
                mutationStarted = true;
                await beforeSend(sendCt);
            }
        }, ct, canRetry: () => !mutationStarted);
    }

    internal sealed record SlotEditBatch(int End, (int Start, int Length, int InsertBefore)? Move,
        IReadOnlyList<string> Removals);

    // Recovery reconstructs these same request boundaries from the persisted edits.
    internal static List<SlotEditBatch>? PlanSlotBatches(IReadOnlyList<string> trackIds,
        IReadOnlyList<PlaylistSlotEdit> edits, Func<int, bool> isProtected)
    {
        var current = Enumerable.Range(0, trackIds.Count).ToList();
        // Deleting by URI addresses every occurrence. A duplicate cannot become unique
        // through a valid edit, since moves do not change multiplicity.
        var counts = trackIds.CountBy(id => id, StringComparer.Ordinal)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
        var removalIds = new string?[edits.Count];
        var canBatchMove = new bool[edits.Count];
        for (var index = 0; index < edits.Count; index++)
        {
            var edit = edits[index];
            if (edit is null || (uint)edit.Position >= current.Count) return null;
            var target = current[edit.Position];
            if (isProtected(target)) return null;
            var id = trackIds[target];
            current.RemoveAt(edit.Position);

            if (edit.MoveTo is { } moveTo)
            {
                if ((uint)moveTo > current.Count || moveTo == edit.Position) return null;
                // Repeated IDs do not identify individual occurrences in a recovery read.
                canBatchMove[index] = counts[id] == 1;
                current.Insert(moveTo, target);
            }
            else
            {
                if (counts[id] != 1) return null;
                removalIds[index] = id;
            }
        }

        var batches = new List<SlotEditBatch>();
        var start = 0;
        while (start < edits.Count)
        {
            var end = start;
            if (edits[start].MoveTo is { } moveTo)
            {
                var position = edits[start].Position;
                var movesRight = moveTo > position;
                end++;
                // Consecutive items either advance both indexes together or pass
                // through a fixed pair of indexes as the playlist shifts.
                var fixedIndexes = end < edits.Count && edits[end].Position == position;
                var stride = fixedIndexes ? 0 : movesRight ? -1 : 1;
                // A fixed index would start selecting the same items again after this distance.
                var limit = fixedIndexes ? Math.Min(WriteBatchSize, Math.Abs(moveTo - position)) : WriteBatchSize;
                while (canBatchMove[start] && end < edits.Count && end - start < limit && canBatchMove[end]
                    && edits[end].Position == position + stride * (end - start)
                    && edits[end].MoveTo == moveTo + stride * (end - start)) end++;

                var length = end - start;
                var rangeStart = movesRight != fixedIndexes ? position - length + 1 : position;
                // Spotify indexes the insertion point before extracting the source range.
                batches.Add(new(end, (rangeStart, length, movesRight ? moveTo + 1 : moveTo), []));
            }
            else
            {
                var removals = new List<string>();
                while (removals.Count < WriteBatchSize && end < edits.Count && removalIds[end] is { } trackId)
                {
                    removals.Add(trackId);
                    end++;
                }
                batches.Add(new(end, null, removals));
            }
            start = end;
        }
        return batches;
    }

    Task ISpotifyPlaylistBatchWriter.ReconcileBatchesAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        int? resumeOffset,
        Func<int, string, Task> checkpoint,
        CancellationToken cancellationToken,
        Func<int?, Task>? beforeSend,
        Func<Task>? onRejected)
        => ReconcileCoreAsync(account, playlistId, trackIds, expected, resumeOffset, checkpoint, cancellationToken,
            beforeSend, onRejected);

    private Task ReconcileCoreAsync(
        PlatformAccountContext account,
        string playlistId,
        IReadOnlyList<string> trackIds,
        PlaylistRemoteSnapshot expected,
        int? resumeOffset,
        Func<int, string, Task>? checkpoint,
        CancellationToken cancellationToken,
        Func<int?, Task>? beforeSend = null,
        Func<Task>? onRejected = null)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ValidateId(playlistId, "playlist");
        ValidateSnapshot(account, playlistId, expected);
        foreach (var trackId in trackIds)
        {
            ValidateId(trackId, "track");
        }

        var mutationStarted = false;
        return WithAuthorizedRetryAsync(
            account,
            async (accessToken, connectedAccount, ct) =>
            {
                await ValidateSnapshotMetadataAsync(accessToken, connectedAccount, playlistId, expected, ct);

                var currentIds = expected.Tracks.Select(item => item.ExternalId).ToArray();
                var hasProtectedSlots = expected.Tracks.Any(IsProtectedSlot);
                if (resumeOffset is { } offset && (offset < 0 || offset > trackIds.Count
                    || currentIds.Length != offset || hasProtectedSlots
                    || !currentIds.SequenceEqual(trackIds.Take(offset), StringComparer.Ordinal)))
                    throw PlaylistWritePreflight.RemoteChanged();

                if (currentIds.SequenceEqual(trackIds, StringComparer.Ordinal))
                {
                    return;
                }

                if (hasProtectedSlots)
                    throw PlaylistWritePreflight.RemoteChanged();

                // A fully checked existing prefix can stay in place even
                // when the matcher needed a full pass to establish the target.
                // Preserve repeated occurrences and checkpoint absolute offsets.
                var keepPrefix = currentIds.Length < trackIds.Count
                    && currentIds.SequenceEqual(trackIds.Take(currentIds.Length), StringComparer.Ordinal);
                var written = resumeOffset ?? (keepPrefix ? currentIds.Length : 0);
                var previous = expected.Revision!;
                if (resumeOffset is null && !keepPrefix)
                {
                    if (!string.IsNullOrWhiteSpace(account.ExpectedExternalAccountId)
                        && FindInsertionPosition(currentIds, trackIds) is { } position)
                    {
                        var additions = trackIds.Skip(position).Take(trackIds.Count - currentIds.Length).ToArray();
                        var successor = await apiClient.AddPlaylistItemsAsync(accessToken, playlistId, additions, ct,
                            sendCt => StartMutationAsync(sendCt, trackIds.Count, checkAccount: true), position, onRejected);
                        // The insertion reaches the full target in one request.
                        await AcceptBatchAsync(trackIds.Count, successor);
                        return;
                    }

                    var firstBatch = trackIds.Take(WriteBatchSize).ToArray();
                    var snapshot = await apiClient.ReplacePlaylistItemsAsync(accessToken, playlistId, firstBatch, ct,
                        sendCt => StartBatchAsync(sendCt, null), onRejected);
                    written = firstBatch.Length;
                    await AcceptBatchAsync(written, snapshot);
                }
                foreach (var batch in trackIds.Skip(written).Chunk(WriteBatchSize))
                {
                    var end = written + batch.Length;
                    var snapshot = await apiClient.AddPlaylistItemsAsync(accessToken, playlistId, batch, ct,
                        sendCt => StartBatchAsync(sendCt, end), onRejected: onRejected);
                    written = end;
                    await AcceptBatchAsync(written, snapshot);
                }

                Task StartBatchAsync(CancellationToken sendCt, int? appendOffset)
                    => StartMutationAsync(sendCt, appendOffset, beforeSend is not null);

                async Task StartMutationAsync(CancellationToken sendCt, int? appendOffset, bool checkAccount)
                {
                    if (checkAccount) await ReadActiveAccountAsync(account, connectedAccount.TokenVersion, sendCt);
                    if (beforeSend is not null) await beforeSend(appendOffset);
                    mutationStarted = true;
                }

                async Task AcceptBatchAsync(int offset, string successor)
                {
                    RequireSuccessor(previous, successor);
                    if (checkpoint is not null) await checkpoint(offset, successor);
                    previous = successor;
                }
            },
            cancellationToken,
            canRetry: () => !mutationStarted);
    }

    private static int? FindInsertionPosition(string[] currentIds, IReadOnlyList<string> targetIds)
    {
        var added = targetIds.Count - currentIds.Length;
        if (added is < 1 or > WriteBatchSize) return null;

        var position = 0;
        while (position < currentIds.Length && currentIds[position] == targetIds[position]) position++;
        if (position == currentIds.Length
            || !currentIds.Skip(position).SequenceEqual(targetIds.Skip(position + added), StringComparer.Ordinal)
            || targetIds.Distinct(StringComparer.Ordinal).Count() != targetIds.Count) return null;

        return position;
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
        if (!IsSpotifyId(id))
        {
            throw new PlatformApiException(
                "spotify_invalid_id",
                $"Invalid Spotify {kind} ID format.",
                StatusCodes.Status400BadRequest);
        }
    }
}
