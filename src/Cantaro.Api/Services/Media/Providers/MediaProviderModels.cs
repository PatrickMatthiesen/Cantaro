using System.Text.Json.Serialization;
using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public class MediaCatalogSearchRequest
{
    public required string Query { get; set; }

    public IReadOnlyCollection<string> MediaKinds { get; set; } = [];

    public int Limit { get; set; } = 25;
}

public class MediaProviderLibraryImportResult
{
    public required string ProviderId { get; set; }

    public DateTimeOffset ImportedAt { get; set; }

    public IReadOnlyList<MediaProviderLibraryItem> Items { get; set; } = [];
}

public class MediaProviderLibraryItem
{
    /// <summary>Complete provider episode history; null means the provider does not supply it.</summary>
    public IReadOnlyList<MediaProviderWatchedEpisode>? WatchedEpisodes { get; set; }

    public bool HasNonContiguousProgress { get; set; }

    internal bool HasIncompleteSimklWatchHistory { get; set; }

    public required string ProviderMediaId { get; set; }

    public string? ProviderLibraryEntryId { get; set; }

    public required string Title { get; set; }

    public string? NativeTitle { get; set; }

    public string? OriginalTitle { get; set; }

    public IReadOnlyList<string> Synonyms { get; set; } = [];

    public required string MediaKind { get; set; }

    public string? Synopsis { get; set; }

    public string? Format { get; set; }

    public string? PosterUrl { get; set; }

    public string? BackgroundUrl { get; set; }

    public string? ExternalUrl { get; set; }

    public IReadOnlyList<MediaProviderCrossReference> CrossReferences { get; set; } = [];

    public int? StartYear { get; set; }

    public int? EpisodeCount { get; set; }

    public int? ChapterCount { get; set; }

    public int? VolumeCount { get; set; }

    public int? ReleasedCount { get; set; }

    public int? TotalKnownCount { get; set; }

    public DateTimeOffset? NextReleaseAt { get; set; }

    public string? NextReleaseLabel { get; set; }

    public required string Status { get; set; }

    public decimal? Score { get; set; }

    public IReadOnlyList<string> ProviderListNames { get; set; } = [];

    public int? ProgressEpisodes { get; set; }

    public int? ProgressChapters { get; set; }

    public int? ProgressVolumes { get; set; }

    public required string PrimaryProgressDimension { get; set; }

    public required string ReleaseStatusDimension { get; set; }

    public DateTimeOffset? LastRemoteUpdateAt { get; set; }
}

public class MediaProviderSearchResult
{
    public required string ProviderId { get; set; }

    public required string ProviderMediaId { get; set; }

    public required string Title { get; set; }

    public string? NativeTitle { get; set; }

    public IReadOnlyList<string> Synonyms { get; set; } = [];

    public string? Format { get; set; }

    public string? ExternalUrl { get; set; }

    public IReadOnlyList<MediaProviderCrossReference> CrossReferences { get; set; } = [];

    public required string MediaKind { get; set; }

    public string? Synopsis { get; set; }

    public string? PosterUrl { get; set; }

    public string? BackgroundUrl { get; set; }

    public int? StartYear { get; set; }

    public int? EpisodeCount { get; set; }

    public int? ChapterCount { get; set; }

    public int? VolumeCount { get; set; }

    public required string PrimaryProgressDimension { get; set; }

    public required string ReleaseStatusDimension { get; set; }
}

public class MediaProviderTitleDetails
{
    public string? ExternalUrl { get; set; }

    public required string ProviderId { get; set; }

    public required string ProviderMediaId { get; set; }

    public required string Title { get; set; }

    public string? NativeTitle { get; set; }

    public IReadOnlyList<string> Synonyms { get; set; } = [];

    public required string MediaKind { get; set; }

    public string? Synopsis { get; set; }

    public string? Format { get; set; }

    public string? PosterUrl { get; set; }

    public string? BackgroundUrl { get; set; }

    public IReadOnlyList<MediaProviderCrossReference> CrossReferences { get; set; } = [];

    public int? StartYear { get; set; }

    public int? EpisodeCount { get; set; }

    public int? ChapterCount { get; set; }

    public int? VolumeCount { get; set; }

    public int? ReleasedCount { get; set; }

    public int? TotalKnownCount { get; set; }

    public DateTimeOffset? NextReleaseAt { get; set; }

    public string? NextReleaseLabel { get; set; }

    public required string PrimaryProgressDimension { get; set; }

    public required string ReleaseStatusDimension { get; set; }

    public IReadOnlyList<MediaProviderAvailabilityLink> AvailabilityLinks { get; set; } = [];

    public bool AvailabilityRefreshSucceeded { get; set; } = true;

    public IReadOnlyList<MediaProviderStremioTarget> StremioTargets { get; set; } = [];

    public bool AioStreamsIdentityConflict { get; set; }

