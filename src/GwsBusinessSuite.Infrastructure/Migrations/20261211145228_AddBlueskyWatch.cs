using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBlueskyWatch : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "WatchBluesky",
                table: "WatchedTopics",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "BlueskyPosts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TopicId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Uri = table.Column<string>(type: "TEXT", nullable: false),
                    Did = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    MatchedKeyword = table.Column<string>(type: "TEXT", nullable: false),
                    Langs = table.Column<string>(type: "TEXT", nullable: false),
                    PostedAtUnixSeconds = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BlueskyPosts", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BlueskyPosts_TopicId_PostedAtUnixSeconds",
                table: "BlueskyPosts",
                columns: new[] { "TopicId", "PostedAtUnixSeconds" });

            migrationBuilder.CreateIndex(
                name: "IX_BlueskyPosts_TopicId_Uri",
                table: "BlueskyPosts",
                columns: new[] { "TopicId", "Uri" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BlueskyPosts");

            migrationBuilder.DropColumn(
                name: "WatchBluesky",
                table: "WatchedTopics");
        }
    }
}
