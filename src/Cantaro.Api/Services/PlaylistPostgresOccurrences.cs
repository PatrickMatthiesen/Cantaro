using System.Text.Json;
using Cantaro.Api.Data;
using Microsoft.EntityFrameworkCore;
using static Cantaro.Api.Services.PlaylistMembershipStore;

namespace Cantaro.Api.Services;

internal static class PlaylistPostgresOccurrences
{
    // A previous order hint is optional. Skip entries held for key updates or
    // deletion so publishing the raw membership does not wait on their locks.
    internal static Task<int> UpsertAsync(ApplicationDbContext db, Guid mappingId,
        IReadOnlyList<ClassifiedOccurrence> rows, CancellationToken ct)
        => db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH incoming AS (
                SELECT * FROM jsonb_to_recordset(CAST({JsonSerializer.Serialize(rows)} AS jsonb)) AS decoded(
                    "Position" integer, "ExternalId" text, "RemoteItemId" text, "IsAvailable" boolean,
                    "EntryId" uuid, "IssueCode" text, "CandidateTrackId" uuid)
            ), available_entries AS (
                SELECT "Id" FROM "PlaylistEntries" WHERE "Id" IN (SELECT "EntryId" FROM incoming)
                FOR KEY SHARE SKIP LOCKED
            )
            INSERT INTO "PlaylistSourceOccurrences" AS slot
                ("MappingId", "Position", "ExternalId", "RemoteItemId", "IsAvailable", "EntryId", "IssueCode", "CandidateTrackId",
                 "ReceiptOnly", "HasReceipt")
            SELECT {mappingId}, "Position", "ExternalId", "RemoteItemId", "IsAvailable", entry."Id", "IssueCode", "CandidateTrackId",
                   FALSE, FALSE
            FROM incoming LEFT JOIN available_entries AS entry ON entry."Id" = incoming."EntryId"
            ORDER BY "Position"
            ON CONFLICT ("MappingId", "Position") DO UPDATE
            SET "ExternalId" = EXCLUDED."ExternalId", "RemoteItemId" = EXCLUDED."RemoteItemId",
                "IsAvailable" = EXCLUDED."IsAvailable", "EntryId" = EXCLUDED."EntryId",
                "IssueCode" = EXCLUDED."IssueCode", "CandidateTrackId" = EXCLUDED."CandidateTrackId",
                "ReceiptOnly" = FALSE
            WHERE slot."ReceiptOnly"
                OR (slot."ExternalId", slot."RemoteItemId", slot."IsAvailable", slot."EntryId", slot."IssueCode", slot."CandidateTrackId")
                IS DISTINCT FROM (EXCLUDED."ExternalId", EXCLUDED."RemoteItemId", EXCLUDED."IsAvailable",
                    EXCLUDED."EntryId", EXCLUDED."IssueCode", EXCLUDED."CandidateTrackId")
            """, ct);

    internal static async Task<bool> ClassifyAsync(ApplicationDbContext db, Guid mappingId,
        IReadOnlyList<ClassifiedOccurrence> rows, CancellationToken ct)
    {
        // Check the whole sequence while the mapping lock fences the generation.
        // Return only its validity, and write only changed classifications.
        var results = await db.Database.SqlQuery<bool>($"""
            WITH incoming AS (
                SELECT * FROM jsonb_to_recordset(CAST({JsonSerializer.Serialize(rows)} AS jsonb)) AS decoded(
                    "Position" integer, "ExternalId" text, "RemoteItemId" text, "IsAvailable" boolean,
                    "EntryId" uuid, "IssueCode" text, "CandidateTrackId" uuid)
            ), check_sequence AS (
                SELECT NOT EXISTS (
                    SELECT 1
                    FROM (SELECT * FROM "PlaylistSourceOccurrences" WHERE "MappingId" = {mappingId} AND NOT "ReceiptOnly") AS slot
                    FULL JOIN incoming USING ("Position")
                    WHERE (slot."Position", slot."ExternalId", slot."RemoteItemId", slot."IsAvailable")
                        IS DISTINCT FROM (incoming."Position", incoming."ExternalId", incoming."RemoteItemId", incoming."IsAvailable")
                ) AS valid
            ), update_decisions AS (
                UPDATE "PlaylistSourceOccurrences" AS slot
                SET "EntryId" = incoming."EntryId", "IssueCode" = incoming."IssueCode",
                    "CandidateTrackId" = incoming."CandidateTrackId"
                FROM incoming
                WHERE slot."MappingId" = {mappingId} AND slot."Position" = incoming."Position" AND NOT slot."ReceiptOnly"
                    AND (SELECT valid FROM check_sequence)
                    AND (slot."EntryId", slot."IssueCode", slot."CandidateTrackId")
                        IS DISTINCT FROM (incoming."EntryId", incoming."IssueCode", incoming."CandidateTrackId")
            )
            SELECT valid AS "Value" FROM check_sequence
            """).ToListAsync(ct);
        return results.Single();
    }
}
