using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services.Spotify;

/// <summary>Reuses public recording identities and keeps account snapshots on their owner's observations.</summary>
public sealed class SpotifyTrackResolver
{
    private readonly ApplicationDbContext _dbContext;
    private readonly TrackIdentityResolver _identityResolver;

    public SpotifyTrackResolver(ApplicationDbContext dbContext, TrackIdentityResolver identityResolver)
    {
        _dbContext = dbContext;
        _identityResolver = identityResolver;
    }

    public SpotifyTrackResolver(ApplicationDbContext dbContext) : this(dbContext, new TrackIdentityResolver(dbContext)) { }

    public async Task<Track> ResolveAsync(SpotifyTrackSnapshot snapshot, DateTimeOffset now,
        CancellationToken cancellationToken, int? ownerUserId = null)
        => (await ResolveWithEvidenceAsync(snapshot, now, cancellationToken, ownerUserId)).Track;

    internal async Task<(Track Track, TrackIdentityMatch? Identity)> ResolveWithEvidenceAsync(
        SpotifyTrackSnapshot snapshot, DateTimeOffset now, CancellationToken cancellationToken, int? ownerUserId,
        TrackIdentityResolver.OwnerObservationBatch? batch = null)
    {
        var associations = new ProviderRecordingAssociations(_dbContext);
        var verified = await associations.FindUsableAsync(SpotifyService.ServiceName, snapshot.Id, cancellationToken);
        if (verified is not null)
        {
            var verifiedTrack = await LoadTrackAsync(verified.TrackId!.Value, cancellationToken);
            return (verifiedTrack, ExactMatch(verifiedTrack, verified));
        }

        var candidate = new TrackMatchSearchCandidate { CandidateSource = SpotifyService.ServiceName,
            ExternalId = snapshot.Id, Title = snapshot.Name, ProviderCatalogItemId = snapshot.ProviderCatalogItemId,
            ProviderCatalogRevision = snapshot.ProviderCatalogRevision };
        var publicItem = await associations.LoadCandidateAsync(candidate, cancellationToken);
        if (publicItem is not null && await associations.RevalidateExactAsync(publicItem, cancellationToken) is { } revalidated)
            return (revalidated, ExactMatch(revalidated, publicItem));

        var facts = ProviderCatalogPolicy.ReadFacts(publicItem, now);
        var existing = await _identityResolver.ResolveExistingAsync(new TrackIdentityQuery(
            SpotifyService.ServiceName, snapshot.Id, facts?.Title ?? snapshot.Name,
            facts is null ? snapshot.Artist : facts.Artist,
            facts is null ? snapshot.DurationSeconds : facts.DurationSeconds,
            facts is null ? snapshot.Isrc : facts.Isrc,
            MusicBrainzRecordingId: facts?.MusicBrainzRecordingId,
            ArtistCredits: facts is null ? snapshot.ArtistNames : facts.ArtistCredits.Select(credit => credit.Name).ToArray(),
            OwnerUserId: ownerUserId), cancellationToken, batch);
        var track = existing?.Track;
        if (track is null)
        {
            var song = new Song { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
            track = new Track { Id = Guid.NewGuid(), CreatedAt = now, UpdatedAt = now };
            _dbContext.AddRange(song, track, new SongTrack { SongId = song.Id, Song = song, TrackId = track.Id, Track = track });
        }

        // References are attached only at an application-token acquisition boundary.
        // Reloading validates their key, revision and lease. Account response fields
        // do not become public metadata.
        if (publicItem is not null)
        {
            var independent = ProviderCatalogPolicy.SharedFacts(track, now);
            // The public provider response establishes the origin recording,
            // rather than copying the importing account's fields or credits.
            if (await associations.TryAssociateAsync(track, publicItem, independent,
                providerOrigin: existing is null, cancellationToken))
                return (track, ExactMatch(track, publicItem));
        }
        return (track, existing);
    }

    private static TrackIdentityMatch ExactMatch(Track track, ProviderCatalogItem item) =>
        new(track, TrackIdentityMatchKind.ExactSource, "Matched a current verified public provider association.", item);

    private async Task<Track> LoadTrackAsync(Guid id, CancellationToken ct) =>
        _dbContext.Tracks.Local.FindEntry(id)?.Entity
        ?? await _dbContext.Tracks.Include(track => track.ProviderItems)
            .Include(track => track.ArtistCredits).SingleAsync(track => track.Id == id, ct);
}
