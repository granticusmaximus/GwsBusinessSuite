using GwsBusinessSuite.Application.ThreatIntel;

namespace GwsBusinessSuite.Application.Intelligence;

// Reverse Phone Intelligence (18-12-26): local E.164 / US NANP / UK numbering analysis + open
// SearXNG public/scam mention sweep + paste exposure check + optional BYO official telecom API
// (Twilio Lookup v2 / Abstract / Numverify). Never scrapes consumer phone broker HTML.
public interface IPhoneIntelService
{
    Task<PhoneLookupResult> LookupAsync(PhoneLookupRequest request, string owner, CancellationToken cancellationToken = default);
}

public sealed record PhoneLookupRequest(
    string Phone,
    string Purpose,
    string PermissiblePurpose,
    bool IncludeExternalCarrierApi = false);

public sealed record PhoneAnalysis(
    string RawInput,
    string NormalizedE164,
    string DisplayFormatted,
    string MaskedDisplay,
    string CountryCode,
    string CountryName,
    string? RegionOrState,
    string LineClass,
    bool IsTollFree,
    bool IsPossibleVoipOrNonGeographic,
    IReadOnlyList<string> SearchVariants);

public sealed record PhoneWebMention(string Title, string Url, string Host, string Snippet, bool IsComplaintOrSpamSite);

public sealed record PhoneCarrierInfo(
    string Provider,
    string? CarrierName,
    string? LineType,
    string? CallerName,
    bool? IsVoip,
    bool? IsValid,
    int? FraudScore);

public sealed record PhoneLookupResult(
    PhoneAnalysis Analysis,
    IReadOnlyList<PhoneWebMention> PublicMentions,
    IReadOnlyList<PhoneWebMention> SpamMentions,
    IReadOnlyList<string> PasteMatches,
    PhoneCarrierInfo? Carrier,
    string? CarrierNote,
    IReadOnlyList<PeopleOsintToolLaunch> DirectoryPivots,
    DateTimeOffset LookedUpAt);

public static class PhoneNumberAnalyzer
{
    // Local, zero-network structural parser for US/Canada NANP, UK, and international E.164 numbers.
    public static PhoneAnalysis? Analyze(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Any(c => char.IsLetter(c) || c == '@')) return null;
        if (trimmed.Any(c => !(char.IsDigit(c) || c is '+' or ' ' or '-' or '.' or '(' or ')'))) return null;

        var digits = new string(trimmed.Where(char.IsDigit).ToArray());
        if (digits.Length < 8 || digits.Length > 15) return null;

        // Normalize UK domestic format (07xxx / 020xxx / 01xxx / 03xxx -> +44...).
        string e164;
        if (!trimmed.StartsWith('+') && digits.Length is 10 or 11 && digits[0] == '0')
            e164 = "+44" + digits[1..];
        else
            e164 = PhoneNumbers.Normalize(trimmed) ?? (trimmed.StartsWith('+') ? "+" + digits : "+" + digits);

        var e164Digits = e164.TrimStart('+');

        // US / Canada NANP (+1 + 10 digits)
        if (e164Digits.Length == 11 && e164Digits[0] == '1')
        {
            var national = e164Digits[1..];
            var area = national[..3];
            var formatted = $"+1 ({area}) {national[3..6]}-{national[6..]}";
            var tollFree = TollFreeNanp.Contains(area);
            var premium = area is "900" or "976";
            var region = tollFree ? "North America Toll-Free"
                : premium ? "North America Premium Rate"
                : NanpAreaCodes.TryGetValue(area, out var st) ? st : "North America (NANP)";
            var countryCode = CanadaAreaCodes.Contains(area) ? "CA" : "US";
            var countryName = countryCode == "CA" ? "Canada" : "United States";
            var lineClass = tollFree ? "Toll-Free"
                : premium ? "Premium Rate"
                : "NANP Geographic / Mobile";
            var variants = PhoneNumbers.WrittenForms(e164).Concat([e164, formatted]).Distinct(StringComparer.Ordinal).ToList();
            return new PhoneAnalysis(trimmed, e164, formatted, PeopleSafeguards.MaskPhone(e164), countryCode, countryName, region,
                lineClass, tollFree, tollFree || premium, variants);
        }

