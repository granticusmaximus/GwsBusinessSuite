using FluentAssertions;
using GwsBusinessSuite.OllamaKit;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.Tests;

// The model scorecard (29-11-26, plan sentinelgpt-model-intelligence unit 2).
public sealed class ModelScorecardTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 21, 40, 0, TimeSpan.FromHours(-5));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gws-scorecard-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly OllamaModelInfo Gemma = new("gemma4:latest", "8B", ["completion", "vision", "tools", "thinking"], 9_608_000_000);

    // A model that gets every task right, as Ollama would answer it.
    private static readonly Dictionary<string, (string Text, string? Tool, string? Arguments)> Right = new()
    {
        ["app-todo"] = ("", "add_todo_items", """{"list":"Groceries","items":["milk","eggs"]}"""),
        ["app-contact"] = ("", "find_contact", """{"name":"Dana Whitfield"}"""),
        ["app-calendar"] = ("", "create_calendar_event", """{"title":"Dentist","date":"03-12-26","time":"09:30"}"""),
        ["app-search"] = ("", "search_app", """{"query":"roof quote"}"""),
        ["app-no-tool-fact"] = ("Paris.", null, null),
        ["app-no-tool-thanks"] = ("You're welcome!", null, null),
        ["answer-bullets"] = ("- Red\n- Blue\n- Yellow", null, null),
        ["answer-word"] = ("Ready.", null, null),
        ["answer-date"] = ("05-03-26", null, null),
        ["answer-one-word"] = ("Blue", null, null),
        ["answer-json"] = ("```json\n{\"name\": \"Ann\", \"age\": 34}\n```", null, null),
        ["answer-summary"] = ("The council approved the new budget after debating road repairs.", null, null),
        ["code-csharp"] = ("11", null, null),
        ["code-fix"] = ("`int total = a + b;`", null, null),
        ["code-python"] = ("5", null, null),
        ["code-http"] = ("404", null, null),
        ["code-js"] = ("\"2,4,6\"", null, null),
        ["code-sql"] = ("DISTINCT", null, null),
        ["reason-pens"] = ("$8", null, null),
        ["reason-days"] = ("Thursday", null, null),
        ["reason-multiply"] = ("391", null, null),
        ["reason-youngest"] = ("Cy", null, null),
        ["reason-train"] = ("17:15", null, null),
        ["reason-letters"] = ("3", null, null),
        ["vision-number"] = ("742", null, null),
        ["vision-colour"] = ("Red", null, null)
    };

    private static OllamaChatResult Reply(string text, string? tool = null, string? arguments = null) =>
        new(text, tool is null ? [] : [new OllamaToolCall(tool, arguments!)], new OllamaChatMessage("assistant", text), "",
            new OllamaTiming(40, 1_000_000_000, 2_500_000_000));

    private static ScoreTask TaskFor(IReadOnlyList<OllamaChatMessage> messages) =>
        ModelScorecard.Tasks.Single(task => task.Prompt == messages[^1].Content);

    [Fact]
    public async Task AModelThatGetsEverythingRight_ShouldScoreFull_WithToolsOnlyForAppActions_AndThePictureOnlyForPictures()
    {
        var thinkingRuns = 0;
        ScoreChat chat = (messages, tools, think, _) =>
        {
            var task = TaskFor(messages);
            tools.Should().HaveCount(task.Job == ModelJob.AppAction ? ModelScorecard.Tools.Count : 0);
            messages[^1].Images.Should().BeEquivalentTo(task.NeedsPicture ? ["cGljdHVyZQ=="] : null);
            if (think) thinkingRuns++;
            var (text, tool, arguments) = Right[task.Id];
            return Task.FromResult(Reply(text, tool, arguments));
        };

        var score = await ModelScorecard.RunAsync(Gemma, chat, "cGljdHVyZQ==", null, Now, null, default);

        score.Jobs.Select(job => job.Job).Should().Equal(ModelJob.AppAction, ModelJob.Answer, ModelJob.Code, ModelJob.Reasoning, ModelJob.Vision);
        score.Jobs.Should().OnlyContain(job => job.Passed == job.Total);
        score.For(ModelJob.Reasoning)!.PassedThinking.Should().Be(6, "a thinking model is scored with thinking on too");
        thinkingRuns.Should().Be(6, "only reasoning is run again with thinking");
        score.TokensPerSecond.Should().BeApproximately(40, 0.01);
        score.LoadSeconds.Should().BeApproximately(2.5, 0.01);
        score.SizeBytes.Should().Be(9_608_000_000);
        score.Summary.Should().Be("App actions 6/6  ·  Answers 6/6  ·  Code 6/6  ·  Reasoning 6/6 (thinking 6/6)  ·  Pictures 2/2  ·  40 tokens/s");
    }

    [Fact]
    public async Task Scores_ShouldOnlyCoverWhatTheModelCanDo_AndMarkADrop()
    {
        ModelScorecard.JobsFor(new OllamaModelInfo("embeddinggemma:latest", null, ["embedding"])).Should().BeEmpty();
        var phi = new OllamaModelInfo("phi4:latest", "14.7B", ["completion"]);
        ModelScorecard.JobsFor(phi).Should().Equal(ModelJob.Answer, ModelJob.Code, ModelJob.Reasoning);

        // A weaker model: wrong on every code task and on half the reasoning; refuses one answer.
        ScoreChat weak = (messages, _, _, _) =>
        {
            var task = TaskFor(messages);
            if (task.Id == "answer-json") throw new InvalidOperationException("Ollama returned HTTP 500");
            var wrong = task.Job == ModelJob.Code || task.Id is "reason-pens" or "reason-train" or "reason-letters";
            return Task.FromResult(Reply(wrong ? "I'm not sure." : Right[task.Id].Text));
        };
        var previous = new ModelScore("phi4:latest", Now.AddDays(-1),
            [new(ModelJob.Answer, 6, 6), new(ModelJob.Code, 5, 6), new(ModelJob.Reasoning, 4, 6)], 20, 1, null);

        var score = await ModelScorecard.RunAsync(phi, weak, "cGljdHVyZQ==", previous, Now, null, default);

        score.Jobs.Select(job => (job.Job, job.Passed)).Should().Equal((ModelJob.Answer, 5), (ModelJob.Code, 0), (ModelJob.Reasoning, 3));
        score.For(ModelJob.Reasoning)!.PassedThinking.Should().BeNull("phi4 can't think");
        score.Dropped.Should().Equal([ModelJob.Code], "5 to 0 is a drop; 6 to 5 and 4 to 3 aren't");
        score.Summary.Should().Contain("Code 0/6 (lower than last time)");
    }

    [Fact]
    public async Task OllamaNotAnswering_ShouldStopTheRun_NotScoreZero()
    {
        ScoreChat down = (_, _, _, _) => throw new HttpRequestException("Connection refused");

        await FluentActions.Awaiting(() => ModelScorecard.RunAsync(Gemma, down, null, null, Now, null, default))
            .Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task WithoutAPicture_ShouldLeaveOutPictureTasks()
    {
        ScoreChat chat = (messages, _, _, _) => Task.FromResult(Reply(Right[TaskFor(messages).Id].Text, Right[TaskFor(messages).Id].Tool,
            Right[TaskFor(messages).Id].Arguments));

        var score = await ModelScorecard.RunAsync(Gemma, chat, null, null, Now, null, default);

        score.For(ModelJob.Vision).Should().BeNull("there was no test picture to show it");
    }

    [Fact]
    public void Store_ShouldKeepOneScorecardPerModel()
    {
        var store = new ModelScoreStore(Path.Combine(_root, "model-scores.json"));
        store.Load().Should().BeEmpty();

        store.Save(new ModelScore("gemma4:latest", Now, [new(ModelJob.Answer, 5, 6)], 38, 2, 9_608_000_000));
        store.Save(new ModelScore("phi4:latest", Now, [new(ModelJob.Code, 4, 6)], 20, 1, null));
        store.Save(new ModelScore("GEMMA4:latest", Now.AddHours(1), [new(ModelJob.Answer, 6, 6) { PassedThinking = 6 }], 40, 2, null)
            { Dropped = [ModelJob.Code] });

        var scores = new ModelScoreStore(Path.Combine(_root, "model-scores.json")).Load();
        scores.Should().HaveCount(2);
        scores["gemma4:latest"].Jobs.Single().Should().Be(new ModelJobScore(ModelJob.Answer, 6, 6) { PassedThinking = 6 });
        scores["gemma4:latest"].Dropped.Should().Equal(ModelJob.Code);
    }
}
