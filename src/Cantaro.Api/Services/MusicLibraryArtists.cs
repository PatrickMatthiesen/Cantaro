using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public partial class MusicLibraryQueryService
{
    public async Task<MusicLibraryArtistDto?> GetArtistAsync(Guid artistId, int userId, CancellationToken ct)
    {
        var id = await _dbContext.Artists.Where(a => a.Id == artistId)
            .Select(a => a.MergedIntoArtistId ?? a.Id).SingleOrDefaultAsync(ct);
        if (id == Guid.Empty) return null;

        var now = UtcNow;
        var accessible = CanonicalTrackAccess.GetAccessibleTrackIds(_dbContext, userId, musicOnly: true);
        var sources = ProviderCatalogPolicy.CurrentSources(_dbContext.ProviderCatalogItems, now).Select(item => item.Id);
        var tracks = await _dbContext.Tracks.AsNoTracking().AsSplitQuery()
            .Where(t => accessible.Contains(t.Id) && t.ArtistCredits.Any(c => c.ArtistId == id))
            .Include(t => t.ProviderItems.Where(item => sources.Contains(item.Id)))
            .OrderBy(t => t.Id).ToListAsync(ct);
        if (tracks.Count == 0) return null;

        var trackIds = tracks.Select(t => t.Id).ToArray();
        var entries = await _dbContext.PlaylistEntries.AsNoTracking()
            .Where(e => e.TrackId != null && trackIds.Contains(e.TrackId.Value) && e.Playlist!.UserId == userId
                && (e.TrackObservation == null || e.TrackObservation.MatchStatus != TrackMatchingStatuses.NotMusic))
            .Include(e => e.Playlist)
            .Include(e => e.TrackObservation).ThenInclude(o => o!.ProviderCatalogItem)
            .ToListAsync(ct);
        var byTrack = entries.ToLookup(e => e.TrackId!.Value);
        var anchors = await OwnedCandidateAnchorInput.LoadAsync(_dbContext, userId, trackIds, ct);
        var detached = await OwnedDetachedTrackInput.LoadAsync(_dbContext, userId, byTrack.Select(g => g.Key).ToArray(), now, ct);

        var reconciled = await LoadArtistCreditsAsync(trackIds, ct);
        var artistKey = id.ToString();
        var visible = tracks.Select(t => (Track: t, Song: MapCanonicalSong(t, OrderOwnedEntries(byTrack[t.Id]).ToList(),
                userId, now, detached[t.Id], anchors.GetValueOrDefault(t.Id), reconciled)))
            .Where(item => item.Song.ArtistCredits.Any(credit => credit.ArtistId == artistKey)).ToList();
        var songs = visible.Select(item => item.Song).OrderBy(song => song.Title).ThenBy(song => song.Id).ToList();
        if (songs.Count == 0) return null;

        // Only disclose names from current credits. Legacy artist records can
        // still contain display text from before the public catalog cutover.
        var credits = songs.SelectMany(s => s.ArtistCredits).Where(c => c.ArtistId == artistKey).ToList();
        var name = credits.FirstOrDefault(c => c.Name != c.CreditedName)?.Name ?? credits[0].Name;
        var providers = new Dictionary<string, MusicLibraryArtistProviderDto>();
        string? artwork = null;
        // A provider link can outlive a withdrawal. Use it for identity only.
        // Display URLs must come from current evidence for a visible recording.
        foreach (var (track, _) in visible)
        {
            var identity = reconciled[track.Id].First(c => c.Row.ArtistId == id);
            foreach (var item in track.ProviderItems.OrderByDescending(item => item.VerifiedAt).ThenBy(item => item.Id))
            {
                if (ProviderCatalogPolicy.ReadFacts(item, now) is not { } facts) continue;
                foreach (var credit in facts.ArtistCredits)
                {
                    if (string.IsNullOrWhiteSpace(credit.Name) || !identity.Matches(credit)) continue;
                    if (credit.MusicBrainzArtistId?.Trim().ToLowerInvariant() is { Length: > 0 } mbid)
                        providers["musicbrainz"] = Provider("musicbrainz", mbid, null);
                    if (credit.Provider?.Trim().ToLowerInvariant() != item.SourceType
                        || credit.ExternalId?.Trim() is not { Length: > 0 } externalId) continue;
                    providers.TryAdd(item.SourceType, Provider(item.SourceType, externalId, credit.ProfileUrl));
                    artwork ??= HttpsUrl(credit.ArtworkUrl);
                }
            }
        }
        return new(id, name, artwork, providers.Values.OrderBy(p => p.Provider).ToList(), songs);
    }

    private static MusicLibraryArtistProviderDto Provider(string provider, string id, string? url)
    {
        var escapedId = Uri.EscapeDataString(id);
        return new(provider, id, provider switch
        {
            "musicbrainz" => $"https://musicbrainz.org/artist/{escapedId}",
            "spotify" => $"https://open.spotify.com/artist/{escapedId}",
            _ => HttpsUrl(url)
        });
    }

    private sealed record ProviderKey(string Provider, string ExternalId);
    private sealed record ReconciledCredit(TrackArtistCredit Row, List<ProviderKey> Keys)
    {
        public bool Matches(ArtistCreditMetadata credit, bool allowName = true)
        {
            var provider = credit.Provider?.Trim().ToLowerInvariant();
            var externalId = credit.ExternalId?.Trim();
            var mbid = credit.MusicBrainzArtistId?.Trim().ToLowerInvariant();
            if (provider == "musicbrainz") externalId = externalId?.ToLowerInvariant();
            if (!string.IsNullOrEmpty(mbid) && !Keys.Contains(new("musicbrainz", mbid))) return false;
            if (!string.IsNullOrEmpty(provider) && !string.IsNullOrEmpty(externalId))
                return Keys.Contains(new(provider, externalId));
            return !string.IsNullOrEmpty(mbid) || (allowName && credit.Name.Trim() == Row.CreditedName);
        }
    }

    private async Task<ILookup<Guid, ReconciledCredit>> LoadArtistCreditsAsync(IEnumerable<Guid> ids, CancellationToken ct)
    {
        var trackIds = ids.ToArray();
        // Historically even rejected same-name conflicts could be stamped
        // with a source revision. Check every supplied ID against the artist.
        var credits = await _dbContext.TrackArtistCredits.AsNoTracking()
            .Where(c => trackIds.Contains(c.TrackId) && c.ProviderCatalogItemId != null
                && c.SourceCreditPosition == c.Position && c.Artist!.MergedIntoArtistId == null)
            .Select(c => new ReconciledCredit(c, c.Artist!.ProviderLinks
                .Select(l => new ProviderKey(l.Provider, l.ExternalId)).ToList()))
            .ToListAsync(ct);
        return credits.ToLookup(c => c.Row.TrackId);
    }

    private static string? HttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps
            && string.IsNullOrEmpty(url.UserInfo) ? url.AbsoluteUri : null;

    private static List<MusicLibrarySongArtistCreditDto> BuildArtistCredits(
        Track? track, DateTimeOffset now, ProviderCatalogFacts? facts, ObservationInput? input,
        ILookup<Guid, ReconciledCredit> reconciled)
    {
        var credits = new SortedDictionary<int, MusicLibrarySongArtistCreditDto>();
        if (facts != null)
            for (var i = 0; i < facts.ArtistCredits.Count; i++)
                credits[i] = MapCredit(facts.ArtistCredits[i], i);

        // A different provider may have reconciled a slot than the one
        // selected for title and album display. Never infer identity by name.
        if (track != null && reconciled.Contains(track.Id))
        {
            var preferred = ProviderCatalogPolicy.SharedSource(track, now);
            var evidence = track.ProviderItems.Where(item => ProviderCatalogPolicy.IsVerified(item, now))
                .OrderBy(item => item.SourceType, StringComparer.Ordinal).ThenBy(item => item.Id)
                .Select(item => (Item: item, Facts: item == preferred ? facts : ProviderCatalogPolicy.ReadFacts(item, now)))
                .ToArray();
            foreach (var accepted in reconciled[track.Id])
            {
                var row = accepted.Row;
                // Another current provider may still prove the same slot after a
                // withdrawal. Only the reconciled revision can prove it by name.
                foreach (var (source, sourceFacts) in evidence.OrderByDescending(e => e.Item.Id == row.ProviderCatalogItemId))
                {
                    var stamped = source.Id == row.ProviderCatalogItemId && row.ProviderCatalogRevision == source.Revision;
                    if (sourceFacts?.ArtistCredits.ElementAtOrDefault(row.Position) is not { } credit
                        || string.IsNullOrWhiteSpace(credit.Name) || !accepted.Matches(credit, allowName: stamped)
                        || (credit.Role != null && credit.Role != row.Role)) continue;
                    credits[row.Position] = MapCredit(credit, row.Position, row);
                    break;
                }
            }
            if (credits.Count > 0 && preferred?.SourceType == "youtube" && facts?.Artist is { Length: > 0 } display)
                return YouTubeDisplayCredits(display, credits.Values.ToList());
        }
        if (credits.Count > 0) return credits.Values.ToList();
        return input?.Metadata.ArtistIdentities.Select((credit, position) => new MusicLibrarySongArtistCreditDto
        {
            Name = credit.Name, CreditedName = credit.Name, Role = (credit.Role ?? TrackArtistRole.Primary).ToString().ToLowerInvariant(),
            Position = position
        }).ToList() ?? [];
    }

    // YouTube matching keys are normalized and sorted. Restore the original
    // spelling and separators only when the display line accounts for every key.
    private static List<MusicLibrarySongArtistCreditDto> YouTubeDisplayCredits(
        string display, List<MusicLibrarySongArtistCreditDto> credits)
    {
        var names = TrackMetadataParser.SplitArtistCollaborators(TrackMetadataParser.StripFeaturedArtists(display))
            .Concat(TrackMetadataParser.ExtractFeaturedArtistNames(display)).ToArray();
        if (names.Length != credits.Count) return credits;
        var ordered = new List<MusicLibrarySongArtistCreditDto>();
        var positions = new List<int>();
        var start = 0;
        foreach (var name in names)
        {
            var index = display.IndexOf(name, start, StringComparison.Ordinal);
            var key = TrackMetadataParser.NormalizeArtistCredit(name);
            var credit = credits.Find(c => c.CreditedName == key);
            if (index < 0 || credit == null || ordered.Contains(credit)) return credits;
            ordered.Add(credit);
            positions.Add(index);
            start = index + name.Length;
        }
        for (var i = 0; i < ordered.Count; i++)
        {
            ordered[i].Position = i;
            ordered[i].Name = ordered[i].CreditedName = names[i];
            ordered[i].JoinPhrase = i + 1 < ordered.Count ? display[(positions[i] + names[i].Length)..positions[i + 1]] : null;
        }
        return ordered;
    }

    private static MusicLibrarySongArtistCreditDto MapCredit(ArtistCreditMetadata credit, int position,
        TrackArtistCredit? row = null) => new()
    {
        ArtistId = row?.ArtistId.ToString(),
        Name = FirstNonEmpty(credit.CanonicalName, credit.Name) ?? credit.Name,
        CreditedName = credit.Name,
        Role = (credit.Role ?? row?.Role ?? TrackArtistRole.Primary).ToString().ToLowerInvariant(),
        Position = position, JoinPhrase = credit.JoinPhrase ?? row?.JoinPhrase, MusicBrainzArtistId = credit.MusicBrainzArtistId
    };
}
