using System.Text.Json;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Application.CmsBuilder;

public sealed record CmsSectionCopilotRequest(
    string SiteName,
    string PageTitle,
    string Instruction,
    LayoutSection? SelectedSection,
    bool ReplaceSelectedSection,
    IReadOnlyList<MediaAssetSummary>? AvailableMedia = null);

public sealed record CmsSectionCopilotResult(
    LayoutSection Section,
    bool ReplacedSelected,
    string Summary);

public interface ICmsSectionAiCopilotService
{
    Task<CmsSectionCopilotResult> GenerateSectionPatchAsync(CmsSectionCopilotRequest request, CancellationToken ct = default);
}

// Inline Site Desk AI Co-Pilot (18-12-26): generates or edits ONE scoped LayoutSection using
// local SentinelGPT (Ollama) without touching the rest of the page, preserving full Undo/Redo.
public sealed class CmsSectionAiCopilotService(
    IOllamaService? ollama = null,
    IOptions<ContentStudioOptions>? studioOptions = null) : ICmsSectionAiCopilotService
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private const string SystemPrompt = """
        You are a senior web designer building sections for GWS Site Desk (a structured JSON page builder).
        Return ONLY a single JSON object representing one LayoutSection with NO markdown fences or commentary:
        {
          "label": "Short section name",
          "backgroundStyle": "default" | "light" | "dark" | "accent",
          "columnLayout": "full" | "halves" | "thirds" | "one-third-two-thirds" | "two-thirds-one-third",
          "paddingY": "sm" | "md" | "lg",
          "summary": "One sentence describing what you built or updated",
          "columns": [
            {
              "span": 12,
              "widgets": [
                {
                  "widgetType": "hero" | "heading" | "paragraph" | "richtext" | "button" | "image" | "card" | "testimonial" | "cta-banner" | "accordion" | "pricing-table" | "team-grid" | "stats" | "divider" | "spacer",
                  "props": { "key": "value" }
                }
              ]
            }
          ]
        }
        Column spans must sum to 12. Common widget props:
        - hero: headline, subline, cta1Label, cta1Href, cta2Label, cta2Href, align
        - heading: text, level ("h2"|"h3"), align
        - paragraph: text, align
        - button: label, href, variant ("primary"|"secondary")
        - card: title, body, ctaLabel, ctaHref
        - image: src, alt, caption
        - testimonial: quote, authorName, authorRole
        - cta-banner: headline, body, buttonLabel, buttonHref, buttonVariant, align
        - accordion: itemsJson (JSON array of {"question","answer"})
        If available media URLs are listed in the prompt and an image is useful, pick a matching /media/{id} URL instead of inventing one.
        """;

    public async Task<CmsSectionCopilotResult> GenerateSectionPatchAsync(CmsSectionCopilotRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Instruction))
            throw new InvalidOperationException("Describe what section you want to build or change.");

        var ai = ollama ?? throw new InvalidOperationException("SentinelGPT (Ollama) is not configured in this environment.");
        var model = string.IsNullOrWhiteSpace(studioOptions?.Value.Model)
            ? ContentStudioOptions.DefaultModel
            : studioOptions.Value.Model.Trim();

        var mediaHint = request.AvailableMedia is { Count: > 0 } media
            ? "\nAvailable Media Library images:\n" + string.Join('\n', media.Take(12).Select(m => $"- {m.Url} ({m.FileName}: {m.AltText})"))
            : string.Empty;

        var existingHint = request.SelectedSection is not null
            ? $"\nCurrently selected section ({(request.ReplaceSelectedSection ? "EDIT THIS SECTION IN PLACE" : "INSERT NEW SECTION AFTER THIS")}):\n"
              + JsonSerializer.Serialize(request.SelectedSection, WebJson)
            : "\nInserting a new section on the page.";

        var userPrompt = $"Website: {request.SiteName}\nPage: {request.PageTitle}{existingHint}{mediaHint}\n\nRequest: {request.Instruction.Trim()}";

        var raw = await ai.GenerateAsync(model, SystemPrompt, userPrompt, numCtx: 8192, ct);
        var section = ParseSection(raw, out var summary);

        if (request.ReplaceSelectedSection && request.SelectedSection is not null)
        {
            section.Id = request.SelectedSection.Id;
        }

        return new CmsSectionCopilotResult(section, request.ReplaceSelectedSection && request.SelectedSection is not null, summary);
    }

    public static LayoutSection ParseSection(string rawResponse, out string summary)
    {
        summary = "Generated section from SentinelGPT.";
        var start = rawResponse.IndexOf('{');
        var end = rawResponse.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidOperationException("SentinelGPT did not return a valid section JSON object.");

        using var doc = JsonDocument.Parse(rawResponse[start..(end + 1)]);
        var root = doc.RootElement;
        if (root.TryGetProperty("summary", out var sumEl) && sumEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sumEl.GetString()))
        {
            summary = sumEl.GetString()!.Trim();
        }

        var section = new LayoutSection
        {
            Label = root.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(l.GetString())
                ? l.GetString()!.Trim() : "AI Section",
            Background = root.TryGetProperty("backgroundStyle", out var bg) && bg.ValueKind == JsonValueKind.String
                ? NormalizeBg(bg.GetString()) : "transparent",
            ColumnLayout = root.TryGetProperty("columnLayout", out var cl) && cl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cl.GetString())
                ? NormalizeLayout(cl.GetString()!) : "full",
            Padding = root.TryGetProperty("paddingY", out var py) && py.ValueKind == JsonValueKind.String && py.GetString() is "none" or "sm" or "md" or "lg" or "xl"
                ? py.GetString()! : "md",
            Columns = []
        };

        if (root.TryGetProperty("columns", out var colsEl) && colsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var colEl in colsEl.EnumerateArray().Take(4))
            {
                var span = colEl.TryGetProperty("span", out var sp) && sp.TryGetInt32(out var spVal) ? Math.Clamp(spVal, 1, 12) : 12;
                var col = new LayoutColumn { Span = span, Widgets = [] };
                if (colEl.TryGetProperty("widgets", out var widgetsEl) && widgetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var wEl in widgetsEl.EnumerateArray().Take(12))
                    {
                        var wt = wEl.TryGetProperty("widgetType", out var wtEl) && wtEl.ValueKind == JsonValueKind.String
                            ? wtEl.GetString()?.Trim().ToLowerInvariant() ?? "paragraph"
                            : "paragraph";
                        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        if (wEl.TryGetProperty("props", out var propsEl) && propsEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var p in propsEl.EnumerateObject())
                            {
                                props[p.Name] = p.Value.ValueKind == JsonValueKind.String
                                    ? p.Value.GetString() ?? string.Empty
                                    : p.Value.GetRawText();
                            }
                        }
                        col.Widgets.Add(new LayoutWidget { WidgetType = wt, Props = props });
                    }
                }
                section.Columns.Add(col);
            }
        }

        if (section.Columns.Count == 0)
        {
            section.Columns.Add(new LayoutColumn
            {
                Span = 12,
                Widgets = [new LayoutWidget { WidgetType = "paragraph", Props = new Dictionary<string, string> { ["text"] = summary } }]
            });
        }

        return section;
    }

    private static string NormalizeBg(string? bg) => bg?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        "accent" => "accent",
        _ => "transparent"
    };

    private static string NormalizeLayout(string layout) => layout.Trim().ToLowerInvariant() switch
    {
        "halves" or "half-half" => "half-half",
        "thirds" => "thirds",
        "one-third-two-thirds" => "one-third-two-thirds",
        "two-thirds-one-third" => "two-thirds-one-third",
        _ => "full"
    };
}
