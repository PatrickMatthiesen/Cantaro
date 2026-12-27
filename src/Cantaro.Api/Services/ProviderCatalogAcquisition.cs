using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Cantaro.Api.Services.Spotify;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>Creates trusted catalog records only from provider API responses observed here.</summary>
public sealed class ProviderCatalogAcquisition(
    ProviderCatalogStore store,
    SpotifyApiClient spotifyApi,
    SpotifyCatalogTokenProvider spotifyTokens,
    TimeProvider clock)
{
    public Task<ProviderCatalogItem?> EnsureSpotifyAsync(string externalId, CancellationToken ct)
        => EnsureSpotifyAsync(externalId, null, ct);

    internal Task<ProviderCatalogItem?> EnsureSpotifyAsync(ProviderCatalogItem expected, CancellationToken ct)
        => EnsureSpotifyAsync(expected.ExternalId, expected, ct);

    internal DateTimeOffset GetUtcNow() => clock.GetUtcNow();

    private async Task<ProviderCatalogItem?> EnsureSpotifyAsync(string externalId, ProviderCatalogItem? expected,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(externalId)) return null;
        var existing = await store.FindAsync("spotify", externalId, ct);
        var now = clock.GetUtcNow();
        if (expected is not null && (existing is null || existing.Id != expected.Id || existing.TrackId != expected.TrackId
            || existing.Revision != expected.Revision || existing.AssociationRevision != expected.AssociationRevision
            || existing.VisibilityState != CatalogVisibility.Public)) return null;
        if (ProviderCatalogPolicy.IsUsable(existing, now)) return existing;
        if (expected is not null && !SpotifyPlaylistCatalogRefresh.IsExpiredPublicItem(existing!, now)) return null;
        if (!spotifyTokens.IsConfigured) return null;

        string? token;
        try { token = await spotifyTokens.GetAccessTokenAsync(ct, retryRateLimit: expected is null); }
        catch (Exception ex) when (IsFailedSpotifyCheck(ex, ct)) { return null; }
        if (string.IsNullOrWhiteSpace(token)) return null;

        SpotifyTrackSnapshot? snapshot;
        try
        {
            snapshot = await spotifyApi.GetTrackAsync(token, externalId, ct);
        }
        catch (PlatformApiException ex) when (ex.StatusCode == StatusCodes.Status404NotFound)
        {
            snapshot = null;
        }
        catch (Exception ex) when (IsFailedSpotifyCheck(ex, ct))
        {
            // A failed check does not extend the prior verification lease.
            return null;
        }
        if (snapshot is not null && snapshot.Id == externalId) return await StoreSpotifyFactsAsync(snapshot, ct);
        await store.MarkWithdrawnAsync("spotify", externalId, ct);
        return null;
    }

    private static bool IsFailedSpotifyCheck(Exception ex, CancellationToken ct)
        => ex is PlatformApiException or HttpRequestException or IOException or JsonException
            || ex is OperationCanceledException && !ct.IsCancellationRequested;

    internal async Task<Dictionary<string, ProviderCatalogItem>> FindCurrentSpotifyItemsAsync(
        ApplicationDbContext db, string[] externalIds, CancellationToken ct)
    {
        if (externalIds.Length == 0) return new(StringComparer.Ordinal);
        var items = await db.ProviderCatalogItems.Where(item => item.SourceType == SpotifyService.ServiceName
            && externalIds.Contains(item.ExternalId)).ToListAsync(ct);
        var now = clock.GetUtcNow();
        return items.Where(item => ProviderCatalogPolicy.ReadFacts(item, now) is not null)
            .ToDictionary(item => item.ExternalId, StringComparer.Ordinal);
    }

    internal async Task<IReadOnlyList<SpotifyTrackSnapshot>> RecordSpotifySearchResponseAsync(
        IReadOnlyList<SpotifyTrackSnapshot> snapshots, IReadOnlySet<string>? excludedIds, CancellationToken ct)
    {
        var candidates = snapshots.Where(snapshot => excludedIds?.Contains(snapshot.Id) != true)
            .DistinctBy(snapshot => snapshot.Id, StringComparer.Ordinal).ToArray();
        if (candidates.Length == 0) return [];

        var items = await store.RecordSpotifySearchBatchAsync(
            candidates.Select(snapshot => (snapshot.Id, GetSpotifyFacts(snapshot))).ToArray(), ct);
        var itemsById = items.ToDictionary(item => item.ExternalId, StringComparer.Ordinal);
        var verified = new List<SpotifyTrackSnapshot>(items.Count);
        foreach (var snapshot in candidates)
            if (itemsById.TryGetValue(snapshot.Id, out var item))
                verified.Add(snapshot with { ProviderCatalogItemId = item.Id, ProviderCatalogRevision = item.Revision });
        return verified;
    }

    internal Task RecordSpotifyArtistArtworkAsync(IReadOnlyList<SpotifyTrackSnapshot> tracks, CancellationToken ct)
        => store.RecordSpotifyArtistArtworkAsync(tracks, ct);

    internal async Task<SpotifySearchValidation> ValidateSpotifySearchSnapshotsAsync(
        IReadOnlyList<SpotifyTrackSnapshot> snapshots, CancellationToken ct)
    {
        if (snapshots.Count == 0) return new(snapshots, false, null);
        var referencedIds = snapshots.Where(snapshot => snapshot.ProviderCatalogItemId is not null
                && snapshot.ProviderCatalogRevision is not null)
            .Select(snapshot => snapshot.Id).Distinct(StringComparer.Ordinal).ToArray();
        var items = await store.FindManyAsync("spotify", referencedIds, ct);
        var byExternalId = items.ToDictionary(item => item.ExternalId, StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        var current = new List<SpotifyTrackSnapshot>(snapshots.Count);
        var requiresRefresh = false;
        HashSet<string>? withdrawnIds = null;
        foreach (var snapshot in snapshots)
        {
            if (snapshot.ProviderCatalogItemId is null || snapshot.ProviderCatalogRevision is null
                || !byExternalId.TryGetValue(snapshot.Id, out var item)
                || item.Id != snapshot.ProviderCatalogItemId) continue;
            if (item.VisibilityState == CatalogVisibility.Withdrawn)
            {
                (withdrawnIds ??= new(StringComparer.Ordinal)).Add(snapshot.Id);
                continue;
            }
            if (SpotifyPlaylistCatalogRefresh.IsExpiredPublicItem(item, now))
            {
                requiresRefresh = true;
                continue;
            }
            if (ProviderCatalogPolicy.ReadFacts(item, now) is not { } facts) continue;
            // The cached query retains its result IDs. Display and identity facts
            // come from the current independently acquired record, including when
            // another import has refreshed it. This read never renews its lease.
            current.Add(snapshot with { Name = facts.Title, Artist = facts.Artist ?? string.Empty,
                ArtistNames = facts.ArtistCredits.Select(credit => credit.Name).ToArray(),
                ArtistIdentities = facts.ArtistCredits, AlbumName = facts.Albums.FirstOrDefault(),
                ImageUrl = facts.ThumbnailUrl,
                ExternalUrl = facts.ProviderUrl ?? $"https://open.spotify.com/track/{Uri.EscapeDataString(item.ExternalId)}",
                AlbumUrl = null, DurationSeconds = facts.DurationSeconds ?? 0, Isrc = facts.Isrc,
                ProviderCatalogRevision = item.Revision });
        }
        return new(current, requiresRefresh, withdrawnIds);
    }

    internal sealed record SpotifySearchValidation(
        IReadOnlyList<SpotifyTrackSnapshot> Current, bool RequiresRefresh, IReadOnlySet<string>? WithdrawnIds);

    private Task<ProviderCatalogItem> StoreSpotifyFactsAsync(SpotifyTrackSnapshot snapshot, CancellationToken ct)
        => store.RecordVerifiedAsync(SpotifyService.ServiceName, snapshot.Id, CatalogVerificationMethods.SpotifyApplication,
            GetSpotifyFacts(snapshot), ct);

    private static ProviderCatalogFacts GetSpotifyFacts(SpotifyTrackSnapshot snapshot)
    {
        var parsed = TrackMetadataParser.Parse(snapshot.Name, snapshot.Artist);
        return new ProviderCatalogFacts
        {
            Title = snapshot.Name, Artist = snapshot.Artist,
            Albums = string.IsNullOrWhiteSpace(snapshot.AlbumName) ? [] : [snapshot.AlbumName],
            ThumbnailUrl = snapshot.ImageUrl, ProviderUrl = snapshot.ExternalUrl,
            DurationSeconds = snapshot.DurationSeconds, Isrc = snapshot.Isrc,
            ProviderDate = snapshot.AlbumReleaseDate,
            ArtistCredits = snapshot.ArtistIdentities,
            VersionFlags = TrackVersionClassifier.Infer(parsed)
        };
    }

    internal Task<ProviderCatalogItem> RecordMusicBrainzResponseAsync(MusicBrainzRecordingMatch match, CancellationToken ct)
    {
        var parsed = TrackMetadataParser.Parse(match.Title, match.Artist);
        return store.RecordVerifiedAsync("musicbrainz", match.ExternalId, CatalogVerificationMethods.MusicBrainz,
            new ProviderCatalogFacts
            {
                Title = match.Title, Artist = match.Artist, DurationSeconds = match.DurationSeconds,
                Isrc = match.Isrc, MusicBrainzRecordingId = match.MbidRecording ?? match.ExternalId,
                ProviderDate = match.FirstReleaseDate,
                ArtistCredits = match.ArtistIdentities,
                VersionFlags = TrackVersionClassifier.Infer(parsed)
            }, ct);
    }

}
