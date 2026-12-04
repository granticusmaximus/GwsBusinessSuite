using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-297 column permissions (03-12-26): a property limited to named people is left out of what
// everyone else reads (database, embeds, public links) and their changes to it are dropped.
public sealed class WikiDatabaseColumnAccessTests
{
    [Fact]
    public async Task ARestrictedProperty_ShouldBeInvisibleAndUnchangeable_ToEveryoneNotListed()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.AppUsers.AddRange(new AppUser { Username = "grant", Role = AppRoles.Admin }, new AppUser { Username = "ann", Role = AppRoles.Author },
            new AppUser { Username = "bea", Role = AppRoles.Author });
        await db.SaveChangesAsync();
        var service = new WikiDatabaseService(db);
        var database = await service.CreateDatabaseAsync("Hiring", null, "grant");
        var title = (await service.GetDatabaseAsync(database.Id))!.Properties.Single(p => p.Type == WikiDatabasePropertyTypes.Title);
        var salary = await service.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Name = "Salary", Type = WikiDatabasePropertyTypes.Number, VisibleTo = ["ann"] }, "grant");
        var row = await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Values = new Dictionary<string, JsonNode?> { [title.Id.ToString()] = "Engineer", [salary.Id.ToString()] = 90000m }
        }, "grant");

        (await service.GetDatabaseForAsync(database.Id, "grant"))!.Properties.Should().Contain(p => p.Id == salary.Id, "the owner sees everything");
        (await service.GetDatabaseForAsync(database.Id, "ANN"))!.Properties.Should().Contain(p => p.Id == salary.Id);
        var forBea = (await service.GetDatabaseForAsync(database.Id, "bea"))!;
        forBea.Properties.Should().NotContain(p => p.Id == salary.Id);
        forBea.Rows.Single().PropertyValuesJson.Should().NotContain("90000");
        (await service.GetDatabaseForAsync(database.Id, null))!.Properties.Should().NotContain(p => p.Id == salary.Id, "a public link sees none");
        var snapshot = (await service.RedactSnapshotAsync(await service.GetInlineDatabaseAsync(database.Id), "bea"))!;
        snapshot.Properties.Should().NotContain(p => p.Id == salary.Id);
        snapshot.Rows.Single().Cells.Should().NotContain(cell => cell.PropertyId == salary.Id);

        // Bea's save can't change it, and an inline edit is refused.
        await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Id = row.Id, Values = new Dictionary<string, JsonNode?> { [title.Id.ToString()] = "Senior engineer", [salary.Id.ToString()] = 1m }
        }, "bea");
        var stored = WikiPropertyValues.ParseObject((await service.GetDatabaseAsync(database.Id))!.Rows.Single().PropertyValuesJson);
        WikiPropertyValues.GetNumber(stored, salary.Id).Should().Be(90000m);
        WikiPropertyValues.GetText(stored, title.Id).Should().Be("Senior engineer");
        await service.Invoking(s => s.SaveInlineCellAsync(database.Id, row.Id, salary.Id, "2", "bea")).Should().ThrowAsync<InvalidOperationException>();
        await service.Invoking(s => s.SavePropertyAsync(database.Id, new WikiDatabasePropertyEditor { Id = salary.Id, Name = "Salary", Type = WikiDatabasePropertyTypes.Number }, "bea"))
            .Should().ThrowAsync<InvalidOperationException>("she can't lift the restriction");

        // An automation (not a person) still works with it.
        await service.SaveRowAsync(database.Id, new WikiDatabaseRowEditor
        {
            Id = row.Id, Values = new Dictionary<string, JsonNode?> { [title.Id.ToString()] = "Senior engineer", [salary.Id.ToString()] = 95000m }
        }, "automation-engine");
        WikiPropertyValues.GetNumber(WikiPropertyValues.ParseObject((await service.GetDatabaseAsync(database.Id))!.Rows.Single().PropertyValuesJson), salary.Id).Should().Be(95000m);
    }
}
