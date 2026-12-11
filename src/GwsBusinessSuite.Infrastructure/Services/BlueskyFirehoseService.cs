using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.NewsIntelligence;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services;

// The Bluesky keyword watch (11-12-26, intelligence unit 19): reads Bluesky's open Jetstream firehose
// (new public posts only, no account or key) while any active Media Watch topic has "Also watch
// Bluesky" ticked, and keeps the posts that hold one of its keywords. About 50 KB a second while it
// runs, so it disconnects as soon as nothing asks for it. A refusal (403/429 at the handshake) pauses
// it for a day, like RefusedHostPause.
public sealed class BlueskyFirehoseService(
    IAppDbContextFactory dbFactory,
    TimeProvider time,
    ILogger<BlueskyFirehoseService> logger) : BackgroundService, IBlueskyWatchService
{
    private static readonly TimeSpan TopicReload = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Flush = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Prune = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<(Guid, long), int> _perTopicHour = new();
    private volatile BlueskyWatchStatus _status = BlueskyWatchStatus.Idle;
    private long _seen;
    private long _matched;
    private long _lastTimeUs;
    private DateTimeOffset? _pausedUntil;
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    public BlueskyWatchStatus Status => _status with { Seen = Interlocked.Read(ref _seen), Matched = Interlocked.Read(ref _matched) };

    public async Task<IReadOnlyList<BlueskyPostView>> ListAsync(Guid? topicId = null, int limit = 100, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var topics = await db.WatchedTopics.AsNoTracking().Select(t => new { t.Id, t.Name, t.ColorHex }).ToDictionaryAsync(t => t.Id, ct);
        var query = db.BlueskyPosts.AsNoTracking();
        if (topicId is { } id) query = query.Where(p => p.TopicId == id);
        var posts = await query.OrderByDescending(p => p.PostedAtUnixSeconds).ThenBy(p => p.Id).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
        return posts.Where(p => topics.ContainsKey(p.TopicId))
            .Select(p => new BlueskyPostView(p.Id, p.TopicId, topics[p.TopicId].Name, topics[p.TopicId].ColorHex, p.Text, p.MatchedKeyword, p.Did,
                BlueskyWatchRules.WebUrl(p.Uri), DateTimeOffset.FromUnixTimeSeconds(p.PostedAtUnixSeconds)))
            .ToList();
    }

    public async Task SetWatchAsync(Guid topicId, bool watch, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var topic = await db.WatchedTopics.FirstOrDefaultAsync(t => t.Id == topicId, ct);
        if (topic is null || topic.WatchBluesky == watch) return;
        topic.WatchBluesky = watch;
        await db.SaveChangesAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); }
        catch (OperationCanceledException) { return; }

        var backoff = TimeSpan.FromSeconds(30);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var topics = await LoadTopicsAsync(stoppingToken);
                if (topics.Count == 0 || _pausedUntil > time.GetUtcNow())
                {
                    _status = _status with { Wanted = topics.Count > 0, Connected = false };
                    await Task.Delay(TopicReload, time, stoppingToken);
                    continue;
                }
                _status = _status with { Wanted = true };
                await ReadFirehoseAsync(topics, stoppingToken);
                backoff = TimeSpan.FromSeconds(30);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _status = _status with { Connected = false, LastError = "The Bluesky firehose dropped; reconnecting." };
                logger.LogInformation(ex, "Bluesky firehose: connection lost; retrying in {Delay}.", backoff);
                try { await Task.Delay(backoff, time, stoppingToken); }
                catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 300));
            }
        }
    }

    private async Task<IReadOnlyList<BlueskyTopicKeywords>> LoadTopicsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.WatchedTopics.AsNoTracking().Where(t => t.WatchBluesky && t.IsActive).Select(t => new { t.Id, t.Keywords }).ToListAsync(ct);
        return rows.Select(r => new BlueskyTopicKeywords(r.Id, BlueskyWatchRules.Keywords(r.Keywords))).Where(t => t.Keywords.Count > 0).ToList();
    }

    private async Task ReadFirehoseAsync(IReadOnlyList<BlueskyTopicKeywords> topics, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("User-Agent", "GwsBusinessSuite (Bluesky keyword watch)");
        var url = BlueskyWatchRules.Endpoint;
        // A short gap (a restart, a dropped connection) is filled from where it left off.
        var lastUs = Interlocked.Read(ref _lastTimeUs);
        if (lastUs > 0 && time.GetUtcNow() - DateTimeOffset.FromUnixTimeMilliseconds(lastUs / 1000) < TimeSpan.FromMinutes(10))
            url += "&cursor=" + (lastUs - 5_000_000);
        try
        {
            await socket.ConnectAsync(new Uri(url), ct);
        }
        catch (WebSocketException) when (socket.HttpStatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
        {
            _pausedUntil = time.GetUtcNow() + RefusedHostPause.Pause;
            _status = _status with { Connected = false, LastError = $"Bluesky refused the connection ({(int)socket.HttpStatusCode}); trying again after {_pausedUntil.Value.ToLocalTime():dd-MM-yy HH:mm}." };
            logger.LogWarning("Bluesky firehose refused the connection ({Status}); paused for a day.", (int)socket.HttpStatusCode);
            return;
        }

        _status = _status with { Connected = true, LastError = null };
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        var pending = new List<(Guid TopicId, string Keyword, JetstreamPost Post)>();
        var nextFlush = time.GetUtcNow() + Flush;
        var nextReload = time.GetUtcNow() + TopicReload;
        try
        {
            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, result.Count);
                if (message.Length > 1024 * 1024) { message.SetLength(0); continue; }
                if (!result.EndOfMessage) continue;

                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                if (BlueskyWatchRules.Parse(json) is { } post)
                {
                    Interlocked.Increment(ref _seen);
                    if (post.TimeUs > 0) Interlocked.Exchange(ref _lastTimeUs, post.TimeUs);
                    _status = _status with { LastPostAt = post.PostedAt };
                    foreach (var (topicId, keyword) in BlueskyWatchRules.Matches(post, topics))
                    {
                        var hour = post.PostedAt.ToUnixTimeSeconds() / 3600;
                        if (_perTopicHour.AddOrUpdate((topicId, hour), 1, (_, n) => n + 1) > BlueskyWatchRules.MaxPerTopicPerHour) continue;
                        pending.Add((topicId, keyword, post));
                    }
                }

                var now = time.GetUtcNow();
                if (now >= nextFlush)
                {
                    await SaveAsync(pending, ct);
                    pending.Clear();
                    nextFlush = now + Flush;
                }
                if (now >= nextReload)
                {
                    // Keywords changed or the last watch was turned off: pick it up without reconnecting.
                    topics = await LoadTopicsAsync(ct);
                    if (topics.Count == 0) break;
                    nextReload = now + TopicReload;
                }
            }
        }
        finally
        {
            if (pending.Count > 0) await SaveAsync(pending, CancellationToken.None);
            _status = _status with { Connected = false };
            if (socket.State == WebSocketState.Open)
            {
                try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None); }
                catch (WebSocketException) { /* already gone */ }
            }
        }
    }

    // Saves the matches (one row per topic and post), then, hourly, drops what's past a week or
    // beyond each topic's cap.
    internal async Task SaveAsync(IReadOnlyList<(Guid TopicId, string Keyword, JetstreamPost Post)> matches, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (matches.Count > 0)
        {
            var uris = matches.Select(m => m.Post.Uri).Distinct().ToList();
            var existing = (await db.BlueskyPosts.AsNoTracking().Where(p => uris.Contains(p.Uri)).Select(p => new { p.TopicId, p.Uri }).ToListAsync(ct))
                .Select(p => (p.TopicId, p.Uri)).ToHashSet();
            foreach (var (topicId, keyword, post) in matches)
            {
                if (!existing.Add((topicId, post.Uri))) continue;
                db.BlueskyPosts.Add(new BlueskyPost
                {
                    TopicId = topicId, Uri = post.Uri, Did = post.Did, Text = post.Text, MatchedKeyword = keyword,
                    Langs = string.Join(',', post.Langs), PostedAtUnixSeconds = post.PostedAt.ToUnixTimeSeconds(), CreatedBy = "bluesky-watch"
                });
                Interlocked.Increment(ref _matched);
            }
            await db.SaveChangesAsync(ct);
        }

        var now = time.GetUtcNow();
        if (now - _lastPrune < Prune) return;
        _lastPrune = now;
        var cutoff = (now - BlueskyWatchRules.Keep).ToUnixTimeSeconds();
        await db.BlueskyPosts.Where(p => p.PostedAtUnixSeconds < cutoff).ExecuteDeleteAsync(ct);
        var overflow = (await db.BlueskyPosts.AsNoTracking().Select(p => new { p.Id, p.TopicId, p.PostedAtUnixSeconds }).ToListAsync(ct))
            .GroupBy(p => p.TopicId)
            .SelectMany(g => g.OrderByDescending(p => p.PostedAtUnixSeconds).Skip(BlueskyWatchRules.MaxPerTopic).Select(p => p.Id))
            .ToList();
        if (overflow.Count > 0) await db.BlueskyPosts.Where(p => overflow.Contains(p.Id)).ExecuteDeleteAsync(ct);
        foreach (var key in _perTopicHour.Keys.Where(k => k.Item2 < now.ToUnixTimeSeconds() / 3600 - 1).ToList()) _perTopicHour.TryRemove(key, out _);
    }
}
