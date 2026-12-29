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
    IOptions<TrackMatchingOptions> matchingOptions) : IPlaylistSyncProvider, IPlaylistSnapshotSource
{
    public string PlatformId => "youtube";

    public async Task<IReadOnlyList<PlaylistRemoteCatalogItem>> ListPlaylistsAsync(
        PlatformAccountContext account, CancellationToken cancellationToken)
        => (await youtubeService.GetPlaylistsAsync(account, cancellationToken))
            .Select(item => new PlaylistRemoteCatalogItem(item.Id, item.Title)).ToList();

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
        var captured = await youtubeService.CaptureSyncReadSnapshotAsync(account, playlistId, cancellationToken);
        var raw = captured.Snapshot;
        if (!raw.IsComplete)
            throw new PlatformApiException("incomplete_playlist", "The platform returned an incomplete playlist. Its missing items were not treated as removals.", 503);
        await raw.Account.ValidateAsync(dbContext, cancellationToken);
        var tracks = raw.Items.Select(item => new PlaylistRemoteTrack(item.ExternalId, null, null, item.Title,
            item.Position, item.IsAvailable, RemoteItemId: item.PlaylistItemId)).ToArray();
        var membership = new PlaylistRemoteSnapshot(raw.Id, raw.Name, tracks, raw.Revision, raw.IsComplete,
            raw.UnavailableItemCount) { ArtworkUrl = raw.ArtworkUrl };
        return new(raw.Account, membership,
            (syncingMappingId, entries, ct) => MaterializeAsync(captured, membership, syncingMappingId, entries, ct));
    }

    private async Task<PlaylistRemoteSnapshot> MaterializeAsync(YouTubeService.SyncReadCapture captured,
        PlaylistRemoteSnapshot membership, Guid? syncingMappingId, PlaylistReadEntries? entries,
        CancellationToken cancellationToken)
    {
        var raw = await youtubeService.MaterializeSyncReadCatalogAsync(captured, cancellationToken);
        var account = raw.Account.Context;
        var playlistId = membership.Id;
        var localEntries = entries is null ? null : await entries.GetAsync(cancellationToken);
        Func<Task>? validateProvenance = null;
        return await PlaylistReadIngestion.RunWithTrackMatchingAsync(dbContext, raw.Account, async readDb =>
        {
            var sourceSlots = new HashSet<int>();
            var bound = await PlaylistDestinationReadBindings.BindReadAsync(readDb, account, PlatformId, playlistId,
                membership.Tracks, cancellationToken, sourceSlots, syncingMappingId: syncingMappingId, localEntries: localEntries,
                receipt: entries?.Receipt);
            validateProvenance = await PlaylistExportAttemptStore.GuardReadAsync(readDb, raw.Account, playlistId, bound, cancellationToken);
            var unboundIds = bound.Where(item => item.ReadScope is null
                && !item.ExternalId.StartsWith("!unavailable:", StringComparison.Ordinal))
                .Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
            // Only admit catalog IDs supplied by videos.list during this read.
            var independentlyReadIds = bound.Where(item => item.IsAvailable && item.ReadScope is null)
                .Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
            var recoveryIds = raw.Items.Where(item => item.IsAvailable && item.ProviderCatalogItemId is not null
                && bound[item.Position].ReadScope?.Held is null
                && sourceSlots.Contains(item.Position) && !independentlyReadIds.Contains(item.ExternalId))
                .Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
            var boundIds = bound.Where(item => item.ReadScope is not null
                && (item.TrackId is not null || item.ObservationId is not null))
                .Select(item => item.ExternalId).ToHashSet(StringComparer.Ordinal);
            var observations = new Dictionary<string, TrackObservation>(StringComparer.Ordinal);
            foreach (var ids in unboundIds.Chunk(256))
            {
                var rows = await readDb.TrackObservations.Include(item => item.ProviderCatalogItem)
                    .Where(item => item.OwnerUserId == account.UserId && item.SourceType == PlatformId
                        && ids.Contains(item.ExternalId))
                    .ToListAsync(cancellationToken);
                foreach (var row in rows) observations[row.ExternalId] = row;
            }
            var boundOnlyIds = boundIds.Except(unboundIds, StringComparer.Ordinal).ToArray();
            foreach (var ids in boundOnlyIds.Chunk(256))
            {
                var recoveryChunk = ids.Where(recoveryIds.Contains).ToArray();
                var rows = await readDb.TrackObservations.Include(item => item.ProviderCatalogItem)
                    .Where(item => item.OwnerUserId == account.UserId && item.SourceType == PlatformId
                        && ids.Contains(item.ExternalId)
                        && (item.MatchStatus == TrackMatchingStatuses.NotMusic || recoveryChunk.Contains(item.ExternalId)))
                    .ToListAsync(cancellationToken);
                foreach (var row in rows) observations[row.ExternalId] = row;
            }
            var rejectedBindings = observations.Values.Where(item => boundIds.Contains(item.ExternalId)
                && item.MatchStatus == TrackMatchingStatuses.NotMusic)
                .ToDictionary(item => item.ExternalId, item => item.Id, StringComparer.Ordinal);
            var publicIds = raw.Items.Where(item => item.IsAvailable
                    && bound[item.Position].ReadScope?.Held is null
                    && (bound[item.Position].ReadScope is null || recoveryIds.Contains(item.ExternalId)))
                .Select(item => item.ProviderCatalogItemId).OfType<Guid>().Distinct().ToArray();
            var publicItems = new Dictionary<Guid, ProviderCatalogItem>();
            foreach (var ids in publicIds.Chunk(256))
            {
                var rows = await readDb.ProviderCatalogItems.Where(item => ids.Contains(item.Id))
                    .ToListAsync(cancellationToken);
                foreach (var row in rows) publicItems[row.Id] = row;
            }
            var existingObservationIds = observations.Values.Select(item => item.Id).ToArray();
            var queued = new HashSet<Guid>();
            foreach (var ids in existingObservationIds.Chunk(256))
            {
                queued.UnionWith(await readDb.TrackMatchQueueItems
                    .Where(item => ids.Contains(item.TrackObservationId))
                    .Select(item => item.TrackObservationId)
                    .ToListAsync(cancellationToken));
            }
            var reconciliations = new Dictionary<Guid, Guid?>();
            var tracks = new List<PlaylistRemoteTrack>(raw.Items.Count);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unavailableIdentities = new Dictionary<string, (Guid? TrackId, Guid? ObservationId)>(StringComparer.Ordinal);
            var enqueue = new HashSet<Guid>();
            var recovered = new HashSet<Guid>();
            var now = DateTimeOffset.UtcNow;
            var associations = new ProviderRecordingAssociations(readDb, matchingOptions.Value);
            await associations.LoadReuseEvidenceAsync(observations.Values, account.UserId, cancellationToken);
            var verifiedSources = new Dictionary<string, ProviderCatalogItem>(StringComparer.Ordinal);
            foreach (var ids in unboundIds.Chunk(256))
            {
                var rows = await readDb.ProviderCatalogItems.AsNoTracking()
                    .Where(item => item.SourceType == PlatformId && ids.Contains(item.ExternalId))
                    .ToListAsync(cancellationToken);
                foreach (var row in rows) verifiedSources[row.ExternalId] = row;
            }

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
                if (binding.ReadScope?.Held is not null)
                {
                    tracks.Add(binding);
                    continue;
                }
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
                    if (sourceSlots.Contains(item.Position) && recoveryIds.Contains(item.ExternalId)
                        && observations.GetValueOrDefault(item.ExternalId) is { } reference
                        && binding.ObservationId == reference.Id
                        && item.ProviderCatalogItemId is { } catalogId
                        && publicItems.TryGetValue(catalogId, out var catalog)
                        && CanRecoverReference(reference, catalog, now))
                    {
                        ObservationInput.SetPublic(reference, catalog);
                        reference.UpdatedAt = now;
                        recovered.Add(reference.Id);
                    }
                    tracks.Add(rejectedBindings.TryGetValue(item.ExternalId, out var rejectedId)
                        ? new PlaylistRemoteTrack(item.ExternalId, null, rejectedId, item.Title, item.Position,
                            RemoteItemId: item.PlaylistItemId)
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
                    observation.Id, item.Title, item.Position, RemoteItemId: item.PlaylistItemId));
            }
            await new PlaylistCanonicalReconciliationService(readDb)
                .ReconcileObservationsAsync(account, playlistId, reconciliations, cancellationToken);
            await readDb.SaveChangesAsync(cancellationToken);
            var queue = matchQueue.ForContext(readDb);
            var trackMatchesQueued = await queue.EnqueueManyAsync(enqueue, cancellationToken);
            trackMatchesQueued |= await queue.EnqueueNewlyUsableAsync(recovered, matchingOptions.Value.MaximumAutomaticAttempts,
                cancellationToken);
            return (membership with { Tracks = tracks }, trackMatchesQueued);
        }, cancellationToken, () => validateProvenance!());
    }

    private static bool CanRecoverReference(TrackObservation reference, ProviderCatalogItem catalog, DateTimeOffset now)
        => reference is { TrackId: null, InputKind: ObservationInputKind.Reference,
                MatchStatus: TrackMatchingStatuses.Pending, AcceptedCandidateId: null }
            && (reference.MatchProvenanceJson is null
                || ObservationInput.ReadMatchProvenance(reference)?.Kind == ObservationMatchKind.Invalidated)
            && (reference.ProviderCatalogItemId is null || reference.ProviderCatalogItemId == catalog.Id)
            && catalog is { SourceType: "youtube", TrackId: null, AssociationState: RecordingAssociationState.Unknown,
                AssociationFactsRevision: null }
            && catalog.ExternalId == reference.ExternalId && ProviderCatalogPolicy.ReadFacts(catalog, now) is not null;

    internal static PlaylistRemoteTrack MapUnavailableItem(
        YouTubeService.SyncReadItem item, Guid? existingTrackId, Guid? existingObservationId)
        => new(item.ExternalId, existingTrackId, existingObservationId, item.Title, item.Position,
            IsAvailable: false, RemoteItemId: item.PlaylistItemId);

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
