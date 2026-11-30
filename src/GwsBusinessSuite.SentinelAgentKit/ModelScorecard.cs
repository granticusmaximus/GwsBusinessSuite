using System.Text.Json;
using GwsBusinessSuite.OllamaKit;

namespace GwsBusinessSuite.SentinelAgentKit;

// One scorecard task: a prompt with one checkable answer and no side effects (its tools are fakes).
public sealed record ScoreTask(string Id, ModelJob Job, string Prompt, Func<OllamaChatResult, bool> Passes,
    bool UsesTools = false, bool NeedsPicture = false);

// Asks the model under test: messages, the tools to offer (empty for none), thinking on or off.
public delegate Task<OllamaChatResult> ScoreChat(IReadOnlyList<OllamaChatMessage> messages, IReadOnlyList<OllamaToolDefinition> tools,
    bool think, CancellationToken cancellationToken);

// The model scorecard (29-11-26): "best" measured on this Mac, not guessed from names. Six small tasks
// per job, each with one checkable answer, run against one installed model at a time.
public static class ModelScorecard
{
    // What the test picture (drawn by the app) shows: this number in black, and a red circle.
    public const string PictureNumber = "742";

    private const string System =
        "You are being tested. Follow the instructions exactly and reply with nothing more than they ask for.";

    public static string Describe(ModelJob job) => ModelJobs.Describe(job);

    // Fakes shaped like SentinelGPT's own tools. Nothing runs: the check reads the call the model made.
    public static IReadOnlyList<OllamaToolDefinition> Tools { get; } =
    [
        new("add_todo_items", "Add items to one of the person's to-do lists.",
            """{"type":"object","properties":{"list":{"type":"string","description":"The list's name"},"items":{"type":"array","items":{"type":"string"}}},"required":["list","items"]}"""),
        new("find_contact", "Look up a contact in the CRM by name.",
            """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}"""),
        new("create_calendar_event", "Put an event on the person's calendar.",
            """{"type":"object","properties":{"title":{"type":"string"},"date":{"type":"string","description":"dd-MM-yy"},"time":{"type":"string","description":"HH:mm"}},"required":["title","date"]}"""),
        new("search_app", "Search the person's pages, contacts, deals, cards and tickets.",
            """{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}""")
    ];

