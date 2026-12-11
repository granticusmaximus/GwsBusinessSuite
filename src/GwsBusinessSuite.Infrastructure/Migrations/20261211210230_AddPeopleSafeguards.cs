using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPeopleSafeguards : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExtraReasons",
                table: "IntelSearchLogs",
                type: "TEXT",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Flag",
                table: "IntelSearchLogs",
                type: "TEXT",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PublicRole",
                table: "IntelSearchLogs",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SubjectKey",
                table: "IntelSearchLogs",
                type: "TEXT",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExtraReasons",
                table: "IntelSearchLogs");

            migrationBuilder.DropColumn(
                name: "Flag",
                table: "IntelSearchLogs");

            migrationBuilder.DropColumn(
                name: "PublicRole",
                table: "IntelSearchLogs");

            migrationBuilder.DropColumn(
                name: "SubjectKey",
                table: "IntelSearchLogs");
        }
    }
}