        // UK (+44)
        if (e164Digits.StartsWith("44", StringComparison.Ordinal) && e164Digits.Length is 11 or 12)
        {
            var national = e164Digits[2..];
            var domestic = "0" + national;
            var isMobile = national.StartsWith('7');
            var isLondon = national.StartsWith("20", StringComparison.Ordinal);
            var isNonGeo = national.StartsWith('3') || national.StartsWith('8');
            var isTollFree = national.StartsWith("800", StringComparison.Ordinal) || national.StartsWith("808", StringComparison.Ordinal);
            var lineClass = isTollFree ? "UK Freephone"
                : isMobile ? "UK Mobile"
                : isNonGeo ? "UK Non-Geographic / VoIP"
                : "UK Geographic Landline";
            var region = isLondon ? "London" : isMobile ? "UK Mobile Network" : "United Kingdom";
            var formatted = isMobile && national.Length == 10
                ? $"+44 {national[..4]} {national[4..]}"
                : $"+44 {national[..3]} {national[3..]}";
            var variants = new[] { e164, formatted, domestic, $"{domestic[..5]} {domestic[5..]}" }.Distinct(StringComparer.Ordinal).ToList();
            return new PhoneAnalysis(trimmed, e164, formatted, PeopleSafeguards.MaskPhone(e164), "GB", "United Kingdom", region,
                lineClass, isTollFree, isNonGeo, variants);
        }

