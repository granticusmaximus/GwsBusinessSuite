using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddContentStudioLearningEngine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "InitialMarkdownSnapshot",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "InitialRoslynPassed",
                table: "SeoArticleDrafts",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "WriterModelUsed",
                table: "SeoArticleDrafts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "ContentStudioEditorialMemories",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    TopicTags = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    SourceModel = table.Column<string>(type: "TEXT", nullable: false),
                    SourceDraftId = table.Column<Guid>(type: "TEXT", nullable: true),
                    QualityScore = table.Column<int>(type: "INTEGER", nullable: false),
                    IsPinned = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    TimesApplied = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContentStudioEditorialMemories", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ContentStudioModelOutcomes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DraftId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ModelName = table.Column<string>(type: "TEXT", nullable: false),
                    CoderModelName = table.Column<string>(type: "TEXT", nullable: false),
                    TopicCategory = table.Column<string>(type: "TEXT", nullable: false),
                    FirstPassRoslynClean = table.Column<bool>(type: "INTEGER", nullable: false),
                    RoslynErrorCount = table.Column<int>(type: "INTEGER", nullable: false),
                    SeoScore = table.Column<int>(type: "INTEGER", nullable: false),
                    ClaimPassRate = table.Column<double>(type: "REAL", nullable: false),
                    EditDistanceRatio = table.Column<double>(type: "REAL", nullable: false),
                    RevisionCount = table.Column<int>(type: "INTEGER", nullable: false),
                    OutcomeStatus = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContentStudioModelOutcomes", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContentStudioEditorialMemories_Kind_IsActive",
                table: "ContentStudioEditorialMemories",
                columns: new[] { "Kind", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_ContentStudioEditorialMemories_SourceDraftId",
                table: "ContentStudioEditorialMemories",
                column: "SourceDraftId");

            migrationBuilder.CreateIndex(
                name: "IX_ContentStudioModelOutcomes_DraftId",
                table: "ContentStudioModelOutcomes",
                column: "DraftId");

            migrationBuilder.CreateIndex(
                name: "IX_ContentStudioModelOutcomes_ModelName",
                table: "ContentStudioModelOutcomes",
                column: "ModelName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ContentStudioEditorialMemories");

            migrationBuilder.DropTable(
                name: "ContentStudioModelOutcomes");

            migrationBuilder.DropColumn(
                name: "InitialMarkdownSnapshot",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "InitialRoslynPassed",
                table: "SeoArticleDrafts");

            migrationBuilder.DropColumn(
                name: "WriterModelUsed",
                table: "SeoArticleDrafts");
        }
    }
}
