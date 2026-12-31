using System.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistLinkLifecycleService
{
    public async Task<PlaylistSyncStatus> DecideRecordingAsync(int userId, Guid playlistId, Guid mappingId,
        Guid entryId, string previewToken, string decision, CancellationToken ct)
    {
        if (decision is not ("keep" or "undo" or "merge"))
            throw new PlatformApiException("invalid_recording_decision", "Choose to keep, undo, or merge this recording decision.", 400);

        await coordinator.WithLifecycleLeaseAsync(userId, playlistId,
            (playlist, token) => SaveRecordingDecisionAsync(playlist, mappingId, entryId, previewToken, decision, token), ct);
        return await GetStatusAsync(userId, playlistId, ct);
    }

    private async Task SaveRecordingDecisionAsync(Playlist playlist, Guid mappingId, Guid entryId,
        string previewToken, string decision, CancellationToken ct)
    {
        if (previewToken?.Length != 64 || playlist.SyncLeaseId is null) throw RecordingPreviewChanged();
        var keep = decision == "keep";

        await using var store = PlaylistReadIngestion.CreateContext(db);
        try
        {
            await new PlaylistSyncCoordinator.PlaylistTransactionStrategy(store).ExecuteAsync(async () =>
            {
                await using var transaction = decision == "merge" && store.Database.IsNpgsql()
                    ? await store.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct)
                    : store.Database.IsRelational() ? await store.Database.BeginTransactionAsync(ct) : null;
                if (decision == "merge") await FenceRecordingMergeAsync(store, playlist, ct);
                var review = await PlaylistHeldSongs.ReviewAsync(store, playlist, mappingId, entryId, ct);
                if (review is null || review.Token != previewToken) throw RecordingPreviewChanged();
                if (decision == "merge")
                {
                    await MergeYouTubeRecordingAsync(store, playlist, mappingId, entryId,
                        review.TokenVersion, review.Merge ?? throw RecordingPreviewChanged(), ct);
                    if (transaction is not null) await transaction.CommitAsync(ct);
                    await db.Entry(playlist).ReloadAsync(ct);
                    return;
                }
                if (keep == review.Kept)
                    throw RecordingPreviewChanged();

                var saved = await store.PlaylistRecordingDecisions.AsTracking().SingleOrDefaultAsync(item =>
                    item.MappingId == mappingId && item.EntryId == entryId, ct);
                if (saved?.Version != review.Version) throw RecordingPreviewChanged();
                if (saved is null)
                {
                    saved = new PlaylistRecordingDecision { MappingId = mappingId, EntryId = entryId, EvidenceFingerprint = review.EvidenceFingerprint };
                    store.PlaylistRecordingDecisions.Add(saved);
                }
                saved.EvidenceFingerprint = review.EvidenceFingerprint;
                saved.Keep = keep;
                // Undo advances the version too, so it retires the previous Keep button.
                saved.Version = Guid.NewGuid();

                // Observation matching and catalog refresh can run independently
                // of the playlist lease. Recheck the exact preview before committing.
                if (transaction is null)
                {
                    var current = await PlaylistHeldSongs.ReviewAsync(store, playlist, mappingId, entryId, ct);
                    if (current?.Token != review.Token || current.Version != review.Version) throw RecordingPreviewChanged();
                }

                await store.SaveChangesAsync(ct);
                if (transaction is not null)
                {
                    var current = await PlaylistHeldSongs.ReviewAsync(store, playlist, mappingId, entryId, ct);
                    if (current is null || current.Generation != review.Generation || current.TokenVersion != review.TokenVersion
                        || current.EvidenceFingerprint != saved.EvidenceFingerprint
                        || current.Version != saved.Version || current.Kept != keep)
                        throw RecordingPreviewChanged();
                    await transaction.CommitAsync(ct);
                }
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            throw RecordingPreviewChanged();
        }
        catch (PlatformApiException ex) when (decision == "merge" && ex.Code is "remote_changed" or "youtube_account_changed")
        {
            throw RecordingPreviewChanged();
        }
        catch (Exception ex) when (ex.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.ForeignKeyViolation
                or PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
        {
            throw RecordingPreviewChanged();
        }
    }

    private static PlatformApiException RecordingPreviewChanged() => new("recording_preview_changed",
        "The playlist recording comparison changed. Refresh and review the latest songs before choosing again.", 409);
}
