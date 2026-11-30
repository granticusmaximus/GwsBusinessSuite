using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// When a SentinelGPT routine runs (29-11-26, plan Unit 4). Days is a bit per weekday; times are the
// server's local time (TZ in docker-compose.yml: Grant's zone).
public static class SentinelRoutineSchedule
{
    public const int Monday = 1, Tuesday = 2, Wednesday = 4, Thursday = 8, Friday = 16, Saturday = 32, Sunday = 64;
    public const int Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday;
    public const int Weekends = Saturday | Sunday;
    public const int EveryDay = Weekdays | Weekends;

    // A run the server missed (it was restarting, or SentinelGPT's model was down) still happens this
    // late, but no later: a 07:00 brief at 23:00 is no use to anyone.
    public static readonly TimeSpan CatchUpFor = TimeSpan.FromHours(3);

    public static int Bit(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => Monday,
        DayOfWeek.Tuesday => Tuesday,
        DayOfWeek.Wednesday => Wednesday,
        DayOfWeek.Thursday => Thursday,
        DayOfWeek.Friday => Friday,
        DayOfWeek.Saturday => Saturday,
        _ => Sunday
    };

    // Due when today is one of its days, its time has come within CatchUpFor, and it hasn't run
    // since that time.
    public static bool Due(int days, int minuteOfDay, DateTimeOffset? lastRun, DateTimeOffset nowLocal)
    {
        if ((days & Bit(nowLocal.DayOfWeek)) == 0) return false;
        var slot = new DateTimeOffset(nowLocal.Date, nowLocal.Offset).AddMinutes(minuteOfDay);
        if (nowLocal < slot || nowLocal - slot > CatchUpFor) return false;
        return lastRun is not { } last || last < slot;
    }

    public static string Describe(int days, int minuteOfDay)
    {
        var time = $"{minuteOfDay / 60:00}:{minuteOfDay % 60:00}";
        var when = days switch
        {
            EveryDay => "Every day",
            Weekdays => "Weekdays",
            Weekends => "Weekends",
            _ => string.Join(", ", new[] { (Monday, "Mon"), (Tuesday, "Tue"), (Wednesday, "Wed"), (Thursday, "Thu"), (Friday, "Fri"), (Saturday, "Sat"), (Sunday, "Sun") }
                .Where(day => (days & day.Item1) != 0).Select(day => day.Item2))
        };
        return $"{when} at {time}";
    }
}

// A person's routines (29-11-26). Private to their owner, like their commands. Workflows are shared,
// so a personal command such as /brief never runs through Automations: it runs here, as its owner,
// and only its owner sees the page it writes (SentinelRoutineRunner).
public sealed class SentinelRoutineLibrary(IAppDbContext db)
{
    public const int MaxCommand = 500;
    public const int MaxPerPerson = 20;

    // The built-in commands a routine can run: the ones that only read and need no open page.
    public static readonly IReadOnlySet<string> Schedulable = new HashSet<string>(StringComparer.Ordinal)
    {
        "brief", "events", "news", "find", "research"
    };

    public async Task<IReadOnlyList<SentinelRoutine>> ListAsync(string username, CancellationToken ct = default)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        var rows = await db.SentinelRoutines.AsNoTracking().Where(r => r.OwnerUsername == owner).OrderBy(r => r.Id).ToListAsync(ct);
        return rows.OrderBy(r => r.MinuteOfDay).ThenBy(r => r.Command, StringComparer.Ordinal).ToList();
    }

    // Throws ArgumentException with a sentence for the person when something isn't right.
    public async Task<SentinelRoutine> AddAsync(string username, string command, int days, int minuteOfDay, CancellationToken ct = default)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        var text = (command ?? string.Empty).Trim();
        if (text.Length > MaxCommand) throw new ArgumentException($"A routine's command can be up to {MaxCommand} characters.");
        if (!SentinelCommands.TryParse(text, out var name, out var input))
            throw new ArgumentException("Start with the command to run, such as /brief or /news drones.");
        var own = await SentinelCommandLibrary.ListAsync(db, owner, ct);
        var builtIn = SentinelCommands.BuiltIn.FirstOrDefault(c => c.Name == name);
        if (builtIn is not null && !Schedulable.Contains(name))
            throw new ArgumentException($"/{name} can't run on a schedule. Routines can run /{string.Join(", /", Schedulable)} or a command of your own.");
        if (builtIn is null && own.All(c => c.Name != name))
            throw new ArgumentException($"There's no /{name} command. Make it on this page first, or choose a built-in one.");
        if (builtIn is not null && builtIn.Usage.Contains('<') && input.Length == 0)
            throw new ArgumentException($"/{name} needs something after it: {builtIn.Usage}.");
        if ((days & SentinelRoutineSchedule.EveryDay) == 0) throw new ArgumentException("Choose at least one day.");
        if (minuteOfDay is < 0 or >= 24 * 60) throw new ArgumentException("Choose a time of day.");
        if (await db.SentinelRoutines.CountAsync(r => r.OwnerUsername == owner, ct) >= MaxPerPerson)
            throw new ArgumentException($"You can have up to {MaxPerPerson} routines.");

        var row = new SentinelRoutine
        {
            OwnerUsername = owner,
            Command = text,
            Days = days & SentinelRoutineSchedule.EveryDay,
            MinuteOfDay = minuteOfDay,
            CreatedBy = owner
        };
        db.SentinelRoutines.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task SetEnabledAsync(string username, Guid id, bool enabled, CancellationToken ct = default)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        var row = await db.SentinelRoutines.FirstOrDefaultAsync(r => r.Id == id && r.OwnerUsername == owner, ct);
        if (row is null) return;
        row.IsEnabled = enabled;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        row.UpdatedBy = owner;
        await db.SaveChangesAsync(ct);
    }

    // The page it wrote stays: it's the person's own Sentinel page now, to keep or delete.
    public async Task DeleteAsync(string username, Guid id, CancellationToken ct = default)
    {
        var owner = SentinelCommandLibrary.Owner(username);
        await db.SentinelRoutines.Where(r => r.Id == id && r.OwnerUsername == owner).ExecuteDeleteAsync(ct);
    }
}
