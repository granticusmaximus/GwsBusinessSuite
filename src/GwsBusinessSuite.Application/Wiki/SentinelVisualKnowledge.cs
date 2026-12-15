using System.Text.Json;
using System.Text.Json.Nodes;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Visual knowledge P2 capabilities (15-12-26):
/// - F-091 Document and canvas modes (lossless paper <-> edgeless toggle on the same page)
/// - F-092 Card library (reusable cards tracked across whiteboards)
/// - F-093 PDF highlights as cards
/// - F-096 Outgoing links list
/// - F-097 Text highlights linked to entities (database rows)
/// - F-674 Find highlights across accessible pages
/// </summary>
public static class SentinelDocumentCanvasMode
{
    public const string SavedDocumentBlocksProp = "documentBlocksJson";

    public static bool IsCanvasMode(IReadOnlyList<WikiBlock> blocks) => SentinelCanvas.IsCanvasPage(blocks);

    // Switches a document page into canvas mode while stashing its document blocks on the canvas block
    // so switching back restores the full document intact.
    public static IReadOnlyList<WikiBlock> SwitchToCanvasMode(IReadOnlyList<WikiBlock> blocks)
    {
        if (IsCanvasMode(blocks)) return blocks;
        var existingCanvas = blocks.FirstOrDefault(b => b.Type == WikiBlockTypes.Canvas);
        var docJson = existingCanvas?.Props.GetValueOrDefault("doc") ?? BuildCanvasFromDocumentBlocks(blocks);
        var props = new Dictionary<string, string>
        {
            ["doc"] = SentinelCanvas.NormalizeDoc(docJson),
            [SavedDocumentBlocksProp] = WikiBlockJson.Serialize(blocks)
        };
        return [new WikiBlock(existingCanvas?.Id ?? Guid.NewGuid(), WikiBlockTypes.Canvas, 0, [], props)];
    }

    // Switches a canvas page back to document mode, restoring stashed blocks if present or converting
    // canvas items into paragraphs.
    public static IReadOnlyList<WikiBlock> SwitchToDocumentMode(IReadOnlyList<WikiBlock> blocks)
    {
        if (!IsCanvasMode(blocks)) return blocks;
        var canvas = blocks[0];
        if (canvas.Props.TryGetValue(SavedDocumentBlocksProp, out var savedJson) && !string.IsNullOrWhiteSpace(savedJson))
        {
            var restored = WikiBlockJson.ParseBlocks(savedJson);
            if (restored.Count > 0) return restored;
        }

        var paragraphs = new List<WikiBlock>();
        try
        {
            if (JsonNode.Parse(canvas.Props.GetValueOrDefault("doc") ?? SentinelCanvas.EmptyDoc) is JsonObject root
                && root["items"] is JsonArray items)
            {
                foreach (var item in items.OfType<JsonObject>())
                {
                    var text = item["text"]?.GetValue<string>()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        paragraphs.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0,
                            [new WikiRichTextSpan(text)], new Dictionary<string, string>()));
                    }
                }
            }
        }
        catch (JsonException) { }

        return paragraphs.Count > 0
            ? paragraphs
            : [new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [], new Dictionary<string, string>())];
    }

    private static string BuildCanvasFromDocumentBlocks(IReadOnlyList<WikiBlock> blocks)
    {
        var items = new JsonArray();
        var y = 60;
        foreach (var block in blocks)
        {
            var text = block.PlainText.Trim();
            if (text.Length == 0) continue;
            items.Add(new JsonObject
            {
                ["id"] = block.Id.ToString("N")[..12],
                ["type"] = "sticky",
                ["x"] = 80,
                ["y"] = y,
                ["w"] = 260,
                ["h"] = 120,
                ["text"] = text.Length > 500 ? text[..500] : text
            });
            y += 150;
            if (items.Count >= 40) break;
        }
        return new JsonObject
        {
            ["v"] = 1,
            ["items"] = items,
            ["view"] = new JsonObject { ["x"] = 0, ["y"] = 0, ["zoom"] = 1 }
        }.ToJsonString();
    }
}

// F-092: Reusable card library across whiteboard pages.
public sealed record SentinelLibraryCard(
    string CardId,
    string Text,
    IReadOnlyList<Guid> BoardPageIds,
    string? SourceUrl = null);

