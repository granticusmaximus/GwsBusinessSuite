using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.ContentStudio;
using GwsBusinessSuite.Application.Intelligence;
using GwsBusinessSuite.Application.ThreatIntel;
using GwsBusinessSuite.Domain.Entities;
using GwsBusinessSuite.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GwsBusinessSuite.Infrastructure.Services.Intelligence;

// Phase C Autonomous People Intelligence Engine (18-12-26):
//   - 3-Wave Autonomous Snowball Investigation with live streaming progress callbacks
//   - 12-Vector Parallel SearXNG Auto-Dorking + Local gemma4 Deep Page Reader & Structured Fact Extractor
//   - Full Email Intelligence (Gravatar + dHash + OpenPGP + GitHub Commit Forensics + UTC Timezone + Permutator)
//   - Wayback Machine CDX + crt.sh Certificate Transparency + SkiaSharp Avatar Perceptual Hashing
//   - Cross-Investigation Overlap Fusion + Fellegi-Sunter Identity Clustering + Contradiction Auditor
//   - Maltego-Style Click-to-Transform Canvas + PDF/DOCX & Photo EXIF/Vision AI + Broker Re-Listing Radar.
public sealed partial class PeopleAutonomousService(
    HttpClient http,
    IPeopleSearchService peopleSearch,
    IUsernamePresenceService usernames,
    ISanctionsService sanctions,
    IDbContextFactory<ApplicationDbContext> factory,
    TimeProvider time,
    IOptions<ContentStudioOptions> studioOptions,
    ILogger<PeopleAutonomousService> logger,
    IOllamaWebSearchService? web = null,
    IOllamaService? ollama = null,
    IFederalAwardsService? federalAwards = null,
    IDnsRecordLookup? dns = null,
    IIntelLedger? ledger = null) : IPeopleAutonomousService
{
    private const int MaxDeepReadPages = 6;
    private const int MaxPageChars = 5500;
    private string ActiveModel => string.IsNullOrWhiteSpace(studioOptions.Value.Model) ? ContentStudioOptions.DefaultModel : studioOptions.Value.Model.Trim();

    public async Task<AutonomousInvestigationResult> InvestigateAsync(
        AutonomousInvestigationRequest request,
        string owner,
        Func<InvestigationProgressEvent, Task>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var sw = Stopwatch.StartNew();
        var waveLog = new List<InvestigationProgressEvent>();

        async Task Emit(int wave, string stage, string msg)
        {
            var ev = new InvestigationProgressEvent(wave, stage, msg, (int)sw.ElapsedMilliseconds, time.GetUtcNow());
            waveLog.Add(ev);
            if (onProgress is not null)
            {
                try { await onProgress(ev); }
                catch { /* UI circuit may disconnect mid-stream */ }
            }
        }

        var parsed = OmniQueryClassifier.Classify(request.OmniInput);
        var purpose = (request.Purpose ?? string.Empty).Trim();
        if (purpose.Length < PeopleSearchRequest.MinimumPurposeLength)
            throw new ArgumentException($"Enter a search purpose of at least {PeopleSearchRequest.MinimumPurposeLength} characters.");

        var primaryName = parsed.PrimaryName;
        var primaryEmail = parsed.Emails.FirstOrDefault();
        var primaryPhone = parsed.Phones.FirstOrDefault();
        var primaryHandle = parsed.Usernames.FirstOrDefault();
        var primaryDomain = parsed.Domains.FirstOrDefault();
        var effectiveLocation = !string.IsNullOrWhiteSpace(request.Location) ? request.Location.Trim() : parsed.LocationHint;

        await Emit(1, "Omni-Classifier",
            $"Parsed clues: " + string.Join(" · ", new[]
            {
                primaryName is not null ? $"Name={primaryName}" : null,
                primaryEmail is not null ? $"Email={primaryEmail}" : null,
                primaryPhone is not null ? $"Phone={PeopleSafeguards.MaskPhone(primaryPhone)}" : null,
                primaryHandle is not null ? $"Handle=@{primaryHandle}" : null,
                primaryDomain is not null ? $"Domain={primaryDomain}" : null,
            }.OfType<string>()));

        // ---- WAVE 1: Structured Registries (25+) + 12-Vector Parallel Auto-Dorking + Email Intel ----
        PeopleSearchResult? baseSearch = null;
        if (!string.IsNullOrWhiteSpace(primaryName))
        {
            await Emit(1, "Live Registries", $"Sweeping 25+ official registries for \"{primaryName}\"…");
            baseSearch = await peopleSearch.SearchAsync(new PeopleSearchRequest(
                primaryName, purpose, request.Organisation, request.Country, request.BornFrom, request.BornTo,
                primaryHandle, null, null, request.IncludeBrokerExposure, request.PermissiblePurpose,
                primaryPhone, primaryEmail, effectiveLocation), owner, cancellationToken);
            await Emit(1, "Live Registries",
                $"Wave 1 matched {baseSearch.Records.Count} structured record(s) across {baseSearch.Sources.Count(s => s.Found > 0)} active source(s).");
        }

        var dorkTarget = primaryName ?? primaryEmail ?? primaryHandle ?? primaryDomain ?? request.OmniInput.Trim();
        var dorkTask = request.DeepAutonomousMode
            ? RunParallelAutoDorksAsync(dorkTarget, effectiveLocation, request.Organisation, primaryDomain, cancellationToken)
            : Task.FromResult<IReadOnlyList<DorkHit>>([]);

        EmailIntelReport? emailIntel = null;
        if (primaryEmail is not null || (primaryName is not null && primaryDomain is not null))
        {
            await Emit(1, "Email Intelligence", $"Running Gravatar, OpenPGP, GitHub commit forensics & pattern checks…");
            emailIntel = await InvestigateEmailAsync(primaryEmail ?? string.Empty, primaryName, primaryDomain, purpose, owner, cancellationToken);
        }

        var dorkHits = await dorkTask;
        if (dorkHits.Count > 0)
            await Emit(1, "12-Vector Auto-Dorking", $"Harvested {dorkHits.Count} deduplicated high-signal web/PDF/social URLs across parallel OSINT vectors.");

        // ---- WAVE 2: Autonomous Snowball Pivots (Deep Page Reader + Wayback + crt.sh + Avatar dHash) ----
        var deepFacts = new List<DeepExtractedFact>();
        var discoveredDomains = new HashSet<string>(parsed.Domains, StringComparer.OrdinalIgnoreCase);
        var discoveredHandles = new HashSet<string>(parsed.Usernames, StringComparer.OrdinalIgnoreCase);
        var avatarCandidates = new List<(string Platform, string Url)>();

        if (baseSearch is not null)
        {
            foreach (var r in baseSearch.Records)
            {
                if (r.Source == PeopleSourceNames.GitHub && r.SourceKey is { } sk && sk.StartsWith("github:", StringComparison.Ordinal))
                {
                    var ghUser = sk[7..];
                    discoveredHandles.Add(ghUser);
                    avatarCandidates.Add(("GitHub", $"https://github.com/{Uri.EscapeDataString(ghUser)}.png?size=200"));
                }
                if (r.Source == PeopleSourceNames.WebMentions && Uri.TryCreate(r.Url, UriKind.Absolute, out var u))
                {
                    var host = u.Host.ToLowerInvariant().Replace("www.", "", StringComparison.Ordinal);
                    if (!IsGenericHost(host) && !PeopleSearchService.IsBrokerSite(host))
                        discoveredDomains.Add(host);
                }
            }
        }
        if (emailIntel?.GravatarAvatarUrl is { } gravUrl)
            avatarCandidates.Add(("Gravatar", gravUrl));

        if (request.DeepAutonomousMode && dorkHits.Count > 0)
        {
            await Emit(2, "Deep Page Reader", $"Reading top open public pages & running {(request.RunLocalAiPageReader ? "local SentinelGPT" : "structured")} fact extraction…");
            deepFacts.AddRange(await DeepReadAndExtractAsync(dorkTarget, dorkHits, request.RunLocalAiPageReader, cancellationToken));
            await Emit(2, "Deep Page Reader", $"Extracted {deepFacts.Count} cited fact(s) anchored to source URLs & SHA-256 hashes.");
        }

        // Wayback Machine CDX + crt.sh on top 2 discovered personal/corporate domains
        var waybackSnapshots = new List<WaybackSnapshotView>();
        var subdomains = new List<string>();
        foreach (var dom in discoveredDomains.Take(2))
        {
            await Emit(2, "Domain & Archive Pivot", $"Querying Wayback Machine CDX & Certificate Transparency (crt.sh) for {dom}…");
            var wbTask = QueryWaybackAsync(dom, cancellationToken);
            var crtTask = QueryCertTransparencyAsync(dom, cancellationToken);
            await Task.WhenAll(wbTask, crtTask);
            waybackSnapshots.AddRange(wbTask.Result);
            subdomains.AddRange(crtTask.Result);
        }

        // GitHub commit forensics on newly discovered handle if not already run in email intel
        if (emailIntel is null && discoveredHandles.FirstOrDefault() is { } autoHandle)
        {
            var ghForensics = await QueryGitHubCommitForensicsAsync(autoHandle, null, cancellationToken);
            if (ghForensics is not null)
            {
                await Emit(2, "GitHub Forensics",
                    $"GitHub @{autoHandle}: {ghForensics.DiscoveredEmails.Count} commit email(s), {ghForensics.TopRepositories.Count} repo(s), window: {ghForensics.EstimatedTimezoneWindow ?? "n/a"}.");
                emailIntel = new EmailIntelReport(
                    ghForensics.DiscoveredEmails.FirstOrDefault() ?? string.Empty,
                    string.Empty, null, null, null, null, null, null, [], ghForensics, [], [], [], time.GetUtcNow());
            }
        }

        // Cross-platform Avatar Perceptual dHash Matching
        var avatarMatches = await CompareAvatarsAsync(avatarCandidates, cancellationToken);
        if (avatarMatches.Count > 0)
            await Emit(2, "Avatar dHash", $"Detected {avatarMatches.Count} cross-platform perceptual avatar match(es)!");

        // ---- WAVE 3: Identity Clustering + Cross-Investigation Fusion + Contradictions + Maltego Canvas ----
        var allRecords = baseSearch?.Records ?? [];
        var clusters = PeopleIdentityClustering.Cluster(allRecords, effectiveLocation, request.Organisation);
        var contradictions = PeopleIdentityClustering.DetectContradictions(allRecords, waybackSnapshots, deepFacts);
        var crossOverlaps = await FindCrossInvestigationOverlapsAsync(owner, primaryName, allRecords, discoveredDomains, primaryEmail, cancellationToken);
        if (crossOverlaps.Count > 0)
            await Emit(3, "Cross-Investigation Fusion", $"Matched {crossOverlaps.Count} overlap(s) with prior investigations in your private graph!");

        var (canvasNodes, canvasEdges) = BuildMaltegoCanvas(dorkTarget, allRecords, clusters, deepFacts, emailIntel, discoveredDomains, subdomains, waybackSnapshots, baseSearch?.BrokerSightings);
        var timeline = BuildUnifiedTimeline(allRecords, waybackSnapshots, deepFacts);
        var executiveBrief = await BuildExecutiveBriefAsync(dorkTarget, baseSearch, clusters, deepFacts, contradictions, crossOverlaps, emailIntel, request.RunLocalAiPageReader, cancellationToken);

        await Emit(3, "Synthesis Complete",
            $"Consolidated {clusters.Count} identity cluster(s), {canvasNodes.Count} graph node(s), {contradictions.Count} anomaly flag(s), and {timeline.Count} timeline event(s).");

        var completed = time.GetUtcNow();
        var draftResult = new AutonomousInvestigationResult(
            parsed, baseSearch, deepFacts, emailIntel, waybackSnapshots, subdomains.Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList(),
            avatarMatches, clusters, contradictions, crossOverlaps, canvasNodes, canvasEdges, timeline, waveLog,
            executiveBrief, string.Empty, completed);
        var html = AutonomousDossierHtml.Render(draftResult);

        if (ledger is not null)
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.Assessment,
                $"Autonomous 3-wave investigation: {Clip(dorkTarget, 80)} ({clusters.Count} cluster(s), {deepFacts.Count} deep fact(s))",
                JsonSerializer.Serialize(new { target = dorkTarget, records = allRecords.Count, deepFacts = deepFacts.Count, clusters = clusters.Count, overlaps = crossOverlaps.Count }),
                baseSearch?.SearchId.ToString(), cancellationToken);
        }

        return draftResult with { DossierHtml = html };
    }

    // ---- Maltego Click-to-Transform Executor ----

    public async Task<CanvasTransformResult> RunCanvasTransformAsync(CanvasTransformRequest request, string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var label = (request.NodeLabel ?? string.Empty).Trim();
        if (label.Length < 2) throw new ArgumentException("Node label is required.");
        var nodes = new List<CanvasNode>();
        var edges = new List<CanvasEdge>();

        switch (request.TransformKind)
        {
            case "expand_org":
            {
                var sHits = await sanctions.SearchAsync(label, cancellationToken);
                foreach (var hit in sHits.Take(5))
                {
                    var id = "sanc:" + IntelLedgerChain.Sha256(hit.List + hit.Name)[..10];
                    nodes.Add(new(id, "sanctions", hit.Name, $"{hit.List} {hit.Programme}".Trim(), hit.Url, PeopleSourceNames.Sanctions, null));
                    edges.Add(new(request.NodeId, id, "sanctions_match", PeopleSourceNames.Sanctions));
                }
                if (federalAwards is not null)
                {
                    var awards = await federalAwards.SearchAsync(label, cancellationToken);
                    foreach (var a in awards.Take(5))
                    {
                        var id = "award:" + IntelLedgerChain.Sha256(a.Name + a.Uei)[..10];
                        nodes.Add(new(id, "filing", a.Name, $"Federal awards: {GwsMoney.Usd(a.Amount)}", a.Url, PeopleSourceNames.UsaSpending, null));
                        edges.Add(new(request.NodeId, id, "federal_award", PeopleSourceNames.UsaSpending));
                    }
                }
                return new(nodes, edges, $"Organisation transform on \"{label}\" added {nodes.Count} node(s).");
            }
            case "wayback_domain":
            {
                var wb = await QueryWaybackAsync(label, cancellationToken);
                var crts = await QueryCertTransparencyAsync(label, cancellationToken);
                foreach (var snap in wb.Take(5))
                {
                    var id = "wb:" + IntelLedgerChain.Sha256(snap.ArchiveUrl)[..10];
                    nodes.Add(new(id, "wayback", $"Archive {snap.CapturedAt:dd-MM-yy} ({snap.StatusCode})", snap.OriginalUrl, snap.ArchiveUrl, PeopleSourceNames.WaybackMachine, null));
                    edges.Add(new(request.NodeId, id, "archived_snapshot", PeopleSourceNames.WaybackMachine));
                }
                foreach (var sub in crts.Take(8))
                {
                    var id = "dom:" + sub;
                    nodes.Add(new(id, "domain", sub, "Certificate Transparency subdomain", "https://" + sub, PeopleSourceNames.CertTransparency, null));
                    edges.Add(new(request.NodeId, id, "subdomain_of", PeopleSourceNames.CertTransparency));
                }
                return new(nodes, edges, $"Domain transform on \"{label}\" found {wb.Count} Wayback snapshot(s) and {crts.Count} crt.sh host(s).");
            }
            case "sherlock_handle":
            {
                var clean = label.TrimStart('@');
                var presence = await usernames.ScanUsernameAsync(clean, cancellationToken);
                foreach (var hit in presence.Hits.Take(15))
                {
                    var id = "acct:" + IntelLedgerChain.Sha256(hit.Url)[..10];
                    nodes.Add(new(id, "handle", $"{hit.Site} (@{clean})", hit.Category, hit.Url, PeopleSourceNames.Usernames, null));
                    edges.Add(new(request.NodeId, id, "account_on", PeopleSourceNames.Usernames));
                }
                return new(nodes, edges, $"WhatsMyName + Maigret + Sherlock sweep on @{clean}: {presence.Hits.Count} hit(s) across {presence.Checked} sites.");
            }
            case "deep_read_url":
            {
                var extracted = await DeepReadAndExtractAsync(label, [new DorkHit("Direct Read", label, label, string.Empty)], true, cancellationToken);
                foreach (var f in extracted.Take(8))
                {
                    var id = "fact:" + IntelLedgerChain.Sha256(f.Claim + f.SourceUrl)[..10];
                    nodes.Add(new(id, "filing", f.Claim, f.Category, f.SourceUrl, PeopleSourceNames.DeepWebDork, null));
                    edges.Add(new(request.NodeId, id, f.Category.ToLowerInvariant(), PeopleSourceNames.DeepWebDork));
                }
                return new(nodes, edges, $"Deep page reader extracted {extracted.Count} structured fact(s).");
            }
            default:
                return new([], [], $"Unknown transform '{request.TransformKind}'.");
        }
    }

    // ---- Full Email Intelligence Engine (Gravatar + OpenPGP + GitHub Commits + MX + Permutator) ----

    public async Task<EmailIntelReport> InvestigateEmailAsync(
        string email,
        string? name,
        string? domain,
        string purpose,
        string owner,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        var cleanEmail = (email ?? string.Empty).Trim().ToLowerInvariant();
        var cleanDomain = !string.IsNullOrWhiteSpace(domain)
            ? domain.Trim().ToLowerInvariant()
            : cleanEmail.Contains('@') ? cleanEmail.Split('@')[1] : string.Empty;
        var notes = new List<string>();

        bool? hasMx = null;
        if (!string.IsNullOrEmpty(cleanDomain) && dns is not null)
        {
            try
            {
                var mx = await dns.QueryAsync(cleanDomain, "MX", cancellationToken);
                hasMx = mx.Count > 0;
            }
            catch { }
        }

        string? gravName = null, gravBio = null, gravUrl = null, gravAvatarUrl = null, gravDHash = null;
        IReadOnlyList<string> pgpIds = [];
        GitHubCommitForensics? ghForensics = null;
        IReadOnlyList<string> breaches = [];

        if (cleanEmail.Contains('@'))
        {
            var gravTask = QueryGravatarAsync(cleanEmail, cancellationToken);
            var pgpTask = QueryOpenPgpAsync(cleanEmail, cancellationToken);
            var ghTask = QueryGitHubCommitForensicsAsync(null, cleanEmail, cancellationToken);
            var breachTask = QueryXposedOrNotAsync(cleanEmail, cancellationToken);
            await Task.WhenAll(gravTask, pgpTask, ghTask, breachTask);

            (gravName, gravBio, gravUrl, gravAvatarUrl, gravDHash) = gravTask.Result;
            pgpIds = pgpTask.Result;
            ghForensics = ghTask.Result;
            breaches = breachTask.Result;
        }

        var permutations = new List<EmailPermutationHit>();
        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrEmpty(cleanDomain))
        {
            foreach (var (candidate, pattern) in GenerateEmailPermutations(name, cleanDomain))
            {
                var (gName, _, gUrl, _, _) = await QueryGravatarAsync(candidate, cancellationToken);
                var pgp = await QueryOpenPgpAsync(candidate, cancellationToken);
                var mentions = 0;
                if (web is { IsConfigured: true })
                {
                    try { mentions = (await web.SearchAsync($"\"{candidate}\"", 4, cancellationToken)).Count; }
                    catch { }
                }
                permutations.Add(new EmailPermutationHit(candidate, pattern, gName is not null || gUrl is not null, pgp.Count > 0, mentions, gUrl));
            }
        }

        if (ledger is not null && !string.IsNullOrEmpty(cleanEmail))
        {
            await ledger.AppendAsync(owner, IntelLedgerKinds.Search,
                $"Email intelligence check on {MaskEmail(cleanEmail)}",
                JsonSerializer.Serialize(new { domain = cleanDomain, hasMx, pgpCount = pgpIds.Count, breachCount = breaches.Count, purpose }),
                null, cancellationToken);
        }

        return new EmailIntelReport(cleanEmail, cleanDomain, hasMx, gravName, gravBio, gravUrl, gravAvatarUrl, gravDHash,
            pgpIds, ghForensics, breaches, permutations, notes, time.GetUtcNow());
    }

    internal static IReadOnlyList<(string Email, string Pattern)> GenerateEmailPermutations(string fullName, string domain)
    {
        var words = Regex.Split(NameMatcher.Normalize(fullName), @"\s+").Where(w => w.Length > 0).ToArray();
        if (words.Length < 2) return [];
        var first = Regex.Replace(words[0], "[^a-z0-9]", "");
        var last = Regex.Replace(words[^1], "[^a-z0-9]", "");
        if (first.Length == 0 || last.Length == 0) return [];
        var dom = domain.Trim().ToLowerInvariant();
        return
        [
            ($"{first}.{last}@{dom}", "first.last"),
            ($"{first[0]}{last}@{dom}", "flast"),
            ($"{first}@{dom}", "first"),
            ($"{first}_{last}@{dom}", "first_last"),
            ($"{first}{last}@{dom}", "firstlast"),
        ];
    }

    // ---- Document & Photo Forensics ----

    public Task<DocumentForensicsReport> AnalyzeDocumentForensicsAsync(string fileName, byte[] bytes, CancellationToken cancellationToken = default) =>
        Task.FromResult(DocumentForensicsAnalyzer.Analyze(fileName, bytes));

    public async Task<PhotoForensicsReport> AnalyzePhotoForensicsAsync(string fileName, byte[] bytes, bool runVisionAi, CancellationToken cancellationToken = default)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var (dhash, w, h) = AvatarFingerprint.ComputeDHash(bytes);
        var (make, model, software, capturedAt, lat, lon) = PhotoExifAnalyzer.ExtractJpegExif(bytes);
        var notes = new List<string>();
        string? visionClues = null;

        if (lat is not null && lon is not null)
            notes.Add($"GPS EXIF coordinates found ({lat:0.#####}, {lon:0.#####}) — ready to project straight to Overwatch 3D Globe.");

        if (runVisionAi && ollama is not null && bytes.Length <= 8 * 1024 * 1024)
        {
            var aiModel = ActiveModel;
            if (!string.IsNullOrWhiteSpace(aiModel))
            {
                try
                {
                    var messages = new List<OllamaChatMessage>
                    {
                        new("system", "You are a careful OSINT geolocation and visual forensics analyst. Describe ONLY concrete, verifiable visual clues present in this image (readable signs, text, logos, license plate regions, architectural style, electrical/road markings, weather/lighting, visible landmarks). Never guess a specific identity or fabricate unseen facts."),
                        new("user", "Extract structured visual OSINT clues from this image in concise bullet points.", Images: [Convert.ToBase64String(bytes)])
                    };
                    var reply = await ollama.ChatAsync(aiModel, messages, null, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(reply.Content))
                        visionClues = reply.Content.Trim();
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or NotSupportedException)
                {
                    notes.Add("Local Vision AI unavailable just now; EXIF, perceptual dHash, and reverse-image pivots completed.");
                }
            }
        }

        return new PhotoForensicsReport(
            fileName, bytes.Length, sha, dhash, w > 0 ? w : null, h > 0 ? h : null,
            make, model, capturedAt, software, lat, lon, visionClues, PhotoExifAnalyzer.ReversePivots(), notes);
    }

    // ---- Broker Opt-Out Re-Listing Radar ----

    public async Task<IReadOnlyList<BrokerReappearanceAlert>> CheckBrokerReappearancesAsync(string owner, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        if (web is null || !web.IsConfigured) return [];
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var removed = await db.IntelBrokerOptOuts.AsNoTracking()
            .Where(x => x.CreatedBy == owner && x.Status == IntelBrokerOptOutStatus.Removed)
            .ToListAsync(cancellationToken);
        if (removed.Count == 0) return [];

        var alerts = new List<BrokerReappearanceAlert>();
        foreach (var group in removed.GroupBy(x => x.SubjectKey).Take(5))
        {
            var subjectName = group.First().SubjectName;
            try
            {
                var search = await web.SearchAsync($"\"{subjectName}\"", 15, cancellationToken);
                var sightings = PeopleSearchService.ExtractBrokerSightings(search, subjectName);
                foreach (var item in group)
                {
                    var match = sightings.FirstOrDefault(s => string.Equals(s.Domain, item.Domain, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        alerts.Add(new BrokerReappearanceAlert(
                            subjectName, item.SiteName, item.Domain, match.IndexedUrl,
                            item.VerifiedRemovedAt ?? item.UpdatedAt ?? item.CreatedAt, item.RemovalUrl));
                    }
                }
            }
            catch { }
        }
        return alerts;
    }

    // ---- Internal Wave Engines ----

    private sealed record DorkHit(string Vector, string Title, string Url, string Snippet);

    private async Task<IReadOnlyList<DorkHit>> RunParallelAutoDorksAsync(
        string target, string? location, string? org, string? domain, CancellationToken ct)
    {
        if (web is null || !web.IsConfigured || string.IsNullOrWhiteSpace(target)) return [];
        var q = target.Trim();
        var vectors = new List<(string Name, string Query)>
        {
            ("PDF & Resumes", $"filetype:pdf \"{q}\""),
            ("LinkedIn Index", $"site:linkedin.com/in \"{q}\""),
            ("Leadership & Bios", $"\"{q}\" (\"CEO\" OR \"founder\" OR \"director\" OR \"engineer\" OR \"partner\" OR \"about\")"),
            ("Developer & Writing", $"(site:github.com OR site:medium.com OR site:substack.com OR site:dev.to) \"{q}\""),
            ("Patents & Scholar", $"(site:patents.google.com OR site:scholar.google.com OR site:researchgate.net) \"{q}\""),
            ("Corporate Filings", $"(site:opencorporates.com OR site:sec.gov OR site:corporationwiki.com) \"{q}\""),
            ("Adverse & Legal", $"\"{q}\" (lawsuit OR indicted OR settled OR bankruptcy OR fined OR enforcement)"),
            ("Talks & Press", $"\"{q}\" (interview OR podcast OR speaker OR keynote)"),
        };
        if (!string.IsNullOrWhiteSpace(location))
            vectors.Add(("Location Precision", $"\"{q}\" \"{location.Trim()}\""));
        if (!string.IsNullOrWhiteSpace(org))
            vectors.Add(("Organisation Pivot", $"\"{q}\" \"{org.Trim()}\""));
        if (!string.IsNullOrWhiteSpace(domain))
            vectors.Add(("Domain Footprint", $"site:{domain.Trim()} OR \"@{domain.Trim()}\" \"{q}\""));

        var tasks = vectors.Select(async v =>
        {
            try
            {
                var res = await web.SearchAsync(v.Query, 6, ct);
                return res.Select(r => new DorkHit(v.Name, r.Title ?? string.Empty, r.Url ?? string.Empty, r.Content ?? string.Empty)).ToList();
            }
            catch { return new List<DorkHit>(); }
        }).ToList();

        var all = (await Task.WhenAll(tasks)).SelectMany(x => x).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deduped = new List<DorkHit>();
        foreach (var h in all)
        {
            if (!Uri.TryCreate(h.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;
            var host = uri.Host.ToLowerInvariant().Replace("www.", "", StringComparison.Ordinal);
            if (PeopleSearchService.IsBrokerSite(host) || PeopleSearchService.IsMugshotSite(host)) continue;
            var canonical = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (seen.Add(canonical)) deduped.Add(h);
        }
        return deduped.Take(40).ToList();
    }

    private async Task<IReadOnlyList<DeepExtractedFact>> DeepReadAndExtractAsync(
        string subject, IReadOnlyList<DorkHit> hits, bool useLocalAi, CancellationToken ct)
    {
        var extracted = new List<DeepExtractedFact>();
        // Prioritize open, non-walled pages (personal blogs, press, PDFs, conference bios, GitHub/Substack/Medium)
        var readable = hits
            .Where(h => !h.Url.Contains("linkedin.com/", StringComparison.OrdinalIgnoreCase)
                && !h.Url.Contains("facebook.com/", StringComparison.OrdinalIgnoreCase))
            .Take(MaxDeepReadPages)
            .ToList();

        foreach (var hit in readable)
        {
            string? text = null;
            string sha = IntelLedgerChain.Sha256(hit.Snippet);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var res = await http.GetAsync(hit.Url, timeout.Token);
                if (res.IsSuccessStatusCode)
                {
                    var ctType = res.Content.Headers.ContentType?.MediaType ?? string.Empty;
                    if (ctType.Contains("html", StringComparison.OrdinalIgnoreCase) || ctType.Contains("text", StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = await res.Content.ReadAsStringAsync(timeout.Token);
                        sha = IntelLedgerChain.Sha256(raw);
                        text = StripHtml(raw);
                        if (text.Length > MaxPageChars) text = text[..MaxPageChars];
                    }
                }
            }
            catch { }

            var bodyForExtraction = !string.IsNullOrWhiteSpace(text) ? text : $"{hit.Title}\n{hit.Snippet}";
            if (bodyForExtraction.Length < 30) continue;

            var aiExtracted = false;
            if (useLocalAi && ollama is not null && !string.IsNullOrWhiteSpace(ActiveModel))
            {
                try
                {
                    var sys = """
                        Extract ONLY concrete factual statements about the target person that are explicitly stated in the provided public web text.
                        Never invent or assume anything not written in the text. Never include personal home street addresses or personal phone numbers.
                        Return strictly a JSON array of up to 4 objects: [{"category":"Role|Employer|Education|Location|Project|Associate|Legal|Link","claim":"short verifiable sentence"}].
                        If the text does not clearly mention the target person, return [].
                        """;
                    var user = $"Target: {subject}\nURL: {hit.Url}\n\nText:\n{PeopleSearchService.RedactPhones(bodyForExtraction)}";
                    using var aiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    aiCts.CancelAfter(TimeSpan.FromSeconds(20));
                    var rawJson = await ollama.GenerateAsync(ActiveModel, sys, user, aiCts.Token);
                    var parsed = ParseAiFactArray(rawJson);
                    foreach (var (cat, claim) in parsed)
                    {
                        extracted.Add(new DeepExtractedFact(cat, PeopleSearchService.RedactPhones(claim), hit.Title, hit.Url, sha, hit.Vector, true));
                        aiExtracted = true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
                {
                    logger.LogInformation(ex, "Deep page reader AI extraction skipped for {Url}", hit.Url);
                }
            }

            if (!aiExtracted && !string.IsNullOrWhiteSpace(hit.Snippet))
            {
                extracted.Add(new DeepExtractedFact(hit.Vector,
                    PeopleSearchService.RedactPhones(Clip(hit.Snippet, 240)), hit.Title, hit.Url, sha, hit.Vector, false));
            }
        }

        // Also keep LinkedIn / high-signal snippets directly without scraping LinkedIn pages
        foreach (var li in hits.Where(h => h.Url.Contains("linkedin.com/", StringComparison.OrdinalIgnoreCase)).Take(4))
        {
            var claim = PeopleSearchService.RedactPhones(Clip($"{li.Title} — {li.Snippet}", 240));
            extracted.Add(new DeepExtractedFact("LinkedIn Index", claim, li.Title, li.Url, IntelLedgerChain.Sha256(claim), li.Vector, false));
        }

        return extracted;
    }

    internal static IReadOnlyList<(string Category, string Claim)> ParseAiFactArray(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var start = raw.IndexOf('[');
        var end = raw.LastIndexOf(']');
        if (start < 0 || end <= start) return [];
        try
        {
            using var doc = JsonDocument.Parse(raw[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var list = new List<(string, string)>();
            foreach (var item in doc.RootElement.EnumerateArray().Take(5))
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var cat = item.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "Web";
                var claim = item.TryGetProperty("claim", out var cl) && cl.ValueKind == JsonValueKind.String ? cl.GetString() : null;
                if (!string.IsNullOrWhiteSpace(claim)) list.Add((cat ?? "Web", claim.Trim()));
            }
            return list;
        }
        catch (JsonException) { return []; }
    }

    private async Task<(string? Name, string? Bio, string? ProfileUrl, string? AvatarUrl, string? DHash)> QueryGravatarAsync(string email, CancellationToken ct)
    {
        try
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant())));
            using var res = await http.GetAsync($"https://gravatar.com/{hash}.json", ct);
            if (!res.IsSuccessStatusCode) return (null, null, null, null, null);
            var body = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("entry", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                return (null, null, null, null, null);
            var e = arr[0];
            var name = e.TryGetProperty("displayName", out var dn) ? dn.GetString() : null;
            var bio = e.TryGetProperty("aboutMe", out var ab) ? ab.GetString() : null;
            var profileUrl = e.TryGetProperty("profileUrl", out var pu) ? pu.GetString() : $"https://gravatar.com/{hash}";
            var avatarUrl = $"https://www.gravatar.com/avatar/{hash}?s=200&d=404";
            string? dhash = null;
            try
            {
                using var imgRes = await http.GetAsync(avatarUrl, ct);
                if (imgRes.IsSuccessStatusCode)
                {
                    var imgBytes = await imgRes.Content.ReadAsByteArrayAsync(ct);
                    dhash = AvatarFingerprint.ComputeDHash(imgBytes).DHashHex;
                }
            }
            catch { }
            return (name, bio, profileUrl, avatarUrl, dhash);
        }
        catch { return (null, null, null, null, null); }
    }

    private async Task<IReadOnlyList<string>> QueryOpenPgpAsync(string email, CancellationToken ct)
    {
        try
        {
            var url = $"https://keyserver.ubuntu.com/pks/lookup?op=index&options=mr&search={Uri.EscapeDataString(email)}";
            using var res = await http.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) return [];
            var body = await res.Content.ReadAsStringAsync(ct);
            return ParseOpenPgpMachineReadable(body);
        }
        catch { return []; }
    }

    internal static IReadOnlyList<string> ParseOpenPgpMachineReadable(string text)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("uid:", StringComparison.Ordinal)) continue;
            var parts = line.Split(':');
            if (parts.Length >= 2)
            {
                var decoded = Uri.UnescapeDataString(parts[1]).Trim();
                if (decoded.Length > 0) ids.Add(decoded);
            }
        }
        return ids.Take(10).ToList();
    }

    private async Task<GitHubCommitForensics?> QueryGitHubCommitForensicsAsync(string? username, string? email, CancellationToken ct)
    {
        try
        {
            var q = !string.IsNullOrWhiteSpace(email) ? $"author-email:{email}" : !string.IsNullOrWhiteSpace(username) ? $"author:{username}" : null;
            if (q is null) return null;
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/search/commits?q={Uri.EscapeDataString(q)}&per_page=25&sort=author-date&order=desc");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            var body = await res.Content.ReadAsStringAsync(ct);
            return ParseGitHubCommitForensics(body, username ?? email ?? "github");
        }
        catch { return null; }
    }

    internal static GitHubCommitForensics? ParseGitHubCommitForensics(string json, string label)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0)
            return null;
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var repos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hours = new int[24];
        foreach (var item in items.EnumerateArray())
        {
            if (item.TryGetProperty("commit", out var commit) && commit.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object)
            {
                if (author.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(em.GetString()))
                {
                    var eVal = em.GetString()!.Trim();
                    if (!eVal.EndsWith("@users.noreply.github.com", StringComparison.OrdinalIgnoreCase)) emails.Add(eVal);
                }
                if (author.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nm.GetString()))
                    names.Add(nm.GetString()!.Trim());
                if (author.TryGetProperty("date", out var dt) && dt.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(dt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDt))
                {
                    hours[parsedDt.UtcDateTime.Hour]++;
                }
            }
            if (item.TryGetProperty("repository", out var repo) && repo.TryGetProperty("full_name", out var fn) && fn.ValueKind == JsonValueKind.String)
                repos.Add(fn.GetString()!);
        }

        string? tzWindow = null;
        if (hours.Sum() >= 3)
        {
            var peakHour = Array.IndexOf(hours, hours.Max());
            tzWindow = $"Peak public UTC activity around {peakHour:00}:00 UTC ({hours.Sum()} sampled commits)";
        }
        return new GitHubCommitForensics(label, emails.Take(8).ToList(), names.Take(6).ToList(), repos.Take(8).ToList(), tzWindow, hours);
    }

    private async Task<IReadOnlyList<string>> QueryXposedOrNotAsync(string email, CancellationToken ct)
    {
        try
        {
            using var res = await http.GetAsync($"https://api.xposedornot.com/v1/check-email/{Uri.EscapeDataString(email)}", ct);
            if (!res.IsSuccessStatusCode) return [];
            var body = await res.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("breaches", out var b) || b.ValueKind != JsonValueKind.Array || b.GetArrayLength() == 0) return [];
            var first = b[0];
            if (first.ValueKind == JsonValueKind.Array)
                return first.EnumerateArray().Select(x => x.GetString()).OfType<string>().Take(25).ToList();
            return [];
        }
        catch { return []; }
    }

    private async Task<IReadOnlyList<WaybackSnapshotView>> QueryWaybackAsync(string domainOrUrl, CancellationToken ct)
    {
        try
        {
            var target = domainOrUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? domainOrUrl : $"https://{domainOrUrl}/*";
            var url = $"https://web.archive.org/cdx/search/cdx?url={Uri.EscapeDataString(target)}&output=json&fl=timestamp,original,mimetype,statuscode,digest&collapse=timestamp:6&limit=12";
            using var res = await http.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) return [];
            return PeopleSearchService.ParseWaybackCdx(await res.Content.ReadAsStringAsync(ct));
        }
        catch { return []; }
    }

    private async Task<IReadOnlyList<string>> QueryCertTransparencyAsync(string domain, CancellationToken ct)
    {
        try
        {
            var clean = domain.Trim().ToLowerInvariant();
            if (clean.StartsWith("http", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(clean, UriKind.Absolute, out var u))
                clean = u.Host.ToLowerInvariant();
            var url = $"https://crt.sh/?q=%25.{Uri.EscapeDataString(clean)}&output=json";
            using var res = await http.GetAsync(url, ct);
            if (!res.IsSuccessStatusCode) return [];
            return PeopleSearchService.ParseCertTransparency(await res.Content.ReadAsStringAsync(ct), clean);
        }
        catch { return []; }
    }

    private async Task<IReadOnlyList<AvatarMatchView>> CompareAvatarsAsync(IReadOnlyList<(string Platform, string Url)> candidates, CancellationToken ct)
    {
        if (candidates.Count < 2) return [];
        var hashed = new List<(string Platform, string Url, string Hash)>();
        foreach (var (platform, url) in candidates.DistinctBy(c => c.Url).Take(6))
        {
            try
            {
                using var res = await http.GetAsync(url, ct);
                if (!res.IsSuccessStatusCode) continue;
                var bytes = await res.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length is < 100 or > 2_000_000) continue;
                var (hash, _, _) = AvatarFingerprint.ComputeDHash(bytes);
                if (hash is not null) hashed.Add((platform, url, hash));
            }
            catch { }
        }
        var matches = new List<AvatarMatchView>();
        for (var i = 0; i < hashed.Count; i++)
        {
            for (var j = i + 1; j < hashed.Count; j++)
            {
                var dist = AvatarFingerprint.HammingDistance(hashed[i].Hash, hashed[j].Hash);
                var sim = AvatarFingerprint.SimilarityPercent(hashed[i].Hash, hashed[j].Hash);
                if (sim >= 82)
                    matches.Add(new AvatarMatchView(hashed[i].Platform, hashed[i].Url, hashed[i].Hash, hashed[j].Platform, hashed[j].Url, hashed[j].Hash, dist, sim));
            }
        }
        return matches;
    }

    // ---- Cross-Investigation Overlap Fusion (Final 10%!) ----

    private async Task<IReadOnlyList<CrossInvestigationOverlap>> FindCrossInvestigationOverlapsAsync(
        string owner, string? primaryName, IReadOnlyList<PersonRecord> currentRecords,
        HashSet<string> domains, string? email, CancellationToken ct)
    {
        var currentEntityIds = currentRecords.Select(r => r.EntityId).ToHashSet();
        var orgs = currentRecords.Select(r => r.Organisation).Where(o => !string.IsNullOrWhiteSpace(o) && o!.Length >= 4)
            .Select(o => o!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
        var subjectKey = primaryName is null ? null : PeopleSafeguards.SubjectKey(primaryName);

        await using var db = await factory.CreateDbContextAsync(ct);
        var existingEntities = await db.IntelEntities.AsNoTracking()
            .Where(e => e.CreatedBy == owner)
            .ToListAsync(ct);
        var overlaps = new List<CrossInvestigationOverlap>();

        foreach (var org in orgs)
        {
            var matchedOrgIds = existingEntities
                .Where(e => e.Kind == IntelEntityKinds.Organisation && NameMatcher.Compare(org, e.Name).Score >= 0.88)
                .Select(e => e.Id).ToHashSet();
            if (matchedOrgIds.Count == 0) continue;

            var linkedFacts = await db.IntelFacts.AsNoTracking()
                .Where(f => f.CreatedBy == owner && f.ObjectId != null && matchedOrgIds.Contains(f.ObjectId.Value))
                .ToListAsync(ct);
            foreach (var fact in linkedFacts.Where(f => !currentEntityIds.Contains(f.SubjectId)).Take(5))
            {
                var other = existingEntities.FirstOrDefault(e => e.Id == fact.SubjectId && e.Kind == IntelEntityKinds.Person);
                if (other is null || (subjectKey is not null && PeopleSafeguards.SubjectKey(other.Name) == subjectKey)) continue;
                overlaps.Add(new CrossInvestigationOverlap(other.Id, other.Name, "Shared Organisation", org,
                    $"Both linked to {org} via {fact.Relation.Replace('_', ' ')}", fact.LearnedAt));
            }
        }

        foreach (var dom in domains.Take(5))
        {
            var matchedFacts = await db.IntelFacts.AsNoTracking()
                .Where(f => f.CreatedBy == owner && f.Value != null && f.Value.Contains(dom))
                .Take(5)
                .ToListAsync(ct);
            foreach (var fact in matchedFacts.Where(f => !currentEntityIds.Contains(f.SubjectId)))
            {
                var other = existingEntities.FirstOrDefault(e => e.Id == fact.SubjectId && e.Kind == IntelEntityKinds.Person);
                if (other is null || (subjectKey is not null && PeopleSafeguards.SubjectKey(other.Name) == subjectKey)) continue;
                overlaps.Add(new CrossInvestigationOverlap(other.Id, other.Name, "Shared Domain", dom,
                    $"Domain {dom} appeared in earlier record", fact.LearnedAt));
            }
        }

        return overlaps.DistinctBy(o => (o.ExistingEntityId, o.SharedValue)).Take(12).ToList();
    }

    private static (IReadOnlyList<CanvasNode> Nodes, IReadOnlyList<CanvasEdge> Edges) BuildMaltegoCanvas(
        string subject,
        IReadOnlyList<PersonRecord> records,
        IReadOnlyList<IdentityCluster> clusters,
        IReadOnlyList<DeepExtractedFact> deepFacts,
        EmailIntelReport? emailIntel,
        HashSet<string> domains,
        List<string> subdomains,
        List<WaybackSnapshotView> wayback,
        IReadOnlyList<BrokerSighting>? brokers)
    {
        var nodes = new Dictionary<string, CanvasNode>(StringComparer.Ordinal);
        var edges = new List<CanvasEdge>();
        var rootId = "root:target";
        nodes[rootId] = new CanvasNode(rootId, "person", subject, "Investigation Target", null, "Seed", clusters.FirstOrDefault()?.ClusterId);

        var clusterByEntity = clusters.SelectMany(c => c.EntityIds.Select(id => (id, c.ClusterId)))
            .GroupBy(x => x.id).ToDictionary(g => g.Key, g => g.First().ClusterId);

        var places = WorldNewsPlaces.Instance;
        foreach (var rec in records.Take(25))
        {
            clusterByEntity.TryGetValue(rec.EntityId, out var cid);
            var country = !string.IsNullOrWhiteSpace(rec.Country) ? places.Country(rec.Country.ToUpperInvariant()) : null;
            if (!string.IsNullOrWhiteSpace(rec.Organisation))
            {
                var orgId = "org:" + NameMatcher.Normalize(rec.Organisation);
                nodes.TryAdd(orgId, new CanvasNode(orgId, rec.Source == PeopleSourceNames.Sanctions ? "sanctions" : "organisation",
                    rec.Organisation, rec.Role ?? rec.Source, rec.Url, rec.Source, cid, country?.Latitude, country?.Longitude));
                edges.Add(new CanvasEdge(rootId, orgId, rec.Role ?? "linked_to", rec.Source));
            }
            if (rec.Source == PeopleSourceNames.GitHub && rec.SourceKey is { } sk && sk.StartsWith("github:", StringComparison.Ordinal))
            {
                var hId = "handle:" + sk[7..];
                nodes.TryAdd(hId, new CanvasNode(hId, "handle", "@" + sk[7..], "GitHub Profile", rec.Url, PeopleSourceNames.GitHub, cid));
                edges.Add(new CanvasEdge(rootId, hId, "github_account", PeopleSourceNames.GitHub));
            }
        }

        foreach (var dom in domains.Take(8))
        {
            var dId = "dom:" + dom;
            nodes.TryAdd(dId, new CanvasNode(dId, "domain", dom, "Discovered Domain", "https://" + dom, "Auto-Pivot", null));
            edges.Add(new CanvasEdge(rootId, dId, "associated_domain", "Auto-Pivot"));
        }

        if (emailIntel is not null && !string.IsNullOrWhiteSpace(emailIntel.TargetEmail))
        {
            var eId = "email:" + emailIntel.TargetEmail;
            nodes.TryAdd(eId, new CanvasNode(eId, "email", emailIntel.TargetEmail,
                emailIntel.GravatarName ?? (emailIntel.HasMxRecord == true ? "Valid MX domain" : "Email clue"),
                emailIntel.GravatarUrl, PeopleSourceNames.EmailIntel, null));
            edges.Add(new CanvasEdge(rootId, eId, "email_address", PeopleSourceNames.EmailIntel));
        }

        foreach (var snap in wayback.Take(4))
        {
            var wId = "wb:" + IntelLedgerChain.Sha256(snap.ArchiveUrl)[..10];
            nodes.TryAdd(wId, new CanvasNode(wId, "wayback", $"Wayback {snap.CapturedAt:dd-MM-yy}", snap.OriginalUrl, snap.ArchiveUrl, PeopleSourceNames.WaybackMachine, null));
            edges.Add(new CanvasEdge(rootId, wId, "historical_archive", PeopleSourceNames.WaybackMachine));
        }

        foreach (var b in (brokers ?? []).Take(6))
        {
            var bId = "broker:" + b.Domain;
            nodes.TryAdd(bId, new CanvasNode(bId, "broker", b.SiteName, "Passively indexed (E5)", b.IndexedUrl, PeopleSourceNames.BrokerExposure, null));
            edges.Add(new CanvasEdge(rootId, bId, "indexed_on_broker", PeopleSourceNames.BrokerExposure));
        }

        foreach (var df in deepFacts.Take(6))
        {
            var fId = "df:" + IntelLedgerChain.Sha256(df.Claim + df.SourceUrl)[..10];
            nodes.TryAdd(fId, new CanvasNode(fId, "filing", Clip(df.Claim, 64), df.Category, df.SourceUrl, PeopleSourceNames.DeepWebDork, null));
            edges.Add(new CanvasEdge(rootId, fId, df.Category.ToLowerInvariant(), PeopleSourceNames.DeepWebDork));
        }

        return (nodes.Values.ToList(), edges.DistinctBy(e => (e.FromId, e.ToId, e.Relation)).ToList());
    }

    private static IReadOnlyList<UnifiedTimelineEntry> BuildUnifiedTimeline(
        IReadOnlyList<PersonRecord> records, IReadOnlyList<WaybackSnapshotView> wayback, IReadOnlyList<DeepExtractedFact> deepFacts)
    {
        var list = new List<UnifiedTimelineEntry>();
        foreach (var r in records)
        {
            if (r.BirthYear is { } by) list.Add(new(by, null, "Identity", $"Born ({r.Name})", r.Source, r.Url));
            if (r.Date is { } dt) list.Add(new(dt.Year, dt, r.Source, $"{r.Role ?? r.Name}" + (r.Organisation is not null ? $" · {r.Organisation}" : string.Empty), r.Source, r.Url));
            foreach (var post in r.Posts ?? [])
                if (post.From is { } pf) list.Add(new(pf, null, post.Kind == PersonPost.Office ? "Public Office" : "Career", $"{post.Title} ({post.Years})", r.Source, r.Url));
        }
        foreach (var w in wayback.Take(8))
            list.Add(new(w.CapturedAt.Year, w.CapturedAt, "Wayback Archive", $"Archived snapshot ({w.StatusCode}): {w.OriginalUrl}", PeopleSourceNames.WaybackMachine, w.ArchiveUrl));

        return list.DistinctBy(x => (x.Year, x.Text)).OrderByDescending(x => x.Year).ThenByDescending(x => x.ExactDate?.UtcTicks ?? 0).Take(40).ToList();
    }

    private async Task<string> BuildExecutiveBriefAsync(
        string subject, PeopleSearchResult? search, IReadOnlyList<IdentityCluster> clusters,
        IReadOnlyList<DeepExtractedFact> deepFacts, IReadOnlyList<InvestigationContradiction> contradictions,
        IReadOnlyList<CrossInvestigationOverlap> overlaps, EmailIntelReport? emailIntel, bool useLocalAi, CancellationToken ct)
    {
        var deterministic = new StringBuilder();
        deterministic.Append($"Investigation of {subject}: ");
        if (search is not null)
            deterministic.Append($"{search.Records.Count} structured registry hit(s) grouped into {clusters.Count} identity cluster(s); Risk Tier {search.RiskSummary?.OverallTier ?? "Low"} ({search.RiskSummary?.CompositeScore ?? 0}/100). ");
        if (deepFacts.Count > 0)
            deterministic.Append($"Deep web reader extracted {deepFacts.Count} cited fact(s) across open public pages. ");
        if (emailIntel?.GitHubForensics is { } gh)
            deterministic.Append($"GitHub forensics uncovered {gh.DiscoveredEmails.Count} commit email(s) and {gh.TopRepositories.Count} repo(s). ");
        if (overlaps.Count > 0)
            deterministic.Append($"Cross-investigation fusion flagged {overlaps.Count} link(s) to prior graph entities. ");
        if (contradictions.Count > 0)
            deterministic.Append($"Contradiction auditor raised {contradictions.Count} anomaly flag(s).");

        if (!useLocalAi || ollama is null || string.IsNullOrWhiteSpace(ActiveModel) || (deepFacts.Count == 0 && (search?.Records.Count ?? 0) == 0))
            return deterministic.ToString().Trim();

        try
        {
            var evidence = new StringBuilder();
            foreach (var r in (search?.Records ?? []).Take(12))
                evidence.AppendLine($"- [{r.Source}] {r.Name} | {r.Role} | {r.Organisation} | {r.Detail}");
            foreach (var f in deepFacts.Take(10))
                evidence.AppendLine($"- [{f.Category} · {f.SourceTitle}] {f.Claim}");
            foreach (var c in contradictions.Take(4))
                evidence.AppendLine($"- [ANOMALY] {c.Title}: {c.Detail}");
            foreach (var o in overlaps.Take(4))
                evidence.AppendLine($"- [PRIOR GRAPH OVERLAP] {o.ExistingName} via {o.SharedValue}");

            using var aiCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            aiCts.CancelAfter(TimeSpan.FromSeconds(25));
            var reply = await ollama.GenerateAsync(ActiveModel,
                "You are a senior intelligence analyst writing a 3-sentence BLUF (Bottom Line Up Front) executive brief strictly from the verified evidence below. Never invent facts, names, dates, or claims. Plain text only.",
                $"Subject: {subject}\n\nVerified Evidence:\n{evidence}", aiCts.Token);
            return string.IsNullOrWhiteSpace(reply) ? deterministic.ToString().Trim() : reply.Trim();
        }
        catch { return deterministic.ToString().Trim(); }
    }

    private static string StripHtml(string html)
    {
        var noScript = Regex.Replace(html, @"<(script|style|noscript|svg)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var plain = Regex.Replace(noScript, "<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(plain), @"\s+", " ").Trim();
    }

    private static bool IsGenericHost(string host) =>
        host is "linkedin.com" or "github.com" or "facebook.com" or "instagram.com" or "x.com" or "twitter.com"
            or "youtube.com" or "wikipedia.org" or "reddit.com" or "medium.com" or "substack.com" or "google.com"
            or "amazon.com" or "sec.gov" or "fec.gov" or "orcid.org" or "courtlistener.com" or "bsky.app";

    private static string MaskEmail(string email)
    {
        var at = email.IndexOf('@');
        return at <= 1 ? "***" : email[0] + "***" + email[at..];
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max] + "…";
}
