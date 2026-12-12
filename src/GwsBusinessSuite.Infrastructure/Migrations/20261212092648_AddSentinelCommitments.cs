using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSentinelCommitments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SentinelCommitments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    What = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Who = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    Direction = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    DueUnixMs = table.Column<long>(type: "INTEGER", nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    SourceKind = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                    SourceRef = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    SourceTitle = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    SourceLink = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Quote = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    Key = table.Column<string>(type: "TEXT", maxLength: 800, nullable: false),
                    ClosedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    DueNoticeAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    OverdueNoticeAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelCommitments", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelCommitmentScans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    OwnerUsername = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    SourceRef = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Found = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelCommitmentScans", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelCommitments_OwnerUsername_Key",
                table: "SentinelCommitments",
                columns: new[] { "OwnerUsername", "Key" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelCommitments_OwnerUsername_Status",
                table: "SentinelCommitments",
                columns: new[] { "OwnerUsername", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SentinelCommitmentScans_OwnerUsername_SourceRef",
                table: "SentinelCommitmentScans",
                columns: new[] { "OwnerUsername", "SourceRef" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SentinelCommitments");

            migrationBuilder.DropTable(
                name: "SentinelCommitmentScans");
        }
    }
}
