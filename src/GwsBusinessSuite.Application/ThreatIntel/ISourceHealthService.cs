namespace GwsBusinessSuite.Application.ThreatIntel;

// Source health (04-12-26, after osint-terminal): whether each key-less source Threat Intelligence
// uses answers right now, and how fast, so a missing result can be told from an outage.
public interface ISourceHealthService
{
    Task<IReadOnlyList<SourceHealth>> CheckAsync(CancellationToken cancellationToken = default);
}

public sealed record SourceHealth(string Name, string Used, bool Up, int? Milliseconds, string? Problem);
