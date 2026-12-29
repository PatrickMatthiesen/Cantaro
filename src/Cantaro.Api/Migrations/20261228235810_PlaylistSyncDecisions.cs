using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class PlaylistSyncDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Validate uniqueness at the end of one set-based position update.
            migrationBuilder.Sql("""
                ALTER TABLE "PlaylistEntries"
                    ADD CONSTRAINT "IX_PlaylistEntries_PlaylistId_Position"
                    UNIQUE USING INDEX "IX_PlaylistEntries_PlaylistId_Position"
                    DEFERRABLE INITIALLY IMMEDIATE;
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_PlaylistSourceOccurrences_PlaylistSourceSnapshots_MappingId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.AddColumn<Guid>(
                name: "AcceptedEntryId",
                table: "PlaylistSourceOccurrences",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedExternalId",
                table: "PlaylistSourceOccurrences",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AcceptedObservationId",
                table: "PlaylistSourceOccurrences",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AcceptedObservationTrackId",
                table: "PlaylistSourceOccurrences",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedRemoteItemId",
                table: "PlaylistSourceOccurrences",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AcceptedService",
                table: "PlaylistSourceOccurrences",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AcceptedTrackId",
                table: "PlaylistSourceOccurrences",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "HasReceipt",
                table: "PlaylistSourceOccurrences",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "ReceiptOnly",
                table: "PlaylistSourceOccurrences",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ManualSyncRequestedAt",
                table: "Playlists",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PlaylistRecordingDecisions",
                columns: table => new
                {
                    MappingId = table.Column<Guid>(type: "uuid", nullable: false),
                    EntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    EvidenceFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    Keep = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaylistRecordingDecisions", x => new { x.MappingId, x.EntryId });
                    table.ForeignKey(
                        name: "FK_PlaylistRecordingDecisions_PlaylistEntries_EntryId",
                        column: x => x.EntryId,
                        principalTable: "PlaylistEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PlaylistRecordingDecisions_PlaylistSourceSnapshots_MappingId",
                        column: x => x.MappingId,
                        principalTable: "PlaylistSourceSnapshots",
                        principalColumn: "MappingId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlaylistRecordingDecisions_EntryId",
                table: "PlaylistRecordingDecisions",
                column: "EntryId");

            migrationBuilder.AddForeignKey(
                name: "FK_PlaylistSourceOccurrences_ServicePlaylistMappings_MappingId",
                table: "PlaylistSourceOccurrences",
                column: "MappingId",
                principalTable: "ServicePlaylistMappings",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restore the old standalone receipt before removing the relational entries.
            migrationBuilder.Sql("""
                UPDATE "ServicePlaylistMappings" AS link
                   SET "BaselineJson" = ((link."BaselineJson"::jsonb - 'ReceiptIndex')
                       || jsonb_build_object('Items', COALESCE((
                           SELECT jsonb_agg(jsonb_build_object(
                               'TrackId', r."AcceptedTrackId", 'ObservationId', r."AcceptedObservationId",
                               'ExternalId', r."AcceptedExternalId", 'Service', r."AcceptedService",
                               'RemoteItemId', r."AcceptedRemoteItemId", 'DestinationBinding',
                               CASE WHEN r."AcceptedEntryId" IS NOT NULL THEN
                                   (link."BaselineJson"::jsonb #> '{ReceiptIndex,Scope}')
                                   || jsonb_build_object('EntryId', r."AcceptedEntryId", 'ObservationTrackId', r."AcceptedObservationTrackId")
                               END) ORDER BY r."Position")
                             FROM "PlaylistSourceOccurrences" AS r
                            WHERE r."MappingId" = link."Id" AND r."HasReceipt"
                       ), '[]'::jsonb)))::text
                 WHERE link."BaselineJson" LIKE '{"ReceiptIndex":%';

                DELETE FROM "PlaylistSourceOccurrences" WHERE "ReceiptOnly";
                ALTER TABLE "PlaylistEntries" DROP CONSTRAINT "IX_PlaylistEntries_PlaylistId_Position";
                CREATE UNIQUE INDEX "IX_PlaylistEntries_PlaylistId_Position" ON "PlaylistEntries" ("PlaylistId", "Position");
                """);

            migrationBuilder.DropForeignKey(
                name: "FK_PlaylistSourceOccurrences_ServicePlaylistMappings_MappingId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropTable(
                name: "PlaylistRecordingDecisions");

            migrationBuilder.DropColumn(
                name: "AcceptedEntryId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "AcceptedExternalId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "AcceptedObservationId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "AcceptedObservationTrackId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "AcceptedRemoteItemId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "AcceptedService",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "AcceptedTrackId",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "HasReceipt",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "ReceiptOnly",
                table: "PlaylistSourceOccurrences");

            migrationBuilder.DropColumn(
                name: "ManualSyncRequestedAt",
                table: "Playlists");

            migrationBuilder.AddForeignKey(
                name: "FK_PlaylistSourceOccurrences_PlaylistSourceSnapshots_MappingId",
                table: "PlaylistSourceOccurrences",
                column: "MappingId",
                principalTable: "PlaylistSourceSnapshots",
                principalColumn: "MappingId",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
