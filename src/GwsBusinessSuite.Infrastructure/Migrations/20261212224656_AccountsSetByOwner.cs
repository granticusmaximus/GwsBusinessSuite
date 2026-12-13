using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AccountsSetByOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Email",
                table: "AppUsers",
                type: "TEXT",
                maxLength: 320,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PasswordSetAt",
                table: "AppUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PasswordSetupExpiresAt",
                table: "AppUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PasswordSetupTokenHash",
                table: "AppUsers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SecurityStamp",
                table: "AppUsers",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            // Accounts from before 12-12-26 already have a password their owner set: they count as set up,
            // and take their Community profile's email when they have one.
            migrationBuilder.Sql("UPDATE AppUsers SET PasswordSetAt = CreatedAt WHERE PasswordHash <> '';");
            migrationBuilder.Sql("UPDATE AppUsers SET Email = COALESCE((SELECT p.Email FROM MemberProfiles p WHERE p.AppUserId = AppUsers.Id AND p.Email <> '' LIMIT 1), '') WHERE Email = '';");

            migrationBuilder.CreateTable(
                name: "AppUserDevices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    AppUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeviceHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Label = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    FirstSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    LastSeenAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AppUserDevices", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AppUsers_PasswordSetupTokenHash",
                table: "AppUsers",
                column: "PasswordSetupTokenHash");

            migrationBuilder.CreateIndex(
                name: "IX_AppUserDevices_AppUserId_DeviceHash",
                table: "AppUserDevices",
                columns: new[] { "AppUserId", "DeviceHash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AppUserDevices");

            migrationBuilder.DropIndex(
                name: "IX_AppUsers_PasswordSetupTokenHash",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "Email",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "PasswordSetAt",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "PasswordSetupExpiresAt",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "PasswordSetupTokenHash",
                table: "AppUsers");

            migrationBuilder.DropColumn(
                name: "SecurityStamp",
                table: "AppUsers");
        }
    }
}
