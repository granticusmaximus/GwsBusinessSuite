using System.Text;

namespace GwsBusinessSuite.Application.ThreatIntel;

// The link graph and timeline of a case (04-12-26, phase 3), worked out from the saved lookups
// of its indicators, and the case as Markdown for Sentinel, optionally with every indicator
// replaced by an alias (IND-1, IND-2...) so it can be shared without the values.
public sealed record ThreatCaseNode(Guid EntryId, string Label, string Kind);

public sealed record ThreatCaseEdgeEvidence(Guid EntryId, string Source, string Observation);

public sealed record ThreatCaseEdge(Guid From, Guid To, string Relation, IReadOnlyList<ThreatCaseEdgeEvidence>? Evidence = null);

public sealed record ThreatCaseGraph(IReadOnlyList<ThreatCaseNode> Nodes, IReadOnlyList<ThreatCaseEdge> Edges);

public sealed record ThreatCaseEvent(DateTimeOffset At, string Title, string Source, bool DayOnly);

public sealed record ThreatCaseIndicator(ThreatCaseEntryView Entry, ThreatInvestigationSnapshot? Snapshot);

public static class ThreatCaseAnalysis
{
    public static ThreatCaseGraph BuildGraph(IReadOnlyList<ThreatCaseIndicator> indicators)
    {
        var nodes = indicators.Select(i => new ThreatCaseNode(i.Entry.Id, i.Entry.Title, i.Entry.IndicatorKind ?? "Unknown")).ToList();
        var edges = new Dictionary<(Guid Low, Guid High, string Relation), (Guid From, Guid To, List<ThreatCaseEdgeEvidence> Evidence)>();
        void Add(Guid a, Guid b, string relation, params ThreatCaseEdgeEvidence[] evidence)
        {
            if (a == b) return;
            var key = a.CompareTo(b) < 0 ? (a, b, relation) : (b, a, relation);
            if (!edges.TryGetValue(key, out var edge))
                edges[key] = edge = (a, b, []);
            edge.Evidence.AddRange(evidence.Where(item => !edge.Evidence.Contains(item)));
        }

        var byValue = indicators.GroupBy(i => i.Entry.Title.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Entry.Id);
        foreach (var item in indicators)
        {
            var snapshot = item.Snapshot;
            var classified = ThreatIndicatorClassifier.Classify(item.Entry.Title);
            // A URL or email to its domain.
            if (classified.Kind is IndicatorKind.Url or IndicatorKind.Email && classified.Host is { } host && byValue.TryGetValue(host, out var hostId))
                Add(item.Entry.Id, hostId, classified.Kind == IndicatorKind.Url ? "hosted on" : "address at",
                    new ThreatCaseEdgeEvidence(item.Entry.Id, "Indicator", "The domain is part of the saved indicator."));
            if (snapshot is null) continue;
            // A domain to the addresses it resolves to.
            foreach (var record in snapshot.Domain?.DnsRecords ?? [])
                if (record.RecordType is "A" or "AAAA" && byValue.TryGetValue(record.Value.ToLowerInvariant(), out var ipId))
                    Add(item.Entry.Id, ipId, "resolves to",
                        new ThreatCaseEdgeEvidence(item.Entry.Id, "DNS", $"The saved {record.RecordType} record returns this address."));
            // Names on the same certificate, or in its certificate-log history.
            foreach (var name in snapshot.Domain?.TlsCertificate?.SubjectAlternativeNames ?? [])
                if (byValue.TryGetValue(name.TrimStart('*', '.').ToLowerInvariant(), out var nameId))
                    Add(item.Entry.Id, nameId, "shares a certificate",
                        new ThreatCaseEdgeEvidence(item.Entry.Id, "TLS", "The saved certificate lists the related name."));
            foreach (var name in snapshot.Exposure?.CertificateHostnames ?? [])
                if (byValue.TryGetValue(name.TrimStart('*', '.').ToLowerInvariant(), out var nameId))
                    Add(item.Entry.Id, nameId, "shares a certificate",
                        new ThreatCaseEdgeEvidence(item.Entry.Id, "Certificate transparency", "The saved certificate history includes the related name."));
        }

        // Addresses in the same routed prefix or the same AS.
        var networks = indicators.Where(i => i.Snapshot?.Network is not null).Select(i => (i.Entry.Id, Network: i.Snapshot!.Network!)).ToList();
        for (var a = 0; a < networks.Count; a++)
            for (var b = a + 1; b < networks.Count; b++)
            {
                var (left, right) = (networks[a], networks[b]);
                if (left.Network.Prefix is { } prefix && prefix == right.Network.Prefix)
                    Add(left.Id, right.Id, $"same network {prefix}", RoutingEvidence(left.Id, "The saved lookups report the same routed prefix."),
                        RoutingEvidence(right.Id, "The saved lookups report the same routed prefix."));
                else if (left.Network.Asn is { } asn && asn == right.Network.Asn)
                    Add(left.Id, right.Id, $"same AS{asn}", RoutingEvidence(left.Id, "The saved lookups report the same autonomous system."),
                        RoutingEvidence(right.Id, "The saved lookups report the same autonomous system."));
            }
        return new ThreatCaseGraph(nodes, edges.Select(e => new ThreatCaseEdge(e.Value.From, e.Value.To, e.Key.Relation, e.Value.Evidence)).ToList());

        static ThreatCaseEdgeEvidence RoutingEvidence(Guid id, string observation) => new(id, "Network lookup", observation);
    }

