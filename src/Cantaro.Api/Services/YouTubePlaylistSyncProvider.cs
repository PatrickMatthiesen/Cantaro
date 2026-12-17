using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services;

public sealed class YouTubePlaylistSyncProvider(
    ApplicationDbContext dbContext,
    YouTubeService youtubeService,
    TrackMatchQueue matchQueue,
    TrackMatchingService matchingService,
    PlaylistCanonicalReconciliationService playlistReconciler,
    IOptions<TrackMatchingOptions> matchingOptions) : IPlaylistSyncProvider
{
    public string PlatformId => "youtube";

    public async Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
        PlatformAccountContext account, CancellationToken cancellationToken)
        => (await youtubeService.GetPlaylistsAsync(account, cancellationToken))
            .Select(item => new PlaylistRemoteCatalogItem(item.Id, item.Title)).ToList();

    public async Task<PlaylistRemoteSnapshot> ReadAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
    {
        var raw = await youtubeService.GetSyncReadSnapshotAsync(account, playlistId, cancellationToken);
        if (!raw.IsComplete)
            throw new PlatformApiException("incomplete_playlist", "The platform returned an incomplete playlist. Its missing items were not treated as removals.", 503);
        account = account with { ExpectedExternalAccountId = raw.Account.ExternalAccountId };
        Func<Task>? validateProvenance = null;
        return await PlaylistReadIngestion.RunAsync(dbContext, raw.Account, async readDb =>
        {
            var bound = await PlaylistDestinationReadBindings.BindReadAsync(readDb, account, PlatformId, playlistId,
                raw.Items.Select(item => new PlaylistRemoteTrack(item.ExternalId, null, null, item.Title,
                    item.Position, item.IsAvailable)).ToArray(), cancellationToken);
            validateProvenance = await PlaylistExportAttemptStore.GuardReadAsync(readDb, raw.Account, playlistId, bound, cancellationToken);
            var unboundIds = bound.Where(item => item.ReadScope is null
                && !item.ExternalId.StartsWith("!unavailable:", StringComparison.Ordinal))
                .Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
            var boundIds = bound.Where(item => item.ReadScope is not null
                && (item.TrackId is not null || item.ObservationId is not null))
                .Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
            var observations = await readDb.TrackObservations.Include(item => item.ProviderCatalogItem)
                .Where(item => item.OwnerUserId == account.UserId && item.SourceType == PlatformId
                    && (unboundIds.Contains(item.ExternalId)
                        || boundIds.Contains(item.ExternalId) && item.MatchStatus == TrackMatchingStatuses.NotMusic))
                .ToDictionaryAsync(item => item.ExternalId, StringComparer.Ordinal, cancellationToken);
            var rejectedBindings = observations.Values.Where(item => boundIds.Contains(item.ExternalId)
                && item.MatchStatus == TrackMatchingStatuses.NotMusic)
                .ToDictionary(item => item.ExternalId, item => item.Id, StringComparer.Ordinal);
            var publicIds = raw.Items.Where(item => item.IsAvailable && bound[item.Position].ReadScope is null)
                .Select(item => item.ProviderCatalogItemId).OfType<Guid>().Distinct().ToArray();
            var publicItems = await readDb.ProviderCatalogItems.Where(item => publicIds.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, cancellationToken);
            var existingObservationIds = observations.Values.Select(item => item.Id).ToArray();
            var queued = await readDb.TrackMatchQueueItems.Where(item => existingObservationIds.Contains(item.TrackObservationId))
                .Select(item => item.TrackObservationId).ToHashSetAsync(cancellationToken);
            var reconciliations = new Dictionary<Guid, Guid?>();
            var tracks = new List<PlaylistRemoteTrack>(raw.Items.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unavailableIdentities = new Dictionary<string, (Guid? TrackId, Guid? ObservationId)>(StringComparer.Ordinal);
            var enqueue = new HashSet<Guid>();
            var now = DateTimeOffset.UtcNow;
            var associations = new ProviderRecordingAssociations(readDb, matchingOptions.Value);
            await associations.LoadReuseEvidenceAsync(observations.Values, account.UserId, cancellationToken);
            var verifiedSources = await readDb.ProviderCatalogItems.AsNoTracking()
                .Where(item => item.SourceType == PlatformId && unboundIds.Contains(item.ExternalId))
                .ToDictionaryAsync(item => item.ExternalId, StringComparer.Ordinal, cancellationToken);

            // Capture unreadable occurrences before a readable duplicate can modify their identity.
            foreach (var id in bound.Where(item => !item.IsAvailable && item.ReadScope is null)
                .Select(item => item.ExternalId).Distinct(StringComparer.Ordinal))
            {
                if (!observations.TryGetValue(id, out var observation)) continue;
                if (observation.TrackId is null
                    || await associations.CanReuseObservationResultAsync(observation, account.UserId, cancellationToken))
                    unavailableIdentities.Add(id, (observation.TrackId, observation.Id));
            }
            foreach (var item in raw.Items)
            {
                var binding = bound[item.Position];
                if (!item.IsAvailable)
                {
                    var existing = binding.ReadScope is null ? unavailableIdentities.GetValueOrDefault(item.ExternalId)
                        : (binding.TrackId, binding.ObservationId);
                    if (existing.TrackId is not null && rejectedBindings.ContainsKey(item.ExternalId)) existing = (null, null);
                    tracks.Add(MapUnavailableItem(item, existing.TrackId, existing.ObservationId));
                    continue;
                }
                if (binding.ReadScope is not null)
                {
                    tracks.Add(rejectedBindings.TryGetValue(item.ExternalId, out var rejectedId)
                        ? new PlaylistRemoteTrack(item.ExternalId, null, rejectedId, item.Title, item.Position)
                        : binding);
                    continue;
                }
                var observation = observations.GetValueOrDefault(item.ExternalId);
                if (seen.Add(item.ExternalId))
                {
                    var parsed = TrackMetadataParser.Parse(item.Title, item.Artist);
                    var displayArtist = parsed.DisplayArtist ?? item.Artist;
                    observation ??= new TrackObservation
                    {
                        Id = Guid.NewGuid(), OwnerUserId = account.UserId, SourceType = PlatformId, ExternalId = item.ExternalId,
                        Title = parsed.DisplayTitle, MatchStatus = TrackMatchingStatuses.Pending,
                        CreatedAt = now
                    };
                    if (readDb.Entry(observation).State == EntityState.Detached)
                        readDb.TrackObservations.Add(observation);
                    if (item.ProviderCatalogItemId is { } publicId)
                    {
                        var publicItem = publicItems[publicId];
                        ObservationInput.SetPublic(observation, publicItem);
                    }
                    else
                    {
                        ObservationInput.SetPrivate(observation, parsed.DisplayTitle, displayArtist,
                            item.DurationSeconds, item.ThumbnailUrl, new TrackObservationMetadata
                            {
                                OriginalTitle = item.Title, OriginalArtist = item.Artist,
                                ChannelTitle = item.Artist, Description = item.Description
                            });
                    }
                    observation.UpdatedAt = now;
                    if (await associations.RefreshObservationResultAsync(observation, cancellationToken,
                            reconcile: (id, trackId) =>
                            {
                                if (trackId is null || ObservationInput.Read(observation, account.UserId, now) is not null)
                                    reconciliations[id] = trackId;
                            },
                            privateSource: verifiedSources.GetValueOrDefault(item.ExternalId),
                            queued: queued.Contains(observation.Id)))
                        enqueue.Add(observation.Id);
                    observations[item.ExternalId] = observation;
                }
                tracks.Add(new PlaylistRemoteTrack(item.ExternalId, observation!.TrackId,
                    observation.Id, item.Title, item.Position));
            }
            await new PlaylistCanonicalReconciliationService(readDb)
                .ReconcileObservationsAsync(account.UserId, reconciliations, cancellationToken);
            await readDb.SaveChangesAsync(cancellationToken);
            await matchQueue.ForContext(readDb).EnqueueManyAsync(enqueue, cancellationToken);
            return new PlaylistRemoteSnapshot(raw.Id, raw.Name, tracks, raw.Revision, raw.IsComplete,
                raw.UnavailableItemCount);
        }, cancellationToken, () => validateProvenance!());
    }

    internal static PlaylistRemoteTrack MapUnavailableItem(
        YouTubeService.SyncReadItem item, Guid? existingTrackId, Guid? existingObservationId)
        => new(item.ExternalId, existingTrackId, existingObservationId, item.Title, item.Position,
            IsAvailable: false);

    public Task<string?> ResolveAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
        => ResolveCoreAsync(account, entry, allowSearch: true, cancellationToken);

    public Task<string?> ResolveConfirmedAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
        => ResolveCoreAsync(account, entry, allowSearch: false, cancellationToken);

    private async Task<string?> ResolveCoreAsync(
        PlatformAccountContext account, PlaylistEntry entry, bool allowSearch, CancellationToken cancellationToken)
    {
        await youtubeService.ValidateSyncAccountAsync(account, cancellationToken);
        return await PlaylistDestinationIdentityResolver.ResolveAsync(dbContext, matchingOptions.Value,
            async (observationId, candidate, ct) => (await matchingService.CreateTrackFromMatchAsync(observationId, candidate, ct)).TrackId
                ?? throw new InvalidOperationException("Matching did not create a canonical track."),
            (observationId, trackId, ct) => playlistReconciler.ReconcileObservationAsync(observationId, trackId, ct),
            account, PlatformId, entry,
            async (observation, ct) =>
            {
                await youtubeService.ValidateSyncAccountAsync(account, ct);
                return await youtubeService.SearchVideoCandidatesAsync(account, observation, ct);
            },
            cancellationToken, allowSearch);
    }

    public Task RenameAsync(
        PlatformAccountContext account, string playlistId, string name, CancellationToken cancellationToken)
        => youtubeService.RenamePlaylistForSyncAsync(account, playlistId, name, cancellationToken);

    public Task RenameAsync(
        PlatformAccountContext account, string playlistId, string name, string expectedName, CancellationToken cancellationToken)
        => youtubeService.RenamePlaylistForSyncAsync(account, playlistId, name, cancellationToken,
            expectedName ?? throw new ArgumentNullException(nameof(expectedName)));

    public Task DeleteAsync(
        PlatformAccountContext account, string playlistId, CancellationToken cancellationToken)
        => youtubeService.DeletePlaylistForSyncAsync(account, playlistId, cancellationToken);
}
