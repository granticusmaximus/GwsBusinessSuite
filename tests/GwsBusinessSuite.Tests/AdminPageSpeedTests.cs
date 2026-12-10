using System.Text.RegularExpressions;
using FluentAssertions;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Tests;

// Admin page speed audit (10-12-26).
public sealed class AdminPageSpeedTests
{
    private static readonly string ComponentsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../src/GwsBusinessSuite.Web/Components"));

    // Prerendering ran every admin page's OnInitializedAsync twice per visit (the HTTP response
    // waited for the first pass, then the circuit loaded everything again). Admin pages use
    // AdminRenderMode.Interactive, which doesn't prerender.
    [Fact]
    public void EveryInteractiveAdminPage_ShouldSkipPrerendering()
    {
        var offenders = Directory.EnumerateFiles(ComponentsRoot, "*.razor", SearchOption.AllDirectories)
            .Select(path => (path, text: File.ReadAllText(path)))
            .Where(file => Regex.IsMatch(file.text, "^@page \"/admin", RegexOptions.Multiline)
                && Regex.IsMatch(file.text, "^@rendermode ", RegexOptions.Multiline)
                && !file.text.Contains("@rendermode AdminRenderMode.Interactive", StringComparison.Ordinal))
            .Select(file => Path.GetRelativePath(ComponentsRoot, file.path))
            .ToList();

        offenders.Should().BeEmpty("admin pages use @rendermode AdminRenderMode.Interactive");
    }

    [Fact]
    public void NotificationBell_ShouldNotPrerenderOnEveryNavigation()
    {
        File.ReadAllText(Path.Combine(ComponentsRoot, "Layout/MainLayout.razor"))
            .Should().Contain("<NotificationBell @rendermode=\"AdminRenderMode.Interactive\" />");
    }

    [Fact]
    public void SlowQueries_ShouldBeLoggedOncePerShapeEveryTenMinutes()
    {
        var logger = new ListLogger();
        var time = new ManualTime();
        var interceptor = new SlowQueryInterceptor(logger, time);

        interceptor.Report("SELECT fast", TimeSpan.FromMilliseconds(499), rows: 3);
        interceptor.Report("SELECT slow", TimeSpan.FromMilliseconds(800), rows: 3);
        interceptor.Report("SELECT slow", TimeSpan.FromMilliseconds(900), rows: 3);
        time.Now += TimeSpan.FromMinutes(11);
        interceptor.Report("SELECT slow", TimeSpan.FromMilliseconds(700), rows: null);

        logger.Messages.Should().HaveCount(2);
        logger.Messages[0].Should().Contain("800 ms").And.Contain("3 rows").And.Contain("SELECT slow");
        logger.Messages[1].Should().Contain("700 ms").And.Contain("n/a rows");
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class ListLogger : ILogger<SlowQueryInterceptor>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Messages.Add(formatter(state, exception));
        }
    }
}
