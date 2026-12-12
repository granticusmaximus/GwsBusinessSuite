using GwsBusinessSuite.Application.Intelligence;
using Microsoft.Extensions.Logging;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// List screening's sources (unit C, 11-12-26): the watch lists and public offices only, not the
// whole people search, so a list of hundreds of names stays quick and asks little of each source.
// Nothing here is recorded in the graph: a screening row keeps its own hits until reviewed.
public sealed partial class PeopleSearchService : IPeopleListSources
{
    public async Task<ScreeningSourcesResult> ScreenAsync(ScreeningRowInput row, CancellationToken cancellationToken = default)
    {
        var sources = new (string Source, string Kind, Func<Task<Found>> Run)[]
        {
            (PeopleSourceNames.Sanctions, ScreeningKinds.Sanctions, () => SanctionsAsync(row.Name, cancellationToken)),
            (PeopleSourceNames.FbiWanted, ScreeningKinds.Wanted, () => WantedAsync(row.Name, cancellationToken)),
            (PeopleSourceNames.UsCongress, ScreeningKinds.Official, () => UsCongressAsync(row.Name, cancellationToken)),
            (PeopleSourceNames.UkParliament, ScreeningKinds.Official, () => UkParliamentAsync(row.Name, cancellationToken))
        };
        var answers = await Task.WhenAll(sources.Select(async s =>
        {
            try { return (s.Source, s.Kind, Found: (Found?)await s.Run().WaitAsync(SourceBudget)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogInformation(ex, "Screening: {Source} didn't answer", s.Source);
                return (s.Source, s.Kind, Found: (Found?)null);
            }
        }));
        var hits = new List<ScreeningHit>();
        foreach (var (source, kind, found) in answers)
        {
            if (found is null) continue;
            foreach (var hit in found.Hits.Where(h => h.Kind == Domain.Entities.IntelEntityKinds.Person))
                hits.Add(new ScreeningHit(kind, source, hit.Name, Detail(hit), hit.Url, Screening.Score(row, hit.Name, hit.BirthYear, hit.Country)));
        }
        return new ScreeningSourcesResult(hits, answers.Where(a => a.Found is null).Select(a => a.Source).Distinct().ToList());
    }

    private static string? Detail(Hit hit)
    {
        var parts = new[] { hit.Role, hit.Organisation, hit.BirthYear is { } y ? $"born {y}" : null, hit.Detail }
            .Where(p => !string.IsNullOrWhiteSpace(p));
        var text = string.Join(" · ", parts);
        return text.Length == 0 ? null : Clip(text, 400);
    }
}
