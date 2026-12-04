using System.Security.Cryptography;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.ThreatIntel;
using MimeKit;

namespace GwsBusinessSuite.Infrastructure.Services;

// Parses a message with MimeKit (already used for mail). Received headers are read newest first,
// as the message carries them, then listed oldest first so the path reads from sender to you.
public sealed partial class EmailAnalyzer : IEmailAnalyzer
{
    public const long MaxBytes = 25 * 1024 * 1024;

    public EmailAnalysis Analyze(Stream message)
    {
        var mime = MimeMessage.Load(message);
        var from = mime.From.Mailboxes.FirstOrDefault();
        var replyTo = mime.ReplyTo.Mailboxes.FirstOrDefault();
        var returnPath = mime.Headers[HeaderId.ReturnPath]?.Trim('<', '>', ' ');

        var hops = mime.Headers.Where(h => h.Id == HeaderId.Received).Select(h => ParseReceived(h.Value)).Reverse().ToList();
        var authentication = string.Join(";", mime.Headers.Where(h => h.Id == HeaderId.AuthenticationResults || h.Field.Equals("ARC-Authentication-Results", StringComparison.OrdinalIgnoreCase)).Select(h => h.Value));
        var spf = AuthResult(authentication, "spf") ?? ReceivedSpf(mime.Headers["Received-SPF"]);
        var dkim = AuthResult(authentication, "dkim");
        var dmarc = AuthResult(authentication, "dmarc");

        var body = string.Join("\n", new[] { mime.TextBody, mime.HtmlBody }.Where(b => b is not null));
        var links = LinkPattern().Matches(body).Select(m => System.Net.WebUtility.HtmlDecode(m.Value).TrimEnd('.', ',', ')', '"', '\'', '>'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();

        var attachments = new List<EmailAttachment>();
        foreach (var part in mime.Attachments.OfType<MimePart>())
        {
            using var buffer = new MemoryStream();
            part.Content?.DecodeTo(buffer);
            attachments.Add(new EmailAttachment(part.FileName ?? "unnamed", part.ContentType.MimeType, buffer.Length,
                Convert.ToHexString(SHA256.HashData(buffer.ToArray())).ToLowerInvariant()));
        }

        var headerText = string.Join("\n", mime.Headers.Select(h => h.Value));
        var indicators = ThreatIndicatorExtractor.Extract(headerText + "\n" + body);

        var warnings = new List<string>();
        string? Domain(string? address) => address?.Split('@').LastOrDefault()?.Trim('>', ' ').ToLowerInvariant();
        if (replyTo is not null && from is not null && !string.Equals(Domain(replyTo.Address), Domain(from.Address), StringComparison.OrdinalIgnoreCase))
            warnings.Add($"Replies go to {replyTo.Address}, not the sender's domain ({Domain(from.Address)}). A common phishing trick.");
        if (returnPath is not null && from is not null && !string.Equals(Domain(returnPath), Domain(from.Address), StringComparison.OrdinalIgnoreCase))
            warnings.Add($"The envelope sender ({returnPath}) is a different domain from the From address.");
        if (from is not null && from.Name is { Length: > 0 } displayName && displayName.Contains('@') && !displayName.Contains(from.Address, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"The display name shows an address ({displayName}) that isn't the real sender ({from.Address}).");
        foreach (var (check, result) in new[] { ("SPF", spf), ("DKIM", dkim), ("DMARC", dmarc) })
            if (result is "fail" or "softfail" or "permerror" or "none") warnings.Add($"{check}: {result}.");
        if (attachments.Any(a => RiskyAttachment().IsMatch(a.FileName)))
            warnings.Add("An attachment has a type often used for malware (script, macro document, shortcut, disk image or executable). Don't open it.");

        return new EmailAnalysis(from?.ToString(), replyTo?.ToString(), returnPath, mime.Subject,
            mime.Date == DateTimeOffset.MinValue ? null : mime.Date, mime.MessageId, hops, spf, dkim, dmarc, links, attachments, indicators, warnings);
    }

    internal static EmailHop ParseReceived(string value)
    {
        var from = FromPattern().Match(value) is { Success: true } f ? f.Groups[1].Value : null;
        var by = ByPattern().Match(value) is { Success: true } b ? b.Groups[1].Value : null;
        var address = AddressPattern().Match(value) is { Success: true } a ? a.Groups[1].Value : null;
        var semicolon = value.LastIndexOf(';');
        DateTimeOffset? at = semicolon >= 0 && MimeKit.Utils.DateUtils.TryParse(value[(semicolon + 1)..].Trim(), out var date) ? date : null;
        return new EmailHop(from, by, address, at);
    }

    internal static string? AuthResult(string authentication, string method) =>
        Regex.Match(authentication, $@"\b{method}\s*=\s*([a-z]+)", RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    private static string? ReceivedSpf(string? header) =>
        header is null ? null : Regex.Match(header, @"^\s*([a-z]+)", RegexOptions.IgnoreCase) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"\bfrom\s+([^\s;()]+)", RegexOptions.IgnoreCase)]
    private static partial Regex FromPattern();

    [GeneratedRegex(@"\bby\s+([^\s;()]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ByPattern();

    [GeneratedRegex(@"\[((?:\d{1,3}\.){3}\d{1,3}|[0-9a-f:]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"\.(?:exe|scr|js|jse|vbs|vbe|wsf|hta|bat|cmd|ps1|lnk|iso|img|vhd|msi|jar|docm|xlsm|pptm|one|html?)$", RegexOptions.IgnoreCase)]
    private static partial Regex RiskyAttachment();
}
