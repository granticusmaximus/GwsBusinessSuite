using System.Text.RegularExpressions;

namespace GwsBusinessSuite.Application.Intelligence;

// Phase C Autonomous People Intelligence Engine (18-12-26):
//   - Omni-Input Classifier (Name, Email, Phone, Username, Domain, ID, Location from one box)
//   - 12-Vector Parallel SearXNG Auto-Dorking + Local gemma4 Deep Page Reader & Structured Extractor
//   - Full Email Intelligence (Gravatar, OpenPGP, GitHub Commit Forensics, Timezone Rhythm, Permutator)
//   - 3-Wave Autonomous Snowball Pivot + Cross-Investigation Overlap Fusion
//   - Probabilistic Identity Clustering + Cross-Source Contradiction & Scrubbed-Page Auditor
//   - Maltego-Style Interactive Click-to-Transform Canvas + Overwatch 3D Projection
//   - PDF/DOCX Document Forensics + JPEG EXIF/GPS + Avatar Perceptual dHash + Local Vision AI
//   - Broker Opt-Out Re-Listing Radar + 1-Click IC Intelligence Dossier HTML Export.
public interface IPeopleAutonomousService
{
    Task<AutonomousInvestigationResult> InvestigateAsync(
        AutonomousInvestigationRequest request,
        string owner,
        Func<InvestigationProgressEvent, Task>? onProgress = null,
        CancellationToken cancellationToken = default);

    Task<CanvasTransformResult> RunCanvasTransformAsync(
        CanvasTransformRequest request,
        string owner,
        CancellationToken cancellationToken = default);

    Task<EmailIntelReport> InvestigateEmailAsync(
        string email,
        string? name,
        string? domain,
        string purpose,
        string owner,
        CancellationToken cancellationToken = default);

    Task<DocumentForensicsReport> AnalyzeDocumentForensicsAsync(
        string fileName,
        byte[] bytes,
        CancellationToken cancellationToken = default);

