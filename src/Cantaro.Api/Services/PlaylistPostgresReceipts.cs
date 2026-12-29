using Cantaro.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace Cantaro.Api.Services;

internal static class PlaylistPostgresReceipts
{
    // Take the membership publication and retirement fence before reading or
    // writing occurrence rows in the caller's transaction.
    internal static async Task FenceAsync(ApplicationDbContext db, Guid[] mappingIds, CancellationToken ct)
    {
        if (mappingIds.Length == 0) return;
        var locked = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM "ServicePlaylistMappings" WHERE "Id" = ANY({mappingIds})
            ORDER BY "Id"
            FOR NO KEY UPDATE
            """).ToListAsync(ct);
        if (locked.Count != mappingIds.Length) throw PlaylistWritePreflight.RemoteChanged();
    }

    internal static async Task<bool> StageAsync(ApplicationDbContext db, Guid mappingId,
        IReadOnlyList<PlaylistSyncItem> items, CancellationToken ct)
    {
        var tracks = items.Select(item => item.TrackId).ToArray();
        var observations = items.Select(item => item.ObservationId).ToArray();
        var externalIds = items.Select(item => item.ExternalId).ToArray();
        var services = items.Select(item => item.Service).ToArray();
        var remoteIds = items.Select(item => item.RemoteItemId).ToArray();
        var entries = items.Select(item => item.DestinationBinding?.EntryId).ToArray();
        var observationTracks = items.Select(item => item.DestinationBinding?.ObservationTrackId).ToArray();
        var changes = await db.Database.SqlQuery<bool>($"""
            WITH cleared AS (
                UPDATE "PlaylistSourceOccurrences"
                SET "HasReceipt" = FALSE, "AcceptedTrackId" = NULL, "AcceptedObservationId" = NULL,
                    "AcceptedExternalId" = NULL, "AcceptedService" = NULL, "AcceptedRemoteItemId" = NULL,
                    "AcceptedEntryId" = NULL, "AcceptedObservationTrackId" = NULL
                WHERE "MappingId" = {mappingId} AND ("Position" < 0 OR "Position" >= {items.Count})
                    AND NOT "ReceiptOnly" AND "HasReceipt"
                RETURNING 1
            ), deleted AS (
                DELETE FROM "PlaylistSourceOccurrences"
                WHERE "MappingId" = {mappingId} AND ("Position" < 0 OR "Position" >= {items.Count}) AND "ReceiptOnly"
                RETURNING "HasReceipt"
            ), applied AS (
                INSERT INTO "PlaylistSourceOccurrences" AS slot
                    ("MappingId", "Position", "IsAvailable", "ReceiptOnly", "HasReceipt", "AcceptedTrackId",
                     "AcceptedObservationId", "AcceptedExternalId", "AcceptedService", "AcceptedRemoteItemId",
                     "AcceptedEntryId", "AcceptedObservationTrackId")
                SELECT {mappingId}, (ordinality - 1)::integer, FALSE, TRUE, TRUE, track, observation, external_id,
                    service, remote_id, entry, observation_track
                FROM unnest({tracks}, {observations}, {externalIds}, {services}, {remoteIds}, {entries}, {observationTracks})
                    WITH ORDINALITY AS incoming(track, observation, external_id, service, remote_id, entry, observation_track)
                ON CONFLICT ("MappingId", "Position") DO UPDATE
                SET "HasReceipt" = TRUE, "AcceptedTrackId" = EXCLUDED."AcceptedTrackId",
                    "AcceptedObservationId" = EXCLUDED."AcceptedObservationId", "AcceptedExternalId" = EXCLUDED."AcceptedExternalId",
                    "AcceptedService" = EXCLUDED."AcceptedService", "AcceptedRemoteItemId" = EXCLUDED."AcceptedRemoteItemId",
                    "AcceptedEntryId" = EXCLUDED."AcceptedEntryId", "AcceptedObservationTrackId" = EXCLUDED."AcceptedObservationTrackId"
                WHERE NOT slot."HasReceipt"
                    OR (slot."AcceptedTrackId", slot."AcceptedObservationId", slot."AcceptedExternalId", slot."AcceptedService",
                        slot."AcceptedRemoteItemId", slot."AcceptedEntryId", slot."AcceptedObservationTrackId")
                    IS DISTINCT FROM
                       (EXCLUDED."AcceptedTrackId", EXCLUDED."AcceptedObservationId", EXCLUDED."AcceptedExternalId", EXCLUDED."AcceptedService",
                        EXCLUDED."AcceptedRemoteItemId", EXCLUDED."AcceptedEntryId", EXCLUDED."AcceptedObservationTrackId")
                RETURNING 1
            )
            SELECT (EXISTS (SELECT 1 FROM cleared) OR EXISTS (SELECT 1 FROM deleted WHERE "HasReceipt")
                OR EXISTS (SELECT 1 FROM applied)) AS "Value"
            """).ToListAsync(ct);
        return changes.Single();
    }
}
