using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GwsBusinessSuite.WorldNewsKit;

// One newsroom's own feed. Country is where the outlet is based; BBC language services are
// "United Kingdom" whatever language they write in.
// Kind: "rss" (RSS/RDF/Atom), "sitemap" (a Google News sitemap, 13-11-26), "factcheck" (a
// fact-checker's feed: its reports are verdicts on claims, shown as such on a story) or "official"
// (a government, UN or EU newsroom, B9 13-11-26: what that body says, shown as an official
// statement, not counted as an independent source).
public sealed record NewsOutlet(string Name, string Language, string Country, string Url, string Kind = "rss")
{
    public string Feed => "outlet:" + Url;
    public bool IsFactCheck => Kind == "factcheck";
    public bool IsOfficial => Kind == "official";
}

// Outlets' own RSS feeds, which Google News can't give: the real article URL and the outlet's
// short description of each story, which the event summaries are written from. Reads RSS 2.0,
// RSS 1.0 (RDF, DW's feeds) and Atom.
public static partial class OutletFeeds
{
    // Where a newsroom that belongs to no country is based (UN News, WHO). Region: Other.
    public const string International = "International";

    // Every feed answered with stories on 21-10-26. Left out after that check: Euronews French
    // and German (HTTP 406), CBC (no answer), El Mundo (timed out), Folha (no items).
    // Taken out 05-11-26: France 24 (all four languages) and The Times of Israel answer the
    // server 403 Access Denied, so their refusal page was being parsed as RSS on every read.
    // Added 07-11-26, each answering with that day's stories: the US outlets that only came
    // through Google News, then the ones below them. Names are as Google News gives them (or
    // OutletNames maps them), so both routes count as one outlet. Left out that day: CNN (its feed
    // stopped in April 2023), USA Today (402), Al Arabiya and Arab News (403 to the app), Kyodo and
    // Mail & Guardian (404).
    public static readonly IReadOnlyList<NewsOutlet> Outlets =
    [
        new("The New York Times", "English", "United States", "https://rss.nytimes.com/services/xml/rss/nyt/World.xml"),
        new("The New York Times", "English", "United States", "https://rss.nytimes.com/services/xml/rss/nyt/US.xml"),
        new("The Washington Post", "English", "United States", "https://feeds.washingtonpost.com/rss/world"),
        new("The Wall Street Journal", "English", "United States", "https://feeds.content.dowjones.io/public/rss/RSSWorldNews"),
        new("CBS News", "English", "United States", "https://www.cbsnews.com/latest/rss/world"),
        new("NBC News", "English", "United States", "https://feeds.nbcnews.com/nbcnews/public/world"),
        new("ABC News (US)", "English", "United States", "https://abcnews.go.com/abcnews/internationalheadlines"),
        new("Fox News", "English", "United States", "https://moxie.foxnews.com/google-publisher/world.xml"),
        new("PBS News", "English", "United States", "https://www.pbs.org/newshour/feeds/rss/world"),
        new("Politico", "English", "United States", "https://rss.politico.com/politics-news.xml"),
        new("The Hill", "English", "United States", "https://thehill.com/news/feed/"),
        new("Axios", "English", "United States", "https://api.axios.com/feed/"),
        new("Los Angeles Times", "English", "United States", "https://www.latimes.com/world-nation/rss2.0.xml"),
        new("Bloomberg", "English", "United States", "https://feeds.bloomberg.com/politics/news.rss"),
        new("The Christian Science Monitor", "English", "United States", "https://rss.csmonitor.com/feeds/world"),
        new("ProPublica", "English", "United States", "https://feeds.propublica.org/propublica/main"),
        new("New York Post", "English", "United States", "https://nypost.com/world-news/feed/"),
        new("CNBC", "English", "United States", "https://www.cnbc.com/id/100727362/device/rss/rss.html"),
        new("Infobae", "Spanish", "Argentina", "https://www.infobae.com/arc/outboundfeeds/rss/"),
        new("G1", "Portuguese", "Brazil", "https://g1.globo.com/rss/g1/mundo/"),
        new("The Globe and Mail", "English", "Canada", "https://www.theglobeandmail.com/arc/outboundfeeds/rss/category/world/"),
        new("Africanews", "English", "Republic of the Congo", "https://www.africanews.com/feed/rss"),
        new("The Moscow Times", "English", "Netherlands", "https://www.themoscowtimes.com/rss/news"),
        new("CGTN", "English", "China", "https://www.cgtn.com/subscribe/rss/section/world.xml"),
        new("UN News", "English", International, "https://news.un.org/feed/subscribe/en/news/all/rss.xml", "official"),
        // Official newsrooms (B9, 13-11-26), each answering that day. Left out: the US State
        // Department and UNHCR (403 to the server), NATO and WFP (no feed at the known address).
        new("ReliefWeb", "English", International, "https://reliefweb.int/updates/rss.xml", "official"),
        new("UN OCHA", "English", International, "https://www.unocha.org/rss.xml", "official"),
        new("European Commission", "English", International, "https://ec.europa.eu/commission/presscorner/api/rss?language=en", "official"),
        new("The White House", "English", "United States", "https://www.whitehouse.gov/news/feed/", "official"),
        new("US Department of Defense", "English", "United States", "https://www.defense.gov/DesktopModules/ArticleCS/RSS.ashx?ContentType=9&Site=945&max=10", "official"),
        new("GOV.UK", "English", "United Kingdom", "https://www.gov.uk/search/news-and-communications.atom", "official"),
        new("Al Jazeera", "English", "Qatar", "https://www.aljazeera.com/xml/rss/all.xml"),
        new("BBC News", "English", "United Kingdom", "https://feeds.bbci.co.uk/news/world/rss.xml"),
        new("The Guardian", "English", "United Kingdom", "https://www.theguardian.com/world/rss"),
        new("NPR", "English", "United States", "https://feeds.npr.org/1004/rss.xml"),
        new("DW", "English", "Germany", "https://rss.dw.com/rdf/rss-en-all"),
        new("RFI", "English", "France", "https://www.rfi.fr/en/rss"),
        new("Euronews", "English", "France", "https://www.euronews.com/rss"),
        new("Yonhap", "English", "South Korea", "https://en.yna.co.kr/RSS/news.xml"),
        new("The Times of India", "English", "India", "https://timesofindia.indiatimes.com/rssfeeds/296589292.cms"),
        new("The Hindu", "English", "India", "https://www.thehindu.com/news/international/feeder/default.rss"),
        new("Dawn", "English", "Pakistan", "https://www.dawn.com/feeds/world"),
        new("South China Morning Post", "English", "Hong Kong", "https://www.scmp.com/rss/91/feed"),
        new("The Straits Times", "English", "Singapore", "https://www.straitstimes.com/news/world/rss.xml"),
        new("CNA", "English", "Singapore", "https://www.channelnewsasia.com/rssfeeds/8395884"),
        new("The Japan Times", "English", "Japan", "https://www.japantimes.co.jp/feed/"),
        new("ABC News (Australia)", "English", "Australia", "https://www.abc.net.au/news/feed/51120/rss.xml"),
        new("RNZ", "English", "New Zealand", "https://www.rnz.co.nz/rss/world.xml"),
        new("Daily Maverick", "English", "South Africa", "https://www.dailymaverick.co.za/dmrss/"),
        new("Premium Times", "English", "Nigeria", "https://www.premiumtimesng.com/feed"),
        new("The Kyiv Independent", "English", "Ukraine", "https://kyivindependent.com/news-archive/rss/"),
        new("Anadolu Agency", "English", "Turkey", "https://www.aa.com.tr/en/rss/default?cat=guncel"),
        new("Hürriyet Daily News", "English", "Turkey", "https://www.hurriyetdailynews.com/rss/world"),
        new("TASS", "English", "Russia", "https://tass.com/rss/v2.xml"),
        new("Al Jazeera Arabic", "Arabic", "Qatar", "https://www.aljazeera.net/aljazeerarss/a7c186be-1baa-4bd4-9d80-a84db769f779/73d0e1b4-532f-45ef-b135-bfdff8b8cab9"),
        new("BBC Arabic", "Arabic", "United Kingdom", "https://feeds.bbci.co.uk/arabic/rss.xml"),
        new("RFI", "French", "France", "https://www.rfi.fr/fr/rss"),
        new("Le Monde", "French", "France", "https://www.lemonde.fr/international/rss_full.xml"),
        new("Le Figaro", "French", "France", "https://www.lefigaro.fr/rss/figaro_international.xml"),
        new("DW", "Spanish", "Germany", "https://rss.dw.com/rdf/rss-sp-all"),
        new("BBC Mundo", "Spanish", "United Kingdom", "https://feeds.bbci.co.uk/mundo/rss.xml"),
        new("El País", "Spanish", "Spain", "https://feeds.elpais.com/mrss-s/pages/ep/site/elpais.com/section/internacional/portada"),
        new("La Vanguardia", "Spanish", "Spain", "https://www.lavanguardia.com/rss/internacional.xml"),
        new("Clarín", "Spanish", "Argentina", "https://www.clarin.com/rss/mundo/"),
        new("DW", "German", "Germany", "https://rss.dw.com/rdf/rss-de-all"),
        new("Der Spiegel", "German", "Germany", "https://www.spiegel.de/ausland/index.rss"),
        new("tagesschau", "German", "Germany", "https://www.tagesschau.de/xml/rss2/"),
        new("ANSA", "Italian", "Italy", "https://www.ansa.it/sito/notizie/mondo/mondo_rss.xml"),
        new("la Repubblica", "Italian", "Italy", "https://www.repubblica.it/rss/esteri/rss2.0.xml"),
        new("NOS", "Dutch", "Netherlands", "https://feeds.nos.nl/nosnieuwsbuitenland"),
        new("SVT Nyheter", "Swedish", "Sweden", "https://www.svt.se/nyheter/utrikes/rss.xml"),
        new("NRK", "Norwegian", "Norway", "https://www.nrk.no/toppsaker.rss"),
        new("DW", "Russian", "Germany", "https://rss.dw.com/rdf/rss-ru-all"),
        new("BBC Russian", "Russian", "United Kingdom", "https://feeds.bbci.co.uk/russian/rss.xml"),
        new("Meduza", "Russian", "Latvia", "https://meduza.io/rss/all"),
        new("BBC Ukrainian", "Ukrainian", "United Kingdom", "https://feeds.bbci.co.uk/ukrainian/rss.xml"),
        new("Ukrainska Pravda", "Ukrainian", "Ukraine", "https://www.pravda.com.ua/rss/"),
        new("BBC Turkish", "Turkish", "United Kingdom", "https://feeds.bbci.co.uk/turkce/rss.xml"),
        new("BBC Persian", "Persian", "United Kingdom", "https://feeds.bbci.co.uk/persian/rss.xml"),
        new("BBC Urdu", "Urdu", "United Kingdom", "https://feeds.bbci.co.uk/urdu/rss.xml"),
        new("BBC Hindi", "Hindi", "United Kingdom", "https://feeds.bbci.co.uk/hindi/rss.xml"),
        new("BBC Chinese", "Chinese", "United Kingdom", "https://feeds.bbci.co.uk/zhongwen/simp/rss.xml"),
        new("NHK", "Japanese", "Japan", "https://www3.nhk.or.jp/rss/news/cat6.xml"),
        new("BBC Japanese", "Japanese", "United Kingdom", "https://feeds.bbci.co.uk/japanese/rss.xml"),
        new("Yonhap", "Korean", "South Korea", "https://www.yna.co.kr/rss/news.xml"),
        new("BBC Korean", "Korean", "United Kingdom", "https://feeds.bbci.co.uk/korean/rss.xml"),
        new("BBC Vietnamese", "Vietnamese", "United Kingdom", "https://feeds.bbci.co.uk/vietnamese/rss.xml"),
        new("BBC Indonesia", "Indonesian", "United Kingdom", "https://feeds.bbci.co.uk/indonesia/rss.xml"),
        new("BBC News Brasil", "Portuguese", "United Kingdom", "https://feeds.bbci.co.uk/portuguese/rss.xml"),
        new("BBC Swahili", "Swahili", "United Kingdom", "https://feeds.bbci.co.uk/swahili/rss.xml"),
        // Regional Outlets: Middle East & North Africa
        new("The National", "English", "United Arab Emirates", "https://www.thenationalnews.com/arc/outboundfeeds/rss/?outputType=xml"),
        new("Ahram Online", "English", "Egypt", "https://english.ahram.org.eg/rss/World.aspx"),
        new("Roya News", "English", "Jordan", "https://en.royanews.tv/rss"),
        // Regional Outlets: Asia-Pacific & South Asia
        new("Focus Taiwan", "English", "Taiwan", "https://feeds.feedburner.com/rsscna/engnews"),
        new("Taipei Times", "English", "Taiwan", "https://www.taipeitimes.com/xml/index.rss"),
        new("The Diplomat", "English", International, "https://thediplomat.com/feed/"),
        new("EFE", "Spanish", "Spain", "https://efe.com/feed/"),
        new("PAP", "English", "Poland", "https://www.pap.pl/en/rss.xml"),
        new("Civil.ge", "English", "Georgia", "https://civil.ge/feed"),
        new("Balkan Insight", "English", "Bosnia and Herzegovina", "https://balkaninsight.com/feed/"),
        new("El Tiempo", "Spanish", "Colombia", "https://www.eltiempo.com/rss/mundo.xml"),
// Regional Outlets: Europe & Americas
                new("El Universal", "Spanish", "Mexico", "https://www.eluniversal.com.mx/arc/outboundfeeds/rss/?outputType=xml"),
        new("MercoPress", "English", "Uruguay", "https://en.mercopress.com/rss/"),
        // News sitemaps (13-11-26, World News trust plan 1.6): each newsroom's last two days of articles,
        // usually updated within minutes. Checked that day; AP, Reuters and AFP answer the app 401/403,
        // so they're left out.
        new("The Guardian", "English", "United Kingdom", "https://www.theguardian.com/sitemaps/news.xml", "sitemap"),
        new("BBC News", "English", "United Kingdom", "https://www.bbc.com/sitemaps/https-index-com-news.xml", "sitemap"),
        new("Al Jazeera", "English", "Qatar", "https://www.aljazeera.com/news-sitemap.xml", "sitemap"),
        new("DW", "English", "Germany", "https://www.dw.com/en/news-sitemap.xml", "sitemap"),
        // Regional newsrooms for places the roster barely covered (19-11-26, World News expansion
        // Unit 1), each answering the server with that day's stories. Left out that day: Addis
        // Standard, Efecto Cocuyo and TOLOnews (403 to the app), AllAfrica (republishes other outlets,
        // so it would count their reports twice), and feeds that were broken, stale or gone (Daily Star
        // Bangladesh, Kathmandu Post, Middle East Eye, Rudaw, Kurdistan24, News24, The Star Kenya).
        new("Punch", "English", "Nigeria", "https://punchng.com/feed/"),
        new("MyJoyOnline", "English", "Ghana", "https://www.myjoyonline.com/feed/"),
        new("Nation Africa", "English", "Kenya", "https://nation.africa/kenya/rss.xml"),
        new("Radio Dabanga", "English", "Netherlands", "https://www.dabangasudan.org/en/feed"),
        new("Asharq Al-Awsat", "English", "Saudi Arabia", "https://english.aawsat.com/feed"),
        new("Haaretz", "English", "Israel", "https://www.haaretz.com/srv/haaretz-latest-headlines"),
        new("Daily Sabah", "English", "Turkey", "https://www.dailysabah.com/rssFeed/world"),
        new("VnExpress International", "English", "Vietnam", "https://e.vnexpress.net/rss/news.rss"),
        new("Bangkok Post", "English", "Thailand", "https://www.bangkokpost.com/rss/data/topstories.xml"),
        new("The Irrawaddy", "English", "Myanmar", "https://www.irrawaddy.com/feed"),
        new("Rappler", "English", "Philippines", "https://www.rappler.com/feed/"),
        new("The Astana Times", "English", "Kazakhstan", "https://astanatimes.com/feed/"),
        new("Notes from Poland", "English", "Poland", "https://notesfrompoland.com/feed/"),
        new("La Nación", "Spanish", "Argentina", "https://www.lanacion.com.ar/arc/outboundfeeds/rss/"),
        new("El Comercio", "Spanish", "Peru", "https://elcomercio.pe/arcio/rss/"),
        new("14ymedio", "Spanish", "Cuba", "https://www.14ymedio.com/rss/"),
        new("Agência Brasil", "Portuguese", "Brazil", "https://agenciabrasil.ebc.com.br/rss/ultimasnoticias/feed.xml"),
        // Fact-checkers (1.7): their reports are verdicts on claims; a story they cover shows the verdict.
        new("Snopes", "English", "United States", "https://www.snopes.com/feed/", "factcheck"),
        new("FactCheck.org", "English", "United States", "https://www.factcheck.org/feed/", "factcheck"),
        new("PolitiFact", "English", "United States", "https://www.politifact.com/rss/factchecks/", "factcheck"),
        new("Lead Stories", "English", "United States", "https://leadstories.com/atom.xml", "factcheck"),
        new("Full Fact", "English", "United Kingdom", "https://fullfact.org/feed/", "factcheck"),
        // Cybersecurity & Threat Intelligence feeds
        new("BleepingComputer", "English", "United States", "https://www.bleepingcomputer.com/feed/"),
        new("The Record", "English", "United States", "https://therecord.media/feed"),
        new("Krebs on Security", "English", "United States", "https://krebsonsecurity.com/feed/"),
        new("SecurityWeek", "English", "United States", "https://www.securityweek.com/feed/"),
        new("The Hacker News", "English", "United States", "https://feeds.feedburner.com/TheHackersNews"),
        new("CISA Advisories", "English", "United States", "https://www.cisa.gov/cybersecurity-advisories/all.xml", "official"),
        // Disasters, Science & Technology newsrooms
        new("GDACS", "English", International, "https://www.gdacs.org/xml/rss.xml", "official"),
        new("Nature News", "English", "United Kingdom", "https://www.nature.com/nature.rss"),
        new("ScienceDaily", "English", "United States", "https://www.sciencedaily.com/rss/top/science.xml"),
        new("Ars Technica", "English", "United States", "https://feeds.arstechnica.com/arstechnica/index"),
        new("TechCrunch", "English", "United States", "https://techcrunch.com/feed/"),
        new("MIT Technology Review", "English", "United States", "https://www.technologyreview.com/feed/"),
    ];

