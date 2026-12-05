using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddIdentityWatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProfileCode",
                table: "ThreatWatchIdentities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VerificationAttempts",
                table: "ThreatWatchIdentities",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "VerificationCodeHash",
                table: "ThreatWatchIdentities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "VerificationExpiresAt",
                table: "ThreatWatchIdentities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "VerifiedAt",
                table: "ThreatWatchIdentities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "VerifiedHow",
                table: "ThreatWatchIdentities",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ThreatWatchIdentityHits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    IdentityId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", nullable: false),
                    Key = table.Column<string>(type: "TEXT", maxLength: 600, nullable: false),
                    Source = table.Column<string>(type: "TEXT", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Url = table.Column<string>(type: "TEXT", nullable: true),
                    Detail = table.Column<string>(type: "TEXT", nullable: true),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ThreatWatchIdentityHits", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ThreatWatchIdentityHits_IdentityId_Key",
                table: "ThreatWatchIdentityHits",
                columns: new[] { "IdentityId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ThreatWatchIdentityHits_Username_ReadAt",
                table: "ThreatWatchIdentityHits",
                columns: new[] { "Username", "ReadAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ThreatWatchIdentityHits");

            migrationBuilder.DropColumn(
                name: "ProfileCode",
                table: "ThreatWatchIdentities");

            migrationBuilder.DropColumn(
                name: "VerificationAttempts",
                table: "ThreatWatchIdentities");

            migrationBuilder.DropColumn(
                name: "VerificationCodeHash",
                table: "ThreatWatchIdentities");

            migrationBuilder.DropColumn(
                name: "VerificationExpiresAt",
                table: "ThreatWatchIdentities");

            migrationBuilder.DropColumn(
                name: "VerifiedAt",
                table: "ThreatWatchIdentities");

            migrationBuilder.DropColumn(
                name: "VerifiedHow",
                table: "ThreatWatchIdentities");
        }
    }
}
