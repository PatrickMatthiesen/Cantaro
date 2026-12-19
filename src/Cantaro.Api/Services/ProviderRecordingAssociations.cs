using System.Text.Json;
using Cantaro.Api.Configuration;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

/// <summary>Associates independently verified provider facts with recordings, never with playlist authority.</summary>
internal sealed class ProviderRecordingAssociations(ApplicationDbContext db, TrackMatchingOptions? options = null,
    TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    private readonly Dictionary<Guid, TrackObservation?> _supportingObservations = [];
    private readonly Dictionary<Guid, TrackResolutionCandidate?> _acceptedCandidates = [];
    private readonly Dictionary<Guid, ProviderCatalogItem?> _catalogEvidence = [];
    private int? _evidenceOwner;

    internal async Task LoadReuseEvidenceAsync(IEnumerable<TrackObservation> observations, int ownerId, CancellationToken ct)
    {
        if (_evidenceOwner != ownerId)
        {
            _supportingObservations.Clear();
            _acceptedCandidates.Clear();
            _catalogEvidence.Clear();
            _evidenceOwner = ownerId;
        }
        var frontier = observations.Where(item => item.OwnerUserId == ownerId && item.TrackId is not null).ToArray();
        var catalogIds = new HashSet<Guid>();
        var candidateIds = new HashSet<Guid>();
        while (frontier.Length > 0)
        {
            var provenance = frontier.Select(ObservationInput.ReadMatchProvenance).OfType<ObservationMatchProvenance>().ToArray();
            catalogIds.UnionWith(provenance.Select(item => item.CatalogItemId).OfType<Guid>());
            candidateIds.UnionWith(frontier.Select(item => item.AcceptedCandidateId).OfType<Guid>());
            var ids = provenance.Select(item => item.ObservationId).OfType<Guid>().Distinct()
                .Where(id => !_supportingObservations.ContainsKey(id)).ToArray();
            if (ids.Length == 0) break;
            var nextFrontier = new List<TrackObservation>();
            foreach (var chunk in ids.Chunk(256))
            {
                var loaded = await db.TrackObservations.AsNoTracking().Include(item => item.ProviderCatalogItem)
                    .Where(item => item.OwnerUserId == ownerId && chunk.Contains(item.Id)).ToListAsync(ct);
                foreach (var id in chunk) _supportingObservations.Add(id, null);
                foreach (var observation in loaded)
                {
                    _supportingObservations[observation.Id] = observation;
                    nextFrontier.Add(observation);
                }
            }
            frontier = [.. nextFrontier];
        }
        var acceptedIds = candidateIds.Where(id => !_acceptedCandidates.ContainsKey(id)).ToArray();
        foreach (var chunk in acceptedIds.Chunk(256))
        {
            var candidates = await db.TrackResolutionCandidates.AsNoTracking().Include(item => item.ProviderCatalogItem)
                .Where(item => chunk.Contains(item.Id) && item.TrackObservation!.OwnerUserId == ownerId).ToListAsync(ct);
            foreach (var id in chunk) _acceptedCandidates.Add(id, null);
            foreach (var candidate in candidates) _acceptedCandidates[candidate.Id] = candidate;
        }
        var providerIds = catalogIds.Where(id => !_catalogEvidence.ContainsKey(id)).ToArray();
        foreach (var chunk in providerIds.Chunk(256))
        {
            var sources = await db.ProviderCatalogItems.AsNoTracking().Where(item => chunk.Contains(item.Id)).ToListAsync(ct);
            foreach (var id in chunk) _catalogEvidence.Add(id, null);
            foreach (var source in sources) _catalogEvidence[source.Id] = source;
        }
    }

    public async Task<bool> CanReuseObservationResultAsync(TrackObservation observation, int ownerUserId,
        CancellationToken ct)
        => await CanReuseObservationResultAsync(observation, ownerUserId, [], ct);

    private async Task<bool> CanReuseObservationResultAsync(TrackObservation observation, int ownerUserId,
        HashSet<Guid> visited, CancellationToken ct)
    {
        if (observation.OwnerUserId != ownerUserId || ownerUserId <= 0
            || observation.TrackId is not { } trackId || !visited.Add(observation.Id)) return false;
        if (observation.MatchStatus != TrackMatchingStatuses.Matched && !IsLegacyPrivateResult(observation)) return false;
        var now = Now;
        var input = ObservationInput.Read(observation, ownerUserId, now);
        if (input is null) return false;
        if (ObservationInput.HasReviewedResult(observation)) return true;
        var source = observation.InputKind == ObservationInputKind.Public ? observation.ProviderCatalogItem : null;
        if (ProviderCatalogPolicy.IsVerified(source, now)) return source!.TrackId == trackId;
        if (source is { AssociationState: RecordingAssociationState.Conflicted }
            || (source?.TrackId is { } sourceTrackId && sourceTrackId != trackId)) return false;

        var provenance = ObservationInput.ReadMatchProvenance(observation);
        if (provenance?.Kind == ObservationMatchKind.OwnerSource)
            return observation.InputKind == ObservationInputKind.Private && provenance.CatalogItemId is null
                || (source is not null && source.Id == provenance.CatalogItemId && source.Revision == provenance.CatalogRevision);
        if (provenance?.Kind is ObservationMatchKind.LocalMetadata or ObservationMatchKind.ExactProvider)
            return await SupportsTrackAsync(provenance, input, trackId, ownerUserId, visited, ct);

        if (observation.AcceptedCandidateId is not { } acceptedId)
            return IsLegacyPrivateResult(observation);

        if (provenance is not null ? provenance.Kind != ObservationMatchKind.Candidate : source?.TrackId is not null)
            return false;
        if (_evidenceOwner != ownerUserId || !_acceptedCandidates.TryGetValue(acceptedId, out var candidate))
            candidate = await db.TrackResolutionCandidates.AsNoTracking().Include(row => row.ProviderCatalogItem)
                .SingleOrDefaultAsync(row => row.Id == acceptedId && row.TrackObservationId == observation.Id, ct);
        if (candidate is not { IsAccepted: true } || candidate.TrackObservationId != observation.Id
            || TrackMatchCandidateInput.Read(candidate, now) is not { } candidateInput
            || !Matches(input, candidateInput)) return false;

        if (candidate.ProviderCatalogItem is { } catalog)
        {
            if (ProviderCatalogPolicy.IsVerified(catalog, now)) return catalog.TrackId == trackId;
            if (catalog is { TrackId: not null } or { AssociationState: RecordingAssociationState.Conflicted }) return false;
        }
        if (provenance is { CatalogItemId: not null } or { ObservationId: not null })
        {
            var candidateEvidence = CandidateEvidence(candidateInput);
            return await SupportsTrackAsync(provenance, candidateEvidence, trackId, ownerUserId, visited, ct);
        }
        return candidate.ProviderCatalogItemId is null && provenance?.Kind == ObservationMatchKind.Candidate;
    }

    internal static bool IsLegacyPrivateResult(TrackObservation observation) =>
        observation is { InputKind: ObservationInputKind.Private, MatchProvenanceJson: null, AcceptedCandidateId: null }
        && observation.MatchStatus is TrackMatchingStatuses.Matched or TrackMatchingStatuses.Pending;

    private async Task<bool> SupportsTrackAsync(ObservationMatchProvenance provenance, ObservationInput input,
        Guid trackId, int ownerUserId, HashSet<Guid> visited, CancellationToken ct)
    {
        var now = Now;
        if (provenance.CatalogItemId is { } catalogId)
        {
            if (_evidenceOwner != ownerUserId || !_catalogEvidence.TryGetValue(catalogId, out var item))
                item = await db.ProviderCatalogItems.AsNoTracking().SingleOrDefaultAsync(row => row.Id == catalogId, ct);
            return ProviderCatalogPolicy.IsVerified(item, now) && item!.TrackId == trackId
                && ProviderCatalogPolicy.ReadFacts(item, now) is { } facts
                && (item.SourceType == input.SourceType && item.ExternalId == input.ExternalId
                    || Matches(input, ProviderCatalogPolicy.Candidate(item, facts)));
        }
        if (provenance.ObservationId is not { } observationId) return false;
        if (_evidenceOwner != ownerUserId || !_supportingObservations.TryGetValue(observationId, out var supporting))
            supporting = await db.TrackObservations.AsNoTracking().Include(row => row.ProviderCatalogItem)
                .SingleOrDefaultAsync(row => row.Id == observationId && row.OwnerUserId == ownerUserId, ct);
        return supporting?.TrackId == trackId
            && ObservationInput.Read(supporting, ownerUserId, now) is { } supportInput
            && (supportInput.SourceType == input.SourceType && supportInput.ExternalId == input.ExternalId
                || Matches(input, TrackIdentityResolver.ToSearchCandidate(supportInput)))
            && await CanReuseObservationResultAsync(supporting, ownerUserId, visited, ct);
    }

    public bool Matches(ObservationInput input, TrackMatchSearchCandidate candidate) =>
        TrackMatchDecisionEngine.Evaluate(input, [candidate], options ?? new TrackMatchingOptions())
            .Decision.AcceptedCandidate is not null;

    private static ObservationInput CandidateEvidence(TrackMatchSearchCandidate candidate)
    {
        var metadata = ObservationInput.ReadOperationMetadata(candidate.RawMetadata);
        metadata.Isrc = candidate.Isrc ?? metadata.Isrc;
        metadata.MbidRecording = candidate.MbidRecording ?? metadata.MbidRecording;
        return new ObservationInput
        {
            SourceType = candidate.CandidateSource, ExternalId = candidate.ExternalId, Title = candidate.Title,
            Artist = candidate.Artist, DurationSeconds = candidate.DurationSeconds, Metadata = metadata
        };
    }

    public async Task<bool> IsRejectedByOwnerAsync(int ownerUserId, string sourceType, string externalId,
        CancellationToken ct) =>
        await db.TrackObservations.AnyAsync(row => row.OwnerUserId == ownerUserId && row.SourceType == sourceType
            && row.ExternalId == externalId && row.MatchStatus == TrackMatchingStatuses.NotMusic, ct);

    internal static bool ConflictsWithCatalogRevision(TrackObservation observation, ProviderCatalogItem source)
    {
        var match = ObservationInput.ReadMatchProvenance(observation);
        if (match?.Kind == ObservationMatchKind.Invalidated) return true;
        if (match?.CatalogItemId != source.Id) return false;
        // SetExactResult pins the item. The verified association carries its facts revision.
        if (match.Kind == ObservationMatchKind.ExactProvider && match.CatalogRevision is null) return false;
        return match.CatalogRevision != source.Revision;
    }

    public static void SetExactResult(TrackObservation observation, ProviderCatalogItem source)
    {
        observation.TrackId = source.TrackId;
        observation.MatchStatus = TrackMatchingStatuses.Matched;
        observation.AcceptedCandidateId = null;
        observation.ResolutionNotes = "Matched a current verified public provider association.";
        ObservationInput.RecordMatch(observation, new(ObservationMatchKind.ExactProvider, source.Id));
    }

    public static void InvalidateResult(TrackObservation observation)
    {
        observation.TrackId = null;
        observation.MatchStatus = TrackMatchingStatuses.Pending;
        observation.AcceptedCandidateId = null;
        observation.LastMatchError = null;
        observation.UpdatedAt = DateTimeOffset.UtcNow;
        observation.ResolutionNotes = "The recording evidence changed. A new match is required.";
        ObservationInput.RecordMatch(observation, new(ObservationMatchKind.Invalidated));
    }

    public Task<bool> RefreshObservationResultAsync(TrackObservation observation,
        PlaylistCanonicalReconciliationService reconciler, CancellationToken ct)
        => RefreshObservationResultCoreAsync(observation,
            (id, trackId) => reconciler.ReconcileObservationAsync(id, trackId, ct), null, ct);

    internal Task<bool> RefreshObservationResultAsync(TrackObservation observation, CancellationToken ct,
        Action<Guid, Guid?> reconcile, ProviderCatalogItem? privateSource, bool queued)
        => RefreshObservationResultCoreAsync(observation, (id, trackId) =>
        {
            reconcile(id, trackId);
            return Task.CompletedTask;
        }, new RefreshEvidence(privateSource, queued), ct);

    private sealed record RefreshEvidence(ProviderCatalogItem? PrivateSource, bool Queued);

    private async Task<bool> RefreshObservationResultCoreAsync(TrackObservation observation,
        Func<Guid, Guid?, Task> reconcile, RefreshEvidence? evidence, CancellationToken ct)
    {
        if (observation.MatchStatus == TrackMatchingStatuses.NotMusic || ObservationInput.HasReviewedResult(observation))
            return false;
        if (await CanReuseObservationResultAsync(observation, observation.OwnerUserId, ct)) return false;

        var source = observation.InputKind == ObservationInputKind.Public ? observation.ProviderCatalogItem : null;
        if (source is not null && !ProviderCatalogPolicy.IsVerified(source, Now)
            && (source is not { AssociationState: RecordingAssociationState.Verified, AssociationEvidenceJson: not null }
                || await RevalidateExactAsync(source, ct) is null))
            source = null;
        if (source is null && observation.InputKind == ObservationInputKind.Private)
            source = evidence is null ? await FindUsableAsync(observation.SourceType, observation.ExternalId, ct)
                : ProviderCatalogPolicy.IsVerified(evidence.PrivateSource, Now) ? evidence.PrivateSource : null;
        if (source is not null)
        {
            SetExactResult(observation, source);
            await reconcile(observation.Id, observation.TrackId);
            return false;
        }

        if (observation.TrackId is not null || observation.MatchStatus == TrackMatchingStatuses.Matched)
        {
            InvalidateResult(observation);
            await reconcile(observation.Id, null);
            return true;
        }
        return observation.MatchStatus == TrackMatchingStatuses.Pending && observation.LastMatchAttemptedAt is null
            && !(evidence?.Queued ?? await db.TrackMatchQueueItems.AnyAsync(row => row.TrackObservationId == observation.Id, ct));
    }

    public async Task<ProviderCatalogItem?> LoadCandidateAsync(TrackMatchSearchCandidate candidate, CancellationToken ct)
    {
        if (candidate.ProviderCatalogItemId is not { } id || candidate.ProviderCatalogRevision is null) return null;
        var item = await db.ProviderCatalogItems.SingleOrDefaultAsync(row => row.Id == id, ct);
        if (item is not null && db.Entry(item).State != EntityState.Added)
            await db.Entry(item).ReloadAsync(ct);
        return item is not null && db.Entry(item).State != EntityState.Detached
            && item.SourceType == candidate.CandidateSource && item.ExternalId == candidate.ExternalId
            && item.Revision == candidate.ProviderCatalogRevision && ProviderCatalogPolicy.ReadFacts(item, Now) is not null
            ? item : null;
    }

    public async Task<ProviderCatalogItem?> FindUsableAsync(string source, string externalId, CancellationToken ct)
    {
        var mapping = await db.ProviderCatalogItems.AsNoTracking()
            .SingleOrDefaultAsync(row => row.SourceType == source && row.ExternalId == externalId, ct);
        return ProviderCatalogPolicy.IsVerified(mapping, Now) ? mapping : null;
    }

    public async Task<Track?> RevalidateExactAsync(ProviderCatalogItem item, CancellationToken ct)
    {
        var mapping = await db.ProviderCatalogItems.SingleOrDefaultAsync(row => row.SourceType == item.SourceType
            && row.ExternalId == item.ExternalId, ct);
        if (mapping is not { AssociationState: RecordingAssociationState.Verified, AssociationEvidenceJson: not null }
            || mapping.AssociationMethod is not ("provider_origin" or "independent_recording")) return null;
        var track = await db.Tracks.Include(row => row.ProviderItems)
            .SingleAsync(row => row.Id == mapping.TrackId, ct);
        return await TryAssociateAsync(track, item, null, false, ct) ? track : null;
    }

    public async Task<bool> TryAssociateCandidateAsync(Track track, TrackMatchSearchCandidate candidate,
        ProviderCatalogFacts? independentFacts, bool providerOrigin, CancellationToken ct)
    {
        var item = await LoadCandidateAsync(candidate, ct);
        return item is not null && await TryAssociateAsync(track, item, independentFacts, providerOrigin, ct);
    }

    // Callers capture independentFacts before search/acquisition can change a mapping.
    // providerOrigin is reserved for a recording originating from an actual verified
    // provider response. Manual choices never use that path.
    public async Task<bool> TryAssociateAsync(Track track, ProviderCatalogItem item,
        ProviderCatalogFacts? independentFacts, bool providerOrigin, CancellationToken ct)
    {
        var facts = ProviderCatalogPolicy.ReadFacts(item, Now);
        if (facts is null) return false;
        // The catalog item carries both facts and association concurrency tokens.
        var mapping = item;
        if (mapping.AssociationState == RecordingAssociationState.Conflicted) return false;

        // A prior association's stored evidence may revalidate that same provider key.
        // Caller-supplied candidates and legacy confidence/origin JSON cannot do so.
        var retainedOrigin = false;
        var hasVerifiedAnchor = mapping.TrackId == track.Id
            && mapping.AssociationState == RecordingAssociationState.Verified
            && mapping.AssociationEvidenceJson is not null;
        if (mapping.TrackId is not null && mapping.TrackId != track.Id && independentFacts is null) return false;
        if (mapping.TrackId == track.Id && mapping is { AssociationState: RecordingAssociationState.Verified,
                AssociationEvidenceJson: not null }
            && mapping.AssociationMethod is "provider_origin" or "independent_recording")
        {
            try { independentFacts = JsonSerializer.Deserialize<ProviderCatalogFacts>(mapping.AssociationEvidenceJson);
                retainedOrigin = mapping.AssociationMethod == "provider_origin"; }
            catch (JsonException) { return false; }
        }
        var otherPublicAssociation = track.ProviderItems.Any(row => row.SourceType != item.SourceType
            && ProviderCatalogPolicy.IsVerified(row, Now));
        if (independentFacts is null)
        {
            if (!providerOrigin || otherPublicAssociation) return false;
        }
        else if (!Corroborates(independentFacts, item, facts, retainedOrigin)) return false;

        // The revision participates in the same save transaction as the mapping.
        // A concurrent facts change or withdrawal rejects this stale assertion.
        if (db.Entry(item).State != EntityState.Added)
            db.Entry(item).Property(row => row.Revision).IsModified = true;

        if (mapping.TrackId is not null && mapping.TrackId != track.Id)
        {
            // Only corroborated evidence may quarantine an existing association.
            // A caller holding a catalog reference cannot invalidate it by itself.
            if (independentFacts is not null)
            {
                mapping.AssociationState = RecordingAssociationState.Conflicted;
                mapping.AssociationRevision++;
            }
            return false;
        }

        mapping.TrackId = track.Id;
        mapping.Track = track;
        mapping.AssociationFactsRevision = item.Revision;
        mapping.AssociationState = RecordingAssociationState.Verified;
        mapping.AssociationMethod = providerOrigin && independentFacts is null || retainedOrigin ? "provider_origin" : "independent_recording";
        mapping.AssociationVerifiedAt = Now;
        // Freeze comparison inputs, not a second provider display payload. This
        // anchor must survive later facts refreshes without corroborating itself.
        var anchor = independentFacts ?? facts;
        if (!hasVerifiedAnchor) mapping.AssociationEvidenceJson = JsonSerializer.Serialize(new
        {
            anchor.Title, anchor.Artist, anchor.DurationSeconds,
            Isrc = TrackIdentityResolver.NormalizeIsrc(anchor.Isrc),
            MusicBrainzRecordingId = Normalize(anchor.MusicBrainzRecordingId),
            anchor.VersionFlags,
            ArtistCredits = anchor.ArtistCredits.Select(credit => new
            {
                credit.Name, credit.CanonicalName, credit.SortName, credit.Provider, credit.ExternalId,
                credit.MusicBrainzArtistId, credit.JoinPhrase, credit.Role
            })
        });
        mapping.AssociationRevision++;
        mapping.IsOfficial = true;

        track.Isrc = TrackIdentityResolver.NormalizeIsrc(facts.Isrc);
        track.MbidRecording = facts.MusicBrainzRecordingId;
        track.VersionFlags = facts.VersionFlags;
        if (facts.ArtistCredits.Count > 0)
        {
            await new ArtistReconciliationService(db).ReconcileAsync(track, facts.ArtistCredits,
                item.SourceType, Now, ct, facts.Artist, item.Id, item.Revision);
            foreach (var credit in db.TrackArtistCredits.Local.Where(row => row.TrackId == track.Id
                && facts.ArtistCredits.Select((verifiedCredit, position) => (verifiedCredit, position))
                    .Any(verified => verified.position == row.Position
                        && verified.verifiedCredit.Name == row.CreditedName
                        && (verified.verifiedCredit.Role ?? TrackArtistRole.Primary) == row.Role)))
            {
                credit.ProviderCatalogItemId = item.Id;
                credit.ProviderCatalogItem = item;
                credit.ProviderCatalogRevision = item.Revision;
                credit.SourceCreditPosition = credit.Position;
            }
            foreach (var link in db.ArtistProviderLinks.Local.Where(row => row.Provider == item.SourceType
                         && facts.ArtistCredits.Any(credit => credit.ExternalId == row.ExternalId)))
            {
                var publicCredit = facts.ArtistCredits.First(credit => credit.ExternalId == link.ExternalId);
                link.ProfileUrl = publicCredit.ProfileUrl;
                link.ArtworkUrl = publicCredit.ArtworkUrl;
                link.RawMetadata = null;
                link.VerificationMethod = item.VerificationMethod;
                link.VerifiedAt = item.VerifiedAt;
                link.RevalidateAfter = item.RevalidateAfter;
            }
        }
        return true;
    }

    private bool Corroborates(ProviderCatalogFacts independent, ProviderCatalogItem item, ProviderCatalogFacts proposed,
        bool retainedOrigin)
    {
        var isrc = TrackIdentityResolver.NormalizeIsrc(independent.Isrc);
        var proposedIsrc = TrackIdentityResolver.NormalizeIsrc(proposed.Isrc);
        var mbid = Normalize(independent.MusicBrainzRecordingId);
        var proposedMbid = Normalize(proposed.MusicBrainzRecordingId);
        if (isrc is not null && proposedIsrc is not null && isrc != proposedIsrc
            || mbid is not null && proposedMbid is not null && mbid != proposedMbid) return false;
        if (!retainedOrigin && !(isrc is not null && isrc == proposedIsrc || mbid is not null && mbid == proposedMbid)) return false;
        if (independent.VersionFlags != proposed.VersionFlags) return false;
        var evidence = ObservationInput.FromFacts("catalog", "independent", independent);
        return TrackMatchDecisionEngine.Evaluate(evidence, [ProviderCatalogPolicy.Candidate(item, proposed)],
            options ?? new TrackMatchingOptions()).Decision.AcceptedCandidate is not null;
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
}