        // International ITU calling-code lookup
        var (iso, country) = MatchCountryCode(e164Digits);
        return new PhoneAnalysis(trimmed, e164, e164, PeopleSafeguards.MaskPhone(e164), iso, country, null,
            "International", false, false, [e164, e164Digits]);
    }

    private static (string Iso, string Name) MatchCountryCode(string digits)
    {
        foreach (var len in new[] { 3, 2, 1 })
        {
            if (digits.Length > len && ItuCodes.TryGetValue(digits[..len], out var found))
                return found;
        }
        return ("INTL", "International");
    }

    private static readonly HashSet<string> TollFreeNanp = new(StringComparer.Ordinal)
    {
        "800", "833", "844", "855", "866", "877", "888"
    };

    private static readonly HashSet<string> CanadaAreaCodes = new(StringComparer.Ordinal)
    {
        "204", "226", "236", "249", "250", "289", "306", "343", "365", "403", "416", "418", "431", "437", "438",
        "450", "506", "514", "519", "548", "579", "581", "587", "604", "613", "639", "647", "672", "705", "709",
        "778", "780", "782", "807", "819", "825", "867", "873", "902", "905"
    };

    private static readonly Dictionary<string, (string Iso, string Name)> ItuCodes = new(StringComparer.Ordinal)
    {
        ["31"] = ("NL", "Netherlands"), ["32"] = ("BE", "Belgium"), ["33"] = ("FR", "France"),
        ["34"] = ("ES", "Spain"), ["39"] = ("IT", "Italy"), ["41"] = ("CH", "Switzerland"),
        ["43"] = ("AT", "Austria"), ["45"] = ("DK", "Denmark"), ["46"] = ("SE", "Sweden"),
        ["47"] = ("NO", "Norway"), ["48"] = ("PL", "Poland"), ["49"] = ("DE", "Germany"),
        ["52"] = ("MX", "Mexico"), ["55"] = ("BR", "Brazil"), ["61"] = ("AU", "Australia"),
        ["64"] = ("NZ", "New Zealand"), ["65"] = ("SG", "Singapore"), ["81"] = ("JP", "Japan"),
        ["82"] = ("KR", "South Korea"), ["86"] = ("CN", "China"), ["91"] = ("IN", "India"),
        ["353"] = ("IE", "Ireland"), ["358"] = ("FI", "Finland"), ["380"] = ("UA", "Ukraine"),
        ["971"] = ("AE", "United Arab Emirates"), ["972"] = ("IL", "Israel"),
    };

    // Major US & Canadian NANP area codes mapped to state/province for instant local triage.
    private static readonly Dictionary<string, string> NanpAreaCodes = new(StringComparer.Ordinal)
    {
        ["201"] = "New Jersey", ["202"] = "District of Columbia", ["203"] = "Connecticut", ["205"] = "Alabama",
        ["206"] = "Washington", ["207"] = "Maine", ["208"] = "Idaho", ["209"] = "California",
        ["210"] = "Texas", ["212"] = "New York", ["213"] = "California", ["214"] = "Texas",
        ["215"] = "Pennsylvania", ["216"] = "Ohio", ["217"] = "Illinois", ["218"] = "Minnesota",
        ["219"] = "Indiana", ["224"] = "Illinois", ["225"] = "Louisiana", ["228"] = "Mississippi",
        ["229"] = "Georgia", ["231"] = "Michigan", ["234"] = "Ohio", ["239"] = "Florida",
        ["240"] = "Maryland", ["248"] = "Michigan", ["251"] = "Alabama", ["252"] = "North Carolina",
        ["253"] = "Washington", ["254"] = "Texas", ["256"] = "Alabama", ["260"] = "Indiana",
        ["262"] = "Wisconsin", ["267"] = "Pennsylvania", ["269"] = "Michigan", ["270"] = "Kentucky",
        ["272"] = "Pennsylvania", ["276"] = "Virginia", ["281"] = "Texas",
        ["301"] = "Maryland", ["302"] = "Delaware", ["303"] = "Colorado", ["304"] = "West Virginia",
        ["305"] = "Florida", ["307"] = "Wyoming", ["308"] = "Nebraska", ["309"] = "Illinois",
        ["310"] = "California", ["312"] = "Illinois", ["313"] = "Michigan", ["314"] = "Missouri",
        ["315"] = "New York", ["316"] = "Kansas", ["317"] = "Indiana", ["318"] = "Louisiana",
        ["319"] = "Iowa", ["320"] = "Minnesota", ["321"] = "Florida", ["323"] = "California",
        ["325"] = "Texas", ["330"] = "Ohio", ["331"] = "Illinois", ["332"] = "New York",
        ["334"] = "Alabama", ["336"] = "North Carolina", ["337"] = "Louisiana", ["339"] = "Massachusetts",
        ["346"] = "Texas", ["347"] = "New York", ["351"] = "Massachusetts", ["352"] = "Florida",
        ["360"] = "Washington", ["361"] = "Texas", ["380"] = "Ohio", ["385"] = "Utah", ["386"] = "Florida",
        ["401"] = "Rhode Island", ["402"] = "Nebraska", ["404"] = "Georgia", ["405"] = "Oklahoma",
        ["406"] = "Montana", ["407"] = "Florida", ["408"] = "California", ["409"] = "Texas",
        ["410"] = "Maryland", ["412"] = "Pennsylvania", ["413"] = "Massachusetts", ["414"] = "Wisconsin",
        ["415"] = "California", ["416"] = "Ontario", ["417"] = "Missouri", ["419"] = "Ohio",
        ["423"] = "Tennessee", ["424"] = "California", ["425"] = "Washington", ["430"] = "Texas",
        ["432"] = "Texas", ["434"] = "Virginia", ["435"] = "Utah", ["440"] = "Ohio", ["442"] = "California",
        ["443"] = "Maryland", ["469"] = "Texas", ["470"] = "Georgia", ["475"] = "Connecticut",
        ["478"] = "Georgia", ["479"] = "Arkansas", ["480"] = "Arizona", ["484"] = "Pennsylvania",
        ["501"] = "Arkansas", ["502"] = "Kentucky", ["503"] = "Oregon", ["504"] = "Louisiana",
        ["505"] = "New Mexico", ["507"] = "Minnesota", ["508"] = "Massachusetts", ["509"] = "Washington",
        ["510"] = "California", ["512"] = "Texas", ["513"] = "Ohio", ["514"] = "Quebec",
        ["515"] = "Iowa", ["516"] = "New York", ["517"] = "Michigan", ["518"] = "New York",
        ["520"] = "Arizona", ["530"] = "California", ["531"] = "Nebraska", ["539"] = "Oklahoma",
        ["540"] = "Virginia", ["541"] = "Oregon", ["551"] = "New Jersey", ["559"] = "California",
        ["561"] = "Florida", ["562"] = "California", ["563"] = "Iowa", ["567"] = "Ohio",
        ["570"] = "Pennsylvania", ["571"] = "Virginia", ["573"] = "Missouri", ["574"] = "Indiana",
        ["575"] = "New Mexico", ["580"] = "Oklahoma", ["585"] = "New York", ["586"] = "Michigan",
        ["601"] = "Mississippi", ["602"] = "Arizona", ["603"] = "New Hampshire", ["604"] = "British Columbia",
        ["605"] = "South Dakota", ["606"] = "Kentucky", ["607"] = "New York", ["608"] = "Wisconsin",
        ["609"] = "New Jersey", ["610"] = "Pennsylvania", ["612"] = "Minnesota", ["614"] = "Ohio",
        ["615"] = "Tennessee", ["616"] = "Michigan", ["617"] = "Massachusetts", ["618"] = "Illinois",
        ["619"] = "California", ["620"] = "Kansas", ["623"] = "Arizona", ["626"] = "California",
        ["628"] = "California", ["629"] = "Tennessee", ["630"] = "Illinois", ["631"] = "New York",
        ["636"] = "Missouri", ["641"] = "Iowa", ["646"] = "New York", ["647"] = "Ontario",
        ["650"] = "California", ["651"] = "Minnesota", ["657"] = "California", ["660"] = "Missouri",
        ["661"] = "California", ["662"] = "Mississippi", ["667"] = "Maryland", ["669"] = "California",
        ["678"] = "Georgia", ["681"] = "West Virginia", ["682"] = "Texas",
        ["701"] = "North Dakota", ["702"] = "Nevada", ["703"] = "Virginia", ["704"] = "North Carolina",
        ["706"] = "Georgia", ["707"] = "California", ["708"] = "Illinois", ["712"] = "Iowa",
        ["713"] = "Texas", ["714"] = "California", ["715"] = "Wisconsin", ["716"] = "New York",
        ["717"] = "Pennsylvania", ["718"] = "New York", ["719"] = "Colorado", ["720"] = "Colorado",
        ["724"] = "Pennsylvania", ["725"] = "Nevada", ["727"] = "Florida", ["731"] = "Tennessee",
        ["732"] = "New Jersey", ["734"] = "Michigan", ["737"] = "Texas", ["740"] = "Ohio",
        ["747"] = "California", ["754"] = "Florida", ["757"] = "Virginia", ["760"] = "California",
        ["762"] = "Georgia", ["763"] = "Minnesota", ["765"] = "Indiana", ["769"] = "Mississippi",
        ["770"] = "Georgia", ["772"] = "Florida", ["773"] = "Illinois", ["774"] = "Massachusetts",
        ["775"] = "Nevada", ["779"] = "Illinois", ["781"] = "Massachusetts", ["785"] = "Kansas",
        ["786"] = "Florida", ["787"] = "Puerto Rico",
        ["801"] = "Utah", ["802"] = "Vermont", ["803"] = "South Carolina", ["804"] = "Virginia",
        ["805"] = "California", ["806"] = "Texas", ["808"] = "Hawaii", ["810"] = "Michigan",
        ["812"] = "Indiana", ["813"] = "Florida", ["814"] = "Pennsylvania", ["815"] = "Illinois",
        ["816"] = "Missouri", ["817"] = "Texas", ["818"] = "California", ["828"] = "North Carolina",
        ["830"] = "Texas", ["831"] = "California", ["832"] = "Texas", ["843"] = "South Carolina",
        ["845"] = "New York", ["847"] = "Illinois", ["848"] = "New Jersey", ["850"] = "Florida",
        ["854"] = "South Carolina", ["856"] = "New Jersey", ["857"] = "Massachusetts", ["858"] = "California",
        ["859"] = "Kentucky", ["860"] = "Connecticut", ["862"] = "New Jersey", ["863"] = "Florida",
        ["864"] = "South Carolina", ["865"] = "Tennessee", ["870"] = "Arkansas", ["872"] = "Illinois",
        ["878"] = "Pennsylvania",
        ["901"] = "Tennessee", ["903"] = "Texas", ["904"] = "Florida", ["906"] = "Michigan",
        ["907"] = "Alaska", ["908"] = "New Jersey", ["909"] = "California", ["910"] = "North Carolina",
        ["912"] = "Georgia", ["913"] = "Kansas", ["914"] = "New York", ["915"] = "Texas",
        ["916"] = "California", ["917"] = "New York", ["918"] = "Oklahoma", ["919"] = "North Carolina",
        ["920"] = "Wisconsin", ["925"] = "California", ["928"] = "Arizona", ["929"] = "New York",
        ["931"] = "Tennessee", ["936"] = "Texas", ["937"] = "Ohio", ["938"] = "Alabama",
        ["939"] = "Puerto Rico", ["940"] = "Texas", ["941"] = "Florida", ["947"] = "Michigan",
        ["949"] = "California", ["951"] = "California", ["952"] = "Minnesota", ["954"] = "Florida",
        ["956"] = "Texas", ["959"] = "Connecticut", ["970"] = "Colorado", ["971"] = "Oregon",
        ["972"] = "Texas", ["973"] = "New Jersey", ["978"] = "Massachusetts", ["979"] = "Texas",
        ["980"] = "North Carolina", ["984"] = "North Carolina", ["985"] = "Louisiana", ["989"] = "Michigan",
    };
}
