using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ThreatIntel;
using QuestPDF.Fluent;
using QuestPDF.Helpers;

namespace GwsBusinessSuite.Infrastructure.Services;

// A Threat Intelligence case as a PDF (04-12-26): the same Markdown report the Sentinel export writes
// (ThreatCaseAnalysis.BuildMarkdown, masked or defanged), set as headings, bullets and paragraphs.
public static class ThreatCasePdf
{
    private const string BodyFont = "Liberation Sans";
    private const string Ink = "#1F2933";
    private const string Muted = "#6B7280";
    private const string Accent = "#3D5F8F";
    private const string Rule = "#D1D5DB";

    static ThreatCasePdf() => QuestPdfSetup.Apply();

    public static byte[] Render(ThreatCaseDetail detail, bool mask, string generatedBy, DateTimeOffset now)
    {
        var markdown = ThreatCaseAnalysis.BuildMarkdown(detail.Case, detail.Entries, detail.Links, detail.Graph, detail.Timeline, mask, detail.VerdictChanges);
        return Document.Create(container => container.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(32);
            page.DefaultTextStyle(x => x.FontFamily(BodyFont).FontSize(9.5f).FontColor(Ink));
            page.Header().Column(header =>
            {
                header.Item().Text("THREAT INTELLIGENCE CASE").FontSize(8).Bold().FontColor(Accent).LetterSpacing(0.08f);
                header.Item().PaddingTop(2).Text(mask ? "Case report (indicators masked)" : detail.Case.Title).FontSize(15).Bold();
                header.Item().PaddingTop(2).Text($"Compiled {now.ToLocalGwsDateTime()} by {generatedBy}").FontSize(8.5f).FontColor(Muted);
                header.Item().PaddingTop(6).LineHorizontal(1).LineColor(Rule);
            });
            page.Content().PaddingTop(10).Column(body =>
            {
                body.Spacing(4);
                foreach (var raw in markdown.Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var text = line.Replace("**", string.Empty).Replace("`", string.Empty);
                    if (text.StartsWith("## ", StringComparison.Ordinal))
                        body.Item().PaddingTop(8).Text(text[3..]).FontSize(11).Bold().FontColor(Accent);
                    else if (text.StartsWith("# ", StringComparison.Ordinal))
                        body.Item().PaddingTop(8).Text(text[2..]).FontSize(13).Bold();
                    else if (text.StartsWith("- ", StringComparison.Ordinal))
                        body.Item().Row(row => { row.ConstantItem(10).Text("•"); row.RelativeItem().Text(text[2..]); });
                    else
                        body.Item().Text(text);
                }
            });
            page.Footer().AlignCenter().Text(t =>
            {
                t.DefaultTextStyle(x => x.FontSize(8).FontColor(Muted));
                t.Span("Page "); t.CurrentPageNumber(); t.Span(" of "); t.TotalPages();
            });
        })).GeneratePdf();
    }
}
