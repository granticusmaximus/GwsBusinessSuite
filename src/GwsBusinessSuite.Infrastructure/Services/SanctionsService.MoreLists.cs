using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// More sanctions lists (11-12-26, people search unit 4), all government open data with no key:
// the UN Security Council consolidated list (XML), Canada's consolidated autonomous sanctions list
// (SEMA, an Excel workbook despite its .xml name) and Switzerland's SECO list (XML, about 47 MB,
// de-listed targets left out). Addresses in them are never kept.
public sealed partial class SanctionsService
{
    internal const string UnXml = "https://scsanctions.un.org/resources/xml/en/consolidated.xml";
    internal const string CanadaXlsx = "https://www.international.gc.ca/world-monde/assets/office_docs/international_relations-relations_internationales/sanctions/sema-lmes.xml";
    internal const string SwissXml = "https://www.sesam.search.admin.ch/sesam-search-web/pages/downloadXmlGesamtliste.xhtml?lang=en&action=downloadXmlGesamtlisteAction";
    private const string UnPage = "https://main.un.org/securitycouncil/en/content/un-sc-consolidated-list";
    private const string CanadaPage = "https://www.international.gc.ca/world-monde/international_relations-relations_internationales/sanctions/consolidated-consolide.aspx?lang=eng";
    private const string SwissPage = "https://www.sesam.search.admin.ch/sesam-search-web/pages/search.xhtml?lang=en";

