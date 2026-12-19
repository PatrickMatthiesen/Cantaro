using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cantaro.Api.Services;

public enum TrackIdentityMatchKind
{
    ExactSource,
    MusicBrainzRecording,
    Isrc,
    Metadata
}

public sealed record TrackIdentityQuery(
    string SourceType,
    string ExternalId,
    string Title,
    string? Artist,
    int? DurationSeconds,
    string? Isrc = null,
    string? MusicBrainzRecordingId = null,
    IReadOnlyList<string>? ArtistCredits = null,
    string? RawMetadata = null,
    int? OwnerUserId = null,
    Guid? ExcludedObservationId = null);

public sealed record TrackIdentityMatch(
    Track Track,
    TrackIdentityMatchKind Kind,
    string Reason,
    ProviderCatalogItem? ExactSourceMapping = null,
    Guid? SupportingObservationId = null)
{
    internal ObservationMatchProvenance Provenance(ObservationMatchKind kind) =>
        new(kind, ExactSourceMapping?.Id, SupportingObservationId);
}

/// <summary>
/// Resolves provider items against existing Cantaro Tracks. Callers decide
/// whether an unresolved item is authoritative enough to create a Track or
/// must fall back to external matching/review.
/// </summary>
public sealed class TrackIdentityResolver
{
    private const int MaximumMetadataCandidates = 100;

    private readonly ApplicationDbContext _dbContext;
    private readonly TrackMatchingOptions _options;

    public TrackIdentityResolver(
        ApplicationDbContext dbContext,
        IOptions<TrackMatchingOptions> options)
    {
        _dbContext = dbContext;
        _options = options.Value;
    }

    public TrackIdentityResolver(ApplicationDbContext dbContext)
        : this(dbContext, Options.Create(new TrackMatchingOptions()))
    {
    }

    public Task<TrackIdentityMatch?> ResolveExistingAsync(
        TrackIdentityQuery query, CancellationToken cancellationToken)
        => ResolveExistingAsync(query, cancellationToken, null);

