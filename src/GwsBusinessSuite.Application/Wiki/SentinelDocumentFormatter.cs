using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Formats raw or copied text into native Sentinel blocks aligned with the nearest Sentinel
/// document standard (Meeting notes, To-do list, Project tracker, Roadmap, Technical guide,
/// Article / Brief, or Structured notes). Pure, deterministic, and lossless: preserves every
/// user fact, name, number, date, and link while upgrading structure to Sentinel's block model.
/// </summary>
public sealed record SentinelDocumentFormatOption(string Key, string Label, string Description);

public sealed record SentinelDocumentFormatResult(
    string FormatKey,
    string FormatLabel,
    IReadOnlyList<WikiBlock> Blocks,
    string Summary);

public sealed record SentinelDocumentFormatResponse(
    string FormatKey,
    string FormatLabel,
    string BlocksJson,
    string Summary);

public static class SentinelDocumentFormats
{
    public const string Auto = "auto";
    public const string MeetingNotes = "meeting-notes";
    public const string TodoList = "todo-list";
    public const string ProjectTracker = "project-tracker";
    public const string Roadmap = "roadmap";
    public const string TechnicalGuide = "technical-guide";
    public const string Article = "article";
    public const string StructuredNotes = "structured-notes";

    public static readonly IReadOnlyList<SentinelDocumentFormatOption> All =
    [
        new(Auto, "Auto (nearest format)", "Detect the closest Sentinel document format automatically"),
        new(MeetingNotes, "Meeting notes", "Metadata strip, Agenda, Notes, Decisions, and Action items"),
        new(TodoList, "To-do list", "Grouped sections with interactive checkboxes"),
        new(ProjectTracker, "Project tracker", "Goal, Milestones as checkboxes, Risks, and tables"),
        new(Roadmap, "Roadmap", "Now, Next, Later, or phased timeline sections"),
        new(TechnicalGuide, "Technical guide", "Prerequisites, numbered steps, code blocks, and callouts"),
        new(Article, "Article / Brief", "Headline, lead summary, clean sections, quotes, and takeaways"),
        new(StructuredNotes, "Structured notes", "Headings, nested lists, callouts, quotes, code, and tables")
    ];

    public static SentinelDocumentFormatOption? Find(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : All.FirstOrDefault(option => string.Equals(option.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string LabelFor(string key) =>
        Find(key)?.Label ?? "Structured notes";
}

public static partial class SentinelDocumentFormatter
{
    public const int MaxInputCharacters = 200_000;

    private static readonly HashSet<string> ActionSectionHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "action items", "actions", "follow ups", "follow-ups", "follow up", "follow-up",
        "next steps", "tasks", "to do", "to-do", "to-dos", "todos", "checklist",
        "milestones", "deliverables", "today", "this week", "later", "backlog", "errands", "shopping"
    };

    private static readonly HashSet<string> StepSectionHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "steps", "procedure", "instructions", "how to", "setup", "installation",
        "install", "configuration", "deployment", "runbook", "walkthrough", "verification"
    };

    private static readonly HashSet<string> KnownSectionHeadings = new(StringComparer.OrdinalIgnoreCase)
    {
        "overview", "summary", "executive summary", "introduction", "background", "context",
        "goal", "goals", "objective", "objectives", "scope", "requirements", "architecture",
        "agenda", "attendees", "participants", "discussion", "notes", "minutes", "decisions",
        "action items", "actions", "follow ups", "follow-ups", "next steps", "recap",
        "milestones", "deliverables", "timeline", "schedule", "risks", "blockers", "dependencies",
        "open questions", "questions", "status", "metrics", "success metrics", "owners",
        "now", "next", "later", "upcoming", "planned", "in progress", "shipped", "completed",
        "today", "tomorrow", "this week", "backlog", "checklist", "tasks", "to-do", "to do",
        "prerequisites", "steps", "procedure", "instructions", "setup", "installation",
        "configuration", "usage", "examples", "verification", "troubleshooting", "pitfalls",
        "edge cases", "common pitfalls", "what happened", "what it means", "what it means for you",
        "what's next", "key takeaways", "takeaways", "conclusion", "references", "resources", "links"
    };

    private static readonly HashSet<string> MetadataKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "date", "time", "when", "attendees", "participants", "present", "location", "where",
        "facilitator", "host", "owner", "lead", "author", "by", "status", "project", "team",
        "topic", "subject", "goal", "objective", "version", "updated", "due", "deadline"
    };

    public static SentinelDocumentFormatResult Format(string? rawText, string? requestedFormatKey = null)
    {
        var input = (rawText ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (input.Length > MaxInputCharacters)
        {
            input = input[..MaxInputCharacters];
        }

        if (string.IsNullOrWhiteSpace(input))
        {
            var empty = new List<WikiBlock> { CreateBlock(WikiBlockTypes.Paragraph, string.Empty) };
            return new SentinelDocumentFormatResult(
                SentinelDocumentFormats.StructuredNotes,
                SentinelDocumentFormats.LabelFor(SentinelDocumentFormats.StructuredNotes),
                empty,
                "Nothing to format.");
        }

        var normalized = PreNormalize(input);
        var detectedFormat = ResolveFormat(normalized, requestedFormatKey);
        var blocks = BuildBlocks(normalized, detectedFormat);

        if (blocks.Count == 0)
        {
            blocks = input
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => CreateBlock(WikiBlockTypes.Paragraph, line.Trim()))
                .ToList();
        }

        var label = SentinelDocumentFormats.LabelFor(detectedFormat);
        var summary = BuildSummary(label, blocks);
        return new SentinelDocumentFormatResult(detectedFormat, label, blocks, summary);
    }

    public static string DetectNearestFormat(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return SentinelDocumentFormats.StructuredNotes;
        }

        var normalized = PreNormalize(rawText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'));
        return ScoreNearestFormat(normalized);
    }

    private static string ResolveFormat(string normalizedText, string? requestedFormatKey)
    {
        if (!string.IsNullOrWhiteSpace(requestedFormatKey)
            && !string.Equals(requestedFormatKey.Trim(), SentinelDocumentFormats.Auto, StringComparison.OrdinalIgnoreCase)
            && SentinelDocumentFormats.Find(requestedFormatKey) is { } explicitFormat)
        {
            return explicitFormat.Key;
        }

        return ScoreNearestFormat(normalizedText);
    }

