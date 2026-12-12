using GwsBusinessSuite.Application.CameraIntel;
using GwsBusinessSuite.Application.RoadTraffic;
using GwsBusinessSuite.Application.RouteWatch;
using GwsBusinessSuite.WorldNewsKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// A deliberately conservative projection of World News onto Overwatch. Article.Country is the
// publishing edition/outlet country, not proof of where the event happened, so it is never used
// as a coordinate. A situation is mapped only when its own headline (or, to sharpen a country to
// a city, its summary) names a place we can locate. Every marker says how precise it is and is
// labelled as reported news, not an operational incident.
public sealed record WorldNewsMapSignal(
    string SituationId,
    string Title,
    string Latest,
    WorldNewsLocation Location,
    int EventCount,
    int OutletCount,
    int ReportCount,
    DateTimeOffset LastSeen,
    string? Summary,
    IReadOnlyList<WorldNewsMapSource> Sources,
    string Kind = SituationKinds.Other,
    // New events in the last 48 hours (World News's "Active"); otherwise Quiet.
    bool Active = true,
    // Set when coverage is surging (SituationSurge), saying how.
    string? Surge = null,
    // For cyber stories, how sure it is (CyberStatus), from the headlines.
    string? Status = null,
    // The situation's latest event, whose document READ DOCUMENT opens (06-11-26).
    string? EventId = null,
    // Subtype, icon and how sure the tag is (SituationSubtypes, 18-11-26).
    SituationTag? Tag = null,
    // On the map by the thin-coverage allowance: local reporting only, not yet confirmed elsewhere.
    bool ThinCoverage = false,
    // Independent sources across the situation (SourceIndependence: wire copies and same-owner
    // outlets count once, 19-11-26). Pins are sized by this, not by outlets. 0 = not worked out.
    int IndependentCount = 0)
{
    public string Country => Location.Country;
    public double Latitude => Location.Latitude;
    public double Longitude => Location.Longitude;
}

// The original-language headline is retained even when a previously generated English
// translation is available. The map never generates translations or sends source content to a
// third party; it only reuses World News's stored, user-visible translation.
public sealed record WorldNewsMapSource(string Outlet, string Title, string Url, string Language = "Unknown",
    string? EnglishTitle = null, string? EnglishDescription = null, string? EnglishSummary = null);
public sealed record WorldNewsRouteItem(WorldNewsMapSignal Signal, string Reason);
public sealed record WorldNewsLocalLens(
    IReadOnlyList<WorldNewsMapSignal> Signals,
    int CityLevelCount,
    int CountryLevelCount,
    IReadOnlyList<string> Countries);
// A country's share of the placed stories, for Overwatch's country shading.
public sealed record WorldNewsCountryTotal(string Code, string Name, int Outlets, IReadOnlyList<(string Id, string Title)> Stories);
// One edition country reporting a story, for the coverage lines.
public sealed record WorldNewsCoverage(string Country, double Latitude, double Longitude, int Outlets);
// One event of a situation in the order they broke, placed where its own headline says.
public sealed record WorldNewsTimelineStep(string Title, DateTimeOffset FirstSeen, int Outlets, WorldNewsLocation Location);

// Everything a globe move reads goes through Cached (WorldNewsMapCache) when the host gives it one.
public sealed class WorldNewsMapService(WorldNewsStore store, WorldNewsMapCache? cache = null)
{
    public const int MinimumOutlets = 3;
    public const int MinimumOutletsOperational = 2;

    public static bool QualifiesForMap(SituationOverview situation) =>
        situation.OutletCount >= MinimumOutlets ||
        (situation.OutletCount >= MinimumOutletsOperational &&
         SituationKinds.Operational.Contains(KindOf(situation)));

