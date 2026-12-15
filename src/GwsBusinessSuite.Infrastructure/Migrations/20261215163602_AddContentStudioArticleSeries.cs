using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddContentStudioArticleSeries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "SeriesId",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SeriesOrder",
                table: "SeoArticleDrafts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SeoArticleSeries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Premise = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SeoArticleSeries", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SeoArticleDrafts_SeriesId_SeriesOrder",
                table: "SeoArticleDrafts",
                columns: new[] { "SeriesId", "SeriesOrder" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SeoArticleSeries_Title",
                table: "SeoArticleSeries",
                column: "Title");

            migrationBuilder.AddForeignKey(
                name: "FK_SeoArticleDrafts_SeoArticleSeries_SeriesId",
                table: "SeoArticleDrafts",
                column: "SeriesId",
                principalTable: "SeoArticleSeries",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_SeoArticleDrafts_SeoArticleSeries_SeriesId",
                table: "SeoArticleDrafts");

            migrationBuilder.DropTable(
                name: "SeoArticleSeries");

            migrationBuilder.DropIndex(
                name: "IX_SeoArticleDrafts_SeriesId_SeriesOrder",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "SeriesId",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "SeriesOrder",
                table: "SeoArticleDrafts");
        }
    }
}
