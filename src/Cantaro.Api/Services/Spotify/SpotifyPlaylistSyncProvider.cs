using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services.Spotify;

public sealed class SpotifyPlaylistSyncProvider(
    ApplicationDbContext dbContext,
    SpotifyApiClient apiClient,
    SpotifyTokenManager tokenManager,
    IEnumerable<ITrackMetadataSearchProvider> searchProviders,
    TrackMatchingService matchingService,
    PlaylistCanonicalReconciliationService playlistReconciler,
    IOptions<TrackMatchingOptions> matchingOptions,
    ProviderCatalogAcquisition? publicCatalog = null) : IPlaylistSyncProvider, IPlaylistSnapshotSource
{
    private ValidatedAccount? _validatedAccount;
    private readonly SpotifyPlaylistCatalogRefresh? _catalogRefresh =
        publicCatalog is null ? null : new(publicCatalog);

    public string PlatformId => SpotifyService.ServiceName;

    public async Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
        PlatformAccountContext account, CancellationToken cancellationToken)
    {
        var validated = await GetValidatedAccountAsync(account, cancellationToken);
        return (await apiClient.GetPlaylistsAsync(validated.AccessToken, cancellationToken))
            .Select(item => new PlaylistRemoteCatalogItem(item.Id, item.Name)).ToList();
    }

    public async Task<PlaylistRemoteSnapshot> ReadAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
    {
        var captured = await CaptureAsync(account, playlistId, cancellationToken);
        return await captured.MaterializeAsync(null, cancellationToken);
    }

    Task<PlaylistCapturedRead> IPlaylistSnapshotSource.CaptureAsync(
        PlatformAccountContext account, string playlistId, CancellationToken ct)
        => CaptureAsync(account, playlistId, ct);

    private async Task<PlaylistCapturedRead> CaptureAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
    {
        var validated = await GetValidatedAccountAsync(account, cancellationToken);
        var readAccount = validated.ReadAccount;
        var raw = await apiClient.GetPlaylistSyncReadSnapshotAsync(validated.AccessToken, playlistId, cancellationToken);
        if (!raw.IsMembershipComplete) throw IncompletePlaylist();
        await readAccount.ValidateAsync(dbContext, cancellationToken);
        var tracks = raw.Items.Select(item => new PlaylistRemoteTrack(item.Track?.Id ?? $"!unavailable:{item.Position}",
            null, null, item.Track?.Name ?? "Unavailable Spotify item", item.Position, item.Track is not null)).ToArray();
        var membership = new PlaylistRemoteSnapshot(raw.Id, raw.Name, tracks, raw.SnapshotId,
            UnavailableItemCount: tracks.Count(item => !item.IsAvailable)) { ArtworkUrl = raw.ArtworkUrl };
        return new(readAccount, membership,
            (syncingMappingId, entries, ct) => MaterializeAsync(readAccount, raw, membership, syncingMappingId, entries, ct));
    }

    private async Task<PlaylistRemoteSnapshot> MaterializeAsync(PlaylistReadAccount readAccount,
        SpotifySyncReadSnapshot raw, PlaylistRemoteSnapshot membership, Guid? syncingMappingId,
        PlaylistReadEntries? entries, CancellationToken cancellationToken)
    {
        // A complete, stable list may contain a local file or an episode.
        // The sync planner can protect those slots. Strict direct reads still
        // reject them because a preview cannot promise a full replacement.
        if (!raw.IsMembershipComplete || !raw.IsComplete && syncingMappingId is null) throw IncompletePlaylist();
        await readAccount.ValidateAsync(dbContext, cancellationToken);
        var account = readAccount.Context;
        var playlistId = membership.Id;
        var continuations = _catalogRefresh is null ? null
            : await _catalogRefresh.RefreshAsync(dbContext, readAccount, raw, cancellationToken, entries?.Receipt);
        var localEntries = entries is null ? null : await entries.GetAsync(cancellationToken);
        Func<Task>? validateProvenance = null;
        return await PlaylistReadIngestion.RunAsync(dbContext, readAccount, async readDb =>
        {
            var identityResolver = new TrackIdentityResolver(readDb);
            var trackResolver = new SpotifyTrackResolver(readDb, identityResolver);
            var identityBatch = identityResolver.CreateOwnerBatch(account.UserId);
            var bound = await PlaylistDestinationReadBindings.BindReadAsync(readDb, account, PlatformId, playlistId,
                membership.Tracks, cancellationToken, syncingMappingId: syncingMappingId, localEntries: localEntries,
                receipt: entries?.Receipt);
            validateProvenance = await PlaylistExportAttemptStore.GuardReadAsync(readDb, readAccount, playlistId, bound, cancellationToken);
            var externalIds = raw.Items.Where(item => item.Track is not null && bound[item.Position].ReadScope is null)
                .Select(item => item.Track!.Id).Distinct(StringComparer.Ordinal).ToArray();
            var catalog = publicCatalog is null ? null
                : await publicCatalog.FindCurrentSpotifyItemsAsync(readDb, externalIds, cancellationToken);
            // A verified recording can supply identity even when it cannot supply public input.
            var remainingIds = catalog is null ? externalIds : externalIds.Where(id => !catalog.ContainsKey(id)).ToArray();
            var remainingVerified = remainingIds.Length == 0 ? null
                : await ProviderCatalogPolicy.CurrentSources(readDb.ProviderCatalogItems.AsNoTracking(), DateTimeOffset.UtcNow)
                    .Where(item => item.SourceType == PlatformId && remainingIds.Contains(item.ExternalId))
                    .ToDictionaryAsync(item => item.ExternalId, StringComparer.Ordinal, cancellationToken);
            var readIds = raw.Items.Where(item => item.Track is not null && bound[item.Position].ReadScope?.Held is null)
                .Select(item => item.Track!.Id).Distinct(StringComparer.Ordinal).ToArray();
            var observations = await readDb.TrackObservations.Where(observation => observation.OwnerUserId == account.UserId
                && observation.SourceType == PlatformId && readIds.Contains(observation.ExternalId)
                && (externalIds.Contains(observation.ExternalId) || observation.MatchStatus == TrackMatchingStatuses.NotMusic))
                .ToDictionaryAsync(observation => observation.ExternalId, StringComparer.Ordinal, cancellationToken);
            var tracks = new List<PlaylistRemoteTrack>(raw.Items.Count);
            var cache = new Dictionary<string, (Guid? TrackId, Guid ObservationId)>(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            foreach (var item in raw.Items)
            {
                var binding = bound[item.Position];
                if (binding.ReadScope?.Held is not null)
                {
                    tracks.Add(binding);
                    continue;
                }
                if (binding.ReadScope is not null)
                {
                    tracks.Add(observations.TryGetValue(binding.ExternalId, out var rejected)
                        && rejected.MatchStatus == TrackMatchingStatuses.NotMusic
                        ? new PlaylistRemoteTrack(binding.ExternalId, null, rejected.Id, binding.Title, binding.Position)
                        : binding);
                    continue;
                }
                if (item.Track is not { } snapshot)
                {
                    tracks.Add(binding);
                    continue;
                }

                if (!cache.TryGetValue(snapshot.Id, out var ids))
                {
                    if (!observations.TryGetValue(snapshot.Id, out var observation))
                    {
                        observation = new TrackObservation
                        {
                            Id = Guid.NewGuid(), OwnerUserId = account.UserId, SourceType = PlatformId, ExternalId = snapshot.Id,
                            Title = snapshot.Name, MatchStatus = TrackMatchingStatuses.Matched,
                            CreatedAt = now
                        };
                        readDb.TrackObservations.Add(observation);
                    }
                    var publicItem = catalog?.GetValueOrDefault(snapshot.Id);
                    if (publicItem is not null)
                        ObservationInput.SetPublic(observation, publicItem);
                    else
                        ObservationInput.SetPrivate(observation, snapshot.Name, snapshot.Artist,
                            snapshot.DurationSeconds, snapshot.ImageUrl, new TrackObservationMetadata
                            {
                                ArtistIdentities = snapshot.ArtistIdentities, Isrc = snapshot.Isrc, Album = snapshot.AlbumName
                            });
                    identityBatch.Refresh(observation);
                    if (observation.MatchStatus != TrackMatchingStatuses.NotMusic
                        && !ObservationInput.HasReviewedResult(observation))
                    {
                        var source = publicItem ?? remainingVerified?.GetValueOrDefault(snapshot.Id);
                        if (ProviderCatalogPolicy.IsVerified(source, DateTimeOffset.UtcNow))
                        {
                            // The verified association's foreign key supplies the track ID.
                            observation.TrackId = source!.TrackId;
                            ObservationInput.RecordMatch(observation, new(ObservationMatchKind.ExactProvider, source.Id));
                            observation.AcceptedCandidateId = null;
                        }
                        else
                        {
                            var verifiedSnapshot = snapshot with
                            {
                                ProviderCatalogItemId = publicItem?.Id, ProviderCatalogRevision = publicItem?.Revision
                            };
                            var (canonical, identity) = await trackResolver.ResolveWithEvidenceAsync(
                                verifiedSnapshot, now, cancellationToken, account.UserId, identityBatch);
                            if (identity?.SupportingObservationId != observation.Id)
                            {
                                var provenance = identity?.Provenance(identity.Kind == TrackIdentityMatchKind.ExactSource
                                    ? ObservationMatchKind.ExactProvider : ObservationMatchKind.LocalMetadata)
                                    ?? new(ObservationMatchKind.OwnerSource);
                                ObservationInput.RecordMatch(observation, provenance);
                                observation.AcceptedCandidateId = null;
                            }
                            observation.TrackId = canonical.Id;
                        }
                        observation.MatchStatus = TrackMatchingStatuses.Matched;
                    }
                    observation.UpdatedAt = now;
                    identityBatch.Refresh(observation);
                    ids = (observation.TrackId, observation.Id);
                    cache.Add(snapshot.Id, ids);
                }
                tracks.Add(new PlaylistRemoteTrack(snapshot.Id, ids.TrackId, ids.ObservationId,
                    snapshot.Name, item.Position));
            }
            return membership with
            {
                Tracks = tracks,
                SpotifyCatalogContinuationLinks = continuations
            };
        }, cancellationToken, () => validateProvenance!());
    }

    private static PlatformApiException IncompletePlaylist()
        => new("incomplete_playlist", "The platform returned an incomplete playlist. Its missing items were not treated as removals.", 503);

    public Task<string?> ResolveAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
        => ResolveCoreAsync(account, entry, allowSearch: true, cancellationToken);

    public Task<string?> ResolveAsync(PlatformAccountContext account, PlaylistEntry entry,
        Func<string, bool> canSelect, CancellationToken cancellationToken)
        => ResolveCoreAsync(account, entry, allowSearch: true, cancellationToken, canSelect);

    public Task<string?> ResolveConfirmedAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
        => ResolveCoreAsync(account, entry, allowSearch: false, cancellationToken);

    private async Task<string?> ResolveCoreAsync(
        PlatformAccountContext account, PlaylistEntry entry, bool allowSearch, CancellationToken cancellationToken,
        Func<string, bool>? canSelect = null)
    {
        _ = await RequireAccountAsync(account, cancellationToken);
        var searchProvider = searchProviders.OfType<SpotifySearchProvider>().Single();
        return await PlaylistDestinationIdentityResolver.ResolveAsync(dbContext, matchingOptions.Value,
            async (observationId, candidate, ct) => (await matchingService.CreateTrackFromMatchAsync(observationId, candidate, ct)).TrackId
                ?? throw new InvalidOperationException("Matching did not create a canonical track."),
            (observationId, trackId, ct) => playlistReconciler.ReconcileObservationAsync(observationId, trackId, ct),
            account, PlatformId, entry, async (observation, ct) =>
            {
                _ = await RequireAccountAsync(account, ct);
                return await searchProvider.SearchForPlaylistAsync(observation, ct);
            }, cancellationToken, allowSearch, canSelect);
    }

    public Task RenameAsync(
        PlatformAccountContext account, string playlistId, string name, CancellationToken cancellationToken)
        => RenameCoreAsync(account, playlistId, name, null, cancellationToken);

    public Task RenameAsync(
        PlatformAccountContext account, string playlistId, string name, string expectedName, CancellationToken cancellationToken)
        => RenameCoreAsync(account, playlistId, name,
            expectedName ?? throw new ArgumentNullException(nameof(expectedName)), cancellationToken);

    private async Task RenameCoreAsync(
        PlatformAccountContext account, string playlistId, string name, string? expectedName, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var validated = await GetValidatedAccountAsync(account, cancellationToken);
        string? ownerId;
        bool? isPublic;
        var complete = true;
        if (expectedName is null)
        {
            var playlist = await apiClient.GetPlaylistSyncReadSnapshotAsync(validated.AccessToken, playlistId, cancellationToken);
            (ownerId, isPublic, complete) = (playlist.OwnerId, playlist.IsPublic, playlist.IsComplete);
        }
        else
        {
            var playlist = await apiClient.GetPlaylistWriteMetadataAsync(validated.AccessToken, playlistId, cancellationToken);
            if (playlist.Name != expectedName)
                throw PlaylistWritePreflight.RemoteChanged();
            (ownerId, isPublic) = (playlist.Owner?.Id, playlist.IsPublic);
        }
        if (string.IsNullOrWhiteSpace(validated.Profile.Id) || ownerId != validated.Profile.Id)
            throw new PlatformApiException("spotify_playlist_not_owned", "Only the playlist owner can rename it.", 403);
        if (!complete)
            throw new PlatformApiException("spotify_playlist_incomplete_response",
                "Spotify playlist changed while Cantaro refreshed it. Retry the rename.", 409);
        var requiredScope = isPublic == true ? "playlist-modify-public" : "playlist-modify-private";
        if (!(validated.Scopes ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(requiredScope, StringComparer.Ordinal))
            throw new PlatformApiException("spotify_write_scope_required", "Reconnect Spotify with playlist write access.", 409);
        await apiClient.RenamePlaylistAsync(validated.AccessToken, playlistId, name, cancellationToken);
    }

    public Task DeleteAsync(PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        => throw new PlatformApiException("spotify_remote_delete_unsupported",
            "Spotify does not provide a playlist deletion API. Delete this playlist in Spotify, then confirm unlinking in Cantaro.", 409);

    private async Task<ValidatedAccount> GetValidatedAccountAsync(
        PlatformAccountContext account, CancellationToken cancellationToken)
    {
        var linkedAccount = await RequireAccountAsync(account, cancellationToken);
        // The token manager uses a tracked account. Reload it when another request
        // changed this connection in the same scope.
        var tracked = dbContext.ConnectedServiceAccounts.Local.FirstOrDefault(candidate =>
            candidate.Id == linkedAccount.Id);
        if (tracked is not null)
            await dbContext.Entry(tracked).ReloadAsync(cancellationToken);
        var token = await tokenManager.GetAccessTokenSnapshotAsync(account, false, cancellationToken);
        linkedAccount = await RequireAccountAsync(account, cancellationToken);
        if (linkedAccount.TokenVersion != token.Version)
            throw new PlatformApiException("spotify_account_changed",
                "The connected Spotify account changed. Reconnect the original account before syncing.", 409);
        if (_validatedAccount is { } cached
            && cached.UserId == account.UserId
            && cached.AccountId == linkedAccount.Id
            && cached.ExternalAccountId == linkedAccount.ExternalAccountId
            && cached.TokenVersion == token.Version
            && cached.AccessToken == token.Value)
            return _validatedAccount = cached with { Scopes = linkedAccount.Scopes };

        _validatedAccount = null;
        var profile = await apiClient.GetProfileAsync(token.Value, cancellationToken);
        if (!string.Equals(profile.AccountId ?? profile.Id, linkedAccount.ExternalAccountId, StringComparison.Ordinal))
            throw new PlatformApiException("spotify_account_changed",
                "The connected Spotify account changed. Reconnect the original account before syncing.", 409);
        return _validatedAccount = new ValidatedAccount(account.UserId, linkedAccount.Id,
            linkedAccount.ExternalAccountId, token.Version, token.Value, linkedAccount.Scopes, profile);
    }

    private async Task<ConnectedServiceAccount> RequireAccountAsync(
        PlatformAccountContext context, CancellationToken cancellationToken)
    {
        var linked = await dbContext.ConnectedServiceAccounts.AsNoTracking().SingleOrDefaultAsync(candidate =>
            candidate.Id == context.ConnectedServiceAccountId && candidate.UserId == context.UserId
            && candidate.Service == PlatformId && candidate.ConnectionState == "connected"
            && (context.ExpectedExternalAccountId == null
                || candidate.ExternalAccountId == context.ExpectedExternalAccountId), cancellationToken);
        if (linked is not null) return linked;
        _validatedAccount = null;
        throw new PlatformApiException("spotify_account_changed",
            "Reconnect the original Spotify account before syncing this playlist.", 409);
    }

    private sealed record ValidatedAccount(int UserId, int AccountId, string ExternalAccountId,
        long TokenVersion, string AccessToken, string? Scopes, SpotifyProfileResponse Profile)
    {
        public PlaylistReadAccount ReadAccount
            => new(new PlatformAccountContext(UserId, AccountId, ExternalAccountId), SpotifyService.ServiceName,
                ExternalAccountId, TokenVersion);
    }
}
