using FluentAssertions;
using GwsBusinessSuite.OllamaKit;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.Tests;

// Auto: the best model on this Mac for each prompt (29-11-26, plan sentinelgpt-model-intelligence unit 3).
public sealed class ModelAutoTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 8, 30, 0, TimeSpan.FromHours(-5));
    private static readonly long Budget = 36L * 1024 * 1024 * 1024 - ModelAuto.ReservedForMacBytes;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gws-auto-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly OllamaModelInfo[] Installed =
    [
        new("sentinelgpt:latest", "8B", ["completion", "vision", "tools", "thinking"], 9_600_000_000),
        new("qwen2.5-coder:latest", "7.6B", ["completion", "tools"], 4_700_000_000),
        new("llama3.2:latest", "3.2B", ["completion", "tools"], 2_000_000_000),
        new("phi4:latest", "14.7B", ["completion"], 9_100_000_000),
        new("deepseek-r1:70b", "70B", ["completion", "tools", "thinking"], 42_000_000_000),
        new("granite3.3:8b", "8.2B", ["completion", "tools"], 4_900_000_000)
    ];

    private static ModelScore Score(string model, int app, int answer, int code, int reasoning, int? thinking = null, int? vision = null, double speed = 30)
    {
        List<ModelJobScore> jobs = [new(ModelJob.AppAction, app, 6), new(ModelJob.Answer, answer, 6), new(ModelJob.Code, code, 6),
            new(ModelJob.Reasoning, reasoning, 6) { PassedThinking = thinking }];
        if (vision is { } v) jobs.Add(new(ModelJob.Vision, v, 2));
        return new ModelScore(model, Now, jobs, speed, 1, null);
    }

    private static readonly Dictionary<string, ModelScore> Scores = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sentinelgpt:latest"] = Score("sentinelgpt:latest", 6, 6, 4, 3, thinking: 6, vision: 2, speed: 35),
        ["qwen2.5-coder:latest"] = Score("qwen2.5-coder:latest", 5, 5, 6, 3, speed: 50),
        ["llama3.2:latest"] = Score("llama3.2:latest", 3, 5, 2, 2, speed: 110),
        ["phi4:latest"] = Score("phi4:latest", 0, 6, 6, 6),
        ["deepseek-r1:70b"] = Score("deepseek-r1:70b", 6, 6, 6, 6, thinking: 6, speed: 4)
        // granite3.3 isn't scored yet.
    };

    [Theory]
    [InlineData("What's in this picture?", true, false, false, PromptKind.Vision)]
    [InlineData("/brief", false, false, true, PromptKind.AppAction)]
    [InlineData("Why does this throw a null reference in ChatEditorHandler.cs?", false, false, false, PromptKind.Code)]
    [InlineData("Look at the folder and tidy the README", false, true, false, PromptKind.Code)]
    [InlineData("Should I take the Macon job or the Perry one? Compare them.", false, false, false, PromptKind.Reasoning)]
    [InlineData("What is 17 x 23?", false, false, false, PromptKind.Reasoning)]
    [InlineData("Move the launch card to Done on my board", false, false, false, PromptKind.AppAction)]
    [InlineData("Add eggs to my shopping list", false, false, false, PromptKind.AppAction)]
    [InlineData("Hello there!", false, false, false, PromptKind.Quick)]
    [InlineData("Tell me something interesting about the history of the Ocmulgee mounds near Macon", false, false, false, PromptKind.General)]
    public void Classify_ShouldReadWhatKindOfJobAPromptIs(string prompt, bool pictures, bool folder, bool command, PromptKind expected) =>
        ModelAuto.Classify(new PromptSignals(prompt, pictures, folder, command)).Should().Be(expected);

    [Fact]
    public void Choose_ShouldTakeTheBestScoredModelThatCanDoTheJob_AndFitsInMemory()
    {
        // Code: qwen2.5-coder (6/6) over sentinelgpt (4/6); phi4 can't use tools; deepseek-r1:70b is too big.
        var code = ModelAuto.Choose(PromptKind.Code, Installed, Scores, [], Budget)!;
        code.Model.Should().Be("qwen2.5-coder:latest");
        code.Reason.Should().Be("chosen for code (6/6; sentinelgpt 4/6)");

        ModelAuto.Choose(PromptKind.Vision, Installed, Scores, [], Budget)!.Model.Should().Be("sentinelgpt:latest", "the only vision model");
        ModelAuto.Choose(PromptKind.Reasoning, Installed, Scores, [], Budget)!.Model.Should().Be("sentinelgpt:latest",
            "6/6 with thinking beats 3/6 without");
        ModelAuto.Choose(PromptKind.Reasoning, Installed, Scores, [], long.MaxValue)!.Model.Should().Be("sentinelgpt:latest",
            "with room for the 70b it ties at 6/6, and the faster model wins a tie");
        ModelAuto.Choose(PromptKind.Reasoning, Installed, Scores, [], long.MaxValue, exclude: ["sentinelgpt:latest"])!.Model.Should().Be("deepseek-r1:70b");
        ModelAuto.Choose(PromptKind.Reasoning, Installed, Scores, [], Budget, exclude: ["sentinelgpt:latest"])!.Model.Should().Be("qwen2.5-coder:latest",
            "42 GB doesn't fit in 26 GB, so the 70b is never loaded on this Mac");
        ModelAuto.Choose(PromptKind.Code, Installed, Scores, [], Budget, requireTools: false)!.Model.Should().BeOneOf("qwen2.5-coder:latest", "phi4:latest");
        ModelAuto.Choose(PromptKind.Code, Installed, new Dictionary<string, ModelScore>(), [], Budget).Should().BeNull("nothing scored yet");
    }

    [Fact]
    public void Choose_ShouldStayOnTheLoadedModel_UnlessAnotherIsClearlyBetter()
    {
        // sentinelgpt is loaded: 4/6 for code against qwen's 6/6 is a 2-point gap, so it switches.
        ModelAuto.Choose(PromptKind.Code, Installed, Scores, ["sentinelgpt:latest"], Budget)!.Model.Should().Be("qwen2.5-coder:latest");

        // For app work qwen (5/6) is within a point of sentinelgpt (6/6): stay on the loaded qwen.
        var kept = ModelAuto.Choose(PromptKind.AppAction, Installed, Scores, ["qwen2.5-coder:latest"], Budget)!;
        kept.Model.Should().Be("qwen2.5-coder:latest");
        kept.Reason.Should().StartWith("kept qwen2.5-coder for app work: already loaded");
    }

    [Fact]
    public void Choose_ShouldPickTheFastestGoodModel_ForAQuickAnswer()
    {
        ModelAuto.Choose(PromptKind.Quick, Installed, Scores, [], Budget)!.Model.Should().Be("llama3.2:latest", "5/6 at 110 tokens/s");
        ModelAuto.Choose(PromptKind.Quick, Installed, Scores, ["sentinelgpt:latest"], Budget)!.Model.Should().Be("sentinelgpt:latest",
            "a loaded model that answers well beats loading a faster one");
    }

    [Fact]
    public void Thinking_ShouldGoOnForReasoning_OnlyWhereTheScorecardShowsItPays()
    {
        // sentinelgpt: reasoning 3/6 without thinking, 6/6 with it.
        var reasoning = ModelAuto.Choose(PromptKind.Reasoning, Installed, Scores, [], Budget)!;
        reasoning.Model.Should().Be("sentinelgpt:latest");
        reasoning.Think.Should().BeTrue();
        reasoning.Reason.Should().EndWith("thinking on (6/6 with it, 3/6 without)");

        ModelAuto.Choose(PromptKind.Code, Installed, Scores, ["sentinelgpt:latest"], Budget)!.Think.Should().BeFalse("only reasoning thinks");
        var qwenOnly = ModelAuto.Choose(PromptKind.Reasoning, Installed, Scores, [], Budget, exclude: ["sentinelgpt:latest"])!;
        qwenOnly.Model.Should().Be("qwen2.5-coder:latest");
        qwenOnly.Think.Should().BeFalse("qwen wasn't scored with thinking");
        ModelAuto.ThinkingPays(Score("same", 6, 6, 6, 5, thinking: 5), ModelJob.Reasoning).Should().BeNull("no better with it, so not worth the wait");
    }

    [Fact]
    public void RetriesAndTryAnotherModel_ShouldMoveAutoOff()
    {
        var feedback = new ModelFeedbackStore(Path.Combine(_root, "feedback.json"));
        for (var i = 0; i < 4; i++) feedback.Record("sentinelgpt:latest", ModelJob.AppAction, Now.AddDays(-i));
        feedback.Record("sentinelgpt:latest", ModelJob.AppAction, Now.AddDays(-40));

        var penalties = new ModelFeedbackStore(Path.Combine(_root, "feedback.json")).Penalties(Now);
        penalties[ModelAuto.PenaltyKey("sentinelgpt:latest", ModelJob.AppAction)].Should().Be(2, "half a point each, at most 2, the last 30 days only");
        ModelAuto.Choose(PromptKind.AppAction, Installed, Scores, [], Budget)!.Model.Should().Be("sentinelgpt:latest");
        ModelAuto.Choose(PromptKind.AppAction, Installed, Scores, [], Budget, penalties: penalties)!.Model.Should().Be("qwen2.5-coder:latest",
            "retried sentinelgpt now counts 4/6 for app work against qwen's 5/6");

        ModelAuto.Choose(PromptKind.Code, Installed, Scores, [], Budget, exclude: ["qwen2.5-coder:latest"])!.Model.Should().Be("sentinelgpt:latest",
            "Try another model leaves out the one that answered");
    }
}