    Task<PhotoForensicsReport> AnalyzePhotoForensicsAsync(
        string fileName,
        byte[] bytes,
        bool runVisionAi,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<BrokerReappearanceAlert>> CheckBrokerReappearancesAsync(
        string owner,
        CancellationToken cancellationToken = default);
}

public sealed record OmniQueryParsed(
    string RawInput,
    string? PrimaryName,
    string? Identifier,
    IReadOnlyList<string> Emails,
    IReadOnlyList<string> Phones,
    IReadOnlyList<string> Usernames,
    IReadOnlyList<string> Domains,
    string? LocationHint);

public sealed record AutonomousInvestigationRequest(
    string OmniInput,
    string Purpose,
    string? Organisation = null,
    string? Country = null,
    string? Location = null,
    int? BornFrom = null,
    int? BornTo = null,
    bool DeepAutonomousMode = true,
    bool RunLocalAiPageReader = true,
    bool IncludeBrokerExposure = false,
    string? PermissiblePurpose = null);

public sealed record InvestigationProgressEvent(
    int Wave,
    string Stage,
    string Message,
    int ElapsedMs,
    DateTimeOffset At);

public sealed record DeepExtractedFact(
    string Category,
    string Claim,
    string SourceTitle,
    string SourceUrl,
    string ContentSha256,
    string DorkVector,
    bool ExtractedByAi);

public sealed record WaybackSnapshotView(
    string OriginalUrl,
    string ArchiveUrl,
    DateTimeOffset CapturedAt,
    int StatusCode,
    string MimeType);

public sealed record GitHubCommitForensics(
    string Username,
    IReadOnlyList<string> DiscoveredEmails,
    IReadOnlyList<string> CommitNames,
    IReadOnlyList<string> TopRepositories,
    string? EstimatedTimezoneWindow,
    IReadOnlyList<int> UtcHourHistogram);

public sealed record EmailPermutationHit(
    string Email,
    string Pattern,
    bool HasGravatar,
    bool HasOpenPgp,
    int WebMentions,
    string? GravatarUrl);

public sealed record EmailIntelReport(
    string TargetEmail,
    string Domain,
    bool? HasMxRecord,
    string? GravatarName,
    string? GravatarBio,
    string? GravatarUrl,
    string? GravatarAvatarUrl,
    string? GravatarAvatarDHash,
    IReadOnlyList<string> OpenPgpIdentities,
    GitHubCommitForensics? GitHubForensics,
    IReadOnlyList<string> BreachNames,
    IReadOnlyList<EmailPermutationHit> Permutations,
    IReadOnlyList<string> Notes,
    DateTimeOffset CheckedAt);

public sealed record AvatarMatchView(
    string PlatformA,
    string UrlA,
    string DHashA,
    string PlatformB,
    string UrlB,
    string DHashB,
    int HammingDistance,
    int SimilarityPercent);

public sealed record IdentityCluster(
    string ClusterId,
    string Label,
    int CohesionScore,
    string? PrimaryLocation,
    string? PrimaryOrganisation,
    int? BirthYear,
    IReadOnlyList<string> Sources,
    IReadOnlyList<Guid> EntityIds,
    IReadOnlyList<PersonRecord> Records,
    IReadOnlyList<string> Signals);

public sealed record InvestigationContradiction(
    string Kind,
    string Severity,
    string Title,
    string Detail,
    IReadOnlyList<string> Sources);

public sealed record CrossInvestigationOverlap(
    Guid ExistingEntityId,
    string ExistingName,
    string OverlapKind,
    string SharedValue,
    string Context,
    DateTimeOffset FirstSeenAt);

public sealed record CanvasNode(
    string Id,
    string Kind,
    string Label,
    string? Subtitle,
    string? Url,
    string? Source,
    string? ClusterId,
    double? Latitude = null,
    double? Longitude = null);

public sealed record CanvasEdge(
    string FromId,
    string ToId,
    string Relation,
    string Source);

public sealed record CanvasTransformRequest(
    string NodeId,
    string NodeKind,
    string NodeLabel,
    string TransformKind);

public sealed record CanvasTransformResult(
    IReadOnlyList<CanvasNode> AddedNodes,
    IReadOnlyList<CanvasEdge> AddedEdges,
    string Summary);

public sealed record UnifiedTimelineEntry(
    int Year,
    DateTimeOffset? ExactDate,
    string Category,
    string Text,
    string Source,
    string? Url);

public sealed record DocumentForensicsReport(
    string FileName,
    string FileType,
    long SizeBytes,
    string Sha256,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyList<EvidenceName> ExtractedNames,
    IReadOnlyList<string> ExtractedEmails,
    IReadOnlyList<string> ExtractedPhones,
    IReadOnlyList<string> ExtractedDomains,
    IReadOnlyList<string> ExtractedUrls);

public sealed record ReverseImagePivot(string Engine, string Label, string Url);

public sealed record PhotoForensicsReport(
    string FileName,
    long SizeBytes,
    string Sha256,
    string? PerceptualDHash,
    int? Width,
    int? Height,
    string? CameraMake,
    string? CameraModel,
    DateTimeOffset? CapturedAt,
    string? Software,
    double? Latitude,
    double? Longitude,
    string? VisionAiClues,
    IReadOnlyList<ReverseImagePivot> ReverseImagePivots,
    IReadOnlyList<string> Notes);

public sealed record BrokerReappearanceAlert(
    string SubjectName,
    string SiteName,
    string Domain,
    string ReappearedUrl,
    DateTimeOffset PreviouslyRemovedAt,
    string? OptOutUrl);

public sealed record AutonomousInvestigationResult(
    OmniQueryParsed ParsedInput,
    PeopleSearchResult? BaseSearch,
    IReadOnlyList<DeepExtractedFact> DeepFacts,
    EmailIntelReport? EmailIntel,
    IReadOnlyList<WaybackSnapshotView> WaybackSnapshots,
    IReadOnlyList<string> Subdomains,
    IReadOnlyList<AvatarMatchView> AvatarMatches,
    IReadOnlyList<IdentityCluster> Clusters,
    IReadOnlyList<InvestigationContradiction> Contradictions,
    IReadOnlyList<CrossInvestigationOverlap> CrossOverlaps,
    IReadOnlyList<CanvasNode> CanvasNodes,
    IReadOnlyList<CanvasEdge> CanvasEdges,
    IReadOnlyList<UnifiedTimelineEntry> LifeTimeline,
    IReadOnlyList<InvestigationProgressEvent> WaveLog,
    string ExecutiveBrief,
    string DossierHtml,
    DateTimeOffset CompletedAt);

public static partial class OmniQueryClassifier
{
    public static readonly IReadOnlyList<string> QuickPurposes =
    [
        "Due diligence on a prospective counterparty or corporate officer",
        "Self or family privacy exposure audit and broker opt-out review",
        "Security, fraud, or threat incident triage and attribution",
        "Public-figure and open-source background verification",
    ];

