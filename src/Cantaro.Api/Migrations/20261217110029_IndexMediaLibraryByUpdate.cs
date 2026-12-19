using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class IndexMediaLibraryByUpdate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_MediaLibraryEntries_UserId_UpdatedAt_Id",
                table: "MediaLibraryEntries",
                columns: new[] { "UserId", "UpdatedAt", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_MediaLibraryEntries_UserId_UpdatedAt_Id",
                table: "MediaLibraryEntries");
        }
    }
}
