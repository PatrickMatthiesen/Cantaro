using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddMediaTitleAliases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MediaTitleAliases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MediaTitleId = table.Column<Guid>(type: "uuid", nullable: false),
                    NormalizedTitle = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    NormalizedKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    SeasonFamily = table.Column<string>(type: "text", nullable: true, collation: "C"),
                    SeasonFamilyKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaTitleAliases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaTitleAliases_MediaTitles_MediaTitleId",
                        column: x => x.MediaTitleId,
                        principalTable: "MediaTitles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Use PostgreSQL's locale-independent simple Unicode lowercase for the legacy rows.
            // Ongoing writes use the shared .NET normalization in ApplicationDbContext.
            migrationBuilder.Sql("""
                CREATE COLLATION "MediaTitleAliasBackfill" (provider = builtin, locale = 'C.UTF-8');
                WITH aliases AS (
                    SELECT DISTINCT t."Id", btrim(regexp_replace(
                        translate(
                            lower(input.raw_title COLLATE "MediaTitleAliasBackfill"),
                            $punctuation$:.-—–"'’‘$punctuation$, '     '),
                        U&'[\0009\000A\000B\000C\000D\0020\0085\00A0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000]+',
                        ' ', 'g')) COLLATE "C" AS normalized
                    FROM "MediaTitles" t
                    CROSS JOIN LATERAL unnest(ARRAY[t."CanonicalTitle", t."OriginalTitle"] || t."Synonyms") input(raw_title)
                ), parts AS (
                    SELECT "Id", normalized, regexp_match(normalized,
                        $part$^([^\n]+?) \(?(?:part|cour) ([1-9][0-9]*)\)?$$part$) AS part
                    FROM aliases WHERE normalized <> ''
                ), families AS (
                    SELECT "Id", normalized, CASE
                        WHEN length(part[2]) < 10 OR (length(part[2]) = 10 AND part[2] COLLATE "C" <= '2147483647')
                        THEN part[1] END AS family
                    FROM parts
                )
                INSERT INTO "MediaTitleAliases" ("Id", "MediaTitleId", "NormalizedTitle", "NormalizedKey", "SeasonFamily", "SeasonFamilyKey")
                SELECT gen_random_uuid(), "Id", normalized, encode(sha256(convert_to(normalized, 'UTF8')), 'hex'),
                    family, encode(sha256(convert_to(family, 'UTF8')), 'hex')
                FROM families;
                DROP COLLATION "MediaTitleAliasBackfill";
                """);

            migrationBuilder.CreateIndex("IX_MediaTitleAliases_MediaTitleId", "MediaTitleAliases", "MediaTitleId");
            migrationBuilder.CreateIndex("IX_MediaTitleAliases_NormalizedKey", "MediaTitleAliases", "NormalizedKey");
            migrationBuilder.CreateIndex("IX_MediaTitleAliases_SeasonFamilyKey", "MediaTitleAliases", "SeasonFamilyKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "MediaTitleAliases");
        }
    }
}
