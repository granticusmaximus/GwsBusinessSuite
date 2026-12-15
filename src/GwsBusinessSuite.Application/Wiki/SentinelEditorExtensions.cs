using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Workspace &amp; Editor P2/P3 capabilities (15-12-26):
/// - F-010 Custom workspace emoji
/// - F-039 Audio recording blocks
/// - F-040 Footnotes panel extraction
/// - F-041 Merge and split notes
/// - F-043 Card styling configuration
/// - F-504 All vault properties inventory
/// - F-506 Random note picker
/// - F-509 Unique timestamped note creator
/// - F-611 Done time metadata
/// - F-612 Map done state to field
/// - F-613 Derived node title
/// </summary>
public sealed record SentinelCustomEmoji(string Shortcode, string Value, string? ImageUrl = null);

public static class SentinelCustomEmojiRegistry
{
    public const int MaxCustomEmojis = 100;

    public static IReadOnlyList<SentinelCustomEmoji> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root || root["emojis"] is not JsonArray arr) return [];
            var list = new List<SentinelCustomEmoji>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr.OfType<JsonObject>())
            {
                var code = NormalizeShortcode(item["shortcode"]?.GetValue<string>());
                var value = (item["value"]?.GetValue<string>() ?? string.Empty).Trim();
                var imageUrl = WikiBlockHtmlRenderer.GetSafeLink(item["imageUrl"]?.GetValue<string>());
                if (code.Length == 0 || (value.Length == 0 && imageUrl is null) || !seen.Add(code)) continue;
                list.Add(new SentinelCustomEmoji(code, value, imageUrl));
                if (list.Count >= MaxCustomEmojis) break;
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string Serialize(IEnumerable<SentinelCustomEmoji> emojis)
    {
        var arr = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in emojis)
        {
            var code = NormalizeShortcode(e.Shortcode);
            var val = (e.Value ?? string.Empty).Trim();
            var img = WikiBlockHtmlRenderer.GetSafeLink(e.ImageUrl);
            if (code.Length == 0 || (val.Length == 0 && img is null) || !seen.Add(code)) continue;
            var obj = new JsonObject { ["shortcode"] = code, ["value"] = val };
            if (img is not null) obj["imageUrl"] = img;
            arr.Add(obj);
            if (arr.Count >= MaxCustomEmojis) break;
        }
        return new JsonObject { ["emojis"] = arr }.ToJsonString();
    }

    public static IReadOnlyList<SentinelCustomEmoji> Add(
        IReadOnlyList<SentinelCustomEmoji> existing,
        string shortcode,
        string value,
        string? imageUrl = null)
    {
        var normalized = NormalizeShortcode(shortcode);
        if (normalized.Length == 0) throw new ArgumentException("Enter a shortcode for the custom emoji.");
        var safeImg = WikiBlockHtmlRenderer.GetSafeLink(imageUrl);
        var cleanVal = (value ?? string.Empty).Trim();
        if (cleanVal.Length == 0 && safeImg is null) throw new ArgumentException("Provide an emoji glyph or safe image URL.");

        var list = existing.Where(e => !e.Shortcode.Equals(normalized, StringComparison.OrdinalIgnoreCase)).ToList();
        if (list.Count >= MaxCustomEmojis) throw new InvalidOperationException($"At most {MaxCustomEmojis} custom emojis can be saved.");
        list.Add(new SentinelCustomEmoji(normalized, cleanVal.Length > 0 ? cleanVal : $":{normalized}:", safeImg));
        return list;
    }

    public static IReadOnlyList<SentinelCustomEmoji> Remove(IReadOnlyList<SentinelCustomEmoji> existing, string shortcode)
    {
        var normalized = NormalizeShortcode(shortcode);
        return existing.Where(e => !e.Shortcode.Equals(normalized, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static IReadOnlyList<SentinelEmoji> MergeWithBuiltIn(IReadOnlyList<SentinelCustomEmoji> custom) =>
        custom.Select(c => new SentinelEmoji(c.Value, c.Shortcode, "custom workspace", "Custom"))
            .Concat(SentinelEmojis.All)
            .ToList();

    public static string NormalizeShortcode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var clean = raw.Trim().Trim(':').ToLowerInvariant();
        return new string(clean.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_').Take(32).ToArray());
    }
}

// F-039: Audio recording block helper.
public static class SentinelAudioRecording
{
    public static WikiBlock CreateAudioBlock(string url, string? caption = null, int? durationSeconds = null)
    {
        var trimmed = (url ?? string.Empty).Trim();
        var safeUrl = trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal)
            ? trimmed
            : WikiBlockHtmlRenderer.GetSafeLink(trimmed);
        if (string.IsNullOrWhiteSpace(safeUrl))
            throw new ArgumentException("Provide a valid audio URL.");
        var props = new Dictionary<string, string>
        {
            ["url"] = safeUrl,
            ["recorded"] = "true"
        };
        if (!string.IsNullOrWhiteSpace(caption)) props["caption"] = caption.Trim();
        if (durationSeconds is > 0) props["durationSeconds"] = durationSeconds.Value.ToString(CultureInfo.InvariantCulture);
        return new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Audio, 0,
            string.IsNullOrWhiteSpace(caption) ? [] : [new WikiRichTextSpan(caption.Trim())], props);
    }
}

