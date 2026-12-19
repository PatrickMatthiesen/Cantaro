using System.Globalization;
using System.Net;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Cantaro.Api.Services;

public sealed class SimklMediaProvider(
    ApplicationDbContext db,
    SimklApiClient api,
    TokenEncryptionService encryption,
    SimklTokenRefreshGate refreshGate,
    SimklImportGate importGate,
    IAniListAvailabilityEnricher aniListAvailabilityEnricher,
    SimklEpisodeCatalogCache? episodeCatalogCache = null) : IMediaProvider
{
    private const string ProviderName = MediaObservationSiteIdentifiers.Simkl;
    private const int MaxParallelEpisodeCatalogFetches = 4;
    private static readonly string[] LibraryCategories = ["shows", "movies", "anime"];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public string ProviderId => ProviderName;
    public bool SupportsMediaKind(string mediaKind) => mediaKind is MediaKinds.Anime or MediaKinds.Movie or MediaKinds.Series;

    public string GetAuthorizationUrl(string redirectUri, string state, string codeChallenge)
        => api.BuildAuthorizationUrl(redirectUri, state, codeChallenge);

    public Task<ConnectedServiceAccount?> GetConnectedAccountAsync(int userId, CancellationToken cancellationToken = default)
        => db.ConnectedServiceAccounts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.UserId == userId && x.Service == ProviderName, cancellationToken);

    public async Task<ConnectedServiceAccount> ExchangeCodeAndSaveAsync(int userId, string authorizationCode,
        string redirectUri, string codeVerifier, CancellationToken cancellationToken)
    {
        var token = await api.ExchangeCodeAsync(authorizationCode, redirectUri, codeVerifier, cancellationToken);
        if (string.IsNullOrWhiteSpace(token.RefreshToken)) throw new InvalidOperationException("SIMKL did not return a refresh token.");
        EnsureWriteScope(token);
        using var settings = await api.GetAsync("/users/settings", token.AccessToken, null, cancellationToken);
        var profile = settings.RootElement;
        var accountId = SimklJson.Int(SimklJson.Property(profile, "account"), "id");
        if (accountId is null or <= 0) throw new InvalidOperationException("SIMKL did not return an account ID.");
        var externalId = accountId.Value.ToString(CultureInfo.InvariantCulture);
        var name = SimklJson.String(SimklJson.Property(profile, "user"), "name") ?? externalId;
        var now = DateTime.UtcNow;
        var previous = await GetConnectedAccountAsync(userId, cancellationToken);
        var expected = previous is null ? null : MediaProviderWriteAccount.From(previous);
        if (previous is { EncryptedRefreshToken: { } oldRefresh } && previous.ExternalAccountId != externalId)
            await api.RevokeAsync(encryption.Decrypt(oldRefresh), cancellationToken);

        var accessToken = encryption.Encrypt(token.AccessToken);
        var refreshToken = encryption.Encrypt(token.RefreshToken);
        return await ExecuteAccountWriteAsync(async writeDb =>
        {
            var account = await LockAccountForUpdateAsync(writeDb, userId, cancellationToken);
            var current = account is null ? null : MediaProviderWriteAccount.From(account);
            if (current != expected && current?.ExternalId != externalId)
                throw MediaProviderWriteAccount.Changed();

            // The credentials identify this write if commit succeeded before a retry.
            if (account is not null && account.EncryptedAccessToken == accessToken) return account;
            if (account is null)
            {
                account = new ConnectedServiceAccount { UserId = userId, Service = ProviderName,
                    ExternalAccountId = externalId, CreatedAt = now };
                writeDb.ConnectedServiceAccounts.Add(account);
            }
            else if (account.ExternalAccountId != externalId)
            {
                await DetachAccountLibraryAsync(writeDb, account, cancelOperations: true, cancellationToken);
            }

            account.ExternalAccountId = externalId;
            account.DisplayName = name;
            account.EncryptedAccessToken = accessToken;
            account.EncryptedRefreshToken = refreshToken;
            account.TokenExpiresAt = now.AddSeconds(token.ExpiresIn);
            account.RefreshTokenExpiresAt = now.AddDays(180);
            account.Scopes = token.Scope ?? "media:read media:write";
            account.ConnectionState = "connected";
            account.ReconnectRequiredAt = null;
            account.ReconnectReason = null;
            account.TokenVersion++;
            account.UpdatedAt = now;
            await writeDb.SaveChangesAsync(cancellationToken);
            return account;
        }, cancellationToken);
    }

    public async Task DisconnectAsync(int userId, CancellationToken cancellationToken)
    {
        var previous = await GetConnectedAccountAsync(userId, cancellationToken);
        if (previous is null) return;
        var expected = MediaProviderWriteAccount.From(previous);
        if ((previous.EncryptedRefreshToken ?? previous.EncryptedAccessToken) is { } token)
            await api.RevokeAsync(encryption.Decrypt(token), cancellationToken);

        await ExecuteAccountWriteAsync(async writeDb =>
        {
            var account = await LockAccountForUpdateAsync(writeDb, userId, cancellationToken);
            if (account is null) return false;
            if (MediaProviderWriteAccount.From(account) != expected)
                throw MediaProviderWriteAccount.Changed();

            await DetachAccountLibraryAsync(writeDb, account, cancelOperations: false, cancellationToken);
            writeDb.ConnectedServiceAccounts.Remove(account);
            await writeDb.SaveChangesAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    private static async Task DetachAccountLibraryAsync(ApplicationDbContext writeDb, ConnectedServiceAccount account,
        bool cancelOperations, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var bindings = await writeDb.MediaLibraryProviderBindings
            .Include(x => x.MediaLibraryEntry).Include(x => x.MediaProviderLink)
            .Where(x => (cancelOperations || x.MediaLibraryEntry!.UserId == account.UserId) && x.MediaProviderLink!.Provider == ProviderName
                && x.ConnectedServiceAccountId == account.Id).ToListAsync(cancellationToken);
        if (cancelOperations)
        {
            var bindingIds = bindings.Select(x => x.Id).ToArray();
            var operations = await writeDb.MediaProviderOperations
                .Where(x => bindingIds.Contains(x.MediaLibraryProviderBindingId)).ToListAsync(cancellationToken);
            writeDb.MediaProviderOperations.RemoveRange(operations);
        }
        foreach (var binding in bindings)
        {
            binding.ConnectedServiceAccountId = null;
            binding.UpdatedAt = now;
            if (binding.MediaLibraryEntry is { } entry)
            {
                entry.LastMutationSource = MediaMutationSources.ProviderDisconnect;
                entry.UpdatedAt = now;
            }
        }
        var snapshot = await writeDb.MediaProviderLibrarySnapshots.FindAsync([account.Id], cancellationToken);
        if (snapshot is not null) writeDb.MediaProviderLibrarySnapshots.Remove(snapshot);
    }

    private static async Task<ConnectedServiceAccount?> LockAccountForUpdateAsync(ApplicationDbContext writeDb, int userId,
        CancellationToken cancellationToken)
    {
        if (!writeDb.Database.IsNpgsql())
            return await writeDb.ConnectedServiceAccounts.SingleOrDefaultAsync(
                x => x.UserId == userId && x.Service == ProviderName, cancellationToken);

        // Import takes FOR SHARE on this row before loading bindings. Apply and acknowledgement use NOWAIT.
        var accounts = await writeDb.ConnectedServiceAccounts.FromSqlInterpolated($"""
            SELECT * FROM "ConnectedServiceAccounts" WHERE "UserId" = {userId} AND "Service" = {ProviderName} FOR UPDATE
            """).ToListAsync(cancellationToken);
        return accounts.SingleOrDefault();
    }

    private Task<T> ExecuteAccountWriteAsync<T>(Func<ApplicationDbContext, Task<T>> write, CancellationToken cancellationToken)
    {
        var options = (DbContextOptions<ApplicationDbContext>)db.GetService<IDbContextOptions>();
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async _ =>
        {
            // Each attempt has its own tracked rows. Only local persistence participates in retries.
            await using var writeDb = new ApplicationDbContext(options);
            if (!writeDb.Database.IsNpgsql()) return await write(writeDb);

            await using var transaction = await writeDb.Database.BeginTransactionAsync(cancellationToken);
            var result = await write(writeDb);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }, cancellationToken);
    }

    public async Task<MediaProviderLibraryImportResult> ImportLibraryAsync(int userId, CancellationToken cancellationToken)
    {
        var expected = MediaProviderWriteAccount.From(await RequireAccountAsync(userId, cancellationToken));
        return await ImportLibraryAsync(expected, cancellationToken);
    }

    public async Task<MediaProviderLibraryImportResult> ReadLibraryForSyncAsync(int userId, CancellationToken cancellationToken)
    {
        var expected = MediaProviderWriteAccount.From(await RequireAccountAsync(userId, cancellationToken));
        using var lease = await importGate.AcquireAsync(userId, cancellationToken);
        // The activity cursor can miss edits with the same timestamp as the saved snapshot.
        var items = await ReadFullLibraryAsync(expected, cancellationToken);
        await expected.ReadAsync(db, cancellationToken);
        return LibraryResult(items.Values);
    }

    internal async Task<MediaProviderLibraryImportResult> ImportLibraryAsync(
        MediaProviderWriteAccount expected, CancellationToken cancellationToken)
    {
        using var lease = await importGate.AcquireAsync(expected.UserId, cancellationToken);
        using var activities = await GetAuthenticatedAsync(expected.UserId, "/sync/activities", null, cancellationToken, expected);
        var activity = activities.RootElement;
        var activityAll = SimklJson.String(activity, "all");
        if (string.IsNullOrWhiteSpace(activityAll)) throw new InvalidOperationException("SIMKL activities omitted the sync cursor.");
        var removed = new[] { "tv_shows", "movies", "anime" }
            .ToDictionary(x => x, x => SimklJson.String(SimklJson.Property(activity, x), "removed_from_list"));
        var matchingAccount = expected.Match(db);
        var snapshot = await db.MediaProviderLibrarySnapshots.AsNoTracking().SingleOrDefaultAsync(
            snapshot => matchingAccount.Any(account => account.Id == snapshot.ConnectedServiceAccountId), cancellationToken);
        SimklCursor? cursor = null;
        if (snapshot?.Cursor is { } rawCursor)
        {
            try { cursor = JsonSerializer.Deserialize<SimklCursor>(rawCursor, JsonOptions); }
            catch (JsonException) { /* Rebuild an unreadable snapshot. */ }
        }
        if (cursor?.FormatVersion != 1) cursor = null;
        Dictionary<string, MediaProviderLibraryItem> items;
        if (cursor is null)
        {
            items = await ReadFullLibraryAsync(expected, cancellationToken);
        }
        else
        {
            items = JsonSerializer.Deserialize<Dictionary<string, MediaProviderLibraryItem>>(snapshot!.ItemsJson, JsonOptions) ?? [];
            if (cursor.All == activityAll)
            {
                await expected.ReadAsync(db, cancellationToken);
                return LibraryResult(items.Values);
            }

            var query = CreateLibraryItemsQuery();
            query["date_from"] = cursor.All;
            using var page = await GetAuthenticatedAsync(expected.UserId, "/sync/all-items", query, cancellationToken, expected);
            var deltaItems = SimklJson.MapLibraryItems(page.RootElement);
            await ApplyEpisodeCatalogsAsync(expected, deltaItems, cancellationToken);
            foreach (var item in deltaItems)
            {
                items[item.ProviderMediaId] = item;
            }
            if (removed.Any(x => !string.Equals(x.Value, cursor.Removed.GetValueOrDefault(x.Key), StringComparison.Ordinal)))
            {
                using var ids = await GetAuthenticatedAsync(expected.UserId, "/sync/all-items",
                    new Dictionary<string, string?> { ["extended"] = "simkl_ids_only" }, cancellationToken, expected);
                var live = SimklJson.MapIds(ids.RootElement);
                foreach (var stale in items.Keys.Where(x => !live.Contains(x)).ToArray()) items.Remove(stale);
            }
        }

        var savedCursor = new SimklCursor { FormatVersion = 1, All = activityAll, Removed = removed };
        await SaveSnapshotAsync(expected, savedCursor, items, cancellationToken);
        return LibraryResult(items.Values);
    }

    private async Task<Dictionary<string, MediaProviderLibraryItem>> ReadFullLibraryAsync(MediaProviderWriteAccount expected,
        CancellationToken cancellationToken)
    {
        var items = new Dictionary<string, MediaProviderLibraryItem>();
        foreach (var category in LibraryCategories)
        {
            var categoryItems = await ReadCategoryAsync(expected, category, cancellationToken);
            await ApplyEpisodeCatalogsAsync(expected, categoryItems, cancellationToken);
            foreach (var item in categoryItems)
            {
                items[item.ProviderMediaId] = item;
            }
        }
        return items;
    }

    private async Task<IReadOnlyList<MediaProviderLibraryItem>> ReadCategoryAsync(MediaProviderWriteAccount expected,
        string category, CancellationToken cancellationToken)
    {
        using var page = await GetAuthenticatedAsync(expected.UserId, $"/sync/all-items/{category}",
            CreateLibraryItemsQuery(), cancellationToken, expected);
        return SimklJson.MapLibraryItems(page.RootElement);
    }

    private Task SaveSnapshotAsync(MediaProviderWriteAccount expected, SimklCursor cursor,
        Dictionary<string, MediaProviderLibraryItem> items, CancellationToken cancellationToken)
    {
        var itemsJson = JsonSerializer.Serialize(items, JsonOptions);
        var cursorJson = JsonSerializer.Serialize(cursor, JsonOptions);
        var now = DateTimeOffset.UtcNow;
        return ExecuteAccountWriteAsync(async writeDb =>
        {
            if (writeDb.Database.IsNpgsql())
            {
                await writeDb.Database.ExecuteSqlInterpolatedAsync($"""
                    SELECT "Id" FROM "ConnectedServiceAccounts" WHERE "Id" = {expected.Id} FOR SHARE
                    """, cancellationToken);
            }
            await expected.ReadAsync(writeDb, cancellationToken);
            var snapshot = await writeDb.MediaProviderLibrarySnapshots.FindAsync([expected.Id], cancellationToken);
            if (snapshot is null)
            {
                snapshot = new MediaProviderLibrarySnapshot { ConnectedServiceAccountId = expected.Id };
                writeDb.MediaProviderLibrarySnapshots.Add(snapshot);
            }
            snapshot.ItemsJson = itemsJson;
            snapshot.Cursor = cursorJson;
            snapshot.UpdatedAt = now;
            await writeDb.SaveChangesAsync(cancellationToken);
            return snapshot;
        }, cancellationToken);
    }

    private static MediaProviderLibraryImportResult LibraryResult(IEnumerable<MediaProviderLibraryItem> items) => new()
    {
        ProviderId = ProviderName,
        ImportedAt = DateTimeOffset.UtcNow,
        Items = items.ToList()
    };

    private static Dictionary<string, string?> CreateLibraryItemsQuery() => new()
    {
        ["extended"] = "full", ["episode_watched_at"] = "yes", ["include_all_episodes"] = "yes",
        ["language"] = "en"
    };

    public async Task<IReadOnlyList<MediaProviderSearchResult>> SearchAsync(int userId, MediaCatalogSearchRequest request, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Query);
        var kinds = request.MediaKinds.Count == 0
            ? new[] { MediaKinds.Series, MediaKinds.Movie, MediaKinds.Anime }
            : request.MediaKinds.Where(x => x is MediaKinds.Series or MediaKinds.Movie or MediaKinds.Anime).Distinct().ToArray();
        var results = new List<MediaProviderSearchResult>();
        foreach (var kind in kinds)
        {
            var type = kind switch { MediaKinds.Series => "tv", MediaKinds.Movie => "movie", _ => "anime" };
            using var page = await GetAuthenticatedAsync(userId, $"/search/{type}",
                new Dictionary<string, string?> { ["q"] = request.Query, ["limit"] = Math.Min(50, request.Limit).ToString(CultureInfo.InvariantCulture), ["extended"] = "full" }, cancellationToken);
            foreach (var item in SimklJson.Array(page.RootElement))
            {
                var mapped = SimklJson.MapSearchResult(item, kind);
                if (mapped is not null) results.Add(mapped);
            }
        }
        return results.Take(request.Limit).ToList();
    }

    public Task<MediaProviderTitleDetails?> GetTitleDetailsAsync(
        int userId,
        string providerMediaId,
        CancellationToken cancellationToken)
        => GetTitleDetailsCoreAsync(userId, providerMediaId, includeAvailability: true, cancellationToken);

    private async Task<MediaProviderTitleDetails?> GetTitleDetailsCoreAsync(
        int userId,
        string providerMediaId,
        bool includeAvailability,
        CancellationToken cancellationToken)
    {
        var id = SimklJson.ParseId(providerMediaId);
        var path = id.Type switch { "tv" => "tv", "movie" => "movies", _ => "anime" };
        try
        {
            using var result = await GetAuthenticatedAsync(
                userId,
                $"/{path}/{id.Id}",
                new Dictionary<string, string?> { ["extended"] = "full" },
                cancellationToken);
            var details = SimklJson.MapDetails(result.RootElement, id.Type, id.Id);
            if (MediaProviderIdentitySafety.IsSyncHeld(ProviderName, id.ProviderMediaId))
            {
                details.AvailabilityRefreshSucceeded = false;
            }
            else if (id.Type == "anime" && includeAvailability)
            {
                await ApplyAnimeAvailabilityAsync(details, cancellationToken);
            }
            if (id.Type == "tv")
            {
                try
                {
                    var catalog = await ReadEpisodeCatalogSnapshotAsync(userId, id, cancellationToken);
                    details.EpisodeCatalog = catalog.RegularEpisodes;
                    details.SpecialEpisodeCatalog = catalog.Specials;
                }
                catch (Exception ex) when (
                    !cancellationToken.IsCancellationRequested
                    && ex is SimklRequestException or HttpRequestException or JsonException or OperationCanceledException)
                {
                    // Keep title details usable and retain the last local catalog
                    // when SIMKL's episode endpoint is temporarily unavailable.
                }
            }
            return details;
        }
        catch (SimklRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task ApplyAnimeAvailabilityAsync(
        MediaProviderTitleDetails details,
        CancellationToken cancellationToken)
    {
        try
        {
            var availability = await aniListAvailabilityEnricher.GetAvailabilityAsync(
                details.CrossReferences,
                cancellationToken);
            if (availability is not null)
            {
                details.AvailabilityLinks = availability;
                details.AvailabilityRefreshSucceeded = true;
                return;
            }
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested
            && ex is AniListRequestException or HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
        {
            // SIMKL details remain usable when optional AniList availability is unavailable.
        }

        var snapshot = await db.MediaProviderLinks
            .AsNoTracking()
            .Where(link => link.Provider == ProviderName && link.ExternalId == details.ProviderMediaId)
            .Select(link => link.AvailabilitySnapshot)
            .FirstOrDefaultAsync(cancellationToken);
        details.AvailabilityLinks = MediaProviderAvailabilitySnapshotCodec.Deserialize(snapshot);
        details.AvailabilityRefreshSucceeded = false;
    }

    public async Task<MediaReleaseMetadata?> GetReleaseMetadataAsync(int userId, string providerMediaId, CancellationToken cancellationToken)
    {
        var details = await GetTitleDetailsCoreAsync(
            userId,
            providerMediaId,
            includeAvailability: false,
            cancellationToken);
        return details is null ? null : new MediaReleaseMetadata
        {
            ProviderId = ProviderName, ProviderMediaId = providerMediaId,
            ReleaseStatusDimension = details.ReleaseStatusDimension,
            ReleasedCount = details.ReleasedCount, TotalKnownCount = details.TotalKnownCount,
            NextReleaseAt = details.NextReleaseAt, NextReleaseLabel = details.NextReleaseLabel
        };
    }

    public async Task<MediaProviderMutationResult> UpdateStatusAsync(int userId, MediaStatusUpdateRequest request, CancellationToken cancellationToken)
        => await WriteStatusAsync(userId, request.ProviderMediaId, request.Status, cancellationToken, request.WriteAccount);

    public async Task<MediaProviderMutationResult> UpdateScoreAsync(int userId, MediaScoreUpdateRequest request, CancellationToken cancellationToken)
        => await WriteScoreAsync(userId, request.ProviderMediaId, request.Score, cancellationToken, request.WriteAccount);

    public async Task<MediaProviderMutationResult> UpdateProgressAsync(int userId, MediaProgressUpdateRequest request, CancellationToken cancellationToken)
    {
        if (request.ProgressEpisodes is not { } count) throw new InvalidOperationException("SIMKL progress requires an episode count.");
        var expected = request.WriteAccount ?? MediaProviderWriteAccount.From(await RequireAccountAsync(userId, cancellationToken));
        var (result, _) = await WriteProgressAsync(expected, request.ProviderMediaId, count, null, cancellationToken,
            knownVersion: request.LastKnownRemoteUpdateAt);
        return result;
    }

    public async Task<MediaProviderMutationResult> SyncLibraryStateAsync(int userId, MediaLibraryStateSyncRequest request, CancellationToken cancellationToken)
    {
        var id = SimklJson.ParseId(request.ProviderMediaId);
        var expected = request.WriteAccount ?? MediaProviderWriteAccount.From(await RequireAccountAsync(userId, cancellationToken));
        MediaProviderLibraryItem? remoteItem = null;
        var expectedVersion = request.SimklWatchWrite?.RemoteVersion ?? request.LastKnownRemoteUpdateAt;
        var expectMissing = request.ExpectMissingRemote && request.SimklWatchWrite is null;
        var checkVersion = expectedVersion.HasValue || expectMissing;
        if (checkVersion || request.UpdateStatus && !request.UpdateProgress)
        {
            remoteItem = await ReadLiveItemAsync(expected, id, cancellationToken, expectedVersion);
            if (checkVersion && (expectMissing ? remoteItem is not null
                : remoteItem?.LastRemoteUpdateAt != expectedVersion))
            {
                throw new PlatformApiException(
                    "platform_sync_conflict", "SIMKL changed after the sync preview. Create a new preview.", 409);
            }
        }

        if (request.SimklWatchWrite is { } checkpoint)
        {
            await WriteScoreAsync(userId, request.ProviderMediaId, request.Score, cancellationToken, expected);
            return Result(request.ProviderMediaId, checkpoint.AppliedStatus);
        }

        var result = Result(request.ProviderMediaId);
        var expectedEpisodes = remoteItem?.WatchedEpisodes;
        if (request.UpdateProgress && (request.WatchedEpisodes is not null || request.ProgressEpisodes is not null))
        {
            IReadOnlyList<MediaProviderWatchedEpisode>? verifiedEpisodes = null;
            if (checkVersion && id.Type != "movie")
            {
                verifiedEpisodes = remoteItem?.WatchedEpisodes ?? [];
                var confirmedHistory = request.ConfirmedSimklWatchHistory;
                if (remoteItem?.HasIncompleteSimklWatchHistory == true
                    || !expectMissing && (confirmedHistory is null
                        || !verifiedEpisodes.Select(SimklJson.WatchHistoryKey).ToHashSet().SetEquals(confirmedHistory)))
                {
                    throw new PlatformApiException(
                        "platform_sync_conflict", "SIMKL episode history could not be verified against the sync preview. Create a new preview.", 409);
                }
            }
            (result, expectedEpisodes) = await WriteProgressAsync(expected, request.ProviderMediaId,
                request.ProgressEpisodes, request.WatchedEpisodes, cancellationToken, verifiedEpisodes);
        }
        var historyResolvedCompletedToCurrent = request.Status == MediaLibraryStatuses.Completed
            && result.AppliedStatus == MediaLibraryStatuses.Current;
        if (request.UpdateStatus && !historyResolvedCompletedToCurrent
            && result.AppliedStatus != request.Status
            && (request.UpdateProgress || remoteItem?.Status != request.Status))
            result = await WriteStatusAsync(userId, request.ProviderMediaId, request.Status, cancellationToken, expected);
        if (request.UpdateScore && (!expectMissing || request.Score is not null))
        {
            if (checkVersion && request.SaveCheckpointAsync is not null && (request.UpdateStatus || request.UpdateProgress))
            {
                // Record the version left by these writes so a score retry can
                // skip completed steps and still reject an intervening edit.
                var current = await ReadLiveItemAsync(expected, id, cancellationToken, remoteItem?.LastRemoteUpdateAt);
                var observedEpisodes = (current?.WatchedEpisodes ?? []).Select(SimklJson.EpisodeKey).ToHashSet();
                if (current?.LastRemoteUpdateAt is not { } version
                    || request.UpdateProgress && current.HasIncompleteSimklWatchHistory
                    || current.Score != remoteItem?.Score
                    || current.Status != (result.AppliedStatus ?? remoteItem?.Status)
                    || !observedEpisodes.SetEquals((expectedEpisodes ?? []).Select(SimklJson.EpisodeKey)))
                {
                    throw new PlatformApiException(
                        "platform_sync_conflict", "SIMKL changed while syncing or could not confirm the update. Create a new preview.", 409);
                }
                request.SimklWatchWrite = new SimklWatchWriteCheckpoint(version, result.AppliedStatus);
                await request.SaveCheckpointAsync(cancellationToken);
            }
            await WriteScoreAsync(userId, request.ProviderMediaId, request.Score, cancellationToken, expected);
        }
        return result;
    }

    private async Task<MediaProviderMutationResult> WriteStatusAsync(int userId, string providerMediaId, string status, CancellationToken cancellationToken, MediaProviderWriteAccount? writeAccount)
    {
        var id = SimklJson.ParseId(providerMediaId);
        using var response = await PostAuthenticatedAsync(userId, "/sync/add-to-list",
            SimklJson.Envelope(id.Type, new { ids = new { simkl = id.Id }, to = SimklJson.ToStatus(status, id.Type) }), cancellationToken, writeAccount);
        SimklJson.ThrowIfNotFound(response.RootElement, id.Type);
        var resolved = SimklJson.ResolvedListStatus(response.RootElement, id.Type) ?? SimklJson.ToStatus(status, id.Type);
        return Result(providerMediaId, SimklJson.MapStatus(resolved));
    }

    private async Task<MediaProviderMutationResult> WriteScoreAsync(int userId, string providerMediaId, decimal? score, CancellationToken cancellationToken, MediaProviderWriteAccount? writeAccount)
    {
        var id = SimklJson.ParseId(providerMediaId);
        var path = score is null ? "/sync/ratings/remove" : "/sync/ratings";
        if (score is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(score));
        var body = score is null
            ? SimklJson.Envelope(id.Type, new { ids = new { simkl = id.Id } })
            : SimklJson.Envelope(id.Type, new { ids = new { simkl = id.Id }, rating = Math.Clamp(decimal.ToInt32(decimal.Round(score.Value / 10m, MidpointRounding.AwayFromZero)), 1, 10) });
        using var response = await PostAuthenticatedAsync(userId, path, body, cancellationToken, writeAccount);
        SimklJson.ThrowIfNotFound(response.RootElement, id.Type);
        return Result(providerMediaId);
    }

    private async Task<(MediaProviderMutationResult Result, IReadOnlyList<MediaProviderWatchedEpisode>? Episodes)> WriteProgressAsync(MediaProviderWriteAccount expected, string providerMediaId, int? progress,
        IReadOnlyList<MediaProviderWatchedEpisode>? exactEpisodes, CancellationToken cancellationToken,
        IReadOnlyList<MediaProviderWatchedEpisode>? verifiedEpisodes = null, DateTimeOffset? knownVersion = null)
    {
        var id = SimklJson.ParseId(providerMediaId);
        if (id.Type == "movie")
        {
            if (progress is > 0)
            {
                using var response = await PostAuthenticatedAsync(expected.UserId, "/sync/history",
                    SimklJson.Envelope(id.Type, new { ids = new { simkl = id.Id } }), cancellationToken, expected);
                SimklJson.ThrowIfNotFound(response.RootElement, id.Type);
                return (Result(providerMediaId, MediaLibraryStatuses.Completed), null);
            }
            return (Result(providerMediaId), null);
        }
        var current = verifiedEpisodes ?? (await ReadLiveItemAsync(expected, id, cancellationToken, knownVersion))?.WatchedEpisodes ?? [];
        IReadOnlyList<MediaProviderWatchedEpisode> target;
        if (exactEpisodes is not null) target = exactEpisodes;
        else
        {
            if (progress is null or < 0) throw new InvalidOperationException("SIMKL progress requires a nonnegative episode count.");
            // Catalog ordering defines which remote episode history records the write can remove.
            var catalog = (await ReadEpisodeCatalogSnapshotAsync(
                expected.UserId, id, cancellationToken, expected)).RegularEpisodes;
            if (progress > catalog.Count) throw new InvalidOperationException("SIMKL episode count exceeds its regular episode catalog.");
            var oldPrefix = 0;
            var currentKeys = current.Select(SimklJson.EpisodeKey).ToHashSet();
            while (oldPrefix < catalog.Count && currentKeys.Contains(SimklJson.EpisodeKey(catalog[oldPrefix]))) oldPrefix++;
            var prefixKeys = catalog.Take(oldPrefix).Select(SimklJson.EpisodeKey).ToHashSet();
            target = current.Where(x => !prefixKeys.Contains(SimklJson.EpisodeKey(x)))
                .Concat(catalog.Take(progress.Value)).DistinctBy(SimklJson.EpisodeKey).ToArray();
        }
        var existing = current.Select(SimklJson.EpisodeKey).ToHashSet();
        var desired = target.Select(SimklJson.EpisodeKey).ToHashSet();
        var toRemove = current.Where(x => !desired.Contains(SimklJson.EpisodeKey(x))).ToArray();
        var toAdd = target.Where(x => !existing.Contains(SimklJson.EpisodeKey(x))).ToArray();
        if (toRemove.Length > 0)
        {
            using var response = await PostAuthenticatedAsync(expected.UserId, "/sync/history/remove",
                SimklJson.EpisodeEnvelope(id, toRemove), cancellationToken, expected);
            SimklJson.ThrowIfNotFound(response.RootElement, id.Type);
        }
        if (toAdd.Length > 0)
        {
            using var response = await PostAuthenticatedAsync(expected.UserId, "/sync/history?skip_auto_watching=yes",
                SimklJson.EpisodeEnvelope(id, toAdd), cancellationToken, expected);
            SimklJson.ThrowIfNotFound(response.RootElement, id.Type);
            return (Result(providerMediaId, SimklJson.ResolvedHistoryStatus(response.RootElement), progress), target);
        }
        return (Result(providerMediaId, appliedProgress: progress), target);
    }

    private async Task<MediaProviderLibraryItem?> ReadLiveItemAsync(MediaProviderWriteAccount expected, SimklIdentity id,
        CancellationToken cancellationToken, DateTimeOffset? knownVersion = null)
    {
        var path = $"/sync/all-items/{SimklJson.ListType(id.Type)}";
        Dictionary<string, string?> query = id.Type == "movie" ? [] : CreateLibraryItemsQuery();
        if (knownVersion is { } version && version > DateTimeOffset.MinValue.AddSeconds(1))
        {
            // Include the second of the baseline update. An omitted title is inconclusive,
            // so verify with the full category before treating the title as absent.
            query["date_from"] = version.UtcDateTime.AddSeconds(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            if (await ReadItemAsync() is { } item) return item;
            query.Remove("date_from");
        }
        return await ReadItemAsync();

        async Task<MediaProviderLibraryItem?> ReadItemAsync()
        {
            using var page = await GetAuthenticatedAsync(expected.UserId, path, query, cancellationToken, expected);
            return SimklJson.MapLibraryItems(page.RootElement, id).FirstOrDefault();
        }
    }

    private async Task ApplyEpisodeCatalogsAsync(
        MediaProviderWriteAccount expected,
        IReadOnlyList<MediaProviderLibraryItem> items,
        CancellationToken cancellationToken)
    {
        var toResolve = new List<(MediaProviderLibraryItem Item, SimklIdentity Identity)>();
        foreach (var item in items)
        {
            if (item.MediaKind != MediaKinds.Series || item.WatchedEpisodes is null)
            {
                continue;
            }

            if (item.WatchedEpisodes.Count == 0)
            {
                SimklJson.ApplyCatalog(item, []);
                continue;
            }

            toResolve.Add((item, SimklJson.ParseId(item.ProviderMediaId)));
        }

        if (toResolve.Count == 0) return;

        // The shared DbContext can resolve one token at a time. HTTP requests run concurrently.
        using var tokenLock = new SemaphoreSlim(1, 1);
        await Parallel.ForEachAsync(toResolve.GroupBy(pair => pair.Identity), new ParallelOptions
        {
            MaxDegreeOfParallelism = MaxParallelEpisodeCatalogFetches,
            CancellationToken = cancellationToken
        }, async (group, token) =>
        {
            var snapshot = episodeCatalogCache?.Get(group.Key);
            if (snapshot is not null)
            {
                var known = snapshot.RegularEpisodes.Concat(snapshot.Specials).Select(SimklJson.EpisodeKey).ToHashSet();
                if (group.SelectMany(pair => pair.Item.WatchedEpisodes!).Any(episode => !known.Contains(SimklJson.EpisodeKey(episode))))
                {
                    snapshot = null;
                }
            }
            snapshot ??= await ReadEpisodeCatalogSnapshotAsync(expected.UserId, group.Key, token, expected, tokenLock);
            foreach (var (item, _) in group)
            {
                SimklJson.ApplyCatalog(item, snapshot.RegularEpisodes);
            }
        });
    }

    private async Task<MediaProviderEpisodeCatalogSnapshot> ReadEpisodeCatalogSnapshotAsync(
        int userId,
        SimklIdentity id,
        CancellationToken cancellationToken,
        MediaProviderWriteAccount? writeAccount = null,
        SemaphoreSlim? tokenLock = null)
    {
        using var page = await GetAuthenticatedAsync(userId,
            $"/{(id.Type == "tv" ? "tv" : "anime")}/episodes/{id.Id}",
            new Dictionary<string, string?> { ["extended"] = "full" },
            cancellationToken, writeAccount, tokenLock);
        var snapshot = SimklJson.MapEpisodeCatalogSnapshot(page.RootElement, id.Type);
        episodeCatalogCache?.Set(id, snapshot);
        return snapshot;
    }

    private static MediaProviderMutationResult Result(string id, string? appliedStatus = null, int? appliedProgress = null)
        => new() { ProviderId = ProviderName, ProviderMediaId = id, AppliedAt = DateTimeOffset.UtcNow,
            AppliedStatus = appliedStatus, AppliedProgressEpisodes = appliedProgress };

    private Task<JsonDocument> GetAuthenticatedAsync(int userId, string path,
        IReadOnlyDictionary<string, string?>? query, CancellationToken cancellationToken,
        MediaProviderWriteAccount? writeAccount = null, SemaphoreSlim? tokenLock = null)
        => AuthenticatedAsync(userId, token => api.GetAsync(path, token, query, cancellationToken), cancellationToken, writeAccount, tokenLock);

    private Task<JsonDocument> PostAuthenticatedAsync(int userId, string path, object body,
        CancellationToken cancellationToken, MediaProviderWriteAccount? writeAccount)
        => AuthenticatedAsync(userId, token => api.PostAsync(path, token, body, cancellationToken), cancellationToken, writeAccount);

    private async Task<JsonDocument> AuthenticatedAsync(int userId, Func<string, Task<JsonDocument>> request,
        CancellationToken cancellationToken, MediaProviderWriteAccount? writeAccount, SemaphoreSlim? tokenLock = null)
    {
        var expected = writeAccount ?? MediaProviderWriteAccount.From(await RequireAccountAsync(userId, cancellationToken));
        var token = await ResolveTokenSerializedAsync(expected, null, cancellationToken, tokenLock);
        try { return await request(token); }
        catch (SimklRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            var refreshed = await ResolveTokenSerializedAsync(expected, token, cancellationToken, tokenLock);
            return await request(refreshed);
        }
    }

    private async Task<string> ResolveTokenSerializedAsync(
        MediaProviderWriteAccount expected,
        string? rejectedToken,
        CancellationToken cancellationToken,
        SemaphoreSlim? tokenLock)
    {
        if (tokenLock is null)
        {
            return await ResolveAccessTokenAsync(expected, cancellationToken, rejectedToken);
        }

        await tokenLock.WaitAsync(cancellationToken);
        try
        {
            return await ResolveAccessTokenAsync(expected, cancellationToken, rejectedToken);
        }
        finally
        {
            tokenLock.Release();
        }
    }

    private async Task<ConnectedServiceAccount> RequireAccountAsync(int userId, CancellationToken cancellationToken)
        => await GetConnectedAccountAsync(userId, cancellationToken) ?? throw new InvalidOperationException("SIMKL account is not connected.");

    private async Task<string> ResolveAccessTokenAsync(MediaProviderWriteAccount expected,
        CancellationToken cancellationToken, string? rejectedToken = null)
    {
        var account = await expected.ReadAsync(db, cancellationToken);
        if (UsableToken(account) is { } current) return current;

        using var lease = await refreshGate.AcquireAsync(expected.Id, cancellationToken);
        account = await expected.ReadAsync(db, cancellationToken);
        if (UsableToken(account) is { } renewed) return renewed;

        var now = DateTime.UtcNow;
        var credential = expected.Match(db).Where(item => item.ConnectionState == "connected"
            && item.TokenVersion == account.TokenVersion && item.EncryptedRefreshToken == account.EncryptedRefreshToken);
        if (account.EncryptedRefreshToken is null || account.RefreshTokenExpiresAt is { } expires && expires <= now)
            return await RequireReconnectAsync("refresh_token_expired");

        SimklTokenResponse token;
        try
        {
            token = await api.RefreshAsync(encryption.Decrypt(account.EncryptedRefreshToken), cancellationToken);
            EnsureWriteScope(token);
        }
        catch (SimklRequestException exception) when (exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            return await RequireReconnectAsync("token_refresh_rejected", exception);
        }
        var encryptedAccess = encryption.Encrypt(token.AccessToken);
        var encryptedRefresh = token.RefreshToken is { Length: > 0 }
            ? encryption.Encrypt(token.RefreshToken) : account.EncryptedRefreshToken;
        var saved = await credential.ExecuteUpdateAsync(set => set
            .SetProperty(item => item.EncryptedAccessToken, encryptedAccess)
            .SetProperty(item => item.EncryptedRefreshToken, encryptedRefresh)
            .SetProperty(item => item.TokenExpiresAt, now.AddSeconds(token.ExpiresIn))
            .SetProperty(item => item.RefreshTokenExpiresAt, now.AddDays(180))
            .SetProperty(item => item.TokenVersion, item => item.TokenVersion + 1)
            .SetProperty(item => item.UpdatedAt, now), cancellationToken);
        return saved == 1 ? token.AccessToken : ReadReplacementToken(await expected.ReadAsync(db, cancellationToken));

        string? UsableToken(ConnectedServiceAccount candidate)
        {
            if (candidate.EncryptedAccessToken is not { } encrypted
                || candidate.TokenExpiresAt <= DateTime.UtcNow.AddMinutes(1))
                return null;
            var access = encryption.Decrypt(encrypted);
            return access == rejectedToken ? null : access;
        }

        string ReadReplacementToken(ConnectedServiceAccount candidate) =>
            UsableToken(candidate) ?? throw new InvalidOperationException("SIMKL authorization changed during refresh. Retry the operation.");

        async Task<string> RequireReconnectAsync(string reason, Exception? cause = null)
        {
            var marked = await credential.ExecuteUpdateAsync(set => set
                .SetProperty(item => item.ConnectionState, "reconnect_required")
                .SetProperty(item => item.ReconnectRequiredAt, now)
                .SetProperty(item => item.ReconnectReason, reason)
                .SetProperty(item => item.TokenVersion, item => item.TokenVersion + 1)
                .SetProperty(item => item.UpdatedAt, now), cancellationToken);
            if (marked == 1)
                throw new PlatformReconnectRequiredException("SIMKL access expired. Reconnect your SIMKL account.", cause);
            return ReadReplacementToken(await expected.ReadAsync(db, cancellationToken));
        }
    }

    private static void EnsureWriteScope(SimklTokenResponse token)
    {
        if (token.Scope is null || !token.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("media:write", StringComparer.Ordinal))
            throw new InvalidOperationException("SIMKL did not grant media:write. Reconnect and allow library changes.");
    }

    private sealed class SimklCursor
    {
        public int FormatVersion { get; set; }
        public required string All { get; set; }
        public Dictionary<string, string?> Removed { get; set; } = [];
    }
}
