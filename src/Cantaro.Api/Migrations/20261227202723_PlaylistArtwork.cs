using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class PlaylistArtwork : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ArtworkUrl",
                table: "ServicePlaylistMappings",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PlaylistArtworks",
                columns: table => new
                {
                    PlaylistId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<int>(type: "integer", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    Content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaylistArtworks", x => x.PlaylistId);
                    table.ForeignKey(
                        name: "FK_PlaylistArtworks_Playlists_PlaylistId_UserId",
                        columns: x => new { x.PlaylistId, x.UserId },
                        principalTable: "Playlists",
                        principalColumns: new[] { "Id", "UserId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlaylistArtworks_PlaylistId_UserId",
                table: "PlaylistArtworks",
                columns: new[] { "PlaylistId", "UserId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlaylistArtworks");

            migrationBuilder.DropColumn(
                name: "ArtworkUrl",
                table: "ServicePlaylistMappings");
        }
    }
}
