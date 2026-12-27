using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Cantaro.Api.Services;

public class MusicLibraryQueryService(ApplicationDbContext dbContext)
{
    private readonly ApplicationDbContext _dbContext = dbContext;
    private static DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    private static readonly TimeSpan PlaylistEditDelay = TimeSpan.FromSeconds(30);

    public async Task<MusicLibraryResponse> GetLibraryAsync(int userId, CancellationToken cancellationToken)
    {
        var now = UtcNow;
        var publicSourceIds = ProviderCatalogPolicy.CurrentSources(_dbContext.ProviderCatalogItems, now).Select(item => item.Id);
        var playlists = await _dbContext.Playlists
            .AsNoTrackingWithIdentityResolution()
            .AsSplitQuery()
            .Include(playlist => playlist.ServiceMappings)
            .Include(playlist => playlist.Entries)
                .ThenInclude(entry => entry.Track)
                    .ThenInclude(track => track!.ProviderItems.Where(item => publicSourceIds.Contains(item.Id)))
            .Include(playlist => playlist.Entries)
                .ThenInclude(entry => entry.Track)
                    .ThenInclude(track => track!.ArtistCredits)
            .Include(playlist => playlist.Entries)
                .ThenInclude(entry => entry.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
            .Where(playlist => playlist.UserId == userId)
            .OrderBy(playlist => playlist.Name)
            .ToListAsync(cancellationToken);

        var trackIds = playlists.SelectMany(playlist => playlist.Entries)
            .Where(entry => entry.TrackId != null && IsMusicEntry(entry))
            .Select(entry => entry.TrackId!.Value).Distinct().ToArray();
        var anchors = await OwnedCandidateAnchorInput.LoadAsync(_dbContext, userId, trackIds, cancellationToken);
        var detached = await OwnedDetachedTrackInput.LoadAsync(_dbContext, userId, trackIds, now, cancellationToken);
        var versions = await _dbContext.PlaylistArtworks.Where(item => item.UserId == userId)
            .Select(item => new { item.PlaylistId, item.Version })
            .ToDictionaryAsync(item => item.PlaylistId, item => (Guid?)item.Version, cancellationToken);
        var accounts = await _dbContext.ConnectedServiceAccounts
            .Where(item => item.UserId == userId && item.ConnectionState != "disconnected")
            .Select(item => new { item.Id, item.ExternalAccountId })
            .ToDictionaryAsync(item => item.Id, item => (item.ExternalAccountId,
                PlatformPlaylistDto.AccountKey(item.Id, item.ExternalAccountId)), cancellationToken);
        var playlistDtos = playlists.Select(playlist =>
            MapPlaylist(playlist, versions.GetValueOrDefault(playlist.Id), accounts)).ToList();
        var songDtos = playlists
            .SelectMany(playlist => playlist.Entries
                .Where(IsMusicEntry)
                .Select(entry => new MusicLibraryEntryContext(playlist, entry)))
            .GroupBy(item => GetSongStableId(item.Entry))
            .Select(group => MapSong(group.Key, group, userId, now, anchors, detached))
            .OrderBy(song => song.Title)
            .ThenBy(song => song.Artist)
            .ToList();

        return new MusicLibraryResponse
        {
            Summary = new MusicLibrarySummaryDto
            {
                SongCount = songDtos.Count,
                PlaylistCount = playlistDtos.Count
            },
            Songs = songDtos,
            Playlists = playlistDtos
        };
    }

    private static MusicLibraryPlaylistDto MapPlaylist(Playlist playlist, Guid? version,
        IReadOnlyDictionary<int, (string ExternalId, string Key)> accounts)
    {
        return new MusicLibraryPlaylistDto
        {
            Id = playlist.Id.ToString(),
            Name = playlist.Name,
            Description = playlist.Description,
            CustomArtworkVersion = version,
            EntryCount = playlist.Entries.Count(IsMusicEntry),
            AllowDuplicateTracks = playlist.AllowDuplicateTracks,
            Services = playlist.ServiceMappings
                .Where(mapping => mapping.State != "unlinked" && !mapping.ServicePlaylistId.StartsWith("pending:", StringComparison.Ordinal))
                .OrderBy(mapping => mapping.Service)
                .Select(mapping =>
                {
                    var account = accounts.GetValueOrDefault(mapping.ConnectedServiceAccountId);
                    var current = mapping.State == "active" && mapping.UserId == playlist.UserId
                        && account.Key != null && account.ExternalId == mapping.ExternalAccountId;
                    return new MusicLibraryPlaylistServiceDto
                    {
                        Service = mapping.Service,
                        ServicePlaylistId = mapping.ServicePlaylistId,
                        ArtworkAccountKey = current ? account.Key : null,
                        ArtworkUrl = current ? mapping.ArtworkUrl : null,
                        LastSyncedAt = mapping.LastSyncedAt,
                        LastSyncStatus = mapping.LastSyncStatus
                    };
                })
                .ToList()
        };
    }

    private static bool IsMusicEntry(PlaylistEntry entry) =>
        entry.TrackObservation?.MatchStatus != TrackMatchingStatuses.NotMusic;

    public async Task<MusicLibrarySongDto?> LookupSongAsync(
        int userId,
        string source,
        string externalId,
        CancellationToken cancellationToken)
    {
        const string youtube = "youtube";
        externalId = externalId.Trim();
        if (!string.Equals(source.Trim(), youtube, StringComparison.OrdinalIgnoreCase) || externalId.Length == 0)
        {
            return null;
        }

        var now = UtcNow;
        var userMusicEntries = _dbContext.PlaylistEntries
            .AsNoTracking()
            .Where(entry => entry.Playlist!.UserId == userId
                && (entry.TrackObservation == null
                    || entry.TrackObservation.MatchStatus != TrackMatchingStatuses.NotMusic));
        var publicSources = ProviderCatalogPolicy.CurrentSources(_dbContext.ProviderCatalogItems, now);
        var publicMatches = publicSources
            .Where(item => item.SourceType == youtube && item.ExternalId == externalId
                && userMusicEntries.Any(entry => entry.TrackId == item.TrackId))
            .Select(item => new { item.TrackId, ObservationId = (Guid?)null });
        var ownedMatches = userMusicEntries
            .Where(entry => entry.TrackObservation!.OwnerUserId == userId
                && entry.TrackObservation.SourceType == youtube
                && entry.TrackObservation.ExternalId == externalId)
            .Select(entry => new
            {
                entry.TrackId,
                ObservationId = entry.TrackId == null ? entry.TrackObservationId : null
            });

        var matches = await publicMatches.Union(ownedMatches).Take(2).ToListAsync(cancellationToken);
        if (matches.Count != 1)
        {
            return null;
        }

        var match = matches[0];
        var matchingEntries = match.TrackId is Guid trackId
            ? userMusicEntries.Where(entry => entry.TrackId == trackId)
            : userMusicEntries.Where(entry => entry.TrackId == null && entry.TrackObservationId == match.ObservationId);
        var publicSourceIds = publicSources.Select(item => item.Id);
        var entries = await matchingEntries
            .AsNoTrackingWithIdentityResolution()
            .AsSplitQuery()
            .Include(entry => entry.Playlist)
            .Include(entry => entry.Track)
                .ThenInclude(track => track!.ProviderItems.Where(item => publicSourceIds.Contains(item.Id)))
            .Include(entry => entry.Track)
                .ThenInclude(track => track!.ArtistCredits)
            .Include(entry => entry.TrackObservation)
                .ThenInclude(observation => observation!.ProviderCatalogItem)
            .ToListAsync(cancellationToken);
        if (entries.Count == 0)
        {
            return null;
        }

        Guid[] trackIds = match.TrackId is Guid id ? [id] : [];
        var anchors = await OwnedCandidateAnchorInput.LoadAsync(_dbContext, userId, trackIds, cancellationToken);
        var detached = await OwnedDetachedTrackInput.LoadAsync(_dbContext, userId, trackIds, now, cancellationToken);
        var contexts = entries.Select(entry => new MusicLibraryEntryContext(entry.Playlist!, entry)).ToList();
        var song = MapSong(GetSongStableId(entries[0]), contexts, userId, now, anchors, detached);
        return song.SourceIdentities.Any(identity => identity.Source == youtube && identity.ExternalId == externalId)
            ? song
            : null;
    }

    private static MusicLibrarySongDto MapSong(string songId, IEnumerable<MusicLibraryEntryContext> group, int userId, DateTimeOffset now,
        IReadOnlyDictionary<Guid, ObservationInput> anchors, ILookup<Guid, ObservationInput> detached)
    {
        var groupItems = group as IReadOnlyList<MusicLibraryEntryContext> ?? group.ToList();
        var entries = OrderOwnedEntries(groupItems.Select(item => item.Entry)).ToList();
        var representative = entries[0];
        var track = representative.Track;
        var source = ProviderCatalogPolicy.SharedSource(track, now);
        var facts = ProviderCatalogPolicy.ReadFacts(source, now);
        var inputs = representative.TrackId is { } id
            ? GetDisplayInputs(entries, userId, now, detached[id], anchors.GetValueOrDefault(id))
            : GetDisplayInputs(entries, userId, now, [], null);
        var metadata = BuildSongMetadata(track, entries, inputs, facts, userId);
        var identities = DistinctIdentities(GetSourceIdentities(track, groupItems.Select(item => item.Entry), facts, userId, now));

        return new MusicLibrarySongDto
        {
            Id = songId,
            Title = metadata.Title,
            Artist = metadata.Artist,
            ArtistCredits = BuildArtistCredits(track, source?.Id, facts, inputs.FirstOrDefault()),
            Albums = metadata.Albums,
            ThumbnailUrl = metadata.ThumbnailUrl,
            DurationSeconds = metadata.DurationSeconds,
            MatchStatus = metadata.MatchStatus == TrackMatchingStatuses.Matched ? null : metadata.MatchStatus,
            SourcePlatforms = identities.Select(identity => identity.Source).Distinct().Order().ToList(),
            SourceIdentities = identities,
            PlatformLinks = BuildPlatformLinks(identities),
            VersionLabels = metadata.VersionFlags is null ? [] : GetVersionLabels(metadata.VersionFlags.Value),
            Playlists = groupItems
                .OrderBy(item => item.Playlist.Name)
                .ThenBy(item => item.Entry.Position)
                .Select(item => new MusicLibrarySongPlaylistDto
                {
                    EntryId = item.Entry.Id.ToString(),
                    PlaylistId = item.Playlist.Id.ToString(),
                    PlaylistName = item.Playlist.Name,
                    Position = item.Entry.Position
                })
                .ToList()
        };
    }

    public async Task<MusicLibrarySongDto?> GetCanonicalSongAsync(Guid trackId, int userId, CancellationToken cancellationToken)
    {
        var accessibleTrackIds = CanonicalTrackAccess.GetAccessibleTrackIds(_dbContext, userId);
        var track = await _dbContext.Tracks.AsNoTracking()
            .AsSplitQuery()
            .Include(x => x.ProviderItems)
            .Include(x => x.ArtistCredits)
            .FirstOrDefaultAsync(x => x.Id == trackId && accessibleTrackIds.Contains(x.Id), cancellationToken);
        if (track is null) return null;
        var now = UtcNow;
        var ownedEntries = await _dbContext.PlaylistEntries.AsNoTracking()
            .Include(entry => entry.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
            .Include(entry => entry.Playlist)
            .Where(entry => entry.TrackId == trackId && entry.Playlist != null && entry.Playlist.UserId == userId)
            .ToListAsync(cancellationToken);
        var entries = OrderOwnedEntries(ownedEntries).ToList();
        var anchors = await OwnedCandidateAnchorInput.LoadAsync(_dbContext, userId, [trackId], cancellationToken);
        var detached = entries.Count == 0 ? [] : await OwnedDetachedTrackInput.LoadAsync(_dbContext, userId, trackId, now, cancellationToken);
        var source = ProviderCatalogPolicy.SharedSource(track, now);
        var facts = ProviderCatalogPolicy.ReadFacts(source, now);
        var inputs = GetDisplayInputs(entries, userId, now, detached, anchors.GetValueOrDefault(trackId));
        var displayMetadata = BuildSongMetadata(track, entries, inputs, facts, userId);
        var memberships = entries
            .Select(x => new MusicLibrarySongPlaylistDto { EntryId = x.Id.ToString(), PlaylistId = x.PlaylistId.ToString(), PlaylistName = x.Playlist!.Name, Position = x.Position })
            .OrderBy(x => x.PlaylistName).ToList();
        var identities = DistinctIdentities(GetSourceIdentities(track, entries, facts, userId, now));
        return new MusicLibrarySongDto
        {
            Id = $"track:{track.Id}", Title = displayMetadata.Title,
            Artist = displayMetadata.Artist,
            ArtistCredits = BuildArtistCredits(track, source?.Id, facts, inputs.FirstOrDefault()),
            Albums = displayMetadata.Albums,
            ThumbnailUrl = displayMetadata.ThumbnailUrl,
            DurationSeconds = displayMetadata.DurationSeconds,
            MatchStatus = null, SourcePlatforms = identities.Select(x => x.Source).Distinct().Order().ToList(),
            SourceIdentities = identities, PlatformLinks = BuildPlatformLinks(identities), Playlists = memberships,
            VersionLabels = displayMetadata.VersionFlags is null ? [] : GetVersionLabels(displayMetadata.VersionFlags.Value),
            RelatedRecordings = await GetRelatedRecordingsAsync(trackId, accessibleTrackIds, userId, cancellationToken)
        };
    }

    private async Task<List<MusicLibraryRelatedRecordingDto>> GetRelatedRecordingsAsync(
        Guid trackId, IQueryable<Guid> accessibleTrackIds, int userId, CancellationToken cancellationToken)
    {
        var compositionIds = await _dbContext.SongTracks.AsNoTracking()
            .Where(member => member.TrackId == trackId)
            .Select(member => member.SongId)
            .ToListAsync(cancellationToken);
        var sameCompositionIds = await _dbContext.SongTracks.AsNoTracking()
            .Where(member => member.TrackId != trackId && compositionIds.Contains(member.SongId))
            .Select(member => member.TrackId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var relations = await _dbContext.TrackRelations.AsNoTracking()
            .Where(relation => relation.FromTrackId == trackId || relation.ToTrackId == trackId)
            .ToListAsync(cancellationToken);
        var relatedIds = sameCompositionIds
            .Concat(relations.Select(relation => relation.FromTrackId == trackId ? relation.ToTrackId : relation.FromTrackId))
            .Distinct().ToList();
        if (relatedIds.Count == 0) return [];

        var ownedEntries = await _dbContext.PlaylistEntries.AsNoTracking()
            .Include(entry => entry.TrackObservation).ThenInclude(observation => observation!.ProviderCatalogItem)
            .Include(entry => entry.Playlist)
            .Where(entry => entry.TrackId != null && relatedIds.Contains(entry.TrackId.Value)
                && entry.Playlist != null && entry.Playlist.UserId == userId)
            .ToListAsync(cancellationToken);
        var entriesByTrack = ownedEntries.ToLookup(entry => entry.TrackId!.Value);
        var tracks = await _dbContext.Tracks.AsNoTracking()
            .Where(candidate => relatedIds.Contains(candidate.Id) && accessibleTrackIds.Contains(candidate.Id))
            .Include(candidate => candidate.ProviderItems)
            .ToListAsync(cancellationToken);

        var anchors = await OwnedCandidateAnchorInput.LoadAsync(_dbContext, userId, tracks.Select(t => t.Id), cancellationToken);
        var now = UtcNow;
        var detached = await OwnedDetachedTrackInput.LoadAsync(_dbContext, userId,
            entriesByTrack.Select(group => group.Key).ToArray(), now, cancellationToken);
        return tracks.Select(candidate =>
        {
            var entries = OrderOwnedEntries(entriesByTrack[candidate.Id]).ToList();
            var inputs = GetDisplayInputs(entries, userId, now, detached[candidate.Id], anchors.GetValueOrDefault(candidate.Id));
            var displayMetadata = BuildSongMetadata(candidate, entries, inputs, ProviderCatalogPolicy.SharedFacts(candidate, now), userId);
            var labels = relations
                .Where(relation => relation.FromTrackId == candidate.Id || relation.ToTrackId == candidate.Id)
                .Select(relation => DescribeRelation(relation, trackId))
                .Distinct().ToList();
            if (labels.Count == 0 && sameCompositionIds.Contains(candidate.Id)) labels.Add("Another recording of this composition");
            return new MusicLibraryRelatedRecordingDto
            {
                Id = $"track:{candidate.Id}",
                Title = displayMetadata.Title,
                Artist = displayMetadata.Artist,
                ThumbnailUrl = displayMetadata.ThumbnailUrl,
                DurationSeconds = displayMetadata.DurationSeconds,
                RelationshipLabels = labels,
                VersionLabels = displayMetadata.VersionFlags is null ? [] : GetVersionLabels(displayMetadata.VersionFlags.Value),
                InLibrary = entries.Any()
            };
        }).OrderBy(candidate => candidate.Title).ThenBy(candidate => candidate.Id).ToList();
    }

    private static string DescribeRelation(TrackRelation relation, Guid currentTrackId)
    {
        var kind = relation.RelationType switch
        {
            TrackRelationType.RemixOf => "remix",
            TrackRelationType.EditOf => "edit",
            TrackRelationType.RemasterOf => "remaster",
            TrackRelationType.ReRecordingOf => "re-recording",
            TrackRelationType.DerivedFrom => "derived recording",
            TrackRelationType.Samples => "sample",
            _ => "related recording"
        };
        return relation.FromTrackId == currentTrackId
            ? $"Source of this {kind}"
            : $"{char.ToUpperInvariant(kind[0])}{kind[1..]} of this recording";
    }

    private static List<string> GetVersionLabels(TrackVersionFlags flags) =>
        Enum.GetValues<TrackVersionFlags>()
            .Where(flag => flag != TrackVersionFlags.None && flags.HasFlag(flag))
            .Select(flag => flag switch
            {
                TrackVersionFlags.ACappella => "A cappella",
                TrackVersionFlags.RadioEdit => "Radio edit",
                TrackVersionFlags.ReRecorded => "Re-recorded",
                TrackVersionFlags.AlternateTake => "Alternate take",
                TrackVersionFlags.SpedUp => "Sped up",
                _ => flag.ToString()
            })
            .ToList();

    public Task<bool> AddCanonicalSongToPlaylistAsync(Guid trackId, Guid playlistId, int userId, CancellationToken cancellationToken)
        => EditPlaylistAsync(playlistId, userId, async playlist =>
        {
            var entries = _dbContext.PlaylistEntries.Where(entry => entry.PlaylistId == playlistId && entry.OwnerUserId == userId);
            if (!playlist.AllowDuplicateTracks && await entries.AnyAsync(entry => entry.TrackId == trackId, cancellationToken))
                return true;
            var now = UtcNow;
            if (!await CanonicalTrackAccess.CanAddAsync(_dbContext, trackId, userId, now, cancellationToken))
                return false;
            var lastPosition = await entries.MaxAsync(entry => (int?)entry.Position, cancellationToken) ?? -1;
            _dbContext.PlaylistEntries.Add(new PlaylistEntry
            {
                Id = Guid.NewGuid(), PlaylistId = playlistId, OwnerUserId = userId, TrackId = trackId,
                Position = checked(lastPosition + 1), AddedAt = now, SourceService = "cantaro"
            });
            await SavePlaylistEditAsync(playlist, now, cancellationToken);
            return true;
        }, cancellationToken);

    public Task<bool> RemoveCanonicalSongFromPlaylistAsync(Guid trackId, Guid playlistId, int userId,
        CancellationToken cancellationToken, Guid? entryId = null)
        => RemoveEntriesAsync(playlistId, userId, trackId, entryId, cancellationToken);

    public Task<bool> RemoveEntryFromPlaylistAsync(Guid entryId, Guid playlistId, int userId,
        CancellationToken cancellationToken)
        => RemoveEntriesAsync(playlistId, userId, null, entryId, cancellationToken);

    private Task<bool> RemoveEntriesAsync(Guid playlistId, int userId, Guid? trackId, Guid? entryId,
        CancellationToken cancellationToken)
        => EditPlaylistAsync(playlistId, userId, async playlist =>
        {
            var entries = await _dbContext.PlaylistEntries
                .Where(entry => entry.PlaylistId == playlistId && entry.OwnerUserId == userId)
                .OrderBy(entry => entry.Position).ToListAsync(cancellationToken);
            var removed = entries.Where(entry => (trackId is null || entry.TrackId == trackId)
                && (entryId is null || entry.Id == entryId)).ToHashSet();
            if (removed.Count == 0) return entryId is null;

            var remaining = entries.Where(entry => !removed.Contains(entry)).ToList();
            var moved = remaining.Select((entry, index) => (Entry: entry, Position: index))
                .Where(item => item.Entry.Position != item.Position).ToList();
            _dbContext.PlaylistEntries.RemoveRange(removed);
            if (moved.Count > 0)
            {
                // PostgreSQL checks unique positions row by row. Vacate all occupied
                // target positions before writing the final order in this transaction.
                var temporaryPosition = Math.Max(entries[^1].Position, remaining.Count - 1);
                foreach (var item in moved) item.Entry.Position = checked(++temporaryPosition);
                await _dbContext.SaveChangesAsync(cancellationToken);
                foreach (var item in moved) item.Entry.Position = item.Position;
            }
            await SavePlaylistEditAsync(playlist, UtcNow, cancellationToken);
            return true;
        }, cancellationToken);

    private Task<bool> EditPlaylistAsync(Guid playlistId, int userId, Func<Playlist, Task<bool>> edit,
        CancellationToken cancellationToken)
        => new PlaylistSyncCoordinator.PlaylistTransactionStrategy(_dbContext).ExecuteAsync(async () =>
        {
            await using var transaction = _dbContext.Database.IsRelational()
                ? await _dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
            var playlist = _dbContext.Database.IsNpgsql()
                ? await _dbContext.Playlists.FromSql($"""
                    SELECT * FROM "Playlists" WHERE "Id" = {playlistId} AND "UserId" = {userId} FOR UPDATE
                    """).SingleOrDefaultAsync(cancellationToken)
                : await _dbContext.Playlists.SingleOrDefaultAsync(
                    item => item.Id == playlistId && item.UserId == userId, cancellationToken);
            if (playlist is null) return false;
            // Sync claims update this same row. The edit only runs between leases.
            if (playlist.SyncLeaseExpiresAt > UtcNow)
                throw new PlatformApiException("sync_in_progress", "This playlist is already being synced.", 409);

            var result = await edit(playlist);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return result;
        });

    private async Task SavePlaylistEditAsync(Playlist playlist, DateTimeOffset now, CancellationToken cancellationToken)
    {
        playlist.UpdatedAt = now;
        playlist.SyncRevision++;
        if (playlist.SyncEnabled)
        {
            var linkRetries = await _dbContext.ServicePlaylistMappings
                .Where(link => link.PlaylistId == playlist.Id && link.UserId == playlist.UserId
                    && link.State == "active" && link.NextAttemptAt != null)
                .Select(link => link.NextAttemptAt).ToListAsync(cancellationToken);
            var scheduled = now + PlaylistEditDelay;
            if (playlist.NextSyncAt < scheduled) scheduled = playlist.NextSyncAt.Value;
            if (linkRetries.Max() is { } retry && retry > scheduled && retry > now) scheduled = retry;
            playlist.NextSyncAt = scheduled;
        }
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    // Public identities require a verified, current catalog association. Observation identities
    // remain private to the user who owns that observation.
    private static IEnumerable<MusicLibrarySongSourceIdentityDto> GetSourceIdentities(
        Track? track, IEnumerable<PlaylistEntry> ownedEntries, ProviderCatalogFacts? facts, int userId, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(facts?.Isrc)) yield return Identity("isrc", facts.Isrc);
        if (!string.IsNullOrWhiteSpace(facts?.MusicBrainzRecordingId)) yield return Identity("musicbrainz", facts.MusicBrainzRecordingId);
        if (track is not null)
            foreach (var source in track.ProviderItems.Where(source => ProviderCatalogPolicy.IsVerified(source, now)))
                yield return Identity(source.SourceType, source.ExternalId);

        foreach (var entry in ownedEntries)
        {
            if (entry.TrackObservation?.OwnerUserId == userId
                && entry.TrackObservation is { SourceType: { } source, ExternalId: { } externalId }
                && !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(externalId))
            {
                yield return Identity(source, externalId);
                var observationMetadata = ObservationInput.Read(entry.TrackObservation, userId, now)?.Metadata;
                if (!string.IsNullOrWhiteSpace(observationMetadata?.Isrc))
                    yield return Identity("isrc", observationMetadata.Isrc);
            }
        }
    }

    private static MusicLibrarySongSourceIdentityDto Identity(string source, string externalId) => new()
    {
        Source = source.Trim().ToLowerInvariant(),
        ExternalId = externalId.Trim()
    };

    private static List<MusicLibrarySongSourceIdentityDto> DistinctIdentities(IEnumerable<MusicLibrarySongSourceIdentityDto> identities) =>
        identities.DistinctBy(identity => (identity.Source,
                identity.Source == "youtube" ? identity.ExternalId : identity.ExternalId.ToUpperInvariant()))
            .OrderBy(identity => identity.Source).ThenBy(identity => identity.ExternalId).ToList();

    private static List<MusicLibrarySongPlatformLinkDto> BuildPlatformLinks(
        IEnumerable<MusicLibrarySongSourceIdentityDto> identities)
    {
        var links = identities.SelectMany(identity => identity.Source switch
            {
                "musicbrainz" => new[] { Link("musicbrainz", "View on MusicBrainz", $"https://musicbrainz.org/recording/{Uri.EscapeDataString(identity.ExternalId)}", identity) },
                "youtube" =>
                new[]
                {
                    Link("youtube", "Watch on YouTube", $"https://www.youtube.com/watch?v={Uri.EscapeDataString(identity.ExternalId)}", identity),
                    Link("youtube-music", "Open in YouTube Music", $"https://music.youtube.com/watch?v={Uri.EscapeDataString(identity.ExternalId)}", identity)
                },
                "spotify" => new[]
                {
                    Link("spotify", "Listen on Spotify", $"https://open.spotify.com/track/{Uri.EscapeDataString(identity.ExternalId)}", identity)
                },
                _ => Array.Empty<MusicLibrarySongPlatformLinkDto>()
            })
            .DistinctBy(link => link.Source == "youtube" ? link.Url : link.Url.ToUpperInvariant())
            .OrderBy(link => link.Platform)
            .ToList();

        return links;
    }

    private static MusicLibrarySongPlatformLinkDto Link(string platform, string label, string url, MusicLibrarySongSourceIdentityDto identity) => new()
    {
        Platform = platform,
        Label = label,
        Url = url,
        Source = identity.Source,
        ExternalId = identity.ExternalId
    };

    private static List<MusicLibrarySongArtistCreditDto> BuildArtistCredits(
        Track? track, Guid? publicSourceId, ProviderCatalogFacts? facts, ObservationInput? input)
    {
        if (facts?.ArtistCredits.Count > 0)
        {
            return facts.ArtistCredits.Select((credit, position) => new MusicLibrarySongArtistCreditDto
            {
                Name = credit.Name, CreditedName = credit.Name, Role = (credit.Role?.ToString() ?? "primary").ToLowerInvariant(),
                Position = position, MusicBrainzArtistId = credit.MusicBrainzArtistId,
                ArtistId = track?.ArtistCredits.FirstOrDefault(row => row.ProviderCatalogItemId == publicSourceId
                    && row.Position == position && row.CreditedName == credit.Name
                    && row.Role == (credit.Role ?? TrackArtistRole.Primary))?.ArtistId.ToString()
            }).ToList();
        }
        return input?.Metadata.ArtistIdentities.Select((credit, position) => new MusicLibrarySongArtistCreditDto
        {
            Name = credit.Name, CreditedName = credit.Name, Role = (credit.Role?.ToString() ?? "primary").ToLowerInvariant(), Position = position
        }).ToList() ?? [];
    }

    private static IOrderedEnumerable<PlaylistEntry> OrderOwnedEntries(IEnumerable<PlaylistEntry> entries) =>
        entries.OrderBy(entry => entry.Position)
            .ThenBy(entry => entry.Playlist?.Name, StringComparer.Ordinal)
            .ThenBy(entry => entry.PlaylistId)
            .ThenBy(entry => entry.Id);

    private static List<ObservationInput> GetDisplayInputs(IEnumerable<PlaylistEntry> ownedEntries, int userId,
        DateTimeOffset now, IEnumerable<ObservationInput> detached, ObservationInput? anchor)
    {
        var inputs = ownedEntries.Select(entry => entry.TrackObservation).OfType<TrackObservation>()
            .DistinctBy(observation => observation.Id)
            .Select(observation => ObservationInput.Read(observation, userId, now)).OfType<ObservationInput>()
            .Concat(detached).ToList();
        if (anchor is not null) inputs.Add(anchor);
        return inputs;
    }

    private static SongMetadata BuildSongMetadata(Track? track, IReadOnlyList<PlaylistEntry> ownedEntries,
        IReadOnlyList<ObservationInput> observations, ProviderCatalogFacts? facts, int userId)
    {
        var durationSeconds = facts?.DurationSeconds
            ?? observations.Select(item => item.DurationSeconds ?? item.Metadata.DurationSeconds)
                .FirstOrDefault(duration => duration is not null);

        var title = FirstNonEmpty(
            facts?.Title,
            observations.Select(item => FirstNonEmpty(
                    TrackObservationDisplayFormatter.GetQueueTitle(item, item.Metadata), item.Title))
                .FirstOrDefault(value => value is not null),
            ownedEntries.Any(entry => entry.TrackObservation?.OwnerUserId == userId) ? "Unavailable source" : "Unknown song")!;
        var artist = FirstNonEmpty(
            facts?.Artist,
            facts?.ArtistCredits.Count > 0 ? string.Join(", ", facts.ArtistCredits.Select(credit => credit.Name)) : null,
            observations.Select(item => FirstNonEmpty(
                    TrackObservationDisplayFormatter.GetQueueArtist(item, item.Metadata), item.Artist))
                .FirstOrDefault(value => value is not null));

        var albums = facts?.Albums.ToList() ?? observations
            .SelectMany(item => item.Albums.Count > 0 ? item.Albums
                : string.IsNullOrWhiteSpace(item.Metadata.Album) ? [] : new[] { item.Metadata.Album })
            .Where(album => !string.IsNullOrWhiteSpace(album))
            .Select(album => album!)
            .ToList();
        return new SongMetadata(
            title,
            artist,
            albums
                .Where(album => !string.IsNullOrWhiteSpace(album))
                .Select(album => album.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            FirstNonEmpty(facts?.ThumbnailUrl, observations.Select(item => FirstNonEmpty(item.ThumbnailUrl, item.Metadata.ThumbnailUrl)).FirstOrDefault(url => url is not null)),
            durationSeconds,
            ownedEntries.Select(entry => entry.TrackObservation?.MatchStatus).FirstOrDefault(status => status != null) ?? (track is not null ? TrackMatchingStatuses.Matched : null),
            track?.VersionFlags ?? facts?.VersionFlags);
    }

    private static string GetSongStableId(PlaylistEntry entry)
    {
        if (entry.TrackId is Guid trackId)
        {
            return $"track:{trackId}";
        }

        if (entry.TrackObservationId is Guid observationId)
        {
            return $"observation:{observationId}";
        }

        return $"entry:{entry.Id}";
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
    }

    private sealed record MusicLibraryEntryContext(Playlist Playlist, PlaylistEntry Entry);
    private sealed record SongMetadata(
        string Title,
        string? Artist,
        List<string> Albums,
        string? ThumbnailUrl,
        int? DurationSeconds,
        string? MatchStatus,
        TrackVersionFlags? VersionFlags);
}
