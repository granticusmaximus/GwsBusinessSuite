using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddContentStudioEngineV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DefaultCadenceDays",
                table: "SeoArticleSeries",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "SeriesBibleJson",
                table: "SeoArticleSeries",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IncludeSourceBasisOnPublish",
                table: "SeoArticleDrafts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ResearchContextJson",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ScheduledPublishAt",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerificationReportJson",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "VisualAssetsJson",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "ContentStudioJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    SeriesId = table.Column<Guid>(type: "TEXT", nullable: true),
                    DraftId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PlanJson = table.Column<string>(type: "TEXT", nullable: false),
                    CompletedSteps = table.Column<int>(type: "INTEGER", nullable: false),
                    TotalSteps = table.Column<int>(type: "INTEGER", nullable: false),
                    CurrentStage = table.Column<string>(type: "TEXT", nullable: false),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContentStudioJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContentStudioJobs_SeriesId",
                table: "ContentStudioJobs",
                column: "SeriesId");

            migrationBuilder.CreateIndex(
                name: "IX_ContentStudioJobs_Status",
                table: "ContentStudioJobs",
                column: "Status");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ContentStudioJobs");

            migrationBuilder.DropColumn(
                name: "DefaultCadenceDays",
                table: "SeoArticleSeries");

            migrationBuilder.DropColumn(
                name: "SeriesBibleJson",
                table: "SeoArticleSeries");

            migrationBuilder.DropColumn(
                name: "IncludeSourceBasisOnPublish",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "ResearchContextJson",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "ScheduledPublishAt",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "VerificationReportJson",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "VisualAssetsJson",
                table: "SeoArticleDrafts");
        }
    }
}
