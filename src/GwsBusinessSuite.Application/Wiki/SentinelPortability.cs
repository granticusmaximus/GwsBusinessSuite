using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

/// <summary>
/// Capture &amp; portability P2 capabilities (15-12-26):
/// - F-353 Word (.docx) importer into Sentinel WikiBlocks
/// - F-355 Portable workspace ZIP export (pages Markdown + HTML, databases CSV, manifest.json)
/// - F-357 Standalone Page HTML export
/// </summary>
public static class SentinelDocxImporter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    // F-353: parses OOXML word/document.xml into structured Sentinel WikiBlocks without external dependencies.
    public static IReadOnlyList<WikiBlock> Import(byte[] docxBytes)
    {
        if (docxBytes is null || docxBytes.Length == 0)
            throw new ArgumentException("The Word document is empty.");

        using var ms = new MemoryStream(docxBytes, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidDataException("Not a valid .docx file (missing word/document.xml).");

        using var stream = entry.Open();
        var doc = XDocument.Load(stream);
        var body = doc.Root?.Element(W + "body");
        if (body is null) return [];

        var blocks = new List<WikiBlock>();
        foreach (var element in body.Elements())
        {
            if (element.Name == W + "p")
            {
                var block = ParseParagraph(element);
                if (block is not null) blocks.Add(block);
            }
            else if (element.Name == W + "tbl")
            {
                var tableBlock = ParseTable(element);
                if (tableBlock is not null) blocks.Add(tableBlock);
            }
        }
        return blocks;
    }

    private static WikiBlock? ParseParagraph(XElement p)
    {
        var pPr = p.Element(W + "pPr");
        var styleVal = pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? string.Empty;
        var hasNumPr = pPr?.Element(W + "numPr") is not null;

        var spans = new List<WikiRichTextSpan>();
        foreach (var run in p.Elements(W + "r"))
        {
            var rPr = run.Element(W + "rPr");
            var bold = rPr?.Element(W + "b") is not null;
            var italic = rPr?.Element(W + "i") is not null;
            var underline = rPr?.Element(W + "u") is not null;
            var strike = rPr?.Element(W + "strike") is not null;
            var text = string.Concat(run.Descendants(W + "t").Select(t => t.Value));
            if (text.Length == 0) continue;
            spans.Add(new WikiRichTextSpan(text, Bold: bold, Italic: italic, Underline: underline, Strikethrough: strike));
        }

        if (spans.Count == 0) return null;

        var blockType = styleVal.ToLowerInvariant() switch
        {
            "heading1" or "title" or "1" => WikiBlockTypes.Heading1,
            "heading2" or "subtitle" or "2" => WikiBlockTypes.Heading2,
            "heading3" or "3" => WikiBlockTypes.Heading3,
            "quote" or "intensequote" => WikiBlockTypes.Quote,
            _ when hasNumPr => WikiBlockTypes.BulletedListItem,
            _ => WikiBlockTypes.Paragraph
        };

        return new WikiBlock(Guid.NewGuid(), blockType, 0, spans, new Dictionary<string, string>());
    }

    private static WikiBlock? ParseTable(XElement tbl)
    {
        var rows = new List<List<string>>();
        foreach (var tr in tbl.Elements(W + "tr"))
        {
            var cells = tr.Elements(W + "tc")
                .Select(tc => string.Concat(tc.Descendants(W + "t").Select(t => t.Value)).Trim())
                .ToList();
            if (cells.Count > 0) rows.Add(cells);
        }
        if (rows.Count == 0) return null;

        var props = new Dictionary<string, string>
        {
            ["rowsJson"] = JsonSerializer.Serialize(rows),
            ["hasHeader"] = "true"
        };
        return new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Table, 0, [], props);
    }
}