    /// <summary>
    /// Legacy single-target contract. New callers should use <see cref="StremioTargets"/>.
    /// </summary>
    public MediaProviderStremioTarget? StremioTarget { get; set; }

    public IReadOnlyList<MediaProviderCharacterCredit> Characters { get; set; } = [];

    /// <summary>
    /// Provider season-relative episode metadata ordered by the provider's
    /// canonical regular-episode sequence. This is internal import metadata;
    /// API DTOs continue to expose Cantaro's overall episode number.
    /// </summary>
    public IReadOnlyList<MediaProviderWatchedEpisode>? EpisodeCatalog { get; set; }

    /// <summary>
    /// Provider specials that do not map to Cantaro's overall episode sequence.
    /// These entries are display-only and must not drive scalar progress.
    /// </summary>
    public IReadOnlyList<MediaProviderWatchedEpisode>? SpecialEpisodeCatalog { get; set; }
}

public sealed class MediaProviderStremioTarget
{
    public required string Type { get; set; }

    public required string Id { get; set; }

    public MediaProviderStremioEpisodeMapping? EpisodeMapping { get; set; }
}

public sealed class MediaProviderStremioEpisodeMapping
{
    public int? SeasonNumber { get; set; }

    public int EpisodeOffset { get; set; }
}

public sealed class MediaProviderCrossReference
{
    public required string ProviderId { get; set; }

    public required string ProviderMediaId { get; set; }

    public string? ExternalUrl { get; set; }
}

public class MediaProviderCharacterCredit
{
    public required string CharacterId { get; set; }
    public required string Name { get; set; }
    public string? ImageUrl { get; set; }
    public required string Role { get; set; }
    public string? ProviderUrl { get; set; }
    public int Order { get; set; }
}

public class MediaProviderAvailabilityLink
{
    public required string ServiceId { get; set; }

    public required string DisplayName { get; set; }

    public string? Url { get; set; }

    public required string AvailabilityKind { get; set; }

    public string? Notes { get; set; }

    public string? IconUrl { get; set; }
}

public abstract class MediaProviderWriteRequest
{
    public required string ProviderMediaId { get; set; }

    // Set at dispatch. Queued payloads do not carry credentials or an authorization decision.
    internal MediaProviderWriteAccount? WriteAccount { get; set; }
}

internal sealed record MediaProviderWriteAccount(int Id, int UserId, string Provider, string ExternalId)
{
    internal static MediaProviderWriteAccount From(ConnectedServiceAccount account) =>
        new(account.Id, account.UserId, account.Service, account.ExternalAccountId);

    internal IQueryable<ConnectedServiceAccount> Match(ApplicationDbContext db) =>
        db.ConnectedServiceAccounts.Where(account => account.Id == Id && account.UserId == UserId
            && account.Service == Provider && account.ExternalAccountId == ExternalId);

    internal async Task<ConnectedServiceAccount> ReadAsync(ApplicationDbContext db, CancellationToken cancellationToken)
    {
        var account = await Match(db).AsNoTracking().SingleOrDefaultAsync(cancellationToken)
            ?? throw Changed();
        ProviderReconnectState.RequireUsable(account);
        return account;
    }

    internal static PlatformApiException Changed() =>
        new("platform_account_changed", "The connected provider account or binding changed.", 409);
}

public class MediaProgressUpdateRequest : MediaProviderWriteRequest
{
    public int? ProgressEpisodes { get; set; }

    public int? ProgressChapters { get; set; }

    public int? ProgressVolumes { get; set; }

    public DateTimeOffset? LastKnownRemoteUpdateAt { get; set; }
}

public class MediaStatusUpdateRequest : MediaProviderWriteRequest
{
    public required string Status { get; set; }

    public DateTimeOffset? LastKnownRemoteUpdateAt { get; set; }
}

public class MediaScoreUpdateRequest : MediaProviderWriteRequest
{
    /// <summary>
    /// Canonical Cantaro score in the inclusive range 1..100; null clears it.
    /// </summary>
    public decimal? Score { get; set; }

    public DateTimeOffset? LastKnownRemoteUpdateAt { get; set; }
}

/// <summary>
/// Writes Cantaro's complete canonical library state to one provider title.
/// Providers should apply this as a single create-or-update mutation whenever
/// their API supports it.
/// </summary>
public class MediaLibraryStateSyncRequest : MediaProviderWriteRequest
{
    public bool UpdateStatus { get; set; } = true;
    public bool UpdateScore { get; set; } = true;

    /// <summary>False when only status or score changed, preserving the provider's episode history.</summary>
    public bool UpdateProgress { get; set; } = true;

    public IReadOnlyList<MediaProviderWatchedEpisode>? WatchedEpisodes { get; set; }

    public required string Status { get; set; }

    /// <summary>
    /// Canonical Cantaro score in the inclusive range 1..100; null clears it.
    /// </summary>
    public decimal? Score { get; set; }

    public int? ProgressEpisodes { get; set; }

