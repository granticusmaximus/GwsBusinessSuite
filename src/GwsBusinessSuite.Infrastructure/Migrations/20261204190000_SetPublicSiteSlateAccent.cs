using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GwsBusinessSuite.Infrastructure.Migrations;

// The slate blue scheme (04-12-26, Grant's app-wide choice): the live site moves from amber to slate
// blue, like SetPublicSiteAmberAccent before it, but only while it still has the amber it was given,
// so a colour chosen on Appearance since then is left alone. The theme's Accent token drives the
// admin's accent too (AdminThemeCss), so an amber Accent token moves with it.
[DbContext(typeof(ApplicationDbContext))]
[Migration("20261204190000_SetPublicSiteSlateAccent")]
public sealed class SetPublicSiteSlateAccent : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE "CmsSites"
            SET "AccentColorHex" = '#4f72a8'
            WHERE "Slug" = 'grantwatson-dev'
              AND lower("AccentColorHex") = '#f59e0b';
            """);
        migrationBuilder.Sql("""
            UPDATE "CmsSites"
            SET "DesignTokensJson" = replace(replace("DesignTokensJson", '"#f59e0b"', '"#4f72a8"'), '"#F59E0B"', '"#4f72a8"')
            WHERE "Slug" = 'grantwatson-dev'
              AND "DesignTokensJson" LIKE '%"Accent"%'
              AND lower("DesignTokensJson") LIKE '%"#f59e0b"%';
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