    // Bytes rather than a string, so the XML declaration picks the encoding (some feeds are
    // ISO-8859-1). A DOCTYPE is skipped, not fetched. Dates later than now are taken as now.
    public static IReadOnlyList<WorldArticle> Parse(Stream xml, NewsOutlet outlet, DateTimeOffset now) => Parse(Load(xml), outlet, now);

    public static XDocument Load(Stream xml)
    {
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null },
            FeedPrefixContext());
        return XDocument.Load(reader);
    }

    // Some feeds use the usual RSS prefixes (content:, dc:, media:) without declaring them, which is
    // invalid XML (PolitiFact, 10-12-26: "'content' is an undeclared prefix"). Declaring the standard
    // ones up front lets such a feed parse; a feed's own declarations still win.
    private static XmlParserContext FeedPrefixContext()
    {
        var names = new NameTable();
        var manager = new XmlNamespaceManager(names);
        foreach (var (prefix, uri) in StandardFeedPrefixes) manager.AddNamespace(prefix, uri);
        return new XmlParserContext(names, manager, null, XmlSpace.None);
    }

    private static readonly (string Prefix, string Uri)[] StandardFeedPrefixes =
    [
        ("content", "http://purl.org/rss/1.0/modules/content/"),
        ("dc", "http://purl.org/dc/elements/1.1/"),
        ("media", "http://search.yahoo.com/mrss/"),
        ("atom", "http://www.w3.org/2005/Atom"),
        ("slash", "http://purl.org/rss/1.0/modules/slash/"),
        ("wfw", "http://wellformedweb.org/CommentAPI/"),
        ("sy", "http://purl.org/rss/1.0/modules/syndication/"),
    ];

    // A sitemap index lists the sitemaps to read (BBC's news sitemap is one).
    public static IReadOnlyList<string> SitemapChildren(XDocument document) =>
        document.Root?.Name.LocalName == "sitemapindex"
            ? document.Root.Elements().Where(e => e.Name.LocalName == "sitemap")
                .Select(e => Child(e, "loc")?.Value.Trim()).OfType<string>()
                .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps).ToList()
            : [];

    // How far back a news sitemap's entries are taken (Google News sitemaps hold two days).
    public static readonly TimeSpan SitemapWindow = TimeSpan.FromHours(48);

    public static IReadOnlyList<WorldArticle> Parse(XDocument document, NewsOutlet outlet, DateTimeOffset now)
    {
        if (document.Root?.Name.LocalName == "urlset") return ParseSitemap(document, outlet, now);
        var articles = new List<WorldArticle>();
        foreach (var item in document.Descendants().Where(e => e.Name.LocalName is "item" or "entry"))
        {
            var link = Link(item);
            var title = ArticleNormalizer.CleanTitle(Child(item, "title")?.Value ?? string.Empty);
            if (link is null || title.Length == 0) continue;
            var published = ParseDate(Child(item, "pubDate", "date", "published", "updated")?.Value);
            var seenAt = published is { } at && at < now ? at : now;
            var snippet = ArticleNormalizer.CleanSnippet(Child(item, "description", "summary", "content")?.Value, title);
            articles.Add(new WorldArticle(ArticleNormalizer.IdFor(link), link, title, outlet.Name, outlet.Language, outlet.Country,
                seenAt, outlet.Feed, Snippet: snippet) { FetchedAt = published is { } dated && dated < now ? now : null });
        }
        return articles;
    }

    // A Google News sitemap: each <url> has <loc> and <news:news> with the title and publication
    // date. No description, so these reports carry none (as Google News reports don't).
    private static IReadOnlyList<WorldArticle> ParseSitemap(XDocument document, NewsOutlet outlet, DateTimeOffset now)
    {
        var articles = new List<WorldArticle>();
        foreach (var url in document.Root!.Elements().Where(e => e.Name.LocalName == "url"))
        {
            var news = url.Elements().FirstOrDefault(e => e.Name.LocalName == "news");
            var link = Child(url, "loc")?.Value.Trim();
            if (news is null || !Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;
            var title = ArticleNormalizer.CleanTitle(Child(news, "title")?.Value ?? string.Empty);
            var published = ParseDate(Child(news, "publication_date")?.Value);
            if (title.Length == 0 || published is null || published < now - SitemapWindow) continue;
            articles.Add(new WorldArticle(ArticleNormalizer.IdFor(uri.AbsoluteUri), uri.AbsoluteUri, title, outlet.Name, outlet.Language, outlet.Country,
                published.Value < now ? published.Value : now, outlet.Feed) { FetchedAt = published.Value < now ? now : null });
        }
        return articles;
    }

    // RFC 822 as feeds really write it: the weekday is often wrong or missing, the zone is a name
    // (GMT, EDT), "Z" or "+0300". ISO 8601 (dc:date, Atom) goes to the normal parser.
    public static DateTimeOffset? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var rfc = Rfc822().Match(value.Trim());
        if (rfc.Success)
        {
            var zone = rfc.Groups["zone"].Value.ToUpperInvariant();
            TimeSpan? offset = zone switch
            {
                "" or "GMT" or "UT" or "UTC" or "Z" => TimeSpan.Zero,
                "EST" => TimeSpan.FromHours(-5), "EDT" => TimeSpan.FromHours(-4),
                "CST" => TimeSpan.FromHours(-6), "CDT" => TimeSpan.FromHours(-5),
                "MST" => TimeSpan.FromHours(-7), "MDT" => TimeSpan.FromHours(-6),
                "PST" => TimeSpan.FromHours(-8), "PDT" => TimeSpan.FromHours(-7),
                _ when zone.Length == 5 && zone[0] is '+' or '-' && int.TryParse(zone[1..], out var hhmm) =>
                    (zone[0] == '-' ? -1 : 1) * new TimeSpan(hhmm / 100, hhmm % 100, 0),
                _ => null
            };
            var time = rfc.Groups["time"].Value;
            if (offset is not null && DateTime.TryParseExact($"{rfc.Groups["date"].Value} {(time.Length <= 5 ? time + ":00" : time)}",
                    "d MMM yyyy H:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
                return new DateTimeOffset(local, offset.Value);
        }
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : null;
    }

    // RSS puts the URL in <link>'s text; Atom in href, where rel="alternate" (or no rel) is the page.
    private static string? Link(XElement item)
    {
        var links = item.Elements().Where(e => e.Name.LocalName == "link").ToList();
        var url = links.Select(l => l.Value.Trim()).FirstOrDefault(v => v.Length > 0)
            ?? links.Where(l => (string?)l.Attribute("rel") is null or "alternate").Select(l => (string?)l.Attribute("href")).FirstOrDefault();
        return Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
    }

    private static XElement? Child(XElement item, params string[] names) =>
        names.Select(name => item.Elements().FirstOrDefault(e => e.Name.LocalName == name && e.Value.Trim().Length > 0))
            .FirstOrDefault(e => e is not null);

    [GeneratedRegex(@"^(?:[A-Za-z]{3},?\s*)?(?<date>\d{1,2}\s+[A-Za-z]{3}\s+\d{4})\s+(?<time>\d{1,2}:\d{2}(?::\d{2})?)\s*(?<zone>[A-Za-z]{1,3}|[+-]\d{4})?$")]
    private static partial Regex Rfc822();
}
