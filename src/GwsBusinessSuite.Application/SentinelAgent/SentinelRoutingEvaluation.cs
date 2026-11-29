using GwsBusinessSuite.Application.Abstractions;

namespace GwsBusinessSuite.Application.SentinelAgent;

public static class SentinelRoutingEvaluation
{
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
