using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;

namespace GwsBusinessSuite.Infrastructure.Services;

// "Changed since last time?" for clients that re-read the same public pages on a timer (06-12-26):
// Civic Watch re-downloaded every Georgia government page every 15 minutes, Media Watch its feeds
// hourly. A plain GET that came back with an ETag or Last-Modified is remembered (body and content
// headers); the next GET of that URL asks If-None-Match / If-Modified-Since, and a 304 is handed back to
// the caller as the remembered 200, so callers need no change. Only small, unauthenticated GETs are
// kept, at most MaxEntries of them (the oldest dropped first).
public sealed class ConditionalGetCache
{
    internal const int MaxEntries = 2_000;
    internal const int MaxBodyBytes = 2 * 1024 * 1024;

    internal sealed record Entry(string? ETag, DateTimeOffset? LastModified, byte[] Body, IReadOnlyList<KeyValuePair<string, IEnumerable<string>>> ContentHeaders, DateTimeOffset StoredAt);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _notModified;

    public long NotModifiedAnswers => Interlocked.Read(ref _notModified);

    internal bool TryGet(string url, out Entry entry) => _entries.TryGetValue(url, out entry!);

    internal void Store(string url, Entry entry)
    {
        if (_entries.Count >= MaxEntries && !_entries.ContainsKey(url))
            foreach (var oldest in _entries.OrderBy(e => e.Value.StoredAt).Take(MaxEntries / 10).ToList())
                _entries.TryRemove(oldest.Key, out _);
        _entries[url] = entry;
    }

    internal void CountNotModified() => Interlocked.Increment(ref _notModified);
}

public sealed class ConditionalGetHandler(ConditionalGetCache cache) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is null || request.Headers.Authorization is not null
            || request.Headers.IfNoneMatch.Count > 0 || request.Headers.IfModifiedSince is not null)
            return await base.SendAsync(request, cancellationToken);

        var url = request.RequestUri.AbsoluteUri;
        var known = cache.TryGet(url, out var entry);
        if (known)
        {
            if (entry.ETag is { } etag && EntityTagHeaderValue.TryParse(etag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            else if (entry.LastModified is { } modified) request.Headers.IfModifiedSince = modified;
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (known && response.StatusCode == HttpStatusCode.NotModified)
        {
            cache.CountNotModified();
            var replay = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Version = response.Version, Content = new ByteArrayContent(entry.Body) };
            foreach (var header in entry.ContentHeaders) replay.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Dispose();
            return replay;
        }

        if (response.StatusCode == HttpStatusCode.OK && (response.Headers.ETag is not null || response.Content.Headers.LastModified is not null)
            && response.Content.Headers.ContentLength is null or <= ConditionalGetCache.MaxBodyBytes)
        {
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            var headers = response.Content.Headers.ToList();
            if (body.Length <= ConditionalGetCache.MaxBodyBytes)
                cache.Store(url, new ConditionalGetCache.Entry(response.Headers.ETag?.ToString(), response.Content.Headers.LastModified, body, headers, DateTimeOffset.UtcNow));
            // The body was read; give the caller a fresh copy with the same headers.
            var copy = new ByteArrayContent(body);
            foreach (var header in headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = copy;
        }
        return response;
    }
}
