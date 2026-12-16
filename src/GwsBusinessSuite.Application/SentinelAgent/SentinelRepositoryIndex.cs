using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.SentinelAgent;

public sealed record RepoIndexSyncResult(int IndexedFiles, int UpdatedFiles, int SkippedUnchanged, int RemovedFiles, int ExcludedFiles);

public sealed record RepoSearchHit(string RelativePath, int StartLine, int EndLine, string Citation, string Snippet, double Score);

public sealed record RepoFileSlice(string RelativePath, int StartLine, int EndLine, int TotalLines, string Citation, string Content);

public sealed record RepoIndexStats(int FileCount, int TotalLines, DateTimeOffset? LastSyncedAt);

public interface ISentinelRepositoryIndexService
{
    Task<RepoIndexSyncResult> SyncAsync(string rootPath, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RepoSearchHit>> SearchAsync(string query, int maxResults = 8, CancellationToken cancellationToken = default);
    Task<RepoFileSlice?> ReadLinesAsync(string relativePath, int startLine, int endLine, CancellationToken cancellationToken = default);
    Task<RepoIndexStats> GetStatsAsync(CancellationToken cancellationToken = default);
}

// Sanitized incremental codebase index for SentinelGPT (GWS 1.0 P1).
// Strictly excludes secrets, build outputs, databases, binaries, gitignored local docs, and
// user-private content, and redacts secret-like patterns before persisting or citing lines.
public sealed partial class SentinelRepositoryIndexService(IAppDbContext db) : ISentinelRepositoryIndexService
{
    private const int MaxFileBytes = 256 * 1024;
    private const int MaxIndexedCharsPerFile = 64_000;
    private const int MaxReadSliceLines = 80;

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".css", ".js", ".json", ".yml", ".yaml", ".csproj", ".slnx",
        ".sh", ".py", ".props", ".targets", ".xml", ".xaml", ".sql"
    };

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".vs", ".vscode", ".idea", ".claude", ".github-cache",
        "bin", "obj", "node_modules", "artifacts", "TestResults",
        "data", "logs", "backups", "docs", "Migrations", "lib"
    };

    private static readonly string[] ExcludedFileNameFragments =
    [
        "secret", "credential", "password", "token", "privatekey", "apikey"
    ];

    private static readonly HashSet<string> ExcludedExactFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "appsettings.Production.json",
        "appsettings.Development.json",
        "appsettings.Local.json",
        "ApplicationDbContextModelSnapshot.cs"
    };

    public static bool IsAllowedRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return false;
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (normalized.Contains("..", StringComparison.Ordinal)) return false;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (ExcludedDirectories.Contains(segments[i])) return false;
        }

        var fileName = segments[^1];
        if (fileName.StartsWith(".env", StringComparison.OrdinalIgnoreCase)) return false;
        if (ExcludedExactFileNames.Contains(fileName)) return false;
        if (fileName.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.EndsWith(".user", StringComparison.OrdinalIgnoreCase)) return false;
        if (fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".mmdb", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".gwsbackup", StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var fragment in ExcludedFileNameFragments)
        {
            // Keep source code files that implement secret protection (e.g., SecretProtector.cs)
            // out of the config exclusion, while excluding config/data files named *secret*.json/yml/txt/xml.
            var ext = Path.GetExtension(fileName);
            if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".razor", StringComparison.OrdinalIgnoreCase)
                && fileName.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var extension = Path.GetExtension(fileName);
        return !string.IsNullOrEmpty(extension) && AllowedExtensions.Contains(extension);
    }

    public static string SanitizeContent(string content)
    {
        if (string.IsNullOrEmpty(content)) return string.Empty;
        var sanitized = PrivateKeyBlockRegex().Replace(content, "[REDACTED_PRIVATE_KEY]");
        sanitized = BearerOrProviderTokenRegex().Replace(sanitized, "$1[REDACTED]");
        sanitized = SecretAssignmentRegex().Replace(sanitized, "$1[REDACTED]");
        return sanitized.Length <= MaxIndexedCharsPerFile
            ? sanitized
            : sanitized[..MaxIndexedCharsPerFile];
    }

    public async Task<RepoIndexSyncResult> SyncAsync(string rootPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            throw new DirectoryNotFoundException($"Repository root '{rootPath}' does not exist.");

        var fullRoot = Path.GetFullPath(rootPath);
        var existing = await db.SentinelRepoIndexEntries
            .OrderBy(x => x.Id)
            .ToDictionaryAsync(x => x.RelativePath, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int indexed = 0, updated = 0, unchanged = 0, excluded = 0;

        foreach (var filePath in EnumerateCandidateFiles(fullRoot, ref excluded))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(fullRoot, filePath).Replace('\\', '/');
            if (!IsAllowedRelativePath(relative))
            {
                excluded++;
                continue;
            }

            var info = new FileInfo(filePath);
            if (info.Length == 0 || info.Length > MaxFileBytes)
            {
                excluded++;
                continue;
            }

            var rawBytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
            if (Array.IndexOf(rawBytes, (byte)0) >= 0)
            {
                excluded++;
                continue;
            }

            seenPaths.Add(relative);
            var sha = Convert.ToHexString(SHA256.HashData(rawBytes));
            if (existing.TryGetValue(relative, out var current)
                && string.Equals(current.ContentSha256, sha, StringComparison.OrdinalIgnoreCase))
            {
                unchanged++;
                continue;
            }

            var rawText = Encoding.UTF8.GetString(rawBytes);
            var sanitized = SanitizeContent(rawText);
            var lines = sanitized.Split('\n');
            var summary = BuildSummary(relative, lines);

            if (current is not null)
            {
                current.ContentSha256 = sha;
                current.LineCount = lines.Length;
                current.LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
                current.IndexedSummary = summary;
                current.IndexedContent = sanitized;
                current.UpdatedAt = DateTimeOffset.UtcNow;
                updated++;
            }
            else
            {
                await db.SentinelRepoIndexEntries.AddAsync(new SentinelRepoIndexEntry
                {
                    RelativePath = relative,
                    ContentSha256 = sha,
                    LineCount = lines.Length,
                    LastWriteUtcTicks = info.LastWriteTimeUtc.Ticks,
                    IndexedSummary = summary,
                    IndexedContent = sanitized
                }, cancellationToken);
                indexed++;
            }
        }

        var toRemove = existing.Values.Where(entry => !seenPaths.Contains(entry.RelativePath)).ToList();
        if (toRemove.Count > 0)
            db.SentinelRepoIndexEntries.RemoveRange(toRemove);

        await db.SaveChangesAsync(cancellationToken);
        return new RepoIndexSyncResult(indexed, updated, unchanged, toRemove.Count, excluded);
    }

    public async Task<IReadOnlyList<RepoSearchHit>> SearchAsync(string query, int maxResults = 8, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        maxResults = Math.Clamp(maxResults, 1, 25);

        var terms = TokenizeQuery(query);
        if (terms.Count == 0) return [];

        var entries = await db.SentinelRepoIndexEntries.AsNoTracking()
            .OrderBy(x => x.RelativePath)
            .ToListAsync(cancellationToken);

        var hits = new List<RepoSearchHit>();
        foreach (var entry in entries)
        {
            var pathScore = terms.Count(t => entry.RelativePath.Contains(t, StringComparison.OrdinalIgnoreCase)) * 3.0;
            var lines = entry.IndexedContent.Split('\n');
            var bestLineIndex = -1;
            var bestLineScore = 0.0;
            var matchedTermsInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                var lineScore = 0.0;
                foreach (var term in terms)
                {
                    if (line.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        lineScore += 2.0;
                        matchedTermsInFile.Add(term);
                    }
                }
                if (lineScore > bestLineScore)
                {
                    bestLineScore = lineScore;
                    bestLineIndex = i;
                }
            }

            var totalScore = pathScore + bestLineScore + matchedTermsInFile.Count * 1.5;
            if (totalScore <= 0) continue;

            var anchor = bestLineIndex >= 0 ? bestLineIndex : 0;
            var startIdx = Math.Max(0, anchor - 2);
            var endIdx = Math.Min(lines.Length - 1, anchor + 3);
            var snippetBuilder = new StringBuilder();
            for (var i = startIdx; i <= endIdx; i++)
                snippetBuilder.AppendLine($"{i + 1}: {lines[i].TrimEnd('\r')}");

            var startLine = startIdx + 1;
            var endLine = endIdx + 1;
            hits.Add(new RepoSearchHit(
                entry.RelativePath,
                startLine,
                endLine,
                $"{entry.RelativePath}:{startLine}-{endLine}",
                snippetBuilder.ToString().TrimEnd(),
                totalScore));
        }

        return hits
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    public async Task<RepoFileSlice?> ReadLinesAsync(string relativePath, int startLine, int endLine, CancellationToken cancellationToken = default)
    {
        var normalized = (relativePath ?? string.Empty).Replace('\\', '/').TrimStart('/');
        if (!IsAllowedRelativePath(normalized)) return null;

        var entry = await db.SentinelRepoIndexEntries.AsNoTracking()
            .OrderBy(x => x.Id)
            .FirstOrDefaultAsync(x => x.RelativePath == normalized, cancellationToken);
        if (entry is null) return null;

        var lines = entry.IndexedContent.Split('\n');
        var clampedStart = Math.Clamp(startLine, 1, Math.Max(1, lines.Length));
        var clampedEnd = Math.Clamp(endLine, clampedStart, Math.Min(lines.Length, clampedStart + MaxReadSliceLines - 1));

        var sb = new StringBuilder();
        for (var i = clampedStart - 1; i < clampedEnd; i++)
            sb.AppendLine($"{i + 1}: {lines[i].TrimEnd('\r')}");

        return new RepoFileSlice(
            entry.RelativePath,
            clampedStart,
            clampedEnd,
            lines.Length,
            $"{entry.RelativePath}:{clampedStart}-{clampedEnd}",
            sb.ToString().TrimEnd());
    }

    public async Task<RepoIndexStats> GetStatsAsync(CancellationToken cancellationToken = default)
    {
        var rows = await db.SentinelRepoIndexEntries.AsNoTracking()
            .OrderBy(x => x.Id)
            .Select(x => new { x.LineCount, x.UpdatedAt, x.CreatedAt })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return new RepoIndexStats(0, 0, null);
        var latest = rows.Max(x => x.UpdatedAt ?? x.CreatedAt);
        return new RepoIndexStats(rows.Count, rows.Sum(x => x.LineCount), latest);
    }

    private static IEnumerable<string> EnumerateCandidateFiles(string fullRoot, ref int excluded)
    {
        var results = new List<string>();
        var stack = new Stack<string>();
        stack.Push(fullRoot);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(subDir);
                if (ExcludedDirectories.Contains(name))
                {
                    excluded++;
                    continue;
                }
                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(dir))
                results.Add(file);
        }

        return results;
    }

    private static string BuildSummary(string relativePath, string[] lines)
    {
        var declarations = lines
            .Select(line => line.Trim())
            .Where(line =>
                line.StartsWith("public ", StringComparison.Ordinal)
                || line.StartsWith("internal ", StringComparison.Ordinal)
                || line.StartsWith("interface ", StringComparison.Ordinal)
                || line.StartsWith("@page ", StringComparison.Ordinal))
            .Take(8);
        return $"{relativePath} ({lines.Length} lines): {string.Join(" | ", declarations)}";
    }

    private static List<string> TokenizeQuery(string query) =>
        QueryTokenRegex().Matches(query)
            .Select(m => m.Value.Trim())
            .Where(t => t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToList();

    [GeneratedRegex(@"[A-Za-z0-9_./:-]+")]
    private static partial Regex QueryTokenRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z0-9 ]*PRIVATE KEY-----", RegexOptions.IgnoreCase)]
    private static partial Regex PrivateKeyBlockRegex();

    [GeneratedRegex(@"(?i)\b(Bearer\s+|sk-|ghp_|gho_|ghu_|github_pat_|AKIA)[A-Za-z0-9_\-\.=+/]{8,}")]
    private static partial Regex BearerOrProviderTokenRegex();

    [GeneratedRegex(@"(?im)\b((?:password|passwd|api[_-]?key|client[_-]?secret|access[_-]?token|refresh[_-]?token|connectionstring|device[_-]?secret)\s*[:=]\s*[""']?)[^""'\r\n;,\s]{6,}")]
    private static partial Regex SecretAssignmentRegex();
}
