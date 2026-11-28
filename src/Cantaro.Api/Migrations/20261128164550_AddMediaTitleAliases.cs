using System;
using System.Linq;
using System.Text;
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
                    MediaTitleId = table.Column<Guid>(type: "uuid", nullable: false),
                    NormalizedTitle = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    SeasonFamily = table.Column<string>(type: "text", nullable: true, collation: "C")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaTitleAliases", x => new { x.NormalizedTitle, x.MediaTitleId });
                    table.ForeignKey(
                        name: "FK_MediaTitleAliases_MediaTitles_MediaTitleId",
                        column: x => x.MediaTitleId,
                        principalTable: "MediaTitles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MediaTitleAliases_MediaTitleId",
                table: "MediaTitleAliases",
                column: "MediaTitleId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaTitleAliases_SeasonFamily",
                table: "MediaTitleAliases",
                column: "SeasonFamily");

            migrationBuilder.Sql(InstallTriggerSql);
            migrationBuilder.Sql("""
                INSERT INTO "MediaTitleAliases" ("MediaTitleId", "NormalizedTitle", "SeasonFamily")
                SELECT t."Id", alias.normalized, alias.season_family
                FROM "MediaTitles" t
                CROSS JOIN LATERAL "ProjectMediaTitleAliases"(t."CanonicalTitle", t."OriginalTitle", t."Synonyms") alias;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "SyncMediaTitleAliases" ON "MediaTitles";
                DROP FUNCTION "SyncMediaTitleAliases"();
                DROP FUNCTION "ProjectMediaTitleAliases"(text, text, text[]);
                DROP FUNCTION "NormalizeMediaTitleAlias"(text);
                """);

            migrationBuilder.DropTable(
                name: "MediaTitleAliases");
        }

        internal static string InstallTriggerSql { get; } = CreateAliasTriggerSql();

        private static string CreateAliasTriggerSql()
        {
            // PostgreSQL lower() depends on database collation and can disagree with
            // ToLowerInvariant(). Use the .NET Unicode mapping when installing the function.
            var uppercase = new StringBuilder();
            var lowercase = new StringBuilder();
            for (var codepoint = 0; codepoint <= 0x10FFFF; codepoint++)
            {
                if (!Rune.TryCreate(codepoint, out var character)) continue;
                var lower = Rune.ToLowerInvariant(character);
                if (lower == character) continue;
                uppercase.Append(character.ToString());
                lowercase.Append(lower.ToString());
            }

            var whitespace = new string(Enumerable.Range(0, char.MaxValue + 1)
                .Select(value => (char)value).Where(char.IsWhiteSpace).ToArray());

            return $$"""
                CREATE FUNCTION "NormalizeMediaTitleAlias"(value text) RETURNS text
                LANGUAGE sql IMMUTABLE PARALLEL SAFE STRICT AS $function$
                    SELECT CASE WHEN btrim(value, $whitespace${{whitespace}}$whitespace$) = '' THEN ''
                        ELSE btrim(regexp_replace(
                            translate(value, $from${{uppercase}}:.-—–"'’‘$from$, $to${{lowercase}}     $to$),
                            ' +', ' ', 'g'))
                        END;
                $function$;

                CREATE FUNCTION "ProjectMediaTitleAliases"(canonical text, original text, synonyms text[])
                RETURNS TABLE (normalized text, season_family text)
                LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $function$
                    WITH aliases AS (
                        SELECT DISTINCT "NormalizeMediaTitleAlias"(raw_title) COLLATE "C" AS normalized
                        FROM unnest(ARRAY[canonical, original] || synonyms) input(raw_title)
                    ), parts AS (
                        SELECT normalized, regexp_match(normalized COLLATE "C",
                            $part$^([^\n]+?) \(?(?:part|cour) ([1-9][0-9]*)\)?\n?$$part$) AS part
                        FROM aliases WHERE normalized <> ''
                    )
                    SELECT normalized,
                        CASE WHEN length(part[2]) < 10
                            OR (length(part[2]) = 10 AND part[2] COLLATE "C" <= '2147483647') THEN part[1]
                        END
                    FROM parts;
                $function$;

                CREATE FUNCTION "SyncMediaTitleAliases"() RETURNS trigger
                LANGUAGE plpgsql AS $function$
                BEGIN
                    IF TG_OP = 'UPDATE' THEN
                        IF ROW(NEW."CanonicalTitle", NEW."OriginalTitle", NEW."Synonyms")
                            IS NOT DISTINCT FROM ROW(OLD."CanonicalTitle", OLD."OriginalTitle", OLD."Synonyms") THEN
                            RETURN NEW;
                        END IF;

                        DELETE FROM "MediaTitleAliases" WHERE "MediaTitleId" = NEW."Id";
                    END IF;

                    INSERT INTO "MediaTitleAliases" ("MediaTitleId", "NormalizedTitle", "SeasonFamily")
                    SELECT NEW."Id", alias.normalized, alias.season_family
                    FROM "ProjectMediaTitleAliases"(NEW."CanonicalTitle", NEW."OriginalTitle", NEW."Synonyms") alias;
                    RETURN NEW;
                END;
                $function$;

                CREATE TRIGGER "SyncMediaTitleAliases"
                    AFTER INSERT OR UPDATE OF "CanonicalTitle", "OriginalTitle", "Synonyms" ON "MediaTitles"
                    FOR EACH ROW EXECUTE FUNCTION "SyncMediaTitleAliases"();
                """;
        }
    }
}
