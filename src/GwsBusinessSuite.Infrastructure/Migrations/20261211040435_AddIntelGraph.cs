using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GwsBusinessSuite.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddIntelGraph : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "IntelEntities",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Key = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    SourceKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    AttributesJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntelEntities", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IntelFacts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SubjectId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Relation = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    ObjectId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Value = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    ReadId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Confidence = table.Column<double>(type: "REAL", nullable: false),
                    ValidFrom = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ValidTo = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    LearnedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntelFacts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IntelMatchDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntityA = table.Column<Guid>(type: "TEXT", nullable: false),
                    EntityB = table.Column<Guid>(type: "TEXT", nullable: false),
                    Same = table.Column<bool>(type: "INTEGER", nullable: false),
                    Reasons = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntelMatchDecisions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IntelReads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Source = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    ContentSha256 = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ReadAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntelReads", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "IntelSearchLogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Query = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Purpose = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    ResultCount = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    UpdatedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_IntelSearchLogs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_IntelEntities_CreatedBy_Kind_Key",
                table: "IntelEntities",
                columns: new[] { "CreatedBy", "Kind", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IntelFacts_CreatedBy_ObjectId",
                table: "IntelFacts",
                columns: new[] { "CreatedBy", "ObjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_IntelFacts_CreatedBy_SubjectId",
                table: "IntelFacts",
                columns: new[] { "CreatedBy", "SubjectId" });

            migrationBuilder.CreateIndex(
                name: "IX_IntelMatchDecisions_CreatedBy_EntityA_EntityB",
                table: "IntelMatchDecisions",
                columns: new[] { "CreatedBy", "EntityA", "EntityB" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_IntelReads_CreatedBy",
                table: "IntelReads",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_IntelSearchLogs_CreatedBy",
                table: "IntelSearchLogs",
                column: "CreatedBy");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "IntelEntities");

            migrationBuilder.DropTable(
                name: "IntelFacts");

            migrationBuilder.DropTable(
                name: "IntelMatchDecisions");

            migrationBuilder.DropTable(
                name: "IntelReads");

            migrationBuilder.DropTable(
                name: "IntelSearchLogs");
        }
    }
}