    public static IReadOnlyList<ThreatCaseEdge> FindShortestPath(IReadOnlyList<ThreatCaseEdge> edges, Guid from, Guid to)
    {
        if (from == to) return [];
        var neighbours = edges.SelectMany(e => new[] { (Node: e.From, Edge: e), (Node: e.To, Edge: e) })
            .ToLookup(pair => pair.Node, pair => pair.Edge);
        var visited = new HashSet<Guid> { from };
        var previous = new Dictionary<Guid, (Guid Node, ThreatCaseEdge Edge)>();
        var queue = new Queue<Guid>();
        queue.Enqueue(from);
        while (queue.TryDequeue(out var node))
        {
            foreach (var edge in neighbours[node])
            {
                var next = edge.From == node ? edge.To : edge.From;
                if (!visited.Add(next)) continue;
                previous[next] = (node, edge);
                if (next == to)
                {
                    var path = new List<ThreatCaseEdge>();
                    while (previous.TryGetValue(next, out var step))
                    {
                        path.Add(step.Edge);
                        next = step.Node;
                    }
                    path.Reverse();
                    return path;
                }
                queue.Enqueue(next);
            }
        }
        return [];
    }

    public static IReadOnlyList<ThreatCaseEvent> BuildTimeline(IReadOnlyList<ThreatCaseEntryView> entries, IReadOnlyList<ThreatCaseIndicator> indicators)
    {
        var events = entries.Select(e => new ThreatCaseEvent(e.CreatedAt, e.Kind switch
        {
            "indicator" => $"Added {e.Title}",
            "note" => $"Note: {e.Title}",
            "hypothesis" => $"Hypothesis: {e.Title}",
            "evidence" => $"Evidence: {e.Title}",
            "snapshot" => $"Archived {e.Title}",
            _ => e.Title
        }, "case", false)).ToList();

        foreach (var item in indicators)
        {
            var s = item.Snapshot;
            if (s is null) continue;
            var name = item.Entry.Title;
            if (s.Domain?.Registration?.Registered is { } registered) events.Add(new(registered, $"{name} registered", "RDAP", true));
            if (s.Domain?.TlsCertificate is { } tls) events.Add(new(tls.NotBefore, $"Certificate issued for {name}", "TLS", true));
            if (s.Exposure?.Archive?.FirstSnapshot is { } firstArchived) events.Add(new(firstArchived, $"{name} first archived", "Wayback", true));
            if (s.Network?.Routing?.FirstSeen is { } firstRouted) events.Add(new(firstRouted, $"{s.Network.Prefix ?? name} first routed", "RIPEstat", true));
            foreach (var match in s.Matches.Where(m => m.SeenAt is not null).Take(5))
                events.Add(new(match.SeenAt!.Value, $"{name} seen on {match.Feed}", match.Feed, false));
            if (s.Cve?.Published is { } published) events.Add(new(published, $"{s.Cve.CveId} published", "NVD", true));
            if (s.Cve?.KnownExploited?.DateAdded is { } kevAdded)
                events.Add(new(new DateTimeOffset(kevAdded.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), $"{s.Cve.CveId} added to CISA KEV", "CISA", true));
        }
        return events.OrderBy(e => e.At).ToList();
    }

