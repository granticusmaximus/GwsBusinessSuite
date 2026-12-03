using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSentinelWorkspaces : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "WorkspaceId",
                table: "WikiPages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "WorkspaceId",
                table: "WikiDatabases",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SentinelWorkspaceMemberships",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    LastOpenedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelWorkspaceMemberships", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SentinelWorkspaces",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Icon = table.Column<string>(type: "TEXT", nullable: true),
                    OwnerUsername = table.Column<string>(type: "TEXT", nullable: false),
                    IsPersonal = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SentinelWorkspaces", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_WikiPages_WorkspaceId",
                table: "WikiPages",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_WikiDatabases_WorkspaceId",
                table: "WikiDatabases",
                column: "WorkspaceId");

            migrationBuilder.CreateIndex(
                name: "IX_SentinelWorkspaceMemberships_Username",
                table: "SentinelWorkspaceMemberships",
                column: "Username");

            migrationBuilder.CreateIndex(
                name: "IX_SentinelWorkspaceMemberships_WorkspaceId_Username",
                table: "SentinelWorkspaceMemberships",
                columns: new[] { "WorkspaceId", "Username" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SentinelWorkspaces_OwnerUsername_IsPersonal",
                table: "SentinelWorkspaces",
                columns: new[] { "OwnerUsername", "IsPersonal" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SentinelWorkspaceMemberships");

            migrationBuilder.DropTable(
                name: "SentinelWorkspaces");

            migrationBuilder.DropIndex(
                name: "IX_WikiPages_WorkspaceId",
                table: "WikiPages");

            migrationBuilder.DropIndex(
                name: "IX_WikiDatabases_WorkspaceId",
                table: "WikiDatabases");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "WikiPages");

            migrationBuilder.DropColumn(
                name: "WorkspaceId",
                table: "WikiDatabases");
        }
    }
}