// F-040: Footnotes panel extraction (supports [^key] inline refs and [^key]: footnote definitions).
public sealed record SentinelFootnote(int Number, string Key, string Text, Guid? DefinitionBlockId, int ReferenceCount);

public static partial class SentinelFootnotes
{
    public static IReadOnlyList<SentinelFootnote> Extract(IReadOnlyList<WikiBlock> blocks)
    {
        var definitions = new Dictionary<string, (string Text, Guid BlockId)>(StringComparer.OrdinalIgnoreCase);
        var refCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var block in blocks)
        {
            var text = block.PlainText.Trim();
            if (text.Length == 0) continue;

            var defMatch = DefinitionPattern().Match(text);
            if (defMatch.Success)
            {
                var key = defMatch.Groups[1].Value.Trim();
                var body = defMatch.Groups[2].Value.Trim();
                definitions[key] = (body, block.Id);
                if (seen.Add(key)) order.Add(key);
                continue;
            }

            foreach (Match refMatch in ReferencePattern().Matches(text))
            {
                var key = refMatch.Groups[1].Value.Trim();
                refCounts[key] = refCounts.GetValueOrDefault(key) + 1;
                if (seen.Add(key)) order.Add(key);
            }
        }

        var result = new List<SentinelFootnote>(order.Count);
        for (var i = 0; i < order.Count; i++)
        {
            var key = order[i];
            definitions.TryGetValue(key, out var def);
            result.Add(new SentinelFootnote(
                i + 1,
                key,
                def.Text ?? string.Empty,
                def.BlockId == Guid.Empty ? null : def.BlockId,
                refCounts.GetValueOrDefault(key)));
        }
        return result;
    }

    [GeneratedRegex(@"^\[\^([A-Za-z0-9_-]{1,32})\]:\s*(.+)$")]
    private static partial Regex DefinitionPattern();

    [GeneratedRegex(@"\[\^([A-Za-z0-9_-]{1,32})\](?!:)")]
    private static partial Regex ReferencePattern();
}

// F-041: Merge and split notes without losing blocks.
public static class SentinelNoteOperations
{
    public sealed record SplitResult(
        IReadOnlyList<WikiBlock> RemainingBlocks,
        IReadOnlyList<WikiBlock> ExtractedBlocks,
        string SuggestedNewTitle);

    public static IReadOnlyList<WikiBlock> MergeBlocks(
        IReadOnlyList<WikiBlock> targetBlocks,
        IReadOnlyList<WikiBlock> sourceBlocks,
        string? sourceTitle = null)
    {
        var merged = targetBlocks.ToList();
        if (merged.Count > 0 && sourceBlocks.Count > 0)
        {
            merged.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Divider, 0, [], new Dictionary<string, string>()));
        }
        if (!string.IsNullOrWhiteSpace(sourceTitle))
        {
            merged.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Heading2, 0, [new WikiRichTextSpan(sourceTitle.Trim())], new Dictionary<string, string>()));
        }
        foreach (var block in sourceBlocks)
        {
            merged.Add(block with { Id = Guid.NewGuid() });
        }
        return merged;
    }

    public static SplitResult SplitBlocksAt(IReadOnlyList<WikiBlock> blocks, int splitIndex, string fallbackTitle = "Split note")
    {
        if (blocks.Count == 0)
            return new SplitResult([], [], fallbackTitle);
        var clamped = Math.Clamp(splitIndex, 0, blocks.Count);
        var remaining = blocks.Take(clamped).ToList();
        var extracted = blocks.Skip(clamped).Select(b => b with { Id = Guid.NewGuid() }).ToList();
        var suggestedTitle = extracted.FirstOrDefault(b => !string.IsNullOrWhiteSpace(b.PlainText))?.PlainText.Trim();
        if (string.IsNullOrWhiteSpace(suggestedTitle)) suggestedTitle = fallbackTitle;
        if (suggestedTitle.Length > 80) suggestedTitle = suggestedTitle[..80].TrimEnd();
        return new SplitResult(remaining, extracted, suggestedTitle);
    }
}

