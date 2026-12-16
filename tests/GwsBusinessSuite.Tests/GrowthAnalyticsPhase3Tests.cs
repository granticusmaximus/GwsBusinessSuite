using FluentAssertions;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

public sealed class GrowthAnalyticsPhase3Tests
{
    [Fact]
    public async Task RevenueEvents_ShouldBeIdempotentByConversionId_AndAggregateBySource()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var service = new GrowthAnalyticsService(db);

        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.Purchase, "v1", "s1", "/checkout/thanks", "Thanks",
            "https://newsletter.example/issue", "newsletter", "email", "launch-1-0", 0,
            RevenueAmount: 199.50m, CurrencyCode: "usd", ConversionId: "ord-1001"), "Mozilla/5.0 Chrome/130");

        // Duplicate conversion id must be ignored cleanly
        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.Purchase, "v1", "s1", "/checkout/thanks", "Thanks",
            "https://newsletter.example/issue", "newsletter", "email", "launch-1-0", 0,
            RevenueAmount: 199.50m, CurrencyCode: "usd", ConversionId: "ord-1001"), "Mozilla/5.0 Chrome/130");

        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.Purchase, "v2", "s2", "/checkout/thanks", "Thanks",
            null, "linkedin", "social", "launch-1-0", 0,
            RevenueAmount: 100.50m, CurrencyCode: "USD", ConversionId: "ord-1002"), "Mozilla/5.0 Safari/18");

        var dashboard = await service.GetDashboardAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        dashboard.TotalRevenue.Should().Be(300.00m);
        dashboard.Orders.Should().Be(2);
        dashboard.AverageOrderValue.Should().Be(150.00m);
        dashboard.RevenueBySource.Should().HaveCount(2);
        dashboard.RevenueBySource[0].Label.Should().Be("newsletter");
        dashboard.RevenueBySource[0].Revenue.Should().Be(199.50m);
    }

    [Fact]
    public async Task ExclusionRules_ShouldBlockBotAndReferrerSpam_AndWriteZeroPiiAuditLog()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var service = new GrowthAnalyticsService(db);
        var botRuleId = await service.SaveExclusionRuleAsync(new AnalyticsExclusionRuleInput(
            null, AnalyticsExclusionRuleTypes.UserAgentSubstring, "ScrapyBot", "Known scraper", true));
        await service.SaveExclusionRuleAsync(new AnalyticsExclusionRuleInput(
            null, AnalyticsExclusionRuleTypes.ReferrerHost, "spam-refer.example", "Referrer spam", true));

        // Blocked by UserAgent rule
        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.PageView, "v-bot", "s-bot", "/", "Home", null, null, null, null, 0),
            "ScrapyBot/2.1 (+http://bot.example) secret-token-ua");

        // Blocked by ReferrerHost subdomain match
        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.PageView, "v-spam", "s-spam", "/pricing", "Pricing",
            "https://sub.spam-refer.example/promo", null, null, null, 0),
            "Mozilla/5.0 Chrome/130");

        // Legitimate visitor passes
        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.PageView, "v-real", "s-real", "/pricing", "Pricing",
            "https://google.com/", "google", "organic", null, 0),
            "Mozilla/5.0 Chrome/130");

        var dashboard = await service.GetDashboardAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        dashboard.PageViews.Should().Be(1);
        dashboard.ExcludedEventsCount.Should().Be(2);

        var logs = await service.GetExclusionLogsAsync();
        logs.Should().HaveCount(2);
        logs.Should().Contain(l => l.RuleId == botRuleId && l.MatchedPattern == "ScrapyBot");
        logs.Should().Contain(l => l.ReferrerHost == "sub.spam-refer.example");
        // Ensure zero raw user-agent text is persisted
        (await db.AnalyticsExclusionLogs.AsNoTracking().ToListAsync())
            .Should().OnlyContain(l => !l.MatchedPattern.Contains("secret-token-ua", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AttributionCsvImport_AndDailyRollupRetention_ShouldReconcileAndPruneOldEvents()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var service = new GrowthAnalyticsService(db);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var csv = $"""
            date,campaign,landing_path,impressions,clicks,spend,conversions
            {today:yyyy-MM-dd},gws-launch,/blog/gws-1-0,2500,120,75.25,4
            """;
        var imported = await service.ImportAttributionCsvAsync(AnalyticsAttributionPlatforms.GoogleAds, csv);
        imported.Should().Be(1);

        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.PageView, "v1", "s1", "/blog/gws-1-0", "Launch",
            null, "google", "cpc", "gws-launch", 0), "Mozilla/5.0 Chrome/130");
        await service.RecordAsync(new WebAnalyticsEventInput(
            WebAnalyticsEventNames.Purchase, "v1", "s1", "/checkout", "Checkout",
            null, "google", "cpc", "gws-launch", 0, RevenueAmount: 250m, CurrencyCode: "USD", ConversionId: "ord-g1"),
            "Mozilla/5.0 Chrome/130");

        var dashboard = await service.GetDashboardAsync(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddMinutes(5));
        dashboard.AttributionSummary.Should().ContainSingle(r =>
            r.SourcePlatform == AnalyticsAttributionPlatforms.GoogleAds
            && r.Impressions == 2500
            && r.Clicks == 120
            && r.Spend == 75.25m
            && r.FirstPartyVisits == 1
            && r.FirstPartyRevenue == 250m);

        // Seed an old raw event beyond retention and verify daily rollup preserves totals while pruning raw rows
        await service.SetRetentionDaysAsync(30);
        var oldTime = DateTimeOffset.UtcNow.AddDays(-45);
        db.WebAnalyticsEvents.Add(new WebAnalyticsEvent
        {
            EventName = WebAnalyticsEventNames.PageView,
            VisitorKey = "v-old",
            SessionKey = "s-old",
            Path = "/legacy",
            Source = "direct",
            CreatedAt = oldTime,
            OccurredAtUnixSeconds = oldTime.ToUnixTimeSeconds()
        });
        db.WebAnalyticsEvents.Add(new WebAnalyticsEvent
        {
            EventName = WebAnalyticsEventNames.Purchase,
            VisitorKey = "v-old",
            SessionKey = "s-old",
            Path = "/legacy",
            Source = "direct",
            RevenueAmount = 89.00m,
            CurrencyCode = "USD",
            ConversionId = "ord-old",
            CreatedAt = oldTime,
            OccurredAtUnixSeconds = oldTime.ToUnixTimeSeconds()
        });
        await db.SaveChangesAsync();

        var rollup = await service.RollupAndPruneAsync();
        rollup.RolledUpDays.Should().Be(1);
        rollup.PrunedEvents.Should().Be(2);
        rollup.RetentionDays.Should().Be(30);

        var storedRollups = await db.AnalyticsDailyRollups.AsNoTracking().ToListAsync();
        storedRollups.Should().ContainSingle(r => r.Path == "/legacy" && r.PageViews == 1 && r.Orders == 1 && r.RevenueAmount == 89.00m);
        (await db.WebAnalyticsEvents.CountAsync(e => e.Path == "/legacy")).Should().Be(0);
    }
}