    // Thin coverage (19-11-26, World News expansion Unit 1.2): where few of the outlets World News reads
    // are based, a conflict or disaster can be reported by one local newsroom long before a second
    // outlet picks it up. Such a story goes on the map with one outlet if a reporting outlet is based in
    // the country it's placed in; the pin says it's local reporting not yet confirmed elsewhere.
    public static readonly IReadOnlyList<string> ThinCoverageKinds = [SituationKinds.Conflict, SituationKinds.Disaster];
    public const int ThinCoverageBelowOutlets = 2;

    private static readonly Lazy<IReadOnlyDictionary<string, int>> RosterOutletsByCountry = new(() =>
        GwsBusinessSuite.WorldNewsKit.OutletFeeds.Outlets
            .GroupBy(outlet => outlet.Country, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(outlet => outlet.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                StringComparer.OrdinalIgnoreCase));

    public static bool IsThinlyCovered(string country) =>
        RosterOutletsByCountry.Value.GetValueOrDefault(country) < ThinCoverageBelowOutlets;

    public static bool QualifiesByThinCoverage(SituationOverview situation, WorldNewsLocation location) =>
        situation.OutletCount >= 1
        && ThinCoverageKinds.Contains(KindOf(situation))
        && IsThinlyCovered(location.Country)
        && situation.Countries.Contains(location.Country, StringComparer.OrdinalIgnoreCase);

    public static bool QualifiesForMap(SituationOverview situation, WorldNewsLocation location) =>
        QualifiesForMap(situation) || QualifiesByThinCoverage(situation, location);
    public const int MaximumSignals = 50;

    // How far back Brief me and World News's "Show on Overwatch" link look; the layer itself can
    // look back further (Windows).
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);
    public static readonly IReadOnlyList<int> WindowHours = [24, 72, 168];

    public IReadOnlyList<WorldNewsMapSignal> Signals(BoundingBox bounds, DateTimeOffset since,
        IReadOnlyCollection<string>? kinds = null, int limit = MaximumSignals)
        => SignalsAt(bounds, since, at: null, kinds: kinds, limit: limit);

    // A replay projection contains only reports known by `at`, rather than today's aggregate.
    public IReadOnlyList<WorldNewsMapSignal> SignalsAt(BoundingBox bounds, DateTimeOffset since, DateTimeOffset? at,
        IReadOnlyCollection<string>? kinds = null, int limit = MaximumSignals)
    {
        if (limit <= 0) return [];
        var growth = Growth();
        return Placed(since, kinds, at)
            .Where(item => bounds.Contains(item.Location.Latitude, item.Location.Longitude))
            .OrderByDescending(item => item.Situation.OutletCount)
            .ThenByDescending(item => item.Situation.LastSeen)
            .Take(Math.Min(limit, MaximumSignals))
            .Select(item => Project(item.Situation, item.Location, growth))
            .ToList();
    }

    // Global Local Lens is deliberately inclusive: the viewport decides relevance, not a
    // country allow-list. At city scale, city placements nearest the view centre lead; country
    // placements remain available for regional stories rather than disappearing.
    public WorldNewsLocalLens LocalLens(BoundingBox bounds, DateTimeOffset since, DateTimeOffset? at = null,
        IReadOnlyCollection<string>? kinds = null, int limit = MaximumSignals)
    {
        if (limit <= 0) return new([], 0, 0, []);
        var centerLatitude = (bounds.North + bounds.South) / 2;
        var centerLongitude = ViewCenterLongitude(bounds);
        var growth = Growth();
        var placed = Placed(since, kinds, at)
            .Where(item => bounds.Contains(item.Location.Latitude, item.Location.Longitude))
            .Select(item => Project(item.Situation, item.Location, growth))
            .OrderBy(signal => signal.Location.City is null ? 1 : 0)
            .ThenBy(signal => DistanceSquared(signal.Latitude, signal.Longitude, centerLatitude, centerLongitude))
            .ThenByDescending(signal => signal.OutletCount)
            .ThenByDescending(signal => signal.LastSeen)
            .Take(Math.Min(limit, MaximumSignals))
            .ToList();
        return new(placed, placed.Count(signal => signal.Location.City is not null),
            placed.Count(signal => signal.Location.City is null),
            placed.Select(signal => signal.Country).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList());
    }

