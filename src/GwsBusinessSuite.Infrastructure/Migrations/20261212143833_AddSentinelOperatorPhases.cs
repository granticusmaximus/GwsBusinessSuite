using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSentinelOperatorPhases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiModelChanges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Machine = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Change = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    AtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Removable = table.Column<bool>(type: "INTEGER", nullable: false),
                    Removed = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiModelChanges", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Deck = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Evidence = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    Draft = table.Column<string>(type: "TEXT", maxLength: 8000, nullable: true),
                    Tool = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ArgumentsJson = table.Column<string>(type: "TEXT", maxLength: 8000, nullable: true),
                    Link = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    DedupeKey = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    AtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    DecidedAtUnixMs = table.Column<long>(type: "INTEGER", nullable: true),
                    Outcome = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    HighStakes = table.Column<bool>(type: "INTEGER", nullable: false),
                    SecondOpinion = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    OpinionsAgree = table.Column<bool>(type: "INTEGER", nullable: true),
                    ActionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    MissionId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelDecisions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelLessons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Lesson = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Example = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    AtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Folded = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelLessons", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelMissionReadings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    MissionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Value = table.Column<double>(type: "REAL", nullable: false),
                    AtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelMissionReadings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelMissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Goal = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Measure = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    Target = table.Column<double>(type: "REAL", nullable: false),
                    AtMost = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastValue = table.Column<double>(type: "REAL", nullable: true),
                    LastMeasuredAtUnixMs = table.Column<long>(type: "INTEGER", nullable: true),
                    NextReviewAtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Plan = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: true),
                    PageId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelMissions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelPlaybooks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Text = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    IsCurrent = table.Column<bool>(type: "INTEGER", nullable: false),
                    Passed = table.Column<int>(type: "INTEGER", nullable: true),
                    Total = table.Column<int>(type: "INTEGER", nullable: true),
                    AtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelPlaybooks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelRehearsals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    ConversationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    StepsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ChangesJson = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Problem = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    AtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelRehearsals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelReplayScores",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Machine = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    Passed = table.Column<int>(type: "INTEGER", nullable: false),
                    Total = table.Column<int>(type: "INTEGER", nullable: false),
                    FailedJson = table.Column<string>(type: "TEXT", nullable: false),
                    Trigger = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    RunAtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelReplayScores", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelTrusts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    ActionKind = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Level = table.Column<int>(type: "INTEGER", nullable: false),
                    Approvals = table.Column<int>(type: "INTEGER", nullable: false),
                    Reverts = table.Column<int>(type: "INTEGER", nullable: false),
                    ChangedAtUnixMs = table.Column<long>(type: "INTEGER", nullable: false),
                    LastReason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelTrusts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiModelChanges_AtUnixMs",
                table: "AiModelChanges",
                column: "AtUnixMs");

            migrationBuilder.CreateIndex(
                name: "IX_SentinelDecisions_OwnerUsername_DedupeKey",
                table: "SentinelDecisions",
                columns: new[] { "OwnerUsername", "DedupeKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SentinelDecisions_OwnerUsername_Status",
                table: "SentinelDecisions",
                columns: new[] { "OwnerUsername", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelLessons_OwnerUsername_Folded",
                table: "SentinelLessons",
                columns: new[] { "OwnerUsername", "Folded" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelMissionReadings_MissionId_AtUnixMs",
                table: "SentinelMissionReadings",
                columns: new[] { "MissionId", "AtUnixMs" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelMissions_OwnerUsername",
                table: "SentinelMissions",
                column: "OwnerUsername");

            migrationBuilder.CreateIndex(
                name: "IX_SentinelPlaybooks_OwnerUsername_IsCurrent",
                table: "SentinelPlaybooks",
                columns: new[] { "OwnerUsername", "IsCurrent" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelRehearsals_OwnerUsername",
                table: "SentinelRehearsals",
                column: "OwnerUsername");

            migrationBuilder.CreateIndex(
                name: "IX_SentinelReplayScores_Model_RunAtUnixMs",
                table: "SentinelReplayScores",
                columns: new[] { "Model", "RunAtUnixMs" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelTrusts_OwnerUsername_ActionKind",
                table: "SentinelTrusts",
                columns: new[] { "OwnerUsername", "ActionKind" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiModelChanges");

            migrationBuilder.DropTable(
                name: "SentinelDecisions");

            migrationBuilder.DropTable(
                name: "SentinelLessons");

            migrationBuilder.DropTable(
                name: "SentinelMissionReadings");

            migrationBuilder.DropTable(
                name: "SentinelMissions");

            migrationBuilder.DropTable(
                name: "SentinelPlaybooks");

            migrationBuilder.DropTable(
                name: "SentinelRehearsals");

            migrationBuilder.DropTable(
                name: "SentinelReplayScores");

            migrationBuilder.DropTable(
                name: "SentinelTrusts");
        }
    }
}
