namespace GwsBusinessSuite.Application.Intelligence;

// Standing questions (G3) and tripwires (G4), 11-12-26. Every call takes the owner and sees only
// that owner's questions, watches and alerts (no Admin bypass, like the graph).
public interface IIntelWatchService
{
    Task<IReadOnlyList<IntelRequirementView>> RequirementsAsync(string owner, CancellationToken cancellationToken = default);
    Task<Guid> AddRequirementAsync(string owner, string question, CancellationToken cancellationToken = default);
    // Likelihood 0-1 (null = not assessed), said in ICD 203 words wherever it's shown.
    Task AssessAsync(string owner, Guid requirementId, double? likelihood, string? assessment, string status, CancellationToken cancellationToken = default);
    // Removes the question, its indicators and what they caught.
    Task DeleteRequirementAsync(string owner, Guid requirementId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IntelWatchView>> WatchesAsync(string owner, CancellationToken cancellationToken = default);
    // Checks what the graph already holds against the new watch at once; anything it finds is
    // kept as evidence, marked read, so setting a watch never floods the bell.
    Task<IntelWatchView> AddWatchAsync(string owner, IntelWatchInput input, CancellationToken cancellationToken = default);
    Task DeleteWatchAsync(string owner, Guid watchId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IntelAlertView>> AlertsAsync(string owner, Guid? requirementId = null, bool unreadOnly = false, int limit = 100, CancellationToken cancellationToken = default);
    Task MarkAlertReadAsync(string owner, Guid alertId, CancellationToken cancellationToken = default);
    Task MarkAllReadAsync(string owner, CancellationToken cancellationToken = default);
}

// Run on every new fact the graph records (IntelGraphService calls it after it saves).
public interface IIntelTripwires
{
    // Returns how many alerts were raised. Quiet = stored as read and not pushed.
    Task<int> CheckAsync(string owner, IReadOnlyCollection<Guid> factIds, bool quiet = false, CancellationToken cancellationToken = default);
}

// The night shift (G5): the morning intelligence summary, per owner.
public interface IIntelBriefService
{
    Task<IReadOnlyList<IntelBriefSummary>> ListAsync(string owner, int limit = 30, CancellationToken cancellationToken = default);
    Task<IntelBriefView?> GetAsync(string owner, Guid? briefId = null, CancellationToken cancellationToken = default);
    // Writes (or rewrites) today's brief. Background = the night shift (AI droplet first);
    // otherwise someone asked for it and it goes where a person's requests go.
    Task<IntelBriefView> WriteAsync(string owner, bool background = false, CancellationToken cancellationToken = default);
    // Writes today's brief for everyone with a question or a watch who hasn't had one, once the
    // morning has come. Returns how many it wrote.
    Task<int> RunNightShiftAsync(CancellationToken cancellationToken = default);
}

public sealed record IntelWatchInput(string Kind, Guid? EntityId = null, string? Text = null, string? Relation = null, int Hops = 1, Guid? RequirementId = null)
{
    public const int MaxHops = 3;
}

public sealed record IntelWatchView(Guid Id, Guid? RequirementId, string Kind, Guid? EntityId, string? Text, string? Relation, int Hops,
    string Label, int AlertCount, DateTimeOffset CreatedAt);

public sealed record IntelRequirementView(Guid Id, string Question, string Status, double? Likelihood, string? Assessment,
    DateTimeOffset? AssessedAt, IReadOnlyList<IntelWatchView> Indicators, int EvidenceCount, int UnreadCount,
    DateTimeOffset? LastEvidenceAt, DateTimeOffset CreatedAt);

public sealed record IntelPathStepView(string From, string Relation, string To);

public sealed record IntelAlertView(Guid Id, Guid WatchId, string WatchLabel, Guid? RequirementId, Guid FactId, string Title,
    string Explanation, IReadOnlyList<IntelPathStepView> Path, string? Source, string? SourceUrl, string? ContentSha256,
    string Grade, bool IsRead, DateTimeOffset CreatedAt);

public sealed record IntelBriefSummary(Guid Id, string Day, string Bluf, string Status, DateTimeOffset CreatedAt);

public sealed record IntelBriefView(Guid Id, string Day, string Bluf, string Body, string Status, int AlertCount,
    DateTimeOffset CoversFrom, DateTimeOffset CreatedAt);

// Something new for one person, for the bell and Web Push.
public sealed class IntelAlertNotifier
{
    public event Action<string, IntelAlertView>? OnAlert;
    public event Action<string, IntelBriefView>? OnBrief;

    public void Raise(string owner, IntelAlertView alert)
    {
        try { OnAlert?.Invoke(owner, alert); }
        catch (Exception) { /* a failing listener mustn't stop the tripwires */ }
    }

    public void Raise(string owner, IntelBriefView brief)
    {
        try { OnBrief?.Invoke(owner, brief); }
        catch (Exception) { /* a failing listener mustn't stop the night shift */ }
    }
}

// One link in the graph: a fact between two entities (or a person's "same person" decision,
// which has no fact: FactId empty).
public sealed record IntelEdge(Guid FactId, Guid From, string Relation, Guid To);

// The shortest chain of links between a watched entity and a new fact, so an alert can say why it
// fired. Links are followed both ways; a path never repeats an entity.
public static class IntelPaths
{
    public static IReadOnlyDictionary<Guid, List<IntelEdge>> Adjacency(IEnumerable<IntelEdge> edges)
    {
        var map = new Dictionary<Guid, List<IntelEdge>>();
        foreach (var edge in edges)
        {
            if (edge.From == edge.To) continue;
            Add(map, edge.From, edge);
            Add(map, edge.To, edge);
        }
        return map;
    }

    // Everything within maxHops of start, each with the link that reached it first (null for start).
    public static IReadOnlyDictionary<Guid, IntelEdge?> Reach(IReadOnlyDictionary<Guid, List<IntelEdge>> adjacency, Guid start, int maxHops)
    {
        var parents = new Dictionary<Guid, IntelEdge?> { [start] = null };
        var frontier = new List<Guid> { start };
        for (var hop = 0; hop < Math.Clamp(maxHops, 0, IntelWatchInput.MaxHops) && frontier.Count > 0; hop++)
        {
            var next = new List<Guid>();
            foreach (var node in frontier)
            {
                if (!adjacency.TryGetValue(node, out var links)) continue;
                foreach (var link in links)
                {
                    var other = link.From == node ? link.To : link.From;
                    if (parents.ContainsKey(other)) continue;
                    parents[other] = link;
                    next.Add(other);
                }
            }
            frontier = next;
        }
        return parents;
    }

    // The links from start to target, in order, or null when target isn't within reach.
    public static IReadOnlyList<IntelEdge>? PathTo(IReadOnlyDictionary<Guid, IntelEdge?> parents, Guid target)
    {
        if (!parents.ContainsKey(target)) return null;
        var path = new List<IntelEdge>();
        var node = target;
        while (parents[node] is { } link)
        {
            path.Add(link);
            node = link.From == node ? link.To : link.From;
        }
        path.Reverse();
        return path;
    }

    // Of a fact's ends, the one closest to the watched entity, with its path.
    public static IReadOnlyList<IntelEdge>? Nearest(IReadOnlyDictionary<Guid, IntelEdge?> parents, params Guid?[] ends) =>
        ends.OfType<Guid>().Select(end => PathTo(parents, end)).Where(path => path is not null).MinBy(path => path!.Count);

    public static string Words(string relation) => relation.Replace('_', ' ').Trim();

    private static void Add(Dictionary<Guid, List<IntelEdge>> map, Guid key, IntelEdge edge)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = [];
        list.Add(edge);
    }
}

// Admiralty grades: a letter for the source's record, a number for how well the item is
// confirmed. Official registries and government lists are A; curated datasets built from official
// or verified records (the congress-legislators project, OpenAlex, ICIJ's leak database) B;
// Wikidata, edited by anyone, and news reports matched to a person by name only, C; a username found on a site, which anyone could have registered,
// D; a file someone imported, F (can't be judged).
public static class SourceGrades
{
    public static char Reliability(string? source) => source switch
    {
        PeopleSourceNames.Sanctions or PeopleSourceNames.Edgar or PeopleSourceNames.Lobbyists or PeopleSourceNames.ForeignAgents
            or PeopleSourceNames.Gleif or PeopleSourceNames.FbiWanted or PeopleSourceNames.UkParliament
            or PeopleSourceNames.UsaSpending or PeopleSourceNames.UkCompaniesHouse
            or PeopleSourceNames.Interpol or PeopleSourceNames.WorldBank or PeopleSourceNames.SecFormD
            or PeopleSourceNames.PatentsView or PeopleSourceNames.FccUls or PeopleSourceNames.FinraBrokerCheck
            or PeopleSourceNames.HhsOig => 'A',
        PeopleSourceNames.UsCongress or PeopleSourceNames.OpenAlex or PeopleSourceNames.OffshoreLeaks
            or PeopleSourceNames.ProPublica990 or PeopleSourceNames.FactCheck
            or PeopleSourceNames.WaybackMachine or PeopleSourceNames.CertTransparency => 'B',
        PeopleSourceNames.Wikidata or PeopleSourceNames.AdverseNews or PeopleSourceNames.PhoneLookup
            or PeopleSourceNames.Bluesky or PeopleSourceNames.EmailIntel or PeopleSourceNames.DeepWebDork => 'C',
        PeopleSourceNames.Usernames or PeopleSourceNames.SocialSweep => 'D',
        PeopleSourceNames.OsintLead or PeopleSourceNames.BrokerExposure => 'E',
        _ => 'F'
    };