    public int? ProgressChapters { get; set; }

    public int? ProgressVolumes { get; set; }

    public DateTimeOffset? LastKnownRemoteUpdateAt { get; set; }

    /// <summary>SIMKL episode coordinates and watch times confirmed by the preview. Null means no confirmation was recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ConfirmedSimklWatchHistory { get; set; }

    public bool ExpectMissingRemote { get; set; }
    public SimklWatchWriteCheckpoint? SimklWatchWrite { get; set; }
    public Guid? VerifiedSourceBindingId { get; set; }
    public DateTimeOffset? VerifiedSourceVersion { get; set; }

    internal Func<CancellationToken, Task>? SaveCheckpointAsync { get; set; }

    // Providers such as AniList return whole seconds. A same-second change
    // does not establish that Cantaro was edited later.
    internal static bool IsNewerVersion(DateTimeOffset? sourceVersion, DateTimeOffset targetVersion)
        => sourceVersion?.ToUnixTimeSeconds() > targetVersion.ToUnixTimeSeconds();
}

public sealed record SimklWatchWriteCheckpoint(DateTimeOffset RemoteVersion, string? AppliedStatus);

public class MediaProviderMutationResult
{
    /// <summary>Canonical status actually accepted by the provider, when returned.</summary>
    public string? AppliedStatus { get; set; }

    public int? AppliedProgressEpisodes { get; set; }

    public required string ProviderId { get; set; }

    public required string ProviderMediaId { get; set; }

    public DateTimeOffset AppliedAt { get; set; }

    public DateTimeOffset? LastRemoteUpdateAt { get; set; }
}

public sealed class MediaProviderWatchedEpisode
{
    public int? SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string? ProviderEpisodeId { get; set; }
    public string? Title { get; set; }
    public DateTimeOffset? WatchedAt { get; set; }
}

public sealed class MediaProviderEpisodeCatalogSnapshot
{
    public IReadOnlyList<MediaProviderWatchedEpisode> RegularEpisodes { get; set; } = [];
    public IReadOnlyList<MediaProviderWatchedEpisode> Specials { get; set; } = [];
}

public class MediaReleaseMetadata
{
    public required string ProviderId { get; set; }

    public required string ProviderMediaId { get; set; }

    public required string ReleaseStatusDimension { get; set; }

    public int? ReleasedCount { get; set; }

    public int? TotalKnownCount { get; set; }

    public DateTimeOffset? NextReleaseAt { get; set; }

    public string? NextReleaseLabel { get; set; }
}

public class MediaLibraryImportPersistenceResult
{
    public required string ProviderId { get; set; }

    public int ImportedCount { get; set; }

    public int CreatedTitles { get; set; }

    public int CreatedEntries { get; set; }

    public int UpdatedEntries { get; set; }

    public DateTimeOffset ImportedAt { get; set; }
}

public sealed class MediaProviderRelationGraphSnapshot
{
    public required string ProviderId { get; set; }

    public required string RootProviderMediaId { get; set; }

    public required IReadOnlyList<MediaProviderRelationGraphNode> Nodes { get; set; }

    public required IReadOnlyList<MediaProviderRelationGraphEdge> Edges { get; set; }

    /// <summary>
    /// Provider media ids whose complete outgoing relation collection was read.
    /// Related one-hop nodes that were not traversed are intentionally absent.
    /// </summary>
    public required IReadOnlyList<string> RefreshedProviderMediaIds { get; set; }

    /// <summary>
    /// True when the provider traversal reached the end of every continuity
    /// branch without hitting its safety bound. Only complete snapshots may
    /// prune source-owned relations that disappeared upstream.
    /// </summary>
    public bool IsComplete { get; set; }
}

public sealed class MediaProviderRelationGraphNode
{
    public required string ProviderMediaId { get; set; }

    public required string Title { get; set; }

    public string? NativeTitle { get; set; }

    public IReadOnlyList<string> Synonyms { get; set; } = [];

    public required string MediaKind { get; set; }

    public string? Format { get; set; }

    public string? Synopsis { get; set; }

    public string? ExternalUrl { get; set; }

    public string? PosterUrl { get; set; }

    public string? BackgroundUrl { get; set; }

    public int? StartYear { get; set; }

    public int? EpisodeCount { get; set; }

    public int? ChapterCount { get; set; }

    public int? VolumeCount { get; set; }
}

public sealed class MediaProviderRelationGraphEdge
{
    public required string MediaProviderMediaId { get; set; }

    public required string RelatedProviderMediaId { get; set; }

    public required string RelationType { get; set; }

    public string? SourceRelationId { get; set; }
}

public sealed class MediaTitleRelationSyncResult
{
    public Guid? RootMediaTitleId { get; set; }

    public int CreatedTitles { get; set; }

    public int CreatedRelations { get; set; }

    public int RemovedRelations { get; set; }

    public bool IsComplete { get; set; }
}
