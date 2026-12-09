using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.WorldNewsKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UglyToad.PdfPig;

namespace GwsBusinessSuite.Infrastructure.Services;

public sealed partial class WorldNewsService
{
    private const int MaxDocumentBytes = 25 * 1024 * 1024;
    private const int MaxDocumentChars = 500_000;
    private const int MaxSynopsisInputChars = 24_000;

    private const string DocumentSynopsisPrompt = """
        You are SentinelGPT, writing a clear, neutral, thorough general synopsis of a primary document, released file, court/government report, or full article saved in the user's offline archive.
        Rules:
        - Base your synopsis strictly on the document text provided. Do not invent facts, names, dates, or numbers.
        - State clearly what kind of document or release this is, who issued or wrote it (if stated), and its date/period (if stated).
        - Summarize the main findings, claims, actions, named entities, and key figures or dates in 4 to 8 sentences.
        - Add 2 to 4 concise bullet points under "Key takeaways & gaps:" noting the most concrete facts established and any notable redactions, missing context, or unanswered questions in the text itself.
        """;

    public sealed record ReleasedDocumentHit(
        string Title,
        string Url,
        string Source,
        string Kind,
        string Snippet,
        int? PageCount = null,
        string? PublishedAt = null);

    private static readonly HashSet<string> DocumentQueryStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "released", "release", "files", "file", "documents", "document", "docs", "doc",
        "forms", "form", "papers", "records", "archive", "the", "of", "for", "and"
    };

    public async Task<IReadOnlyList<ReleasedDocumentHit>> SearchReleasedDocumentsAsync(
        string query,
        IOllamaWebSearchService? webSearch,
        CancellationToken ct = default)
    {
        var rawQuery = (query ?? string.Empty).Trim();
        if (rawQuery.Length < 2) return [];

        var coreTokens = rawQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !DocumentQueryStopWords.Contains(t))
            .ToArray();
        var coreQuery = coreTokens.Length > 0 ? string.Join(' ', coreTokens) : rawQuery;

        var http = _httpClientFactory.CreateClient(HttpClientName);

        var dcTask = SearchDocumentCloudAsync(http, coreQuery, ct);
        var iaTask = SearchInternetArchiveAsync(http, coreQuery, ct);
        var frTask = SearchFederalRegisterAsync(http, coreQuery, ct);
        var webGeneralTask = SearchWebDocumentsAsync(webSearch, rawQuery, ct);
        var webPdfTask = SearchWebDocumentsAsync(webSearch, $"{coreQuery} filetype:pdf", ct);

        await Task.WhenAll(dcTask, iaTask, frTask, webGeneralTask, webPdfTask);

        var combined = new List<ReleasedDocumentHit>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var batch in new[] { await dcTask, await frTask, await webPdfTask, await iaTask, await webGeneralTask })
        {
            foreach (var item in batch)
            {
                if (string.IsNullOrWhiteSpace(item.Url) || !seen.Add(item.Url)) continue;
                combined.Add(item);
            }
        }

        return combined.Take(40).ToList();
    }

    private async Task<IReadOnlyList<ReleasedDocumentHit>> SearchDocumentCloudAsync(HttpClient http, string query, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var builder = new UriBuilder(Uri.UriSchemeHttps, "api.documentcloud.org")
            {
                Path = "/api/documents/search/",
                Query = $"q={Uri.EscapeDataString(query)}&per_page=15"
            };
            using var response = await http.GetAsync(builder.Uri, timeout.Token);
            if (!response.IsSuccessStatusCode) return [];

            using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: timeout.Token);
            if (json is null || !json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return [];

            var hits = new List<ReleasedDocumentHit>();
            foreach (var item in results.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
                var pdfUrl = item.TryGetProperty("pdf_url", out var p) ? p.GetString()?.Trim() : null;
                var canonicalUrl = item.TryGetProperty("canonical_url", out var c) ? c.GetString()?.Trim() : null;
                var targetUrl = !string.IsNullOrWhiteSpace(pdfUrl) ? pdfUrl : canonicalUrl;
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(targetUrl)) continue;

                var desc = item.TryGetProperty("description", out var d) ? d.GetString()?.Trim() ?? string.Empty : string.Empty;
                int? pages = item.TryGetProperty("pages", out var pg) && pg.TryGetInt32(out var pgVal) ? pgVal : null;
                var org = item.TryGetProperty("organization", out var o) && o.ValueKind == JsonValueKind.Object && o.TryGetProperty("name", out var on)
                    ? on.GetString()?.Trim()
                    : null;
                var created = item.TryGetProperty("created_at", out var ca) ? ca.GetString() : null;
                var date = DateTimeOffset.TryParse(created, out var dto) ? dto.ToString("yyyy-MM-dd") : null;

                hits.Add(new ReleasedDocumentHit(
                    title,
                    targetUrl,
                    string.IsNullOrWhiteSpace(org) ? "DocumentCloud" : $"DocumentCloud · {org}",
                    "PDF",
                    desc,
                    pages,
                    date));
            }
            return hits;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "World News: DocumentCloud search failed for {Query}", query);
            return [];
        }
    }

    private async Task<IReadOnlyList<ReleasedDocumentHit>> SearchInternetArchiveAsync(HttpClient http, string query, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var q = $"({query}) AND mediatype:texts";
            var builder = new UriBuilder(Uri.UriSchemeHttps, "archive.org")
            {
                Path = "/advancedsearch.php",
                Query = $"q={Uri.EscapeDataString(q)}&fl[]=identifier,title,description,publicdate,creator&rows=15&page=1&output=json"
            };
            using var response = await http.GetAsync(builder.Uri, timeout.Token);
            if (!response.IsSuccessStatusCode) return [];

            using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: timeout.Token);
            if (json is null
                || !json.RootElement.TryGetProperty("response", out var resp)
                || !resp.TryGetProperty("docs", out var docs)
                || docs.ValueKind != JsonValueKind.Array)
                return [];

            var hits = new List<ReleasedDocumentHit>();
            foreach (var item in docs.EnumerateArray())
            {
                var id = item.TryGetProperty("identifier", out var idEl) ? idEl.GetString()?.Trim() : null;
                var title = item.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;

                var desc = string.Empty;
                if (item.TryGetProperty("description", out var d))
                {
                    desc = d.ValueKind == JsonValueKind.Array
                        ? string.Join(" ", d.EnumerateArray().Select(x => x.GetString()).Where(s => !string.IsNullOrWhiteSpace(s)))
                        : d.GetString() ?? string.Empty;
                }
                var creator = item.TryGetProperty("creator", out var cr) && cr.ValueKind == JsonValueKind.String
                    ? cr.GetString()?.Trim()
                    : null;
                var pubDate = item.TryGetProperty("publicdate", out var pd) ? pd.GetString() : null;
                var date = DateTimeOffset.TryParse(pubDate, out var dto) ? dto.ToString("yyyy-MM-dd") : null;

                var detailUri = new UriBuilder(Uri.UriSchemeHttps, "archive.org")
                {
                    Path = $"/details/{Uri.EscapeDataString(id)}"
                }.Uri.ToString();

                hits.Add(new ReleasedDocumentHit(
                    title,
                    detailUri,
                    string.IsNullOrWhiteSpace(creator) ? "Internet Archive" : $"Internet Archive · {creator}",
                    "Archive Text/PDF",
                    StripBasicHtml(desc),
                    null,
                    date));
            }
            return hits;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "World News: Internet Archive search failed for {Query}", query);
            return [];
        }
    }

    private async Task<IReadOnlyList<ReleasedDocumentHit>> SearchFederalRegisterAsync(HttpClient http, string query, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var builder = new UriBuilder(Uri.UriSchemeHttps, "www.federalregister.gov")
            {
                Path = "/api/v1/documents.json",
                Query = $"conditions[term]={Uri.EscapeDataString(query)}&per_page=10"
            };
            using var response = await http.GetAsync(builder.Uri, timeout.Token);
            if (!response.IsSuccessStatusCode) return [];

            using var json = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: timeout.Token);
            if (json is null || !json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return [];

            var hits = new List<ReleasedDocumentHit>();
            foreach (var item in results.EnumerateArray())
            {
                var title = item.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
                var pdfUrl = item.TryGetProperty("pdf_url", out var p) ? p.GetString()?.Trim() : null;
                var htmlUrl = item.TryGetProperty("html_url", out var h) ? h.GetString()?.Trim() : null;
                var targetUrl = !string.IsNullOrWhiteSpace(pdfUrl) ? pdfUrl : htmlUrl;
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(targetUrl)) continue;

                var abs = item.TryGetProperty("abstract", out var a) ? a.GetString()?.Trim() ?? string.Empty : string.Empty;
                var date = item.TryGetProperty("publication_date", out var pd) ? pd.GetString() : null;
                hits.Add(new ReleasedDocumentHit(
                    title,
                    targetUrl,
                    "Federal Register",
                    !string.IsNullOrWhiteSpace(pdfUrl) ? "PDF" : "Government",
                    abs,
                    null,
                    date));
            }
            return hits;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "World News: Federal Register search failed for {Query}", query);
            return [];
        }
    }

    private async Task<IReadOnlyList<ReleasedDocumentHit>> SearchWebDocumentsAsync(
        IOllamaWebSearchService? webSearch,
        string query,
        CancellationToken ct)
    {
        if (webSearch is null || !webSearch.IsConfigured) return [];
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var results = await webSearch.SearchAsync(query, 10, timeout.Token);
            return results
                .Where(r => r.Url.StartsWith("http", StringComparison.Ordinal))
                .Select(r =>
                {
                    var host = Uri.TryCreate(r.Url, UriKind.Absolute, out var u) ? u.Host.Replace("www.", string.Empty) : "Web";
                    var kind = r.Url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? "PDF" : "Web";
                    return new ReleasedDocumentHit(r.Title, r.Url, host, kind, r.Content);
                })
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "World News: Web document search failed for {Query}", query);
            return [];
        }
    }

    private static string StripBasicHtml(string raw) =>
        string.IsNullOrWhiteSpace(raw) ? string.Empty : NormalizeWhitespace(Regex.Replace(raw, "<[^>]+>", " "));

    public async Task<SavedDocument> PullAndSaveDocumentAsync(
        string url,
        string? titleHint = null,
        string? sourceHint = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("A valid http or https URL is required.", nameof(url));
        }

        var normalizedUrl = uri.ToString();
        var existing = await Task.Run(() => Store.GetSavedDocumentByUrl(normalizedUrl), ct);
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.Synopsis))
                return await RefreshDocumentSynopsisAsync(existing.Id, ct) ?? existing;
            return existing;
        }

        var http = _httpClientFactory.CreateClient(HttpClientName);
        var fetchUri = await ResolveDownloadUriAsync(http, uri, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, fetchUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/pdf"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain", 0.8));

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var bytes = await ReadBoundedBytesAsync(response.Content, MaxDocumentBytes, ct);
        if (bytes.Length == 0)
            throw new InvalidOperationException("The remote URL returned an empty response.");

        var isPdf = mediaType.Contains("pdf", StringComparison.OrdinalIgnoreCase)
            || fetchUri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || (bytes.Length >= 4 && bytes[0] == '%' && bytes[1] == 'P' && bytes[2] == 'D' && bytes[3] == 'F');

        string extractedTitle;
        string fullText;
        string contentType;
        int pageCount;

        if (isPdf)
        {
            contentType = "pdf";
            (extractedTitle, fullText, pageCount) = ExtractPdf(bytes);
        }
        else if (mediaType.Contains("text/plain", StringComparison.OrdinalIgnoreCase)
            || fetchUri.AbsolutePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
        {
            contentType = "text";
            pageCount = 0;
            extractedTitle = string.Empty;
            fullText = NormalizeWhitespace(Encoding.UTF8.GetString(bytes));
        }
        else
        {
            contentType = "html";
            pageCount = 0;
            var html = DecodeHtml(bytes, response.Content.Headers.ContentType?.CharSet);
            (extractedTitle, fullText) = await ExtractFullHtmlAsync(fetchUri.ToString(), html, ct);
        }

        if (string.IsNullOrWhiteSpace(fullText))
            throw new InvalidOperationException("No readable text could be extracted from that document.");

        if (fullText.Length > MaxDocumentChars)
            fullText = fullText[..MaxDocumentChars].TrimEnd() + "\n\n[Truncated at 500,000 characters for local storage]";

        var title = !string.IsNullOrWhiteSpace(extractedTitle)
            ? extractedTitle.Trim()
            : !string.IsNullOrWhiteSpace(titleHint)
                ? titleHint.Trim()
                : uri.Segments.LastOrDefault()?.Trim('/') is { Length: > 0 } seg
                    ? Uri.UnescapeDataString(seg)
                    : uri.Host;

        var source = !string.IsNullOrWhiteSpace(sourceHint)
            ? sourceHint.Trim()
            : uri.Host.Replace("www.", string.Empty, StringComparison.OrdinalIgnoreCase);

        var (synopsis, model) = await GenerateSynopsisAsync(title, source, fullText, ct);

        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedUrl)))[..16];
        var doc = new SavedDocument(
            id,
            normalizedUrl,
            title,
            source,
            contentType,
            fullText,
            synopsis,
            model,
            DateTimeOffset.UtcNow,
            fullText.Length,
            pageCount);

        await Task.Run(() => Store.SaveDocument(doc), ct);
        return doc;
    }

    private static async Task<Uri> ResolveDownloadUriAsync(HttpClient http, Uri uri, CancellationToken ct)
    {
        if (!uri.Host.EndsWith("archive.org", StringComparison.OrdinalIgnoreCase)
            || !uri.AbsolutePath.StartsWith("/details/", StringComparison.OrdinalIgnoreCase))
        {
            return uri;
        }

        try
        {
            var identifier = uri.AbsolutePath["/details/".Length..].Trim('/');
            if (string.IsNullOrWhiteSpace(identifier) || identifier.Contains('/')) return uri;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var metaUri = new UriBuilder(Uri.UriSchemeHttps, "archive.org")
            {
                Path = $"/metadata/{Uri.EscapeDataString(identifier)}/files"
            }.Uri;
            using var resp = await http.GetAsync(metaUri, timeout.Token);
            if (!resp.IsSuccessStatusCode) return uri;

            using var json = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: timeout.Token);
            if (json is null || !json.RootElement.TryGetProperty("result", out var files) || files.ValueKind != JsonValueKind.Array)
                return uri;

            string? bestPdf = null;
            string? bestTxt = null;
            foreach (var file in files.EnumerateArray())
            {
                var name = file.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (bestPdf is null && name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) bestPdf = name;
                else if (bestTxt is null && name.EndsWith("_djvu.txt", StringComparison.OrdinalIgnoreCase)) bestTxt = name;
                else if (bestTxt is null && name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) bestTxt = name;
            }

            var chosen = bestPdf ?? bestTxt;
            if (!string.IsNullOrWhiteSpace(chosen))
            {
                return new UriBuilder(Uri.UriSchemeHttps, "archive.org")
                {
                    Path = $"/download/{Uri.EscapeDataString(identifier)}/{Uri.EscapeDataString(chosen)}"
                }.Uri;
            }
        }
        catch (Exception) { }

        return uri;
    }

    public async Task<SavedDocument?> RefreshDocumentSynopsisAsync(string id, CancellationToken ct = default)
    {
        var doc = await Task.Run(() => Store.GetSavedDocument(id), ct);
        if (doc is null) return null;

        var (synopsis, model) = await GenerateSynopsisAsync(doc.Title, doc.Source, doc.FullText, ct);
        if (string.IsNullOrWhiteSpace(synopsis) || string.IsNullOrWhiteSpace(model))
            return doc;

        await Task.Run(() => Store.UpdateDocumentSynopsis(id, synopsis, model), ct);
        return doc with { Synopsis = synopsis, SynopsisModel = model };
    }

    private async Task<(string? Synopsis, string? Model)> GenerateSynopsisAsync(
        string title,
        string source,
        string fullText,
        CancellationToken ct)
    {
        if (_serverHasNoModel || string.IsNullOrWhiteSpace(fullText))
            return (null, null);

        try
        {
            var sample = BuildSynopsisSample(fullText, MaxSynopsisInputChars);
            var prompt = $"Title: {title}\nSource: {source}\nLength: {fullText.Length:N0} characters\n\nDocument text:\n{sample}";

            using var standAside = _workloads is null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                : CancellationTokenSource.CreateLinkedTokenSource(ct, _workloads.InteractiveArrivedToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(standAside.Token);
            limit.CancelAfter(TimeSpan.FromMinutes(2));

            await using var scope = _scopes.CreateAsyncScope();
            var reply = await scope.ServiceProvider.GetRequiredService<IOllamaService>()
                .GenerateAsync(_model, DocumentSynopsisPrompt, prompt, 2048, limit.Token);

            var writtenBy = _serverHasNoModel ? "SentinelGPT on the Mac" : _model;
            return string.IsNullOrWhiteSpace(reply) ? (null, null) : (reply.Trim(), writtenBy);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "World News: SentinelGPT synopsis unavailable for {Title}", title);
            return (null, null);
        }
    }

    private static string BuildSynopsisSample(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var head = (int)(maxChars * 0.55);
        var mid = (int)(maxChars * 0.25);
        var tail = maxChars - head - mid - 120;
        var midStart = Math.Max(head, (text.Length / 2) - (mid / 2));
        var tailStart = Math.Max(midStart + mid, text.Length - tail);
        return $"{text[..head]}\n\n[... middle excerpt ...]\n\n{text[midStart..(midStart + mid)]}\n\n[... end excerpt ...]\n\n{text[tailStart..]}";
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        var total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new InvalidOperationException($"Document exceeds maximum size of {maxBytes / (1024 * 1024)} MB.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static (string Title, string FullText, int PageCount) ExtractPdf(byte[] bytes)
    {
        using var pdf = PdfDocument.Open(bytes);
        var title = pdf.Information?.Title?.Trim() ?? string.Empty;
        var sb = new StringBuilder();
        var pageCount = pdf.NumberOfPages;
        for (var i = 1; i <= pageCount; i++)
        {
            var pageText = pdf.GetPage(i).Text;
            if (string.IsNullOrWhiteSpace(pageText)) continue;
            if (pageCount > 1)
                sb.AppendLine($"--- Page {i} of {pageCount} ---");
            sb.AppendLine(NormalizeWhitespace(pageText));
            sb.AppendLine();
        }
        return (title, sb.ToString().Trim(), pageCount);
    }

    private static async Task<(string Title, string FullText)> ExtractFullHtmlAsync(string url, string html, CancellationToken ct)
    {
        var reader = new SmartReader.Reader(url, html);
        var article = await reader.GetArticleAsync();
        var smartTitle = article?.Title?.Trim() ?? string.Empty;
        var smartText = article is { IsReadable: true } && !string.IsNullOrWhiteSpace(article.TextContent)
            ? NormalizeWhitespace(article.TextContent)
            : string.Empty;

        var parser = new HtmlParser();
        var doc = await parser.ParseDocumentAsync(html, ct);
        if (string.IsNullOrWhiteSpace(smartTitle))
            smartTitle = doc.Title?.Trim() ?? string.Empty;

        foreach (var el in doc.QuerySelectorAll("script, style, noscript, svg, nav, footer"))
            el.Remove();

        var domText = NormalizeWhitespace(doc.Body?.TextContent ?? string.Empty);
        var fullText = smartText.Length >= domText.Length * 0.5 && smartText.Length >= 400
            ? smartText
            : domText.Length > smartText.Length ? domText : smartText;

        return (smartTitle, fullText);
    }

    private static string DecodeHtml(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"')).GetString(bytes);
            }
            catch (ArgumentException) { }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static string NormalizeWhitespace(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
        normalized = MultiSpace().Replace(normalized, " ");
        normalized = MultiNewline().Replace(normalized, "\n\n");
        return normalized.Trim();
    }

    [GeneratedRegex(@"[ \t]{2,}")]
    private static partial Regex MultiSpace();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiNewline();
}
