using FluentAssertions;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// F-626 relevant file discovery (03-12-26): Sentinel's Home lists the newest files linked from the
// pages it was given (those the person can see in the open workspace), never any other file.
public sealed class SentinelHomeServiceTests
{
    [Fact]
    public async Task RecentFiles_ShouldListOnlyFilesLinkedFromTheGivenPages_NewestFirst()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        SentinelImportedFile File(string name, int daysAgo) => new()
        {
            NotionBlockId = "upload-" + name, FileName = name, ContentType = "application/pdf", Content = [1], SizeBytes = 2048,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo), CreatedBy = "grant"
        };
        var older = File("older.pdf", 3);
        var newer = File("newer.pdf", 1);
        var hidden = File("someone-elses.pdf", 0);
        db.SentinelImportedFiles.AddRange(older, newer, hidden);
        var mine = new WikiPage { Title = "Plans", Slug = "plans", CreatedBy = "grant", BlocksJson = $"[{{\"text\":\"/admin/sentinel/files/{older.Id} and {newer.Id.ToString().ToUpperInvariant()}\"}}]" };
        var theirs = new WikiPage { Title = "Private", Slug = "private", CreatedBy = "bea", BlocksJson = $"[{{\"text\":\"{hidden.Id}\"}}]" };
        db.WikiPages.AddRange(mine, theirs);
        await db.SaveChangesAsync();

        var files = await new SentinelHomeService(db).RecentFilesAsync([mine.Id]);

        files.Select(file => file.FileName).Should().Equal("newer.pdf", "older.pdf");
        files.Should().OnlyContain(file => file.PageId == mine.Id && file.PageTitle == "Plans");
        files[0].Url.Should().Be($"/admin/sentinel/files/{newer.Id}");
        (await new SentinelHomeService(db).RecentFilesAsync([])).Should().BeEmpty();
    }
}