// F-357: standalone self-contained HTML export of a Sentinel page (and optional sub-pages).
public static class SentinelHtmlExporter
{
    public static byte[] RenderHtml(SentinelExportDocument document)
    {
        var sb = new StringBuilder();
        var title = WebUtility.HtmlEncode(document.Title);
        var stamp = document.GeneratedAt.ToLocalTime().ToString("dd-MM-yy HH:mm", CultureInfo.InvariantCulture);

        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\">");
        sb.AppendLine("<head>");
        sb.AppendLine("  <meta charset=\"utf-8\" />");
        sb.AppendLine("  <meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine($"  <title>{title}</title>");
        sb.AppendLine("  <style>");
        sb.AppendLine("    :root { color-scheme: light dark; }");
        sb.AppendLine("    body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', Roboto, sans-serif; max-width: 820px; margin: 2rem auto; padding: 0 1.25rem; line-height: 1.65; }");
        sb.AppendLine("    header { border-bottom: 1px solid #8884; padding-bottom: 0.75rem; margin-bottom: 1.5rem; }");
        sb.AppendLine("    .meta { font-size: 0.85rem; opacity: 0.72; }");
        sb.AppendLine("    pre, code { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; background: #8882; border-radius: 4px; }");
        sb.AppendLine("    pre { padding: 0.85rem 1rem; overflow-x: auto; }");
        sb.AppendLine("    code { padding: 0.1rem 0.3rem; }");
        sb.AppendLine("    table { border-collapse: collapse; width: 100%; margin: 1rem 0; }");
        sb.AppendLine("    th, td { border: 1px solid #8884; padding: 0.45rem 0.65rem; text-align: left; }");
        sb.AppendLine("    section.subpage { border-top: 1px solid #8883; margin-top: 2rem; padding-top: 1.25rem; }");
        sb.AppendLine("  </style>");
        sb.AppendLine("</head>");
        sb.AppendLine("<body>");
        sb.AppendLine("  <header>");
        sb.AppendLine($"    <h1>{title}</h1>");
        sb.AppendLine($"    <div class=\"meta\">Exported from Sentinel on {WebUtility.HtmlEncode(stamp)}</div>");
        sb.AppendLine("  </header>");

        for (var i = 0; i < document.Pages.Count; i++)
        {
            var page = document.Pages[i];
            if (i > 0)
            {
                var headingTag = page.Depth <= 1 ? "h2" : "h3";
                sb.AppendLine("  <section class=\"subpage\">");
                sb.AppendLine($"    <{headingTag}>{WebUtility.HtmlEncode(page.Title)}</{headingTag}>");
            }
            else
            {
                sb.AppendLine("  <main>");
            }

            sb.AppendLine(WikiBlockHtmlRenderer.RenderPage(page.Blocks, canvasContext: new Dictionary<string, object?>
            {
                ["PageTitle"] = page.Title,
                ["CurrentUser"] = document.GeneratedBy
            }));

            sb.AppendLine(i > 0 ? "  </section>" : "  </main>");
        }

        sb.AppendLine("</body>");
        sb.AppendLine("</html>");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

// F-355: Portable Sentinel workspace ZIP archive (Markdown + HTML pages, CSV databases, manifest.json).
public static class SentinelWorkspaceExporter
{
    public static byte[] BuildZip(
        string workspaceName,
        IReadOnlyList<WikiPage> accessiblePages,
        IReadOnlyList<WikiDatabase> accessibleDatabases,
        string exportedBy,
        DateTimeOffset? generatedAt = null)
    {
        var now = generatedAt ?? DateTimeOffset.UtcNow;
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var page in accessiblePages.OrderBy(p => p.Title, StringComparer.OrdinalIgnoreCase))
            {
                var slug = UniqueSafeName(string.IsNullOrWhiteSpace(page.Slug) ? page.Title : page.Slug, usedNames);
                var blocks = page.LockedBy is null
                    ? WikiBlockJson.ParseBlocks(page.BlocksJson)
                    : [new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [new WikiRichTextSpan("🔒 Locked page omitted from export.")], new Dictionary<string, string>())];

                var markdown = WikiMarkdownExporter.ExportPage(page.Title, blocks);
                WriteUtf8Entry(zip, $"pages/{slug}.md", markdown);

                var doc = new SentinelExportDocument(
                    page.Title, now, exportedBy,
                    [new SentinelExportPage(page.Id, page.Title, page.Icon, 0, blocks)],
                    new Dictionary<string, SentinelExportImage>());
                WriteBytesEntry(zip, $"pages/{slug}.html", SentinelHtmlExporter.RenderHtml(doc));
            }

            var usedDbNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var db in accessibleDatabases.OrderBy(d => d.Title, StringComparer.OrdinalIgnoreCase))
            {
                var name = UniqueSafeName(db.Title, usedDbNames);
                var csv = WikiCsvExporter.ExportDatabase(db);
                WriteUtf8Entry(zip, $"databases/{name}.csv", csv);
            }

            var manifest = JsonSerializer.Serialize(new
            {
                workspace = workspaceName,
                exportedBy,
                exportedAt = now.ToString("O"),
                pageCount = accessiblePages.Count,
                databaseCount = accessibleDatabases.Count
            }, new JsonSerializerOptions { WriteIndented = true });
            WriteUtf8Entry(zip, "manifest.json", manifest);
        }
        return ms.ToArray();
    }

    private static void WriteUtf8Entry(ZipArchive zip, string path, string content) =>
        WriteBytesEntry(zip, path, Encoding.UTF8.GetBytes(content));

    private static void WriteBytesEntry(ZipArchive zip, string path, byte[] bytes)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string UniqueSafeName(string raw, HashSet<string> used)
    {
        var clean = new string((raw ?? string.Empty).Trim().ToLowerInvariant()
            .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
            .ToArray()).Trim('-');
        if (clean.Length == 0) clean = "item";
        if (clean.Length > 60) clean = clean[..60].Trim('-');
        var candidate = clean;
        var suffix = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{clean}-{suffix++}";
        }
        return candidate;
    }
}