// F-043: Card styling configuration for gallery/board cards.
public sealed record SentinelCardStyle(
    string Theme = "default",
    string? AccentColor = null,
    bool Compact = false,
    bool ShowCover = true)
{
    public static readonly IReadOnlyList<string> Themes = ["default", "elevated", "outlined", "tinted"];
    public static SentinelCardStyle Default => new();

    public static SentinelCardStyle Normalize(SentinelCardStyle? style)
    {
        if (style is null) return Default;
        var theme = Themes.Contains(style.Theme, StringComparer.OrdinalIgnoreCase)
            ? style.Theme.ToLowerInvariant()
            : "default";
        var accent = !string.IsNullOrWhiteSpace(style.AccentColor) && style.AccentColor.Trim().Length <= 32
            ? style.AccentColor.Trim()
            : null;
        return style with { Theme = theme, AccentColor = accent };
    }
}

// F-504: All vault properties inventory across accessible databases and page types.
public sealed record SentinelVaultPropertySummary(
    string Name,
    string Type,
    int UsageCount,
    IReadOnlyList<string> Sources);

public static class SentinelVaultProperties
{
    public static IReadOnlyList<SentinelVaultPropertySummary> Summarize(
        IReadOnlyList<WikiDatabase> databases,
        IReadOnlyList<SentinelPageType>? pageTypes = null)
    {
        var map = new Dictionary<(string Name, string Type), List<string>>(new NameTypeComparer());

        foreach (var db in databases)
        {
            foreach (var prop in db.Properties)
            {
                var key = (prop.Name.Trim(), prop.Type);
                if (!map.TryGetValue(key, out var sources)) map[key] = sources = [];
                if (!sources.Contains(db.Title, StringComparer.OrdinalIgnoreCase)) sources.Add(db.Title);
            }
        }

        foreach (var pt in pageTypes ?? [])
        {
            foreach (var prop in SentinelPageTypes.ParseFields(pt.FieldsJson))
            {
                var key = (prop.Name.Trim(), prop.Kind);
                if (!map.TryGetValue(key, out var sources)) map[key] = sources = [];
                var label = $"Type: {pt.Name}";
                if (!sources.Contains(label, StringComparer.OrdinalIgnoreCase)) sources.Add(label);
            }
        }

        return map
            .Select(pair => new SentinelVaultPropertySummary(pair.Key.Name, pair.Key.Type, pair.Value.Count, pair.Value))
            .OrderByDescending(item => item.UsageCount)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed class NameTypeComparer : IEqualityComparer<(string Name, string Type)>
    {
        public bool Equals((string Name, string Type) x, (string Name, string Type) y) =>
            string.Equals(x.Name, y.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.Type, y.Type, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string Name, string Type) obj) =>
            HashCode.Combine(obj.Name.ToUpperInvariant(), obj.Type.ToUpperInvariant());
    }
}

// F-506: Random note picker.
public static class SentinelRandomNote
{
    public static Guid? Pick(IReadOnlyList<Guid> accessiblePageIds, Guid? excludePageId = null, Random? random = null)
    {
        if (accessiblePageIds.Count == 0) return null;
        var candidates = excludePageId is { } excluded && accessiblePageIds.Count > 1
            ? accessiblePageIds.Where(id => id != excluded).ToList()
            : accessiblePageIds;
        if (candidates.Count == 0) return accessiblePageIds[0];
        var rng = random ?? Random.Shared;
        return candidates[rng.Next(candidates.Count)];
    }
}

// F-509: Unique (timestamped) note creator (dd-MM-yy HH:mm display + unique numeric Zettel ID).
public static class SentinelUniqueNote
{
    public static string CreateTitle(string? topic = null, DateTimeOffset? now = null)
    {
        var stamp = (now ?? DateTimeOffset.UtcNow).ToLocalTime();
        var id = stamp.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var cleanTopic = (topic ?? string.Empty).Trim();
        return cleanTopic.Length == 0
            ? $"{id} · Note ({stamp.ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture)})"
            : $"{id} · {cleanTopic}";
    }
}

