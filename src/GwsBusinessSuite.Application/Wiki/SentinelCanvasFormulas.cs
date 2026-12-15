using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Evaluates Sentinel formulas beyond database Formula columns:
/// - F-512 Canvas formulas: inline {{= expression }} inside Sentinel page text
/// - F-514 Button formulas: computed "=expression" values in Sentinel button block payloads
/// - F-515 Automation formulas: computed "=expression" values in database automation rules
/// - F-516 Formula builder helpers: live expression preview and validation
/// </summary>
public static partial class SentinelCanvasFormulas
{
    public sealed record FormulaPreview(bool IsValid, string Result, IReadOnlyList<string> ReferencedProperties, string? Error);

    // F-512: resolves {{= ... }} canvas formulas inside a page's text using the supplied context.
    public static string RenderCanvasText(string? text, IReadOnlyDictionary<string, object?>? context = null)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("{{=", StringComparison.Ordinal))
        {
            return text ?? string.Empty;
        }

        return CanvasFormulaPattern().Replace(text, match =>
        {
            var expression = match.Groups[1].Value.Trim();
            if (expression.Length == 0) return string.Empty;
            return WikiDatabaseComputation.EvaluateExpression(expression, name =>
                context is not null && context.TryGetValue(name, out var value) ? value : null);
        });
    }

    // F-512: extracts every {{= ... }} formula expression from a list of Sentinel blocks (skipping inline code/equations).
    public static IReadOnlyList<(Guid BlockId, string Expression)> ExtractCanvasFormulas(IReadOnlyList<WikiBlock> blocks)
    {
        var results = new List<(Guid, string)>();
        foreach (var block in blocks)
        {
            foreach (var span in block.RichText)
            {
                if (span.Code || span.Equation || !span.Text.Contains("{{=", StringComparison.Ordinal)) continue;
                foreach (Match match in CanvasFormulaPattern().Matches(span.Text))
                {
                    var expr = match.Groups[1].Value.Trim();
                    if (expr.Length > 0) results.Add((block.Id, expr));
                }
            }
        }
        return results;
    }

    // F-514: evaluates any "=expression" values in button block payloads before triggering a workflow/action.
    public static IReadOnlyDictionary<string, string> EvaluateButtonArguments(
        IReadOnlyDictionary<string, string> arguments,
        IReadOnlyDictionary<string, object?>? context = null)
    {
        var evaluated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in arguments)
        {
            if (IsFormulaValue(value))
            {
                var expr = value.Trim()[1..].Trim();
                evaluated[key] = WikiDatabaseComputation.EvaluateExpression(expr, name =>
                    context is not null && context.TryGetValue(name, out var resolved) ? resolved : null);
            }
            else
            {
                evaluated[key] = value;
            }
        }
        return evaluated;
    }

    // F-515: evaluates a literal or "=expression" automation rule value against a database row.
    public static string EvaluateAutomationValue(
        string? rawValue,
        IReadOnlyList<WikiDatabaseProperty> properties,
        JsonObject rowValues,
        string? performedBy = null)
    {
        if (string.IsNullOrWhiteSpace(rawValue)) return string.Empty;
        if (!IsFormulaValue(rawValue)) return rawValue;
        var expr = rawValue.Trim()[1..].Trim();
        return WikiDatabaseComputation.EvaluateForRow(expr, properties, rowValues, performedBy);
    }

    // F-516: validates and previews an expression in the Formula Builder UI.
    public static FormulaPreview PreviewFormula(
        string? expression,
        IReadOnlyCollection<string>? availablePropertyNames = null,
        IReadOnlyDictionary<string, object?>? sampleContext = null)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return new FormulaPreview(false, string.Empty, [], "Enter a formula expression.");
        }

        var trimmed = expression.Trim();
        var refs = WikiDatabaseComputation.ExtractPropertyReferences(trimmed);
        try
        {
            WikiDatabaseComputation.ValidateFormula(trimmed, availablePropertyNames);
            var preview = WikiDatabaseComputation.EvaluateExpression(trimmed, name =>
                sampleContext is not null && sampleContext.TryGetValue(name, out var value) ? value : null);
            return new FormulaPreview(true, preview, refs, null);
        }
        catch (Exception ex)
        {
            return new FormulaPreview(false, string.Empty, refs, ex.Message);
        }
    }

    public static bool IsFormulaValue(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.TrimStart().StartsWith('=');

    [GeneratedRegex(@"\{\{=\s*(.+?)\s*\}\}", RegexOptions.Singleline)]
    private static partial Regex CanvasFormulaPattern();
}
