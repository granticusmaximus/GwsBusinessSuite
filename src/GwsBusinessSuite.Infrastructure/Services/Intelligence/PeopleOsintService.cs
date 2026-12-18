using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Owner-private broker opt-out tracker, analyst-verified manual lead intake, audited phone
// reveal, and one-click private contact purge (18-12-26).
public sealed class PeopleOsintService(
    IDbContextFactory<ApplicationDbContext> factory,
    IIntelGraphService graph,
    TimeProvider time,
    IIntelLedger? ledger = null) : IPeopleOsintService
{
    public async Task<IReadOnlyList<BrokerOptOutView>> ListOptOutsAsync(string owner, string? subjectName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var subjectKey = string.IsNullOrWhiteSpace(subjectName) ? null : PeopleSafeguards.SubjectKey(subjectName);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.IntelBrokerOptOuts.AsNoTracking().Where(x => x.CreatedBy == owner);
        if (subjectKey is not null) query = query.Where(x => x.SubjectKey == subjectKey);
        var rows = await query.ToListAsync(cancellationToken);
        return rows
            .OrderByDescending(x => (x.UpdatedAt ?? x.CreatedAt).UtcTicks)
            .ThenBy(x => x.SiteName, StringComparer.OrdinalIgnoreCase)
            .Select(ToView)
            .ToList();
    }

    public async Task<BrokerOptOutView> UpsertOptOutAsync(string owner, BrokerOptOutUpdate update, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var subjectName = (update.SubjectName ?? string.Empty).Trim();
        if (subjectName.Length < 2 || subjectName.Length > 200)
            throw new ArgumentException("Subject name must be 2 to 200 characters.");
        var domain = NormalizeDomain(update.Domain);
        if (domain.Length == 0)
            throw new ArgumentException("Broker domain is required.");
        var status = (update.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (!IntelBrokerOptOutStatus.All.Contains(status))
            throw new ArgumentException("Status must be not_checked, exposed, requested, or removed.");

        var subjectKey = PeopleSafeguards.SubjectKey(subjectName);
        var now = time.GetUtcNow();
        var tool = PeopleOsintToolbox.MatchByHost(domain);
        var siteName = string.IsNullOrWhiteSpace(update.SiteName) ? tool?.Name ?? domain : update.SiteName.Trim();
        var removalUrl = SafeHttps(update.RemovalUrl) ?? tool?.OptOutUrl;
        var indexedUrl = SafeHttps(update.IndexedUrl);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.IntelBrokerOptOuts
            .FirstOrDefaultAsync(x => x.CreatedBy == owner && x.SubjectKey == subjectKey && x.Domain == domain, cancellationToken);
        if (row is null)
        {
            row = new IntelBrokerOptOut
            {
                SubjectKey = Clip(subjectKey, 200),
                SubjectName = Clip(subjectName, 200),
                Domain = Clip(domain, 120),
                SiteName = Clip(siteName, 120),
                Status = status,
                IndexedUrl = indexedUrl is null ? null : Clip(indexedUrl, 500),
                RemovalUrl = removalUrl is null ? null : Clip(removalUrl, 500),
                Notes = string.IsNullOrWhiteSpace(update.Notes) ? null : Clip(update.Notes.Trim(), 1000),
                RequestedAt = status == IntelBrokerOptOutStatus.Requested ? now : null,
                VerifiedRemovedAt = status == IntelBrokerOptOutStatus.Removed ? now : null,
                CreatedBy = owner,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.IntelBrokerOptOuts.Add(row);
        }
        else
        {
            row.SubjectName = Clip(subjectName, 200);
            row.SiteName = Clip(siteName, 120);
            row.Status = status;
            if (indexedUrl is not null) row.IndexedUrl = Clip(indexedUrl, 500);
            if (removalUrl is not null) row.RemovalUrl = Clip(removalUrl, 500);
            if (update.Notes is not null) row.Notes = string.IsNullOrWhiteSpace(update.Notes) ? null : Clip(update.Notes.Trim(), 1000);
            if (status == IntelBrokerOptOutStatus.Requested && row.RequestedAt is null) row.RequestedAt = now;
            if (status == IntelBrokerOptOutStatus.Removed) row.VerifiedRemovedAt = now;
            row.UpdatedAt = now;
            row.UpdatedBy = owner;
        }
        await db.SaveChangesAsync(cancellationToken);

        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.OptOut,
                $"Broker opt-out status set to {status} on {row.SiteName} for {Clip(subjectName, 80)}",
                JsonSerializer.Serialize(new { row.SubjectKey, row.Domain, row.Status, row.RemovalUrl }),
                row.Id.ToString(), cancellationToken);
        }

        return ToView(row);
    }

    public async Task<VerifiedLeadRecorded> RecordVerifiedLeadAsync(string owner, VerifiedLeadRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var subject = (request.SubjectName ?? string.Empty).Trim();
        var value = (request.Value ?? string.Empty).Trim();
        var kind = (request.Kind ?? string.Empty).Trim().ToLowerInvariant();
        if (subject.Length is < 2 or > 120)
            throw new ArgumentException("Subject name must be 2 to 120 characters.");
        if (value.Length is < 2 or > 500)
            throw new ArgumentException("Finding value must be 2 to 500 characters.");
        if (!VerifiedLeadKinds.All.Any(k => k.Key == kind))
            throw new ArgumentException("Unsupported verified lead type.");
        if (!PeopleSafeguards.IsPermissiblePurpose(request.PermissiblePurpose))
            throw new ArgumentException("Select a permissible purpose before recording a contact or broker lead.");

        var now = time.GetUtcNow();
        if (PeopleSafeguards.IsLikelyMinor(request.KnownBirthYear, now))
            throw new InvalidOperationException("Personal contact and broker leads cannot be recorded for anyone under 18.");

        var tool = PeopleOsintToolbox.FindById(request.SourceToolId);
        var sourceName = tool is { IsDataBroker: false, DefaultReliability: 'A' or 'B' }
            ? PeopleSourceNames.PhoneLookup
            : PeopleSourceNames.OsintLead;
        var confidence = tool is { IsDataBroker: false, DefaultReliability: 'A' or 'B' } ? 0.85 : 0.15;
        var sourceLabel = tool is not null ? $"OSINT Toolbox · {tool.Name}" : "OSINT Toolbox · Manual";
        var sourceUrl = SafeHttps(request.SourceUrl) ?? tool?.BaseUrl;

        var relation = kind switch
        {
            VerifiedLeadKinds.Phone => "contact_phone",
            VerifiedLeadKinds.Alias => "also_known_as",
            VerifiedLeadKinds.City => "locality",
            VerifiedLeadKinds.Relative => "associated_person",
            VerifiedLeadKinds.ProfileUrl => "has_account",
            _ => "broker_listing",
        };

        var storedValue = kind == VerifiedLeadKinds.Phone
            ? (PhoneNumberAnalyzer.Analyze(value)?.DisplayFormatted ?? value)
            : value;
        var maskedDisplay = kind == VerifiedLeadKinds.Phone
            ? PeopleSafeguards.MaskPhone(storedValue)
            : storedValue;
        var fullDetail = string.IsNullOrWhiteSpace(request.Notes)
            ? $"{storedValue} ({sourceLabel})"
            : $"{storedValue} ({sourceLabel} — {Clip(request.Notes.Trim(), 240)})";

        var payload = JsonSerializer.Serialize(new
        {
            subject,
            kind,
            masked = maskedDisplay,
            sourceTool = tool?.Id ?? request.SourceToolId,
            permissiblePurpose = request.PermissiblePurpose,
            sourceUrl,
            recordedAt = now
        });

        var identityKey = "osint-lead:" + PeopleSafeguards.SubjectKey(subject);
        var recorded = await graph.RecordAsync(
            owner,
            new IntelReadInput(sourceName, sourceUrl, payload, now),
            [new IntelEntityInput("p", IntelEntityKinds.Person, subject, identityKey, IdentityKey: identityKey)],
            [new IntelFactInput("p", relation, Value: kind == VerifiedLeadKinds.Phone ? storedValue : fullDetail, Confidence: confidence)],
            cancellationToken);

        var grade = SourceGrades.Grade(sourceName, confidence, 1);
        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.Assessment,
                $"Recorded verified {kind} lead ({grade}) for {Clip(subject, 80)} from {sourceLabel} [{PeoplePermissiblePurposes.LabelOf(request.PermissiblePurpose)}]",
                payload, recorded.ReadId.ToString(), cancellationToken);
        }

        return new VerifiedLeadRecorded(recorded.Entities["p"], recorded.ReadId, maskedDisplay, grade, sourceLabel);
    }

    public async Task<RevealedContact?> RevealContactAsync(string owner, Guid factId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var fact = await db.IntelFacts.AsNoTracking()
            .FirstOrDefaultAsync(f => f.Id == factId && f.CreatedBy == owner, cancellationToken);
        if (fact is null || string.IsNullOrWhiteSpace(fact.Value)) return null;
        var read = await db.IntelReads.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == fact.ReadId && r.CreatedBy == owner, cancellationToken);
        var now = time.GetUtcNow();
        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.ContactReveal,
                $"Revealed masked contact fact {factId} ({PeopleSafeguards.MaskPhone(fact.Value)})",
                JsonSerializer.Serialize(new { factId, fact.SubjectId, fact.Relation, revealedAt = now }),
                factId.ToString(), cancellationToken);
        }
        return new RevealedContact(fact.Id, fact.Value, read?.Source ?? PeopleSourceNames.OsintLead, now);
    }

    public async Task<PrivateContactPurgeResult> PurgePrivateContactsAsync(string owner, string subjectName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var wanted = (subjectName ?? string.Empty).Trim();
        if (wanted.Length < 2) throw new ArgumentException("Type a name of 2 or more characters.");
        var subjectKey = PeopleSafeguards.SubjectKey(wanted);
        var privateSources = PeopleSafeguards.PrivateContactSources.ToList();

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var entities = (await db.IntelEntities.Where(e => e.CreatedBy == owner && e.Kind == IntelEntityKinds.Person).ToListAsync(cancellationToken))
            .Where(e => PeopleSafeguards.SubjectKey(e.Name) == subjectKey || NameMatcher.Compare(wanted, e.Name).Score >= 0.85)
            .Select(e => e.Id)
            .ToHashSet();

        var readsRemoved = 0;
        var factsRemoved = 0;
        if (entities.Count > 0)
        {
            var privateReadIds = await db.IntelReads.AsNoTracking()
                .Where(r => r.CreatedBy == owner && privateSources.Contains(r.Source))
                .Select(r => r.Id)
                .ToListAsync(cancellationToken);
            if (privateReadIds.Count > 0)
            {
                var targetFacts = await db.IntelFacts
                    .Where(f => f.CreatedBy == owner && privateReadIds.Contains(f.ReadId) && entities.Contains(f.SubjectId))
                    .ToListAsync(cancellationToken);
                factsRemoved = targetFacts.Count;
                var affectedReadIds = targetFacts.Select(f => f.ReadId).Distinct().ToList();
                db.IntelFacts.RemoveRange(targetFacts);
                await db.SaveChangesAsync(cancellationToken);

                // Remove any private reads that no longer have remaining facts.
                foreach (var readId in affectedReadIds)
                {
                    var stillUsed = await db.IntelFacts.AnyAsync(f => f.CreatedBy == owner && f.ReadId == readId, cancellationToken);
                    if (!stillUsed)
                    {
                        var read = await db.IntelReads.FirstOrDefaultAsync(r => r.Id == readId && r.CreatedBy == owner, cancellationToken);
                        if (read is not null)
                        {
                            db.IntelReads.Remove(read);
                            readsRemoved++;
                        }
                    }
                }
            }
        }

        var optOuts = await db.IntelBrokerOptOuts
            .Where(x => x.CreatedBy == owner && x.SubjectKey == subjectKey)
            .ToListAsync(cancellationToken);
        var optOutsRemoved = optOuts.Count;
        if (optOutsRemoved > 0) db.IntelBrokerOptOuts.RemoveRange(optOuts);
        await db.SaveChangesAsync(cancellationToken);

        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.Retention,
                $"Purged private contact & broker data for {Clip(wanted, 80)} ({factsRemoved} fact(s), {readsRemoved} read(s), {optOutsRemoved} opt-out record(s))",
                JsonSerializer.Serialize(new { subjectKey, factsRemoved, readsRemoved, optOutsRemoved }),
                null, cancellationToken);
        }

        return new PrivateContactPurgeResult(readsRemoved, factsRemoved, optOutsRemoved);
    }

    private static BrokerOptOutView ToView(IntelBrokerOptOut row) => new(
        row.Id, row.SubjectKey, row.SubjectName, row.Domain, row.SiteName, row.Status,
        row.IndexedUrl, row.RemovalUrl, row.RequestedAt, row.VerifiedRemovedAt, row.Notes,
        row.UpdatedAt ?? row.CreatedAt);

    private static string NormalizeDomain(string? raw)
    {
        var text = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text, UriKind.Absolute, out var uri))
            text = uri.Host.ToLowerInvariant();
        if (text.StartsWith("www.", StringComparison.Ordinal)) text = text[4..];
        return text.TrimEnd('.');
    }

    private static string? SafeHttps(string? raw) =>
        Uri.TryCreate((raw ?? string.Empty).Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri.ToString()
            : null;

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
