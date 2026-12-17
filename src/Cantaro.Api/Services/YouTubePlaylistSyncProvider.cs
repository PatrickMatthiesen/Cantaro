using System.Text.Json;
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
        await youtubeService.ValidateSyncAccountAsync(account, cancellationToken);
        Func<Task>? validateProvenance = null;
        return await PlaylistReadIngestion.RunAsync(dbContext, raw.Account, async readDb =>
        {
            var bound = await PlaylistDestinationReadBindings.BindReadAsync(readDb, account, PlatformId, playlistId,
                raw.Items.Select(item => new PlaylistRemoteTrack(item.ExternalId, null, null, item.Title,
                    item.Position, item.IsAvailable)).ToArray(), cancellationToken);
            validateProvenance = await PlaylistExportAttemptStore.GuardReadAsync(readDb, raw.Account, playlistId, bound, cancellationToken);
            var rejectedBindings = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var keys in bound.Where(item => item.ReadScope is not null
                && (item.TrackId is not null || item.ObservationId is not null)).Select(item => item.ExternalId)
                .Distinct(StringComparer.Ordinal).ToArray().Chunk(256))
            {
                var rejected = await readDb.TrackObservations.AsNoTracking().Where(item =>
                        item.OwnerUserId == account.UserId && item.SourceType == PlatformId
                        && item.MatchStatus == TrackMatchingStatuses.NotMusic && keys.Contains(item.ExternalId))
                    .Select(item => new { item.ExternalId, item.Id }).ToListAsync(cancellationToken);
                foreach (var item in rejected) rejectedBindings.Add(item.ExternalId, item.Id);
            }
            var tracks = new List<PlaylistRemoteTrack>(raw.Items.Count);
            var cache = new Dictionary<string, TrackObservation>(StringComparer.Ordinal);
            var unavailableIdentityCache = new Dictionary<string, (Guid? TrackId, Guid? ObservationId)>(StringComparer.Ordinal);
            // A readable occurrence of the same video can create or refresh an
            // observation. Capture unavailable identities before that happens.
            foreach (var id in bound.Where(item => !item.IsAvailable && item.ReadScope is null)
                .Select(item => item.ExternalId).Distinct(StringComparer.Ordinal))
                unavailableIdentityCache.Add(id, await FindExistingUnavailableIdentityAsync(readDb, account, id, cancellationToken));
            var enqueue = new HashSet<Guid>();
            var now = DateTimeOffset.UtcNow;
            var associations = new ProviderRecordingAssociations(readDb, matchingOptions.Value);
            var readReconciler = new PlaylistCanonicalReconciliationService(readDb);
            foreach (var item in raw.Items)
            {
                var binding = bound[item.Position];
                if (!item.IsAvailable)
                {
                    var existing = binding.ReadScope is null ? unavailableIdentityCache[item.ExternalId]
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
                if (!cache.TryGetValue(item.ExternalId, out var observation))
                {
                    observation = readDb.TrackObservations.Local.FirstOrDefault(existing =>
                        existing.OwnerUserId == account.UserId && existing.SourceType == PlatformId && existing.ExternalId == item.ExternalId)
                        ?? await readDb.TrackObservations.SingleOrDefaultAsync(existing =>
                            existing.OwnerUserId == account.UserId && existing.SourceType == PlatformId && existing.ExternalId == item.ExternalId,
                            cancellationToken);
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
                        var publicItem = await readDb.ProviderCatalogItems.SingleAsync(i => i.Id == publicId, cancellationToken);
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
                    if (await associations.RefreshObservationResultAsync(observation, readReconciler, cancellationToken))
                        enqueue.Add(observation.Id);
                    cache.Add(item.ExternalId, observation);
                }
                tracks.Add(new PlaylistRemoteTrack(item.ExternalId, observation.TrackId,
                    observation.Id, item.Title, item.Position));
            }
            await youtubeService.ValidateSyncAccountAsync(account, cancellationToken);
            await readDb.SaveChangesAsync(cancellationToken);
            var readQueue = matchQueue.ForContext(readDb);
            foreach (var observationId in enqueue)
                await readQueue.EnqueueAsync(observationId, cancellationToken);
            return new PlaylistRemoteSnapshot(raw.Id, raw.Name, tracks, raw.Revision, raw.IsComplete,
                raw.UnavailableItemCount);
        }, cancellationToken, () => validateProvenance!());
    }

    private async Task<(Guid? TrackId, Guid? ObservationId)> FindExistingUnavailableIdentityAsync(
        ApplicationDbContext readDb, PlatformAccountContext account, string externalId, CancellationToken cancellationToken)
    {
        if (externalId.StartsWith("!unavailable:", StringComparison.Ordinal)) return (null, null);
        var observation = await readDb.TrackObservations.AsNoTracking().Include(existing => existing.ProviderCatalogItem).SingleOrDefaultAsync(existing =>
                existing.OwnerUserId == account.UserId && existing.SourceType == PlatformId && existing.ExternalId == externalId,
                cancellationToken);
        if (observation is null) return (null, null);
        if (observation.TrackId is null) return (null, observation.Id);
        return await new ProviderRecordingAssociations(readDb, matchingOptions.Value)
            .CanReuseObservationResultAsync(observation, account.UserId, cancellationToken)
            ? (observation.TrackId, observation.Id) : (null, null);
    }

    internal static PlaylistRemoteTrack MapUnavailableItem(
        YouTubeService.SyncReadItem item, Guid? existingTrackId, Guid? existingObservationId)
        => new(item.ExternalId, existingTrackId, existingObservationId, item.Title, item.Position,
            IsAvailable: false);

    public async Task<string?> ResolveAsync(
        PlatformAccountContext account, PlaylistEntry entry, CancellationToken cancellationToken)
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
            cancellationToken);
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
