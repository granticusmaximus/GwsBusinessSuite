using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Intelligence;

// FollowTheMoney (people search unit B), the entity format OpenSanctions and Aleph use: one JSON
// object per line, {"id", "schema", "properties": {name: [values]}}. Export writes a profile;
// import reads people, organisations and the links between them into the owner's graph. An import
// never reads a sensitive category or contact detail, whatever the file holds.
public static class FollowTheMoney
{
    public const string ImportSource = "FollowTheMoney import";
    public const int MaxImportBytes = 5 * 1024 * 1024;
    public const int MaxImportLines = 5000;

    // Never read from an imported file (PeopleSafeguards' categories, plus contact details and
    // identity-document numbers).
    public static readonly IReadOnlySet<string> NeverRead = new HashSet<string>(StringComparer.Ordinal)
    {
        "religion", "ethnicity", "political", "gender", "sexuality", "health",
        "address", "addressEntity", "phone", "email", "passportNumber", "idNumber", "socialSecurityNumber", "taxNumber",
        "innCode", "vatCode", "birthPlace", "deathPlace",
    };

    private static readonly Dictionary<string, string> ThingKinds = new(StringComparer.Ordinal)
    {
        ["Person"] = IntelEntityKinds.Person,
        ["Organization"] = IntelEntityKinds.Organisation,
        ["Company"] = IntelEntityKinds.Organisation,
        ["LegalEntity"] = IntelEntityKinds.Organisation,
        ["PublicBody"] = IntelEntityKinds.Organisation,
        ["Position"] = IntelEntityKinds.Organisation,
    };

    // Link schema -> (subject property, relation, object property).
    private static readonly Dictionary<string, (string Subject, string Relation, string Object)> Links = new(StringComparer.Ordinal)
    {
        ["Ownership"] = ("asset", "owned_by", "owner"),
        ["Employment"] = ("employee", "employed_by", "employer"),
        ["Directorship"] = ("director", "director_of", "organization"),
        ["Membership"] = ("member", "member_of", "organization"),
        ["Occupancy"] = ("holder", "held_office", "post"),
        ["Associate"] = ("person", "associate_of", "associate"),
        ["Family"] = ("person", "family_of", "relative"),
        ["UnknownLink"] = ("subject", "connected_to", "object"),
        ["Representation"] = ("agent", "represents", "client"),
    };