public static class SentinelCardLibrary
{
    public static IReadOnlyList<SentinelLibraryCard> CollectCards(
        IReadOnlyList<(Guid PageId, IReadOnlyList<WikiBlock> Blocks)> pages)
    {
        var byCardId = new Dictionary<string, (string Text, List<Guid> Boards, string? SourceUrl)>(StringComparer.Ordinal);
        foreach (var (pageId, blocks) in pages)
        {
            foreach (var canvas in blocks.Where(b => b.Type == WikiBlockTypes.Canvas))
            {
                try
                {
                    if (JsonNode.Parse(canvas.Props.GetValueOrDefault("doc") ?? SentinelCanvas.EmptyDoc) is not JsonObject root
                        || root["items"] is not JsonArray items) continue;

                    foreach (var item in items.OfType<JsonObject>())
                    {
                        var type = item["type"]?.GetValue<string>();
                        if (type is not ("card" or "sticky")) continue;
                        var id = item["cardId"]?.GetValue<string>() ?? item["id"]?.GetValue<string>();
                        var text = item["text"]?.GetValue<string>()?.Trim() ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(id) || text.Length == 0) continue;

                        if (!byCardId.TryGetValue(id, out var entry))
                        {
                            entry = (text, [], item["sourceUrl"]?.GetValue<string>());
                            byCardId[id] = entry;
                        }
                        if (!entry.Boards.Contains(pageId)) entry.Boards.Add(pageId);
                    }
                }
                catch (JsonException) { }
            }
        }

        return byCardId
            .Select(pair => new SentinelLibraryCard(pair.Key, pair.Value.Text, pair.Value.Boards, pair.Value.SourceUrl))
            .OrderByDescending(c => c.BoardPageIds.Count)
            .ThenBy(c => c.Text, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string PlaceCardOnBoard(string? existingDocJson, SentinelLibraryCard card, int x = 120, int y = 120)
    {
        JsonObject doc;
        try
        {
            doc = JsonNode.Parse(string.IsNullOrWhiteSpace(existingDocJson) ? SentinelCanvas.EmptyDoc : existingDocJson) as JsonObject
                ?? (JsonObject)JsonNode.Parse(SentinelCanvas.EmptyDoc)!;
        }
        catch (JsonException)
        {
            doc = (JsonObject)JsonNode.Parse(SentinelCanvas.EmptyDoc)!;
        }

        if (doc["items"] is not JsonArray items)
        {
            items = new JsonArray();
            doc["items"] = items;
        }

        items.Add(new JsonObject
        {
            ["id"] = card.CardId,
            ["type"] = "card",
            ["x"] = x,
            ["y"] = y,
            ["w"] = 260,
            ["h"] = 140,
            ["text"] = card.Text
        });
        return SentinelCanvas.NormalizeDoc(doc.ToJsonString());
    }
}

// F-093: PDF highlights extracted into reusable whiteboard cards or callout blocks.
public sealed record SentinelPdfHighlight(
    string Id,
    string PdfUrl,
    int PageNumber,
    string Quote,
    string? Note = null,
    string Color = "yellow");

public static class SentinelPdfHighlightCards
{
    public static SentinelLibraryCard ToLibraryCard(SentinelPdfHighlight highlight)
    {
        var quote = (highlight.Quote ?? string.Empty).Trim();
        if (quote.Length == 0) throw new ArgumentException("Highlight quote cannot be empty.");
        var safeUrl = WikiBlockHtmlRenderer.GetSafeLink(highlight.PdfUrl);
        var text = string.IsNullOrWhiteSpace(highlight.Note)
            ? $"\"{quote}\" (p. {Math.Max(1, highlight.PageNumber)})"
            : $"\"{quote}\" (p. {Math.Max(1, highlight.PageNumber)}) — {highlight.Note.Trim()}";
        return new SentinelLibraryCard(
            string.IsNullOrWhiteSpace(highlight.Id) ? $"pdf-{Guid.NewGuid():N}"[..16] : highlight.Id,
            text,
            [],
            safeUrl);
    }

    public static WikiBlock ToCalloutBlock(SentinelPdfHighlight highlight)
    {
        var card = ToLibraryCard(highlight);
        var props = new Dictionary<string, string>
        {
            ["icon"] = "📄",
            ["pdfPage"] = Math.Max(1, highlight.PageNumber).ToString(),
            ["highlightColor"] = string.IsNullOrWhiteSpace(highlight.Color) ? "yellow" : highlight.Color.Trim()
        };
        if (card.SourceUrl is not null) props["pdfUrl"] = card.SourceUrl;
        return new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Callout, 0, [new WikiRichTextSpan(card.Text)], props);
    }
}