    // 1 = more than one independent source says it; then by the fact's confidence.
    public static int Credibility(double confidence, int sourcesSayingIt) =>
        sourcesSayingIt >= 2 ? 1 : confidence >= 0.8 ? 2 : confidence >= 0.5 ? 3 : confidence >= 0.2 ? 4 : 5;

    public static string Grade(string? source, double confidence, int sourcesSayingIt = 1) =>
        $"{Reliability(source)}{Credibility(confidence, sourcesSayingIt)}";

    public static string Explain(string grade) => grade.Length != 2 ? grade : (grade[0] switch
    {
        'A' => "completely reliable source",
        'B' => "usually reliable source",
        'C' => "fairly reliable source",
        'D' => "not usually reliable source",
        'E' => "unreliable source",
        _ => "source can't be judged"
    }) + ", " + (grade[1] switch
    {
        '1' => "confirmed by other sources",
        '2' => "probably true",
        '3' => "possibly true",
        '4' => "doubtful",
        '5' => "improbable",
        _ => "truth can't be judged"
    });
}

// What the night shift has to work with, and the brief it makes from it: the prompt for
// SentinelGPT, the plain brief when no model answers, and the model's answer made into a brief.
public sealed record IntelBriefEvidence(string Title, string Explanation, string Grade, string? Source, DateTimeOffset At);

public sealed record IntelBriefQuestion(string Question, string Status, double? Likelihood, string? Assessment,
    IReadOnlyList<IntelBriefEvidence> NewEvidence, int TotalEvidence);

public sealed record IntelBriefInput(DateTimeOffset From, DateTimeOffset To, IReadOnlyList<IntelBriefQuestion> Questions,
    IReadOnlyList<IntelBriefEvidence> OtherAlerts, int NewFacts, int NewEntities);

public static class IntelBriefComposer
{
    public const int MaxEvidencePerQuestion = 12;

