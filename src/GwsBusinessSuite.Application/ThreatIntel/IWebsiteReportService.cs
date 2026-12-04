namespace GwsBusinessSuite.Application.ThreatIntel;

// What a website is and how it's configured (04-12-26, OSINT expansion phase 2c): Mozilla's MDN
// HTTP Observatory grade, the redirect chain from http:// (each hop fetched without following),
// the security headers the final page sends, its technologies (the open webappanalyzer
// fingerprints), a Shodan-style favicon hash for finding the site's other servers, and whether it
// publishes security.txt. Run on demand for one domain; the page is fetched from the server.
public interface IWebsiteReportService
{
    Task<WebsiteReport> GetAsync(string host, CancellationToken cancellationToken = default);
}

public sealed record WebsiteReport(
    string Host,
    ObservatoryGrade? Observatory,
    IReadOnlyList<RedirectHop> Redirects,
    IReadOnlyList<SecurityHeaderCheck> SecurityHeaders,
    IReadOnlyList<DetectedTechnology> Technologies,
    int? FaviconHash,
    string? SecurityTxtUrl,
    IReadOnlyList<string> Errors);

public sealed record ObservatoryGrade(string Grade, int Score, int TestsPassed, int TestsFailed, string DetailsUrl);

public sealed record RedirectHop(string Url, int StatusCode);

public sealed record SecurityHeaderCheck(string Header, bool Present, string? Value);

public sealed record DetectedTechnology(string Name, string? Version, IReadOnlyList<string> Categories);