    public static string Export(PersonProfile profile)
    {
        var lines = new List<JsonObject>();
        string Id(Guid id) => "gws-" + id.ToString("N");
        var personId = Id(profile.Person.Id);

        var person = Props();
        Add(person, "name", profile.SamePerson.Select(p => p.Name).Prepend(profile.Person.Name).Distinct(StringComparer.Ordinal));
        foreach (var identity in profile.SamePerson.Prepend(profile.Person))
        {
            if (identity.Attributes.TryGetValue("born", out var born)) Add(person, "birthDate", [born]);
            if (identity.Attributes.TryGetValue("died", out var died)) Add(person, "deathDate", [died]);
            if (identity.Attributes.TryGetValue("country", out var country) && country.Length == 2) Add(person, "nationality", [country.ToLowerInvariant()]);
        }
        Add(person, "notes", profile.Facts.Where(f => f.Relation is "role" or "described_as" && !f.Disputed).Select(f => f.Text));
        Add(person, "sourceUrl", profile.Facts.Select(f => f.SourceUrl).OfType<string>().Where(u => u.StartsWith("http", StringComparison.Ordinal)).Take(20));
        lines.Add(Entity(personId, "Person", person));

        var written = new HashSet<string>(StringComparer.Ordinal) { personId };
        void Thing(Guid id, string schema, string name)
        {
            if (!written.Add(Id(id))) return;
            var props = Props();
            Add(props, "name", [name]);
            lines.Add(Entity(Id(id), schema, props));
        }

        foreach (var fact in profile.Facts.Where(f => !f.Disputed))
        {
            var link = Props();
            string? schema = null;
            if (fact.Relation == "listed_on" && fact.ObjectName is { } list)
            {
                schema = "Sanction";
                Add(link, "entity", [personId]);
                Add(link, "authority", [list]);
                if (fact.Value is { Length: > 0 } programme) Add(link, "program", [programme]);
            }
            else if (fact.ObjectId is { } objectId && fact.ObjectName is { } name)
            {
                switch (fact.Relation)
                {
                    case "held_office":
                        Thing(objectId, "Position", name);
                        schema = "Occupancy";
                        Add(link, "holder", [personId]);
                        Add(link, "post", [Id(objectId)]);
                        break;
                    case "employed_by":
                        Thing(objectId, "Organization", name);
                        schema = "Employment";
                        Add(link, "employee", [personId]);
                        Add(link, "employer", [Id(objectId)]);
                        break;
                    case "connected_to":
                        Thing(objectId, fact.ObjectKind == IntelEntityKinds.Person ? "Person" : "Organization", name);
                        schema = "UnknownLink";
                        Add(link, "subject", [personId]);
                        Add(link, "object", [Id(objectId)]);
                        if (fact.Value is { Length: > 0 } role) Add(link, "role", [role]);
                        break;
                }
            }
            if (schema is null) continue;
            if (fact.ValidFrom is { } from) Add(link, "startDate", [from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)]);
            if (fact.ValidTo is { } to) Add(link, "endDate", [to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)]);
            if (fact.SourceUrl is { } url && url.StartsWith("http", StringComparison.Ordinal)) Add(link, "sourceUrl", [url]);
            lines.Add(Entity(Id(fact.FactId), schema, link));
        }

        // Ownership chains above the person's organisations.
        var chainIds = 0;
        foreach (var chain in profile.Chains)
            for (var i = 0; i + 1 < chain.Names.Count; i++)
            {
                var asset = "gws-org-" + Slug(chain.Names[i]);
                var owner = "gws-org-" + Slug(chain.Names[i + 1]);
                foreach (var (id, name) in new[] { (asset, chain.Names[i]), (owner, chain.Names[i + 1]) })
                    if (written.Add(id)) { var p = Props(); Add(p, "name", [name]); lines.Add(Entity(id, "Organization", p)); }
                var ownership = Props();
                Add(ownership, "asset", [asset]);
                Add(ownership, "owner", [owner]);
                lines.Add(Entity($"gws-own-{++chainIds}-{Slug(chain.Names[i])}", "Ownership", ownership));
            }

        return string.Join("\n", lines.Select(l => l.ToJsonString())) + "\n";
    }

    private static string Slug(string name) => new(NameMatcher.Normalize(name).Replace(' ', '-').Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(60).ToArray());

    private static JsonObject Props() => [];

    private static void Add(JsonObject props, string property, IEnumerable<string> values)
    {
        var list = props[property] as JsonArray ?? (JsonArray)(props[property] = new JsonArray());
        foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
            if (!list.Any(x => x?.GetValue<string>() == value)) list.Add(value);
        if (list.Count == 0) props.Remove(property);
    }

    private static JsonObject Entity(string id, string schema, JsonObject properties) =>
        new() { ["id"] = id, ["schema"] = schema, ["properties"] = properties };

    public sealed record ImportBatch(IReadOnlyList<IntelEntityInput> Entities, IReadOnlyList<IntelFactInput> Facts, int Skipped, IReadOnlyList<string> Notes);

    public static ImportBatch Parse(string jsonLines, int currentYear)
    {
        if (Encoding.UTF8.GetByteCount(jsonLines) > MaxImportBytes) throw new ArgumentException("The file is over 5 MB: split it and import the parts.");
        var things = new Dictionary<string, (string Kind, string Name, Dictionary<string, string> Attributes)>(StringComparer.Ordinal);
        var links = new List<(string Schema, JsonObject Props)>();
        var skipped = 0;
        var notes = new List<string>();
        var lines = jsonLines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length > MaxImportLines) throw new ArgumentException($"The file has {lines.Length} lines; import at most {MaxImportLines} at a time.");
        var ignoredProperties = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            JsonObject? entity;
            try { entity = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException) { skipped++; continue; }
            if (entity?["id"]?.GetValue<string>() is not { Length: > 0 } id || entity["schema"]?.GetValue<string>() is not { } schema
                || entity["properties"] is not JsonObject props) { skipped++; continue; }
            foreach (var name in props.Select(p => p.Key).Where(NeverRead.Contains)) ignoredProperties.Add(name);
            if (ThingKinds.TryGetValue(schema, out var kind))
            {
                var name = First(props, "name");
                if (name is null) { skipped++; continue; }
                var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
                if (First(props, "birthDate") is { Length: >= 4 } born && int.TryParse(born[..4], NumberStyles.None, CultureInfo.InvariantCulture, out _)) attributes["born"] = born[..4];
                if (First(props, "deathDate") is { Length: >= 4 } died && int.TryParse(died[..4], NumberStyles.None, CultureInfo.InvariantCulture, out _)) attributes["died"] = died[..4];
                if ((First(props, "nationality") ?? First(props, "country") ?? First(props, "jurisdiction")) is { } country) attributes["country"] = country.ToUpperInvariant();
                things[id] = (kind, name, attributes);
            }
            else if (Links.ContainsKey(schema) || schema == "Sanction") links.Add((schema, props));
            else skipped++;
        }
        if (ignoredProperties.Count > 0) notes.Add("Not read: " + string.Join(", ", ignoredProperties.Order(StringComparer.Ordinal)) + ".");

        // A person born under 18 years ago isn't imported, and no link to them is.
        var minors = things.Where(t => t.Value.Kind == IntelEntityKinds.Person && t.Value.Attributes.TryGetValue("born", out var b)
            && int.Parse(b, CultureInfo.InvariantCulture) > currentYear - 18).Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        if (minors.Count > 0) notes.Add($"{minors.Count} under-18s left out.");

        var entities = things.Where(t => !minors.Contains(t.Key))
            .Select(t => new IntelEntityInput(t.Key, t.Value.Kind, t.Value.Name, t.Key, t.Value.Attributes, "ftm:" + t.Key))
            .ToList();
        var known = entities.Select(e => e.LocalKey).ToHashSet(StringComparer.Ordinal);
        var facts = new List<IntelFactInput>();
        var listKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (schema, props) in links)
        {
            DateTimeOffset? Date(string p) => First(props, p) is { Length: >= 4 } d
                && DateTimeOffset.TryParse(d.Length == 4 ? d + "-01-01" : d, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            if (schema == "Sanction")
            {
                if (First(props, "entity") is not { } target || !known.Contains(target)) { skipped++; continue; }
                var authority = First(props, "authority") ?? "Sanctions (imported)";
                if (!listKeys.TryGetValue(authority, out var listKey))
                {
                    listKey = "list:" + authority;
                    listKeys[authority] = listKey;
                    entities.Add(new IntelEntityInput(listKey, IntelEntityKinds.List, authority));
                }
                facts.Add(new IntelFactInput(target, "listed_on", listKey, First(props, "program"), ValidFrom: Date("startDate"), ValidTo: Date("endDate")));
                continue;
            }
            var (subjectProperty, relation, objectProperty) = Links[schema];
            if (First(props, subjectProperty) is not { } subject || First(props, objectProperty) is not { } obj || !known.Contains(subject) || !known.Contains(obj))
            {
                skipped++;
                continue;
            }
            facts.Add(new IntelFactInput(subject, relation, obj, First(props, "role") ?? First(props, "relationship"),
                ValidFrom: Date("startDate"), ValidTo: Date("endDate")));
        }
        return new ImportBatch(entities, facts, skipped, notes);
    }

    private static string? First(JsonObject props, string property) =>
        NeverRead.Contains(property) ? null
        : props[property] is JsonArray { Count: > 0 } values && values[0] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim()
        : null;
}
