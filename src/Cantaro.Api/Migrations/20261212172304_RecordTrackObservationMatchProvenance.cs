using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class RecordTrackObservationMatchProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "MatchProvenanceJson",
                table: "TrackObservations",
                type: "text",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "TrackObservations"
                SET "MatchProvenanceJson" = '{"Kind":1}'
                WHERE "TrackId" IS NOT NULL AND "MatchStatus" = 'matched' AND (
                    "ResolutionNotes" IN (
                        'Created canonical track from observation during manual review.',
                        'Confirmed recording during playlist review.',
                        'Linked to an existing recording during playlist review.')
                    OR ("AcceptedCandidateId" IS NOT NULL AND (
                        "ResolutionNotes" = 'Resolved by manual candidate selection.'
                        OR "ResolutionNotes" LIKE 'Created a % version Track%'))
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MatchProvenanceJson",
                table: "TrackObservations");
        }
    }
}
