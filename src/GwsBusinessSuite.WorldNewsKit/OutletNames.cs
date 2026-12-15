namespace GwsBusinessSuite.WorldNewsKit;

// One name per outlet, whichever feed a report came through (07-11-26, when the US outlets' own
// feeds were added). Google News names some outlets by their site's title ("ABC News - Breaking
// News, Latest News and Videos") or a short form ("WSJ"), so their reports didn't group with the
// outlet's own feed in a story's coverage. It also tells apart two outlets that share a name.
public static class OutletNames
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ABC News - Breaking News, Latest News and Videos"] = "ABC News (US)",
        ["ABC News & Headlines – Australian Broadcasting Corporation"] = "ABC News (Australia)",
        ["WSJ"] = "The Wall Street Journal",
        ["Bloomberg.com"] = "Bloomberg",
        ["POLITICO"] = "Politico",
        ["PBS"] = "PBS News",
        ["PBS NewsHour"] = "PBS News",
        ["CSMonitor.com"] = "The Christian Science Monitor",
        ["africanews"] = "Africanews",
    };

    // State-run outlets: government agencies, ruling-party papers and state-controlled broadcasters,
    // the usual meaning of "state media". Public broadcasters with independent editors (BBC, NHK,
    // DW, ABC) aren't. Written as each outlet appears in the feeds, native spellings included.
    private static readonly HashSet<string> StateRun = new(StringComparer.OrdinalIgnoreCase)
    {
        // Russia
        "TASS", "RIA Novosti", "РИА Новости", "RT", "RT en Español", "Sputnik", "Sputnik Mundo",
        // China
        "Xinhua", "Xinhua News Agency", "新华网", "新华社", "People's Daily", "人民网", "人民日报", "CGTN", "CCTV",
        "央视新闻", "China Daily", "Global Times", "环球时报",
        // Iran, North Korea, Syria
        "IRNA", "Press TV", "KCNA", "SANA",
        // Turkey
        "Anadolu Agency", "Anadolu Ajansı", "TRT World", "TRT Haber",
        // Belarus, Venezuela, Cuba
        "BelTA", "teleSUR", "Prensa Latina", "Granma",
        // Vietnam: governed by the Ministry of Science and Technology (19-11-26)
        "VnExpress", "VnExpress International",
    };

    // State-run hosts: when a crawler discovers a page outside OutletFeeds, recognizing its
    // domain gives it its canonical outlet name, country, language, and state-media label.
    private static readonly Dictionary<string, HostClassification> StateMediaHostMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rt.com"] = new("RT", "Russia", "English", true),
        ["sputniknews.com"] = new("Sputnik", "Russia", "English", true),
        ["tass.com"] = new("TASS", "Russia", "English", true),
        ["tass.ru"] = new("TASS", "Russia", "Russian", true),
        ["ria.ru"] = new("RIA Novosti", "Russia", "Russian", true),
        ["xinhuanet.com"] = new("Xinhua", "China", "Chinese", true),
        ["news.cn"] = new("Xinhua", "China", "Chinese", true),
        ["cgtn.com"] = new("CGTN", "China", "English", true),
        ["globaltimes.cn"] = new("Global Times", "China", "English", true),
        ["chinadaily.com.cn"] = new("China Daily", "China", "English", true),
        ["people.com.cn"] = new("People's Daily", "China", "Chinese", true),
        ["presstv.ir"] = new("Press TV", "Iran", "English", true),
        ["irna.ir"] = new("IRNA", "Iran", "Persian", true),
        ["aa.com.tr"] = new("Anadolu Agency", "Turkey", "Turkish", true),
        ["trtworld.com"] = new("TRT World", "Turkey", "English", true),
        ["kcna.kp"] = new("KCNA", "North Korea", "Korean", true),
        ["vnexpress.net"] = new("VnExpress", "Vietnam", "Vietnamese", true),
        ["belta.by"] = new("BelTA", "Belarus", "Russian", true),
        ["telesurtv.net"] = new("teleSUR", "Venezuela", "Spanish", true),
        ["prensa-latina.cu"] = new("Prensa Latina", "Cuba", "Spanish", true),
        ["granma.cu"] = new("Granma", "Cuba", "Spanish", true),
        ["sana.sy"] = new("SANA", "Syria", "Arabic", true),
    };

    private static readonly Dictionary<string, (string Country, string? DefaultLanguage)> CountryByTld = new(StringComparer.OrdinalIgnoreCase)
    {
        ["uk"] = ("United Kingdom", "English"),
        ["au"] = ("Australia", "English"),
        ["ca"] = ("Canada", "English"),
        ["nz"] = ("New Zealand", "English"),
        ["ie"] = ("Ireland", "English"),
        ["us"] = ("United States", "English"),
        ["gov"] = ("United States", "English"),
        ["mil"] = ("United States", "English"),
        ["fr"] = ("France", "French"),
        ["de"] = ("Germany", "German"),
        ["at"] = ("Austria", "German"),
        ["ch"] = ("Switzerland", null),
        ["es"] = ("Spain", "Spanish"),
        ["mx"] = ("Mexico", "Spanish"),
        ["ar"] = ("Argentina", "Spanish"),
        ["co"] = ("Colombia", "Spanish"),
        ["cl"] = ("Chile", "Spanish"),
        ["it"] = ("Italy", "Italian"),
        ["pt"] = ("Portugal", "Portuguese"),
        ["br"] = ("Brazil", "Portuguese"),
        ["nl"] = ("Netherlands", "Dutch"),
        ["be"] = ("Belgium", null),
        ["se"] = ("Sweden", "Swedish"),
        ["no"] = ("Norway", "Norwegian"),
        ["dk"] = ("Denmark", "Danish"),
        ["fi"] = ("Finland", "Finnish"),
        ["pl"] = ("Poland", "Polish"),
        ["cz"] = ("Czechia", "Czech"),
        ["ro"] = ("Romania", "Romanian"),
        ["gr"] = ("Greece", "Greek"),
        ["tr"] = ("Turkey", "Turkish"),
        ["ua"] = ("Ukraine", "Ukrainian"),
        ["ru"] = ("Russia", "Russian"),
        ["il"] = ("Israel", "Hebrew"),
        ["sa"] = ("Saudi Arabia", "Arabic"),
        ["ae"] = ("United Arab Emirates", "Arabic"),
        ["eg"] = ("Egypt", "Arabic"),
        ["ir"] = ("Iran", "Persian"),
        ["in"] = ("India", "English"),
        ["pk"] = ("Pakistan", "English"),
        ["jp"] = ("Japan", "Japanese"),
        ["kr"] = ("South Korea", "Korean"),
        ["cn"] = ("China", "Chinese"),
        ["tw"] = ("Taiwan", "Chinese"),
        ["hk"] = ("Hong Kong", null),
        ["sg"] = ("Singapore", "English"),
        ["vn"] = ("Vietnam", "Vietnamese"),
        ["id"] = ("Indonesia", "Indonesian"),
        ["th"] = ("Thailand", "Thai"),
        ["ph"] = ("Philippines", "English"),
        ["za"] = ("South Africa", "English"),
        ["ng"] = ("Nigeria", "English"),
        ["ke"] = ("Kenya", "English"),
    };

    public sealed record HostClassification(string? CanonicalName, string? Country, string? Language, bool IsStateMedia);

    public static string Canonical(string outlet) =>
        Aliases.TryGetValue(outlet.Trim(), out var name) ? name : outlet;

    public static bool IsStateMedia(string? outlet)
    {
        if (string.IsNullOrWhiteSpace(outlet)) return false;
        var trimmed = outlet.Trim();
        if (StateRun.Contains(trimmed)) return true;
        return ClassifyHost(trimmed).IsStateMedia;
    }

    public static HostClassification ClassifyHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return new(null, null, null, false);
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.StartsWith("www.", StringComparison.Ordinal)) normalized = normalized[4..];

        foreach (var (domain, info) in StateMediaHostMap)
        {
            if (normalized.Equals(domain, StringComparison.Ordinal)
                || normalized.EndsWith("." + domain, StringComparison.Ordinal))
            {
                return info;
            }
        }

        var lastDot = normalized.LastIndexOf('.');
        if (lastDot > 0 && lastDot < normalized.Length - 1)
        {
            var tld = normalized[(lastDot + 1)..];
            if (CountryByTld.TryGetValue(tld, out var geo))
            {
                return new(null, geo.Country, geo.DefaultLanguage, false);
            }
        }

        return new(null, null, null, false);
    }

    // Best-effort language detection from a headline's Unicode script (and common Latin cues)
    // so crawled pages from unknown hosts still get an accurate language label.
    public static string? DetectLanguage(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        int cyrillic = 0, ukrainianMarks = 0, arabic = 0, persianMarks = 0, cjk = 0, kana = 0, hangul = 0,
            greek = 0, hebrew = 0, devanagari = 0, thai = 0, vietnameseMarks = 0, latin = 0;

        foreach (var ch in title)
        {
            if (ch is >= '\u0400' and <= '\u04FF')
            {
                cyrillic++;
                if (ch is 'і' or 'ї' or 'є' or 'ґ' or 'І' or 'Ї' or 'Є' or 'Ґ') ukrainianMarks++;
            }
            else if (ch is >= '\u0600' and <= '\u06FF')
            {
                arabic++;
                if (ch is 'پ' or 'چ' or 'ژ' or 'گ' or 'ی' or 'ک') persianMarks++;
            }
            else if (ch is >= '\u3040' and <= '\u30FF') kana++;
            else if (ch is >= '\uAC00' and <= '\uD7AF') hangul++;
            else if (ch is >= '\u4E00' and <= '\u9FFF') cjk++;
            else if (ch is >= '\u0370' and <= '\u03FF') greek++;
            else if (ch is >= '\u0590' and <= '\u05FF') hebrew++;
            else if (ch is >= '\u0900' and <= '\u097F') devanagari++;
            else if (ch is >= '\u0E00' and <= '\u0E7F') thai++;
            else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') latin++;
            else if (ch is 'ă' or 'â' or 'đ' or 'ê' or 'ô' or 'ơ' or 'ư' or 'Ă' or 'Â' or 'Đ' or 'Ê' or 'Ô' or 'Ơ' or 'Ư'
                || ch is >= '\u1EA0' and <= '\u1EF9')
            {
                vietnameseMarks++;
            }
        }

        if (kana >= 2) return "Japanese";
        if (hangul >= 2) return "Korean";
        if (cjk >= 2) return "Chinese";
        if (cyrillic >= 3) return ukrainianMarks > 0 ? "Ukrainian" : "Russian";
        if (arabic >= 3) return persianMarks > 0 ? "Persian" : "Arabic";
        if (greek >= 3) return "Greek";
        if (hebrew >= 3) return "Hebrew";
        if (devanagari >= 3) return "Hindi";
        if (thai >= 3) return "Thai";
        if (vietnameseMarks >= 2) return "Vietnamese";

        if (latin >= 6)
        {
            var words = title.ToLowerInvariant().Split([' ', '\t', ',', '.', ':', ';', '!', '?', '"', '\'', '(', ')', '-', '—', '–'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Any(w => w is "the" or "and" or "with" or "from" or "after" or "says" or "will" or "over" or "into" or "that")) return "English";
            if (words.Any(w => w is "los" or "las" or "del" or "para" or "por" or "con" or "una" or "sobre")) return "Spanish";
            if (words.Any(w => w is "les" or "des" or "pour" or "dans" or "avec" or "sur" or "une" or "aux")) return "French";
            if (words.Any(w => w is "der" or "die" or "das" or "und" or "mit" or "für" or "von" or "nach" or "über")) return "German";
            if (words.Any(w => w is "gli" or "della" or "delle" or "degli" or "nel" or "nella" or "anche")) return "Italian";
            if (words.Any(w => w is "dos" or "das" or "com" or "uma" or "pelo" or "pela" or "não")) return "Portuguese";
        }

        return null;
    }
}
