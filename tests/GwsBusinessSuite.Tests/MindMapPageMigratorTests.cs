using FluentAssertions;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// 28-11-26 (Grant): the old Mind Maps documents become Sentinel pages, each in its owner's own folder.
public sealed class MindMapPageMigratorTests
{
    [Fact]
    public async Task Migrate_ShouldCopyEachMapIntoItsOwnersFolder_Once()
    {
        var (db, migrator) = await CreateAsync();
        db.AppUsers.AddRange(
            new AppUser { Username = "Grant", PasswordHash = "x", Role = AppRoles.Admin, IsActive = true },
            new AppUser { Username = "ann", PasswordHash = "x", Role = AppRoles.Admin, IsActive = true });
        db.MindMaps.AddRange(
            new MindMap { OwnerUsername = "grant", Title = "Roadmap", SortOrder = 0,
                TreeJson = """{"id":"6f1c","topic":"Roadmap","children":[{"id":"a1","topic":"C#","children":[{"id":"b1","topic":".NET CLI","children":[]}]}]}""" },
            new MindMap { OwnerUsername = "grant", Title = "", SortOrder = 1, TreeJson = "{}" },
            new MindMap { OwnerUsername = "ann", Title = "Holiday", TreeJson = """{"id":"r","topic":"Holiday","children":[]}""" });
        await db.SaveChangesAsync();

        (await migrator.MigrateAsync()).Should().Be(3);

        var grantsFolder = await db.WikiPages.SingleAsync(page => page.SystemKey == "mind-maps:grant");
        grantsFolder.CreatedBy.Should().Be("Grant", "the account's own spelling, which Sentinel's privacy check compares");
        var grantsMaps = await db.WikiPages.Where(page => page.ParentWikiPageId == grantsFolder.Id).OrderBy(page => page.Title).ToListAsync();
        grantsMaps.Select(page => page.Title).Should().Equal("Mind map", "Roadmap");
        grantsMaps.Should().OnlyContain(page => page.CreatedBy == "Grant" && page.IsFullWidth);
        var roadmap = WikiBlockJson.ParseBlocks(grantsMaps[1].BlocksJson).Single();
        roadmap.Type.Should().Be(WikiBlockTypes.MindMap);
        roadmap.PlainText.Should().Be("Roadmap\nC#\n.NET CLI");
        SentinelMindMap.Topics(roadmap.Props["doc"]).Select(topic => topic.Depth).Should().Equal(0, 1, 2);

        var annsFolder = await db.WikiPages.SingleAsync(page => page.SystemKey == "mind-maps:ann");
        annsFolder.Id.Should().NotBe(grantsFolder.Id, "each person has their own folder");
        (await db.MindMaps.AllAsync(map => map.MigratedToWikiPageId != null)).Should().BeTrue();

        // Again: nothing left to copy, and nothing copied twice.
        (await migrator.MigrateAsync()).Should().Be(0);
        (await db.WikiPages.CountAsync(page => page.ParentWikiPageId == grantsFolder.Id)).Should().Be(2);
    }

    [Fact]
    public async Task Migrate_ForOnePerson_ShouldLeaveOthersMapsForTheirOwnRun()
    {
        var (db, migrator) = await CreateAsync();
        db.MindMaps.AddRange(
            new MindMap { OwnerUsername = "grant", Title = "Mine", TreeJson = """{"id":"r","topic":"Mine"}""" },
            new MindMap { OwnerUsername = "ann", Title = "Hers", TreeJson = """{"id":"r","topic":"Hers"}""" });
        await db.SaveChangesAsync();

        (await migrator.MigrateAsync("Grant")).Should().Be(1);
        (await db.MindMaps.SingleAsync(map => map.OwnerUsername == "ann")).MigratedToWikiPageId.Should().BeNull();
        (await db.WikiPages.AnyAsync(page => page.SystemKey == "mind-maps:ann")).Should().BeFalse();
    }

    private static async Task<(ApplicationDbContext Db, MindMapPageMigrator Migrator)> CreateAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        return (db, new MindMapPageMigrator(db, new WikiService(db), NullLogger<MindMapPageMigrator>.Instance));
    }
}