    private static string PreNormalize(string text)
    {
        var working = text.Replace('\u00A0', ' ').Replace('\u200B', ' ');
        if (LooksLikeHtml(working))
        {
            working = HtmlToMarkdown(working);
        }

        var rawLines = working.Split('\n');
        var outLines = new List<string>(rawLines.Length);
        var inFence = false;
        var fenceToken = string.Empty;

        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i].TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                var marker = trimmed[..3];
                if (!inFence)
                {
                    inFence = true;
                    fenceToken = marker;
                }
                else if (marker == fenceToken)
                {
                    inFence = false;
                    fenceToken = string.Empty;
                }
                outLines.Add(line);
                continue;
            }

            if (inFence)
            {
                outLines.Add(line);
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                if (outLines.Count > 0 && outLines[^1].Length > 0)
                {
                    outLines.Add(string.Empty);
                }
                continue;
            }

            // Convert tab-separated table runs (2+ consecutive lines with consistent >=2 columns).
            if (line.Contains('\t') && TryConsumeTsvTable(rawLines, ref i, out var tableLines))
            {
                if (outLines.Count > 0 && outLines[^1].Length > 0) outLines.Add(string.Empty);
                outLines.AddRange(tableLines);
                outLines.Add(string.Empty);
                continue;
            }

            outLines.Add(NormalizeLineMarkers(line));
        }

        while (outLines.Count > 0 && outLines[^1].Length == 0)
        {
            outLines.RemoveAt(outLines.Count - 1);
        }

        return string.Join('\n', outLines);
    }

    private static bool TryConsumeTsvTable(string[] lines, ref int index, out List<string> markdownTable)
    {
        markdownTable = [];
        var rows = new List<string[]>();
        var cursor = index;
        while (cursor < lines.Length && lines[cursor].Contains('\t'))
        {
            var cells = lines[cursor].Split('\t').Select(c => c.Trim().Replace("|", "\\|", StringComparison.Ordinal)).ToArray();
            if (cells.Length < 2 || cells.All(string.IsNullOrWhiteSpace)) break;
            rows.Add(cells);
            cursor++;
        }

        if (rows.Count < 2)
        {
            return false;
        }

        var width = rows.Max(r => r.Length);
        if (width < 2 || rows.Count(r => r.Length == width) < 2)
        {
            return false;
        }

        for (var r = 0; r < rows.Count; r++)
        {
            var padded = new string[width];
            for (var c = 0; c < width; c++)
            {
                padded[c] = c < rows[r].Length ? rows[r][c] : string.Empty;
            }
            markdownTable.Add("| " + string.Join(" | ", padded) + " |");
            if (r == 0)
            {
                markdownTable.Add("| " + string.Join(" | ", Enumerable.Repeat("---", width)) + " |");
            }
        }

        index = cursor - 1;
        return true;
    }

    private static string NormalizeLineMarkers(string line)
    {
        var leadingSpaces = CountLeadingSpaces(line);
        var indent = new string(' ', (leadingSpaces / 2) * 2);
        var body = line.TrimStart();

        if (DividerLinePattern().IsMatch(body))
        {
            return "---";
        }

        // Unicode or markdown checked/unchecked checkboxes.
        var checkedMatch = CheckedTaskPrefixPattern().Match(body);
        if (checkedMatch.Success)
        {
            return $"{indent}- [x] {checkedMatch.Groups["text"].Value.Trim()}";
        }

        var uncheckedMatch = UncheckedTaskPrefixPattern().Match(body);
        if (uncheckedMatch.Success)
        {
            return $"{indent}- [ ] {uncheckedMatch.Groups["text"].Value.Trim()}";
        }

        // Copied Unicode bullets (•, ◦, ▪, –, —, etc.)
        var bulletMatch = UnicodeBulletPattern().Match(body);
        if (bulletMatch.Success)
        {
            return $"{indent}- {bulletMatch.Groups["text"].Value.Trim()}";
        }

        // Standardize numbered markers: "1) foo" or "(1) foo" -> "1. foo"
        var parenNumber = ParenNumberPattern().Match(body);
        if (parenNumber.Success)
        {
            return $"{indent}{parenNumber.Groups["num"].Value}. {parenNumber.Groups["text"].Value.Trim()}";
        }

        // "Step 1: Do something" -> "1. Do something"
        var stepLine = StepPrefixPattern().Match(body);
        if (stepLine.Success)
        {
            return $"{indent}{stepLine.Groups["num"].Value}. {stepLine.Groups["text"].Value.Trim()}";
        }

        return indent + body;
    }

    private static string ScoreNearestFormat(string normalizedText)
    {
        var lines = normalizedText.Split('\n');
        var nonEmpty = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).ToList();
        if (nonEmpty.Count == 0) return SentinelDocumentFormats.StructuredNotes;

        var lower = normalizedText.ToLowerInvariant();
        var scores = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [SentinelDocumentFormats.MeetingNotes] = 0,
            [SentinelDocumentFormats.TodoList] = 0,
            [SentinelDocumentFormats.ProjectTracker] = 0,
            [SentinelDocumentFormats.Roadmap] = 0,
            [SentinelDocumentFormats.TechnicalGuide] = 0,
            [SentinelDocumentFormats.Article] = 0
        };

        // Meeting notes signals
        if (MeetingMetaPattern().IsMatch(lower)) scores[SentinelDocumentFormats.MeetingNotes] += 4;
        if (MeetingSectionPattern().IsMatch(lower)) scores[SentinelDocumentFormats.MeetingNotes] += 4;
        if (MeetingWordPattern().IsMatch(lower)) scores[SentinelDocumentFormats.MeetingNotes] += 2;

        // To-do list signals
        var taskLines = nonEmpty.Count(l => l.StartsWith("- [ ] ", StringComparison.Ordinal) || l.StartsWith("- [x] ", StringComparison.Ordinal));
        var listLines = nonEmpty.Count(l => l.StartsWith("- ", StringComparison.Ordinal) || NumberedLinePattern().IsMatch(l));
        if (taskLines >= 2) scores[SentinelDocumentFormats.TodoList] += 3;
        if (nonEmpty.Count >= 2 && (double)taskLines / nonEmpty.Count >= 0.45) scores[SentinelDocumentFormats.TodoList] += 4;
        if (TodoHeadingPattern().IsMatch(lower)) scores[SentinelDocumentFormats.TodoList] += 3;

        // Project tracker signals
        var trackerHits = ProjectTrackerPattern().Matches(lower)
            .Select(m => m.Value.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count();
        scores[SentinelDocumentFormats.ProjectTracker] += trackerHits * 2;

        // Roadmap signals
        var roadmapHits = RoadmapPattern().Matches(lower)
            .Select(m => m.Value.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count();
        scores[SentinelDocumentFormats.Roadmap] += roadmapHits * 2;
        if (RoadmapPhaseLinePattern().Matches(normalizedText).Count >= 2)
        {
            scores[SentinelDocumentFormats.Roadmap] += 4;
        }

        // Technical guide / SOP signals
        var techHits = TechnicalGuidePattern().Matches(lower)
            .Select(m => m.Value.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Count();
        scores[SentinelDocumentFormats.TechnicalGuide] += techHits * 2;
        var hasCode = normalizedText.Contains("```", StringComparison.Ordinal)
            || nonEmpty.Count(IsLikelyCodeOrCommandLine) >= 2;
        var numberedCount = nonEmpty.Count(l => NumberedLinePattern().IsMatch(l));
        if (hasCode) scores[SentinelDocumentFormats.TechnicalGuide] += 3;
        if (numberedCount >= 3) scores[SentinelDocumentFormats.TechnicalGuide] += 2;
        if (hasCode && numberedCount >= 2) scores[SentinelDocumentFormats.TechnicalGuide] += 2;

        // Article / Brief signals
        var longProseParagraphs = nonEmpty.Count(l =>
            l.Length >= 110
            && !l.StartsWith("- ", StringComparison.Ordinal)
            && !l.StartsWith("#", StringComparison.Ordinal)
            && !l.StartsWith("|", StringComparison.Ordinal)
            && !NumberedLinePattern().IsMatch(l)
            && !IsLikelyCodeOrCommandLine(l));
        if (longProseParagraphs >= 3 && (double)listLines / nonEmpty.Count < 0.35)
        {
            scores[SentinelDocumentFormats.Article] += 5;
        }
        else if (longProseParagraphs >= 2 && (double)listLines / nonEmpty.Count < 0.25)
        {
            scores[SentinelDocumentFormats.Article] += 3;
        }
        if (ArticlePattern().IsMatch(lower)) scores[SentinelDocumentFormats.Article] += 3;

        var best = scores
            .OrderByDescending(pair => pair.Value)
            .First();

        return best.Value >= 4 ? best.Key : SentinelDocumentFormats.StructuredNotes;
    }

    private static List<WikiBlock> BuildBlocks(string normalizedText, string formatKey)
    {
        var lines = normalizedText.Split('\n');
        var blocks = new List<WikiBlock>();
        var currentSection = string.Empty;
        var hasTopHeading = false;
        var seenContent = false;

        var pendingMetadata = new List<(string Key, string Value)>();

        void FlushMetadata()
        {
            if (pendingMetadata.Count == 0) return;

            if (formatKey is SentinelDocumentFormats.MeetingNotes or SentinelDocumentFormats.ProjectTracker
                && pendingMetadata.Count >= 2)
            {
                var spans = new List<WikiRichTextSpan>();
                for (var idx = 0; idx < pendingMetadata.Count; idx++)
                {
                    if (idx > 0) spans.Add(new WikiRichTextSpan(" · "));
                    spans.Add(new WikiRichTextSpan($"{pendingMetadata[idx].Key}: ", Bold: true));
                    spans.AddRange(ParseRichTextWithAutoLinks(pendingMetadata[idx].Value));
                }

                blocks.Add(new WikiBlock(
                    Guid.NewGuid(),
                    WikiBlockTypes.Callout,
                    0,
                    spans,
                    new Dictionary<string, string> { ["icon"] = formatKey == SentinelDocumentFormats.MeetingNotes ? "🗓️" : "📋" }));
            }
            else
            {
                foreach (var (key, value) in pendingMetadata)
                {
                    var spans = new List<WikiRichTextSpan> { new($"{key}: ", Bold: true) };
                    spans.AddRange(ParseRichTextWithAutoLinks(value));
                    blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, spans, new Dictionary<string, string>()));
                }
            }

            pendingMetadata.Clear();
            seenContent = true;
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
            {
                FlushMetadata();
                continue;
            }

            var indent = ComputeIndentLevel(rawLine);

            // 1. Fenced code or Mermaid diagram block
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                FlushMetadata();
                var fence = trimmed[..3];
                var language = trimmed[3..].Trim();
                var codeLines = new List<string>();
                while (++i < lines.Length && !lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal))
                {
                    codeLines.Add(lines[i]);
                }

                var codeText = string.Join('\n', codeLines);
                if (language.Equals("mermaid", StringComparison.OrdinalIgnoreCase))
                {
                    blocks.Add(new WikiBlock(
                        Guid.NewGuid(),
                        WikiBlockTypes.Diagram,
                        indent,
                        [new WikiRichTextSpan(codeText)],
                        new Dictionary<string, string>()));
                }
                else
                {
                    blocks.Add(new WikiBlock(
                        Guid.NewGuid(),
                        WikiBlockTypes.Code,
                        indent,
                        [new WikiRichTextSpan(codeText)],
                        new Dictionary<string, string> { ["language"] = language }));
                }

                seenContent = true;
                continue;
            }

            // 2. Markdown pipe table
            if (trimmed.StartsWith('|') && i + 1 < lines.Length && TableSeparatorPattern().IsMatch(lines[i + 1].Trim()))
            {
                FlushMetadata();
                var tableLines = new List<string> { lines[i], lines[i + 1] };
                i += 2;
                while (i < lines.Length && lines[i].Trim().StartsWith('|'))
                {
                    tableLines.Add(lines[i]);
                    i++;
                }
                i--;
                var parsedTable = NotionMarkdownBlockParser.Parse(string.Join('\n', tableLines));
                blocks.AddRange(parsedTable);
                seenContent = true;
                continue;
            }

            // 3. Divider
            if (trimmed is "---" or "***" or "___")
            {
                FlushMetadata();
                blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Divider, 0, [], new Dictionary<string, string>()));
                seenContent = true;
                continue;
            }

            // 4. Explicit Markdown headings (# / ## / ###)
            var mdHeading = MarkdownHeadingPattern().Match(trimmed);
            if (mdHeading.Success)
            {
                FlushMetadata();
                var level = mdHeading.Groups["hashes"].Length;
                var headingText = mdHeading.Groups["text"].Value.Trim();
                var type = level switch
                {
                    1 => WikiBlockTypes.Heading1,
                    2 => WikiBlockTypes.Heading2,
                    _ => WikiBlockTypes.Heading3
                };
                if (level == 1) hasTopHeading = true;
                currentSection = headingText;
                blocks.Add(CreateRichBlock(type, headingText, 0));
                seenContent = true;
                continue;
            }

            // 5. Blockquote (> ...)
            if (trimmed.StartsWith('>'))
            {
                FlushMetadata();
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    quoteLines.Add(lines[i].TrimStart()[1..].TrimStart());
                    i++;
                }
                i--;
                blocks.Add(CreateRichBlock(WikiBlockTypes.Quote, string.Join('\n', quoteLines).Trim(), indent));
                seenContent = true;
                continue;
            }

            // 6. Callout prefixes (Note:, Tip:, Warning:, Caution:, Important:, TL;DR:, Key takeaway:)
            var calloutMatch = CalloutPrefixPattern().Match(trimmed);
            if (calloutMatch.Success)
            {
                FlushMetadata();
                var kind = calloutMatch.Groups["kind"].Value.Trim();
                var body = calloutMatch.Groups["body"].Value.Trim();
                var icon = kind.ToLowerInvariant() switch
                {
                    "warning" or "caution" or "danger" or "blocker" or "risk" => "⚠️",
                    "tip" or "hint" or "pro tip" => "💡",
                    "important" or "key takeaway" or "takeaway" or "tl;dr" or "tldr" => "📌",
                    _ => "ℹ️"
                };
                var spans = new List<WikiRichTextSpan> { new($"{ToSentenceCaseLabel(kind)}: ", Bold: true) };
                spans.AddRange(ParseRichTextWithAutoLinks(body));
                blocks.Add(new WikiBlock(
                    Guid.NewGuid(),
                    WikiBlockTypes.Callout,
                    indent,
                    spans,
                    new Dictionary<string, string> { ["icon"] = icon }));
                seenContent = true;
                continue;
            }

            // 7. Key: Value metadata lines near the top of the document (e.g. Date:, Attendees:, Goal:, Status:)
            if (!seenContent || pendingMetadata.Count > 0 || (hasTopHeading && blocks.Count <= 2))
            {
                var metaMatch = MetadataLinePattern().Match(trimmed);
                if (metaMatch.Success && MetadataKeys.Contains(metaMatch.Groups["key"].Value.Trim()))
                {
                    var key = ToSentenceCaseLabel(metaMatch.Groups["key"].Value.Trim());
                    var value = metaMatch.Groups["value"].Value.Trim();
                    if (value.Length > 0)
                    {
                        pendingMetadata.Add((key, value));
                        continue;
                    }
                }
            }

            FlushMetadata();

            // 8. Implicit code/command block run in Technical guide (or obvious shell/SQL commands)
            if (IsLikelyCodeOrCommandLine(trimmed)
                && (formatKey == SentinelDocumentFormats.TechnicalGuide || LooksLikeMultiLineCodeRun(lines, i)))
            {
                var codeLines = new List<string>();
                while (i < lines.Length && !string.IsNullOrWhiteSpace(lines[i]) && IsLikelyCodeOrCommandLine(lines[i].Trim()))
                {
                    codeLines.Add(lines[i].TrimEnd());
                    i++;
                }
                i--;
                var language = GuessCodeLanguage(codeLines);
                blocks.Add(new WikiBlock(
                    Guid.NewGuid(),
                    WikiBlockTypes.Code,
                    indent,
                    [new WikiRichTextSpan(string.Join('\n', codeLines))],
                    new Dictionary<string, string> { ["language"] = language }));
                seenContent = true;
                continue;
            }

            // 9. Explicit checkboxes (- [ ] / - [x])
            if (trimmed.StartsWith("- [ ] ", StringComparison.Ordinal) || trimmed.StartsWith("- [x] ", StringComparison.OrdinalIgnoreCase))
            {
                var isChecked = trimmed[3] is 'x' or 'X';
                var taskText = trimmed[6..].Trim();
                blocks.Add(CreateToDoBlock(taskText, isChecked, indent));
                seenContent = true;
                continue;
            }

            // 10. Bulleted list items (- ...)
            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                var itemText = trimmed[2..].Trim();
                blocks.Add(CreateListItemForContext(itemText, indent, formatKey, currentSection, isNumbered: false));
                seenContent = true;
                continue;
            }

            // 11. Numbered list items (1. ...)
            var numberedMatch = NumberedLinePattern().Match(trimmed);
            if (numberedMatch.Success)
            {
                var itemText = numberedMatch.Groups["text"].Value.Trim();
                blocks.Add(CreateListItemForContext(itemText, indent, formatKey, currentSection, isNumbered: true));
                seenContent = true;
                continue;
            }

            // 12. Implied headings (Title at top, ALL-CAPS headers, "Section:" headers, short standalone headings)
            if (TryDetectImpliedHeading(lines, i, trimmed, !seenContent && !hasTopHeading, out var headingLevel, out var cleanedHeading))
            {
                var type = headingLevel switch
                {
                    1 => WikiBlockTypes.Heading1,
                    2 => WikiBlockTypes.Heading2,
                    _ => WikiBlockTypes.Heading3
                };
                if (headingLevel == 1) hasTopHeading = true;
                currentSection = cleanedHeading;
                blocks.Add(CreateRichBlock(type, cleanedHeading, 0));
                seenContent = true;
                continue;
            }

            // 13. Format-aware promotion of short standalone lines inside task/step/list sections
            if (IsActionSection(currentSection) && formatKey is SentinelDocumentFormats.MeetingNotes or SentinelDocumentFormats.ProjectTracker or SentinelDocumentFormats.TodoList
                && trimmed.Length <= 160)
            {
                blocks.Add(CreateToDoBlock(trimmed, isChecked: false, indent));
                seenContent = true;
                continue;
            }

            if (formatKey == SentinelDocumentFormats.TodoList && trimmed.Length <= 140 && !trimmed.EndsWith('.'))
            {
                blocks.Add(CreateToDoBlock(trimmed, isChecked: false, indent));
                seenContent = true;
                continue;
            }

            if (formatKey == SentinelDocumentFormats.TechnicalGuide && IsStepSection(currentSection) && trimmed.Length <= 180)
            {
                blocks.Add(CreateRichBlock(WikiBlockTypes.NumberedListItem, trimmed, indent));
                seenContent = true;
                continue;
            }

            if (formatKey == SentinelDocumentFormats.Roadmap && !string.IsNullOrEmpty(currentSection) && trimmed.Length <= 160)
            {
                blocks.Add(CreateRichBlock(WikiBlockTypes.BulletedListItem, trimmed, indent));
                seenContent = true;
                continue;
            }

            // 14. Standard prose paragraph (merge consecutive soft-wrapped plain lines only when not distinct items)
            var paragraphParts = new List<string> { trimmed };
            while (i + 1 < lines.Length && ShouldJoinAsSoftWrap(lines, i, trimmed))
            {
                i++;
                var nextTrimmed = lines[i].Trim();
                paragraphParts.Add(nextTrimmed);
                trimmed = nextTrimmed;
            }

            blocks.Add(CreateRichBlock(WikiBlockTypes.Paragraph, string.Join(" ", paragraphParts), indent));
            seenContent = true;
        }

        FlushMetadata();
        return blocks;
    }

    private static WikiBlock CreateListItemForContext(string itemText, int indent, string formatKey, string currentSection, bool isNumbered)
    {
        if (formatKey == SentinelDocumentFormats.TodoList
            || (IsActionSection(currentSection)
                && formatKey is SentinelDocumentFormats.MeetingNotes or SentinelDocumentFormats.ProjectTracker))
        {
            return CreateToDoBlock(itemText, isChecked: false, indent);
        }

        if (formatKey == SentinelDocumentFormats.TechnicalGuide && IsStepSection(currentSection))
        {
            return CreateRichBlock(WikiBlockTypes.NumberedListItem, itemText, indent);
        }

        return CreateRichBlock(
            isNumbered ? WikiBlockTypes.NumberedListItem : WikiBlockTypes.BulletedListItem,
            itemText,
            indent);
    }

    private static bool TryDetectImpliedHeading(
        string[] lines,
        int index,
        string trimmed,
        bool isFirstContentLine,
        out int level,
        out string headingText)
    {
        level = 2;
        headingText = trimmed;

        if (trimmed.Length is < 2 or > 90) return false;
        if (trimmed.Contains("http://", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("https://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var nextNonEmpty = NextNonEmptyLine(lines, index + 1);
        var prevIsBlankOrStart = index == 0 || string.IsNullOrWhiteSpace(lines[index - 1]);

        // Bold-only standalone line like "**Milestones**" -> heading
        var boldOnly = BoldOnlyHeadingPattern().Match(trimmed);
        if (boldOnly.Success && nextNonEmpty is not null)
        {
            headingText = boldOnly.Groups["text"].Value.Trim().TrimEnd(':');
            level = isFirstContentLine ? 1 : 2;
            return headingText.Length >= 2;
        }

        // Trailing colon section header like "Agenda:" or "Action items:" (no value after the colon)
        if (trimmed.EndsWith(':') && !trimmed.Contains(": ") && trimmed.Length <= 65 && nextNonEmpty is not null)
        {
            var withoutColon = trimmed[..^1].Trim();
            if (withoutColon.Length >= 2 && WordCount(withoutColon) <= 8)
            {
                headingText = IsAllCaps(withoutColon) ? ToSentenceCaseLabel(withoutColon) : withoutColon;
                level = isFirstContentLine && !KnownSectionHeadings.Contains(withoutColon) ? 1 : 2;
                return true;
            }
        }

        // ALL-CAPS standalone heading like "ACTION ITEMS" or "EXECUTIVE SUMMARY"
        if (IsAllCaps(trimmed) && trimmed.Length <= 65 && WordCount(trimmed) <= 8 && nextNonEmpty is not null)
        {
            headingText = ToSentenceCaseLabel(trimmed.TrimEnd(':'));
            level = isFirstContentLine ? 1 : 2;
            return true;
        }

        // Known Sentinel section heading (e.g., "Agenda", "Milestones", "Now", "Q1 2026", "Phase 1")
        if (KnownSectionHeadings.Contains(trimmed) || RoadmapPhaseLinePattern().IsMatch(trimmed))
        {
            if (nextNonEmpty is not null)
            {
                headingText = trimmed;
                level = 2;
                return true;
            }
        }

        // First line of pasted document acting as a title (short, no terminal sentence punctuation, followed by content)
        if (isFirstContentLine
            && trimmed.Length <= 85
            && WordCount(trimmed) <= 12
            && !EndsWithSentencePunctuation(trimmed)
            && !MetadataLinePattern().IsMatch(trimmed)
            && nextNonEmpty is not null)
        {
            headingText = trimmed;
            level = 1;
            return true;
        }

        // Short standalone title-like heading preceded by blank line and followed by a paragraph or list
        if (prevIsBlankOrStart
            && nextNonEmpty is not null
            && trimmed.Length <= 55
            && WordCount(trimmed) <= 7
            && !EndsWithSentencePunctuation(trimmed)
            && !MetadataLinePattern().IsMatch(trimmed)
            && char.IsUpper(trimmed[0])
            && (nextNonEmpty.StartsWith("- ", StringComparison.Ordinal)
                || NumberedLinePattern().IsMatch(nextNonEmpty)
                || nextNonEmpty.Length >= 70))
        {
            headingText = trimmed;
            level = 2;
            return true;
        }

        return false;
    }

    private static bool ShouldJoinAsSoftWrap(string[] lines, int index, string currentTrimmed)
    {
        var nextRaw = lines[index + 1];
        var next = nextRaw.Trim();
        if (next.Length == 0) return false;
        if (next.StartsWith('#') || next.StartsWith("- ", StringComparison.Ordinal)
            || next.StartsWith('>') || next.StartsWith('|')
            || next.StartsWith("```", StringComparison.Ordinal) || next.StartsWith("~~~", StringComparison.Ordinal)
            || next is "---" or "***" or "___"
            || NumberedLinePattern().IsMatch(next)
            || CalloutPrefixPattern().IsMatch(next)
            || KnownSectionHeadings.Contains(next.TrimEnd(':'))
            || IsAllCaps(next)
            || BoldOnlyHeadingPattern().IsMatch(next)
            || MetadataLinePattern().IsMatch(next)
            || IsLikelyCodeOrCommandLine(next))
        {
            return false;
        }

        // Only merge lines that genuinely look like hard-wrapped prose (e.g., copied from PDF/email):
        // current line is fairly long and didn't end cleanly on a short list-like phrase.
        return currentTrimmed.Length >= 55 && !EndsWithSentencePunctuation(currentTrimmed);
    }

    private static string? NextNonEmptyLine(string[] lines, int startIndex)
    {
        for (var i = startIndex; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return null;
    }

    private static bool IsActionSection(string section) =>
        !string.IsNullOrWhiteSpace(section) && ActionSectionHeadings.Contains(section.Trim());

    private static bool IsStepSection(string section) =>
        !string.IsNullOrWhiteSpace(section) && StepSectionHeadings.Contains(section.Trim());

    private static bool IsAllCaps(string value)
    {
        var letters = value.Where(char.IsLetter).ToList();
        return letters.Count >= 3 && letters.All(char.IsUpper);
    }

    private static bool EndsWithSentencePunctuation(string value) =>
        value.EndsWith('.') || value.EndsWith('!') || value.EndsWith('?') || value.EndsWith(';');

    private static int WordCount(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        foreach (var ch in line)
        {
            if (ch == ' ') count++;
            else if (ch == '\t') count += 4;
            else break;
        }
        return count;
    }

    private static int ComputeIndentLevel(string line)
    {
        var spaces = CountLeadingSpaces(line);
        return spaces <= 1 ? 0 : Math.Min(4, (spaces + 1) / 2);
    }

    private static bool IsLikelyCodeOrCommandLine(string trimmed) =>
        CommandLinePattern().IsMatch(trimmed) || CodeSyntaxLinePattern().IsMatch(trimmed);

    private static bool LooksLikeMultiLineCodeRun(string[] lines, int startIndex) =>
        startIndex + 1 < lines.Length
        && !string.IsNullOrWhiteSpace(lines[startIndex + 1])
        && IsLikelyCodeOrCommandLine(lines[startIndex + 1].Trim());

    private static string GuessCodeLanguage(IReadOnlyList<string> codeLines)
    {
        var sample = string.Join('\n', codeLines);
        if (SqlCodePattern().IsMatch(sample)) return "sql";
        if (ShellCodePattern().IsMatch(sample)) return "bash";
        if (CSharpCodePattern().IsMatch(sample)) return "csharp";
        if (sample.TrimStart().StartsWith('{') || sample.TrimStart().StartsWith('[')) return "json";
        return string.Empty;
    }

    private static string ToSentenceCaseLabel(string text)
    {
        var clean = text.Trim();
        if (clean.Length == 0) return clean;
        if (clean.Equals("tl;dr", StringComparison.OrdinalIgnoreCase) || clean.Equals("tldr", StringComparison.OrdinalIgnoreCase))
        {
            return "TL;DR";
        }

        var lower = clean.ToLowerInvariant();
        return char.ToUpper(lower[0], CultureInfo.InvariantCulture) + lower[1..];
    }

    private static WikiBlock CreateBlock(string type, string plainText, int indent = 0) => new(
        Guid.NewGuid(),
        type,
        indent,
        string.IsNullOrEmpty(plainText) ? [] : [new WikiRichTextSpan(plainText)],
        new Dictionary<string, string>());

    private static WikiBlock CreateRichBlock(string type, string markdownInline, int indent) => new(
        Guid.NewGuid(),
        type,
        indent,
        ParseRichTextWithAutoLinks(markdownInline),
        new Dictionary<string, string>());

    private static WikiBlock CreateToDoBlock(string markdownInline, bool isChecked, int indent) => new(
        Guid.NewGuid(),
        WikiBlockTypes.ToDo,
        indent,
        ParseRichTextWithAutoLinks(markdownInline),
        new Dictionary<string, string> { ["checked"] = isChecked ? "true" : "false" });

    private static IReadOnlyList<WikiRichTextSpan> ParseRichTextWithAutoLinks(string markdownInline)
    {
        if (string.IsNullOrEmpty(markdownInline)) return [];

        // Reuse Sentinel's NotionMarkdownBlockParser inline parser by parsing a single paragraph,
        // then upgrade any bare http(s):// URLs inside plain spans into clickable links.
        var parsed = NotionMarkdownBlockParser.Parse(markdownInline);
        var spans = parsed.Count == 1
            ? parsed[0].RichText
            : [new WikiRichTextSpan(markdownInline)];

        var result = new List<WikiRichTextSpan>(spans.Count);
        foreach (var span in spans)
        {
            if (span.Code || !string.IsNullOrEmpty(span.Link) || !span.Text.Contains("://", StringComparison.Ordinal))
            {
                result.Add(span);
                continue;
            }

            var lastIndex = 0;
            foreach (Match match in BareUrlPattern().Matches(span.Text))
            {
                if (match.Index > lastIndex)
                {
                    result.Add(span with { Text = span.Text[lastIndex..match.Index] });
                }

                var rawUrl = match.Value;
                var trimmedUrl = rawUrl.TrimEnd('.', ',', ';', ')', ']');
                var trailing = rawUrl[trimmedUrl.Length..];
                if (Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    result.Add(span with { Text = trimmedUrl, Link = uri.AbsoluteUri });
                    if (trailing.Length > 0)
                    {
                        result.Add(span with { Text = trailing });
                    }
                }
                else
                {
                    result.Add(span with { Text = rawUrl });
                }

                lastIndex = match.Index + match.Length;
            }

            if (lastIndex < span.Text.Length)
            {
                result.Add(span with { Text = span.Text[lastIndex..] });
            }
        }

        return result;
    }

    private static string BuildSummary(string formatLabel, IReadOnlyList<WikiBlock> blocks)
    {
        var headings = blocks.Count(b => b.Type is WikiBlockTypes.Heading1 or WikiBlockTypes.Heading2 or WikiBlockTypes.Heading3);
        var todos = blocks.Count(b => b.Type == WikiBlockTypes.ToDo);
        var lists = blocks.Count(b => b.Type is WikiBlockTypes.BulletedListItem or WikiBlockTypes.NumberedListItem);
        var details = new List<string>();
        if (headings > 0) details.Add($"{headings} heading{(headings == 1 ? "" : "s")}");
        if (todos > 0) details.Add($"{todos} to-do{(todos == 1 ? "" : "s")}");
        if (lists > 0) details.Add($"{lists} list item{(lists == 1 ? "" : "s")}");

        return details.Count == 0
            ? $"Formatted as {formatLabel} · {blocks.Count} block{(blocks.Count == 1 ? "" : "s")}"
            : $"Formatted as {formatLabel} · {blocks.Count} block{(blocks.Count == 1 ? "" : "s")} ({string.Join(", ", details)})";
    }

    private static bool LooksLikeHtml(string text)
    {
        var opens = HtmlKnownTagPattern().Matches(text).Count;
        return opens >= 2 || (opens == 1 && HtmlClosingTagPattern().IsMatch(text));
    }

    private static string HtmlToMarkdown(string html)
    {
        var text = HtmlDroppedPattern().Replace(html, string.Empty);
        var kept = new List<string>();

        text = HtmlPrePattern().Replace(text, match =>
        {
            var code = WebUtility.HtmlDecode(HtmlAnyTagPattern().Replace(match.Groups[1].Value, string.Empty)).Trim('\n');
            kept.Add($"```\n{code}\n```");
            return $"\n\n\u0001{kept.Count - 1}\u0001\n\n";
        });
        text = HtmlListItemEndPattern().Replace(text, string.Empty);
        text = HtmlOrderedListPattern().Replace(text, match =>
        {
            var num = 0;
            return "\n" + HtmlListItemPattern().Replace(match.Groups[1].Value, _ => $"\n{++num}. ") + "\n";
        });
        text = HtmlListItemPattern().Replace(text, "\n- ");
        text = HtmlHeadingPattern().Replace(text, match =>
            $"\n\n{new string('#', match.Groups[1].Value[0] - '0')} {ConvertInlineHtml(match.Groups[2].Value).Trim()}\n\n");
        text = HtmlBlockquotePattern().Replace(text, match =>
            "\n\n" + string.Join('\n', ConvertInlineHtml(match.Groups[1].Value).Trim().Split('\n').Select(line => "> " + line.Trim())) + "\n\n");
        text = ConvertInlineHtml(text);
        text = HtmlBreakPattern().Replace(text, "\n");
        text = HtmlRulePattern().Replace(text, "\n\n---\n\n");
        text = HtmlBlockTagPattern().Replace(text, "\n\n");
        text = HtmlAnyTagPattern().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');
        text = HtmlBlankRunsPattern().Replace(text, "\n\n").Trim();
        return HtmlKeptPattern().Replace(text, match => kept[int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)]);
    }

    private static string ConvertInlineHtml(string html)
    {
        var text = HtmlStrongPattern().Replace(html, m => WrapInline(m.Groups[2].Value, "**"));
        text = HtmlEmPattern().Replace(text, m => WrapInline(m.Groups[2].Value, "*"));
        text = HtmlStrikePattern().Replace(text, m => WrapInline(m.Groups[2].Value, "~~"));
        text = HtmlCodePattern().Replace(text, m => "`" + m.Groups[1].Value + "`");
        return HtmlAnchorPattern().Replace(text, m =>
        {
            var url = WebUtility.HtmlDecode(m.Groups[1].Value);
            var label = HtmlAnyTagPattern().Replace(m.Groups[2].Value, string.Empty).Trim();
            if (label.Length == 0) return string.Empty;
            return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                ? $"[{label}]({url})"
                : label;
        });
    }

    private static string WrapInline(string inner, string mark) =>
        inner.Trim().Length == 0 ? inner : $"{mark}{inner.Trim()}{mark}";

    [GeneratedRegex(@"^([-*_—–=])\1{2,}$")]
    private static partial Regex DividerLinePattern();

    [GeneratedRegex(@"^(?:[-*+•◦▪]?\s*)?(?:\[[xX]\]|[☑✅✓]|DONE:)\s*(?<text>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CheckedTaskPrefixPattern();

    [GeneratedRegex(@"^(?:[-*+•◦▪]?\s*)?(?:\[\s?\]|[☐□]|(?:TODO|TO-DO|ACTION ITEM|ACTION|TASK|FOLLOW[\s-]?UP):)\s*(?<text>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex UncheckedTaskPrefixPattern();

    [GeneratedRegex(@"^(?:[•◦▪▫‣⁃●○■□–—*]|\+)\s+(?<text>.+)$")]
    private static partial Regex UnicodeBulletPattern();

    [GeneratedRegex(@"^(?:\((?<num>\d{1,3})\)|(?<num>\d{1,3})\))\s+(?<text>.+)$")]
    private static partial Regex ParenNumberPattern();

    [GeneratedRegex(@"^Step\s+(?<num>\d{1,3})\s*[:.\-]\s*(?<text>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex StepPrefixPattern();

    [GeneratedRegex(@"^(?<num>\d{1,3})\.\s+(?<text>.+)$")]
    private static partial Regex NumberedLinePattern();

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<text>.+)$")]
    private static partial Regex MarkdownHeadingPattern();

    [GeneratedRegex(@"^\|(?:\s*:?-{3,}:?\s*\|)+\s*$")]
    private static partial Regex TableSeparatorPattern();

    [GeneratedRegex(@"^(?<kind>note|tip|pro tip|hint|warning|caution|danger|important|info|tl;dr|tldr|key takeaway|takeaway)\s*:\s*(?<body>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CalloutPrefixPattern();

    [GeneratedRegex(@"^(?<key>[A-Za-z][A-Za-z0-9 /_-]{1,22})\s*:\s+(?<value>.+)$")]
    private static partial Regex MetadataLinePattern();

    [GeneratedRegex(@"^\*\*(?<text>[^*\n]{2,80})\*\*[:]?$")]
    private static partial Regex BoldOnlyHeadingPattern();

    [GeneratedRegex(@"https?://[^\s<>)\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex BareUrlPattern();

    [GeneratedRegex(@"\b(?:attendees|participants|facilitator|date|location)\s*:", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingMetaPattern();

    [GeneratedRegex(@"\b(?:agenda|action items|decisions|follow-?ups|minutes)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingSectionPattern();

    [GeneratedRegex(@"\b(?:meeting|standup|sync|retro|retrospective|kickoff|1:1|one-on-one)\b", RegexOptions.IgnoreCase)]
    private static partial Regex MeetingWordPattern();

    [GeneratedRegex(@"\b(?:to-?do|checklist|today|this week|later|backlog|errands|tasks)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TodoHeadingPattern();

    [GeneratedRegex(@"\b(?:milestones?|deliverables?|risks?|blockers?|dependencies|success metrics|kpi|objective|scope|requirements|project tracker|owner)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectTrackerPattern();

    [GeneratedRegex(@"\b(?:roadmap|horizon|upcoming|planned|shipped|q[1-4](?:\s+\d{4})?|phase\s+\d+|now|next|later)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RoadmapPattern();

    [GeneratedRegex(@"^(?:#{1,3}\s+)?(?:Now|Next|Later|Q[1-4](?:\s+\d{4})?|Phase\s+\d+(?:\s*[:\-].*)?|H[12]\s+\d{4})\s*:?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RoadmapPhaseLinePattern();

    [GeneratedRegex(@"\b(?:prerequisites?|install(?:ation)?|configure|configuration|troubleshooting|runbook|procedure|pitfalls|verification|step\s+\d+|command|cli)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TechnicalGuidePattern();

    [GeneratedRegex(@"\b(?:executive summary|background|what happened|what it means|key takeaways|conclusion|references)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ArticlePattern();

    [GeneratedRegex(@"^(?:\$\s+\S+|(?:dotnet|git|docker|npm|npx|yarn|pnpm|curl|ssh|scp|kubectl|python3?|pip|brew|az|aws|gcloud)\s+\S+|(?:SELECT|INSERT|UPDATE|DELETE|CREATE\s+TABLE|ALTER\s+TABLE)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex CommandLinePattern();

    [GeneratedRegex(@"^(?:public|private|internal|sealed|static|async|using\s+[A-Z][\w.]+;|namespace\s+[A-Z]|var\s+\w+\s*=|const\s+\w+\s*=|function\s+\w+\(|def\s+\w+\(|class\s+[A-Z]\w*)", RegexOptions.None)]
    private static partial Regex CodeSyntaxLinePattern();

    [GeneratedRegex(@"\b(?:SELECT|INSERT|UPDATE|DELETE|CREATE\s+TABLE|ALTER\s+TABLE)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SqlCodePattern();

    [GeneratedRegex(@"(?:^\$\s|\b(?:dotnet|git|docker|npm|curl|ssh|kubectl|brew|python3?)\s)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ShellCodePattern();

    [GeneratedRegex(@"\b(?:namespace|using\s+System|public\s+(?:sealed\s+)?(?:class|record|interface|async)|var\s+\w+\s*=)\b")]
    private static partial Regex CSharpCodePattern();

    [GeneratedRegex(@"<(?:p|br|div|span|b|strong|i|em|u|s|del|strike|h[1-6]|ul|ol|li|a|code|pre|blockquote|table|hr)\b[^>]*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlKnownTagPattern();

    [GeneratedRegex(@"</(?:p|div|span|b|strong|i|em|u|s|del|strike|h[1-6]|ul|ol|li|a|code|pre|blockquote|table)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlClosingTagPattern();

    [GeneratedRegex(@"<!--.*?-->|<(script|style|head|template|noscript)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlDroppedPattern();

    [GeneratedRegex(@"<pre\b[^>]*>(.*?)</pre\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlPrePattern();

    [GeneratedRegex(@"<ol\b[^>]*>(.*?)</ol\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlOrderedListPattern();

    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlListItemPattern();

    [GeneratedRegex(@"</li\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlListItemEndPattern();

    [GeneratedRegex(@"<h([1-6])\b[^>]*>(.*?)</h\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlHeadingPattern();

    [GeneratedRegex(@"<blockquote\b[^>]*>(.*?)</blockquote\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlBlockquotePattern();

    [GeneratedRegex(@"<(strong|b)\b[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlStrongPattern();

    [GeneratedRegex(@"<(em|i)\b[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlEmPattern();

    [GeneratedRegex(@"<(s|del|strike)\b[^>]*>(.*?)</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlStrikePattern();

    [GeneratedRegex(@"<code\b[^>]*>(.*?)</code\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlCodePattern();

    [GeneratedRegex(@"<a\b[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlAnchorPattern();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakPattern();

    [GeneratedRegex(@"<hr\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlRulePattern();

    [GeneratedRegex(@"</?(?:p|div|section|article|header|footer|ul|ol|table|thead|tbody|tr|td|th)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBlockTagPattern();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlAnyTagPattern();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex HtmlBlankRunsPattern();

    [GeneratedRegex(@"\u0001(\d+)\u0001")]
    private static partial Regex HtmlKeptPattern();
}
