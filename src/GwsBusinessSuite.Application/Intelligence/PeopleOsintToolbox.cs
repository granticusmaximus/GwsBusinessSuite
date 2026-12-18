using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Intelligence;

// Curated OSINT People-Search & Privacy Opt-Out Toolbox (18-12-26).
// Incorporates all 35 tools from The-Osint-Toolbox/People-Search-OSINT plus primary official
// government counterparts (DOJ NSOPW, UK Companies House) and all companion self-removal &
// privacy portals from The-Osint-Toolbox/Privacy-Opt-Out. Never scrapes broker sites: generates
// safe HTTPS analyst pivots and tracks per-broker exposure & removal status.
public static class PeopleOsintCategory
{
    public const string UsBrokers = "us_brokers";
    public const string PhoneDirectories = "phone_directories";
    public const string UkRecords = "uk_records";
    public const string ProfessionalEmail = "professional_email";
    public const string SocialFootprint = "social_footprint";
    public const string PublicRegistries = "public_registries";
    public const string Genealogy = "genealogy";
    public const string PrivacyTools = "privacy_tools";

    public static readonly IReadOnlyList<(string Key, string Label)> All =
    [
        (UsBrokers, "US Data Brokers"),
        (PhoneDirectories, "Phone Directories"),
        (UkRecords, "UK Registries & Property"),
        (ProfessionalEmail, "Professional & Email"),
        (SocialFootprint, "Social & Web Aggregators"),
        (PublicRegistries, "Fact-Check & Official Registries"),
        (Genealogy, "Genealogy & Obituaries"),
        (PrivacyTools, "Privacy & Data Removal"),
    ];

    public static string LabelOf(string key) => All.FirstOrDefault(x => x.Key == key).Label ?? key;
}

public static class PeopleOsintRegion
{
    public const string Us = "US";
    public const string Uk = "UK";
    public const string Global = "Global";
    public const string Mena = "MENA";
}

[Flags]
public enum OsintInputSupport
{
    None = 0,
    Name = 1 << 0,
    Phone = 1 << 1,
    Email = 1 << 2,
    Username = 1 << 3,
    Location = 1 << 4,
}

public sealed record PeopleOsintTool(
    string Id,
    string Name,
    string Domain,
    string Category,
    string Region,
    string Summary,
    string BaseUrl,
    OsintInputSupport Inputs,
    bool IsDataBroker,
    char DefaultReliability,
    string? NameUrlTemplate = null,
    string? PhoneUrlTemplate = null,
    string? EmailUrlTemplate = null,
    string? UsernameUrlTemplate = null,
    string? OptOutUrl = null,
    string? OptOutNotes = null,
    bool SupportsPrefilledUrl = false);

public sealed record PrivacyResourceLink(string Id, string Name, string Category, string Url, string Summary);

public sealed record PeopleOsintQuery(
    string? Name = null,
    string? Phone = null,
    string? Email = null,
    string? Username = null,
    string? Location = null,
    string? Country = null);

public sealed record PeopleOsintToolLaunch(
    PeopleOsintTool Tool,
    string LaunchUrl,
    bool IsPrefilled,
    string CopyText,
    bool IsIndexedInSearch = false,
    string? IndexedUrl = null,
    string? OptOutStatus = null);

public sealed record BrokerSighting(string SiteName, string Domain, string IndexedUrl, string Title, string? OptOutUrl);

