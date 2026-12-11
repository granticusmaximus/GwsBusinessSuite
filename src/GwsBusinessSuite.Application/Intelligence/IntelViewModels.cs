using System.Globalization;

namespace GwsBusinessSuite.Application.Intelligence;

// What the three intelligence views draw (11-12-26, design-system/README.md "Intelligence").
public sealed record IntelGraphNode(IntelEntityView Entity, int Depth);

public sealed record IntelGraphEdge(Guid FactId, Guid From, string Relation, Guid To, bool ValidAtMoment, string Source, DateTimeOffset LearnedAt);

// EarliestLearned = when the owner's graph learned its first fact, the start of the time slider.
public sealed record IntelSubgraph(IReadOnlyList<IntelGraphNode> Nodes, IReadOnlyList<IntelGraphEdge> Edges, DateTimeOffset AsOf,
    DateTimeOffset? EarliestLearned);

public sealed record IntelMapPin(Guid EntityId, string Name, string Kind, string Country, double Latitude, double Longitude);

public sealed record IntelNodePosition(double X, double Y);

// A radial layout: the seeds in the middle, each ring one link further out, and everything on a
// ring kept near whatever brought it in, so links rarely cross. Deterministic, so the picture
// doesn't jump about between renders.
public static class IntelGraphLayout
{
    public const double Width = 800;
    public const double Height = 640;
    private const double RingStep = 140;

    public static IReadOnlyDictionary<Guid, IntelNodePosition> Radial(IntelSubgraph graph)
    {
        var positions = new Dictionary<Guid, IntelNodePosition>();
        var angles = new Dictionary<Guid, double>();
        double cx = Width / 2, cy = Height / 2;
        var byDepth = graph.Nodes.GroupBy(n => n.Depth).OrderBy(g => g.Key).ToList();
        foreach (var ring in byDepth)
        {
            var nodes = ring.Select(n => n.Entity).ToList();
            if (ring.Key == 0)
            {
                var radius = nodes.Count == 1 ? 0 : 60;
                for (var i = 0; i < nodes.Count; i++)
                {
                    var angle = 2 * Math.PI * i / nodes.Count;
                    angles[nodes[i].Id] = angle;
                    positions[nodes[i].Id] = new(cx + radius * Math.Cos(angle), cy + radius * Math.Sin(angle));
                }
                continue;
            }
            // Order the ring by the angle of the node that brought each one in, then spread evenly.
            var ordered = nodes
                .Select(n => (Node: n, Parent: ParentAngle(graph, angles, n.Id)))
                .OrderBy(x => x.Parent)
                .ThenBy(x => x.Node.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var r = Math.Min(RingStep * ring.Key, Math.Min(cx, cy) - 40);
            var offset = ordered.Count == 0 ? 0 : ordered[0].Parent - Math.PI / Math.Max(ordered.Count, 1);
            for (var i = 0; i < ordered.Count; i++)
            {
                var angle = offset + 2 * Math.PI * i / ordered.Count;
                angles[ordered[i].Node.Id] = angle;
                positions[ordered[i].Node.Id] = new(Math.Round(cx + r * Math.Cos(angle), 1), Math.Round(cy + r * Math.Sin(angle), 1));
            }
        }
        return positions;
    }

    public static string Number(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static double ParentAngle(IntelSubgraph graph, IReadOnlyDictionary<Guid, double> placed, Guid id)
    {
        foreach (var edge in graph.Edges)
        {
            var other = edge.From == id ? edge.To : edge.To == id ? edge.From : Guid.Empty;
            if (other != Guid.Empty && placed.TryGetValue(other, out var angle)) return angle;
        }
        return 0;
    }
}
