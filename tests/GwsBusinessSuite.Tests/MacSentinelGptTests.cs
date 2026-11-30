using FluentAssertions;
using GwsBusinessSuite.OllamaKit;
using GwsBusinessSuite.SentinelAgentKit;

namespace GwsBusinessSuite.Tests;

// The Mac app's SentinelGPT tab redesign (29-11-26, approved by Grant): the pieces it draws with.
public sealed class MacSentinelGptTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 9, 30, 0, TimeSpan.FromHours(-5));
    private readonly string _root = Path.Combine(Path.GetTempPath(), "gws-mac-sentinelgpt-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void ChatList_ShouldPutPinnedFirst_ThenTodayYesterdayAndEarlier_AndSearchWhatWasSaid()
    {
        ChatHistory.Entry Chat(string title, DateTimeOffset at, bool pinned = false, params string[] texts) =>
            new(title, title, at, texts.Length, pinned, texts);
        var chats = new[]
        {
            Chat("Stand-up notes", Now.AddDays(-17), pinned: true),
            Chat("Watching Robins AFB", Now.AddMinutes(-16), texts: "Started watching Robins AFB in Media Watch"),
            Chat("Events this weekend", Now.AddHours(-1.5)),
            Chat("Reply to the county clerk", Now.AddHours(-17)),
            Chat("Overwatch radar layers", Now.AddDays(-8), texts: "Base traffic over Robins each morning")
        };

        var groups = ChatHistory.Arrange(chats, null, Now);
        groups.Select(g => g.Name).Should().Equal(ChatHistory.Pinned, ChatHistory.Today, ChatHistory.Yesterday, ChatHistory.Earlier);
        groups[1].Entries.Select(e => e.Title).Should().Equal("Watching Robins AFB", "Events this weekend");
        groups[2].Entries.Single().Title.Should().Be("Reply to the county clerk", "16:30 the day before is yesterday");

        ChatHistory.Arrange(chats, "robins", Now).SelectMany(g => g.Entries).Select(e => e.Title)
            .Should().Equal(["Watching Robins AFB", "Overwatch radar layers"], "the search reads what was said, not only titles");
        ChatHistory.Arrange(chats, "zzz", Now).Should().BeEmpty();

        ChatHistory.When(Now.AddMinutes(-16), Now).Should().Be("09:14");
        ChatHistory.When(Now.AddDays(-8), Now).Should().Be("21-11-26");
        ChatHistory.Title("  /watch   Robins AFB\n").Should().Be("/watch Robins AFB");
        ChatHistory.Title(new string('a', 60)).Should().HaveLength(49).And.EndWith("…");
        ChatHistory.Title(null).Should().Be("New chat");
    }

    [Fact]
    public void Answers_ShouldDrawTheirMarkdown_AsStyledRuns()
    {
        var runs = ChatMarkdown.Parse("## Watching\nYou're now watching **Robins AFB**. See [Media Watch](/admin/news-intelligence).\n- one `kw`\n| a | b |\n|---|---|\n| 1 | 2 |");

        runs.Should().ContainEquivalentOf(new ChatMarkdown.Run("Watching", ChatMarkdown.Style.Heading));
        runs.Should().ContainEquivalentOf(new ChatMarkdown.Run("Robins AFB", ChatMarkdown.Style.Bold));
        runs.Should().ContainEquivalentOf(new ChatMarkdown.Run("Media Watch", ChatMarkdown.Style.Link, "/admin/news-intelligence"));
        runs.Should().ContainEquivalentOf(new ChatMarkdown.Run("kw", ChatMarkdown.Style.Code));
        ChatMarkdown.PlainText(runs).Should().Be(
            "Watching\nYou're now watching Robins AFB. See Media Watch.\n• one kw\n| a | b |\n| 1 | 2 |",
            "marks are dropped, a bullet becomes •, and a table keeps its rows but not its rule");
        ChatMarkdown.Parse("```\nvar x = 1;\n```").Single().Should().Be(new ChatMarkdown.Run("var x = 1;\n", ChatMarkdown.Style.Code));
        ChatMarkdown.Parse("a * b and 2 ** 3").Should().ContainSingle("a lone asterisk is just text");
    }

    [Fact]
    public void CommandMenu_ShouldNarrowAsYouType_AndAddThisMacsSessionCommands()
    {
        var all = CommandMenu.WithSessionCommands([
            new("brief", "/brief", "Your day", ""),
            new("story", "/story <link>", "One story", ""),
            new("standup", "/standup", "My stand-up", "yours"),
            new("help", "/help", "List the commands", "")
        ]);

        all.Select(c => c.Name).Should().Contain(["skills", "agent", "models", "workspace", "clear"]).And.ContainSingle(c => c == "help");
        CommandMenu.Matching("/st", all).Select(c => c.Name).Should().Equal("story", "standup");
        CommandMenu.Matching("/", all).Should().HaveCount(CommandMenu.Shown);
        CommandMenu.Matching("/story https://x", all).Should().BeEmpty("the menu closes once the words start");
        CommandMenu.Matching("hello", all).Should().BeEmpty();
        all.Single(c => c.Name == "story").NeedsInput.Should().BeTrue();
        all.Single(c => c.Name == "brief").NeedsInput.Should().BeFalse();
        CommandMenu.Complete(all.Single(c => c.Name == "story")).Should().Be("/story ");
        SlashCommands.LooksLikeCommand("/q4-report").Should().BeTrue("your own commands may have digits");
    }

    [Fact]
    public async Task SavedChat_ShouldKeepTheAppsConversation_SoItCarriesOnThere()
    {
        var store = new ConversationSessionStore(Path.Combine(_root, "sessions"));
        var chat = Guid.NewGuid();
        var path = await store.SaveAsync(null, "sentinelgpt", [new OllamaChatMessage("user", "hi")], default, appConversationId: chat);

        (await store.LoadAsync(path, default))!.AppConversationId.Should().Be(chat);
        store.List().Single().Conversation.AppConversationId.Should().Be(chat);
        var older = await store.SaveAsync(null, "sentinelgpt", [new OllamaChatMessage("user", "hi")], default);
        (await store.LoadAsync(older, default))!.AppConversationId.Should().BeNull("chats saved before this have none");
    }
    [Fact]
    public void ModelsPanel_ShouldShowWhatOllamaReports_AndEveryInstalledModel()
    {
        // As this Mac's Ollama reported them on 29-11-26, plus a model pulled by name.
        OllamaModelInfo[] installed =
        [
            new("gemma4:latest", "8B", ["completion", "vision", "audio", "tools", "thinking"], 9_608_000_000),
            new("phi4:latest", "14.7B", ["completion"], 9_100_000_000),
            new("embeddinggemma:latest", "300M", ["embedding"], 621_000_000),
            new("granite3.3:8b", "8.2B", ["completion", "tools"], 4_900_000_000)
        ];

        var rows = OllamaModelInstaller.Arrange(installed);

        rows.Single(r => r.Model.Name == "gemma4").Headline.Should().Be("gemma4  ·  9.6 GB  ·  tools, vision, thinking");
        rows.Single(r => r.Model.Name == "phi4").Headline.Should().Be("phi4  ·  9.1 GB  ·  no tools", "Ollama says so, whatever the list guessed");
        rows.Single(r => r.Model.Name == "embeddinggemma").Headline.Should().EndWith("embedding");
        rows.Single(r => r.Model.Name == "qwen3").Should().Match<BrowsableModel>(r => !r.IsInstalled && r.Headline.EndsWith("tools"));
        var granite = rows.Last();
        granite.Model.Name.Should().Be("granite3.3:8b", "a model installed by name is listed too, after the suggestions");
        granite.IsInstalled.Should().BeTrue();
        granite.Headline.Should().Be("granite3.3:8b  ·  4.9 GB  ·  tools");
        rows.Count(r => r.IsInstalled).Should().Be(4);
    }

    [Fact]
    public void MacScene_ShouldHandleLaunchWithoutADeepLink()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../src/GwsBusinessSuite.App/Platforms/MacCatalyst/SceneDelegate.cs"));
        var scene = File.ReadAllText(path);
        scene.Should().Contain("if (connectionOptions?.UrlContexts is { } contexts)");
        scene.Should().Contain("foreach (var context in contexts)");
        scene.Should().Contain("Window?.GetWindow()");
    }

    [Fact]
    public void SentinelLink_ShouldCarryAQuestionIntoTheApp_AndNothingElse()
    {
        var link = SentinelLink.Ask("  What does this mean? 50% off & free\nfor members  ");
        link.Should().StartWith("gwssuite://sentinelgpt?ask=");
        SentinelLink.Read(new Uri(link)).Should().Be("What does this mean? 50% off & free\nfor members");
        SentinelLink.Read(new Uri(SentinelLink.Summarize("The council approved the budget."))).Should().Be("Summarize this:\n\nThe council approved the budget.");
        SentinelLink.Read(new Uri(SentinelLink.Ask(new string('a', 9000))))!.Length.Should().Be(SentinelLink.MaxText);
        SentinelLink.Read(new Uri("gwssuite://somewhere-else?ask=hi")).Should().BeNull();
        SentinelLink.Read(new Uri("https://sentinelgpt?ask=hi")).Should().BeNull();
        SentinelLink.Read(new Uri("gwssuite://sentinelgpt?ask=")).Should().BeNull();
    }

    [Fact]
    public void AnswerOrigin_ShouldNameEveryMachineThatAnswered_FromTheServersSnapshot()
    {
        // What the server sends (SentinelAgentTurns.Snapshot.RanOn), read the way the Mac app reads it.
        var json = System.Text.Json.JsonSerializer.Serialize(
            new[] { new GwsBusinessSuite.Application.Abstractions.OllamaMachineUse("your Mac", 3), new("backup server", 1) },
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var ranOn = System.Text.Json.JsonSerializer.Deserialize<AnswerOrigin.Use[]>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;

        AnswerOrigin.StatusLine("sentinelgpt", ranOn).Should().Be("sentinelgpt · App agent · on your Mac + backup server");
        AnswerOrigin.Evidence(ranOn).Should().Be("Ran on: your Mac (3 calls), backup server (1 call)");
        AnswerOrigin.StatusLine("sentinelgpt", null).Should().Be("sentinelgpt · App agent", "an older server doesn't say");
        AnswerOrigin.Evidence([]).Should().BeNull();
    }
}
