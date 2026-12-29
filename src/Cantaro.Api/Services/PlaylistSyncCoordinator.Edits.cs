using Cantaro.Api.Models;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistSyncCoordinator
{
    private async Task<LinkRead?> ApplySlotEditsAsync(Playlist playlist, LinkRead read, IPlaylistSlotWriter writer,
        PlaylistSlotPlan plan, bool appending, CancellationToken ct)
    {
        var link = read.Link;
        var before = await PlaylistReceiptStore.ReadAsync(db, link, ct) ?? throw PlaylistWritePreflight.RemoteChanged();
        var revision = playlist.SyncRevision;
        var pending = PlaylistEditCheckpoint.Prepare(link, read.Account, read.Snapshot, plan);
        var prepared = false;

        async Task BeforeSendAsync(CancellationToken token)
        {
            if (prepared) throw PlaylistWritePreflight.RemoteChanged();
            await InstallIntentAsync(playlist, read, revision, pending, token);
            prepared = true;
        }

        async Task CheckpointAsync(int completed, string? successor, CancellationToken token)
        {
            var write = pending.TrackWrite!;
            var edit = write.Edit!;
            if (!prepared || completed <= edit.Completed || completed > plan.Edits.Count
                || link.Service == "youtube" && completed != edit.Completed + 1
                || link.Service == "spotify" && (string.IsNullOrWhiteSpace(successor)
                    || successor == (edit.LastRevision ?? before.ProviderRevision)))
                throw PlaylistWritePreflight.RemoteChanged();
            if (completed == plan.Edits.Count)
            {
                write = link.Service == "youtube"
                    ? write with { YouTubeAcceptedAt = clock.GetUtcNow() }
                    : write with { SpotifyAcceptedAt = clock.GetUtcNow() };
                link.AttemptCount = 0;
            }
            pending = pending with { TrackWrite = write with { Edit = edit with { Completed = completed, LastRevision = successor } } };
            link.PendingWriteJson = pending.Serialize();
            await db.SaveChangesAsync(CancellationToken.None);
            if (completed < plan.Edits.Count) await RequireCurrentIntentAsync(playlist, read, revision, token);
        }

        await writer.ApplyEditsAsync(read.Account, link.ServicePlaylistId, read.Snapshot, plan.Edits,
            BeforeSendAsync, CheckpointAsync, ct);
        if (!prepared || pending.TrackWrite!.Edit!.Completed != plan.Edits.Count)
            throw PlaylistWritePreflight.RemoteChanged();

        var slots = plan.Order.Select((original, index) =>
        {
            var slot = read.Snapshot.Tracks[original];
            return slot with
            {
                Position = index,
                ExternalId = PlaylistEditCheckpoint.ProjectedId(link.Service, slot.ExternalId, index)
            };
        }).ToArray();
        if (appending && !plan.More)
        {
            var projected = link.Service == "spotify"
                ? read.Snapshot with { Tracks = slots, Revision = pending.TrackWrite.Edit.LastRevision }
                : await writer.ConfirmEditsAsync(read.Account, link.ServicePlaylistId, read.Snapshot, slots, ct);
            if (projected is not null)
            {
                // Keep the original receipt and the completed edit intent until
                // the append preflight atomically installs the combined intent.
                if (PlaylistEditCheckpoint.Verify(link, read.Account, before, pending, projected) is null)
                    throw PlaylistWritePreflight.RemoteChanged();
                return read with { Snapshot = projected, AppliedEdits = pending };
            }
        }

        var fresh = await CaptureLinkAsync(playlist, link, ct);
        if (fresh.Capture is not { } capture || fresh.Account != read.Account)
            throw PlaylistWritePreflight.RemoteChanged();
        var actual = capture.Membership;
        var verified = PlaylistEditCheckpoint.Verify(link, read.Account, before, pending, actual)
            ?? throw new PlatformApiException("playlist_verification_failed", "Cantaro could not verify the playlist edits.", 502);
        if (slots.Length != actual.Tracks.Count || slots.Zip(actual.Tracks).Any(pair =>
                pair.First.IsAvailable != pair.Second.IsAvailable || pair.First.RemoteItemId != pair.Second.RemoteItemId
                || pair.First.ExternalId != pair.Second.ExternalId && !IsOpaqueUnavailableId(pair.First.ExternalId)))
        {
            // The edit succeeded alongside an outside change. Materialize
            // and merge the new membership before considering another write.
            await PlaylistReceiptStore.StageAsync(db, link, verified, ct);
            link.PendingWriteJson = null;
            QueueFreshMerge(link, read.OrderConflict);
            await db.SaveChangesAsync(ct);
            return null;
        }
        var result = actual with
        {
            Tracks = slots,
            SpotifyCatalogContinuationLinks = read.Snapshot.SpotifyCatalogContinuationLinks,
            CapturedAccount = capture.Account, CapturedTimestamp = fresh.CapturedAt
        };
        await PlaylistMembershipStore.ClassifyAsync(db, link, capture.Account, fresh.Generation, result, ct);
        await PlaylistReceiptStore.StageAsync(db, link, verified, ct);
        link.PendingWriteJson = null;
        if (plan.More) QueueFreshMerge(link, read.OrderConflict);
        await db.SaveChangesAsync(ct);
        return plan.More ? null : read with { Snapshot = result, Acknowledged = verified.Items, Source = fresh };
    }
}
