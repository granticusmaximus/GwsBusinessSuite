using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.CmsBuilder;

namespace GwsBusinessSuite.Application.Localization;

public sealed class CmsTranslatableField
{
    public required string Key { get; init; }
    public required string SectionLabel { get; init; }
    public required string WidgetType { get; init; }
    public required string FieldLabel { get; init; }
    public required string SourceText { get; init; }
    public string TranslatedText { get; set; } = string.Empty;
}

// Visual field-by-field extractor & applier for CMS page localization (18-12-26). Covers both flat
// widget Props AND nested JSON arrays (accordion FAQ items, form fields, team-grid items) so
// editors never have to hand-edit raw layout JSON to translate a CMS page.
public static class CmsLocalizationFieldExtractor
{
    private static readonly Dictionary<string, string[]> FlatWidgetFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hero"] = ["headline", "subline", "cta1Label", "cta2Label"],
        ["heading"] = ["text"],
        ["paragraph"] = ["text"],
        ["richtext"] = ["content"],
        ["button"] = ["label"],
        ["card"] = ["title", "body", "ctaLabel"],
        ["testimonial"] = ["quote", "authorName", "authorRole"],
        ["image"] = ["alt", "caption"],
        ["cta-banner"] = ["headline", "body", "buttonLabel"],
        ["form"] = ["title", "submitLabel", "successMessage"],
        ["email-signup"] = ["headline", "body", "buttonLabel", "placeholder"]
    };

    private static readonly Dictionary<string, (string PropKey, string[] ItemKeys)> NestedArrayWidgetFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["accordion"] = ("itemsJson", ["question", "answer"]),
        ["form"] = ("fieldsJson", ["label", "placeholder"]),
        ["team-grid"] = ("itemsJson", ["name", "role"]),
        ["stats"] = ("itemsJson", ["label", "value", "caption"]),
        ["pricing-table"] = ("itemsJson", ["name", "description", "ctaLabel"])
    };

    public static List<CmsTranslatableField> ExtractFields(string sourceBlocksJson, string? translatedBlocksJson = null)
    {
        if (!CmsBuilderJson.TryParseLayout(sourceBlocksJson, out var sourceLayout))
            return [];

        var translatedLookup = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(translatedBlocksJson) && CmsBuilderJson.TryParseLayout(translatedBlocksJson, out var translatedLayout))
        {
            foreach (var f in ExtractFromLayout(translatedLayout))
            {
                translatedLookup[f.Key] = f.SourceText;
            }
        }

        var fields = ExtractFromLayout(sourceLayout);
        foreach (var field in fields)
        {
            field.TranslatedText = translatedLookup.TryGetValue(field.Key, out var existing)
                ? existing
                : field.SourceText;
        }
        return fields;
    }

    public static string ApplyFields(string baseBlocksJson, IReadOnlyDictionary<string, string> translationsByKey)
    {
        if (!CmsBuilderJson.TryParseLayout(baseBlocksJson, out var layout))
            return baseBlocksJson;

        for (var s = 0; s < layout.Sections.Count; s++)
        {
            var section = layout.Sections[s];
            for (var c = 0; c < section.Columns.Count; c++)
            {
                var col = section.Columns[c];
                for (var w = 0; w < col.Widgets.Count; w++)
                {
                    var widget = col.Widgets[w];
                    var prefix = $"{s}.{c}.{w}";

                    if (FlatWidgetFields.TryGetValue(widget.WidgetType, out var flatKeys))
                    {
                        foreach (var propKey in flatKeys)
                        {
                            var key = $"{prefix}.{propKey}";
                            if (translationsByKey.TryGetValue(key, out var val))
                            {
                                widget.Props[propKey] = val;
                            }
                        }
                    }

                    if (NestedArrayWidgetFields.TryGetValue(widget.WidgetType, out var nested)
                        && widget.Props.TryGetValue(nested.PropKey, out var rawJson)
                        && !string.IsNullOrWhiteSpace(rawJson))
                    {
                        try
                        {
                            if (JsonNode.Parse(rawJson) is JsonArray arr)
                            {
                                var changed = false;
                                for (var i = 0; i < arr.Count; i++)
                                {
                                    if (arr[i] is not JsonObject obj) continue;
                                    foreach (var itemKey in nested.ItemKeys)
                                    {
                                        var key = $"{prefix}.{nested.PropKey}[{i}].{itemKey}";
                                        if (translationsByKey.TryGetValue(key, out var val))
                                        {
                                            obj[itemKey] = val;
                                            changed = true;
                                        }
                                    }
                                }
                                if (changed)
                                {
                                    widget.Props[nested.PropKey] = arr.ToJsonString();
                                }
                            }
                        }
                        catch (JsonException)
                        {
                            // Keep original nested JSON intact if custom/non-array.
                        }
                    }
                }
            }
        }

        return CmsBuilderJson.Serialize(layout);
    }

    private static List<CmsTranslatableField> ExtractFromLayout(PageLayout layout)
    {
        var list = new List<CmsTranslatableField>();
        for (var s = 0; s < layout.Sections.Count; s++)
        {
            var section = layout.Sections[s];
            var sectionLabel = string.IsNullOrWhiteSpace(section.Label) ? $"Section {s + 1}" : section.Label.Trim();
            for (var c = 0; c < section.Columns.Count; c++)
            {
                var col = section.Columns[c];
                for (var w = 0; w < col.Widgets.Count; w++)
                {
                    var widget = col.Widgets[w];
                    var prefix = $"{s}.{c}.{w}";

                    if (FlatWidgetFields.TryGetValue(widget.WidgetType, out var flatKeys))
                    {
                        foreach (var propKey in flatKeys)
                        {
                            if (widget.Props.TryGetValue(propKey, out var val) && !string.IsNullOrWhiteSpace(val))
                            {
                                list.Add(new CmsTranslatableField
                                {
                                    Key = $"{prefix}.{propKey}",
                                    SectionLabel = sectionLabel,
                                    WidgetType = widget.WidgetType,
                                    FieldLabel = FormatLabel(propKey),
                                    SourceText = val
                                });
                            }
                        }
                    }

                    if (NestedArrayWidgetFields.TryGetValue(widget.WidgetType, out var nested)
                        && widget.Props.TryGetValue(nested.PropKey, out var rawJson)
                        && !string.IsNullOrWhiteSpace(rawJson))
                    {
                        try
                        {
                            if (JsonNode.Parse(rawJson) is JsonArray arr)
                            {
                                for (var i = 0; i < arr.Count; i++)
                                {
                                    if (arr[i] is not JsonObject obj) continue;
                                    foreach (var itemKey in nested.ItemKeys)
                                    {
                                        var val = obj[itemKey]?.GetValue<string>();
                                        if (!string.IsNullOrWhiteSpace(val))
                                        {
                                            list.Add(new CmsTranslatableField
                                            {
                                                Key = $"{prefix}.{nested.PropKey}[{i}].{itemKey}",
                                                SectionLabel = sectionLabel,
                                                WidgetType = widget.WidgetType,
                                                FieldLabel = $"Item {i + 1} · {FormatLabel(itemKey)}",
                                                SourceText = val
                                            });
                                        }
                                    }
                                }
                            }
                        }
                        catch (JsonException)
                        {
                            // Skip malformed nested array gracefully.
                        }
                    }
                }
            }
        }
        return list;
    }

    private static string FormatLabel(string raw) => raw switch
    {
        "cta1Label" => "Primary CTA",
        "cta2Label" => "Secondary CTA",
        "ctaLabel" => "CTA Label",
        "authorName" => "Author",
        "authorRole" => "Author Role",
        "buttonLabel" => "Button Label",
        "submitLabel" => "Submit Button",
        "successMessage" => "Success Message",
        _ => char.ToUpperInvariant(raw[0]) + raw[1..]
    };
}
