using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaTitleAliasWords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MediaTitleAliasWords",
                columns: table => new
                {
                    WordKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    MediaTitleId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaTitleAliasWords", x => new { x.WordKey, x.MediaTitleId });
                    table.ForeignKey(
                        name: "FK_MediaTitleAliasWords_MediaTitles_MediaTitleId",
                        column: x => x.MediaTitleId,
                        principalTable: "MediaTitles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("""
                INSERT INTO "MediaTitleAliasWords" ("WordKey", "MediaTitleId")
                SELECT DISTINCT encode(sha256(convert_to(words.token, 'UTF8')), 'hex'), aliases."MediaTitleId"
                FROM "MediaTitleAliases" aliases
                CROSS JOIN LATERAL string_to_table(aliases."NormalizedTitle", ' ') words(token)
                WHERE words.token <> '';
                """);

            migrationBuilder.CreateIndex(
                name: "IX_MediaTitleAliasWords_MediaTitleId",
                table: "MediaTitleAliasWords",
                column: "MediaTitleId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MediaTitleAliasWords");
        }
    }
}
