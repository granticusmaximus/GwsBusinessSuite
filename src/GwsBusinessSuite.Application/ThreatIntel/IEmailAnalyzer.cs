namespace GwsBusinessSuite.Application.ThreatIntel;

// The email analyzer (04-12-26, after OSINT Toolkit's): drop in a suspicious message (.eml) and see
// who really sent it, the servers it passed through, what SPF, DKIM and DMARC said, every link and
// attachment (hashed, never opened), the indicators in it, and plain warnings. Parsed on the server;
// nothing in the message is fetched or run.
public interface IEmailAnalyzer
{
    EmailAnalysis Analyze(Stream message);
}

public sealed record EmailAnalysis(
    string? From,
    string? ReplyTo,
    string? ReturnPath,
    string? Subject,
    DateTimeOffset? Date,
    string? MessageId,
    IReadOnlyList<EmailHop> Hops,
    string? Spf,
    string? Dkim,
    string? Dmarc,
    IReadOnlyList<string> Links,
    IReadOnlyList<EmailAttachment> Attachments,
    IReadOnlyList<ClassifiedIndicator> Indicators,
    IReadOnlyList<string> Warnings);

public sealed record EmailHop(string? From, string? By, string? Address, DateTimeOffset? At);

public sealed record EmailAttachment(string FileName, string ContentType, long Size, string Sha256);