// F-611 Done time metadata & F-612 Map done state to field.
public static class SentinelDoneMetadata
{
    public static void Apply(
        IReadOnlyList<WikiDatabaseProperty> properties,
        JsonObject values,
        JsonObject? previousValues,
        DateTimeOffset? now = null)
    {
        var timestamp = (now ?? DateTimeOffset.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var byId = properties.ToDictionary(p => p.Id);

        foreach (var property in properties)
        {
            var config = WikiDatabasePropertyConfig.Parse(property);

            // F-612: Checkbox -> mapped Status option in Done group (and vice versa).
            if (property.Type == WikiDatabasePropertyTypes.Checkbox
                && config.DoneStatusPropertyId is { } statusPropId
                && byId.TryGetValue(statusPropId, out var statusProp)
                && statusProp.Type == WikiDatabasePropertyTypes.Status)
            {
                var isChecked = WikiPropertyValues.GetCheckbox(values, property.Id);
                var wasChecked = previousValues is not null && WikiPropertyValues.GetCheckbox(previousValues, property.Id);
                var doneOption = WikiDatabasePropertyConfig.GetOptions(statusProp)
                    .FirstOrDefault(o => string.Equals(o.Group, WikiDatabaseStatusGroups.Complete, StringComparison.OrdinalIgnoreCase));
                var todoOption = WikiDatabasePropertyConfig.GetOptions(statusProp)
                    .FirstOrDefault(o => string.Equals(o.Group, WikiDatabaseStatusGroups.ToDo, StringComparison.OrdinalIgnoreCase));

                if (isChecked && !wasChecked && doneOption is not null)
                {
                    WikiPropertyValues.SetText(values, statusProp.Id, doneOption.Id);
                }
                else if (!isChecked && wasChecked && todoOption is not null)
                {
                    WikiPropertyValues.SetText(values, statusProp.Id, todoOption.Id);
                }
            }

            // F-611: Record Done timestamp into mapped DoneAtPropertyId when transitioning to done.
            if (config.DoneAtPropertyId is { } doneAtPropId && byId.TryGetValue(doneAtPropId, out var doneAtProp))
            {
                var isDoneNow = IsDoneValue(property, values);
                var wasDoneBefore = previousValues is not null && IsDoneValue(property, previousValues);
                if (isDoneNow && !wasDoneBefore && string.IsNullOrWhiteSpace(WikiPropertyValues.GetText(values, doneAtProp.Id)))
                {
                    WikiPropertyValues.SetText(values, doneAtProp.Id, timestamp);
                }
                else if (!isDoneNow && wasDoneBefore)
                {
                    values.Remove(doneAtProp.Id.ToString());
                }
            }
        }
    }

    private static bool IsDoneValue(WikiDatabaseProperty property, JsonObject values)
    {
        if (property.Type == WikiDatabasePropertyTypes.Checkbox)
            return WikiPropertyValues.GetCheckbox(values, property.Id);

        if (property.Type == WikiDatabasePropertyTypes.Status)
        {
            var current = WikiPropertyValues.GetText(values, property.Id);
            if (string.IsNullOrWhiteSpace(current)) return false;
            var option = WikiDatabasePropertyConfig.GetOptions(property)
                .FirstOrDefault(o => o.Id.Equals(current, StringComparison.OrdinalIgnoreCase)
                    || o.Label.Equals(current, StringComparison.OrdinalIgnoreCase));
            return string.Equals(option?.Group, WikiDatabaseStatusGroups.Complete, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}

// F-613: Derived node title from a TitleFormula when the row's Title property is blank.
public static class SentinelDerivedTitle
{
    public static void Apply(
        IReadOnlyList<WikiDatabaseProperty> properties,
        JsonObject values,
        string? performedBy = null)
    {
        var titleProp = properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Title);
        if (titleProp is null) return;
        if (!string.IsNullOrWhiteSpace(WikiPropertyValues.GetText(values, titleProp.Id))) return;

        var formula = WikiDatabasePropertyConfig.Parse(titleProp).TitleFormula;
        if (string.IsNullOrWhiteSpace(formula)) return;

        var derived = WikiDatabaseComputation.EvaluateForRow(formula, properties, values, performedBy);
        if (!string.IsNullOrWhiteSpace(derived) && !derived.StartsWith('#'))
        {
            WikiPropertyValues.SetText(values, titleProp.Id, derived.Trim());
        }
    }
}
