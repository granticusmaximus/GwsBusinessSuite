using System.Text.Json;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// List screening with a review queue (unit C, 11-12-26). Owner-only like the rest of the graph: a
// batch, its rows and its decisions are visible to the person who screened it and nobody else.
public sealed class PeopleScreeningService(
    IDbContextFactory<ApplicationDbContext> factory,
    IPeopleListSources sources,
    IAdverseNewsSearch news,
    TimeProvider time,
    ILogger<PeopleScreeningService> logger,
    IIntelLedger? ledger = null) : IPeopleScreeningService
{
    private const int Parallel = 4;

    public async Task<ScreeningBatchView> ScreenAsync(string owner, string fileName, string csv, string purpose,
        IProgress<ScreeningProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        purpose = (purpose ?? string.Empty).Trim();
        if (purpose.Length < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException($"Say why you're screening this list (at least {PeopleSearchRequest.MinimumPurposeLength} characters). It's kept in your search log.");
        var now = time.GetUtcNow();
        var parsed = Screening.Parse(csv, now.Year);
        if (parsed.Rows.Count == 0) throw new ArgumentException(string.Join(" ", parsed.Problems.DefaultIfEmpty("The file has no names.")));
        var shownName = Clip(Path.GetFileName(string.IsNullOrWhiteSpace(fileName) ? "list.csv" : fileName), 200);

        var batch = new IntelScreeningBatch { FileName = shownName, Purpose = Clip(purpose, 500), RowCount = parsed.Rows.Count, CreatedBy = owner, CreatedAt = now };
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            db.IntelScreeningBatches.Add(batch);
            db.IntelSearchLogs.Add(new IntelSearchLog
            {
                Kind = "screening", Query = Clip($"{shownName} ({parsed.Rows.Count} names)", 500), Purpose = batch.Purpose,
                ResultCount = parsed.Rows.Count, CreatedBy = owner, CreatedAt = now
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Search, $"Screened {shownName}: {parsed.Rows.Count} names",
                JsonSerializer.Serialize(new { batch.FileName, batch.Purpose, names = parsed.Rows.Select(r => r.Name) }), batch.Id.ToString(), cancellationToken);

        var results = new IntelScreeningRow[parsed.Rows.Count];
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        var done = 0;
        try
        {
            await System.Threading.Tasks.Parallel.ForEachAsync(Enumerable.Range(0, parsed.Rows.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = cancellationToken }, async (i, ct) =>
            {
                var row = parsed.Rows[i];
                var listed = await sources.ScreenAsync(row, ct);
                IReadOnlyList<NewsMention> mentions = [];
                try { mentions = await news.SearchAsync(row.Name, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogInformation(ex, "Screening: adverse news search failed");
                    lock (unavailable) unavailable.Add("Adverse news");
                }
                lock (unavailable) foreach (var source in listed.Unavailable) unavailable.Add(source);
                var hits = Screening.Keep(row, listed.Hits.Concat(mentions.Select(m => new ScreeningHit(ScreeningKinds.News, m.Origin, m.Title,
                    $"{m.Outlet}{(m.At is { } at ? ", " + at.ToString("dd-MM-yy", System.Globalization.CultureInfo.InvariantCulture) : "")}: {string.Join(", ", m.Terms)}",
                    m.Url, 0))));
                results[i] = new IntelScreeningRow
                {
                    BatchId = batch.Id, Row = row.Row, Name = Clip(row.Name, 120), BirthYear = row.BirthYear, Country = row.Country,
                    Status = Screening.StatusFor(hits), HitsJson = hits.Count == 0 ? null : JsonSerializer.Serialize(hits),
                    CreatedBy = owner, CreatedAt = now
                };
                progress?.Report(new ScreeningProgress(Interlocked.Increment(ref done), parsed.Rows.Count));
            });
        }
        catch (OperationCanceledException)
        {
            // A stopped run keeps nothing but its line in the search log.
            await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
            await db.IntelScreeningBatches.Where(b => b.Id == batch.Id).ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }

        var notes = parsed.Problems.ToList();
        if (unavailable.Count > 0) notes.Add("Didn't answer, so not checked: " + string.Join(", ", unavailable.Order(StringComparer.Ordinal)) + ". Screen again later for those.");
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            db.IntelScreeningRows.AddRange(results);
            var tracked = await db.IntelScreeningBatches.FirstAsync(b => b.Id == batch.Id, cancellationToken);
            tracked.Notes = notes.Count == 0 ? null : Clip(string.Join("\n", notes), 4000);
            await db.SaveChangesAsync(cancellationToken);
            batch.Notes = tracked.Notes;
        }
        return View(batch, results);
    }

    public async Task<IReadOnlyList<ScreeningBatchView>> BatchesAsync(string owner, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var batches = (await db.IntelScreeningBatches.AsNoTracking().Where(b => b.CreatedBy == owner).ToListAsync(cancellationToken))
            .OrderByDescending(b => b.CreatedAt).ToList();
        var ids = batches.Select(b => b.Id).ToList();
        var statuses = await db.IntelScreeningRows.AsNoTracking().Where(r => r.CreatedBy == owner && ids.Contains(r.BatchId))
            .Select(r => new { r.BatchId, r.Status }).ToListAsync(cancellationToken);
        return batches.Select(b =>
        {
            var mine = statuses.Where(s => s.BatchId == b.Id).ToList();
            return new ScreeningBatchView(b.Id, b.FileName, b.Purpose, b.RowCount, mine.Count(s => s.Status == ScreeningStatus.Review),
                mine.Count(s => s.Status == ScreeningStatus.Match), b.Notes, b.CreatedAt);
        }).ToList();
    }

    public async Task<IReadOnlyList<ScreeningRowView>> RowsAsync(string owner, Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (!await db.IntelScreeningBatches.AnyAsync(b => b.Id == batchId && b.CreatedBy == owner, cancellationToken))
            throw new InvalidOperationException("That screening isn't one of yours.");
        var rows = await db.IntelScreeningRows.AsNoTracking().Where(r => r.BatchId == batchId && r.CreatedBy == owner).ToListAsync(cancellationToken);
        return rows.OrderBy(r => r.Row).Select(RowView).ToList();
    }

    public async Task<ScreeningRowView> DecideAsync(string owner, Guid rowId, string decision, string? note, CancellationToken cancellationToken = default)
    {
        if (!ScreeningStatus.Decisions.Contains(decision)) throw new ArgumentException("Mark it a match, not a match, or back to review.");
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note is { Length: > Screening.MaxNoteLength }) throw new ArgumentException($"Keep the note under {Screening.MaxNoteLength} characters.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.IntelScreeningRows.FirstOrDefaultAsync(r => r.Id == rowId && r.CreatedBy == owner, cancellationToken)
            ?? throw new InvalidOperationException("That row isn't one of yours.");
        if (row.HitsJson is null) throw new InvalidOperationException("Nothing was found for this name, so there's nothing to decide.");
        var now = time.GetUtcNow();
        row.Status = decision;
        row.Note = note;
        row.ReviewedBy = decision == ScreeningStatus.Review ? null : owner;
        row.ReviewedAt = decision == ScreeningStatus.Review ? null : now;
        row.UpdatedAt = now;
        row.UpdatedBy = owner;
        await db.SaveChangesAsync(cancellationToken);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Decision, $"Screening: {row.Name} marked {ScreeningStatus.Label(decision).ToLowerInvariant()}",
                JsonSerializer.Serialize(new { row.BatchId, row.Row, row.Name, decision, note }), row.Id.ToString(), cancellationToken);
        return RowView(row);
    }

    public async Task<string> ExportAsync(string owner, Guid batchId, CancellationToken cancellationToken = default)
    {
        var rows = await RowsAsync(owner, batchId, cancellationToken);
        if (ledger is not null)
            await ledger.AppendAsync(owner, IntelLedgerKinds.Export, $"Exported a screening ({rows.Count} rows)",
                JsonSerializer.Serialize(new { batchId, rows = rows.Count }), batchId.ToString(), cancellationToken);
        return Screening.Export(rows);
    }

    public async Task DeleteAsync(string owner, Guid batchId, CancellationToken cancellationToken = default)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var batch = await db.IntelScreeningBatches.FirstOrDefaultAsync(b => b.Id == batchId && b.CreatedBy == owner, cancellationToken)
            ?? throw new InvalidOperationException("That screening isn't one of yours.");
        db.IntelScreeningRows.RemoveRange(await db.IntelScreeningRows.Where(r => r.BatchId == batchId && r.CreatedBy == owner).ToListAsync(cancellationToken));
        db.IntelScreeningBatches.Remove(batch);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static ScreeningBatchView View(IntelScreeningBatch batch, IReadOnlyCollection<IntelScreeningRow> rows) =>
        new(batch.Id, batch.FileName, batch.Purpose, batch.RowCount, rows.Count(r => r.Status == ScreeningStatus.Review),
            rows.Count(r => r.Status == ScreeningStatus.Match), batch.Notes, batch.CreatedAt);

    private static ScreeningRowView RowView(IntelScreeningRow row) =>
        new(row.Id, row.Row, row.Name, row.BirthYear, row.Country, row.Status, Hits(row.HitsJson), row.Note, row.ReviewedBy, row.ReviewedAt);

    private static IReadOnlyList<ScreeningHit> Hits(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<ScreeningHit>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
}