    // How close a city-level story has to be to a watched route, and how far back trips look
    // (a rail strike or a closed border matters for days).
    public const double RouteMiles = 25;
    public static readonly TimeSpan RouteWindow = TimeSpan.FromDays(3);
    // A country-level story only says the country is affected; for a route that's worth knowing
    // about strikes, closures and unrest, not a disaster somewhere else in the country.
    private static readonly HashSet<string> CountryWideKinds = [SituationKinds.Transport, SituationKinds.Conflict];

    // Stories along a watched route: city-level ones near the path, and country-wide transport
    // or unrest stories in a country it passes through.
    public IReadOnlyList<WorldNewsRouteItem> AlongRoute(IReadOnlyList<RoutePoint> path, DateTimeOffset since, int limit = 10)
    {
        if (path.Count == 0) return [];
        var step = Math.Max(1, path.Count / 200);
        var crossed = path.Where((_, i) => i % step == 0 || i == path.Count - 1)
            .Select(point => WorldNewsPlaces.CountryAt(point.Latitude, point.Longitude))
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var near = new List<(SituationOverview Situation, WorldNewsLocation Location, string Reason, double Miles)>();
        foreach (var (situation, location) in Placed(since, SituationKinds.Operational))
        {
            if (location.Precision != WorldNewsPrecision.Country)
            {
                var miles = path.Min(point => RoadTrafficSummary.Miles(location.Latitude, location.Longitude, point.Latitude, point.Longitude));
                if (miles <= RouteMiles) near.Add((situation, location, miles < 1 ? "on the route" : $"{miles:0} mi from the route", miles));
            }
            else if (crossed.Contains(location.CountryCode) && CountryWideKinds.Contains(KindOf(situation)))
            {
                near.Add((situation, location, $"in {location.Country}, which the route crosses", double.MaxValue));
            }
        }
        var growth = Growth();
        return near.OrderBy(item => item.Miles).ThenByDescending(item => item.Situation.OutletCount).Take(limit)
            .Select(item => new WorldNewsRouteItem(Project(item.Situation, item.Location, growth), item.Reason))
            .ToList();
    }

    // Outlets on the stories placed in each country (city-level ones count for their country), for
    // shading. Stories lists a few of each country's biggest for its panel.
    public IReadOnlyList<WorldNewsCountryTotal> CountryTotals(DateTimeOffset since, IReadOnlyCollection<string>? kinds, int storiesEach = 5) =>
        CountryTotalsAt(since, at: null, kinds: kinds, storiesEach: storiesEach);

    public IReadOnlyList<WorldNewsCountryTotal> CountryTotalsAt(DateTimeOffset since, DateTimeOffset? at,
        IReadOnlyCollection<string>? kinds, int storiesEach = 5) =>
        Placed(since, kinds, at)
            .GroupBy(item => item.Location.CountryCode, StringComparer.OrdinalIgnoreCase)
            .Select(group => new WorldNewsCountryTotal(group.Key, group.First().Location.Country, group.Sum(item => item.Situation.OutletCount),
                group.OrderByDescending(item => item.Situation.OutletCount).Take(storiesEach)
                    .Select(item => (item.Situation.Id, item.Situation.Title)).ToList()))
            .OrderByDescending(total => total.Outlets)
            .ToList();

