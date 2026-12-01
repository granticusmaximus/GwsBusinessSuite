using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class NewsResearchCollections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NewsCollectionItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    CollectionName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    CollectionKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    SavedNewsArticleId = table.Column<Guid>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NewsCollectionItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NewsCollectionItems_SavedNewsArticles_SavedNewsArticleId",
                        column: x => x.SavedNewsArticleId,
                        principalTable: "SavedNewsArticles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NewsCollectionItems_SavedNewsArticleId",
                table: "NewsCollectionItems",
                column: "SavedNewsArticleId");

            migrationBuilder.CreateIndex(
                name: "IX_NewsCollectionItems_Username_CollectionKey_SavedNewsArticleId",
                table: "NewsCollectionItems",
                columns: new[] { "Username", "CollectionKey", "SavedNewsArticleId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NewsCollectionItems");
        }
    }
}
