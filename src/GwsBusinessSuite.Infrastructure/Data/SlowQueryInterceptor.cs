using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Data;

// Logs database commands that take 500 ms or more (10-12-26). SQLite runs EF's "async" queries
// synchronously, so on a Blazor page a slow query freezes that page until it finishes; until now
// nothing recorded which ones were slow. A reader is timed from execution until it's disposed, so
// the time spent reading its rows counts. The log carries the SQL text (EF writes parameters as
// placeholders, never their values), once per query shape every 10 minutes, so a slow query on a
// busy page shows up in /admin/logs without flooding it.
public sealed class SlowQueryInterceptor(ILogger<SlowQueryInterceptor> logger, TimeProvider timeProvider) : DbCommandInterceptor
{
    public static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10);
    private const int MaxSqlLength = 600;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastLogged = new(StringComparer.Ordinal);

    public override InterceptionResult DataReaderDisposing(DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        Report(command.CommandText, eventData.Duration, eventData.ReadCount);
        return result;
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Report(command.CommandText, eventData.Duration, rows: null);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Report(command.CommandText, eventData.Duration, rows: null);
        return ValueTask.FromResult(result);
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Report(command.CommandText, eventData.Duration, rows: null);
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        Report(command.CommandText, eventData.Duration, rows: null);
        return ValueTask.FromResult(result);
    }

    internal void Report(string sql, TimeSpan duration, int? rows)
    {
        if (duration < Threshold) return;
        var now = timeProvider.GetUtcNow();
        var shape = sql.Length > MaxSqlLength ? sql[..MaxSqlLength] + "..." : sql;
        if (_lastLogged.TryGetValue(shape, out var last) && now - last < RepeatAfter) return;
        _lastLogged[shape] = now;
        if (_lastLogged.Count > 500) _lastLogged.Clear();
        logger.LogWarning("Slow database query: {DurationMs:0} ms, {Rows} rows. {Sql}",
            duration.TotalMilliseconds, rows?.ToString() ?? "n/a", shape);
    }
}