    internal async Task<TrackIdentityMatch?> ResolveExistingAsync(
        TrackIdentityQuery query, CancellationToken cancellationToken, OwnerObservationBatch? batch)
    {
        if (batch is not null && batch.OwnerId != query.OwnerUserId)
            throw new ArgumentException("The identity query must use the batch's owner.", nameof(query));
        var now = DateTimeOffset.UtcNow;
        var associations = new ProviderRecordingAssociations(_dbContext, _options);
        var exactSource = _dbContext.ProviderCatalogItems.Local.FirstOrDefault(sourceId =>
            sourceId.SourceType == query.SourceType
            && sourceId.ExternalId == query.ExternalId
            && ProviderCatalogPolicy.IsVerified(sourceId, now));
        exactSource ??= await _dbContext.ProviderCatalogItems.FirstOrDefaultAsync(
            sourceId => sourceId.SourceType == query.SourceType
                && sourceId.ExternalId == query.ExternalId
                && sourceId.AssociationState == RecordingAssociationState.Verified
                && sourceId.TrackId != null,
            cancellationToken);

        if (exactSource != null && ProviderCatalogPolicy.IsVerified(exactSource, now))
        {
            var exactTrack = await LoadRequiredTrackAsync(
                exactSource.TrackId!.Value,
                cancellationToken);
            return new TrackIdentityMatch(
                exactTrack,
                TrackIdentityMatchKind.ExactSource,
                "Matched a current verified public provider association.",
                exactSource);
        }

        // An owner-specific processing result can reuse this exact provider ID
        // without establishing a shared recording association.
        if (query.OwnerUserId is { } ownerId)
        {
            var owned = batch?.FindTracked(query.SourceType, query.ExternalId)
                ?? _dbContext.TrackObservations.Local.FirstOrDefault(observation =>
                    observation.OwnerUserId == ownerId && observation.SourceType == query.SourceType
                    && observation.ExternalId == query.ExternalId);
            if (owned is not null && (owned.Id == query.ExcludedObservationId || owned.TrackId is null
                || !ProviderCatalogPolicy.HasOwnedInput(owned, ownerId)))
                owned = null;
            owned ??= await ObservationInput.Eligible(_dbContext.TrackObservations.AsNoTracking(), now).Include(o => o.ProviderCatalogItem).FirstOrDefaultAsync(observation =>
                observation.Id != query.ExcludedObservationId
                && observation.SourceType == query.SourceType && observation.ExternalId == query.ExternalId
                && observation.TrackId != null && observation.OwnerUserId == ownerId, cancellationToken);
            if (owned?.TrackId is { } ownedTrackId
                && await associations.CanReuseObservationResultAsync(owned, ownerId, cancellationToken))
            {
                return new TrackIdentityMatch(
                    await LoadRequiredTrackAsync(ownedTrackId, cancellationToken),
                    TrackIdentityMatchKind.ExactSource,
                    "Matched this user's existing source observation.",
                    SupportingObservationId: owned.Id);
            }
        }

        // Shared matching uses only current catalog items whose
        // recording association has been independently verified.
        var normalizedIsrc = NormalizeIsrc(query.Isrc);
        var normalizedMusicBrainzId = TrackTextNormalizer.Normalize(query.MusicBrainzRecordingId);
        var normalizedTitle = TrackTextNormalizer.Normalize(query.Title);
        var normalizedArtist = TrackTextNormalizer.Normalize(query.Artist);
        var sourceRows = await ProviderCatalogPolicy.CurrentSources(_dbContext.ProviderCatalogItems.AsNoTracking(), now)
            .Where(source => true
                && (source.SourceType == query.SourceType && source.ExternalId == query.ExternalId
                    || normalizedMusicBrainzId.Length > 0
                        && source.NormalizedMusicBrainzRecordingId == normalizedMusicBrainzId
                    || normalizedIsrc != null && source.NormalizedIsrc == normalizedIsrc
                    || normalizedTitle.Length > 0 && normalizedArtist.Length > 0
                        && source.NormalizedTitle == normalizedTitle
                        && source.NormalizedArtist == normalizedArtist))
            .OrderBy(source => source.SourceType).ThenBy(source => source.ExternalId)
            .Take(MaximumMetadataCandidates + 1).ToListAsync(cancellationToken);
        var rows = sourceRows.Concat(_dbContext.ProviderCatalogItems.Local)
            .DistinctBy(source => source.Id)
            .Where(source => MatchesPublicCatalogQuery(source, query, normalizedIsrc,
                normalizedMusicBrainzId, normalizedTitle, normalizedArtist, now)).ToArray();
        // Private metadata is a last resort when no shared recording matches the
        // query. It must not override a shared match or resolve shared ambiguity.
        if (rows.Length == 0)
        {
            var owned = await FindUniqueMetadataObservationAsync(query, batch, cancellationToken);
            return owned?.TrackId is { } trackId
                ? new TrackIdentityMatch(await LoadRequiredTrackAsync(trackId, cancellationToken),
                    TrackIdentityMatchKind.Metadata, "Matched this user's existing observation metadata.",
                    SupportingObservationId: owned.Id)
                : null;
        }
        if (rows.Length > MaximumMetadataCandidates) return null;
        var trackIds = rows.Select(source => source.TrackId!.Value).Distinct().ToArray();
        var existingTrackIds = await _dbContext.Tracks.AsNoTracking().Where(track => trackIds.Contains(track.Id))
            .Select(track => track.Id).ToHashSetAsync(cancellationToken);
        var localTracks = _dbContext.Tracks.Local;
        existingTrackIds.UnionWith(trackIds.Where(id => localTracks.FindEntry(id) is not null));
        var queryObservation = CreateQueryObservation(query);
        var candidates = rows.Where(source => existingTrackIds.Contains(source.TrackId!.Value))
            .Select(source =>
            {
                var facts = ProviderCatalogPolicy.ReadFacts(source, now);
                return facts is null ? null : ProviderCatalogPolicy.Candidate(source, facts);
            }).Where(candidate => candidate is not null).Cast<TrackMatchSearchCandidate>().ToArray();
        if (candidates.Length == 0) return null;
        var assessment = TrackMatchDecisionEngine.Evaluate(queryObservation, candidates, _options);
        if (assessment.Decision.AcceptedCandidate is not { } accepted) return null;
        var credibleTrackIds = assessment.Ranked.Where(result => result.IsAutoMatchEligible
                && result.Score >= _options.AmbiguousThreshold)
            .Select(result => rows.FirstOrDefault(source => source.SourceType == result.Candidate.CandidateSource
                && source.ExternalId == result.Candidate.ExternalId)?.TrackId)
            .Where(id => id.HasValue).Select(id => id!.Value).Distinct().Take(2).ToArray();
        if (credibleTrackIds.Length != 1) return null;
        var acceptedRow = rows.FirstOrDefault(source => source.SourceType == accepted.Candidate.CandidateSource
            && source.ExternalId == accepted.Candidate.ExternalId
            && ProviderCatalogPolicy.IsVerified(source, now)
            && source.TrackId == credibleTrackIds[0]);
        if (acceptedRow is null || !existingTrackIds.Contains(acceptedRow.TrackId!.Value)) return null;
        return new TrackIdentityMatch(await LoadRequiredTrackAsync(acceptedRow.TrackId!.Value, cancellationToken), TrackIdentityMatchKind.Metadata,
            "Matched against a current verified public provider record.", acceptedRow);
    }

