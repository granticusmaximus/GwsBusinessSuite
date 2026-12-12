using FluentAssertions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

// Rehearsals (12-12-26, operator plan 6): while one runs, the real database can't be written by a save
// or a bulk statement, and every change on the copy is recorded before and after.
public sealed class RehearsalDatabaseGuardTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "gws-rehearsal-test-" + Guid.NewGuid().ToString("N"));

    public RehearsalDatabaseGuardTests() => Directory.CreateDirectory(_folder);

    private static ApplicationDbContext Context(string path) => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseSqlite($"Data Source={path}").AddInterceptors(RehearsalDatabaseGuard.Instance).Options);

    [Fact]
    public async Task DuringARehearsal_TheRealDatabaseIsUntouched_AndTheCopyIsRecorded()
    {
        var real = Path.Combine(_folder, "real.db");
        var copy = Path.Combine(_folder, "copy.db");
        await using (var db = Context(real))
        {
            await db.Database.EnsureCreatedAsync();
            db.AppUsers.Add(new AppUser { Username = "grant", Role = AppRoles.Admin });
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"VACUUM INTO {copy}");
        }

        var run = new SentinelRehearsalRun(copy);
        using (run.Begin())
        {
            await using (var onReal = Context(real))
            {
                onReal.AppUsers.Add(new AppUser { Username = "intruder", Role = AppRoles.Author });
                (await onReal.SaveChangesAsync()).Should().Be(0);
                await onReal.AppUsers.ExecuteDeleteAsync();
            }
            await using var onCopy = Context(real);
            onCopy.Database.SetConnectionString(run.ConnectionString);
            var grant = await onCopy.AppUsers.SingleAsync();
            grant.Role = AppRoles.Author;
            onCopy.AppUsers.Add(new AppUser { Username = "newcomer", Role = AppRoles.Author });
            await onCopy.SaveChangesAsync();
        }

        run.Stopped.Should().Contain(stopped => stopped.Contains("AppUser")).And.Contain(stopped => stopped.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase));
        run.Changes.Should().Contain(change => change.Entity == "AppUser" && change.State == "add" && change.Fields.Any(field => field.Contains("newcomer")));
        run.Changes.Should().Contain(change => change.Entity == "AppUser" && change.State == "change"
            && change.Fields.Contains($"Role: \"{AppRoles.Admin}\" -> \"{AppRoles.Author}\""));

        SentinelRehearsalRun.Current.Should().BeNull();
        await using (var after = Context(real))
            (await after.AppUsers.Select(user => user.Username + ":" + user.Role).ToListAsync()).Should().Equal($"grant:{AppRoles.Admin}");
        await using (var copied = Context(copy))
            (await copied.AppUsers.CountAsync()).Should().Be(2);
    }

    [Fact]
    public void Writes_AreToldFromReads() =>
        new[] { "INSERT INTO x", "  update \"x\" set", "DELETE FROM x", "SELECT 1; INSERT INTO x" }.Should().OnlyContain(sql => RehearsalDatabaseGuard.Writes(sql))
            .And.Subject.Concat(["SELECT * FROM x", "PRAGMA foreign_keys"]).Count(sql => !RehearsalDatabaseGuard.Writes(sql)).Should().Be(2);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_folder, recursive: true); }
        catch (IOException) { }
    }
}
