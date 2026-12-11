using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services;

// SentinelGPT playbooks (11-12-26, intelligence unit 21). Someone asked, so the model call goes where
// a person's requests go (their Mac first); without one the brief is written from the facts.
public sealed class ThreatPlaybookService(
    IThreatInvestigator investigator,
    IThreatIntelWorkspaceService workspace,
    IThreatCaseService cases,
    IPeopleSearchService people,
    IOrganisationIntelService organisations,
    IOllamaService ollama,
    IOptions<ContentStudioOptions> studio,
    ILogger<ThreatPlaybookService> logger,
    IIntelGraphService? graph = null) : IThreatPlaybookService
{
    private static readonly TimeSpan ModelTimeout = TimeSpan.FromMinutes(2);

    public async Task<PlaybookResult> RunAsync(PlaybookRequest request, string owner, CancellationToken cancellationToken = default)
    {
        var target = request.Target?.Trim() ?? string.Empty;
        if (target.Length is < 2 or > 300) throw new ArgumentException("Give a domain, IP, hash, CVE, address, person or company to investigate.");
        var kind = PlaybookKinds.Resolve(target, request.Kind);
        if (kind == PlaybookKinds.Person && (request.Purpose?.Trim().Length ?? 0) < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException("Searching for a person needs a reason, kept in your people search log (at least 10 characters).");

        // A person is searched before any case is opened: a search the safeguards hold back (a
        // repeat search of a private person) leaves nothing behind.
        PeopleSearchResult? person = null;
        if (kind == PlaybookKinds.Person)
        {
            try { person = await people.SearchAsync(new PeopleSearchRequest(target, request.Purpose!.Trim()), owner, cancellationToken); }
            catch (PeopleSearchReasonRequiredException ex) { throw new ArgumentException(ex.Message + " Run this search from the People tab, which asks for it."); }
        }

        var steps = new List<string>();
        var (caseId, caseTitle) = await CaseAsync(request.CaseId, target, owner, cancellationToken);
        steps.Add(request.CaseId is null ? $"Opened the case “{caseTitle}”" : $"Using the case “{caseTitle}”");

        IReadOnlyList<PlaybookFact> facts;
        IReadOnlyList<PlaybookSource> sources;
        if (kind == PlaybookKinds.Indicator)
        {
            var indicator = ThreatIndicatorClassifier.Classify(target);
            if (indicator.Kind == IndicatorKind.Unknown) throw new ArgumentException("That doesn't look like an IP, domain, URL, hash, CVE, email or crypto address.");
            var snapshot = await investigator.RunAsync(indicator, cancellationToken);
            var saved = await workspace.SaveInvestigationAsync(indicator.Value, indicator.Kind, ThreatInvestigationSummary.Summarize(indicator, snapshot), snapshot, owner, cancellationToken);
            await cases.AddInvestigationAsync(caseId, saved.Id, owner, cancellationToken);
            steps.Add($"Ran every lookup for the {indicator.Kind} and filed it in the case");
            (facts, sources) = PlaybookBrief.FromInvestigation(indicator, snapshot, $"/admin/threat-intel?investigation={saved.Id}");
        }
        else if (kind == PlaybookKinds.Company)
        {
            var found = await organisations.SearchAsync(target, cancellationToken);
            await RecordCompanyAsync(owner, found, cancellationToken);
            steps.Add($"Searched the GLEIF company register and the sanctions lists ({found.Entities.Count} registered, {found.Sanctions.Count} listed)");
            (facts, sources) = PlaybookBrief.FromOrganisation(found);
        }
        else
        {
            var found = person!;
            steps.Add($"Searched public records for the person ({found.Records.Count} record{(found.Records.Count == 1 ? "" : "s")}), logged with your reason");
            (facts, sources) = PlaybookBrief.FromPeople(found);
        }

        var (bluf, body, byModel) = await WriteAsync(target, kind, facts, sources, cancellationToken);
        steps.Add(byModel ? "SentinelGPT wrote the brief; every line cites its source" : "Wrote the brief from the findings");
        var note = await cases.AddNoteAsync(caseId, $"Playbook brief: {target}", body, owner, cancellationToken)
            ?? throw new InvalidOperationException("The brief couldn't be added to the case.");
        return new PlaybookResult(caseId, caseTitle, note.Id, kind, bluf, sources.Count, byModel, steps);
    }

    // G1 adapter: the company register and sanctions answers go into the person's graph.
    private async Task RecordCompanyAsync(string owner, OrganisationSearchResult found, CancellationToken ct)
    {
        var batch = IntelGraphAdapters.FromOrganisation(found);
        if (graph is null || batch.IsEmpty) return;
        try
        {
            await graph.RecordAsync(owner, new IntelReadInput("GLEIF and sanctions lists", null, System.Text.Json.JsonSerializer.Serialize(found), DateTimeOffset.UtcNow),
                batch.Entities, batch.Facts, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Playbook: the company answers couldn't be added to the intelligence graph.");
        }
    }

    private async Task<(Guid Id, string Title)> CaseAsync(Guid? caseId, string target, string owner, CancellationToken ct)
    {
        if (caseId is { } id)
        {
            var existing = await cases.GetAsync(id, owner, ct) ?? throw new ArgumentException("That case isn't one of yours.");
            return (existing.Case.Id, existing.Case.Title);
        }
        var created = await cases.CreateAsync($"Investigation: {target}", "Opened by a SentinelGPT playbook.", owner, ct);
        return (created.Id, created.Title);
    }

    private async Task<(string Bluf, string Body, bool ByModel)> WriteAsync(string target, string kind, IReadOnlyList<PlaybookFact> facts,
        IReadOnlyList<PlaybookSource> sources, CancellationToken ct)
    {
        if (facts.Count > 0)
        {
            try
            {
                var (system, user) = PlaybookBrief.Prompt(target, kind, facts, sources);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ModelTimeout);
                var answer = await ollama.GenerateAsync(studio.Value.Model, system, user, timeout.Token);
                if (PlaybookBrief.FromModel(answer, sources) is { } written) return (written.Bluf, written.Body, true);
            }
            catch (ServerAiUnavailableException) { /* no model: the plain brief */ }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Playbook: SentinelGPT couldn't write the brief; writing it from the findings alone.");
            }
        }
        var (bluf, body) = PlaybookBrief.Plain(target, facts, sources);
        return (bluf, body, false);
    }
}