    public static (string System, string User) Prompt(IntelBriefInput input)
    {
        var system = """
            You are the night-shift analyst writing a morning intelligence summary (INTSUM) for one analyst.
            Use only the evidence given. Never invent names, facts, sources or numbers.
            Format, plain text, no markdown symbols:
            BLUF: one or two sentences, the most important thing first.
            Then for each standing question, a line "Q<n>: <the question>" followed by:
              Assessment: an estimative judgement using exactly one of these phrases: Almost no chance, Very unlikely,
                Unlikely, Roughly even chance, Likely, Very likely, Almost certain. Say why in one or two sentences.
              Evidence: the items that support it, each with its source grade in brackets, like [A2].
              What would change this: one sentence.
            If a question has no new evidence, say so in one line and keep its last assessment.
            Then "Other alerts:" with one line each, or "None".
            Source grades are Admiralty: the letter is the source's reliability (A best, F can't be judged), the
            number how well the item is confirmed (1 confirmed, 6 can't be judged). Weigh them.
            """;
        return (system, Facts(input));
    }

    // The evidence as the model gets it: dated, graded, numbered.
    public static string Facts(IntelBriefInput input)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine($"Period: {Stamp(input.From)} to {Stamp(input.To)}. New facts in the graph: {input.NewFacts}; new entities: {input.NewEntities}.");
        var n = 0;
        foreach (var question in input.Questions)
        {
            n++;
            text.AppendLine();
            text.AppendLine($"Q{n}: {question.Question}");
            text.AppendLine($"  Status: {question.Status}. Last assessment: {(question.Likelihood is { } p ? Likelihood.Describe(p) : "not assessed yet")}"
                + (string.IsNullOrWhiteSpace(question.Assessment) ? "." : $", \"{question.Assessment}\"."));
            text.AppendLine($"  Evidence in total: {question.TotalEvidence}; new in this period: {question.NewEvidence.Count}.");
            foreach (var item in question.NewEvidence.Take(MaxEvidencePerQuestion))
                text.AppendLine($"  - [{item.Grade}] {Stamp(item.At)} {item.Title}. Why it fired: {item.Explanation}");
        }
        text.AppendLine();
        text.AppendLine("Other alerts:");
        if (input.OtherAlerts.Count == 0) text.AppendLine("  None");
        foreach (var item in input.OtherAlerts.Take(MaxEvidencePerQuestion))
            text.AppendLine($"  - [{item.Grade}] {Stamp(item.At)} {item.Title}. Why it fired: {item.Explanation}");
        return text.ToString().TrimEnd();
    }