    // Stories placed in each country whose title mentions wrongdoing, legal action or sanctions
    // (AdverseNews.Flags): Overwatch's adverse news layer (people search unit F).
    public IReadOnlyDictionary<string, int> AdverseStoriesByCountry(DateTimeOffset since) =>
        Placed(since, kinds: null)
            .Where(item => GwsBusinessSuite.Application.Intelligence.AdverseNews.Flags(item.Situation.Title).Count > 0)
            .GroupBy(item => item.Location.CountryCode.ToUpperInvariant(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    // Where a story's outlets are: their edition countries, at each country's label point.
    public IReadOnlyList<WorldNewsCoverage> Coverage(string situationId) =>
        store.SituationCoverage(situationId)
            .Select(row => (Row: row, Country: WorldNewsPlaces.Instance.FindCountry(row.Country)))
            .Where(item => item.Country is not null)
            .Select(item => new WorldNewsCoverage(item.Country!.Name, item.Country.Latitude, item.Country.Longitude, item.Row.Outlets))
            .ToList();

    // A situation's events oldest first, each placed by its own headline or, failing that, where
    // the situation is.
    public IReadOnlyList<WorldNewsTimelineStep> Timeline(string situationId, WorldNewsLocation fallback) =>
        store.EventsForSituation(situationId)
            .OrderBy(e => e.FirstSeen)
            .Select(e => new WorldNewsTimelineStep(e.Headline ?? e.Title, e.FirstSeen, e.OutletCount,
                fallback.Precision == WorldNewsPrecision.Corrected ? fallback : Locate(e.Headline ?? e.Title, e.Title) ?? fallback))
            .ToList();

    // Every situation the layer could show, with where it goes. Placing needs only the overview;
    // the latest event, summary and sources are read later, for the few that are kept.
    private IEnumerable<(SituationOverview Situation, WorldNewsLocation Location)> Placed(DateTimeOffset since,
        IReadOnlyCollection<string>? kinds, DateTimeOffset? at = null)
    {
        var corrections = Corrections();
        var key = at is null ? $"top:{since:yyyyMMddHHmm}" : $"top:{since:yyyyMMddHHmm}:{at:yyyyMMddHHmm}";
        foreach (var situation in Cached(key, () => at is null ? store.TopSituations(since, 300) : store.TopSituationsAt(since, at.Value, 300)))
        {
            if (kinds is not null && !kinds.Contains(KindOf(situation))) continue;
            if (Locate(situation, corrections) is { } location && QualifiesForMap(situation, location)) yield return (situation, location);
        }
    }

    // The situation a World News link points at, or null when the layer wouldn't show it.
    public WorldNewsMapSignal? Signal(string situationId, DateTimeOffset since) =>
        store.Situation(situationId) is { } situation && Place(situation, since) is { } location
            ? Project(situation, location, Growth())
            : null;

    // A situation the last read hasn't classified yet (straight after a deploy) goes by its words.
    public static string KindOf(SituationOverview situation) =>
        situation.Kind ?? SituationKinds.FromWords($"{situation.Title} {situation.Latest}");

    // Where the layer would put a situation, or null when it stays off the globe.
    public WorldNewsLocation? Place(SituationOverview situation, DateTimeOffset since) =>
        situation.LastSeen >= since && Locate(situation, Corrections()) is { } location && QualifiesForMap(situation, location) ? location : null;

    // Where the headlines alone put it, ignoring any correction (for "Wrong place?").
    public static WorldNewsLocation? Named(SituationOverview situation) => Locate(situation.Title, situation.Latest);

    public SituationPlacement? Correction(string situationId) => store.Placements().GetValueOrDefault(situationId);

    // The cache, or straight through without one (tests, the Mac).
    private T Cached<T>(string key, Func<T> load) => cache is null ? load() : cache.GetOrAdd(key, load);

    private IReadOnlyDictionary<string, SituationPlacement> Corrections() => Cached("corrections", store.Placements);

    private IReadOnlyDictionary<string, (int Outlets, int OutletsBefore)> Growth()
    {
        var cut = DateTimeOffset.UtcNow - SituationSurge.Window;
        return Cached($"growth:{cut:yyyyMMddHHmm}", () => store.SituationGrowth(cut));
    }

    // "Wrong place?" on World News: pin to a country and optionally one of its cities. Returns what
    // to tell the person, or null once saved.
    public string? Correct(string situationId, string? countryCode, string? city, string username, DateTimeOffset now)
    {
        if (WorldNewsPlaces.Instance.Country(countryCode) is not { } country) return "Pick a country.";
        var found = string.IsNullOrWhiteSpace(city) ? null : WorldNewsPlaces.Instance.FindCity(country.Code, city);
        if (!string.IsNullOrWhiteSpace(city) && found is null)
            return $"No city called \"{city.Trim()}\" in {country.Name} is in the place list (cities of 50,000+ people). Leave the city blank to place it at the country.";
        store.SetPlacement(new SituationPlacement(situationId, country.Code, found?.Name, false, username, now));
        cache?.Clear();
        return null;
    }

    public void Hide(string situationId, string username, DateTimeOffset now)
    {
        store.SetPlacement(new SituationPlacement(situationId, null, null, true, username, now));
        cache?.Clear();
    }

    public void ClearCorrection(string situationId)
    {
        store.ClearPlacement(situationId);
        cache?.Clear();
    }

    // A correction from World News wins over what the headlines name.
    private WorldNewsLocation? Locate(SituationOverview situation, IReadOnlyDictionary<string, SituationPlacement> corrections)
    {
        if (!corrections.TryGetValue(situation.Id, out var fix)) return NamedCached(situation);
        if (fix.Hidden || WorldNewsPlaces.Instance.Country(fix.CountryCode) is not { } country) return null;
        return WorldNewsPlaces.Instance.At(country, WorldNewsPlaces.Instance.FindCity(country.Code, fix.City), WorldNewsPrecision.Corrected);
    }

    // Placing is cheap but not free (every word of 300 headlines against 12,000 city names), and a
    // headline doesn't change, so it's done once per headline.
    private WorldNewsLocation? NamedCached(SituationOverview situation) =>
        Cached($"named:{situation.Id}:{situation.Title}|{situation.Latest}", () => Named(situation));

    private sealed record Details(string? Summary, IReadOnlyList<WorldNewsMapSource> Sources, WorldNewsLocation Location, string? EventId = null,
        int Independent = 0);

    private WorldNewsMapSignal Project(SituationOverview situation, WorldNewsLocation location,
        IReadOnlyDictionary<string, (int Outlets, int OutletsBefore)> growth)
    {
        // Summary, sources and a sharper place change only when the situation does.
        var details = Cached($"details:{situation.Id}:{situation.LastSeen.ToUnixTimeSeconds()}:{location.Label}:{location.Precision}",
            () => LoadDetails(situation, location));
        location = details.Location;
        var summary = details.Summary;
        var sources = details.Sources;
        var (outlets, before) = growth.GetValueOrDefault(situation.Id);
        var kind = KindOf(situation);
        var tag = SituationSubtypes.Tag(kind, [situation.Title, situation.Latest, summary,
            .. sources.Select(source => source.EnglishTitle ?? source.Title)]);
        // The words found nothing: SentinelGPT's saved choice, if it made one (SubtypeRefinement).
        if (tag.Confidence == SituationTag.Low && store.ModelSubtype(situation.Id) is { } chosen
            && SituationSubtypes.FromModel(kind, chosen) is { } modelTag)
            tag = modelTag;
        return new WorldNewsMapSignal(situation.Id, situation.Title, situation.Latest, location, situation.EventCount,
            situation.OutletCount, situation.ArticleCount, situation.LastSeen, summary, sources, kind,
            situation.LastSeen >= DateTimeOffset.UtcNow - SituationLinker.QuietAfter,
            SituationSurge.IsSurging(outlets, before) ? SituationSurge.Message(outlets, before) : null,
            kind == SituationKinds.Cyber ? CyberStatus.Of([situation.Title, situation.Latest, summary, .. sources.Select(source => source.Title)]) : null,
            details.EventId, tag, ThinCoverage: !QualifiesForMap(situation), IndependentCount: details.Independent);
    }

    private Details LoadDetails(SituationOverview situation, WorldNewsLocation location)
    {
        var events = store.EventsForSituation(situation.Id);
        var latestEvent = events.OrderByDescending(e => e.LastSeen).FirstOrDefault();
        // 26 outlets running one Reuters story are one source: the pin is sized by independent ones.
        var independent = SourceIndependence.Assess(events.SelectMany(e => store.ArticlesForEvent(e.Id)).ToList()).Independent;
        var summary = latestEvent is null ? null : store.LatestSummary(latestEvent.Id)?.Text;
        var sources = latestEvent is null ? [] : store.ArticlesForEvent(latestEvent.Id)
            .Where(a => a.IsReadable)
            .DistinctBy(a => a.Outlet, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(a => a.SeenAt)
            .Take(4)
            .ToList();
        var mappedSources = sources
            .Select(article => new WorldNewsMapSource(article.Outlet, article.Title, article.Url, article.Language,
                article.English?.Headline, article.English?.Description, article.English?.Summary))
            .ToList();
        // The summary often names the city the headline leaves out ("near Madrid, in Toledo province").
        if (location.Precision == WorldNewsPrecision.Country && summary is not null
            && Locate(situation.Title, situation.Latest, summary) is { City: not null } sharper && sharper.CountryCode == location.CountryCode)
            location = sharper;
        return new Details(summary, mappedSources, location, latestEvent?.Id, independent);
    }

    // The subtype filter (19-11-26): the subtypes among the stories in view, most stories first, and
    // the stories of the chosen one (all of them when none is chosen, or the chosen one has gone).
    public sealed record SubtypeChoice(string Id, string Label, int Count);

    public static (IReadOnlyList<WorldNewsMapSignal> Shown, IReadOnlyList<SubtypeChoice> Subtypes) BySubtype(
        IReadOnlyList<WorldNewsMapSignal> signals, string? subtype)
    {
        var subtypes = signals.Where(s => s.Tag?.Subtype is not null)
            .GroupBy(s => s.Tag!.Subtype!, StringComparer.Ordinal)
            .Select(g => new SubtypeChoice(g.Key, g.First().Tag!.Label, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Label, StringComparer.Ordinal)
            .ToList();
        var shown = subtype is null || subtypes.All(c => c.Id != subtype)
            ? signals
            : signals.Where(s => s.Tag?.Subtype == subtype).ToList();
        return (shown, subtypes);
    }

    public static WorldNewsLocation? Locate(string title, string latest, string? detail = null) =>
        WorldNewsPlaces.Instance.Locate($"{title} {latest}", detail);

    // Viewport-adaptive querying: returns localized stories strictly within the camera bounding box with detailed density metrics.
    public IReadOnlyList<WorldNewsMapSignal> SignalsInBounds(BoundingBox bounds, DateTimeOffset since,
        IReadOnlyCollection<string>? kinds = null, int limit = MaximumSignals) =>
        Signals(bounds, since, kinds, limit);

    public (int StoryCount, int OutletCount, IReadOnlyList<string> CountriesInView) ViewportNewsSummary(
        BoundingBox bounds, DateTimeOffset since, IReadOnlyCollection<string>? kinds = null)
    {
        var signals = Signals(bounds, since, kinds, MaximumSignals);
        var countries = signals.Select(s => s.Country).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (signals.Count, signals.Sum(s => s.OutletCount), countries);
    }

    private static double ViewCenterLongitude(BoundingBox bounds) =>
        bounds.West <= bounds.East ? (bounds.West + bounds.East) / 2 : NormalizeLongitude((bounds.West + bounds.East + 360) / 2);

    private static double DistanceSquared(double latitude, double longitude, double centerLatitude, double centerLongitude)
    {
        var longitudeDelta = Math.Abs(longitude - centerLongitude);
        longitudeDelta = Math.Min(longitudeDelta, 360 - longitudeDelta);
        var latitudeDelta = latitude - centerLatitude;
        return latitudeDelta * latitudeDelta + longitudeDelta * longitudeDelta;
    }

    private static double NormalizeLongitude(double longitude) => longitude > 180 ? longitude - 360 : longitude;
}