public static class PeopleOsintToolbox
{
    // All 35 tools from The-Osint-Toolbox/People-Search-OSINT + 2 official government counterparts
    // (DOJ NSOPW & UK Companies House) so official A1 records always sit alongside aggregators.
    public static readonly IReadOnlyList<PeopleOsintTool> Tools =
    [
        // ---- US Data Brokers (14 from People-Search-OSINT) ----
        new("truepeoplesearch", "TruePeopleSearch", "truepeoplesearch.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US name, phone number, address, and email broker directory.",
            "https://www.truepeoplesearch.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Email | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.truepeoplesearch.com/results?name={name_encoded}",
            PhoneUrlTemplate: "https://www.truepeoplesearch.com/resultphone?phoneno={phone_digits}",
            EmailUrlTemplate: "https://www.truepeoplesearch.com/resultemail?email={email_encoded}",
            OptOutUrl: "https://www.truepeoplesearch.com/removal",
            OptOutNotes: "Online removal form; usually processes quickly.",
            SupportsPrefilledUrl: true),

        new("fastpeoplesearch", "FastPeopleSearch", "fastpeoplesearch.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "Find a US person by name, phone number, or street address.",
            "https://www.fastpeoplesearch.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.fastpeoplesearch.com/name/{name_slug}",
            PhoneUrlTemplate: "https://www.fastpeoplesearch.com/{phone_dashed}",
            OptOutUrl: "https://www.fastpeoplesearch.com/removal",
            OptOutNotes: "Self-service removal page (requires email verification).",
            SupportsPrefilledUrl: true),

        new("beenverified", "BeenVerified", "beenverified.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "People, vehicle, property, and contact info broker (freemium).",
            "https://www.beenverified.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Email | OsintInputSupport.Username,
            IsDataBroker: true, DefaultReliability: 'E',
            OptOutUrl: "https://www.beenverified.com/app/optout/search",
            OptOutNotes: "Opt-out search portal with email confirmation."),

        new("intelius", "Intelius", "intelius.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US data broker person search (PeopleConnect network).",
            "https://www.intelius.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.intelius.com/people-search/{name_slug}/",
            PhoneUrlTemplate: "https://www.intelius.com/reverse-phone-lookup/{phone_dashed}/",
            OptOutUrl: "https://suppression.peopleconnect.us/login",
            OptOutNotes: "PeopleConnect suppression portal covers Intelius, TruthFinder, InstantCheckmate, US Search, and ZabaSearch.",
            SupportsPrefilledUrl: true),

        new("truthfinder", "TruthFinder", "truthfinder.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "Social media, public records, civil judgments, and contact info (PeopleConnect).",
            "https://www.truthfinder.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Email,
            IsDataBroker: true, DefaultReliability: 'E',
            OptOutUrl: "https://suppression.peopleconnect.us/login",
            OptOutNotes: "Covered by the unified PeopleConnect suppression portal."),

        new("peoplefinders", "PeopleFinders", "peoplefinders.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US people search engine and public records data broker.",
            "https://www.peoplefinders.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Email | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.peoplefinders.com/people/{name_slug}",
            PhoneUrlTemplate: "https://www.peoplefinders.com/phone/{phone_dashed}",
            OptOutUrl: "https://www.peoplefinders.com/opt-out",
            OptOutNotes: "Direct self opt-out page.",
            SupportsPrefilledUrl: true),

        new("nuwber", "Nuwber", "nuwber.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US-oriented people search data broker.",
            "https://nuwber.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://nuwber.com/search?name={name_encoded}",
            PhoneUrlTemplate: "https://nuwber.com/search?phone={phone_digits}",
            OptOutUrl: "https://nuwber.com/removal/link",
            OptOutNotes: "Paste listing URL into Nuwber removal tool.",
            SupportsPrefilledUrl: true),

        new("thatsthem", "That's Them", "thatsthem.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US data broker indexing name, phone, email, address, and IP records.",
            "https://thatsthem.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Email | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://thatsthem.com/name/{name_slug}",
            PhoneUrlTemplate: "https://thatsthem.com/phone/{phone_dashed}",
            EmailUrlTemplate: "https://thatsthem.com/email/{email_encoded}",
            OptOutUrl: "https://thatsthem.com/optout",
            OptOutNotes: "Direct opt-out form.",
            SupportsPrefilledUrl: true),

        new("zabasearch", "ZabaSearch", "zabasearch.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US people search and public information search engine (Intelius network).",
            "https://www.zabasearch.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.zabasearch.com/people/{name_slug}/",
            PhoneUrlTemplate: "https://www.zabasearch.com/phone/{phone_digits}/",
            OptOutUrl: "https://www.intelius.com/optout",
            OptOutNotes: "Opt-out handled through Intelius / PeopleConnect.",
            SupportsPrefilledUrl: true),

        new("advancedbackgroundchecks", "Advanced Background Checks", "advancedbackgroundchecks.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US free people search resource covering names, phones, and addresses.",
            "https://www.advancedbackgroundchecks.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.advancedbackgroundchecks.com/names/{name_slug}",
            PhoneUrlTemplate: "https://www.advancedbackgroundchecks.com/{phone_dashed}",
            OptOutUrl: "https://www.advancedbackgroundchecks.com/removal",
            OptOutNotes: "Online opt-out request form.",
            SupportsPrefilledUrl: true),

        new("golookup", "GoLookup", "golookup.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "Find people online: phone numbers, addresses, emails, and social media.",
            "https://golookup.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Email,
            IsDataBroker: true, DefaultReliability: 'E',
            OptOutUrl: "https://golookup.com/support/contact-us",
            OptOutNotes: "Submit opt-out via support contact form."),

        new("idstrong", "IDStrong", "idstrong.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US-focused people search and public record lookup tool.",
            "https://www.idstrong.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone,
            IsDataBroker: true, DefaultReliability: 'E',
            OptOutUrl: "https://www.idstrong.com/opt-out/",
            OptOutNotes: "Online opt-out page."),

        new("namesandfacts", "Names And Facts", "namesandfacts.com", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "US-oriented people search website.",
            "https://www.namesandfacts.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E'),

        new("deepsearch", "DeepSearch", "deepsearch.tools", PeopleOsintCategory.UsBrokers, PeopleOsintRegion.Us,
            "Name-based people search with a free candidate-list preview and paid full reports.",
            "https://deepsearch.tools/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E'),

        // ---- Phone & Reverse-Phone Directories (4 from People-Search-OSINT) ----
        new("numlookup", "NumLookup", "numlookup.com", PeopleOsintCategory.PhoneDirectories, PeopleOsintRegion.Us,
            "Reverse phone and US people search lookup for carrier, contact, and social trails.",
            "https://www.numlookup.com/people-search",
            OsintInputSupport.Name | OsintInputSupport.Phone,
            IsDataBroker: true, DefaultReliability: 'D',
            PhoneUrlTemplate: "https://www.numlookup.com/phone-lookup/{phone_digits}",
            SupportsPrefilledUrl: true),

        new("spytox", "Spytox", "spytox.com", PeopleOsintCategory.PhoneDirectories, PeopleOsintRegion.Us,
            "People and reverse phone directory lookup.",
            "https://www.spytox.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.spytox.com/people/search?name={name_encoded}",
            PhoneUrlTemplate: "https://www.spytox.com/people/search?phone={phone_digits}",
            OptOutUrl: "https://www.spytox.com/opt_out",
            OptOutNotes: "Direct Spytox opt-out form.",
            SupportsPrefilledUrl: true),

        new("btphonebook", "BT Phonebook (UK Official)", "thephonebook.bt.com", PeopleOsintCategory.PhoneDirectories, PeopleOsintRegion.Uk,
            "Official UK listed landline and residential/business phone directory.",
            "https://thephonebook.bt.com/person/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'B',
            OptOutUrl: "https://www.bt.com/help/landline/calling-features-and-security/how-do-i-sign-up-to-ex-directory-services-",
            OptOutNotes: "Sign up for BT Ex-Directory status."),

        new("ukphonebook", "UK Phonebook", "ukphonebook.com", PeopleOsintCategory.PhoneDirectories, PeopleOsintRegion.Uk,
            "UK directory sourcing Companies House, Electoral Roll, and phone listings.",
            "https://www.ukphonebook.com/",
            OsintInputSupport.Name | OsintInputSupport.Phone | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'D',
            OptOutUrl: "https://www.ukphonebook.com/remove-me",
            OptOutNotes: "UK Phonebook direct self-removal page."),

        // ---- UK Registries, Electoral & Property (3 from People-Search-OSINT + Official Companies House) ----
        new("192com", "192.com", "192.com", PeopleOsintCategory.UkRecords, PeopleOsintRegion.Uk,
            "UK data broker combining Companies House directors, Electoral Roll, and directories.",
            "https://www.192.com/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'D',
            NameUrlTemplate: "https://www.192.com/atoz/people/{name_path}/",
            OptOutUrl: "https://www.192.com/c01/new-request/",
            OptOutNotes: "Submit UK C01 removal request to suppress listing.",
            SupportsPrefilledUrl: true),

        new("genesreunited", "Genes Reunited (UK Electoral Rolls)", "genesreunited.co.uk", PeopleOsintCategory.UkRecords, PeopleOsintRegion.Uk,
            "UK Electoral Rolls, historical census, and family records.",
            "https://www.genesreunited.co.uk/articles/world-records/full-list-of-united-kingdom-records/census-land-and-surveys/electoral-rolls",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'C',
            OptOutUrl: "https://www.genesreunited.co.uk/help/contact/support",
            OptOutNotes: "Contact support for living-person suppression."),

        new("reversepp", "ReversePP (UK Planning Permissions)", "search.reversepp.com", PeopleOsintCategory.UkRecords, PeopleOsintRegion.Uk,
            "UK planning permission data index for property and local-authority OSINT.",
            "https://search.reversepp.com/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'B',
            NameUrlTemplate: "https://search.reversepp.com/?q={name_encoded}",
            SupportsPrefilledUrl: true),

        new("ukcompanieshouse", "UK Companies House (Official)", "find-and-update.company-information.service.gov.uk", PeopleOsintCategory.UkRecords, PeopleOsintRegion.Uk,
            "Official UK government registry of company officers, PSCs, and disqualifications (A1).",
            "https://find-and-update.company-information.service.gov.uk/search/officers",
            OsintInputSupport.Name,
            IsDataBroker: false, DefaultReliability: 'A',
            NameUrlTemplate: "https://find-and-update.company-information.service.gov.uk/search/officers?q={name_encoded}",
            SupportsPrefilledUrl: true),

        // ---- Professional & Email Discovery (2 from People-Search-OSINT) ----
        new("contactout", "ContactOut", "contactout.com", PeopleOsintCategory.ProfessionalEmail, PeopleOsintRegion.Global,
            "Professional work email and phone finder across 300M+ business profiles.",
            "https://contactout.com/",
            OsintInputSupport.Name | OsintInputSupport.Email,
            IsDataBroker: true, DefaultReliability: 'D',
            OptOutUrl: "https://contactout.com/optout",
            OptOutNotes: "ContactOut direct opt-out page."),

        new("skymem", "Skymem", "skymem.info", PeopleOsintCategory.ProfessionalEmail, PeopleOsintRegion.Global,
            "Search publicly indexed email addresses for companies and professionals.",
            "https://www.skymem.info/",
            OsintInputSupport.Name | OsintInputSupport.Email,
            IsDataBroker: false, DefaultReliability: 'D',
            NameUrlTemplate: "https://www.skymem.info/srch?q={name_encoded}",
            EmailUrlTemplate: "https://www.skymem.info/srch?q={email_encoded}",
            SupportsPrefilledUrl: true),

        // ---- Social, Username & Web Footprint Aggregators (5 from People-Search-OSINT) ----
        new("lullar", "Lullar", "com.lullar.com", PeopleOsintCategory.SocialFootprint, PeopleOsintRegion.Global,
            "Free profile search by username, email, or name across 175+ social, dating, and forum sites.",
            "https://com.lullar.com/",
            OsintInputSupport.Name | OsintInputSupport.Email | OsintInputSupport.Username,
            IsDataBroker: false, DefaultReliability: 'D'),

        new("socialsearcher", "Social Searcher", "social-searcher.com", PeopleOsintCategory.SocialFootprint, PeopleOsintRegion.Global,
            "Real-time public social media mention search across major networks.",
            "https://www.social-searcher.com/",
            OsintInputSupport.Name | OsintInputSupport.Username,
            IsDataBroker: false, DefaultReliability: 'C',
            NameUrlTemplate: "https://www.social-searcher.com/social-buzz/?q5={name_encoded}",
            UsernameUrlTemplate: "https://www.social-searcher.com/social-buzz/?q5={username_encoded}",
            OptOutUrl: "https://www.social-searcher.com/support/",
            SupportsPrefilledUrl: true),

        new("peekyou", "PeekYou", "peekyou.com", PeopleOsintCategory.SocialFootprint, PeopleOsintRegion.Us,
            "People search engine indexing public web mentions and social handles.",
            "https://www.peekyou.com/",
            OsintInputSupport.Name | OsintInputSupport.Username,
            IsDataBroker: true, DefaultReliability: 'E',
            NameUrlTemplate: "https://www.peekyou.com/{name_underscore}",
            UsernameUrlTemplate: "https://www.peekyou.com/username={username_encoded}",
            OptOutUrl: "https://www.peekyou.com/about/contact/ccpa_optout/do_not_sell/",
            OptOutNotes: "CCPA / Do Not Sell opt-out form.",
            SupportsPrefilledUrl: true),

        new("webmii", "Webmii", "webmii.com", PeopleOsintCategory.SocialFootprint, PeopleOsintRegion.Global,
            "Public web presence and visibility score aggregator for a person.",
            "https://webmii.com/",
            OsintInputSupport.Name,
            IsDataBroker: false, DefaultReliability: 'D',
            NameUrlTemplate: "https://webmii.com/people?n=%22{name_encoded}%22",
            SupportsPrefilledUrl: true),

        new("foller", "Foller", "foller.me", PeopleOsintCategory.SocialFootprint, PeopleOsintRegion.Us,
            "US free people search engine finding social media profiles and public records.",
            "https://foller.me/",
            OsintInputSupport.Name | OsintInputSupport.Username,
            IsDataBroker: true, DefaultReliability: 'E',
            OptOutUrl: "https://foller.me/do-not-sell",
            OptOutNotes: "Foller Do Not Sell / opt-out request."),

        // ---- Public Registries, Fact-Checking & Regional Directories (3 from People-Search-OSINT + Official DOJ NSOPW) ----
        new("factcheckexplorer", "Google Fact Check Explorer", "toolbox.google.com", PeopleOsintCategory.PublicRegistries, PeopleOsintRegion.Global,
            "Search verified ClaimReview fact-checks about a person, claim, or topic.",
            "https://toolbox.google.com/factcheck/explorer",
            OsintInputSupport.Name,
            IsDataBroker: false, DefaultReliability: 'B',
            NameUrlTemplate: "https://toolbox.google.com/factcheck/explorer/search/{name_encoded};hl=en",
            SupportsPrefilledUrl: true),

        new("nsopw", "DOJ NSOPW (Official US Registry)", "nsopw.gov", PeopleOsintCategory.PublicRegistries, PeopleOsintRegion.Us,
            "Official US Department of Justice National Sex Offender Public Website (primary A1 source).",
            "https://www.nsopw.gov/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'A'),

        new("offendersearch", "OffenderSearch", "offendersearch.app", PeopleOsintCategory.PublicRegistries, PeopleOsintRegion.Us,
            "Unified US sex offender search across 58 state, DC, and territory registries with links to official records.",
            "https://offendersearch.app/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'B'),

        new("manhom", "Manhom (MENA Directory)", "manhom.com", PeopleOsintCategory.PublicRegistries, PeopleOsintRegion.Mena,
            "Structured database of Arab / MENA public figures and institutions.",
            "https://manhom.com/",
            OsintInputSupport.Name,
            IsDataBroker: false, DefaultReliability: 'C',
            NameUrlTemplate: "https://manhom.com/search/?q={name_encoded}",
            SupportsPrefilledUrl: true),

        // ---- Genealogy, Class Lists & Obituaries (4 from People-Search-OSINT) ----
        new("locatefamily", "LocateFamily", "locatefamily.com", PeopleOsintCategory.Genealogy, PeopleOsintRegion.Global,
            "International people directory indexing public contact listings.",
            "https://www.locatefamily.com/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: true, DefaultReliability: 'E',
            OptOutUrl: "https://www.locatefamily.com/removal2.html",
            OptOutNotes: "LocateFamily direct removal page."),

        new("familysearch", "FamilySearch", "familysearch.org", PeopleOsintCategory.Genealogy, PeopleOsintRegion.Global,
            "Global historical heritage, census, vital records, and genealogy database (free).",
            "https://www.familysearch.org/en/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'B',
            NameUrlTemplate: "https://www.familysearch.org/search/record/results?q.givenName={first_encoded}&q.surname={last_encoded}",
            OptOutUrl: "https://www.familysearch.org/en/help/helpcenter/article/can-i-request-to-remove-the-name-of-a-living-person-from-historical-records",
            OptOutNotes: "Guide for suppressing living-person historical entries.",
            SupportsPrefilledUrl: true),

        new("classmates", "Classmates", "classmates.com", PeopleOsintCategory.Genealogy, PeopleOsintRegion.Us,
            "Directory of US high schools, graduation years, and digitized yearbooks.",
            "https://www.classmates.com/",
            OsintInputSupport.Name | OsintInputSupport.Location,
            IsDataBroker: false, DefaultReliability: 'C',
            NameUrlTemplate: "https://www.classmates.com/siteui/search/results?q={name_encoded}&searchType=all",
            SupportsPrefilledUrl: true),

        new("finalnotes", "FinalNotes Obituary Research Guide", "finalnotes.page", PeopleOsintCategory.Genealogy, PeopleOsintRegion.Global,
            "Methodology guide for locating obituary records and preserving sourced trails.",
            "https://www.finalnotes.page/obituary-research-guide/",
            OsintInputSupport.Name,
            IsDataBroker: false, DefaultReliability: 'B'),
    ];

    // Companion privacy, self-removal, and data-erasure portals from The-Osint-Toolbox/Privacy-Opt-Out.
    public static readonly IReadOnlyList<PrivacyResourceLink> PrivacyResources =
    [
        new("google-results-about-you", "Google Results About You", "Search Engines", "https://support.google.com/websearch/answer/12719076",
            "Request removal of personal phone numbers, home addresses, and email addresses from Google Search."),
        new("peopleconnect-suppression", "PeopleConnect Unified Suppression", "Broker Networks", "https://suppression.peopleconnect.us/login",
            "Single suppression portal covering Intelius, TruthFinder, InstantCheckmate, ZabaSearch, and US Search."),
        new("truecaller-unlisting", "Truecaller Phone Unlisting", "Phone Directories", "https://www.truecaller.com/unlisting",
            "Unlist a personal phone number from Truecaller's crowdsourced caller ID directory."),
        new("acxiom-optout", "Acxiom Data Broker Opt-Out", "Broker Networks", "https://www.acxiom.com/optout/",
            "Opt out of one of the largest upstream commercial consumer data brokers."),
        new("recordwell-optout", "Recordwell Free Opt-Out", "Broker Networks", "https://recordwell.ai/opt-out",
            "Free removal request from Recordwell."),
        new("big-ass-optout-list", "Big-Ass Data Broker Opt-Out List", "Master Guides", "https://github.com/yaelwrites/Big-Ass-Data-Broker-Opt-Out-List",
            "Community-maintained A–Z opt-out instructions across hundreds of data brokers."),
        new("databrokerswatch", "Data Broker Watch", "Master Guides", "https://databrokerswatch.org/",
            "Directory tracking registered data brokers and opt-out procedures."),
        new("yourdigitalrights", "Your Digital Rights", "GDPR / CCPA", "https://yourdigitalrights.org/",
            "Generate formal GDPR / CCPA data deletion emails to companies and brokers."),
        new("justdeleteme", "Just Delete Me", "Account Erasure", "https://justdeleteme.xyz/",
            "A–Z directory of direct account deletion links ranked by difficulty."),
        new("justgetmydata", "Just Get My Data", "Data Access", "https://justgetmydata.com/",
            "Direct links to request a copy of personal data held by web services."),
        new("justwhatsthedata", "Just What's The Data", "Data Access", "https://justwhatsthedata.github.io/",
            "Transparency index showing what personal data major web services collect."),
        new("inteltechniques-links", "IntelTechniques Privacy Links", "Master Guides", "https://inteltechniques.com/links.html",
            "Michael Bazzell's privacy, removal workbook, and OSINT reference directory."),
        new("ffds-part1", "Firewalls Don't Stop Dragons — Recon (Part I)", "Removal Playbooks", "https://firewallsdontstopdragons.com/osint-reconnaissance/",
            "Step-by-step self-OSINT reconnaissance guide before starting data removal."),
        new("ffds-part2", "Firewalls Don't Stop Dragons — Remediation (Part II)", "Removal Playbooks", "https://firewallsdontstopdragons.com/osint-remediation/",
            "Practical remediation playbook for removing exposed personal records."),
        new("ffds-part3", "Firewalls Don't Stop Dragons — Final Steps (Part III)", "Removal Playbooks", "https://firewallsdontstopdragons.com/osint-final-steps/",
            "Ongoing hardening and alert setup after broker opt-outs."),
        new("mozilla-monitor", "Mozilla Monitor", "Monitoring", "https://monitor.mozilla.org/",
            "Free breach monitoring and opt-out guidance."),
    ];

    public static PeopleOsintTool? FindById(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : Tools.FirstOrDefault(t => string.Equals(t.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));

    public static PeopleOsintTool? MatchByHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var clean = host.Trim().ToLowerInvariant().TrimEnd('.');
        if (clean.StartsWith("www.", StringComparison.Ordinal)) clean = clean[4..];
        return Tools.FirstOrDefault(t => clean == t.Domain || clean.EndsWith("." + t.Domain, StringComparison.Ordinal));
    }

    public static IReadOnlyList<PeopleOsintToolLaunch> BuildLaunches(
        PeopleOsintQuery query,
        string? category = null,
        string? region = null,
        IReadOnlyDictionary<string, BrokerSighting>? sightings = null,
        IReadOnlyDictionary<string, string>? optOutStatuses = null)
    {
        var normalizedRegion = NormalizeRegion(region ?? query.Country);
        var filtered = Tools.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "all", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(t => string.Equals(t.Category, category, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(normalizedRegion) && !string.Equals(normalizedRegion, "all", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(t => string.Equals(t.Region, normalizedRegion, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.Region, PeopleOsintRegion.Global, StringComparison.OrdinalIgnoreCase));

        var launches = new List<PeopleOsintToolLaunch>();
        foreach (var tool in filtered)
        {
            var (url, prefilled, copyText) = BuildLaunchTarget(tool, query);
            BrokerSighting? sighting = null;
            sightings?.TryGetValue(tool.Domain, out sighting);
            string? status = null;
            optOutStatuses?.TryGetValue(tool.Domain, out status);
            launches.Add(new PeopleOsintToolLaunch(tool, url, prefilled, copyText, sighting is not null, sighting?.IndexedUrl, status));
        }

        // Put passive-indexed hits first so analysts immediately see live broker exposure, then prefilled, then name.
        return launches
            .OrderByDescending(l => l.IsIndexedInSearch)
            .ThenByDescending(l => l.IsPrefilled)
            .ThenBy(l => l.Tool.Category, StringComparer.Ordinal)
            .ThenBy(l => l.Tool.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static (string Url, bool Prefilled, string CopyText) BuildLaunchTarget(PeopleOsintTool tool, PeopleOsintQuery query)
    {
        var name = (query.Name ?? string.Empty).Trim();
        var phone = (query.Phone ?? string.Empty).Trim();
        var email = (query.Email ?? string.Empty).Trim();
        var username = (query.Username ?? string.Empty).Trim().TrimStart('@');
        var location = (query.Location ?? string.Empty).Trim();
        var phoneDigits = new string(phone.Where(char.IsDigit).ToArray());
        if (phoneDigits.Length == 11 && phoneDigits[0] == '1') phoneDigits = phoneDigits[1..];
        var phoneDashed = phoneDigits.Length == 10
            ? $"{phoneDigits[..3]}-{phoneDigits[3..6]}-{phoneDigits[6..]}"
            : phoneDigits;

        var copyText = !string.IsNullOrEmpty(phone) && tool.Inputs.HasFlag(OsintInputSupport.Phone) ? phone
            : !string.IsNullOrEmpty(email) && tool.Inputs.HasFlag(OsintInputSupport.Email) ? email
            : !string.IsNullOrEmpty(username) && tool.Inputs.HasFlag(OsintInputSupport.Username) ? username
            : !string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(name) ? $"{name} {location}"
            : name;

        string? template = null;
        if (!string.IsNullOrEmpty(phoneDigits) && !string.IsNullOrEmpty(tool.PhoneUrlTemplate))
            template = tool.PhoneUrlTemplate;
        else if (!string.IsNullOrEmpty(email) && !string.IsNullOrEmpty(tool.EmailUrlTemplate))
            template = tool.EmailUrlTemplate;
        else if (!string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(tool.UsernameUrlTemplate))
            template = tool.UsernameUrlTemplate;
        else if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(tool.NameUrlTemplate))
            template = tool.NameUrlTemplate;

        if (template is null) return (tool.BaseUrl, false, copyText);

        var words = Regex.Split(name, @"\s+").Where(w => w.Length > 0).ToArray();
        var first = words.Length > 0 ? words[0] : string.Empty;
        var last = words.Length > 1 ? words[^1] : string.Empty;
        var slug = Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');
        var underscore = Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        var pathParts = string.Join('/', words.Select(w => Uri.EscapeDataString(w.ToLowerInvariant())));

        var built = template
            .Replace("{name_encoded}", Uri.EscapeDataString(name), StringComparison.Ordinal)
            .Replace("{name_slug}", Uri.EscapeDataString(slug), StringComparison.Ordinal)
            .Replace("{name_underscore}", Uri.EscapeDataString(underscore), StringComparison.Ordinal)
            .Replace("{name_path}", pathParts, StringComparison.Ordinal)
            .Replace("{first_encoded}", Uri.EscapeDataString(first), StringComparison.Ordinal)
            .Replace("{last_encoded}", Uri.EscapeDataString(last), StringComparison.Ordinal)
            .Replace("{phone_digits}", Uri.EscapeDataString(phoneDigits), StringComparison.Ordinal)
            .Replace("{phone_dashed}", Uri.EscapeDataString(phoneDashed), StringComparison.Ordinal)
            .Replace("{email_encoded}", Uri.EscapeDataString(email), StringComparison.Ordinal)
            .Replace("{username_encoded}", Uri.EscapeDataString(username), StringComparison.Ordinal);

        return Uri.TryCreate(built, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? (uri.ToString(), true, copyText)
            : (tool.BaseUrl, false, copyText);
    }

    public static string? NormalizeRegion(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        return input.Trim().ToUpperInvariant() switch
        {
            "US" or "USA" or "UNITED STATES" or "UNITED STATES OF AMERICA" => PeopleOsintRegion.Us,
            "UK" or "GB" or "GBR" or "UNITED KINGDOM" or "GREAT BRITAIN" or "ENGLAND" or "SCOTLAND" or "WALES" => PeopleOsintRegion.Uk,
            "GLOBAL" or "INTL" or "INTERNATIONAL" => PeopleOsintRegion.Global,
            "MENA" or "AE" or "SA" or "EG" or "QA" or "KW" or "JO" or "LB" => PeopleOsintRegion.Mena,
            _ => null
        };
    }
}