    // The brief without a model: every line still comes from the evidence, and it says so.
    public static (string Bluf, string Body) Plain(IntelBriefInput input)
    {
        var newEvidence = input.Questions.Sum(q => q.NewEvidence.Count);
        var busiest = input.Questions.Where(q => q.NewEvidence.Count > 0).MaxBy(q => q.NewEvidence.Count);
        var bluf = newEvidence + input.OtherAlerts.Count == 0
            ? $"Nothing new touched your standing questions or watches since {Stamp(input.From)}."
            : busiest is null
                ? $"{Count(input.OtherAlerts.Count, "alert")} on your watches since {Stamp(input.From)}; none bear on a standing question."
                : $"{Count(newEvidence, "new item")} of evidence since {Stamp(input.From)}, most on \"{busiest.Question}\".";
        var body = new System.Text.StringBuilder();
        body.AppendLine("Written without SentinelGPT (no model answered), from the evidence alone.");
        body.AppendLine();
        body.Append(Facts(input));
        return (bluf, body.ToString());
    }

    // The model's answer: its BLUF line becomes the brief's BLUF; the rest is the body.
    public static (string Bluf, string Body) FromModel(string answer, IntelBriefInput input)
    {
        var text = answer.Replace("\r", string.Empty).Trim();
        if (text.Length == 0) return Plain(input);
        var lines = text.Split('\n').ToList();
        var index = lines.FindIndex(line => line.TrimStart().StartsWith("BLUF:", StringComparison.OrdinalIgnoreCase));
        string bluf;
        if (index >= 0)
        {
            bluf = lines[index].Trim()[5..].Trim();
            lines.RemoveAt(index);
        }
        else
        {
            var first = text.Split('\n')[0];
            var stop = first.IndexOf(". ", StringComparison.Ordinal);
            bluf = stop > 0 ? first[..(stop + 1)] : first;
        }
        if (bluf.Length == 0) bluf = Plain(input).Bluf;
        return (Clip(bluf, 1000), string.Join('\n', lines).Trim());
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";

    private static string Stamp(DateTimeOffset at) => at.ToLocalTime().ToString("dd-MM-yy HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
