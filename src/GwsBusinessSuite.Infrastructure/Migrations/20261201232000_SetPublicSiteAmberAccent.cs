using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GwsBusinessSuite.Infrastructure.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20261201232000_SetPublicSiteAmberAccent")]
public sealed class SetPublicSiteAmberAccent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE "CmsSites"
            SET "AccentColorHex" = '#f59e0b'
            WHERE "Slug" = 'grantwatson-dev'
              AND lower("AccentColorHex") = '#0c4a6e';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