    private static bool MatchesPublicCatalogQuery(
        ProviderCatalogItem source,
        TrackIdentityQuery query,
        string? normalizedIsrc,
        string normalizedMusicBrainzId,
        string normalizedTitle,
        string normalizedArtist,
        DateTimeOffset now)
    {
        if (!ProviderCatalogPolicy.IsVerified(source, now))
            return false;
        if (source.SourceType == query.SourceType && source.ExternalId == query.ExternalId)
            return true;
        if (normalizedMusicBrainzId.Length > 0 && source.NormalizedMusicBrainzRecordingId == normalizedMusicBrainzId
            || normalizedIsrc is not null && source.NormalizedIsrc == normalizedIsrc
            || normalizedTitle.Length > 0 && normalizedArtist.Length > 0
                && source.NormalizedTitle == normalizedTitle && source.NormalizedArtist == normalizedArtist)
            return true;

        var needsRecording = normalizedMusicBrainzId.Length > 0 && source.NormalizedMusicBrainzRecordingId is null;
        var needsIsrc = normalizedIsrc is not null && source.NormalizedIsrc is null;
        var needsTitle = normalizedTitle.Length > 0 && normalizedArtist.Length > 0
            && (source.NormalizedTitle is null || source.NormalizedArtist is null);
        if (!needsRecording && !needsIsrc && !needsTitle) return false;
        var facts = ProviderCatalogNormalizedFacts.FromJson(source.FactsJson);
        return needsRecording && facts.MusicBrainzRecordingId == normalizedMusicBrainzId
            || needsIsrc && facts.Isrc == normalizedIsrc
            || needsTitle && (source.NormalizedTitle ?? facts.Title) == normalizedTitle
                && (source.NormalizedArtist ?? facts.Artist) == normalizedArtist;
    }

