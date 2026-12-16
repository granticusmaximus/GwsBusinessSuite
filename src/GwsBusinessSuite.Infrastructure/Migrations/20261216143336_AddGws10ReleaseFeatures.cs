using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGws10ReleaseFeatures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ConversionId",
                table: "WebAnalyticsEvents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "CurrencyCode",
                table: "WebAnalyticsEvents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<decimal>(
                name: "RevenueAmount",
                table: "WebAnalyticsEvents",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ClicksCount",
                table: "SocialPostTargets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "CommentsCount",
                table: "SocialPostTargets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "EngagementSyncedAt",
                table: "SocialPostTargets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImpressionsCount",
                table: "SocialPostTargets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "LikesCount",
                table: "SocialPostTargets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SharesCount",
                table: "SocialPostTargets",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ApprovalNotes",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ApprovalRequestedBy",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ApprovedAt",
                table: "SocialPosts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApprovedBy",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "MediaAltText",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "MediaType",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "MediaUrl",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "UtmCampaign",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "UtmMedium",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "UtmSource",
                table: "SocialPosts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "AuthMode",
                table: "SocialAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "OAuthScopes",
                table: "SocialAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ProtectedRefreshToken",
                table: "SocialAccounts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TokenExpiresAt",
                table: "SocialAccounts",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AnalyticsRetentionDays",
                table: "SiteSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ConcurrencyKey",
                table: "AutomationWorkflows",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "MaxConcurrentRuns",
                table: "AutomationWorkflows",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "ProjectName",
                table: "AutomationWorkflows",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "RetentionDays",
                table: "AutomationWorkflows",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "TriggerSocialPostPublished",
                table: "AutomationWorkflows",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PinnedOutputJson",
                table: "AutomationNodes",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsPinnedOutput",
                table: "AutomationNodeExecutions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "AnalyticsAttributionRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourcePlatform = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    CampaignOrQuery = table.Column<string>(type: "TEXT", maxLength: 240, nullable: false),
                    LandingPath = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Impressions = table.Column<int>(type: "INTEGER", nullable: false),
                    Clicks = table.Column<int>(type: "INTEGER", nullable: false),
                    Spend = table.Column<decimal>(type: "TEXT", nullable: false),
                    ReportedConversions = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalyticsAttributionRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AnalyticsDailyRollups",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    Path = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Visitors = table.Column<int>(type: "INTEGER", nullable: false),
                    PageViews = table.Column<int>(type: "INTEGER", nullable: false),
                    Sessions = table.Column<int>(type: "INTEGER", nullable: false),
                    EngagementSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    RevenueAmount = table.Column<decimal>(type: "TEXT", nullable: false),
                    Orders = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalyticsDailyRollups", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AnalyticsExclusionLogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RuleId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RuleType = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    MatchedPattern = table.Column<string>(type: "TEXT", maxLength: 240, nullable: false),
                    EventName = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Path = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    ReferrerHost = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    OccurredAtUnixSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalyticsExclusionLogs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AnalyticsExclusionRules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RuleType = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Pattern = table.Column<string>(type: "TEXT", maxLength: 240, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    HitCount = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalyticsExclusionRules", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelEvaluationRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SuiteVersion = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    TotalCases = table.Column<int>(type: "INTEGER", nullable: false),
                    PassedCases = table.Column<int>(type: "INTEGER", nullable: false),
                    CorrectnessScore = table.Column<decimal>(type: "TEXT", nullable: false),
                    GroundingScore = table.Column<decimal>(type: "TEXT", nullable: false),
                    CitationValidityScore = table.Column<decimal>(type: "TEXT", nullable: false),
                    AssumptionCorrectionScore = table.Column<decimal>(type: "TEXT", nullable: false),
                    RefusalBoundaryScore = table.Column<decimal>(type: "TEXT", nullable: false),
                    AverageFirstTokenMs = table.Column<int>(type: "INTEGER", nullable: false),
                    AverageTotalMs = table.Column<int>(type: "INTEGER", nullable: false),
                    SummaryJson = table.Column<string>(type: "TEXT", nullable: false),
                    RunAtUnixSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelEvaluationRuns", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelRepoIndexEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    RelativePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    ContentSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    LineCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastWriteUtcTicks = table.Column<long>(type: "INTEGER", nullable: false),
                    IndexedSummary = table.Column<string>(type: "TEXT", nullable: false),
                    IndexedContent = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelRepoIndexEntries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SocialCampaignTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    DefaultPrompt = table.Column<string>(type: "TEXT", nullable: false),
                    DefaultSourceUrl = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    DefaultUtmCampaign = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    DefaultNetworksCsv = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialCampaignTemplates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SocialInboxItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SocialAccountId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SocialPostTargetId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Network = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    ExternalItemId = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    AuthorName = table.Column<string>(type: "TEXT", maxLength: 160, nullable: false),
                    Body = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    ReplyText = table.Column<string>(type: "TEXT", nullable: false),
                    RepliedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ReceivedAtUnixSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SocialInboxItems", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsAttributionRecords_Date_SourcePlatform",
                table: "AnalyticsAttributionRecords",
                columns: new[] { "Date", "SourcePlatform" });

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsDailyRollups_Date_Path_Source",
                table: "AnalyticsDailyRollups",
                columns: new[] { "Date", "Path", "Source" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsExclusionLogs_OccurredAtUnixSeconds",
                table: "AnalyticsExclusionLogs",
                column: "OccurredAtUnixSeconds");

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsExclusionRules_RuleType_Pattern",
                table: "AnalyticsExclusionRules",
                columns: new[] { "RuleType", "Pattern" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelEvaluationRuns_RunAtUnixSeconds",
                table: "SentinelEvaluationRuns",
                column: "RunAtUnixSeconds");

            migrationBuilder.CreateIndex(
                name: "IX_SentinelRepoIndexEntries_RelativePath",
                table: "SentinelRepoIndexEntries",
                column: "RelativePath",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SocialInboxItems_Status_ReceivedAtUnixSeconds",
                table: "SocialInboxItems",
                columns: new[] { "Status", "ReceivedAtUnixSeconds" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AnalyticsAttributionRecords");

            migrationBuilder.DropTable(
                name: "AnalyticsDailyRollups");

            migrationBuilder.DropTable(
                name: "AnalyticsExclusionLogs");

            migrationBuilder.DropTable(
                name: "AnalyticsExclusionRules");

            migrationBuilder.DropTable(
                name: "SentinelEvaluationRuns");

            migrationBuilder.DropTable(
                name: "SentinelRepoIndexEntries");

            migrationBuilder.DropTable(
                name: "SocialCampaignTemplates");

            migrationBuilder.DropTable(
                name: "SocialInboxItems");

            migrationBuilder.DropColumn(
                name: "ConversionId",
                table: "WebAnalyticsEvents");

            migrationBuilder.DropColumn(
                name: "CurrencyCode",
                table: "WebAnalyticsEvents");

            migrationBuilder.DropColumn(
                name: "RevenueAmount",
                table: "WebAnalyticsEvents");

            migrationBuilder.DropColumn(
                name: "ClicksCount",
                table: "SocialPostTargets");

            migrationBuilder.DropColumn(
                name: "CommentsCount",
                table: "SocialPostTargets");

            migrationBuilder.DropColumn(
                name: "EngagementSyncedAt",
                table: "SocialPostTargets");

            migrationBuilder.DropColumn(
                name: "ImpressionsCount",
                table: "SocialPostTargets");

            migrationBuilder.DropColumn(
                name: "LikesCount",
                table: "SocialPostTargets");

            migrationBuilder.DropColumn(
                name: "SharesCount",
                table: "SocialPostTargets");

            migrationBuilder.DropColumn(
                name: "ApprovalNotes",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "ApprovalRequestedBy",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "ApprovedAt",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "ApprovedBy",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "MediaAltText",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "MediaType",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "MediaUrl",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "UtmCampaign",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "UtmMedium",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "UtmSource",
                table: "SocialPosts");

            migrationBuilder.DropColumn(
                name: "AuthMode",
                table: "SocialAccounts");

            migrationBuilder.DropColumn(
                name: "OAuthScopes",
                table: "SocialAccounts");

            migrationBuilder.DropColumn(
                name: "ProtectedRefreshToken",
                table: "SocialAccounts");

            migrationBuilder.DropColumn(
                name: "TokenExpiresAt",
                table: "SocialAccounts");

            migrationBuilder.DropColumn(
                name: "AnalyticsRetentionDays",
                table: "SiteSettings");

            migrationBuilder.DropColumn(
                name: "ConcurrencyKey",
                table: "AutomationWorkflows");

            migrationBuilder.DropColumn(
                name: "MaxConcurrentRuns",
                table: "AutomationWorkflows");

            migrationBuilder.DropColumn(
                name: "ProjectName",
                table: "AutomationWorkflows");

            migrationBuilder.DropColumn(
                name: "RetentionDays",
                table: "AutomationWorkflows");

            migrationBuilder.DropColumn(
                name: "TriggerSocialPostPublished",
                table: "AutomationWorkflows");

            migrationBuilder.DropColumn(
                name: "PinnedOutputJson",
                table: "AutomationNodes");

            migrationBuilder.DropColumn(
                name: "IsPinnedOutput",
                table: "AutomationNodeExecutions");
        }
    }
}
