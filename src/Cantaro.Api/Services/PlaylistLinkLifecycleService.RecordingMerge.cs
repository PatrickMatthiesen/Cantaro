using Cantaro.Api.Data;
using Cantaro.Api.Models;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

public sealed partial class PlaylistLinkLifecycleService
{
    private static async Task FenceRecordingMergeAsync(ApplicationDbContext store, Playlist playlist, CancellationToken ct)
    {
        if (!store.Database.IsRelational()) return;
        var now = DateTimeOffset.UtcNow;
        // Local edits and reconciliation use the playlist revision. Source publication uses the mapping fence.
        var locked = await store.Playlists.Where(row => row.Id == playlist.Id && row.UserId == playlist.UserId
            && row.SyncRevision == playlist.SyncRevision && row.SyncLeaseId == playlist.SyncLeaseId
            && row.SyncLeaseExpiresAt > now).ExecuteUpdateAsync(set => set.SetProperty(row => row.SyncRevision, row => row.SyncRevision), ct);
        if (locked != 1) throw RecordingPreviewChanged();
        if (store.Database.IsNpgsql())
        {
            var mappingIds = await store.ServicePlaylistMappings.Where(link => link.PlaylistId == playlist.Id
                && link.UserId == playlist.UserId && link.State != "unlinked").Select(link => link.Id).ToArrayAsync(ct);
            await PlaylistPostgresReceipts.FenceAsync(store, mappingIds, ct);
        }
    }

    private static async Task MergeYouTubeRecordingAsync(ApplicationDbContext store, Playlist playlist,
        Guid mappingId, Guid entryId, long tokenVersion, PlaylistHeldSongs.YouTubeMerge merge, CancellationToken ct)
    {
        var current = await store.Playlists.AsTracking().SingleAsync(item => item.Id == playlist.Id && item.UserId == playlist.UserId, ct);
        var links = await store.ServicePlaylistMappings.IgnoreAutoIncludes().AsTracking().Where(link =>
            link.PlaylistId == playlist.Id && link.UserId == playlist.UserId && link.State != "unlinked").ToArrayAsync(ct);
        var youtube = links.Single(link => link.Id == mappingId);
        var account = new PlaylistReadAccount(new(playlist.UserId, youtube.ConnectedServiceAccountId, youtube.ExternalAccountId),
            youtube.Service, youtube.ExternalAccountId, tokenVersion);
        await account.ValidateAsync(store, ct, lockUntilCommit: true);

        var slot = await store.PlaylistSourceOccurrences.AsTracking().SingleAsync(item => item.MappingId == mappingId
            && item.Position == merge.Position && item.EntryId == entryId && item.IssueCode == PlaylistSyncIssue.DuplicateMatch, ct);
        // Repoint the observed occurrence and its last accepted membership. The Spotify row and its receipt already
        // belong to the surviving entry, so the two platforms retain their own item IDs and ordering.
        slot.EntryId = merge.SurvivorId;
        slot.IssueCode = null;
        slot.CandidateTrackId = null;
        var entries = await store.PlaylistEntries.IgnoreAutoIncludes().AsTracking()
            .Where(item => item.PlaylistId == current.Id && item.OwnerUserId == current.UserId)
            .OrderBy(item => item.Position).ToArrayAsync(ct);
        var baseline = merge.Baseline;
        if (!baseline.OrderConflict && baseline.YouTubeRecovery == YouTubeRecoveryMode.None)
        {
            // Moving the receipt to the surviving row isn't a request to move
            // the video. Adjust only this video's expected local position so
            // any other local edits still compare against their prior order.
            var video = slot.ExternalId!;
            var previous = baseline.YouTubeLocalOrder ?? baseline.Items.Select(item => item.ExternalId).OfType<string>().ToArray();
            var earlier = entries.TakeWhile(entry => entry.Id != merge.SurvivorId).Select(entry => entry.Id).ToHashSet();
            var local = entries.ToLookup(entry => PlaylistSyncItem.From(entry).Identity, StringComparer.Ordinal);
            // Several YouTube slots can represent one local entry. Count each
            // earlier entry once, even when its video also appears later.
            var before = baseline.Items.Where(item => item.ExternalId is not null && item.ExternalId != video)
                .Select(item => (Video: item.ExternalId!, Entry: item.DestinationBinding?.EntryId
                    ?? (local[item.Identity].Take(2).ToArray() is [var match] ? match.Id : (Guid?)null)))
                .Where(pair => pair.Entry is { } id && earlier.Contains(id))
                .DistinctBy(pair => pair.Entry).CountBy(pair => pair.Video).ToDictionary();
            var others = previous.Where(id => id != video);
            var order = (current.AllowDuplicateTracks ? others : others.Distinct()).ToList();
            var position = order.CountBy(id => id).Sum(pair => Math.Min(pair.Value, before.GetValueOrDefault(pair.Key)));
            order.Insert(position, video);
            if (!previous.SequenceEqual(order)) baseline = baseline with { YouTubeLocalOrder = order.ToArray() };
        }
        await PlaylistReceiptStore.StageAsync(store, youtube, baseline, ct);

        if (!merge.HasOtherHolds && youtube.LastSyncIssueCode == PlaylistSyncIssue.DuplicateMatch)
        {
            youtube.LastSyncIssueCode = null;
            if (youtube.LastSyncStatus != "order_conflict")
            {
                youtube.LastError = null;
                youtube.LastSyncStatus = merge.Baseline.OrderConflict ? "order_conflict"
                    : youtube.UnresolvedCount > 0 || merge.Baseline is { PreserveRepeatedItems: true } or { DeferredRemovals.Count: > 0 }
                        ? "partial" : "success";
            }
        }

        foreach (var link in links.Where(link => link.MatchingProgressJson is not null))
        {
            var progress = PlaylistMatchingProgress.Read(link.MatchingProgressJson);
            if (progress.Remove(entryId)) link.MatchingProgressJson = PlaylistMatchingProgress.Serialize(progress);
        }
        var decisions = await store.PlaylistRecordingDecisions.AsTracking().Where(item => item.EntryId == entryId).ToArrayAsync(ct);
        store.PlaylistRecordingDecisions.RemoveRange(decisions);

        store.PlaylistEntries.Remove(entries.Single(item => item.Id == entryId));
        var moves = entries.Where(item => item.Id != entryId).Select((entry, position) => (entry, position))
            .Where(move => move.entry.Position != move.position).ToArray();
        if (moves.Length > 0 && store.Database.IsRelational())
        {
            // Vacate occupied positions before applying the compacted order under the unique index.
            var temporary = Math.Max(entries[^1].Position, entries.Length - 2);
            foreach (var (entry, _) in moves) entry.Position = checked(++temporary);
            await store.SaveChangesAsync(ct);
        }
        foreach (var (entry, position) in moves) entry.Position = position;
        current.SyncRevision++;
        current.UpdatedAt = DateTimeOffset.UtcNow;
        await store.SaveChangesAsync(ct);
    }
}
