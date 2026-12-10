using System.Text.RegularExpressions;
using FluentAssertions;

namespace GwsBusinessSuite.Tests;

// The repo is public. On 08-12-26 a startup seed hashed a literal password for two named accounts,
// which published the password with the code. Accounts are created in User Management, and a
// password never appears in source.
public sealed class HardCodedPasswordGuardTests
{
    private static readonly string RepoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [Fact]
    public void Source_ShouldNeverHashALiteralPassword()
    {
        var literal = new Regex(@"HashPassword\s*\([^;]*?,\s*@?""", RegexOptions.Compiled);
        var offenders = Directory.EnumerateFiles(Path.Combine(RepoRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(path => literal.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetRelativePath(RepoRoot, path))
            .ToList();

        offenders.Should().BeEmpty("a password written in source is published with this public repo");
    }
}
