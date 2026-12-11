using System.Text.Json.Nodes;
using GwsBusinessSuite.Application.SentinelAgent;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Infrastructure.Services.SentinelAgent;

// "Investigate this domain / person / company" (11-12-26, intelligence unit 21): runs a playbook
// (ThreatPlaybookService) and reports the case it filed it in and the brief's bottom line. Threat
// Intelligence is an Admin page. Undo removes the brief, and the case too when the playbook opened it.
public sealed class ThreatPlaybookAgentTools(IThreatPlaybookService playbooks, IThreatCaseService cases) : ISentinelAgentToolset
{
    private static readonly string[] Roles = [AppRoles.Admin];

    public SentinelAgentArea Area { get; } = new("investigate", "investigate a domain, IP, hash, CVE, crypto address, person or company into a case",
        ["investigate", "look into", "dig into", "background check", "who is", "who owns", "threat intel", "ioc", "indicator", "playbook", "case"]);

    public IEnumerable<ISentinelAgentTool> Tools =>
    [
        new SentinelAgentTool(
            "investigate",
            "Investigate something and write a sourced brief into a case: a domain, IP, URL, file hash, CVE, email or crypto address (every threat lookup), a company (company register and sanctions lists) or a person (public records; needs the reason). Opens a new case unless a case id is given.",
            SentinelAgentJson.Schema(
                ("target", "string", "What to investigate: \"example.com\", \"8.8.8.8\", \"Acme Holdings Ltd\", \"Jane Smith\"", true),
                ("kind", "string", "auto (default), indicator, person or company", false),
                ("reason", "string", "Why, for a person (kept in the person search log)", false),
                ("case_id", "string", "Add to this case instead of opening one", false)),
            SentinelAgentRisk.Change, Roles,
            args => $"Investigating {args.OptionalText("target")}",
            InvestigateAsync,
            UndoAsync)
    ];

    private async Task<SentinelAgentToolResult> InvestigateAsync(JsonObject args, SentinelAgentToolContext context, CancellationToken ct)
    {
        var kind = args.OptionalText("kind")?.Trim().ToLowerInvariant() ?? PlaybookKinds.Auto;
        if (!PlaybookKinds.All.Contains(kind)) kind = PlaybookKinds.Auto;
        Guid? caseId = Guid.TryParse(args.OptionalText("case_id"), out var id) ? id : null;
        PlaybookResult result;
        try
        {
            result = await playbooks.RunAsync(new PlaybookRequest(args.Text("target"), kind, caseId, args.OptionalText("reason")), context.User.Username, ct);
        }
        catch (ArgumentException ex)
        {
            throw new SentinelAgentToolException(ex.Message);
        }
        var link = $"/admin/threat-intel?view=cases&case={result.CaseId}";
        return SentinelAgentToolResult.Of(
            new { caseTitle = result.CaseTitle, kind = result.Kind, bluf = result.Bluf, sources = result.SourceCount, steps = result.Steps, link },
            new SentinelAgentChange($"Investigated {args.Text("target")} into “{result.CaseTitle}”", "case", result.CaseId.ToString(), result.CaseTitle, link,
                SentinelAgentJson.Serialize(new Undo(result.CaseId, result.BriefEntryId, caseId is null))));
    }

    private async Task UndoAsync(string undoJson, SentinelAgentToolContext context, CancellationToken ct)
    {
        var undo = SentinelAgentJson.Deserialize<Undo>(undoJson);
        if (undo.OpenedCase) await cases.DeleteAsync(undo.CaseId, context.User.Username, ct);
        else await cases.DeleteEntryAsync(undo.CaseId, undo.BriefId, context.User.Username, ct);
    }

    private sealed record Undo(Guid CaseId, Guid BriefId, bool OpenedCase);
}