    // Each indicator's alias in a masked report, IND-1, IND-2... in the order they were added. Shared
    // by every export (Sentinel, PDF, CSV, JSON, 04-12-26) so they mask the same way.
    public static IReadOnlyDictionary<string, string> Aliases(IReadOnlyList<ThreatCaseEntryView> entries)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var indicatorEntries = entries.Where(e => e.Kind == "indicator").ToList();
        for (var i = 0; i < indicatorEntries.Count; i++) aliases[indicatorEntries[i].Title] = $"IND-{i + 1}";
        return aliases;
    }

    // Masked: every indicator replaced by its alias. Otherwise defanged, so nothing is clickable.
    public static string Present(string text, IReadOnlyDictionary<string, string> aliases, bool mask)
    {
        if (!mask) return ThreatInvestigationMarkdown.Defang(text);
        foreach (var (value, alias) in aliases.OrderByDescending(a => a.Key.Length)) text = text.Replace(value, alias, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    public static string BuildMarkdown(ThreatCaseSummary @case, IReadOnlyList<ThreatCaseEntryView> entries, IReadOnlyList<ThreatCaseLinkView> links,
        ThreatCaseGraph graph, IReadOnlyList<ThreatCaseEvent> timeline, bool mask, IReadOnlyList<ThreatCaseVerdictChange>? verdictChanges = null)
    {
        var aliases = Aliases(entries);
        var indicatorEntries = entries.Where(e => e.Kind == "indicator").ToList();
        string Show(string text) => Present(text, aliases, mask);
        var byId = entries.ToDictionary(e => e.Id);

        var md = new StringBuilder();
        md.AppendLine($"Case opened {@case.CreatedAt:dd-MM-yy}, status {@case.Status}{(mask ? ". Indicators are replaced by aliases." : ". Indicators are written defanged.")}");
        md.AppendLine();
        if (!string.IsNullOrWhiteSpace(@case.Description)) { md.AppendLine(Show(@case.Description)); md.AppendLine(); }

        if (indicatorEntries.Count > 0)
        {
            md.AppendLine("## Indicators");
            foreach (var entry in indicatorEntries)
                md.AppendLine($"- **{(mask ? aliases[entry.Title] : $"`{ThreatInvestigationMarkdown.Defang(entry.Title)}`")}** ({entry.IndicatorKind}): {Show(entry.Body ?? "")}");
            md.AppendLine();
        }
        if (graph.Edges.Count > 0)
        {
            md.AppendLine("## Connections");
            foreach (var edge in graph.Edges)
            {
                md.AppendLine($"- {Show(byId.GetValueOrDefault(edge.From)?.Title ?? "?")} {Show(edge.Relation)} {Show(byId.GetValueOrDefault(edge.To)?.Title ?? "?")}");
                foreach (var evidence in edge.Evidence ?? [])
                    md.AppendLine($"  - {evidence.Source} ({Show(byId.GetValueOrDefault(evidence.EntryId)?.Title ?? "?")}): {Show(evidence.Observation)}");
            }
            md.AppendLine();
        }
        foreach (var hypothesis in entries.Where(e => e.Kind == "hypothesis"))
        {
            md.AppendLine($"## Hypothesis: {Show(hypothesis.Title)} ({hypothesis.Verdict ?? ThreatCaseVerdicts.Open})");
            if (hypothesis.Body is { Length: > 0 } questions)
                md.AppendLine($"**Open questions**\n\n{Show(questions)}\n");
            foreach (var link in links.Where(l => l.HypothesisId == hypothesis.Id))
                if (byId.TryGetValue(link.EntryId, out var evidence))
                    md.AppendLine($"- {(link.Supports ? "For" : "Against")}: {Show(evidence.Title)}");
            foreach (var change in (verdictChanges ?? []).Where(v => v.HypothesisId == hypothesis.Id))
            {
                var actor = mask ? "case owner" : Show(change.ChangedBy);
                var rationale = string.IsNullOrWhiteSpace(change.Rationale) ? "" : $" · {Show(change.Rationale)}";
                md.AppendLine($"- {change.ChangedAt:dd-MM-yy HH:mm} UTC · {actor} · {change.PreviousVerdict} → {change.Verdict}{rationale}");
            }
            md.AppendLine();
        }
        var notes = entries.Where(e => e.Kind == "note").ToList();
        if (notes.Count > 0)
        {
            md.AppendLine("## Notes");
            foreach (var note in notes) md.AppendLine($"- **{Show(note.Title)}** ({note.CreatedAt:dd-MM-yy}): {Show(note.Body ?? "")}");
            md.AppendLine();
        }
        var files = entries.Where(e => e.Kind is "evidence" or "snapshot").ToList();
        if (files.Count > 0)
        {
            md.AppendLine("## Evidence");
            foreach (var file in files)
                md.AppendLine(file.Kind == "evidence"
                    ? $"- {Show(file.Title)}: SHA-256 `{file.Sha256}`, {file.SizeBytes:N0} bytes, added {file.CreatedAt:dd-MM-yy HH:mm}"
                    : $"- Wayback snapshot of {Show(file.Title)}{(mask ? "" : $": {file.Url}")} ({file.CreatedAt:dd-MM-yy HH:mm})");
            md.AppendLine();
        }
        if (timeline.Count > 0)
        {
            md.AppendLine("## Timeline");
            foreach (var e in timeline) md.AppendLine($"- {(e.DayOnly ? e.At.ToString("dd-MM-yy") : e.At.ToString("dd-MM-yy HH:mm"))}: {Show(e.Title)}");
        }
        return md.ToString().TrimEnd() + "\n";
    }
}
