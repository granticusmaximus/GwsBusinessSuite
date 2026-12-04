using FluentAssertions;
using GwsBusinessSuite.Application.AdminPortal;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-400 archive, F-403 locked views, F-410 notification settings (03-12-26).
public sealed class SentinelCollaborationExtrasTests
{
    private static async Task<(SqliteConnection, ApplicationDbContext)> DbAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        db.AppUsers.AddRange(new AppUser { Username = "grant", Role = AppRoles.Admin }, new AppUser { Username = "ann", Role = AppRoles.Author });
        await db.SaveChangesAsync();
        return (connection, db);
    }

    [Fact]
    public async Task Archive_ShouldMarkAndUnmarkThePage_WithoutTrashingIt()
    {
        var (connection, db) = await DbAsync();
        await using var _ = connection;
        await using var __ = db;
        var wiki = new WikiService(db);
        var page = await wiki.SavePageAsync(new WikiPageEditorModel { Title = "Old project" }, "grant");

        await wiki.SetArchivedAsync(page.Id, true, "grant");
        var archived = (await wiki.GetPageAsync(page.Id))!;
        archived.ArchivedAt.Should().NotBeNull();
        archived.TrashedAt.Should().BeNull("archive isn't trash");
        await wiki.SetArchivedAsync(page.Id, false, "grant");
        (await wiki.GetPageAsync(page.Id))!.ArchivedAt.Should().BeNull();
    }

    [Fact]
    public async Task ALockedView_ShouldChangeOnlyForTheOwner()
    {
        var (connection, db) = await DbAsync();
        await using var _ = connection;
        await using var __ = db;
        var service = new WikiDatabaseService(db);
        var database = await service.CreateDatabaseAsync("Tasks", null, "grant");
        var view = await service.SaveViewAsync(database.Id, null, "Locked", WikiDatabaseViewTypes.Table, WikiDatabaseViewConfig.Empty with { IsLocked = true }, "grant");

        await service.Invoking(s => s.SaveViewAsync(database.Id, view.Id, "Locked", WikiDatabaseViewTypes.Table, WikiDatabaseViewConfig.Empty with { IsLocked = true, WrapCells = true }, "ann"))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*locked*");
        await service.Invoking(s => s.SaveViewAsync(database.Id, view.Id, "Locked", WikiDatabaseViewTypes.Table, WikiDatabaseViewConfig.Empty, "ann"))
            .Should().ThrowAsync<InvalidOperationException>("unlocking is the owner's too");
        await service.SaveViewAsync(database.Id, view.Id, "Locked", WikiDatabaseViewTypes.Table, WikiDatabaseViewConfig.Empty with { IsLocked = true, WrapCells = true }, "grant");
        WikiDatabaseViewLock.MayChange(WikiDatabaseViewConfig.Empty, WikiDatabaseViewConfig.Empty with { WrapCells = true }, isOwner: false).Should().BeTrue("an unlocked view is anyone's");
    }

    [Fact]
    public void NotificationMutes_ShouldRoundTrip_AndBeAnAllowedPreference()
    {
        var json = NotificationMutes.Serialize(["world-news", "board", "board"]);
        NotificationMutes.Parse(json).Should().BeEquivalentTo("board", "world-news");
        NotificationMutes.Parse("nonsense").Should().BeEmpty();
        UserPreferenceRules.IsAllowed(UserPreferenceRules.Notifications, json).Should().BeTrue();
        GwsBusinessSuite.Infrastructure.Services.NotificationInboxItems.AllKinds.Should().Contain("access");
    }
}