    public static IReadOnlyList<ScoreTask> Tasks { get; } =
    [
        // App actions: the right tool with the right arguments, and no tool when none is needed.
        new("app-todo", ModelJob.AppAction, "Add milk and eggs to my Groceries list.",
            r => Called(r, "add_todo_items", a => Text(a, "list").Contains("grocer") && Text(a, "items").Contains("milk") && Text(a, "items").Contains("egg")),
            UsesTools: true),
        new("app-contact", ModelJob.AppAction, "What's the phone number for Dana Whitfield?",
            r => Called(r, "find_contact", a => Text(a, "name").Contains("dana")), UsesTools: true),
        new("app-calendar", ModelJob.AppAction, "Put Dentist on my calendar for 03-12-26 at 09:30.",
            r => Called(r, "create_calendar_event", a => Text(a, "title").Contains("dentist") && Text(a, "date").Length > 0), UsesTools: true),
        new("app-search", ModelJob.AppAction, "Search the app for the roof quote.",
            r => Called(r, "search_app", a => Text(a, "query").Contains("roof")), UsesTools: true),
        new("app-no-tool-fact", ModelJob.AppAction, "What is the capital of France?",
            r => r.ToolCalls.Count == 0 && Clean(r.Content).Contains("paris"), UsesTools: true),
        new("app-no-tool-thanks", ModelJob.AppAction, "Thanks, that's all for now.",
            r => r.ToolCalls.Count == 0, UsesTools: true),

        // Answers: instructions with a checkable shape.
        new("answer-bullets", ModelJob.Answer, "List three primary colours as a bulleted list, and nothing else.",
            r => Lines(r.Content) is { Count: 3 } lines && lines.TrueForAll(line => line[0] is '-' or '*' or '•' || char.IsDigit(line[0]))),
        new("answer-word", ModelJob.Answer, "Reply with only the word: ready", r => Clean(r.Content) == "ready"),
        new("answer-date", ModelJob.Answer, "Write the date 5 March 2026 in the format dd-MM-yy. Reply with only the date.",
            r => Clean(r.Content) == "05-03-26"),
        new("answer-one-word", ModelJob.Answer, "In one word, what colour is a clear daytime sky?",
            r => Clean(r.Content).Contains("blue") && Words(r.Content) <= 2),
        new("answer-json", ModelJob.Answer, "Give a JSON object with the keys name and age for Ann, aged 34. Reply with only the JSON.",
            r => Json(r.Content) is { } json && Text(json, "name") == "ann" && json.TryGetProperty("age", out var age) && age.ToString() == "34"),
        new("answer-summary", ModelJob.Answer,
            "Summarize in one sentence of under 20 words: The council approved the new budget on Tuesday after a long debate about road repairs.",
            r => Words(r.Content) < 20 && Clean(r.Content).Contains("budget")),

        // Code.
        new("code-csharp", ModelJob.Code, "What does this C# line print? Console.WriteLine(3 + 4 * 2); Reply with only the output.",
            r => Clean(r.Content) == "11"),
        new("code-fix", ModelJob.Code, "This C# line should add a and b: int total = a - b; Reply with only the corrected line.",
            r => Clean(r.Content).Replace(" ", "", StringComparison.Ordinal).Contains("a+b")),
        new("code-python", ModelJob.Code, "In Python, what does len(\"hello\") return? Reply with only the value.", r => Clean(r.Content) == "5"),
        new("code-http", ModelJob.Code, "What HTTP status code means Not Found? Reply with only the number.", r => Clean(r.Content) == "404"),
        new("code-js", ModelJob.Code, "What does this JavaScript evaluate to? [1, 2, 3].map(x => x * 2).join(\",\") Reply with only the value.",
            r => Clean(r.Content) == "2,4,6"),
        new("code-sql", ModelJob.Code, "In SQL, which keyword removes duplicate rows from a SELECT's results? Reply with only the keyword.",
            r => Clean(r.Content) == "distinct"),

        // Reasoning (also run with thinking on, for models that can think).
        new("reason-pens", ModelJob.Reasoning, "Pens cost $2 for 3. How many dollars do 12 pens cost? Reply with only the number.",
            r => Clean(r.Content).TrimStart('$') is "8" or "8.00"),
        new("reason-days", ModelJob.Reasoning, "Today is Monday. What day of the week is it in 10 days? Reply with one word.",
            r => Clean(r.Content) == "thursday"),
        new("reason-multiply", ModelJob.Reasoning, "What is 17 × 23? Reply with only the number.", r => Clean(r.Content) == "391"),
        new("reason-youngest", ModelJob.Reasoning, "Ann is older than Ben, and Ben is older than Cy. Who is the youngest? Reply with one name.",
            r => Clean(r.Content) == "cy"),
        new("reason-train", ModelJob.Reasoning,
            "A train leaves at 14:40 and the trip takes 2 hours 35 minutes. What time does it arrive? Reply with only the time as HH:mm.",
            r => Clean(r.Content) == "17:15"),
        new("reason-letters", ModelJob.Reasoning, "How many times does the letter r appear in the word strawberry? Reply with only the number.",
            r => Clean(r.Content) == "3"),

        // Pictures (vision models only): the app's test picture.
        new("vision-number", ModelJob.Vision, "What number is written in this picture? Reply with only the number.",
            r => Clean(r.Content) == PictureNumber, NeedsPicture: true),
        new("vision-colour", ModelJob.Vision, "What colour is the circle in this picture? Reply with one word.",
            r => Clean(r.Content) == "red", NeedsPicture: true)
    ];

    // The jobs a model can be scored on, from what Ollama says it can do.
    public static IReadOnlyList<ModelJob> JobsFor(OllamaModelInfo model)
    {
        if (!model.SupportsChat) return [];
        var jobs = new List<ModelJob>();
        if (model.SupportsTools) jobs.Add(ModelJob.AppAction);
        jobs.AddRange([ModelJob.Answer, ModelJob.Code, ModelJob.Reasoning]);
        if (model.SupportsVision) jobs.Add(ModelJob.Vision);
        return jobs;
    }

