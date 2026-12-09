using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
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
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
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
            || uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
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
            || uri.AbsolutePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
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
            (extractedTitle, fullText) = await ExtractFullHtmlAsync(normalizedUrl, html, ct);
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
