using GwsBusinessSuite.Domain.Entities;

namespace GwsBusinessSuite.Application.Wiki;

// F-435..F-440 public views (03-12-26): a shared database shows read-only in the layout of the view
// the visitor picks (its views become tabs): table, board, gallery, list, calendar, timeline
// (a simple Gantt) or map (places listed). Each view's own filters and sorts apply; trashed rows
// and button/AI columns never show.
public static class SentinelPublicDatabaseView
{
    public sealed record Column(Guid Id, string Name);
    public sealed record Card(Guid Id, string Title, IReadOnlyList<(string Name, string Value)> Fields, DateTimeOffset? Start, DateTimeOffset? End);
    public sealed record Group(string Label, string? Color, IReadOnlyList<Card> Cards);
    public sealed record Model(
        IReadOnlyList<WikiDatabaseView> Views, WikiDatabaseView? Active, string Layout,
        IReadOnlyList<Column> Columns, IReadOnlyList<Card> Cards, IReadOnlyList<Group> Groups,
        DateTimeOffset? RangeStart, DateTimeOffset? RangeEnd);

    public const string Table = "table";
    public const string Board = "board";
    public const string Gallery = "gallery";
    public const string List = "list";
    public const string Dated = "dated";
    public const string Timeline = "timeline";
    public const string Map = "map";

    private static readonly HashSet<string> Hidden = [WikiDatabasePropertyTypes.Button, WikiDatabasePropertyTypes.AiField];

    public static Model Build(WikiDatabase database, Guid? viewId)
    {
        var views = database.Views.OrderBy(view => view.SortOrder).ToList();
        var active = views.FirstOrDefault(view => view.Id == viewId) ?? views.FirstOrDefault();
        var config = active is null ? WikiDatabaseViewConfig.Empty : WikiDatabaseViewConfigJson.Parse(active.ConfigJson);
        var properties = database.Properties.OrderBy(property => property.SortOrder).ToList();
        var title = properties.First(property => property.Type == WikiDatabasePropertyTypes.Title);
        var shown = properties.Where(property => property.Id != title.Id && !Hidden.Contains(property.Type)
            && !(config.HiddenPagePropertyIds ?? []).Contains(property.Id.ToString(), StringComparer.OrdinalIgnoreCase)).ToList();
        var rows = database.Rows.Where(row => row.TrashedAt == null).ToList();
        rows = WikiDatabaseViewLogic.ApplySort(WikiDatabaseViewLogic.ApplyFilters(rows, properties, config.Filters, config.FilterGroup), properties, config.Sorts).ToList();

        var layout = active?.Type switch
        {
            WikiDatabaseViewTypes.Board => Board,
            WikiDatabaseViewTypes.Gallery => Gallery,
            WikiDatabaseViewTypes.Calendar => Dated,
            WikiDatabaseViewTypes.Timeline => Timeline,
            WikiDatabaseViewTypes.Map => Map,
            WikiDatabaseViewTypes.List or WikiDatabaseViewTypes.Feed => List,
            _ => Table
        };
        var startProperty = Guid.TryParse(config.GroupByPropertyId, out var startId) ? properties.FirstOrDefault(p => p.Id == startId && p.Type == WikiDatabasePropertyTypes.Date) : null;
        startProperty ??= properties.FirstOrDefault(p => p.Type == WikiDatabasePropertyTypes.Date);
        var endProperty = Guid.TryParse(config.TimelineEndPropertyId, out var endId) ? properties.FirstOrDefault(p => p.Id == endId) : null;
        if (layout is Dated or Timeline && startProperty is null) layout = List;
        if (layout == Map && !properties.Any(p => p.Type == WikiDatabasePropertyTypes.Place)) layout = List;

        Card ToCard(WikiDatabaseRow row)
        {
            var values = WikiPropertyValues.ParseObject(row.PropertyValuesJson);
            var fields = shown
                .Select(property => (property.Name, Value: WikiPropertyValues.GetDisplayText(property, values, row.CreatedAt, row.UpdatedAt, row.CreatedBy, row.UpdatedBy)))
                .Where(field => !string.IsNullOrWhiteSpace(field.Value))
                .ToList();
            var start = startProperty is null ? null : WikiPropertyValues.GetDate(values, startProperty.Id);
            var end = endProperty is null ? start : WikiPropertyValues.GetDate(values, endProperty.Id) ?? start;
            return new Card(row.Id, WikiPropertyValues.GetText(values, title.Id) is { Length: > 0 } text ? text : "Untitled", fields, start, end);
        }

        var cards = rows.Select(ToCard).ToList();
        var groups = new List<Group>();
        if (layout == Board)
        {
            var groupProperty = Guid.TryParse(config.GroupByPropertyId, out var groupId) ? properties.FirstOrDefault(p => p.Id == groupId) : null;
            groupProperty ??= properties.FirstOrDefault(p => p.Type is WikiDatabasePropertyTypes.Status or WikiDatabasePropertyTypes.Select);
            if (groupProperty is null) layout = Gallery;
            else
            {
                var options = WikiDatabasePropertyConfig.GetOptions(groupProperty);
                var byOption = rows.Zip(cards).ToLookup(pair => WikiPropertyValues.GetText(WikiPropertyValues.ParseObject(pair.First.PropertyValuesJson), groupProperty.Id) ?? string.Empty, pair => pair.Second);
                groups.AddRange(options.Select(option => new Group(option.Label, option.Color, byOption[option.Id].ToList())));
                var unknown = byOption.Where(group => options.All(option => option.Id != group.Key)).SelectMany(group => group).ToList();
                if (unknown.Count > 0) groups.Insert(0, new Group($"No {groupProperty.Name}", null, unknown));
            }
        }
        if (layout is Dated or Timeline)
            cards = cards.Where(card => card.Start is not null).OrderBy(card => card.Start!.Value.UtcTicks).ToList();
        var rangeStart = cards.Where(card => card.Start is not null).Select(card => card.Start!.Value).DefaultIfEmpty().MinBy(date => date.UtcTicks);
        var rangeEnd = cards.Where(card => card.End is not null).Select(card => card.End!.Value).DefaultIfEmpty().MaxBy(date => date.UtcTicks);
        return new Model(views, active, layout, [new(title.Id, title.Name), .. shown.Select(p => new Column(p.Id, p.Name))], cards, groups,
            rangeStart == default ? null : rangeStart, rangeEnd == default ? null : rangeEnd);
    }

    // Where a timeline bar starts and how wide it is, as percentages of the whole range.
    public static (double Left, double Width) Bar(Card card, DateTimeOffset rangeStart, DateTimeOffset rangeEnd)
    {
        if (card.Start is not { } start) return (0, 0);
        var end = card.End is { } e && e >= start ? e : start;
        var total = Math.Max(1, (rangeEnd - rangeStart).TotalDays + 1);
        var left = (start - rangeStart).TotalDays / total * 100;
        var width = Math.Max(1.5, ((end - start).TotalDays + 1) / total * 100);
        return (Math.Clamp(left, 0, 100), Math.Min(width, 100 - Math.Clamp(left, 0, 100)));
    }
}
