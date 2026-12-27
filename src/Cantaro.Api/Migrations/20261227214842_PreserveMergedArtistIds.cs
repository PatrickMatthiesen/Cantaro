using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cantaro.Api.Migrations
{
    /// <inheritdoc />
    public partial class PreserveMergedArtistIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MergedIntoArtistId",
                table: "Artists",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Artists_MergedIntoArtistId",
                table: "Artists",
                column: "MergedIntoArtistId");

            migrationBuilder.AddForeignKey(
                name: "FK_Artists_Artists_MergedIntoArtistId",
                table: "Artists",
                column: "MergedIntoArtistId",
                principalTable: "Artists",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Artists_Artists_MergedIntoArtistId",
                table: "Artists");

            migrationBuilder.DropIndex(
                name: "IX_Artists_MergedIntoArtistId",
                table: "Artists");

            migrationBuilder.DropColumn(
                name: "MergedIntoArtistId",
                table: "Artists");
        }
    }
}
