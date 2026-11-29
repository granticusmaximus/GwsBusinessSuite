using System.Reflection;
using GwsBusinessSuite.Application.SentinelAgent;
using Microsoft.AspNetCore.Components;

namespace GwsBusinessSuite.Web.Services;

// The admin pages SentinelGPT's /open can go to (29-11-26): every routable admin page without a
// parameter, read from the app's own routes so a new page is found without a list to keep, and named
// by its tab in AdminApps where it has one ("Billing: Draft and send invoices"), else from its address.
public sealed class SentinelPageDirectory : ISentinelPageDirectory
{
    private static readonly Lazy<IReadOnlyList<SentinelPageLink>> All = new(Build);

    public IReadOnlyList<SentinelPageLink> Pages => All.Value;

    private static IReadOnlyList<SentinelPageLink> Build()
    {
        var tabs = AdminApps.All.SelectMany(app => app.Tabs.Select(tab => (app, tab)))
            .GroupBy(x => x.tab.Href, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        return typeof(SentinelPageDirectory).Assembly.GetTypes()
            .Where(type => typeof(IComponent).IsAssignableFrom(type))
            .SelectMany(type => type.GetCustomAttributes<RouteAttribute>())
            .Select(route => route.Template.Trim('/'))
            .Where(path => path.StartsWith("admin", StringComparison.OrdinalIgnoreCase) && !path.Contains('{'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => tabs.TryGetValue(path, out var known)
                ? new SentinelPageLink(known.app.Tabs.Count > 1 && known.tab.Label != known.app.Label ? $"{known.app.Label}: {known.tab.Label}" : known.tab.Label,
                    "/" + path, known.tab.Description)
                : new SentinelPageLink(Name(path), "/" + path))
            .OrderBy(page => page.Href, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // "admin/world-news/front-pages" as "World news: front pages"; "admin" as "Home".
    private static string Name(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(part => part.Replace('-', ' ')).ToList();
        if (parts.Count == 0) return "Home";
        var name = string.Join(": ", parts);
        return char.ToUpperInvariant(name[0]) + name[1..];
    }
}
