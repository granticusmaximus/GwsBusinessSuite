using System.Reflection;
using System.Text.Json.Nodes;
using FluentAssertions;
using GwsBusinessSuite.Application.Diagnostics;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

namespace GwsBusinessSuite.Tests;

// The daily brief as a digest (06-12-26): new identity watch finds and the busiest open problems are in
// it, and a part that can't be read leaves a note instead of failing the brief.
public sealed class DailyBriefDigestTests
{
    [Fact]
    public async Task TheBrief_IncludesIdentityFindsAndOpenProblems()
    {
        var hit = new IdentityHitView(Guid.NewGuid(), Guid.NewGuid(), "grantw", IdentityHitSources.Web, "A forum post", "https://forum.example/t/1", null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false);
        var identities = Proxy<IIdentityExposureService>.Create(name => name == nameof(IIdentityExposureService.ListUnreadHitsAsync)
            ? Task.FromResult<IReadOnlyList<IdentityHitView>>([hit]) : throw new NotSupportedException(name));
        var issue = new LogIssueSummary(Guid.NewGuid(), "The AI droplet timed out", "Warning", "server", "x", null, 42,
            DateTimeOffset.UtcNow.AddHours(-3), DateTimeOffset.UtcNow, "a", "b", "open", "Likely cause: the AI droplet was too busy");
        var logs = Proxy<ILogIssueService>.Create(name => name == nameof(ILogIssueService.ListAsync)
            ? Task.FromResult<IReadOnlyList<LogIssueSummary>>([issue]) : throw new NotSupportedException(name));

        var tools = new BriefingAgentTools(null!, null!, null!, null!, TimeProvider.System, identities, null, logs);
        var result = await tools.Tools.Single().RunAsync(new JsonObject(),
            new SentinelAgentToolContext(new SentinelAgentUser("grant", ["Admin"]), Guid.NewGuid()), CancellationToken.None);

        result.ForModel.Should().Contain("A forum post").And.Contain("\"newFinds\":1");
        result.ForModel.Should().Contain("The AI droplet timed out").And.Contain("Likely cause");
        result.ForModel.Should().Contain("be read just now", "the parts with no service leave a note instead of failing");
    }

    public class Proxy<T> : DispatchProxy where T : class
    {
        private Func<string, object?> _answer = _ => null;

        public static T Create(Func<string, object?> answer)
        {
            var proxy = Create<T, Proxy<T>>();
            ((Proxy<T>)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer(targetMethod!.Name);
    }
}
