using System.Globalization;
using GwsBusinessSuite.Application.Hazards;
using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Infrastructure.Services;

// Overwatch's botnet C2 layer (04-12-26): abuse.ch Feodo Tracker's command-and-control servers
// (the same key-less feed Threat Intelligence checks against), one pin per country at the places
// table's country centre. The feed gives a country, not a position, so a pin means "servers hosted
// in this country", never a building.
public static class BotnetC2Pins
{
    public static IReadOnlyList<HazardFeature> Pins(IEnumerable<BotnetC2Server> servers, WorldNewsPlaces places) =>
        servers.Where(s => !string.IsNullOrWhiteSpace(s.Country))
            .GroupBy(s => s.Country!.Trim().ToUpperInvariant())
            .Select(g => (Code: g.Key, Servers: g.ToList(), Place: places.Country(g.Key)))
            .Where(x => x.Place is not null)
            .Select(x =>
            {
                var online = x.Servers.Count(s => s.IsOnline);
                var families = string.Join(", ", x.Servers.GroupBy(s => s.Malware).OrderByDescending(f => f.Count())
                    .Take(4).Select(f => f.Count() == 1 ? f.Key : $"{f.Key} ×{f.Count()}"));
                var hosts = string.Join(", ", x.Servers.Select(s => s.AsName).OfType<string>().Distinct().Take(3));
                var addresses = string.Join(", ", x.Servers.OrderByDescending(s => s.IsOnline).Take(5)
                    .Select(s => ThreatInvestigationMarkdown.Defang($"{s.IpAddress}:{s.Port}")));
                var detail = string.Create(CultureInfo.InvariantCulture,
                    $"{online} online. Malware: {families}.{(hosts.Length > 0 ? $" Hosted by {hosts}." : "")} Servers: {addresses}{(x.Servers.Count > 5 ? ", …" : "")}. Investigate any in Threat Intelligence. abuse.ch Feodo Tracker");
                return new HazardFeature($"c2-{x.Code}", HazardKinds.C2,
                    string.Create(CultureInfo.InvariantCulture, $"{x.Place!.Name}: {x.Servers.Count} botnet C2 server{(x.Servers.Count == 1 ? "" : "s")}"),
                    detail, x.Place.Latitude, x.Place.Longitude,
                    online >= 5 ? "major" : online > 0 ? "moderate" : "minor",
                    "https://feodotracker.abuse.ch/browse/",
                    x.Servers.Max(s => s.FirstSeen),
                    NewsQuery: "botnet");
            })
            .OrderByDescending(p => p.Severity == "major").ThenBy(p => p.Title, StringComparer.Ordinal)
            .ToList();
}