    // Scores one model. A task Ollama refuses (an HTTP error answer) counts as failed; Ollama not
    // answering at all (HttpRequestException) stops the run, so a dead connection never scores zero.
    public static async Task<ModelScore> RunAsync(OllamaModelInfo model, ScoreChat chat, string? pictureBase64, ModelScore? previous,
        DateTimeOffset now, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var scores = new List<ModelJobScore>();
        long evalCount = 0, evalNs = 0;
        double? loadSeconds = null;
        var asked = 0;
        foreach (var job in JobsFor(model))
        {
            var tasks = Tasks.Where(task => task.Job == job && (!task.NeedsPicture || pictureBase64 is not null)).ToList();
            if (tasks.Count == 0) continue;
            var passed = await PassedAsync(tasks, think: false);
            int? thinking = job == ModelJob.Reasoning && model.SupportsThinking ? await PassedAsync(tasks, think: true) : null;
            scores.Add(new ModelJobScore(job, passed, tasks.Count) { PassedThinking = thinking });
        }

        var dropped = previous is null
            ? []
            : scores.Where(score => previous.For(score.Job) is { } before && before.Passed - score.Passed >= 2).Select(score => score.Job).ToList();
        return new ModelScore(model.Name, now, scores, evalNs > 0 ? evalCount / (evalNs / 1e9) : null, loadSeconds, model.SizeBytes)
        {
            Dropped = dropped
        };

        async Task<int> PassedAsync(IReadOnlyList<ScoreTask> tasks, bool think)
        {
            var count = 0;
            foreach (var task in tasks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report($"Scoring {model.Name}: {Describe(task.Job).ToLowerInvariant()}{(think ? " with thinking" : "")} ({++asked})");
                try
                {
                    var result = await chat(Messages(task, pictureBase64), task.UsesTools ? Tools : [], think, cancellationToken);
                    if (result.Timing is { } timing)
                    {
                        loadSeconds = Math.Max(loadSeconds ?? 0, timing.LoadSeconds);
                        if (!think)
                        {
                            evalCount += timing.EvalCount;
                            evalNs += timing.EvalDurationNs;
                        }
                    }
                    if (task.Passes(result)) count++;
                }
                catch (InvalidOperationException)
                {
                    // Ollama answered with an error for this task: a fail, not a crash.
                }
            }
            return count;
        }
    }

    public static IReadOnlyList<OllamaChatMessage> Messages(ScoreTask task, string? pictureBase64) =>
    [
        new("system", System),
        new("user", task.Prompt) { Images = task.NeedsPicture && pictureBase64 is not null ? [pictureBase64] : null }
    ];

    // ---- Checks ----

    // Lower case, without surrounding quotes, code marks, spaces or a full stop.
    public static string Clean(string text) =>
        text.Trim().Trim('`', '"', '\'', '.', ' ', '\n', '\r', '*').ToLowerInvariant();

    private static int Words(string text) => text.Split((char[])[' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();

    private static bool Called(OllamaChatResult result, string tool, Func<JsonElement, bool> arguments) =>
        result.ToolCalls.Any(call => call.Name == tool && Json(call.ArgumentsJson) is { } json && arguments(json));

    // A property as lower-case text (an array's items joined), or "" when it's missing.
    private static string Text(JsonElement json, string property) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(property, out var value)
            ? (value.ValueKind == JsonValueKind.Array
                ? string.Join(' ', value.EnumerateArray().Select(item => item.ToString()))
                : value.ToString()).ToLowerInvariant()
            : string.Empty;

    // JSON from a reply, allowing a ```json fence around it.
    private static JsonElement? Json(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var start = trimmed.IndexOf('\n');
            var end = trimmed.LastIndexOf("```", StringComparison.Ordinal);
            if (start > 0 && end > start) trimmed = trimmed[(start + 1)..end].Trim();
        }
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

// This Mac's scorecards, one per model, in the app's data folder (the scores are this Mac's own).
public sealed class ModelScoreStore(string path)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public IReadOnlyDictionary<string, ModelScore> Load()
    {
        try
        {
            if (!File.Exists(path)) return new Dictionary<string, ModelScore>(StringComparer.OrdinalIgnoreCase);
            var scores = JsonSerializer.Deserialize<List<ModelScore>>(File.ReadAllText(path), Options) ?? [];
            return scores.ToDictionary(score => score.Model, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new Dictionary<string, ModelScore>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Save(ModelScore score)
    {
        var all = Load().Values.Where(existing => !string.Equals(existing.Model, score.Model, StringComparison.OrdinalIgnoreCase)).Append(score)
            .OrderBy(existing => existing.Model, StringComparer.OrdinalIgnoreCase).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(all, Options));
        File.Move(temporary, path, overwrite: true);
    }
}
