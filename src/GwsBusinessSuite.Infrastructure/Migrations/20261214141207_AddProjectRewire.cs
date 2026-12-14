using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectRewire : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RewireAssignments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    EnrollmentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DayNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Phase = table.Column<int>(type: "INTEGER", nullable: false),
                    PhaseName = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Instructions = table.Column<string>(type: "TEXT", nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ScheduledDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    OriginalDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    Reflection = table.Column<string>(type: "TEXT", nullable: true),
                    Effectiveness = table.Column<int>(type: "INTEGER", nullable: true),
                    ReplacesId = table.Column<Guid>(type: "TEXT", nullable: true),
                    AdaptationReason = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireAssignments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireCheckIns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    LocalDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Energy = table.Column<int>(type: "INTEGER", nullable: true),
                    Clarity = table.Column<int>(type: "INTEGER", nullable: true),
                    Stress = table.Column<int>(type: "INTEGER", nullable: true),
                    Mood = table.Column<string>(type: "TEXT", nullable: true),
                    PrimaryObjective = table.Column<string>(type: "TEXT", nullable: true),
                    AnticipatedChallenges = table.Column<string>(type: "TEXT", nullable: true),
                    AnticipatedLoops = table.Column<string>(type: "TEXT", nullable: true),
                    CurrentFocus = table.Column<string>(type: "TEXT", nullable: true),
                    Progress = table.Column<string>(type: "TEXT", nullable: true),
                    LoopRecognized = table.Column<bool>(type: "INTEGER", nullable: true),
                    InterruptionAttempted = table.Column<bool>(type: "INTEGER", nullable: true),
                    Obstacles = table.Column<string>(type: "TEXT", nullable: true),
                    WentWell = table.Column<string>(type: "TEXT", nullable: true),
                    LoopsOccurred = table.Column<string>(type: "TEXT", nullable: true),
                    ReplacementsAttempted = table.Column<string>(type: "TEXT", nullable: true),
                    HelpfulInterventions = table.Column<string>(type: "TEXT", nullable: true),
                    DoDifferently = table.Column<string>(type: "TEXT", nullable: true),
                    ExerciseCompleted = table.Column<bool>(type: "INTEGER", nullable: true),
                    Gratitude = table.Column<string>(type: "TEXT", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    Recommendation = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireCheckIns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireCoachMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    SessionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 8, nullable: true),
                    Saved = table.Column<bool>(type: "INTEGER", nullable: false),
                    Sequence = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireCoachMessages", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireCoachSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    EventId = table.Column<Guid>(type: "TEXT", nullable: true),
                    LastActivityUnixSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireCoachSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireEnrollments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    ProgramKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ProgramName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    StartDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    PausedOn = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    PausedDays = table.Column<int>(type: "INTEGER", nullable: false),
                    EndedOn = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireEnrollments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireEvents",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    LoopId = table.Column<Guid>(type: "TEXT", nullable: true),
                    OccurredAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    OccurredAtUnixSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    LocalDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Trigger = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Context = table.Column<string>(type: "TEXT", nullable: true),
                    OriginalResponse = table.Column<string>(type: "TEXT", nullable: true),
                    PerceivedReward = table.Column<string>(type: "TEXT", nullable: true),
                    Emotion = table.Column<string>(type: "TEXT", nullable: true),
                    Intensity = table.Column<int>(type: "INTEGER", nullable: true),
                    Recognized = table.Column<bool>(type: "INTEGER", nullable: false),
                    AnalysisNecessary = table.Column<bool>(type: "INTEGER", nullable: false),
                    InterruptionAttempted = table.Column<bool>(type: "INTEGER", nullable: false),
                    ReplacementBehavior = table.Column<string>(type: "TEXT", nullable: true),
                    NextAction = table.Column<string>(type: "TEXT", nullable: true),
                    ReplacementPerformed = table.Column<bool>(type: "INTEGER", nullable: false),
                    Effectiveness = table.Column<int>(type: "INTEGER", nullable: true),
                    RecoveryMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    Outcome = table.Column<string>(type: "TEXT", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireEvents", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireExercises",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    SeedKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Instructions = table.Column<string>(type: "TEXT", nullable: false),
                    EstimatedMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    Difficulty = table.Column<int>(type: "INTEGER", nullable: false),
                    Objective = table.Column<string>(type: "TEXT", nullable: false),
                    LoopTags = table.Column<string>(type: "TEXT", nullable: true),
                    CompletionCriteria = table.Column<string>(type: "TEXT", nullable: false),
                    ReflectionQuestions = table.Column<string>(type: "TEXT", nullable: false),
                    Archived = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireExercises", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireGoalEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    GoalId = table.Column<Guid>(type: "TEXT", nullable: false),
                    LocalDate = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireGoalEntries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireGoals",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    IfThen = table.Column<string>(type: "TEXT", nullable: true),
                    CompletionCriteria = table.Column<string>(type: "TEXT", nullable: true),
                    TargetPerWeek = table.Column<int>(type: "INTEGER", nullable: true),
                    LoopId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireGoals", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireLoops",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    SeedKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    Triggers = table.Column<string>(type: "TEXT", nullable: false),
                    Routine = table.Column<string>(type: "TEXT", nullable: false),
                    PerceivedReward = table.Column<string>(type: "TEXT", nullable: false),
                    ReplacementBehavior = table.Column<string>(type: "TEXT", nullable: false),
                    DefaultExercise = table.Column<string>(type: "TEXT", nullable: false),
                    Reinforcement = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireLoops", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    TimeZoneId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    MorningReminder = table.Column<bool>(type: "INTEGER", nullable: false),
                    MorningMinute = table.Column<int>(type: "INTEGER", nullable: false),
                    MiddayReminder = table.Column<bool>(type: "INTEGER", nullable: false),
                    MiddayMinute = table.Column<int>(type: "INTEGER", nullable: false),
                    EveningReminder = table.Column<bool>(type: "INTEGER", nullable: false),
                    EveningMinute = table.Column<int>(type: "INTEGER", nullable: false),
                    ExerciseReminder = table.Column<bool>(type: "INTEGER", nullable: false),
                    WeeklyReviewReminder = table.Column<bool>(type: "INTEGER", nullable: false),
                    WeeklyReviewDay = table.Column<int>(type: "INTEGER", nullable: false),
                    RemindOnWeekends = table.Column<bool>(type: "INTEGER", nullable: false),
                    AiEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    AiIncludeHistory = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "RewireWeeklyReviews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    WeekStart = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    MetricsSummary = table.Column<string>(type: "TEXT", nullable: false),
                    Interpretation = table.Column<string>(type: "TEXT", nullable: true),
                    InterpretationSource = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    Successes = table.Column<string>(type: "TEXT", nullable: true),
                    Obstacles = table.Column<string>(type: "TEXT", nullable: true),
                    Adjustments = table.Column<string>(type: "TEXT", nullable: true),
                    NextFocus = table.Column<string>(type: "TEXT", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RewireWeeklyReviews", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_RewireAssignments_EnrollmentId_DayNumber",
                table: "RewireAssignments",
                columns: new[] { "EnrollmentId", "DayNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireAssignments_Username_ScheduledDate",
                table: "RewireAssignments",
                columns: new[] { "Username", "ScheduledDate" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireCheckIns_Username_LocalDate_Kind",
                table: "RewireCheckIns",
                columns: new[] { "Username", "LocalDate", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RewireCoachMessages_SessionId_Sequence",
                table: "RewireCoachMessages",
                columns: new[] { "SessionId", "Sequence" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireCoachSessions_Username_LastActivityUnixSeconds",
                table: "RewireCoachSessions",
                columns: new[] { "Username", "LastActivityUnixSeconds" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireEnrollments_Username_Status",
                table: "RewireEnrollments",
                columns: new[] { "Username", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireEvents_LoopId",
                table: "RewireEvents",
                column: "LoopId");

            migrationBuilder.CreateIndex(
                name: "IX_RewireEvents_Username_OccurredAtUnixSeconds",
                table: "RewireEvents",
                columns: new[] { "Username", "OccurredAtUnixSeconds" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireExercises_Username_Category",
                table: "RewireExercises",
                columns: new[] { "Username", "Category" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireGoalEntries_GoalId_LocalDate",
                table: "RewireGoalEntries",
                columns: new[] { "GoalId", "LocalDate" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RewireGoalEntries_Username_LocalDate",
                table: "RewireGoalEntries",
                columns: new[] { "Username", "LocalDate" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireGoals_Username_Status",
                table: "RewireGoals",
                columns: new[] { "Username", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireLoops_Username_SortOrder",
                table: "RewireLoops",
                columns: new[] { "Username", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_RewireSettings_Username",
                table: "RewireSettings",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RewireWeeklyReviews_Username_WeekStart",
                table: "RewireWeeklyReviews",
                columns: new[] { "Username", "WeekStart" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RewireAssignments");

            migrationBuilder.DropTable(
                name: "RewireCheckIns");

            migrationBuilder.DropTable(
                name: "RewireCoachMessages");

            migrationBuilder.DropTable(
                name: "RewireCoachSessions");

            migrationBuilder.DropTable(
                name: "RewireEnrollments");

            migrationBuilder.DropTable(
                name: "RewireEvents");

            migrationBuilder.DropTable(
                name: "RewireExercises");

            migrationBuilder.DropTable(
                name: "RewireGoalEntries");

            migrationBuilder.DropTable(
                name: "RewireGoals");

            migrationBuilder.DropTable(
                name: "RewireLoops");

            migrationBuilder.DropTable(
                name: "RewireSettings");

            migrationBuilder.DropTable(
                name: "RewireWeeklyReviews");
        }
    }
}