    // A DOCTYPE is skipped, never read (12-12-26: Switzerland's file sometimes starts with one, and
    // Prohibit threw the whole list away). No resolver, so nothing outside the file is ever fetched.
    private static readonly XmlReaderSettings SafeXml = new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true };

    // INDIVIDUAL and ENTITY records: the name from its parts, each alias, the UN list it's on.
    internal static ListData ReadUn(TextReader text)
    {
        var data = new ListData([], []);
        using var reader = XmlReader.Create(text, SafeXml);
        // XNode.ReadFrom leaves the reader on the next node, so the loop only calls Read() when it
        // didn't take an element: a Read() after it would skip the record that follows straight on.
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name is not ("INDIVIDUAL" or "ENTITY")) { reader.Read(); continue; }
            var record = (XElement)XNode.ReadFrom(reader);
            var individual = record.Name.LocalName == "INDIVIDUAL";
            string V(string name) => record.Element(name)?.Value.Trim() ?? string.Empty;
            var name = string.Join(' ', new[] { "FIRST_NAME", "SECOND_NAME", "THIRD_NAME", "FOURTH_NAME" }.Select(V).Where(p => p.Length > 0));
            if (name.Length == 0) continue;
            var reference = Clean(V("REFERENCE_NUMBER"));
            var programme = Clean(V("UN_LIST_TYPE"));
            var type = individual ? "Individual" : "Entity";
            data.Entries.Add(NewEntry("UN", name, type, programme, reference, UnPage));
            foreach (var alias in record.Elements(individual ? "INDIVIDUAL_ALIAS" : "ENTITY_ALIAS"))
                if (alias.Element("ALIAS_NAME")?.Value.Trim() is { Length: > 0 } aka && aka != name)
                    data.Entries.Add(NewEntry("UN", aka, type, programme, reference, UnPage));
        }
        return data;
    }

    // One row per listing: a person (last and given names) or an entity or ship (column B), with
    // aliases in column F. A ship's IMO number goes into the vessel index like the other lists.
    internal static ListData ReadCanada(Stream workbook)
    {
        var data = new ListData([], []);
        using var document = SpreadsheetDocument.Open(workbook, false);
        var part = document.WorkbookPart;
        var sheet = part?.Workbook?.Sheets?.Elements<Sheet>().FirstOrDefault();
        if (part is null || sheet?.Id?.Value is not { } id) return data;
        var strings = part.SharedStringTablePart?.SharedStringTable?.Elements<SharedStringItem>().Select(s => s.InnerText).ToList() ?? [];
        if (part.GetPartById(id) is not WorksheetPart worksheet || worksheet.Worksheet is null) return data;
        var rows = worksheet.Worksheet.Descendants<Row>();
        var first = true;
        foreach (var row in rows)
        {
            var cells = row.Elements<Cell>().ToDictionary(c => Column(c.CellReference?.Value), c => CellText(c, strings));
            if (first) { first = false; continue; }
            string C(string column) => cells.TryGetValue(column, out var v) ? v.Trim() : string.Empty;
            var person = string.Join(' ', new[] { C("E"), C("D") }.Where(p => p.Length > 0));
            var entity = C("B");
            var name = person.Length > 0 ? person : entity;
            if (name.Length == 0) continue;
            var imo = ImoIn("IMO " + C("G"));
            var type = person.Length > 0 ? "Individual" : imo is not null ? "Vessel" : "Entity";
            var programme = C("A").Split(" / ")[0].Trim();
            var reference = programme.Length > 0 && C("J").Length > 0 ? $"{programme} {C("J")}" : null;
            data.Entries.Add(NewEntry("Canada", name, type, Clean(programme), reference, CanadaPage) with { Imo = imo });
            foreach (var alias in C("F").Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (alias.Length > 1 && alias != name) data.Entries.Add(NewEntry("Canada", alias, type, Clean(programme), reference, CanadaPage) with { Imo = imo });
        }
        return data;
    }

    private static string Column(string? reference) => new((reference ?? string.Empty).TakeWhile(char.IsAsciiLetter).ToArray());

    private static string CellText(Cell cell, List<string> strings)
    {
        var value = cell.CellValue?.Text ?? cell.InnerText;
        return cell.DataType?.Value == CellValues.SharedString && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) && i < strings.Count
            ? strings[i]
            : value;
    }

    // Targets still in force (their newest modification isn't "de-listed"): the primary name from
    // its parts in order, every other name, and the programme its sanctions set belongs to.
    internal static ListData ReadSwiss(TextReader text)
    {
        var data = new ListData([], []);
        var programmeOfSet = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = XmlReader.Create(text, SafeXml);
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.Name is not ("sanctions-program" or "target")) { reader.Read(); continue; }
            if (reader.Name == "sanctions-program")
            {
                var programme = (XElement)XNode.ReadFrom(reader);
                var key = programme.Elements("program-key").FirstOrDefault(k => (string?)k.Attribute("lang") == "eng")?.Value.Trim();
                foreach (var set in programme.Elements("sanctions-set"))
                    if ((string?)set.Attribute("ssid") is { } ssid && key is not null) programmeOfSet.TryAdd(ssid, key);
                continue;
            }
            var target = (XElement)XNode.ReadFrom(reader);
            var latest = target.Elements("modification")
                .OrderByDescending(m => (string?)m.Attribute("effective-date") ?? (string?)m.Attribute("enactment-date") ?? string.Empty, StringComparer.Ordinal)
                .FirstOrDefault();
            if ((string?)latest?.Attribute("modification-type") == "de-listed") continue;
            var body = target.Element("individual") ?? target.Element("entity") ?? target.Element("object");
            if (body is null) continue;
            var type = body.Name.LocalName switch { "individual" => "Individual", "entity" => "Entity", _ => Clean((string?)body.Attribute("object-type")) ?? "Object" };
            var setId = target.Element("sanctions-set-id")?.Value.Trim();
            var programmeName = setId is not null && programmeOfSet.TryGetValue(setId, out var p) ? p : null;
            var reference = (string?)target.Attribute("ssid") is { } targetId ? "SECO " + targetId : null;
            foreach (var name in body.Elements("identity").Elements("name"))
            {
                var full = string.Join(' ', name.Elements("name-part")
                    .OrderBy(part => (string?)part.Attribute("name-part-type") == "family-name" ? 1 : 0)
                    .ThenBy(part => int.TryParse((string?)part.Attribute("order"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var o) ? o : 99)
                    .Select(part => part.Element("value")?.Value.Trim())
                    .Where(v => !string.IsNullOrEmpty(v)));
                if (full.Length > 0) data.Entries.Add(NewEntry("Switzerland", full, type, programmeName, reference, SwissPage));
            }
        }
        return data;
    }

    // An Excel workbook has to be read from a seekable stream, so it is buffered first.
    private async Task<ListData> LoadWorkbookAsync(string name, Func<Stream, ListData> read, string url, CancellationToken cancellationToken)
    {
        if (Skipped(name)) return new ListData([], []);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(PerListTimeout);
        try
        {
            using var response = await httpClient.GetAsync(url, limit.Token);
            response.EnsureSuccessStatusCode();
            var buffer = new MemoryStream(await response.Content.ReadAsByteArrayAsync(limit.Token));
            return read(buffer);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidDataException
            or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException && !cancellationToken.IsCancellationRequested)
        {
            NoteFailure(name, ex);
            return new ListData([], []);
        }
    }
}
