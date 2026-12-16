using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

public sealed class RepositoryAgentTools(ISentinelRepositoryIndexService repoIndex) : ISentinelAgentToolset
{
    public SentinelAgentArea Area { get; } = new(
        "repository",
        "sanitized incremental codebase search and file:line citations (Admin only)",
        ["codebase", "repository", "repo", "source code", "file", "line", "citation", "implementation"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "search_repository",
            "Search the sanitized repository index for code symbols, files, and exact file:line citations.",
            SentinelAgentJson.Schema(
                ("query", "string", "Keywords, class name, route, or symbol to search for", true),
                ("limit", "integer", "Max results (1-15, default 6)", false)),
            SentinelAgentRisk.Read,
            [AppRoles.Admin],
            _ => "Searching sanitized repository index",
            async (args, _, ct) =>
            {
                var query = args.Text("query");
                var limit = Math.Clamp(ReadInt(args, "limit", 6), 1, 15);
                var hits = await repoIndex.SearchAsync(query, limit, ct);
                return SentinelAgentToolResult.Of(new
                {
                    query,
                    count = hits.Count,
                    hits = hits.Select(h => new { h.Citation, h.RelativePath, h.StartLine, h.EndLine, h.Snippet })
                });
            }),
        new SentinelAgentTool(
            "read_repository_lines",
            "Read a bounded sanitized line range from an indexed repository file with exact file:line citation.",
            SentinelAgentJson.Schema(
                ("relativePath", "string", "Repository-relative file path from search_repository", true),
                ("startLine", "integer", "1-based starting line number", true),
                ("endLine", "integer", "1-based ending line number (max 80 lines per read)", true)),
            SentinelAgentRisk.Read,
            [AppRoles.Admin],
            _ => "Reading sanitized repository lines",
            async (args, _, ct) =>
            {
                var path = args.Text("relativePath");
                var startLine = ReadInt(args, "startLine", 1);
                var endLine = ReadInt(args, "endLine", startLine + 30);
                var slice = await repoIndex.ReadLinesAsync(path, startLine, endLine, ct)
                    ?? throw new SentinelAgentToolException($"'{path}' is not in the sanitized repository index.");
                return SentinelAgentToolResult.Of(slice);
            })
    ];

    private static int ReadInt(System.Text.Json.Nodes.JsonObject args, string key, int fallback) =>
        args[key] is { } node && int.TryParse(node.ToString(), out var parsed) ? parsed : fallback;
}
