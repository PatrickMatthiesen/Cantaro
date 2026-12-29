using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class PlaylistSourceMembership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "AutomaticAttempt",
                table: "ServicePlaylistMappings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "PlaylistSourceSnapshots",
                columns: table => new
                {
                    MappingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Generation = table.Column<Guid>(type: "uuid", nullable: false),
                    PlaylistId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    ConnectedServiceAccountId = table.Column<int>(type: "integer", nullable: false),
                    ExternalAccountId = table.Column<string>(type: "text", nullable: false),
                    Service = table.Column<string>(type: "text", nullable: false),
                    ServicePlaylistId = table.Column<string>(type: "text", nullable: false),
                    TokenVersion = table.Column<long>(type: "bigint", nullable: false),
                    CompletedAt = table.Column<long>(type: "bigint", nullable: false),
                    ProviderRevision = table.Column<string>(type: "text", nullable: true),
                    OccurrenceCount = table.Column<int>(type: "integer", nullable: false),
                    IsClassified = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaylistSourceSnapshots", x => x.MappingId);
                    table.ForeignKey(
                        name: "FK_PlaylistSourceSnapshots_ServicePlaylistMappings_MappingId",
                        column: x => x.MappingId,
                        principalTable: "ServicePlaylistMappings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PlaylistSourceOccurrences",
                columns: table => new
                {
                    MappingId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    ExternalId = table.Column<string>(type: "text", nullable: true),
                    RemoteItemId = table.Column<string>(type: "text", nullable: true),
                    IsAvailable = table.Column<bool>(type: "boolean", nullable: false),
                    EntryId = table.Column<Guid>(type: "uuid", nullable: true),
                    IssueCode = table.Column<string>(type: "text", nullable: true),
                    CandidateTrackId = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaylistSourceOccurrences", x => new { x.MappingId, x.Position });
                    table.ForeignKey(
                        name: "FK_PlaylistSourceOccurrences_PlaylistEntries_EntryId",
                        column: x => x.EntryId,
                        principalTable: "PlaylistEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PlaylistSourceOccurrences_PlaylistSourceSnapshots_MappingId",
                        column: x => x.MappingId,
                        principalTable: "PlaylistSourceSnapshots",
                        principalColumn: "MappingId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlaylistSourceOccurrences_EntryId",
                table: "PlaylistSourceOccurrences",
                column: "EntryId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlaylistSourceOccurrences");

            migrationBuilder.DropTable(
                name: "PlaylistSourceSnapshots");

            migrationBuilder.DropColumn(
                name: "AutomaticAttempt",
                table: "ServicePlaylistMappings");
        }
    }
}
