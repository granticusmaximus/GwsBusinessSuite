using System.Collections.Concurrent;

namespace GwsBusinessSuite.Application.Abstractions;

// Background AI work that failed waits before it's tried again (06-12-26). Every Civic Watch sweep
// retried every bill whose overview had timed out, so one Georgia bill was tried 2,152 times in three
// days, and the retries were most of the AI droplet's load. After a failure an item waits 30 minutes,
// then 1, 2, 4... hours, at most a day; a success clears it. Per process, in memory: a restart simply
// tries everything once more. Someone asking for one ("Generate overview now") isn't held back.
public sealed class AiRetryBackoff(TimeProvider? time = null)
{
    public static readonly TimeSpan First = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan Longest = TimeSpan.FromDays(1);
    private const int MaxTracked = 20_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, (int Failures, DateTimeOffset Until)> _failed = new(StringComparer.Ordinal);

    public bool IsDue(string key) => !_failed.TryGetValue(key, out var entry) || _time.GetUtcNow() >= entry.Until;

    public TimeSpan Failed(string key)
    {
        if (_failed.Count > MaxTracked) _failed.Clear();
        var failures = _failed.TryGetValue(key, out var entry) ? entry.Failures + 1 : 1;
        var wait = TimeSpan.FromTicks(Math.Min(Longest.Ticks, First.Ticks * (1L << Math.Min(failures - 1, 10))));
        _failed[key] = (failures, _time.GetUtcNow() + wait);
        return wait;
    }

    public void Succeeded(string key) => _failed.TryRemove(key, out _);
}
