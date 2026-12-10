using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// A component's DisposeAsync runs after the circuit may have dropped, when every JS call throws
// JSDisconnectedException. SentinelDatabaseRowPage disposed its module outside a try, which was
// every production error on 09/10-12-26. Each JS call in DisposeAsync has to sit inside a try.
public sealed class JsDisposeGuardTests
{
    private static readonly string Web = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../..", "src/GwsBusinessSuite.Web"));
    private static readonly Regex JsField = new(@"IJSObjectReference\??\s+(_\w+)");

    [Fact]
    public void ComponentDisposeAsync_ShouldOnlyCallJavaScriptInsideATry()
    {
        var offenders = Directory.EnumerateFiles(Web, "*.razor*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".razor", StringComparison.Ordinal) || path.EndsWith(".razor.cs", StringComparison.Ordinal))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Where(path => UnguardedJsCalls(File.ReadAllText(path)) > 0)
            .Select(path => Path.GetRelativePath(Web, path))
            .ToList();

        offenders.Should().BeEmpty("a JS call outside a try in DisposeAsync throws once the circuit is gone");
    }

    [Fact]
    public void Guard_ShouldCatchTheShapeThatFailedInProduction()
    {
        const string failing = """
            private IJSObjectReference? _module;
            public async ValueTask DisposeAsync()
            {
                if (_module is not null)
                {
                    try { await _module.InvokeVoidAsync("dispose", _editor); }
                    catch (JSDisconnectedException) { }
                }
                if (_module is not null) await _module.DisposeAsync();
            }
            """;
        UnguardedJsCalls(failing).Should().Be(1);
    }

    private static int UnguardedJsCalls(string source)
    {
        var start = Regex.Match(source, @"ValueTask\s+DisposeAsync\(\)\s*\{");
        // Only fields holding a JS module or object: other disposables (e.g. BrowserLocalOllamaService)
        // handle a dropped circuit themselves.
        var fields = JsField.Matches(source).Select(match => Regex.Escape(match.Groups[1].Value)).Distinct().ToList();
        if (!start.Success || fields.Count == 0) return 0;
        var jsCall = new Regex($@"await\s+({string.Join('|', fields)})\??\.(DisposeAsync|InvokeVoidAsync|InvokeAsync)\b");
        var body = Block(source, start.Index + start.Length);
        // Take out every try { ... } block; what's left runs unguarded.
        var unguarded = body;
        for (var at = Regex.Match(unguarded, @"\btry\s*\{"); at.Success; at = Regex.Match(unguarded, @"\btry\s*\{"))
        {
            var inner = Block(unguarded, at.Index + at.Length);
            unguarded = unguarded.Remove(at.Index, at.Length + inner.Length + 1);
        }
        return jsCall.Matches(unguarded).Count;
    }

    // The text up to the brace that closes the block opened just before `from`.
    private static string Block(string text, int from)
    {
        var depth = 1;
        var i = from;
        while (i < text.Length && depth > 0)
        {
            depth += text[i] switch { '{' => 1, '}' => -1, _ => 0 };
            i++;
        }
        return text[from..(i - 1)];
    }
}
