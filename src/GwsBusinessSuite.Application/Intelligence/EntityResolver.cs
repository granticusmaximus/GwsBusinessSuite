namespace GwsBusinessSuite.Application.Intelligence;

// Entity resolution (10-12-26, intelligence plan G2): which records from different sources may be
// the same person or organisation. The name gives most of the score; what else the records share
// (a birth year, a country, an organisation) raises it, and a clear conflict (born in different
// years) caps it. Nothing is ever merged here: candidates are shown with their reasons and a
// person decides, and those decisions (Decided) are honoured on every later search.
public static class EntityResolver
{
    public const double CandidateThreshold = 0.6;

    public static IReadOnlyList<MatchCandidate> Candidates(
        IReadOnlyList<ResolverRecord> records,
        IReadOnlyDictionary<(Guid, Guid), bool>? decided = null)
    {
        var found = new List<MatchCandidate>();
        for (var i = 0; i < records.Count; i++)
        {
            for (var j = i + 1; j < records.Count; j++)
            {
                var a = records[i];
                var b = records[j];
                if (a.EntityId == b.EntityId || a.Kind != b.Kind) continue;
                var pair = Pair(a.EntityId, b.EntityId);
                if (decided is not null && decided.TryGetValue(pair, out var same))
                {
                    if (same) found.Add(new MatchCandidate(pair.Item1, pair.Item2, 1, ["You confirmed these are the same"], true));
                    continue;
                }
                if (Score(a, b) is { } candidate) found.Add(candidate);
            }
        }
        return found.OrderByDescending(c => c.Confirmed).ThenByDescending(c => c.Confidence).ToList();
    }

    public static MatchCandidate? Score(ResolverRecord a, ResolverRecord b)
    {
        var name = NameMatcher.Compare(a.Name, b.Name);
        if (name.Score <= 0) return null;
        var reasons = new List<string>(name.Reasons);
        var confidence = name.Score * 0.7;

        if (a.BirthYear is { } ya && b.BirthYear is { } yb)
        {
            if (Math.Abs(ya - yb) <= 1) { confidence += 0.15; reasons.Add($"Both born around {ya}"); }
            else { confidence = Math.Min(confidence, 0.3); reasons.Add($"Born in different years ({ya}, {yb})"); }
        }
        if (Same(a.Country, b.Country)) { confidence += 0.05; reasons.Add($"Both linked to {a.Country}"); }
        var shared = a.Organisations.Select(NameMatcher.Normalize)
            .Intersect(b.Organisations.Select(NameMatcher.Normalize))
            .Where(o => o.Length > 0)
            .ToList();
        if (shared.Count > 0)
        {
            confidence += 0.2;
            reasons.Add("Both connected to " + a.Organisations.First(o => shared.Contains(NameMatcher.Normalize(o))));
        }
        if (a.Source == b.Source && a.SourceKey is not null && b.SourceKey is not null && a.SourceKey != b.SourceKey)
        {
            confidence = Math.Min(confidence, 0.3);
            reasons.Add($"{a.Source} lists them as different records");
        }

        confidence = Math.Round(Math.Min(confidence, 0.99), 2);
        if (confidence < CandidateThreshold) return null;
        var pair = Pair(a.EntityId, b.EntityId);
        return new MatchCandidate(pair.Item1, pair.Item2, confidence, reasons, false);
    }

    // The groups people have confirmed: each entity with every entity confirmed the same as it,
    // directly or through others.
    public static IReadOnlyList<IReadOnlySet<Guid>> ConfirmedGroups(IEnumerable<(Guid A, Guid B)> sames)
    {
        var parent = new Dictionary<Guid, Guid>();
        Guid Find(Guid x)
        {
            if (!parent.TryGetValue(x, out var p)) { parent[x] = x; return x; }
            if (p == x) return x;
            var root = Find(p);
            parent[x] = root;
            return root;
        }
        foreach (var (a, b) in sames) parent[Find(a)] = Find(b);
        return parent.Keys.GroupBy(Find).Where(g => g.Count() > 1).Select(g => (IReadOnlySet<Guid>)g.ToHashSet()).ToList();
    }

    public static (Guid, Guid) Pair(Guid a, Guid b) => a.CompareTo(b) <= 0 ? (a, b) : (b, a);

    private static bool Same(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}

// One record as the resolver sees it: the entity it was stored as, where it came from, and the
// facts that help tell people apart.
public sealed record ResolverRecord(
    Guid EntityId,
    string Kind,
    string Name,
    string Source,
    string? SourceKey = null,
    int? BirthYear = null,
    string? Country = null,
    IReadOnlyList<string>? OrganisationList = null)
{
    public IReadOnlyList<string> Organisations => OrganisationList ?? [];
}

public sealed record MatchCandidate(Guid EntityA, Guid EntityB, double Confidence, IReadOnlyList<string> Reasons, bool Confirmed);