// F-096: Outgoing links list for the open page.
public sealed record SentinelOutgoingLink(Guid TargetPageId, string TargetTitle, string ContextPreview);

public static class SentinelOutgoingLinks
{
    public static IReadOnlyList<SentinelOutgoingLink> Extract(
        IReadOnlyList<WikiBlock> blocks,
        IReadOnlyDictionary<Guid, string>? accessiblePageTitles = null)
    {
        var links = new List<SentinelOutgoingLink>();
        var seen = new HashSet<Guid>();

        foreach (var block in blocks)
        {
            var preview = WikiBlockHtmlRenderer.PlainTextPreview(block, 120);
            if (block.Type == WikiBlockTypes.PageLink
                && Guid.TryParse(block.Props.GetValueOrDefault("pageId"), out var linkedId)
                && seen.Add(linkedId))
            {
                var title = accessiblePageTitles?.TryGetValue(linkedId, out var known) == true
                    ? known
                    : block.Props.GetValueOrDefault("pageTitle") ?? block.PlainText;
                links.Add(new SentinelOutgoingLink(linkedId, string.IsNullOrWhiteSpace(title) ? "Untitled" : title, preview));
            }

            foreach (var span in block.RichText)
            {
                if (span.Link is { } href
                    && href.StartsWith("wikilink:", StringComparison.OrdinalIgnoreCase)
                    && Guid.TryParse(href["wikilink:".Length..], out var targetId)
                    && seen.Add(targetId))
                {
                    var title = accessiblePageTitles?.TryGetValue(targetId, out var known) == true ? known : span.Text;
                    links.Add(new SentinelOutgoingLink(targetId, string.IsNullOrWhiteSpace(title) ? "Untitled" : title, preview));
                }
            }
        }
        return links;
    }
}

// F-097 Text highlights linked to entities (database rows) & F-674 Find highlights.
public sealed record SentinelEntityHighlight(
    Guid SourcePageId,
    string SourcePageTitle,
    Guid BlockId,
    string Quote,
    Guid DatabaseId,
    Guid RowId,
    string? Color = null);

public static class SentinelEntityHighlights
{
    public const string LinkPrefix = "rowmention:";

    public static WikiRichTextSpan CreateHighlightSpan(string quote, Guid databaseId, Guid rowId, string backgroundColor = "yellow")
    {
        if (string.IsNullOrWhiteSpace(quote)) throw new ArgumentException("Highlight text cannot be empty.");
        return new WikiRichTextSpan(
            quote.Trim(),
            BackgroundColor: backgroundColor,
            Link: $"{LinkPrefix}{databaseId}:{rowId}");
    }

    public static IReadOnlyList<SentinelEntityHighlight> ExtractFromPage(
        Guid pageId,
        string pageTitle,
        IReadOnlyList<WikiBlock> blocks)
    {
        var results = new List<SentinelEntityHighlight>();
        foreach (var block in blocks)
        {
            foreach (var span in block.RichText)
            {
                if (span.Link is not { } href || !href.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                var parts = href[LinkPrefix.Length..].Split(':', 2);
                if (parts.Length == 2
                    && Guid.TryParse(parts[0], out var dbId)
                    && Guid.TryParse(parts[1], out var rowId)
                    && !string.IsNullOrWhiteSpace(span.Text))
                {
                    results.Add(new SentinelEntityHighlight(pageId, pageTitle, block.Id, span.Text.Trim(), dbId, rowId, span.BackgroundColor));
                }
            }
        }
        return results;
    }

    // F-674: Search entity highlights across all accessible pages.
    public static IReadOnlyList<SentinelEntityHighlight> FindHighlights(
        IReadOnlyList<(Guid PageId, string PageTitle, IReadOnlyList<WikiBlock> Blocks)> pages,
        string? query = null,
        Guid? databaseId = null,
        Guid? rowId = null)
    {
        var all = pages.SelectMany(p => ExtractFromPage(p.PageId, p.PageTitle, p.Blocks));
        if (databaseId is { } dbFilter) all = all.Where(h => h.DatabaseId == dbFilter);
        if (rowId is { } rowFilter) all = all.Where(h => h.RowId == rowFilter);
        if (!string.IsNullOrWhiteSpace(query))
        {
            var terms = query.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            all = all.Where(h => terms.All(t =>
                h.Quote.Contains(t, StringComparison.OrdinalIgnoreCase)
                || h.SourcePageTitle.Contains(t, StringComparison.OrdinalIgnoreCase)));
        }
        return all.ToList();
    }
}