    private async Task<TrackObservation?> FindUniqueMetadataObservationAsync(
        TrackIdentityQuery query,
        OwnerObservationBatch? batch,
        CancellationToken cancellationToken)
    {
        if (query.OwnerUserId is not { } ownerId) return null;
        var queryObservation = CreateQueryObservation(query);
        var queryHypotheses = TrackObservationParser.ParseSearchHypotheses(queryObservation);
        if (!queryHypotheses.Any(hypothesis => TrackTextNormalizer.Normalize(hypothesis.SearchTitle).Length > 0))
            return null;
        batch ??= CreateOwnerBatch(ownerId);
        var scoredCandidates = new List<TrackMatchScoredCandidate>();
        var byIdentity = new Dictionary<(string Source, string Id), TrackObservation>();
        // Any candidate above the score floor can affect recording identity families,
        // including cross-provider ISRC consensus between different titles.
        foreach (var prepared in await batch.GetCandidatesAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observation = prepared.Observation;
            if (observation.Id == query.ExcludedObservationId) continue;
            var scored = TrackMatchScorer.Score(queryObservation, prepared.Candidate, _options,
                queryHypotheses, prepared.Hypotheses);
            if (scored.Score < _options.MinimumCandidateScore
                || !await batch.Associations.CanReuseObservationResultAsync(observation, ownerId, cancellationToken)) continue;
            byIdentity[(observation.SourceType, observation.ExternalId)] = observation;
            scoredCandidates.Add(scored);
        }
        var assessment = TrackMatchDecisionEngine.EvaluateScored(scoredCandidates, _options);
        if (assessment.Decision.AcceptedCandidate is not { } accepted) return null;
        // Several stored source observations can support one Track. Never choose
        // between distinct Tracks just because one provider snapshot scores higher.
        // Ineligible alternatives, such as a Live version, do not make an otherwise
        // accepted identity ambiguous.
        var credibleTrackIds = assessment.Ranked
            .Where(result => result.IsAutoMatchEligible
                && result.Score >= _options.AmbiguousThreshold)
            .Select(result => byIdentity.TryGetValue(
                (result.Candidate.CandidateSource, result.Candidate.ExternalId), out var observation)
                    ? observation.TrackId
                    : null)
            .Where(trackId => trackId.HasValue)
            .Select(trackId => trackId!.Value)
            .Distinct()
            .Take(2)
            .ToArray();
        if (credibleTrackIds.Length != 1)
            return null;

        return byIdentity.TryGetValue(
                (accepted.Candidate.CandidateSource, accepted.Candidate.ExternalId), out var acceptedObservation)
            && acceptedObservation.TrackId == credibleTrackIds[0]
                ? acceptedObservation
                : null;
    }

    internal OwnerObservationBatch CreateOwnerBatch(int ownerId) => new(_dbContext, _options, ownerId);

    internal sealed class OwnerObservationBatch(ApplicationDbContext db, TrackMatchingOptions options, int ownerId)
    {
        private IReadOnlyList<PreparedObservation>? _stored;
        private readonly Dictionary<Guid, PreparedObservation?> _tracked = [];
        private readonly Dictionary<(string Source, string Id), TrackObservation> _trackedBySource = [];

        internal ProviderRecordingAssociations Associations { get; } = new(db, options);
        internal int OwnerId => ownerId;

        internal void Refresh(TrackObservation observation)
        {
            if (observation.OwnerUserId != ownerId) return;
            _trackedBySource[(observation.SourceType, observation.ExternalId)] = observation;
            // Keep the ID even when the new state is ineligible. It supersedes the stored row.
            _tracked[observation.Id] = Prepare(observation);
        }

        internal TrackObservation? FindTracked(string source, string id) => _trackedBySource.GetValueOrDefault((source, id));

        internal async Task<IEnumerable<PreparedObservation>> GetCandidatesAsync(CancellationToken ct)
        {
            if (_stored is null)
            {
                foreach (var observation in db.TrackObservations.Local)
                    Refresh(observation);

                var observations = await db.TrackObservations.AsNoTracking()
                    .Where(item => item.OwnerUserId == ownerId
                        && item.InputKind == ObservationInputKind.Private
                        && item.TrackId != null
                        && item.Title != null && item.Title.Trim() != ""
                        && (item.MatchStatus == TrackMatchingStatuses.Matched
                            || (item.MatchStatus == TrackMatchingStatuses.Pending
                                && item.MatchProvenanceJson == null
                                && item.AcceptedCandidateId == null)))
                    .OrderBy(item => item.Id)
                    .ToListAsync(ct);
                var stored = observations.Where(item => !_tracked.ContainsKey(item.Id))
                    .Select(Prepare).OfType<PreparedObservation>().ToArray();
                await Associations.LoadReuseEvidenceAsync(
                    _tracked.Values.OfType<PreparedObservation>().Concat(stored).Select(item => item.Observation),
                    ownerId, ct);
                _stored = stored;
            }

            return _tracked.Values.OfType<PreparedObservation>()
                .Concat(_stored.Where(item => !_tracked.ContainsKey(item.Observation.Id)));
        }

