using FluentAssertions;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Tests;

// The evidence engine (06-12-26): classing sources, independence, the confidence ceiling, the verdict
// line, sub-questions, and saved checks with their calibration.
public sealed class ClaimCheckTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"claimcheck-{Guid.NewGuid():N}.db");

    private static ClaimEvidence Source(string outlet, string url, string? text = "text", int daysAgo = 1) =>
        new(0, ClaimCheck.Kinds.Web, outlet, $"Report from {outlet}", url, DateTimeOffset.UtcNow.AddDays(-daysAgo), text, ClaimCheck.Classify(url, outlet));

    [Theory]
    [InlineData("https://www.politifact.com/factchecks/2026/x", "politifact.com", ClaimCheck.Classes.FactCheck)]
    [InlineData("https://www.reuters.com/fact-check/x", "Reuters", ClaimCheck.Classes.FactCheck)]
    [InlineData("https://www.sos.state.ga.us.gov/elections/x", "sos", ClaimCheck.Classes.Official)]
    [InlineData("https://www.uscis.gov/citizenship", "uscis.gov", ClaimCheck.Classes.Official)]
    [InlineData("https://www.rt.com/news/1", "rt.com", ClaimCheck.Classes.StateMedia)]
    [InlineData("https://www.reddit.com/r/x/comments/1", "reddit.com", ClaimCheck.Classes.Forum)]
    [InlineData("https://apnews.com/article/x", "apnews.com", ClaimCheck.Classes.News)]
    public void Sources_AreClassedByWhatTheyAre(string url, string outlet, string expected) =>
        ClaimCheck.Classify(url, outlet).Should().Be(expected);

    [Fact]
    public void Evidence_IsOneEntryPerAddress_OfficialAndFactChecksFirst_AndNumbered()
    {
        var merged = ClaimCheck.Merge([
            Source("Daily", "https://daily.example/a?utm_source=x"),
            Source("Daily", "https://www.daily.example/a"),
            Source("snopes.com", "https://snopes.com/fact-check/x", daysAgo: 5),
            Source("uscis.gov", "https://www.uscis.gov/x", daysAgo: 9),
            Source("Bad", "javascript:alert(1)")]);

        merged.Select(s => s.Class).Should().Equal(ClaimCheck.Classes.Official, ClaimCheck.Classes.FactCheck, ClaimCheck.Classes.News);
        merged.Select(s => s.Number).Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Strength_CountsWireCopiesOnce_AndTheCeilingFollowsIt()
    {
        var wire = "WASHINGTON (Reuters) - The senator said on Monday that the records are complete.";
        var copies = Enumerable.Range(0, 5).Select(i => Source($"Paper {i}", $"https://paper{i}.example/a", wire)).ToList();
        var strength = ClaimCheck.Strength(ClaimCheck.Merge(copies));
        strength.Independent.Should().Be(1, "five papers running one Reuters story are one source");
        ClaimCheck.ConfidenceCeiling(strength).Should().Be(40);

        var broad = ClaimCheck.Merge(Enumerable.Range(0, 5).Select(i => Source($"Outlet {i}", $"https://o{i}.example/a", $"Own reporting {i}."))
            .Append(Source("uscis.gov", "https://www.uscis.gov/x")).Append(Source("snopes.com", "https://snopes.com/fact-check/x")));
        ClaimCheck.ConfidenceCeiling(ClaimCheck.Strength(broad)).Should().Be(95, "five independent outlets, an official record and a fact-check");

        var gossip = ClaimCheck.Merge([Source("reddit.com", "https://reddit.com/r/x/1"), Source("x.com", "https://x.com/a/status/1")]);
        ClaimCheck.ConfidenceCeiling(ClaimCheck.Strength(gossip)).Should().Be(25, "only forum posts");
    }

    [Fact]
    public void Confidence_IsHeldToTheCeiling_AndNoEvidenceProvesNothing()
    {
        var thin = ClaimCheck.Merge([Source("One", "https://one.example/a")]);
        ClaimCheck.Cap(new ClaimVerdict(ClaimCheck.Leanings.Contradicted, 95, "x"), thin)
            .Should().Match<ClaimVerdict>(v => v.Confidence == 40 && v.CappedFrom == 95);
        ClaimCheck.Cap(new ClaimVerdict(ClaimCheck.Leanings.Supported, 70, "x"), [])
            .Should().Match<ClaimVerdict>(v => v.Leaning == ClaimCheck.Leanings.Unproven && v.Confidence == 0);
    }

    [Fact]
    public void TheVerdictLine_IsReadAndTakenOffTheReport()
    {
        var (report, verdict) = ClaimCheck.Split("## Bottom line\nNo record supports it [1].\n\nVERDICT: Contradicted | CONFIDENCE: 82% | WHY: Official records contradict it.");
        report.Should().Be("## Bottom line\nNo record supports it [1].");
        verdict.Should().Be(new ClaimVerdict(ClaimCheck.Leanings.Contradicted, 82, "Official records contradict it."));
        ClaimCheck.Split("A report with no verdict.").Verdict.Leaning.Should().Be(ClaimCheck.Leanings.Unproven);

        // As SentinelGPT (gemma4) actually wrote it on 06-12-26: no spaces after the colons.
        ClaimCheck.Split("Reddit is user-generated [3].\n\nVERDICT:Contradicted | CONFIDENCE:95% | WHY:Official sources confirm it works.")
            .Verdict.Should().Match<ClaimVerdict>(v => v.Leaning == ClaimCheck.Leanings.Contradicted && v.Confidence == 95);
    }

    [Fact]
    public void AText_IsContradictedByAnyWellEvidencedFalseClaim_SupportedOnlyIfAllAre()
    {
        ClaimCheckResult Check(string leaning, int confidence) =>
            new("c", [], null, new ClaimVerdict(leaning, confidence, "r"), null, DateTimeOffset.UtcNow);
        ClaimCheck.Overall([Check(ClaimCheck.Leanings.Supported, 80), Check(ClaimCheck.Leanings.Contradicted, 70)])
            .Should().Match<ClaimVerdict>(v => v.Leaning == ClaimCheck.Leanings.Contradicted && v.Confidence == 70);
        ClaimCheck.Overall([Check(ClaimCheck.Leanings.Supported, 80), Check(ClaimCheck.Leanings.Contradicted, 30)])
            .Leaning.Should().Be(ClaimCheck.Leanings.Mixed, "a weakly contradicted claim doesn't sink the text");
        ClaimCheck.Overall([Check(ClaimCheck.Leanings.Supported, 80), Check(ClaimCheck.Leanings.Supported, 60)])
            .Should().Match<ClaimVerdict>(v => v.Leaning == ClaimCheck.Leanings.Supported && v.Confidence == 60);
        ClaimCheck.Overall([]).Leaning.Should().Be(ClaimCheck.Leanings.Unproven);
    }

    [Fact]
    public void SubQuestions_AreReadFromAListOfSearches()
    {
        ClaimCheck.ParseQueries("1. senator citizenship records\n- who first alleged senator citizenship\n\"senator naturalization certificate\"\nx\nsenator citizenship fact check\nextra one", 4)
            .Should().Equal("senator citizenship records", "who first alleged senator citizenship", "senator naturalization certificate", "senator citizenship fact check");
    }

    [Fact]
    public void Checks_AreSaved_ScoredByOutcome_AndPrivateToTheirOwner()
    {
        var store = new WorldNewsStore(_dbPath);
        var sources = ClaimCheck.Merge([Source("Daily", "https://daily.example/a")]);
        var saved = store.SaveClaimCheck(new ClaimCheckResult("A claim", sources, "## Bottom line\nIt's false [1].",
            new ClaimVerdict(ClaimCheck.Leanings.Contradicted, 75, "why"), null, DateTimeOffset.UtcNow, ClaimCheck.Strength(sources), ["q1"]), "grant");

        store.GetClaimCheck(saved.Id!, "grant")!.Should().Match<ClaimCheckResult>(r => r.Report!.Contains("[1]") && r.Sources.Count == 1 && r.SubQuestions!.Count == 1);
        store.GetClaimCheck(saved.Id!, "someone-else").Should().BeNull("checks are private to who ran them");

        store.SetClaimOutcome(saved.Id!, "grant", ClaimCheck.Outcomes.False, DateTimeOffset.UtcNow).Should().BeTrue();
        store.Calibration("grant").Single(b => b.Band == "70-89%").Should().Match<CalibrationBand>(b => b.Checks == 1 && b.Scored == 1 && b.PercentRight == 100);
        ClaimCheck.ToMarkdown(store.GetClaimCheck(saved.Id!, "grant")!).Should().Contain("**Verdict:** Contradicted, 75%").And.Contain("1. [Report from Daily](https://daily.example/a)");
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }
}
