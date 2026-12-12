using System.Collections.Concurrent;
using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// The proof log's store (G7, 11-12-26): one hash chain per owner, appended one entry at a time
// (a lock per owner here, and the unique (CreatedBy, Seq) index behind it). Owner-only throughout.
public sealed class IntelLedgerService(IDbContextFactory<ApplicationDbContext> factory, TimeProvider time) : IIntelLedger
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task<IntelLedgerEntryView> AppendAsync(string owner, string kind, string summary, string payload, string? subjectRef = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var gate = _locks.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var last = await db.IntelLedgerEntries.AsNoTracking()
                .Where(e => e.CreatedBy == owner)
                .OrderByDescending(e => e.Seq)
                .Select(e => new { e.Seq, e.Hash })
                .FirstOrDefaultAsync(cancellationToken);
            var row = Link(owner, kind, summary, payload, subjectRef, last?.Seq ?? 0, last?.Hash ?? IntelLedgerChain.Genesis);
            db.IntelLedgerEntries.Add(row);
            await db.SaveChangesAsync(cancellationToken);
            return View(row);
        }
        finally { gate.Release(); }
    }

    public async Task<bool> DeleteAsync(string owner, long seq, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var gate = _locks.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var row = await db.IntelLedgerEntries.FirstOrDefaultAsync(e => e.CreatedBy == owner && e.Seq == seq, cancellationToken);
            if (row is null || row.Kind == IntelLedgerKinds.Deletion) return false;
            // The receipt links to the newest entry, read before the removal: when that is the entry
            // being deleted, its hash still carries the chain through the gap.
            var last = await db.IntelLedgerEntries.AsNoTracking()
                .Where(e => e.CreatedBy == owner)
                .OrderByDescending(e => e.Seq)
                .Select(e => new { e.Seq, e.Hash })
                .FirstAsync(cancellationToken);
            db.IntelLedgerEntries.Remove(row);
            db.IntelLedgerEntries.Add(Link(owner, IntelLedgerKinds.Deletion, $"Deleted entry #{row.Seq} ({row.Kind})", row.Hash,
                IntelLedgerChain.DeletionRef(row.Seq, row.Hash), last.Seq, last.Hash));
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        finally { gate.Release(); }
    }

    private IntelLedgerEntry Link(string owner, string kind, string summary, string payload, string? subjectRef, long lastSeq, string previous)
    {
        var now = time.GetUtcNow();
        var at = now.ToUnixTimeMilliseconds();
        var seq = lastSeq + 1;
        var cleanKind = Clip(kind.Trim(), 40);
        var cleanSummary = Clip(summary.Trim(), 500);
        var cleanSubject = subjectRef is null ? null : Clip(subjectRef, 100);
        var payloadHash = IntelLedgerChain.Sha256(payload ?? string.Empty);
        return new IntelLedgerEntry
        {
            Seq = seq, Kind = cleanKind, Summary = cleanSummary, SubjectRef = cleanSubject, PayloadSha256 = payloadHash,
            PreviousHash = previous, AtUnixMs = at,
            Hash = IntelLedgerChain.Hash(owner, seq, cleanKind, at, cleanSubject, cleanSummary, payloadHash, previous),
            CreatedBy = owner, CreatedAt = now
        };
    }

    public async Task<IReadOnlyList<IntelLedgerEntryView>> ListAsync(string owner, int limit = 100, long? before = null, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var query = db.IntelLedgerEntries.AsNoTracking().Where(e => e.CreatedBy == owner);
        if (before is { } seq) query = query.Where(e => e.Seq < seq);
        return (await query.OrderByDescending(e => e.Seq).Take(Math.Clamp(limit, 1, 1000)).ToListAsync(cancellationToken)).Select(View).ToList();
    }

    public async Task<IntelLedgerVerification> VerifyAsync(string owner, CancellationToken cancellationToken = default) =>
        IntelLedgerChain.Verify(owner, await AllAsync(owner, cancellationToken));

    public async Task<string> ExportAsync(string owner, CancellationToken cancellationToken = default)
    {
        var entries = await AllAsync(owner, cancellationToken);
        var check = IntelLedgerChain.Verify(owner, entries);
        return JsonSerializer.Serialize(new
        {
            owner,
            exportedAt = time.GetUtcNow(),
            intact = check.Intact,
            deleted = check.Deleted,
            lastHash = check.LastHash,
            howToCheck = "For each entry in order: hash = SHA-256 (lowercase hex, UTF-8) of these fields joined by \\n: owner, seq, kind, atUnixMs, " +
                "subjectRef (empty if none), summary, payloadSha256, previousHash. The first previousHash is 64 zeros; each later one is the hash before it. " +
                "A missing seq is a deleted entry only if a later entry of kind \"deletion\" has subjectRef \"deleted:<seq>:<hash>\"; that hash stands in for it.",
            entries = entries.Select(e => new
            {
                seq = e.Seq, kind = e.Kind, atUnixMs = e.At.ToUnixTimeMilliseconds(), at = e.At, subjectRef = e.SubjectRef,
                summary = e.Summary, payloadSha256 = e.PayloadSha256, previousHash = e.PreviousHash, hash = e.Hash
            })
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    private async Task<List<IntelLedgerEntryView>> AllAsync(string owner, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return (await db.IntelLedgerEntries.AsNoTracking().Where(e => e.CreatedBy == owner).OrderBy(e => e.Seq).ToListAsync(cancellationToken))
            .Select(View)
            .ToList();
    }

    private static IntelLedgerEntryView View(IntelLedgerEntry e) =>
        new(e.Seq, e.Kind, e.Summary, e.SubjectRef, e.PayloadSha256, e.PreviousHash, e.Hash, DateTimeOffset.FromUnixTimeMilliseconds(e.AtUnixMs));

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
