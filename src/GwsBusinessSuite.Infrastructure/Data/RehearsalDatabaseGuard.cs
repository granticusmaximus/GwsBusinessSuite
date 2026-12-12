using System.Data.Common;
using GwsBusinessSuite.Application.SentinelAgent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace GwsBusinessSuite.Infrastructure.Data;

// The rehearsal's two guards (12-12-26, operator plan 6). While SentinelRehearsalRun.Current is set on
// this call path: a save on the copy is recorded row by row; a save, or any statement that writes, on the
// real database is stopped (suppressed, so nothing is written) and listed. Outside a rehearsal both do
// nothing.
public sealed class RehearsalDatabaseGuard : DbCommandInterceptor, ISaveChangesInterceptor
{
    public static readonly RehearsalDatabaseGuard Instance = new();

    private static bool OnCopy(DbContext? context, SentinelRehearsalRun run) =>
        context?.Database.GetConnectionString() is { } connection && connection.Contains(run.CopyPath, StringComparison.Ordinal);

    private static bool OnCopy(DbConnection? connection, SentinelRehearsalRun run) =>
        connection?.DataSource is { } source && source.Contains(run.CopyPath, StringComparison.Ordinal)
        || connection?.ConnectionString?.Contains(run.CopyPath, StringComparison.Ordinal) == true;

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) => Saving(eventData, result);

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(Saving(eventData, result));

    private static InterceptionResult<int> Saving(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (SentinelRehearsalRun.Current is not { } run || eventData.Context is not { } context) return result;
        var entries = context.ChangeTracker.Entries().Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
        if (OnCopy(context, run))
        {
            lock (run.Changes) run.Changes.AddRange(entries.Select(Record));
            return result;
        }
        lock (run.Stopped) run.Stopped.AddRange(entries.Select(entry => $"{entry.State} {entry.Metadata.ClrType.Name}"));
        foreach (var entry in entries) entry.State = EntityState.Unchanged;
        return InterceptionResult<int>.SuppressWithResult(0);
    }

    private static SentinelRehearsalChange Record(EntityEntry entry)
    {
        var key = string.Join(",", entry.Properties.Where(property => property.Metadata.IsPrimaryKey()).Select(property => Convert.ToString(property.CurrentValue)));
        var fields = entry.State switch
        {
            EntityState.Added => entry.Properties.Where(property => property.CurrentValue is not null && !property.Metadata.IsPrimaryKey())
                .Select(property => $"{property.Metadata.Name}: {SentinelRehearsals.Value(property.CurrentValue)}"),
            EntityState.Modified => entry.Properties.Where(property => property.IsModified && !Equals(property.OriginalValue, property.CurrentValue))
                .Select(property => $"{property.Metadata.Name}: {SentinelRehearsals.Value(property.OriginalValue)} -> {SentinelRehearsals.Value(property.CurrentValue)}"),
            _ => entry.Properties.Where(property => property.Metadata.Name is "Title" or "Name" or "FullName" or "Subject")
                .Select(property => $"{property.Metadata.Name}: {SentinelRehearsals.Value(property.OriginalValue)}")
        };
        return new SentinelRehearsalChange(entry.Metadata.ClrType.Name, entry.State switch
        {
            EntityState.Added => "add",
            EntityState.Modified => "change",
            _ => "remove"
        }, key, fields.Where(field => !field.StartsWith("UpdatedAt", StringComparison.Ordinal) && !field.StartsWith("CreatedAt", StringComparison.Ordinal)).ToList());
    }

    // Statements that write without a save (ExecuteUpdate, ExecuteDelete, raw SQL).
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) =>
        Stop(command, eventData) ? InterceptionResult<int>.SuppressWithResult(0) : result;

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Stop(command, eventData) ? InterceptionResult<int>.SuppressWithResult(0) : result);

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        if (Stop(command, eventData)) throw new InvalidOperationException("A rehearsal can't write to the real database.");
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (Stop(command, eventData)) throw new InvalidOperationException("A rehearsal can't write to the real database.");
        return ValueTask.FromResult(result);
    }

    private static bool Stop(DbCommand command, CommandEventData eventData)
    {
        if (SentinelRehearsalRun.Current is not { } run || !Writes(command.CommandText)) return false;
        if (OnCopy(command.Connection, run) || OnCopy(eventData.Context, run))
        {
            if (command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                || command.CommandText.TrimStart().StartsWith("DELETE", StringComparison.OrdinalIgnoreCase))
                lock (run.Changes) run.Changes.Add(new SentinelRehearsalChange("statement", "bulk", string.Empty, [Short(command.CommandText)]));
            return false;
        }
        lock (run.Stopped) run.Stopped.Add(Short(command.CommandText));
        return true;
    }

    // INSERT, UPDATE, DELETE, REPLACE and schema changes; SELECT and PRAGMA reads pass.
    public static bool Writes(string sql)
    {
        var text = sql.TrimStart();
        foreach (var verb in new[] { "INSERT", "UPDATE", "DELETE", "REPLACE", "CREATE", "DROP", "ALTER" })
            if (text.StartsWith(verb, StringComparison.OrdinalIgnoreCase)) return true;
        // EF's batched saves start with a SAVEPOINT or contain writes after a SELECT changes().
        return text.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) || text.Contains("UPDATE \"", StringComparison.OrdinalIgnoreCase)
            || text.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase);
    }

    private static string Short(string sql)
    {
        var line = sql.Replace('\n', ' ').Trim();
        return line.Length <= 120 ? line : line[..119] + "…";
    }
}
