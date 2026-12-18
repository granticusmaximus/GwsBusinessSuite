using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Reverse Phone Intelligence (18-12-26): local E.164/NANP/UK structural decoding + SearXNG
// public & spam/complaint mention sweep + optional official BYO carrier APIs (Twilio Lookup v2,
// Abstract Phone Validation, Numverify). Never scrapes consumer broker HTML.
public sealed class PhoneIntelService(
    HttpClient http,
    IDbContextFactory<ApplicationDbContext> factory,
    IOptions<PeopleRecordsOptions> options,
    TimeProvider time,
    ILogger<PhoneIntelService> logger,
    IOllamaWebSearchService? web = null,
    IIntelLedger? ledger = null) : IPhoneIntelService
{
    private static readonly string[] ComplaintHosts =
    [
        "800notes.com", "whocallsme.com", "shouldianswer.com", "robokiller.com", "nomorobo.com",
        "scamcallfighters.com", "tellows.com", "tellows.co.uk", "who-called.co.uk", "callercomplaints.com",
        "bbb.org", "ftc.gov", "fcc.gov", "scamwarners.com", "reportacrime.org"
    ];

    public async Task<PhoneLookupResult> LookupAsync(PhoneLookupRequest request, string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var purpose = (request.Purpose ?? string.Empty).Trim();
        if (purpose.Length < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException($"Say why you're looking up this number (at least {PeopleSearchRequest.MinimumPurposeLength} characters).");
        if (!PeopleSafeguards.IsPermissiblePurpose(request.PermissiblePurpose))
            throw new ArgumentException("Select a permissible purpose for phone intelligence.");

        var analysis = PhoneNumberAnalyzer.Analyze(request.Phone)
            ?? throw new ArgumentException("Enter a valid 10-digit US/CA number, UK number (07.../020...), or international E.164 number (+CC...).");

        var now = time.GetUtcNow();
        var log = new IntelSearchLog
        {
            Kind = "phone",
            Query = $"Phone {analysis.MaskedDisplay} ({analysis.CountryCode} · {analysis.RegionOrState ?? analysis.LineClass})",
            Purpose = purpose.Length <= 500 ? purpose : purpose[..500],
            SubjectKey = "phone:" + analysis.NormalizedE164,
            PublicRole = false,
            Flag = PeopleSafeguards.PhoneBrokerFlag,
            ExtraReasons = $"Permissible purpose: {PeoplePermissiblePurposes.LabelOf(request.PermissiblePurpose)}",
            CreatedBy = owner,
            CreatedAt = now
        };
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            db.IntelSearchLogs.Add(log);
            await db.SaveChangesAsync(cancellationToken);
        }
        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.Search,
                $"Phone intelligence lookup: {analysis.MaskedDisplay} [{PeoplePermissiblePurposes.LabelOf(request.PermissiblePurpose)}]",
                JsonSerializer.Serialize(new { masked = analysis.MaskedDisplay, analysis.CountryCode, analysis.LineClass, purpose, request.PermissiblePurpose }),
                log.Id.ToString(), cancellationToken);
        }

        var mentionsTask = SearchPublicMentionsAsync(analysis, cancellationToken);
        var pasteTask = SearchPasteMentionsAsync(analysis, cancellationToken);
        var carrierTask = request.IncludeExternalCarrierApi
            ? QueryCarrierApiAsync(analysis, cancellationToken)
            : Task.FromResult<(PhoneCarrierInfo?, string?)>((null, null));

        await Task.WhenAll(mentionsTask, pasteTask, carrierTask);

        var (publicMentions, spamMentions) = mentionsTask.Result;
        var pasteMatches = pasteTask.Result;
        var (carrier, carrierNote) = carrierTask.Result;

        var pivots = PeopleOsintToolbox.BuildLaunches(
            new PeopleOsintQuery(Phone: analysis.NormalizedE164, Country: analysis.CountryCode))
            .Where(l => l.Tool.Inputs.HasFlag(OsintInputSupport.Phone))
            .ToList();

        return new PhoneLookupResult(analysis, publicMentions, spamMentions, pasteMatches, carrier, carrierNote, pivots, now);
    }

    private async Task<(IReadOnlyList<PhoneWebMention> Public, IReadOnlyList<PhoneWebMention> Spam)> SearchPublicMentionsAsync(
        PhoneAnalysis analysis, CancellationToken ct)
    {
        if (web is null || !web.IsConfigured) return ([], []);
        try
        {
            var topVariants = analysis.SearchVariants.Take(3).Select(v => $"\"{v}\"");
            var query = string.Join(" OR ", topVariants);
            var results = await web.SearchAsync(query, 15, ct);
            var publicHits = new List<PhoneWebMention>();
            var spamHits = new List<PhoneWebMention>();
            foreach (var r in results)
            {
                if (!Uri.TryCreate(r.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) continue;
                var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
                // Consumer broker sites are never scraped or ingested into public mentions; analysts open them via pivots.
                if (PeopleSearchService.IsBrokerSite(host)) continue;
                var title = Regex.Replace(r.Title ?? host, @"\s+", " ").Trim();
                var snippet = Regex.Replace(r.Content ?? string.Empty, @"\s+", " ").Trim();
                if (snippet.Length > 260) snippet = snippet[..260] + "…";
                var isComplaint = IsComplaintHost(host)
                    || Regex.IsMatch(title + " " + snippet, @"\b(scam|spam|robocall|telemarketer|fraud|spoof|phishing)\b", RegexOptions.IgnoreCase);
                var hit = new PhoneWebMention(title, uri.ToString(), host.ToLowerInvariant(), snippet, isComplaint);
                if (isComplaint) spamHits.Add(hit);
                else publicHits.Add(hit);
            }
            return (publicHits, spamHits);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogInformation(ex, "Phone intelligence: SearXNG mention lookup failed");
            return ([], []);
        }
    }

    private async Task<IReadOnlyList<string>> SearchPasteMentionsAsync(PhoneAnalysis analysis, CancellationToken ct)
    {
        if (web is null || !web.IsConfigured) return [];
        try
        {
            var primary = analysis.SearchVariants.FirstOrDefault() ?? analysis.NormalizedE164;
            var query = $"(site:pastebin.com OR site:gist.github.com OR site:ghostbin.co) \"{primary}\"";
            var results = await web.SearchAsync(query, 6, ct);
            return results
                .Where(r => Uri.TryCreate(r.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                .Select(r => $"{r.Title} — {r.Url}")
                .Take(6)
                .ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            return [];
        }
    }

    internal async Task<(PhoneCarrierInfo? Info, string? Note)> QueryCarrierApiAsync(PhoneAnalysis analysis, CancellationToken ct)
    {
        var cfg = options.Value;
        // 1. Official Twilio Lookup v2 (Line Type Intelligence + US CNAM Caller Name)
        if (!string.IsNullOrWhiteSpace(cfg.TwilioAccountSid) && !string.IsNullOrWhiteSpace(cfg.TwilioAuthToken))
        {
            try
            {
                var url = $"https://lookups.twilio.com/v2/PhoneNumbers/{Uri.EscapeDataString(analysis.NormalizedE164)}?Fields=line_type_intelligence,caller_name";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                var creds = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{cfg.TwilioAccountSid.Trim()}:{cfg.TwilioAuthToken.Trim()}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", creds);
                using var res = await http.SendAsync(req, ct);
                if (!res.IsSuccessStatusCode)
                    return (null, $"Twilio Lookup returned HTTP {(int)res.StatusCode}.");
                var body = await res.Content.ReadAsStringAsync(ct);
                return (ParseTwilioLookup(body), null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                logger.LogInformation(ex, "Phone intelligence: Twilio Lookup v2 failed");
                return (null, "Twilio Lookup v2 didn't respond just now.");
            }
        }

        // 2. Official AbstractAPI Phone Validation (free tier available)
        if (!string.IsNullOrWhiteSpace(cfg.AbstractPhoneApiKey))
        {
            try
            {
                var url = $"https://phonevalidation.abstractapi.com/v1/?api_key={Uri.EscapeDataString(cfg.AbstractPhoneApiKey.Trim())}&phone={Uri.EscapeDataString(analysis.NormalizedE164)}";
                using var res = await http.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode)
                    return (null, $"Abstract Phone API returned HTTP {(int)res.StatusCode}.");
                var body = await res.Content.ReadAsStringAsync(ct);
                return (ParseAbstractLookup(body), null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                logger.LogInformation(ex, "Phone intelligence: Abstract Phone API failed");
                return (null, "Abstract Phone API didn't respond just now.");
            }
        }

        // 3. Official Numverify API (free tier available)
        if (!string.IsNullOrWhiteSpace(cfg.NumverifyApiKey))
        {
            try
            {
                var url = $"https://apilayer.net/api/validate?access_key={Uri.EscapeDataString(cfg.NumverifyApiKey.Trim())}&number={Uri.EscapeDataString(analysis.NormalizedE164.TrimStart('+'))}";
                using var res = await http.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode)
                    return (null, $"Numverify returned HTTP {(int)res.StatusCode}.");
                var body = await res.Content.ReadAsStringAsync(ct);
                return (ParseNumverifyLookup(body), null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                logger.LogInformation(ex, "Phone intelligence: Numverify failed");
                return (null, "Numverify didn't respond just now.");
            }
        }

        return (null, "No carrier API key is configured. Add optional Twilio__AccountSid + Twilio__AuthToken, AbstractPhone__ApiKey, or Numverify__ApiKey in environment settings for carrier/VoIP/CNAM lookup.");
    }

    internal static PhoneCarrierInfo ParseTwilioLookup(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var valid = root.TryGetProperty("valid", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : (bool?)null;
        string? carrier = null;
        string? lineType = null;
        if (root.TryGetProperty("line_type_intelligence", out var lti) && lti.ValueKind == JsonValueKind.Object)
        {
            if (lti.TryGetProperty("carrier_name", out var cn) && cn.ValueKind == JsonValueKind.String) carrier = cn.GetString();
            if (lti.TryGetProperty("type", out var tp) && tp.ValueKind == JsonValueKind.String) lineType = tp.GetString();
        }
        string? callerName = null;
        if (root.TryGetProperty("caller_name", out var cnam) && cnam.ValueKind == JsonValueKind.Object
            && cnam.TryGetProperty("caller_name", out var nameVal) && nameVal.ValueKind == JsonValueKind.String)
            callerName = nameVal.GetString();
        var isVoip = lineType is not null && lineType.Contains("voip", StringComparison.OrdinalIgnoreCase);
        return new PhoneCarrierInfo("Twilio Lookup v2", carrier, lineType, callerName, isVoip, valid, null);
    }

    internal static PhoneCarrierInfo ParseAbstractLookup(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var valid = root.TryGetProperty("valid", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : (bool?)null;
        var carrier = root.TryGetProperty("carrier", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var lineType = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var isVoip = lineType is not null && lineType.Contains("voip", StringComparison.OrdinalIgnoreCase);
        return new PhoneCarrierInfo("Abstract Phone API", carrier, lineType, null, isVoip, valid, null);
    }

    internal static PhoneCarrierInfo ParseNumverifyLookup(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var valid = root.TryGetProperty("valid", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : (bool?)null;
        var carrier = root.TryGetProperty("carrier", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        var lineType = root.TryGetProperty("line_type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        var isVoip = lineType is not null && lineType.Contains("voip", StringComparison.OrdinalIgnoreCase);
        return new PhoneCarrierInfo("Numverify", carrier, lineType, null, isVoip, valid, null);
    }

    internal static bool IsComplaintHost(string host)
    {
        host = host.ToLowerInvariant().TrimEnd('.');
        return ComplaintHosts.Any(c => host == c || host.EndsWith("." + c, StringComparison.Ordinal));
    }
}