    public static OmniQueryParsed Classify(string? raw)
    {
        var input = (raw ?? string.Empty).Trim();
        if (input.Length == 0)
            return new(input, null, null, [], [], [], [], null);

        var id = PersonIdentifier.Parse(input);
        if (id is not null)
            return new(input, input, id.Key, [], [], [], [], null);

        var emails = EmailRx().Matches(input).Select(m => m.Value.Trim().ToLowerInvariant()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var withoutEmails = EmailRx().Replace(input, " ");

        var handles = HandleRx().Matches(withoutEmails).Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var withoutHandles = HandleRx().Replace(withoutEmails, " ");

        var domains = DomainRx().Matches(withoutHandles)
            .Select(m => m.Value.Trim().ToLowerInvariant().TrimEnd('.', ',', ';'))
            .Where(d => !d.Contains('@') && d.Contains('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var em in emails)
        {
            var at = em.IndexOf('@');
            if (at > 0 && at < em.Length - 1)
            {
                var dom = em[(at + 1)..];
                if (!FreeMailDomains.Contains(dom) && !domains.Contains(dom, StringComparer.OrdinalIgnoreCase))
                    domains.Add(dom);
            }
        }
        var withoutDomains = DomainRx().Replace(withoutHandles, " ");

        var phones = new List<string>();
        foreach (Match m in PhoneRx().Matches(withoutDomains))
        {
            var analyzed = PhoneNumberAnalyzer.Analyze(m.Value);
            if (analyzed is not null && !phones.Contains(analyzed.NormalizedE164, StringComparer.Ordinal))
                phones.Add(analyzed.NormalizedE164);
        }
        var residual = PhoneRx().Replace(withoutDomains, " ");
        residual = Regex.Replace(residual, @"[,;|]+", " ");
        residual = Regex.Replace(residual, @"\s+", " ").Trim();

        string? name = null;
        string? location = null;
        if (residual.Length >= 3)
        {
            // Check trailing "in <Location>" pattern: e.g. "Jane Doe in St. Louis"
            var inMatch = InLocationRx().Match(residual);
            if (inMatch.Success)
            {
                name = inMatch.Groups[1].Value.Trim();
                location = inMatch.Groups[2].Value.Trim();
            }
            else
            {
                name = residual;
            }
        }
        else if (emails.Count > 0)
        {
            // Derive a best-effort name hint from john.doe@company.com -> "John Doe"
            var local = emails[0].Split('@')[0];
            var parts = local.Split(['.', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts.All(p => p.Length >= 2 && p.All(char.IsLetter)))
                name = string.Join(' ', parts.Take(3).Select(p => char.ToUpperInvariant(p[0]) + p[1..].ToLowerInvariant()));
        }

        return new(input, string.IsNullOrWhiteSpace(name) ? null : name, null, emails, phones, handles, domains, location);
    }

    private static readonly HashSet<string> FreeMailDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "yahoo.com", "outlook.com", "hotmail.com", "icloud.com", "me.com",
        "proton.me", "protonmail.com", "aol.com", "live.com", "msn.com", "fastmail.com"
    };

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailRx();

    [GeneratedRegex(@"(?<!\w)@([A-Za-z0-9_.-]{2,40}(?:@[A-Za-z0-9.-]+\.[A-Za-z]{2,})?)")]
    private static partial Regex HandleRx();

    [GeneratedRegex(@"\b(?:https?://)?(?:www\.)?([a-zA-Z0-9-]{2,}\.(?:com|org|net|io|dev|co|gov|edu|uk|de|fr|ca|au|ai|app|me|xyz|info|biz))\b", RegexOptions.IgnoreCase)]
    private static partial Regex DomainRx();

    [GeneratedRegex(@"(?<!\w)(?:\+?\d{1,3}[\s.-]?)?(?:\(\d{2,4}\)|\d{2,4})[\s.-]?\d{3,4}[\s.-]?\d{3,4}(?!\w)")]
    private static partial Regex PhoneRx();

    [GeneratedRegex(@"^(.{3,80}?)\s+in\s+([A-Za-z0-9.\s,]{2,60})$", RegexOptions.IgnoreCase)]
    private static partial Regex InLocationRx();
}
