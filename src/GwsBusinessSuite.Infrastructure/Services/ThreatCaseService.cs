using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services;

// Investigation cases (04-12-26, OSINT expansion phase 3). Every query filters on CreatedBy, so a
// case is only ever read or changed by the person who opened it.
public sealed class ThreatCaseService(
    ApplicationDbContext dbContext,
    IWikiService wikiService,
    HttpClient httpClient,
    IOptions<ThreatIntelOptions> options,
    TimeProvider timeProvider,
    ILogger<ThreatCaseService> logger,
    GwsBusinessSuite.Application.Intelligence.IIntelLedger? ledger = null) : IThreatCaseService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const long MaxEvidenceBytes = ThreatCaseLimits.MaxEvidenceBytes;

    public async Task<IReadOnlyList<HazardFeature>> ListCountryPinsAsync(
        string username, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username)) return [];

        var snapshots = await (
            from threatCase in dbContext.ThreatCases.AsNoTracking()
            join entry in dbContext.ThreatCaseEntries.AsNoTracking() on threatCase.Id equals entry.CaseId
            join investigation in dbContext.ThreatInvestigations.AsNoTracking() on entry.InvestigationId equals (Guid?)investigation.Id
            where threatCase.CreatedBy == username && entry.Kind == ThreatCaseEntryKinds.Indicator
            select new { threatCase.Id, investigation.ResultJson }).ToListAsync(cancellationToken);

        // Saved IP reputation and registry data give country hints only. Send counts to the
        // renderer, without any case titles, addresses or investigation contents.
        return snapshots.Select(row =>
            {
                var snapshot = Deserialize(row.ResultJson);
                var country = ResolveCountry(snapshot);
                return (CaseId: row.Id, Country: country);
            })
            .Where(row => row.Country is not null)
            .GroupBy(row => row.Country!)
            .OrderBy(group => group.Key.Name, StringComparer.Ordinal)
            .Select(group =>
            {
                var count = group.Select(row => row.CaseId).Distinct().Count();
                return new HazardFeature($"case-country-{group.Key.Code}", HazardKinds.CaseCountry, group.Key.Name,
                    string.Create(CultureInfo.InvariantCulture, $"{count} of your cases have a saved country hint here. The marker shows the country centre."),
                    group.Key.Latitude, group.Key.Longitude, "minor", "", null);
            }).ToList();
    }

    public async Task<IReadOnlyList<ThreatCaseSummary>> ListAsync(string username, CancellationToken cancellationToken = default)
    {
        var cases = await dbContext.ThreatCases.AsNoTracking().Where(c => c.CreatedBy == username).ToListAsync(cancellationToken);
        var ids = cases.Select(c => c.Id).ToList();
        var counts = await dbContext.ThreatCaseEntries.AsNoTracking().Where(e => ids.Contains(e.CaseId))
            .GroupBy(e => e.CaseId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        // SQLite can't order by DateTimeOffset; sort after materializing.
        return cases.Select(c => ToSummary(c, counts.GetValueOrDefault(c.Id)))
            .OrderBy(c => c.Status == ThreatCaseStatuses.Closed).ThenByDescending(c => c.UpdatedAt ?? c.CreatedAt).ToList();
    }

    public async Task<ThreatCaseSummary> CreateAsync(string title, string? description, string username, CancellationToken cancellationToken = default)
    {
        var entity = new ThreatCase
        {
            Title = Truncate(string.IsNullOrWhiteSpace(title) ? "Untitled case" : title.Trim(), 200),
            Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
            CreatedBy = username,
            CreatedAt = timeProvider.GetUtcNow(),
        };
        dbContext.ThreatCases.Add(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return ToSummary(entity, 0);
    }

    public async Task<ThreatCaseDetail?> GetAsync(Guid caseId, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindAsync(caseId, username, cancellationToken);
        if (entity is null) return null;
        var entries = (await dbContext.ThreatCaseEntries.AsNoTracking().Where(e => e.CaseId == caseId).ToListAsync(cancellationToken))
            .OrderBy(e => e.CreatedAt).Select(ToView).ToList();
        var links = await dbContext.ThreatCaseLinks.AsNoTracking().Where(l => l.CaseId == caseId)
            .Select(l => new ThreatCaseLinkView(l.HypothesisId, l.EntryId, l.Supports)).ToListAsync(cancellationToken);

        var investigationIds = entries.Where(e => e.InvestigationId is not null).Select(e => e.InvestigationId!.Value).ToList();
        var snapshots = (await dbContext.ThreatInvestigations.AsNoTracking().Where(i => investigationIds.Contains(i.Id))
                .Select(i => new { i.Id, i.ResultJson }).ToListAsync(cancellationToken))
            .ToDictionary(i => i.Id, i => Deserialize(i.ResultJson));
        var indicators = entries.Where(e => e.Kind == ThreatCaseEntryKinds.Indicator)
            .Select(e => new ThreatCaseIndicator(e, e.InvestigationId is { } id ? snapshots.GetValueOrDefault(id) : null)).ToList();

        var countries = indicators.Select(indicator => ResolveCountry(indicator.Snapshot)).OfType<WorldNewsCountry>()
            .GroupBy(country => country).OrderBy(group => group.Key.Name, StringComparer.Ordinal)
            .Select(group => new ThreatCaseCountry(group.Key.Code, group.Key.Name, group.Key.Latitude,
                group.Key.Longitude, group.Count())).ToList();

        var hypothesisIds = entries.Where(e => e.Kind == ThreatCaseEntryKinds.Hypothesis).Select(e => e.Id).ToList();
        var revisions = await dbContext.ThreatCaseVerdictRevisions.AsNoTracking()
            .Where(v => hypothesisIds.Contains(v.HypothesisId))
            .Select(v => new ThreatCaseVerdictChange(v.HypothesisId, v.PreviousVerdict, v.Verdict, v.Rationale, v.ChangedBy, v.ChangedAt))
            .ToListAsync(cancellationToken);
        var timeline = ThreatCaseAnalysis.BuildTimeline(entries, indicators)
            .Concat(revisions.Select(revision => new ThreatCaseEvent(revision.ChangedAt,
                $"Verdict changed to {revision.Verdict}: {entries.First(e => e.Id == revision.HypothesisId).Title}", "verdict", false)))
            .OrderBy(e => e.At).ToList();
        return new ThreatCaseDetail(ToSummary(entity, entries.Count), entries, links, ThreatCaseAnalysis.BuildGraph(indicators), timeline, countries)
        {
            VerdictChanges = revisions.OrderBy(v => v.ChangedAt).ToList(),
        };
    }

    private static WorldNewsCountry? ResolveCountry(ThreatInvestigationSnapshot? snapshot) =>
        WorldNewsPlaces.Instance.Country(snapshot?.Domain?.IpReputation?.CountryCode?.Trim())
        ?? WorldNewsPlaces.Instance.Country(snapshot?.Network?.Country?.Trim());

    public async Task<bool> SetStatusAsync(Guid caseId, string status, string username, CancellationToken cancellationToken = default)
    {
        if (status is not (ThreatCaseStatuses.Open or ThreatCaseStatuses.Closed)) return false;
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        entity.Status = status;
        await TouchAsync(entity, username, cancellationToken);
        return true;
    }

    public async Task<bool> DeleteAsync(Guid caseId, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        var entries = await dbContext.ThreatCaseEntries.Where(e => e.CaseId == caseId).ToListAsync(cancellationToken);
        foreach (var file in entries.Where(e => e.StoragePath is not null)) TryDeleteFile(file.StoragePath!);
        dbContext.ThreatCaseLinks.RemoveRange(await dbContext.ThreatCaseLinks.Where(l => l.CaseId == caseId).ToListAsync(cancellationToken));
        dbContext.ThreatCaseEntries.RemoveRange(entries);
        dbContext.ThreatCases.Remove(entity);
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<ThreatCaseEntryView?> AddInvestigationAsync(Guid caseId, Guid investigationId, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return null;
        var existing = await dbContext.ThreatCaseEntries.AsNoTracking()
            .FirstOrDefaultAsync(e => e.CaseId == caseId && e.InvestigationId == investigationId, cancellationToken);
        if (existing is not null) return ToView(existing);
        var investigation = await dbContext.ThreatInvestigations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == investigationId, cancellationToken);
        if (investigation is null) return null;
        return await AddEntryAsync(entity, new ThreatCaseEntry
        {
            CaseId = caseId, Kind = ThreatCaseEntryKinds.Indicator, Title = Truncate(investigation.Query, 500), Body = investigation.Summary,
            IndicatorKind = investigation.Kind, InvestigationId = investigation.Id, CreatedBy = username,
        }, username, cancellationToken);
    }

    public async Task<ThreatCaseEntryView?> AddPublicProfileAsync(Guid caseId, Guid identityId, string source, string url, string username, CancellationToken cancellationToken = default)
    {
        var host = source switch { "GitHub" => "github.com", "GitLab" => "gitlab.com", _ => null };
        if (host is null || url.Length > 500 || !Uri.TryCreate(url, UriKind.Absolute, out var profile)
            || profile.Scheme != Uri.UriSchemeHttps || profile.Host != host || !profile.IsDefaultPort || profile.UserInfo.Length != 0
            || profile.Query.Length != 0 || profile.Fragment.Length != 0)
            return null;

        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return null;
        var identity = await dbContext.ThreatWatchIdentities.AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == identityId && i.CreatedBy == username, cancellationToken);
        if (identity is null || identity.Kind != WatchedIdentityKinds.Username || identity.LastCheckedAt is not { } checkedAt)
            return null;
        if (!string.Equals(profile.AbsolutePath, "/" + Uri.EscapeDataString(identity.Value), StringComparison.OrdinalIgnoreCase))
            return null;

        url = profile.AbsoluteUri;

        var existing = await dbContext.ThreatCaseEntries.AsNoTracking()
            .Where(e => e.CaseId == caseId && e.Kind == ThreatCaseEntryKinds.Indicator && e.Title == url)
            .OrderBy(e => e.Id).FirstOrDefaultAsync(cancellationToken);
        if (existing is not null) return ToView(existing);

        return await AddEntryAsync(entity, new ThreatCaseEntry
        {
            CaseId = caseId, Kind = ThreatCaseEntryKinds.Indicator, Title = url,
            Body = $"Username match reported by {source} on {checkedAt.UtcDateTime:dd-MM-yy HH:mm} UTC. Verify who owns the account.",
            IndicatorKind = "Public profile", CreatedBy = username,
        }, username, cancellationToken);
    }

    public async Task<ThreatCaseEntryView?> AddNoteAsync(Guid caseId, string title, string? body, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null || string.IsNullOrWhiteSpace(title)) return null;
        return await AddEntryAsync(entity, new ThreatCaseEntry
        {
            CaseId = caseId, Kind = ThreatCaseEntryKinds.Note, Title = Truncate(title.Trim(), 500), Body = body?.Trim(), CreatedBy = username,
        }, username, cancellationToken);
    }

    public async Task<ThreatCaseEntryView?> AddHypothesisAsync(Guid caseId, string statement, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null || string.IsNullOrWhiteSpace(statement)) return null;
        return await AddEntryAsync(entity, new ThreatCaseEntry
        {
            CaseId = caseId, Kind = ThreatCaseEntryKinds.Hypothesis, Title = Truncate(statement.Trim(), 500), Verdict = ThreatCaseVerdicts.Open, CreatedBy = username,
        }, username, cancellationToken);
    }

    public async Task<ThreatCaseEntryView?> AddEvidenceAsync(Guid caseId, string fileName, Stream content, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return null;
        var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "evidence" : fileName);
        var directory = Path.Combine(options.Value.EvidencePath, caseId.ToString("N"));
        Directory.CreateDirectory(directory);
        var entryId = Guid.NewGuid();
        var path = Path.Combine(directory, entryId.ToString("N"));

        // Hash while writing, so the recorded SHA-256 is of exactly the bytes kept.
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long size = 0;
        await using (var file = File.Create(path))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                size += read;
                if (size > MaxEvidenceBytes)
                {
                    await file.DisposeAsync();
                    TryDeleteFile(path);
                    throw new InvalidOperationException($"Evidence files are limited to {MaxEvidenceBytes / 1024 / 1024} MB.");
                }
                sha.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
        }
        var fileHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        var added = await AddEntryAsync(entity, new ThreatCaseEntry
        {
            Id = entryId, CaseId = caseId, Kind = ThreatCaseEntryKinds.Evidence, Title = Truncate(safeName, 500), StoragePath = path,
            Sha256 = fileHash, SizeBytes = size, CreatedBy = username,
        }, username, cancellationToken);
        // The proof log (G7, 11-12-26): the file's own SHA-256 is in the hashed summary, so the chain vouches for the bytes.
        if (added is not null && ledger is not null)
            await ledger.AppendAsync(username, GwsBusinessSuite.Application.Intelligence.IntelLedgerKinds.Evidence,
                $"Evidence file {safeName} ({size:N0} bytes) in case {entity.Title}, SHA-256 {fileHash}", fileHash, $"{caseId}|{entryId}", cancellationToken);
        return added;
    }

    public async Task<ThreatCaseEntryView?> ArchiveUrlAsync(Guid caseId, string url, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        var indicator = ThreatIndicatorClassifier.Classify(url);
        if (entity is null || indicator.Kind is not (IndicatorKind.Url or IndicatorKind.Domain)) return null;
        var target = indicator.Kind == IndicatorKind.Domain ? $"https://{indicator.Value}/" : indicator.Value;

        // Save Page Now without an account: the response lands on (or points to) /web/<timestamp>/<url>.
        using var response = await httpClient.GetAsync("https://web.archive.org/save/" + target, cancellationToken);
        var final = response.RequestMessage?.RequestUri?.ToString();
        var snapshot = final is not null && final.Contains("/web/", StringComparison.Ordinal) ? final
            : response.Content.Headers.ContentLocation is { } location ? new Uri(new Uri("https://web.archive.org"), location).ToString()
            : null;
        if (snapshot is null)
        {
            logger.LogInformation("Wayback didn't return a snapshot for {Url}: {Status}", target, response.StatusCode);
            throw new HttpRequestException("The Wayback Machine didn't archive the page just now. Try again in a minute.");
        }
        return await AddEntryAsync(entity, new ThreatCaseEntry
        {
            CaseId = caseId, Kind = ThreatCaseEntryKinds.Snapshot, Title = Truncate(target, 500), Url = snapshot, CreatedBy = username,
        }, username, cancellationToken);
    }

    public Task<bool> SetVerdictAsync(Guid caseId, Guid hypothesisId, string verdict, string username, CancellationToken cancellationToken = default) =>
        RecordVerdictAsync(caseId, hypothesisId, verdict, null, username, cancellationToken);

    public async Task<bool> RecordVerdictAsync(Guid caseId, Guid hypothesisId, string verdict, string? rationale, string username, CancellationToken cancellationToken = default)
    {
        rationale = rationale?.Trim();
        if (!ThreatCaseVerdicts.All.Contains(verdict) || rationale?.Length > ThreatCaseLimits.MaxVerdictRationaleLength) return false;
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        var hypothesis = await dbContext.ThreatCaseEntries.FirstOrDefaultAsync(e => e.Id == hypothesisId && e.CaseId == caseId && e.Kind == ThreatCaseEntryKinds.Hypothesis, cancellationToken);
        if (hypothesis is null) return false;
        var previousVerdict = hypothesis.Verdict ?? ThreatCaseVerdicts.Open;
        if (previousVerdict == verdict) return true;

        var revision = new ThreatCaseVerdictRevision
        {
            HypothesisId = hypothesisId, PreviousVerdict = previousVerdict, Verdict = verdict,
            Rationale = string.IsNullOrEmpty(rationale) ? null : rationale,
            ChangedBy = username, ChangedAt = timeProvider.GetUtcNow(),
        };
        hypothesis.Verdict = verdict;
        dbContext.ThreatCaseVerdictRevisions.Add(revision);
        try { await TouchAsync(entity, username, cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.Entry(revision).State = EntityState.Detached;
            await dbContext.Entry(hypothesis).ReloadAsync(cancellationToken);
            await dbContext.Entry(entity).ReloadAsync(cancellationToken);
            return false;
        }
        return true;
    }

    public async Task<bool> SetHypothesisQuestionsAsync(Guid caseId, Guid hypothesisId, string? questions, string username, CancellationToken cancellationToken = default)
    {
        questions = questions?.Trim();
        if (questions?.Length > ThreatCaseLimits.MaxHypothesisQuestionsLength) return false;
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        var hypothesis = await dbContext.ThreatCaseEntries.FirstOrDefaultAsync(
            entry => entry.Id == hypothesisId && entry.CaseId == caseId && entry.Kind == ThreatCaseEntryKinds.Hypothesis, cancellationToken);
        if (hypothesis is null) return false;
        hypothesis.Body = string.IsNullOrEmpty(questions) ? null : questions;
        await TouchAsync(entity, username, cancellationToken);
        return true;
    }

    public async Task<bool> LinkAsync(Guid caseId, Guid hypothesisId, Guid entryId, bool supports, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null || hypothesisId == entryId) return false;
        var ids = await dbContext.ThreatCaseEntries.AsNoTracking().Where(e => e.CaseId == caseId && (e.Id == hypothesisId || e.Id == entryId))
            .Select(e => new { e.Id, e.Kind }).ToListAsync(cancellationToken);
        if (ids.Count != 2 || ids.First(i => i.Id == hypothesisId).Kind != ThreatCaseEntryKinds.Hypothesis
            || ids.First(i => i.Id == entryId).Kind == ThreatCaseEntryKinds.Hypothesis) return false;
        var link = await dbContext.ThreatCaseLinks.FirstOrDefaultAsync(l => l.HypothesisId == hypothesisId && l.EntryId == entryId, cancellationToken);
        if (link is null) dbContext.ThreatCaseLinks.Add(new ThreatCaseLink { CaseId = caseId, HypothesisId = hypothesisId, EntryId = entryId, Supports = supports, CreatedBy = username });
        else link.Supports = supports;
        await TouchAsync(entity, username, cancellationToken);
        return true;
    }

    public async Task<bool> UnlinkAsync(Guid caseId, Guid hypothesisId, Guid entryId, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        var link = await dbContext.ThreatCaseLinks.FirstOrDefaultAsync(l => l.CaseId == caseId && l.HypothesisId == hypothesisId && l.EntryId == entryId, cancellationToken);
        if (link is null) return false;
        dbContext.ThreatCaseLinks.Remove(link);
        await TouchAsync(entity, username, cancellationToken);
        return true;
    }

    public async Task<bool> DeleteEntryAsync(Guid caseId, Guid entryId, string username, CancellationToken cancellationToken = default)
    {
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        var entry = await dbContext.ThreatCaseEntries.FirstOrDefaultAsync(e => e.Id == entryId && e.CaseId == caseId, cancellationToken);
        if (entry is null) return false;
        if (entry.StoragePath is not null) TryDeleteFile(entry.StoragePath);
        dbContext.ThreatCaseLinks.RemoveRange(await dbContext.ThreatCaseLinks.Where(l => l.HypothesisId == entryId || l.EntryId == entryId).ToListAsync(cancellationToken));
        dbContext.ThreatCaseEntries.Remove(entry);
        await TouchAsync(entity, username, cancellationToken);
        return true;
    }

    public async Task<EvidenceFile?> OpenEvidenceAsync(Guid caseId, Guid entryId, string username, CancellationToken cancellationToken = default)
    {
        if (await FindAsync(caseId, username, cancellationToken) is null) return null;
        var entry = await dbContext.ThreatCaseEntries.AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == entryId && e.CaseId == caseId && e.Kind == ThreatCaseEntryKinds.Evidence, cancellationToken);
        if (entry?.StoragePath is not { } path || !File.Exists(path)) return null;
        // Served as a download, never rendered: evidence can be a malicious file.
        return new EvidenceFile(entry.Title, "application/octet-stream", File.OpenRead(path));
    }

    public async Task<Guid?> ExportToSentinelAsync(Guid caseId, bool maskIndicators, string username, CancellationToken cancellationToken = default)
    {
        var detail = await GetAsync(caseId, username, cancellationToken);
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (detail is null || entity is null) return null;
        var markdown = ThreatCaseAnalysis.BuildMarkdown(detail.Case, detail.Entries, detail.Links, detail.Graph, detail.Timeline, maskIndicators, detail.VerdictChanges);
        var page = await wikiService.SavePageAsync(new WikiPageEditorModel
        {
            Title = Truncate($"Case: {entity.Title}{(maskIndicators ? " (masked)" : "")}", 200),
            Icon = "🗂️",
            BlocksJson = WikiBlockJson.Serialize(WikiBlockJson.FromMarkdown(markdown))
        }, username, cancellationToken: cancellationToken);
        entity.ExportedWikiPageId = page.Id;
        await TouchAsync(entity, username, cancellationToken);
        return page.Id;
    }

    private Task<ThreatCase?> FindAsync(Guid caseId, string username, CancellationToken cancellationToken) =>
        dbContext.ThreatCases.AsNoTracking().FirstOrDefaultAsync(c => c.Id == caseId && c.CreatedBy == username, cancellationToken);

    private Task<ThreatCase?> FindTrackedAsync(Guid caseId, string username, CancellationToken cancellationToken) =>
        dbContext.ThreatCases.FirstOrDefaultAsync(c => c.Id == caseId && c.CreatedBy == username, cancellationToken);

    public async Task<bool> SetGradeAsync(Guid caseId, Guid entryId, string? grade, string username, CancellationToken cancellationToken = default)
    {
        (char Reliability, int Credibility)? parsed = null;
        if (!string.IsNullOrWhiteSpace(grade))
        {
            if (AdmiraltyGrade.Parse(grade) is not { } valid) return false;
            parsed = valid;
        }
        var entity = await FindTrackedAsync(caseId, username, cancellationToken);
        if (entity is null) return false;
        var entry = await dbContext.ThreatCaseEntries.FirstOrDefaultAsync(e => e.Id == entryId && e.CaseId == caseId, cancellationToken);
        if (entry is null || entry.Kind == ThreatCaseEntryKinds.Hypothesis) return false;
        entry.Reliability = parsed?.Reliability.ToString();
        entry.Credibility = parsed?.Credibility;
        await TouchAsync(entity, username, cancellationToken);
        return true;
    }

    public async Task<StixImportResult?> ImportStixAsync(string json, string username, CancellationToken cancellationToken = default)
    {
        if (json.Length > ThreatCaseStix.MaxImportBytes || ThreatCaseStix.Parse(json) is not { } bundle) return null;
        var summary = await CreateAsync(bundle.Title, bundle.Description, username, cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var entry in bundle.Entries)
        {
            dbContext.ThreatCaseEntries.Add(new ThreatCaseEntry
            {
                CaseId = summary.Id,
                Kind = entry.Kind == ThreatCaseEntryKinds.Indicator ? ThreatCaseEntryKinds.Indicator : ThreatCaseEntryKinds.Note,
                Title = Truncate(entry.Title.Trim(), 500),
                Body = string.IsNullOrWhiteSpace(entry.Body) ? "Imported from a STIX bundle." : entry.Body.Trim(),
                IndicatorKind = entry.IndicatorKind,
                CreatedBy = username,
                CreatedAt = now,
            });
        }
        await dbContext.SaveChangesAsync(cancellationToken);
        var indicators = bundle.Entries.Count(e => e.Kind == ThreatCaseEntryKinds.Indicator);
        return new StixImportResult(summary with { EntryCount = bundle.Entries.Count }, indicators, bundle.Entries.Count - indicators, bundle.Skipped);
    }

    private async Task<ThreatCaseEntryView> AddEntryAsync(ThreatCase entity, ThreatCaseEntry entry, string username, CancellationToken cancellationToken)
    {
        entry.CreatedAt = timeProvider.GetUtcNow();
        dbContext.ThreatCaseEntries.Add(entry);
        await TouchAsync(entity, username, cancellationToken);
        return ToView(entry);
    }

    private async Task TouchAsync(ThreatCase entity, string username, CancellationToken cancellationToken)
    {
        entity.UpdatedAt = timeProvider.GetUtcNow();
        entity.UpdatedBy = username;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException ex) { logger.LogWarning(ex, "Couldn't delete evidence file {Path}", path); }
    }

    private static ThreatInvestigationSnapshot? Deserialize(string json)
    {
        try { return JsonSerializer.Deserialize<ThreatInvestigationSnapshot>(json, JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static ThreatCaseSummary ToSummary(ThreatCase c, int count) =>
        new(c.Id, c.Title, c.Description, c.Status, count, c.CreatedAt, c.UpdatedAt, c.ExportedWikiPageId);

    private static ThreatCaseEntryView ToView(ThreatCaseEntry e) =>
        new(e.Id, e.Kind, e.Title, e.Body, e.IndicatorKind, e.InvestigationId, e.Verdict, e.Sha256, e.SizeBytes, e.Url, e.CreatedAt,
            e.Reliability is { } r && e.Credibility is { } c ? $"{r}{c}" : null);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