        private PreparedObservation? Prepare(TrackObservation observation)
        {
            if (observation.InputKind != ObservationInputKind.Private || observation.TrackId is null
                || (observation.MatchStatus != TrackMatchingStatuses.Matched
                    && !ProviderRecordingAssociations.IsLegacyPrivateResult(observation))
                || ObservationInput.Read(observation, ownerId, DateTimeOffset.UtcNow) is not { } input)
                return null;

            var candidate = ToSearchCandidate(input);
            return new(observation, candidate, TrackMatchScorer.ParseCandidate(candidate));
        }
    }

    internal sealed record PreparedObservation(TrackObservation Observation,
        TrackMatchSearchCandidate Candidate, IReadOnlyList<ParsedTrackMetadata> Hypotheses);

    private static ObservationInput CreateQueryObservation(TrackIdentityQuery query)
    {
        var metadata = ObservationInput.ReadOperationMetadata(query.RawMetadata);
        metadata.Isrc = query.Isrc ?? metadata.Isrc;
        metadata.MbidRecording = query.MusicBrainzRecordingId ?? metadata.MbidRecording;
        return new ObservationInput
        {
            SourceType = query.SourceType, ExternalId = query.ExternalId, Title = query.Title,
            Artist = query.ArtistCredits is { Count: > 0 } ? string.Join(", ", query.ArtistCredits) : query.Artist,
            DurationSeconds = query.DurationSeconds, Metadata = metadata
        };
    }

    internal static TrackMatchSearchCandidate ToSearchCandidate(ObservationInput input)
    {
        return new TrackMatchSearchCandidate
        {
            CandidateSource = input.SourceType, ExternalId = input.ExternalId,
            Title = input.Title, Artist = input.Artist, DurationSeconds = input.DurationSeconds,
            ArtistCredits = input.Metadata.ArtistIdentities.Select(credit => credit.Name).ToArray(),
            ArtistIdentities = input.Metadata.ArtistIdentities,
            Isrc = input.Metadata.Isrc, MbidRecording = input.Metadata.MbidRecording,
            RawMetadata = System.Text.Json.JsonSerializer.Serialize(input.Metadata)
        };
    }

    private async Task<Track> LoadRequiredTrackAsync(
        Guid trackId,
        CancellationToken cancellationToken)
    {
        var localTrack = _dbContext.Tracks.Local.FindEntry(trackId)?.Entity;
        if (localTrack != null)
        {
            var credits = _dbContext.Entry(localTrack).Collection(track => track.ArtistCredits);
            if (_dbContext.Entry(localTrack).State != EntityState.Added && !credits.IsLoaded)
            {
                await credits.Query()
                    .Include(credit => credit.Artist)
                    .LoadAsync(cancellationToken);
            }
            var sources = _dbContext.Entry(localTrack).Collection(track => track.ProviderItems);
            if (_dbContext.Entry(localTrack).State != EntityState.Added && !sources.IsLoaded)
            {
                await sources.Query().LoadAsync(cancellationToken);
            }

            return localTrack;
        }

        return await _dbContext.Tracks
            .Include(track => track.ArtistCredits)
                .ThenInclude(credit => credit.Artist)
            .Include(track => track.ProviderItems)

            .SingleOrDefaultAsync(track => track.Id == trackId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Track identity mapping references missing track {trackId}.");
    }

    public static string? NormalizeIsrc(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return string.Concat(value.Where(char.IsLetterOrDigit)).ToUpperInvariant();
    }
}
