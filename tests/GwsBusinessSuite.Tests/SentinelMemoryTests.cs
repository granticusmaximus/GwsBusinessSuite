using System.Runtime.CompilerServices;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GwsBusinessSuite.Tests;

// SentinelGPT smarter and remembering conversations better (29-11-26, Grant).
public sealed class SentinelMemoryTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private ApplicationDbContext _db = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public void Condense_ShouldKeepEachEarlierTurnAsALine_WithTheGistOfTheAnswer()
    {
        var lines = SentinelChatMemory.Condense([
            ("Which host do we use for the website?", "## Hosting\nThe website runs on **DigitalOcean**, in one droplet. It deploys from GitHub on every push to main, and..."),
            ("And the database?", "SQLite, in /app/data.")
        ])!;
        lines.Should().Be("- They asked: Which host do we use for the website? · You said: Hosting The website runs on DigitalOcean, in one droplet. It deploys from GitHub on every push to main, and...\n" +
                          "- They asked: And the database? · You said: SQLite, in /app/data.");
        SentinelChatMemory.Condense([]).Should().BeNull();
        SentinelChatMemory.Gist(new string('a', 500) + ".").Should().EndWith("…").And.HaveLength(221);
        SentinelChatMemory.Keywords("Please remind me what we decided about the Henderson website redesign").Should().Equal("henderson", "redesign", "decided", "website");
    }

    [Fact]
    public async Task Search_ShouldFindEarlierChatsAboutTheSameThing_ButNotThisChat()
    {
        var now = DateTimeOffset.UtcNow;
        var thisChat = Guid.NewGuid();
        Run(Guid.NewGuid(), now.AddDays(-9), "What did Henderson say about the website redesign budget?", "Henderson approved a 12,000 budget for the redesign, due in March.");
        Run(Guid.NewGuid(), now.AddDays(-2), "Draft a reply to the plumber", "Here's a draft for the plumber.");
        Run(thisChat, now.AddMinutes(-5), "Henderson redesign again", "We're talking about it now.");
        await _db.SaveChangesAsync();

        var found = await SentinelChatMemory.SearchAsync(_db, "grant", "what was the Henderson redesign budget", thisChat, 3, minimumScore: 2);

        found.Should().ContainSingle().Which.Gist.Should().Contain("12,000 budget");
        (await SentinelChatMemory.SearchAsync(_db, "someone-else", "Henderson redesign budget", null, 3, 2)).Should().BeEmpty("chats are each person's own");
        SentinelChatMemory.Lines(found)!.Should().StartWith("- " + now.AddDays(-9).ToLocalTime().ToString("dd-MM-yy", System.Globalization.CultureInfo.InvariantCulture) + ": they asked");
    }

    [Fact]
    public void Pick_ShouldOfferTheClosestArea_AndASecondOnlyAsClose()
    {
        float[] request = [1f, 0f, 0f];
        (string, float[]) Area(string name, float x, float y) => (name, [x, y, 0f]);

        SentinelAreaRouter.Pick(request, [Area("billing", 0.5f, 0.85f), Area("crm", 0.2f, 0.98f)]).Should().Equal("billing");
        SentinelAreaRouter.Pick(request, [Area("civic", 0.52f, 0.85f), Area("overwatch", 0.49f, 0.87f)]).Should().Equal(["civic", "overwatch"], "as close as each other");
        SentinelAreaRouter.Pick(request, [Area("settings", 0.3f, 0.95f)]).Should().BeEmpty("chit-chat stays under the bar");
        SentinelAreaRouter.Describe(new SentinelAgentArea("boards", "Kanban boards and cards", ["board", "task"])).Should().Be("boards: Kanban boards and cards. board, task");
    }

    [Fact]
    public async Task Router_ShouldEmbedEachAreaOnce_AndGiveWayToWordsWhenTheModelFails()
    {
        var router = new SentinelAreaRouter(NullLogger<SentinelAreaRouter>.Instance);
        var areas = new[] { new SentinelAgentArea("billing", "invoices", ["invoice"]), new SentinelAgentArea("research", "search", [], Always: true) };
        var model = new EmbeddingModel(text => text.StartsWith("billing", StringComparison.Ordinal) ? [1f, 0f] : [0.9f, 0.1f]);

        (await router.AreasForAsync("how much do clients still owe me", areas, model, default)).Should().Equal("billing");
        (await router.AreasForAsync("and the overdue ones?", areas, model, default)).Should().Equal("billing");
        model.Inputs.SelectMany(i => i).Count(text => text.StartsWith("billing:", StringComparison.Ordinal)).Should().Be(1, "an area is embedded once");
        model.Inputs.SelectMany(i => i).Should().NotContain(text => text.StartsWith("research:", StringComparison.Ordinal), "always-on areas need no routing");

        var failing = new EmbeddingModel(_ => throw new HttpRequestException("down"));
        (await router.AreasForAsync("how much do clients still owe me", areas, failing, default)).Should().BeEmpty();
        (await router.AreasForAsync("how much do clients still owe me", areas, model, default)).Should().BeEmpty("it rests for a few minutes after a failure");
        (await router.AreasForAsync("ok", areas, model, default)).Should().BeEmpty("too short to route");
    }

    private void Run(Guid conversation, DateTimeOffset at, string question, string answer) =>
        _db.SentinelAiRuns.Add(new SentinelAiRun
        {
            ConversationId = conversation, Action = SentinelAiActions.Agent, Instruction = question, Output = answer,
            CreatedAt = at, CreatedBy = "grant"
        });

    private sealed class EmbeddingModel(Func<string, float[]> embed) : IOllamaService
    {
        public List<IReadOnlyList<string>> Inputs { get; } = [];

        public Task<IReadOnlyList<float[]>> EmbedAsync(string model, IReadOnlyList<string> inputs, CancellationToken ct = default)
        {
            Inputs.Add(inputs);
            return Task.FromResult<IReadOnlyList<float[]>>(inputs.Select(embed).ToList());
        }

        public Task<OllamaChatResponse> ChatAsync(string model, IReadOnlyList<OllamaChatMessage> messages, IReadOnlyList<OllamaToolDefinition>? tools = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken ct = default) => throw new NotSupportedException();
        public async IAsyncEnumerable<string> GenerateStreamAsync(string model, string systemPrompt, string userPrompt, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyCollection<string>>([]);
        public Task PullModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken ct = default) => Task.FromResult(string.Empty);
    }
}
