using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// A person's own SentinelGPT commands (29-11-26): kept on the server, so they work in the web panel,
// the PWA and the Mac app alike. The Commands page makes and changes them; the runner reads them.
public sealed class SentinelCommandLibrary(IAppDbContext db)
{
    public const int MaxInstructions = 4000;
    public const int MaxDescription = 200;

    public static string Owner(string username) => username.Trim().ToLowerInvariant();

    public static async Task<IReadOnlyList<SentinelCommand>> ListAsync(IAppDbContext db, string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        var rows = await db.SentinelCommandDefinitions.AsNoTracking()
            .Where(c => c.OwnerUsername == owner)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
        return rows.Select(ToCommand).ToList();
    }

    public Task<IReadOnlyList<SentinelCommand>> ListAsync(string username, CancellationToken ct = default) => ListAsync(db, username, ct);

    public async Task<IReadOnlyList<SentinelCommandDefinition>> DefinitionsAsync(string username, CancellationToken ct = default)
    {
        var owner = Owner(username);
        return await db.SentinelCommandDefinitions.AsNoTracking()
            .Where(c => c.OwnerUsername == owner)
            .OrderBy(c => c.Name)
            .ToListAsync(ct);
    }

    // Throws ArgumentException with a sentence for the person when something isn't right.
    public async Task<SentinelCommandDefinition> SaveAsync(string username, Guid? id, string name, string description, string instructions,
        IEnumerable<string> areas, CancellationToken ct = default)
    {
        var owner = Owner(username);
        var clean = (name ?? string.Empty).Trim().TrimStart('/').ToLowerInvariant();
        if (!SentinelCommands.TryParse("/" + clean, out var parsed, out var rest) || parsed != clean || rest.Length > 0)
            throw new ArgumentException("A command's name is one word: letters, numbers and hyphens, starting with a letter.");
        if (clean.Length > SentinelCommands.MaxNameLength)
            throw new ArgumentException($"A command's name can be up to {SentinelCommands.MaxNameLength} characters.");
        if (SentinelCommands.BuiltIn.Any(c => c.Name == clean))
            throw new ArgumentException($"/{clean} is one of SentinelGPT's own commands. Choose another name.");
        var text = (instructions ?? string.Empty).Trim();
        if (text.Length == 0) throw new ArgumentException("Write what SentinelGPT should do when you run the command.");
        if (text.Length > MaxInstructions) throw new ArgumentException($"The instructions can be up to {MaxInstructions:N0} characters.");
        var about = (description ?? string.Empty).Trim();
        if (about.Length > MaxDescription) about = about[..MaxDescription];

        var taken = await db.SentinelCommandDefinitions.AnyAsync(c => c.OwnerUsername == owner && c.Name == clean && c.Id != (id ?? Guid.Empty), ct);
        if (taken) throw new ArgumentException($"You already have a /{clean} command.");

        SentinelCommandDefinition row;
        if (id is { } existing)
        {
            row = await db.SentinelCommandDefinitions.FirstOrDefaultAsync(c => c.Id == existing && c.OwnerUsername == owner, ct)
                ?? throw new ArgumentException("That command isn't there any more.");
            row.UpdatedAt = DateTimeOffset.UtcNow;
            row.UpdatedBy = owner;
        }
        else
        {
            row = new SentinelCommandDefinition { OwnerUsername = owner, Name = clean, Instructions = text, CreatedBy = owner };
            db.SentinelCommandDefinitions.Add(row);
        }
        row.Name = clean;
        row.Description = about;
        row.Instructions = text;
        row.Areas = string.Join(',', areas.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct());
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task DeleteAsync(string username, Guid id, CancellationToken ct = default)
    {
        var owner = Owner(username);
        await db.SentinelCommandDefinitions.Where(c => c.Id == id && c.OwnerUsername == owner).ExecuteDeleteAsync(ct);
    }

    public static SentinelCommand ToCommand(SentinelCommandDefinition row) =>
        new(row.Name,
            row.Instructions.Contains("{input}", StringComparison.Ordinal) ? $"/{row.Name} <…>" : $"/{row.Name}",
            row.Description.Length > 0 ? row.Description : "Your command",
            row.Areas.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            row.Instructions,
            Custom: true);
}
