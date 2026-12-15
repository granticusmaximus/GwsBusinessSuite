namespace GwsBusinessSuite.SentinelAgentKit;

// User-authored, file-based instruction snippets - deliberately simpler than /agent's personas:
// no built-in set, no frontmatter, just "one markdown file is one skill, injected as extra
// instruction for a single turn." Anyone can add one without recompiling anything.
//
// Takes several directories because its two hosts can't share one. SentinelCLI keeps skills in
// ~/.config/sentinelcli/skills, which the sandboxed Mac app cannot read at all - App Sandbox
// grants it its own container plus whatever folder the user explicitly picked, and nothing else.
// So the app reads its container *and* the attached project folder, which lets a repository
// carry its own skills alongside its code. Earlier directories win a name collision, so a
// host-level skill can be overridden by a repo-local one of the same name.
public sealed class SkillLibrary
{
    private readonly string[] _directories;

    // Nullable entries are accepted and dropped so a host can pass a conditional source
    // ("the attached folder's skills, if a folder is attached") without branching at the call site.
    public SkillLibrary(params string?[] skillsDirectories) =>
        _directories = skillsDirectories
            .Where(directory => !string.IsNullOrWhiteSpace(directory))
            .Select(directory => directory!)
            .ToArray();

    // The primary (first) directory - what a host shows when telling a user where to add one.
    public string Directory => _directories.Length > 0 ? _directories[0] : string.Empty;

    public IReadOnlyList<string> List() =>
        _directories
            .Where(System.IO.Directory.Exists)
            .SelectMany(directory => System.IO.Directory.GetFiles(directory, "*.md"))
            .Select(Path.GetFileNameWithoutExtension)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public string? Load(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/') || name.Contains('\\') || name.Contains(".."))
            return null;

        foreach (var directory in _directories)
        {
            var path = Path.Combine(directory, name + ".md");
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        return null;
    }

    // The shape a host wraps a skill in for one turn, kept here so the CLI and the app phrase it
    // identically rather than each inventing their own framing.
    public static string BuildTurnPrompt(string skillName, string instructions, string request) =>
        $"Follow this skill's instructions for this request.\n\nSkill '{skillName}':\n{instructions}\n\nRequest: {request}";

    // F-381 (15-12-26): starter skill templates users can install into their primary skills directory.
    public static IReadOnlyList<SkillTemplate> StarterTemplates { get; } =
    [
        new(
            "meeting-notes",
            "Meeting Notes Synthesizer",
            "Turn rough transcripts into decisions, open questions, and dated action items.",
            "Organize the provided notes into four sections: Summary, Decisions Made, Action Items (with Owner and Due Date in dd-MM-yy), and Open Questions. Flag any unassigned action items."),
        new(
            "bug-triage",
            "Bug Triage Assistant",
            "Assess severity, likely root cause, reproduction steps, and smallest safe fix.",
            "Review the bug report or log snippet. Output: Severity (P0-P3), Suspected Root Cause, Reproduction Steps, Affected Area, and a concrete Verification Plan."),
        new(
            "weekly-brief",
            "Weekly Executive Brief",
            "Condense recent updates into highlights, risks, and next-week priorities.",
            "Write a concise weekly brief using three sections: Highlights, Risks & Blockers, and Priorities Next Week. Keep bullet points concrete and cite source pages or tasks."),
        new(
            "doc-audit",
            "Knowledge Base Auditor",
            "Check a page for stale dates, missing owners, ambiguous claims, and broken references.",
            "Audit the document for outdated statements, undefined acronyms, missing verification owners, and actionable cleanup suggestions. Return a short checklist ordered by impact."),
        new(
            "release-checklist",
            "Release Readiness Checklist",
            "Verify builds, migrations, rollback steps, and user guide updates before shipping.",
            "Evaluate the change summary against a release checklist: Build & Tests, Data Migrations, Security & Privacy Boundaries, Rollback Plan, and User Guide updates.")
    ];

    public string InstallTemplate(string templateName, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(Directory))
        {
            throw new InvalidOperationException("No writable skills directory is configured.");
        }

        var template = StarterTemplates.FirstOrDefault(
                candidate => string.Equals(candidate.Name, templateName?.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Unknown skill template '{templateName}'.");

        System.IO.Directory.CreateDirectory(Directory);
        var path = Path.Combine(Directory, template.Name + ".md");
        if (File.Exists(path) && !overwrite)
        {
            return path;
        }

        var content = $"# {template.Title}\n\n{template.Instructions}\n";
        File.WriteAllText(path, content);
        return path;
    }
}

public sealed record SkillTemplate(string Name, string Title, string Description, string Instructions);
