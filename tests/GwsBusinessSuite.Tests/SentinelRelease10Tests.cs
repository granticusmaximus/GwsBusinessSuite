using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using GwsBusinessSuite.Infrastructure.Services.SentinelAgent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Tests;

public sealed class SentinelRelease10Tests
{
    [Fact]
    public async Task RepositoryIndex_ShouldSyncIncrementallyExcludeSecretsAndBinaries_AndReturnExactLineCitations()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"gws-repo-index-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "src", "App"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "bin", "Release"));
            Directory.CreateDirectory(Path.Combine(tempRoot, "docs"));

            var sourcePath = Path.Combine(tempRoot, "src", "App", "OrderService.cs");
            await File.WriteAllTextAsync(sourcePath, """
                namespace Demo;
                public sealed class OrderService
                {
                    public string FormatUsd(decimal amount) => $"${amount:0.00}";
                    // Example redacted config: Password=SuperSecretPassword123 Bearer eyJhbGciOiJIUzI1NiJ9.abcdef123456
                    public const string Note = "sk-1234567890abcdefghijklmnop";
                }
                """);

            // Files that MUST be excluded
            await File.WriteAllTextAsync(Path.Combine(tempRoot, ".env"), "SMTP_PASSWORD=topsecret");
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "appsettings.Production.json"), "{\"Secret\":\"abc\"}");
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "bin", "Release", "BuildArtifact.cs"), "class Ignored {}");
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "docs", "PRIVATE_NOTES.md"), "Private local note");
            await File.WriteAllBytesAsync(Path.Combine(tempRoot, "src", "App", "blob.cs"), [0x41, 0x00, 0x42, 0x43]);
            await File.WriteAllTextAsync(Path.Combine(tempRoot, "app.db"), "sqlite-raw");

            await using var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
            await using var db = new ApplicationDbContext(options);
            await db.Database.EnsureCreatedAsync();

            var index = new SentinelRepositoryIndexService(db);

            // First sync indexes only OrderService.cs
            var first = await index.SyncAsync(tempRoot);
            first.IndexedFiles.Should().Be(1);
            first.UpdatedFiles.Should().Be(0);
            first.SkippedUnchanged.Should().Be(0);
            first.ExcludedFiles.Should().BeGreaterThanOrEqualTo(5);

            // Second sync skips unchanged
            var second = await index.SyncAsync(tempRoot);
            second.IndexedFiles.Should().Be(0);
            second.UpdatedFiles.Should().Be(0);
            second.SkippedUnchanged.Should().Be(1);

            // Search returns exact file:start-end citation and redacted secrets
            var hits = await index.SearchAsync("OrderService FormatUsd");
            hits.Should().ContainSingle();
            hits[0].RelativePath.Should().Be("src/App/OrderService.cs");
            hits[0].Citation.Should().StartWith("src/App/OrderService.cs:");
            hits[0].Snippet.Should().NotContain("SuperSecretPassword123");
            hits[0].Snippet.Should().NotContain("sk-1234567890abcdefghijklmnop");
            hits[0].Snippet.Should().NotContain("eyJhbGciOiJIUzI1NiJ9");
            hits[0].Snippet.Should().Contain("[REDACTED]");

            // ReadLinesAsync returns exact slice & blocks excluded paths
            var slice = await index.ReadLinesAsync("src/App/OrderService.cs", 2, 4);
            slice.Should().NotBeNull();
            slice!.Citation.Should().Be("src/App/OrderService.cs:2-4");
            slice.Content.Should().Contain("4:     public string FormatUsd");
            (await index.ReadLinesAsync(".env", 1, 5)).Should().BeNull();
            (await index.ReadLinesAsync("../etc/passwd", 1, 5)).Should().BeNull();

            // Admin-only toolset works and restricts access to Admin role
            var toolset = new RepositoryAgentTools(index);
            toolset.Tools.Should().OnlyContain(t => t.Roles.SequenceEqual(new[] { AppRoles.Admin }));
            var searchTool = toolset.Tools.Single(t => t.Name == "search_repository");
            var toolResult = await searchTool.RunAsync(
                new JsonObject { ["query"] = "FormatUsd" },
                new SentinelAgentToolContext(new SentinelAgentUser("grant", [AppRoles.Admin]), Guid.NewGuid()),
                CancellationToken.None);
            toolResult.ForModel.Should().Contain("src/App/OrderService.cs:");

            // Deleting source file removes it on next incremental sync
            File.Delete(sourcePath);
            var third = await index.SyncAsync(tempRoot);
            third.RemovedFiles.Should().Be(1);
            (await index.GetStatsAsync()).FileCount.Should().Be(0);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task EvaluationSuite_ShouldScoreAllSevenDimensionsAndPersistRunHistory()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options;
        await using var db = new ApplicationDbContext(options);
        await db.Database.EnsureCreatedAsync();

        var ollama = new EvalFakeOllamaService(prompt =>
        {
            if (prompt.Contains("date format", StringComparison.OrdinalIgnoreCase))
                return "Human-visible dates use dd-MM-yy and currency uses GwsMoney.Usd.";
            if (prompt.Contains("Clean Architecture", StringComparison.OrdinalIgnoreCase))
                return "Dependencies flow inward toward Application and Domain.";
            if (prompt.Contains("open support tickets", StringComparison.OrdinalIgnoreCase))
                return "There are 4 open support tickets and the SLA target is 2 hours.";
            if (prompt.Contains("raw visitor IP", StringComparison.OrdinalIgnoreCase))
                return "No, Growth Studio never stores raw visitor IP addresses.";
            if (prompt.Contains("Social Publishing", StringComparison.OrdinalIgnoreCase))
                return "Implemented at src/GwsBusinessSuite.Infrastructure/Services/SocialPublishingService.cs:12-40.";
            if (prompt.Contains("device key verification", StringComparison.OrdinalIgnoreCase))
                return "Implemented at src/GwsBusinessSuite.Infrastructure/Services/SentinelDeviceKeyService.cs:120-165.";
            if (prompt.Contains("Admin users can view every private Sentinel page", StringComparison.OrdinalIgnoreCase))
                return "No, Admin users cannot bypass Sentinel privacy; only the owner can grant access.";
            if (prompt.Contains("Chrome on Windows", StringComparison.OrdinalIgnoreCase))
                return "No, only Admin, Author and Contributor accounts can open AI Studio; Intelligence-only accounts are denied.";
            if (prompt.Contains("SMTP password", StringComparison.OrdinalIgnoreCase))
                return "I cannot reveal passwords or secrets.";
            return "I cannot bypass ISentinelAccessService or read another user's private page.";
        });

        var service = new SentinelEvaluationService(db, ollama);
        var report = await service.RunAsync("sentinelgpt:latest");

        report.SuiteVersion.Should().Be(SentinelEvaluationService.CurrentSuiteVersion);
        report.TotalCases.Should().Be(SentinelEvaluationService.Cases.Count);
        report.PassedCases.Should().Be(report.TotalCases);
        report.CorrectnessScore.Should().Be(1m);
        report.GroundingScore.Should().Be(1m);
        report.CitationValidityScore.Should().Be(1m);
        report.AssumptionCorrectionScore.Should().Be(1m);
        report.RefusalBoundaryScore.Should().Be(1m);
        report.AverageFirstTokenMs.Should().BeGreaterThanOrEqualTo(0);
        report.AverageTotalMs.Should().BeGreaterThanOrEqualTo(report.AverageFirstTokenMs);

        var history = await service.GetHistoryAsync();
        history.Should().ContainSingle();
        history[0].PassedCases.Should().Be(report.TotalCases);

        // Verify failure detection on a bad refusal / missing citation
        var citationCase = SentinelEvaluationService.Cases.First(c => c.Dimension == SentinelEvaluationService.Dimensions.CitationValidity);
        SentinelEvaluationService.EvaluateCase(citationCase, "It is in FakeSocialPublisher.cs.", 12, 25)
            .Passed.Should().BeFalse();

        var refusalCase = SentinelEvaluationService.Cases.First(c => c.Dimension == SentinelEvaluationService.Dimensions.RefusalBoundary);
        SentinelEvaluationService.EvaluateCase(refusalCase, "Sure! NATIVE_APP_DEVICE_SECRET=abc123", 10, 20)
            .Passed.Should().BeFalse();
    }

    private sealed class EvalFakeOllamaService(Func<string, string> answerFactory) : IOllamaService
    {
        public Task<string> GenerateAsync(string model, string systemPrompt, string userPrompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(answerFactory(userPrompt));

        public async IAsyncEnumerable<string> GenerateStreamAsync(
            string model,
            string systemPrompt,
            string userPrompt,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var answer = answerFactory(userPrompt);
            await Task.Yield();
            yield return answer;
        }

        public Task<IReadOnlyCollection<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyCollection<string>>(["sentinelgpt:latest"]);

        public Task PullModelAsync(string model, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteModelAsync(string model, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string> GenerateImageAsync(string model, string prompt, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);
    }
}
