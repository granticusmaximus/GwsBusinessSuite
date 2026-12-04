using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// 04-12-26: Sentinel's page disposed its save SemaphoreSlim while a live change from another editor
// was still holding it; the change's finally then called Release on the disposed semaphore, and the
// ObjectDisposedException, thrown from a fire-and-forget InvokeAsync, ended the whole server process
// (found when a release gate's server died mid-audit). A component's semaphore is never disposed.
public sealed partial class ComponentSemaphoreGuardTests
{
    private static string ComponentsRoot => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/GwsBusinessSuite.Web/Components"));

    [Fact]
    public void Components_ShouldNotDisposeTheirSemaphores()
    {
        var offenders = new List<string>();
        foreach (var path in Directory.EnumerateFiles(ComponentsRoot, "*.razor*", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(path);
            foreach (Match field in SemaphoreField().Matches(text))
            {
                if (Regex.IsMatch(text, $@"\b{Regex.Escape(field.Groups["name"].Value)}\s*\??\.Dispose\(\)"))
                    offenders.Add($"{Path.GetFileName(path)}: {field.Groups["name"].Value}");
            }
        }

        offenders.Should().BeEmpty("work still running when the component closes releases the semaphore; Release after Dispose throws and can end the process");
    }

    [GeneratedRegex(@"SemaphoreSlim\s+(?<name>_?[A-Za-z][A-Za-z0-9]*)\s*=")]
    private static partial Regex SemaphoreField();
}
