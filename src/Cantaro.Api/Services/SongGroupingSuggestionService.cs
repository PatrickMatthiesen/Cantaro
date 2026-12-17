using System.Linq.Expressions;
using System.Text.Json;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Cantaro.Api.Services;

public sealed class SongGroupingSuggestionService(ApplicationDbContext dbContext)
{
    private const int ReadBatchSize = 256;
    private const int HistoryBatchSize = 128;
    private const TrackVersionFlags UnsafeAutomaticGroupingFlags =
        TrackVersionFlags.Cover | TrackVersionFlags.Mashup | TrackVersionFlags.Medley;

    private readonly ApplicationDbContext _dbContext = dbContext;

    public async Task<IReadOnlyList<SongGroupingSuggestion>> GenerateAsync(
        CancellationToken cancellationToken)
    {
        var candidates = await ReadCandidatesAsync(DateTimeOffset.UtcNow, cancellationToken);
        var clusters = candidates.GroupBy(CreateGroupingKey)
            .Where(cluster => cluster.Skip(1).Any(candidate => HasDistinctVersionEvidence(candidate, cluster.First())))
            .ToList();
        var songs = new Dictionary<Guid, SongGroupingState>();
        var songIds = clusters.SelectMany(cluster => cluster).Select(candidate => candidate.SourceSongId);
        foreach (var batch in songIds.Distinct().Chunk(ReadBatchSize))
        {
            var states = await _dbContext.Songs
                .Where(song => batch.Contains(song.Id))
                .Select(song => new SongGroupingState(song.Id, song.TrackMemberships.Count, song.Credits.Any()))
                .ToListAsync(cancellationToken);
            foreach (var state in states)
            {
                songs.Add(state.SongId, state);
            }
        }

        var created = new List<SongGroupingSuggestion>();
        foreach (var batch in FindProposals(clusters, songs).Chunk(HistoryBatchSize))
        {
            var existingKeys = await ReadExistingKeysAsync(batch, cancellationToken);
            foreach (var (candidate, anchor) in batch)
            {
                if (existingKeys.Contains((candidate.TrackId, anchor.SourceSongId)))
                {
                    continue;
                }

                created.Add(new SongGroupingSuggestion
                {
                    Id = Guid.NewGuid(),
                    CandidateTrackId = candidate.TrackId,
                    SourceSongId = candidate.SourceSongId,
                    TargetSongId = anchor.SourceSongId,
                    AnchorTrackId = anchor.TrackId,
                    Kind = SongGroupingSuggestionKinds.SameComposition,
                    Confidence = 0.9m,
                    EvidenceJson = JsonSerializer.Serialize(new
                    {
                        reason = "Same base title and artist credits with distinct version evidence.",
                        candidate = Evidence(candidate),
                        anchor = Evidence(anchor)
                    }),
                    Status = SongGroupingSuggestionStatuses.Pending,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
        }

        if (created.Count > 0)
        {
            _dbContext.SongGroupingSuggestions.AddRange(created);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        return created;
    }

    private async Task<List<TrackGroupingCandidate>> ReadCandidatesAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var sources = ProviderCatalogPolicy.CurrentSources(_dbContext.ProviderCatalogItems.AsNoTracking(), now)
            .Where(source => source.Track!.SongMemberships.Count == 1)
            .SelectMany(source => source.Track!.SongMemberships, (source, membership) => new
            {
                TrackId = source.TrackId!.Value,
                SongId = membership.SongId,
                source.Track!.CreatedAt,
                Source = source
            });
        var candidates = new List<TrackGroupingCandidate>();
        GroupingSource? cursor = null;
        GroupingSource? preferred = null;
        while (true)
        {
            var page = sources;
            if (cursor != null)
            {
                var trackId = cursor.TrackId;
                var sourceId = cursor.Item.Id;
                page = page.Where(row => row.TrackId.CompareTo(trackId) >= 0
                    && (row.TrackId != trackId || row.Source.Id.CompareTo(sourceId) > 0));
            }

            var rows = await page.OrderBy(row => row.TrackId)
                .ThenBy(row => row.Source.Id)
                .Take(ReadBatchSize)
                .Select(row => new GroupingSource(row.TrackId, row.SongId, row.CreatedAt, new ProviderCatalogItem
                {
                    Id = row.Source.Id,
                    TrackId = row.TrackId,
                    SourceType = row.Source.SourceType,
                    ExternalId = row.Source.ExternalId,
                    FactsJson = row.Source.FactsJson,
                    VerificationMethod = row.Source.VerificationMethod,
                    VerifiedAt = row.Source.VerifiedAt,
                    RevalidateAfter = row.Source.RevalidateAfter,
                    VisibilityState = row.Source.VisibilityState,
                    Revision = row.Source.Revision,
                    AssociationFactsRevision = row.Source.AssociationFactsRevision,
                    AssociationState = row.Source.AssociationState
                }))
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                if (preferred != null && preferred.TrackId != row.TrackId)
                {
                    AddCandidate(preferred);
                    preferred = null;
                }

                if (ProviderCatalogPolicy.IsVerified(row.Item, now)
                    && (preferred == null || IsPreferredSource(row.Item, preferred.Item)))
                {
                    preferred = row;
                }
            }

            if (rows.Count < ReadBatchSize)
            {
                break;
            }

            cursor = rows[^1];
        }

        if (preferred != null)
        {
            AddCandidate(preferred);
        }

        return candidates;

        void AddCandidate(GroupingSource source)
        {
            var facts = ProviderCatalogPolicy.ReadFacts(source.Item, now);
            if (TryDescribe(facts, out var description))
            {
                candidates.Add(new TrackGroupingCandidate(source.TrackId, source.SongId, source.CreatedAt, description));
            }
        }
    }

    private static bool IsPreferredSource(ProviderCatalogItem item, ProviderCatalogItem current)
    {
        // Match SharedSource's ordinal precedence even when a track spans two pages.
        var byType = string.CompareOrdinal(item.SourceType, current.SourceType);
        return byType < 0 || (byType == 0 && string.CompareOrdinal(item.ExternalId, current.ExternalId) < 0);
    }

    private static IEnumerable<(TrackGroupingCandidate Candidate, TrackGroupingCandidate Anchor)> FindProposals(
        IEnumerable<IGrouping<TrackGroupingKey, TrackGroupingCandidate>> clusters,
        IReadOnlyDictionary<Guid, SongGroupingState> songs)
    {
        foreach (var cluster in clusters)
        {
            var membersBySong = cluster.ToLookup(candidate => candidate.SourceSongId);
            // A grouped Song is eligible only when all its members describe this same cluster.
            var groupedSongs = membersBySong
                .Where(members => songs.TryGetValue(members.Key, out var state)
                    && state.TrackCount > 1 && state.TrackCount == members.Count())
                .Select(members => members.Key)
                .ToHashSet();
            var anchor = cluster
                .Where(candidate => groupedSongs.Contains(candidate.SourceSongId) || IsSingleton(candidate))
                .OrderBy(candidate => groupedSongs.Contains(candidate.SourceSongId) ? 0 : 1)
                .ThenBy(candidate => HasVersionIdentity(candidate) ? 1 : 0)
                .ThenBy(candidate => candidate.CreatedAt)
                .ThenBy(candidate => candidate.TrackId)
                .FirstOrDefault();
            if (anchor == null)
            {
                continue;
            }

            var targetMembers = membersBySong[anchor.SourceSongId];
            foreach (var candidate in cluster)
            {
                if (candidate.SourceSongId != anchor.SourceSongId
                    && IsSingleton(candidate)
                    && targetMembers.All(member => CanSuggest(candidate.Description, member.Description)
                        && HasDistinctVersionEvidence(candidate, member)))
                {
                    yield return (candidate, anchor);
                }
            }
        }

        bool IsSingleton(TrackGroupingCandidate candidate) =>
            songs.TryGetValue(candidate.SourceSongId, out var state) && state.TrackCount == 1 && !state.HasCredits;
    }

    private async Task<HashSet<(Guid CandidateTrackId, Guid TargetSongId)>> ReadExistingKeysAsync(
        (TrackGroupingCandidate Candidate, TrackGroupingCandidate Anchor)[] proposals,
        CancellationToken cancellationToken)
    {
        var parameter = Expression.Parameter(typeof(SongGroupingSuggestion));
        Expression? predicate = null;
        foreach (var group in proposals.GroupBy(proposal => proposal.Anchor.SourceSongId))
        {
            var targetId = group.Key;
            var trackIds = group.Select(proposal => proposal.Candidate.TrackId).ToArray();
            Expression<Func<SongGroupingSuggestion, bool>> matchesTarget = suggestion =>
                suggestion.TargetSongId == targetId && trackIds.Contains(suggestion.CandidateTrackId);
            var clause = ReplacingExpressionVisitor.Replace(matchesTarget.Parameters[0], parameter, matchesTarget.Body);
            predicate = predicate == null ? clause : Expression.OrElse(predicate, clause);
        }

        // Any status for an exact pair suppresses regeneration, including a rejected review.
        var existing = await _dbContext.SongGroupingSuggestions
            .Where(Expression.Lambda<Func<SongGroupingSuggestion, bool>>(predicate!, parameter))
            .Select(suggestion => new { suggestion.CandidateTrackId, suggestion.TargetSongId })
            .ToListAsync(cancellationToken);
        return existing.Select(key => (key.CandidateTrackId, key.TargetSongId)).ToHashSet();
    }

    public async Task<SongGroupingSuggestion> ReviewAsync(
        Guid suggestionId,
        int reviewerUserId,
        bool accept,
        CancellationToken cancellationToken)
    {
        var suggestion = await _dbContext.SongGroupingSuggestions
            .SingleOrDefaultAsync(item => item.Id == suggestionId, cancellationToken)
            ?? throw new KeyNotFoundException(
                $"Song grouping suggestion {suggestionId} was not found.");
        if (suggestion.Status != SongGroupingSuggestionStatuses.Pending)
        {
            throw new InvalidOperationException(
                $"Song grouping suggestion {suggestionId} has already been reviewed.");
        }

        if (accept)
        {
            var sourceMembership = await _dbContext.SongTracks.SingleOrDefaultAsync(
                membership => membership.TrackId == suggestion.CandidateTrackId
                    && membership.SongId == suggestion.SourceSongId,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    "The candidate Track no longer has its proposed source Song membership.");
            var sourceSongTrackCount = await _dbContext.SongTracks.CountAsync(
                membership => membership.SongId == suggestion.SourceSongId,
                cancellationToken);
            var sourceSongHasCredits = await _dbContext.SongCredits.AnyAsync(
                credit => credit.SongId == suggestion.SourceSongId,
                cancellationToken);
            if (sourceSongTrackCount != 1 || sourceSongHasCredits)
            {
                throw new InvalidOperationException(
                    "Only generated singleton Songs without composition credits can be regrouped.");
            }
            var hasOtherMemberships = await _dbContext.SongTracks.AnyAsync(
                membership => membership.TrackId == suggestion.CandidateTrackId
                    && membership.SongId != suggestion.SourceSongId,
                cancellationToken);
            if (hasOtherMemberships)
            {
                throw new InvalidOperationException(
                    "Tracks with multiple Song memberships require a separate review workflow.");
            }

            var anchorMemberships = await _dbContext.SongTracks
                .Where(membership => membership.TrackId == suggestion.AnchorTrackId)
                .Select(membership => membership.SongId)
                .Take(2)
                .ToListAsync(cancellationToken);
            if (anchorMemberships.Count != 1)
            {
                throw new InvalidOperationException(
                    "The anchor Track no longer has exactly one Song membership.");
            }

            var currentTargetSongId = anchorMemberships[0];
            var targetExists = await _dbContext.Songs.AnyAsync(
                song => song.Id == currentTargetSongId,
                cancellationToken);
            if (!targetExists)
            {
                throw new InvalidOperationException(
                    "The proposed target Song no longer exists.");
            }

            suggestion.TargetSongId = currentTargetSongId;
            _dbContext.SongTracks.Remove(sourceMembership);
            _dbContext.SongTracks.Add(new SongTrack
            {
                SongId = currentTargetSongId,
                TrackId = suggestion.CandidateTrackId
            });
        }

        var now = DateTimeOffset.UtcNow;
        suggestion.Status = accept
            ? SongGroupingSuggestionStatuses.Accepted
            : SongGroupingSuggestionStatuses.Rejected;
        suggestion.ReviewedAt = now;
        suggestion.ReviewedByUserId = reviewerUserId;
        suggestion.AppliedAt = accept ? now : null;
        await _dbContext.SaveChangesAsync(cancellationToken);
        return suggestion;
    }

    private static bool TryDescribe(
        ProviderCatalogFacts? facts,
        out TrackGroupingDescription description)
    {
        description = default!;
        if (facts is null || (facts.VersionFlags & UnsafeAutomaticGroupingFlags) != 0)
        {
            return false;
        }

        var parsed = TrackMetadataParser.Parse(facts.Title, facts.Artist);
        var credits = TrackMetadataParser.NormalizeArtistCredits(
            facts.ArtistCredits.Count > 0
                ? facts.ArtistCredits.Select(credit => credit.Name)
                : parsed.ArtistCredits.Cast<string?>());
        if (credits.Count == 0)
        {
            return false;
        }

        description = new TrackGroupingDescription(
            parsed.DisplayTitle,
            parsed.DisplayArtist,
            parsed.SearchTitle,
            parsed.VersionMarkers,
            credits,
            TrackIdentityResolver.NormalizeIsrc(facts.Isrc),
            NormalizeStableId(facts.MusicBrainzRecordingId),
            facts.VersionFlags);
        return true;
    }

    private static bool CanSuggest(
        TrackGroupingDescription candidate,
        TrackGroupingDescription anchor)
    {
        if (!TrackTextNormalizer.AreEquivalentTitles(
                candidate.SearchTitle,
                anchor.SearchTitle)
            || !candidate.ArtistCredits.SequenceEqual(
                anchor.ArtistCredits,
                StringComparer.Ordinal))
        {
            return false;
        }

        if (candidate.Isrc != null
            && string.Equals(candidate.Isrc, anchor.Isrc, StringComparison.Ordinal))
        {
            return false;
        }

        return candidate.MusicBrainzRecordingId == null
            || anchor.MusicBrainzRecordingId == null
            || !string.Equals(
                candidate.MusicBrainzRecordingId,
                anchor.MusicBrainzRecordingId,
                StringComparison.Ordinal);
    }

    private static bool HasVersionIdentity(TrackGroupingCandidate candidate) =>
        candidate.Description.VersionMarkers.Count > 0
        || candidate.Description.VersionFlags != TrackVersionFlags.None;

    private static bool HasDistinctVersionEvidence(
        TrackGroupingCandidate candidate,
        TrackGroupingCandidate anchor) =>
        (HasVersionIdentity(candidate) || HasVersionIdentity(anchor))
        && (!candidate.Description.VersionMarkers.SequenceEqual(
                anchor.Description.VersionMarkers,
                StringComparer.Ordinal)
            || candidate.Description.VersionFlags != anchor.Description.VersionFlags);

    private static object Evidence(TrackGroupingCandidate candidate) => new
    {
        trackId = candidate.TrackId,
        title = candidate.Description.DisplayTitle,
        artist = candidate.Description.DisplayArtist,
        artistCredits = candidate.Description.ArtistCredits,
        isrc = candidate.Description.Isrc,
        musicBrainzRecordingId = candidate.Description.MusicBrainzRecordingId,
        versionMarkers = candidate.Description.VersionMarkers,
        versionFlags = candidate.Description.VersionFlags.ToString()
    };

    private static string? NormalizeStableId(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : value.Trim().ToLowerInvariant();

    private static TrackGroupingKey CreateGroupingKey(
        TrackGroupingCandidate candidate) =>
        new(
            TrackTextNormalizer.Normalize(
                candidate.Description.SearchTitle),
            string.Join('\u001F', candidate.Description.ArtistCredits));

    private sealed record GroupingSource(
        Guid TrackId,
        Guid SongId,
        DateTimeOffset CreatedAt,
        ProviderCatalogItem Item);

    private sealed record SongGroupingState(Guid SongId, int TrackCount, bool HasCredits);

    private sealed record TrackGroupingDescription(
        string DisplayTitle,
        string? DisplayArtist,
        string SearchTitle,
        IReadOnlyList<string> VersionMarkers,
        IReadOnlyList<string> ArtistCredits,
        string? Isrc,
        string? MusicBrainzRecordingId,
        TrackVersionFlags VersionFlags);

    private sealed record TrackGroupingCandidate(
        Guid TrackId,
        Guid SourceSongId,
        DateTimeOffset CreatedAt,
        TrackGroupingDescription Description);

    private sealed record TrackGroupingKey(
        string Title,
        string ArtistCredits);
}
