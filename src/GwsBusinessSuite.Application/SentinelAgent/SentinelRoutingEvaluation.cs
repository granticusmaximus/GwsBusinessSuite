using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

// AI health's routing check (29-11-26, plan Unit 5): 20 everyday requests, scored two ways. The
// configured model labels each one itself (RunAsync), and SentinelGPT's own router picks the tool
// areas a turn would get (RunRouterAsync). Each check is kept (History), so a model change that
// makes either worse shows.
public static class SentinelRoutingEvaluation
{
    public const int HistoryKept = 30;

    public sealed record Example(string Request, string Expected);
    public sealed record Result(Example Example, string Actual)
    {
        public bool Passed => string.Equals(Example.Expected, Actual, StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<Example> Examples { get; } = Array.AsReadOnly<Example>(
    [
        new("Summarize what outlets are saying about local rail.", "news"),
        new("Show today's world headlines.", "news"),
        new("What stories cover the same event?", "news"),
        new("What is happening in Perry this weekend?", "civic"),
        new("Find the next county commission meeting.", "civic"),
        new("Which bills am I following?", "civic"),
        new("Show my saved articles.", "watch"),
        new("Start tracking mentions of the air base.", "watch"),
        new("Show which stories matched my Media Watch topics.", "watch"),
        new("What cards are overdue?", "boards"),
        new("Find the launch card on my board.", "boards"),
        new("List the backlog column.", "boards"),
        new("Which support tickets are open?", "support"),
        new("Look up the customer's support case.", "support"),
        new("Why are containers restarting?", "operations"),
        new("Find recent sign-in audit outcomes.", "operations"),
        new("List podcast episodes.", "operations"),
        new("What affiliate offers are in the app?", "operations"),
        new("Tell me a joke.", "none"),
        new("Say hello in French.", "none")
    ]);

    // The router's pick for one request: right when it includes the expected area, or picks nothing
    // for a request that needs no tools.
    public sealed record RouterResult(Example Example, IReadOnlyList<string> Picked)
    {
        public bool Passed => Example.Expected == "none"
            ? Picked.Count == 0
            : Picked.Contains(Example.Expected, StringComparer.OrdinalIgnoreCase);
        public string Actual => Picked.Count == 0 ? "none" : string.Join(" + ", Picked);
    }

    // The router as a turn uses it: its embedding model, its area descriptions and its Pick, over
    // every area this server has. Without the 2.5 s budget a live turn gives it, which would score a
    // cold model's slowness instead of its choices.
    public static async Task<IReadOnlyList<RouterResult>> RunRouterAsync(IEnumerable<SentinelAgentArea> areas, IOllamaService ollama, CancellationToken ct)
    {
        var routed = areas.Where(area => !area.Always).DistinctBy(area => area.Name).ToList();
        var vectors = await ollama.EmbedAsync(SentinelAreaRouter.Model,
            [.. Examples.Select(example => example.Request), .. routed.Select(SentinelAreaRouter.Describe)], ct);
        if (vectors.Count != Examples.Count + routed.Count)
            throw new InvalidOperationException("The embedding model returned the wrong number of vectors.");
        var areaVectors = routed.Select((area, index) => (area.Name, vectors[Examples.Count + index])).ToList();
        return Examples.Select((example, index) => new RouterResult(example, SentinelAreaRouter.Pick(vectors[index], areaVectors))).ToList();
    }

    public static async Task RecordAsync(IAppDbContext db, string model, int modelPassed, int? routerPassed, CancellationToken ct)
    {
        db.SentinelRoutingScores.Add(new SentinelRoutingScore { Model = model, ModelPassed = modelPassed, RouterPassed = routerPassed, Total = Examples.Count });
        await db.SaveChangesAsync(ct);
        // DateTimeOffset can't be ordered in SQLite: sorted here.
        var kept = await db.SentinelRoutingScores.AsNoTracking().OrderBy(score => score.Id).Select(score => new { score.Id, score.CreatedAt }).ToListAsync(ct);
        var old = kept.OrderByDescending(score => score.CreatedAt.UtcTicks).Skip(HistoryKept).Select(score => score.Id).ToList();
        if (old.Count > 0) await db.SentinelRoutingScores.Where(score => old.Contains(score.Id)).ExecuteDeleteAsync(ct);
    }

    // The kept checks, newest first.
    public static async Task<IReadOnlyList<SentinelRoutingScore>> HistoryAsync(IAppDbContext db, CancellationToken ct)
    {
        var rows = await db.SentinelRoutingScores.AsNoTracking().OrderBy(score => score.Id).ToListAsync(ct);
        return rows.OrderByDescending(score => score.CreatedAt.UtcTicks).Take(HistoryKept).ToList();
    }

    public static async Task<IReadOnlyList<Result>> RunAsync(IOllamaService model, string modelName, CancellationToken ct)
    {
        const string prompt = """
            Classify each request with exactly one label: news (World News reporting), civic (local events,
            government meetings, legislation), watch (Media Watch monitoring and saved articles),
            boards (Kanban cards), support (tickets), operations (logs, container health, user security,
            podcasts, affiliate), or none. Reply only with the label.
            """;
        var results = new List<Result>(Examples.Count);
        foreach (var example in Examples)
        {
            ct.ThrowIfCancellationRequested();
            var response = await model.ChatAsync(modelName, [new("system", prompt), new("user", example.Request)], [], ct);
            results.Add(new Result(example, response.Content.Trim()));
        }
        return results;
    }
}
