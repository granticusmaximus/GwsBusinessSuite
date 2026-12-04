using System.Diagnostics;
using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// E-014 performance budgets (03-12-26): the operations a person waits on, against agreed limits,
// measured on an in-memory database the size of the largest real board (800 rows, the 782-card
// Sentinel Redesign board). The limits are several times what a quiet machine needs, so a busy CI
// runner doesn't fail them; a regression of the 28-11-26 kind (a board load going from 0.3 s to
// 1.4 s+ under a cartesian query) still would.
public sealed class PerformanceBudgetTests
{
    private static readonly TimeSpan DatabaseLoadBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ViewLogicBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AccessCheckBudget = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task LoadingFilteringAndCheckingAccessOnALargeBoard_ShouldStayWithinBudget()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.AppUsers.Add(new AppUser { Username = "grant", Role = AppRoles.Admin });
        await db.SaveChangesAsync();
        var service = new WikiDatabaseService(db);
        var database = await service.CreateDatabaseAsync("Big board", null, "grant");
        var title = (await service.GetDatabaseAsync(database.Id))!.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);
        var points = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Name = "Points", Type = WikiDatabasePropertyTypes.Number }, "grant");
        // Rows written straight to the table: the budget is for reading, not for 800 saves.
        for (var i = 0; i < 800; i++)
            db.WikiDatabaseRows.Add(new WikiDatabaseRow
            {
                WikiDatabaseId = database.Id, CreatedBy = "grant", SortOrder = i, BlocksJson = "[{\"type\":\"paragraph\",\"richText\":[{\"text\":\"Body text for card " + i + "\"}]}]",
                PropertyValuesJson = new JsonObject { [title.Id.ToString()] = $"Card {i}", [points.Id.ToString()] = i % 13 }.ToJsonString()
            });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var watch = Stopwatch.StartNew();
        var loaded = (await service.GetDatabaseForAsync(database.Id, "grant"))!;
        watch.Elapsed.Should().BeLessThan(DatabaseLoadBudget, "opening an 800-row database");
        loaded.Rows.Should().HaveCount(800);

        watch.Restart();
        var filtered = WikiDatabaseViewLogic.ApplyFilters(loaded.Rows.ToList(), loaded.Properties.ToList(), [new WikiDatabaseFilter(points.Id.ToString(), "greaterThan", "6")]);
        var sorted = WikiDatabaseViewLogic.ApplySort(filtered, loaded.Properties.ToList(), [new WikiDatabaseSort(points.Id.ToString(), "descending")]);
        var searched = WikiDatabaseViewLogic.ApplySearch(sorted, loaded.Properties.ToList(), "card 1");
        watch.Elapsed.Should().BeLessThan(ViewLogicBudget, "filtering, sorting and searching 800 rows");
        searched.Should().NotBeEmpty();

        watch.Restart();
        var access = new SentinelAccessService(db);
        (await access.GetAccessibleTargetsAsync([new SentinelAccessTarget(database.Id, true)], "grant", SentinelAccessLevels.View)).Should().ContainSingle();
        watch.Elapsed.Should().BeLessThan(AccessCheckBudget, "checking access");
    }
}
