using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GwsBusinessSuite.Application.Abstractions;
using GwsBusinessSuite.Application.CmsBuilder;
using GwsBusinessSuite.Application.Crm;
using GwsBusinessSuite.Application.GovernmentIntelligence;
using GwsBusinessSuite.Application.Growth;
using GwsBusinessSuite.Application.Wiki;
using GwsBusinessSuite.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace GwsBusinessSuite.Application.Automation;

public sealed partial class AutomationNodeRegistry(
    IAutomationHttpClient httpClient,
    IOllamaService? ollama = null,
    IAppDbContextFactory? dbContextFactory = null,
    // Resolved lazily inside ExecuteSetRowPropertyAsync, not injected directly: Wiki.IWikiDatabaseService
    // depends on IAutomationTriggerService, which depends on IAutomationExecutionService, which
    // depends on this registry - an eager constructor dependency here would be circular. A scope's
    // IServiceProvider is safe because by the time a node actually executes, this registry (and
    // everything above it in that chain) is already fully constructed.
    IServiceProvider? serviceProvider = null) : IAutomationNodeRegistry
{
    private static readonly IReadOnlyList<AutomationNodeDefinition> Definitions =
    [
        new("core.manualTrigger", 1, "Manual Trigger", "Starts when you select Run workflow.", "Triggers", "bi-play-circle-fill", true, ["main"], "{}"),
        new("core.webhookTrigger", 1, "Webhook Trigger", "Starts an active workflow from its public webhook path.", "Triggers", "bi-broadcast-pin", true, ["main"], "{\"path\":\"incoming-event\"}"),
        new("core.scheduleTrigger", 1, "Schedule Trigger", "Starts an active workflow at a recurring minute interval, or on a cron schedule. Set cronExpression (5 fields: minute hour day-of-month month day-of-week - '*', numbers, comma lists, 'N-M' ranges, and '*/S' steps only, e.g. \"0 9 * * 1\" for every Monday at 9am) to use cron instead of intervalMinutes; cronExpression wins if both are set.", "Triggers", "bi-clock-fill", true, ["main"], "{\"intervalMinutes\":60,\"cronExpression\":\"\"}"),
        new("ai.sentinelCommand", 1, "SentinelGPT Public News", "Run /news for a public topic with an active admin workflow owner. Returns answer and model fields for later steps.", "AI", "bi-stars", false, ["main"], "{\"command\":\"/news local transportation\"}", IsIdempotent: false),
        new("database.rowChangedTrigger", 1, "Database Row Changed", "Starts an active workflow when a row's properties change in a Sentinel database. Paste the database's id (visible in its Sentinel URL) into wikiDatabaseId. Optionally add a conditions array (each {propertyId, operator: equals|notEquals|contains|changedTo, value}, ANDed together) so the workflow only starts when the row's new values match - changedTo only matches when the value has just become that (a card entering a board column) - leave conditions empty/absent to fire on any change, as before. The trigger's output carries rowId, isNew, values, previousValues and parentRowId (set for a sub-item).", "Triggers", "bi-table", true, ["main"], "{\"wikiDatabaseId\":\"\",\"conditions\":[]}"),
        new("crm.dealStageChangedTrigger", 1, "CRM Deal Stage Changed", "Starts an active workflow when a CRM deal's pipeline stage changes. Leave toStage empty to fire on any stage change, or set it (e.g. \"Won\") to fire only when a deal reaches that stage.", "Triggers", "bi-graph-up-arrow", true, ["main"], "{\"toStage\":\"\"}"),
        new("cms.pagePublishedTrigger", 1, "CMS Page Published", "Starts an active workflow when a CMS page transitions from draft to published.", "Triggers", "bi-file-earmark-richtext", true, ["main"], "{}"),
        new("sentinel.chatPromptSubmittedTrigger", 1, "SentinelGPT Prompt Submitted", "Starts an active workflow immediately after a user sends a chat message to SentinelGPT. Runs in the background at lower priority than the chat itself, so it never delays or blocks that response.", "Triggers", "bi-chat-dots-fill", true, ["main"], "{}"),
        new("support.ticketCreatedTrigger", 1, "Support Ticket Created", "Starts an active workflow whenever a support ticket is opened, by a contact or by staff on their behalf.", "Triggers", "bi-life-preserver", true, ["main"], "{}"),
        new("support.ticketRepliedTrigger", 1, "Support Ticket Replied", "Starts an active workflow whenever a message is added to a support ticket, from either side of the conversation.", "Triggers", "bi-reply-fill", true, ["main"], "{}"),
        new("support.ticketSlaBreachedTrigger", 1, "Support Ticket SLA Breached", "Starts an active workflow once when a support ticket misses its first-response or resolution target.", "Triggers", "bi-alarm-fill", true, ["main"], "{}"),
        new("cms.formSubmittedTrigger", 1, "CMS Form Submitted", "Starts an active workflow whenever a visitor submits a public CMS form widget (e.g. a contact page). The trigger's output includes submissionId, pageId, siteId, slug, any mapped identity fields (email/fullName/company/phone), and the full raw field set.", "Triggers", "bi-envelope-paper-fill", true, ["main"], "{}"),
        new("news.articlesFoundTrigger", 1, "Media Watch Articles Found", "Starts an active workflow when a Media Watch refresh brings in new articles - once per refresh, carrying all of them (topicName, articleCount, and articles[] with title, url, source, publishedAt, summary). Set topicName to fire only for that topic (\"Top News\" is the All News pool); leave it empty for every topic.", "Triggers", "bi-newspaper", true, ["main"], "{\"topicName\":\"\"}"),
        new("bi.goalCrossedTrigger", 1, "BI Goal Crossed", "Starts an active workflow when a BI Dashboards chart with a goal crosses it - reaching a target, or going over a limit (checked hourly). Carries widgetTitle, owner, metric, total, goal, goalType (floor/ceiling), and goalMet. Set widgetTitle to fire only for that chart; leave it empty for every chart.", "Triggers", "bi-bullseye", true, ["main"], "{\"widgetTitle\":\"\"}"),
        new("civic.billStatusChangedTrigger", 1, "Civic Watch Bill Status Changed", "Starts an active workflow when a bill on the Civic Watch watchlist changes status (checked hourly). Carries bill, jurisdiction (ga/us), title, previousStatus, status, statusDate, and url. Set bill (e.g. \"HB 68\" or \"H.R. 1\") to fire only for that bill; leave it empty for every watched bill.", "Triggers", "bi-journal-check", true, ["main"], "{\"bill\":\"\"}"),
        new("wiki.pageChangedTrigger", 1, "Sentinel Page Changed", "Starts an active workflow when a specific Sentinel page's content changes (its blocks - not a metadata-only save like renaming or changing its icon). Paste the page's id (visible in its Sentinel URL) into wikiPageId. Like Database Row Changed, a save performed by this workflow's own wiki.createPage/wiki.appendBlock nodes never re-fires this trigger, so a workflow cannot loop against a page it also writes to.", "Triggers", "bi-file-earmark-text", true, ["main"], "{\"wikiPageId\":\"\"}"),
        new("database.setRowProperty", 1, "Set Database Row Property", "Sets one property on a Sentinel database row. Paste the database, row, and property ids and an optional {{ $json.path }} expression for the value. Never re-triggers a Database Row Changed workflow, so it cannot cause an automation loop - chaining a second workflow off this write is not supported.", "Actions", "bi-pencil-square", false, ["main"], "{\"wikiDatabaseId\":\"\",\"rowId\":\"{{ $json.rowId }}\",\"propertyId\":\"\",\"value\":\"\"}", IsIdempotent: false),
        new("database.addRow", 1, "Add Database Row", "Creates a new row in a Sentinel database. propertyValues maps property ids to values (string values support {{ $json.path }} expressions); parentRowId is optional and nests the new row as a sub-item. Like Set Database Row Property, this never re-triggers a Database Row Changed workflow.", "Actions", "bi-plus-square", false, ["main"], "{\"wikiDatabaseId\":\"\",\"parentRowId\":\"\",\"propertyValues\":{}}", IsIdempotent: false),
        new("database.completeSubItems", 1, "Complete Sub-items", "Marks every open sub-item of a Sentinel database row done - its Status set to the first option in the Complete group, as ticking it on a board does. Used by the board rule \"complete its sub-items\". Like Set Database Row Property, this never re-triggers a Database Row Changed workflow.", "Actions", "bi-check2-all", false, ["main"], "{\"wikiDatabaseId\":\"\",\"rowId\":\"{{ $json.rowId }}\"}", IsIdempotent: false),
        new("wiki.createPage", 1, "Sentinel: Create Page", "Creates a new Sentinel wiki page. title and blocksJson support {{ $json.path }} expressions; parentWikiPageId is optional (omit to create a top-level page) and, when set, requires this workflow's owner to have Edit access to that parent. Never re-triggers a Sentinel Page Changed workflow.", "Actions", "bi-file-earmark-plus", false, ["main"], "{\"title\":\"{{ $json.title }}\",\"parentWikiPageId\":\"\",\"blocksJson\":\"[]\"}", IsIdempotent: false),
        new("wiki.appendBlock", 1, "Sentinel: Append Block", "Appends one paragraph block to an existing Sentinel page. text supports {{ $json.path }} expressions. Requires this workflow's owner to have Edit access to the target page. Like Add Database Row, never re-triggers a Sentinel Page Changed workflow.", "Actions", "bi-file-earmark-text", false, ["main"], "{\"wikiPageId\":\"\",\"text\":\"{{ $json.text }}\"}", IsIdempotent: false),
        new("wiki.updatePage", 1, "Sentinel: Update Page", "Replaces an existing Sentinel page's entire body with new content. blocksJson is the page's complete new block array (the same shape wiki.createPage accepts) and replaces everything currently on the page - use wiki.appendBlock instead if you only want to add to what's already there. title is optional; leave it blank to keep the page's current title. Requires this workflow's owner to have Edit access to the target page. Never re-triggers a Sentinel Page Changed workflow.", "Actions", "bi-file-earmark-arrow-up", false, ["main"], "{\"wikiPageId\":\"\",\"title\":\"\",\"blocksJson\":\"[]\"}", IsIdempotent: false),
        new("wiki.findPages", 1, "Sentinel: Find Pages", "Searches Sentinel pages and databases by keyword and meaning (the same hybrid keyword + semantic search behind the top Quick Find bar and SentinelGPT's own search tool). query supports {{ $json.path }} expressions. Results are limited to what this workflow's owner can already view - read-only, has no side effects.", "Data", "bi-search", false, ["main"], "{\"query\":\"{{ $json.query }}\",\"limit\":10}"),
        new("wiki.recentChanges", 1, "Sentinel: Recent Changes", "Lists the Sentinel pages changed in the last `days` days (1-90) that this workflow's owner can view, newest first. Outputs pages, a one-line summary, and blocksJson ready for Sentinel: Create Page. Read-only - also usable as an AI Agent tool.", "Data", "bi-clock-history", false, ["main"], "{\"days\":7}"),
        new("wiki.stalePages", 1, "Sentinel: Stale Pages", "Lists owned Sentinel pages not edited in `days` days that this workflow's owner can view. With nudgeOwners true, sends each page owner one Sentinel bell notification about their stale pages (at most once per `days` window). Outputs pages, summary and nudged.", "Data", "bi-hourglass-split", false, ["main"], "{\"days\":180,\"nudgeOwners\":false}", IsIdempotent: false),
        new("wiki.orphanPages", 1, "Sentinel: Orphan Pages", "Lists top-level Sentinel pages that no page links to (up to `limit`, max 50) that this workflow's owner can view, each with up to three related pages to link it from. Outputs pages, summary and blocksJson (a to-do list) for Sentinel: Create Page. Read-only - also usable as an AI Agent tool.", "Data", "bi-diagram-3", false, ["main"], "{\"limit\":20}"),
        new("automation.subWorkflow", 1, "Execute Workflow", "Runs another published workflow to completion and returns its output. The child must not pause on a Wait or Approval node. workflowId is the id shown in the target workflow's URL.", "Flow", "bi-diagram-3", false, ["main"], "{\"workflowId\":\"\"}", IsIdempotent: false),
        new("core.notify", 1, "Notify", "Sends an email to a person. to/subject/message support {{ $json.path }} expressions. For webhook-style alerts, use HTTP Request instead - this node is specifically for email.", "Actions", "bi-envelope-fill", false, ["main"], "{\"to\":\"\",\"subject\":\"GWS Automation Notification\",\"message\":\"{{ $json }}\"}", IsIdempotent: false),
        new("crm.setDealStage", 1, "CRM: Set Deal Stage", "Moves a CRM deal to a new pipeline stage. dealId and stage support {{ $json.path }} expressions.", "Actions", "bi-graph-up-arrow", false, ["main"], "{\"dealId\":\"{{ $json.dealId }}\",\"stage\":\"\"}", IsIdempotent: false),
        new("crm.saveContact", 1, "CRM: Save Contact", "Creates or updates a CRM contact. contactId is optional (omit to create); other fields support {{ $json.path }} expressions.", "Actions", "bi-person-lines-fill", false, ["main"], "{\"contactId\":\"\",\"fullName\":\"{{ $json.fullName }}\",\"email\":\"{{ $json.email }}\",\"company\":\"\",\"status\":\"Lead\"}", IsIdempotent: false),
        new("cms.savePage", 1, "CMS: Save Page", "Creates or updates a CMS page on a site. pageId is optional (omit to create); other fields support {{ $json.path }} expressions.", "Actions", "bi-file-earmark-richtext", false, ["main"], "{\"siteId\":\"\",\"pageId\":\"\",\"title\":\"{{ $json.title }}\",\"blocksJson\":\"[]\"}", IsIdempotent: false),
        new("growth.publishSocialPost", 1, "Growth: Publish Social Post", "Publishes an already-drafted social post (see Growth Studio's post composer for creating the draft). postId supports {{ $json.path }} expressions.", "Actions", "bi-send-fill", false, ["main"], "{\"postId\":\"{{ $json.postId }}\"}", IsIdempotent: false),
        new("growth.socialPostPublishedTrigger", 1, "Growth: Social Post Published", "Starts an active workflow when a Growth Studio social post finishes publishing. Set network (Facebook, X, or LinkedIn) to filter, or leave blank for all networks.", "Triggers", "bi-broadcast", true, ["main"], "{\"network\":\"\"}"),
        new("cj.listOffers", 1, "CJ: List Affiliate Offers", "Queries synced CJ affiliate offers filtered by optional query and network. Read-only.", "Data", "bi-bag-check", false, ["main"], "{\"query\":\"\",\"network\":\"\",\"limit\":20}"),
        new("cj.createPlacement", 1, "CJ: Create Article Placement", "Attaches a CJ affiliate offer placement to an existing blog article.", "Actions", "bi-tag-fill", false, ["main"], "{\"articleId\":\"{{ $json.articleId }}\",\"offerId\":\"{{ $json.offerId }}\",\"slotToken\":\"inline-1\",\"callToActionText\":\"Explore Offer\"}", IsIdempotent: false),
        new("storage.listMedia", 1, "Storage: List Media Assets", "Lists assets stored in the GWS Media Library filtered by optional query. Read-only.", "Data", "bi-images", false, ["main"], "{\"query\":\"\",\"limit\":20}"),
        new("storage.saveMedia", 1, "Storage: Save Media Asset", "Uploads a validated base64 image into the GWS Media Library (respecting upload limits and file signature checks).", "Actions", "bi-cloud-upload", false, ["main"], "{\"fileName\":\"image.png\",\"contentBase64\":\"{{ $json.contentBase64 }}\",\"altText\":\"\"}", IsIdempotent: false),
        new("core.set", 1, "Set Fields", "Adds or replaces JSON fields using literal values or expressions.", "Data", "bi-braces", false, ["main"], "{\"values\":{\"message\":\"Hello from GWS\"}}"),
        new("core.if", 1, "If", "Routes an item to the true or false output.", "Flow", "bi-signpost-split-fill", false, ["true", "false"], "{\"left\":\"{{ $json.enabled }}\",\"operator\":\"equals\",\"right\":\"true\"}"),
        new("civic.extractEvents", 1, "Extract Events",
            "Pulls schema.org Event listings out of fetched HTML - point HTTP Request at any public events page and feed its body in here.",
            "Data", "bi-calendar-range", false, ["main"],
            "{\"html\":\"{{ $json.body }}\",\"includeOnline\":false,\"maxMiles\":0,\"limit\":50}"),
        new("threatintel.knownExploited", 1, "Known Exploited Vulnerabilities",
            "Lists CVEs that CISA added to its Known Exploited Vulnerabilities catalog in the last sinceDays days (0 = today, UTC), newest first, as vulnerabilities plus vulnerabilityCount. Pair with a Schedule Trigger, an If on vulnerabilityCount, and Notify for an alert whenever CISA adds one. Read-only.",
            "Data", "bi-bug", false, ["main"], "{\"sinceDays\":1,\"limit\":25}"),
        new("threatintel.lookupCve", 1, "Look Up CVE",
            "Adds a cve object for one CVE id: NVD description and CVSS score, FIRST EPSS exploit probability, and whether it is on CISA's exploited list. cveId supports {{ $json.path }} expressions. Read-only.",
            "Data", "bi-shield-exclamation", false, ["main"], "{\"cveId\":\"{{ $json.cveId }}\"}"),
        new("threatintel.checkIndicator", 1, "Check Domain / IP Exposure",
            "Adds an indicator object for a domain or IP. For an IP: open ports and known CVEs (Shodan InternetDB), Tor exit node, Spamhaus DROP listing. For a domain: hostnames in certificate logs, recent urlscan.io scans, first/last Wayback Machine snapshot. target supports {{ $json.path }} expressions. Read-only.",
            "Data", "bi-radar", false, ["main"], "{\"target\":\"{{ $json.target }}\"}"),
        new("core.httpRequest", 1, "HTTP Request", "Calls an HTTP API and returns status, headers, and response data.", "Actions", "bi-globe2", false, ["main"], "{\"method\":\"GET\",\"url\":\"https://example.com\",\"headers\":{},\"body\":\"\"}", IsIdempotent: false),
        new("core.splitOut", 1, "Split Out", "Emits one item for each value in an array field.", "Data", "bi-distribute-vertical", false, ["main"], "{\"field\":\"items\",\"includeSource\":false}"),
        new("core.batch", 1, "Batch Items", "Groups an input array into smaller batches.", "Flow", "bi-collection", false, ["main"], "{\"field\":\"items\",\"batchSize\":10}"),
        new("core.merge", 1, "Merge", "Waits for labeled inputs and combines them into one item.", "Flow", "bi-bezier2", false, ["main"], "{}"),
        new("core.limit", 1, "Limit", "Keeps the first or last items from an array.", "Data", "bi-funnel", false, ["main"], "{\"field\":\"items\",\"maxItems\":10,\"keep\":\"first\"}"),
        new("core.sort", 1, "Sort", "Sorts an array by a JSON field.", "Data", "bi-sort-down", false, ["main"], "{\"field\":\"items\",\"sortBy\":\"name\",\"direction\":\"ascending\"}"),
        new("core.removeDuplicates", 1, "Remove Duplicates", "Removes repeated array items using a selected field.", "Data", "bi-intersect", false, ["main"], "{\"field\":\"items\",\"compareBy\":\"id\"}"),
        new("core.template", 1, "Template", "Builds formatted text from the current JSON item.", "Data", "bi-file-text", false, ["main"], "{\"outputField\":\"text\",\"template\":\"Hello {{ $json.name }}\"}"),
        new(AutomationCodeStep.TypeKey, 1, "Code", "Runs a short JavaScript function body on the item: read $json (and $node(\"Name\")), return an object, or an array to split it into several items. Runs sandboxed: no network, files or timers, at most 3 seconds.", "Data", "bi-code-slash", false, ["main"],
            "{\"code\":\"// $json is this step's input; return the output.\\nconst total = ($json.price || 0) * ($json.qty || 1);\\nreturn { ...$json, total };\"}"),
        new("core.dateTime", 1, "Date & Time", "Adds the current UTC time in ISO and Unix formats.", "Data", "bi-calendar3", false, ["main"], "{\"outputField\":\"timestamp\"}"),
        new("core.noOp", 1, "No Operation", "Passes input through unchanged for layout and debugging.", "Flow", "bi-arrow-right-circle", false, ["main"], "{}"),
        new("core.stopError", 1, "Stop and Error", "Stops the workflow with a configured error message.", "Flow", "bi-exclamation-octagon", false, ["main"], "{\"message\":\"Workflow stopped\"}"),
        new("core.wait", 1, "Wait", "Pauses the workflow until a duration, timestamp, or resume webhook.", "Flow", "bi-hourglass-split", false, ["main"], "{\"mode\":\"duration\",\"durationMs\":60000,\"timestamp\":null}"),
        new("core.approval", 1, "Approval", "Pauses the workflow for a human decision.", "Flow", "bi-person-check", false, ["approved", "rejected"], "{\"message\":\"Approve this step?\",\"timeoutHours\":0}"),
        new(
            "ai.modelAdvisor",
            1,
            "Model Adviser",
            "Asks an installed Ollama model for bounded specialist advice and appends it to the workflow item.",
            "AI",
            "bi-cpu-fill",
            false,
            ["main"],
            "{\"model\":\"qwen2.5-coder\",\"role\":\"Review the request as a senior .NET and C# engineer. Identify correctness, security, testing, and architecture concerns.\",\"promptPath\":\"prompt\",\"outputField\":\"qwenAdvice\"}"),
        new(
            "ai.allInstalledModelsAdvisor",
            1,
            "All Installed Models Adviser",
            "Discovers every Ollama model installed on this server (excluding excludeModel, default \"sentinelgpt\") and asks each one, in turn, for bounded specialist advice - unlike Model Adviser, no model name is hardcoded, so newly pulled models are picked up automatically. Capped at maxModels (default 3) to bound how long a single run takes.",
            "AI",
            "bi-cpu-fill",
            false,
            ["main"],
            "{\"role\":\"Review the request as an independent specialist. Identify correctness, security, testing, and architecture concerns.\",\"promptPath\":\"prompt\",\"excludeModel\":\"sentinelgpt\",\"maxModels\":3}"),
        new(
            "ai.sentinelSynthesize",
            1,
            "SentinelGPT Synthesize",
            "Uses SentinelGPT to reconcile specialist advice into one evidence-aware proposed lesson.",
            "AI",
            "bi-stars",
            false,
            ["main"],
            "{\"model\":\"sentinelgpt\",\"promptPath\":\"prompt\",\"answerField\":\"sentinelAnswer\"}"),
        new(
            "ai.saveApprovedLesson",
            1,
            "Save Approved Lesson",
            "Stores a human-approved SentinelGPT answer as reusable learning memory. Rejected or unapproved items are not stored.",
            "AI",
            "bi-journal-check",
            false,
            ["main"],
            "{\"promptPath\":\"prompt\",\"answerPath\":\"sentinelAnswer\"}"),
        new(
            "slack.sendMessage",
            1,
            "Slack: Send Message",
            "Posts a message to a Slack channel using a connected Slack OAuth credential.",
            "Connectors",
            "bi-slack",
            false,
            ["main"],
            "{\"channel\":\"#general\",\"text\":\"Hello from GWS Automation\"}",
            IsIdempotent: false),
        new(
            "gmail.sendEmail",
            1,
            "Gmail: Send Email",
            "Sends an email through a connected Google OAuth credential's Gmail account.",
            "Connectors",
            "bi-envelope-at-fill",
            false,
            ["main"],
            "{\"to\":\"\",\"subject\":\"\",\"body\":\"\"}",
            IsIdempotent: false),
        new(
            "calendar.createEvent",
            1,
            "Google Calendar: Create Event",
            "Creates an event on a connected Google OAuth credential's calendar.",
            "Connectors",
            "bi-calendar-plus-fill",
            false,
            ["main"],
            "{\"calendarId\":\"primary\",\"summary\":\"\",\"description\":\"\",\"startsAt\":\"\",\"durationMinutes\":30}",
            IsIdempotent: false),
        new(
            "ai.agent",
            1,
            "AI Agent",
            "Given a goal, autonomously calls other node types in a loop through a local Ollama model until it finishes or hits the step limit. Only node types listed in allowedTools may ever be called - every step (tool, parameters, result) is recorded in the output for audit. Any credential attached to this node is reused for every tool call it makes.",
            "AI",
            "bi-robot",
            false,
            ["main"],
            "{\"model\":\"qwen2.5-coder\",\"goal\":\"\",\"allowedTools\":[],\"maxSteps\":5,\"outputField\":\"agentResult\"}",
            IsIdempotent: false),
    ];

    public IReadOnlyList<AutomationNodeDefinition> ListDefinitions() => Definitions;

    public AutomationNodeDefinition? Find(string typeKey, int version = 1) => Definitions.FirstOrDefault(
        definition => definition.Version == version && definition.TypeKey.Equals(typeKey, StringComparison.OrdinalIgnoreCase));

    public bool HasRealSideEffect(string typeKey, int version = 1) =>
        Find(typeKey, version) is { IsIdempotent: false } || typeKey.StartsWith("ai.", StringComparison.Ordinal);

    public async Task<AutomationNodeRunResult> ExecuteAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? credentialJson,
        string? workflowOwnerUsername = null,
        IReadOnlySet<Guid>? subWorkflowChain = null,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName = null,
        bool allowDownstreamTriggers = false,
        bool isDryRun = false,
        IReadOnlyDictionary<Guid, string>? historicalOutputByNodeId = null,
        CancellationToken cancellationToken = default)
    {
        if (isDryRun && HasRealSideEffect(node.TypeKey, node.TypeVersion))
        {
            if (historicalOutputByNodeId is null || !historicalOutputByNodeId.TryGetValue(node.Id, out var historicalOutputJson))
            {
                throw new InvalidOperationException(
                    $"\"{node.Name}\" has no recorded output from the original run to simulate - it may be new or " +
                    "changed since then, so time-travel replay can't safely dry-run it.");
            }
            JsonElement historicalOutput;
            try { historicalOutput = JsonDocument.Parse(string.IsNullOrWhiteSpace(historicalOutputJson) ? "{}" : historicalOutputJson).RootElement.Clone(); }
            catch (JsonException) { historicalOutput = JsonDocument.Parse("{}").RootElement.Clone(); }
            return SingleOutput("main", historicalOutput);
        }

        // F-343 connection allow-list (03-12-26): with Automation:ConnectorAllowlist set, only the
        // connector nodes it names run here.
        if (serviceProvider?.GetService(typeof(AutomationConnectorAllowlist)) is AutomationConnectorAllowlist allowlist
            && Definitions.FirstOrDefault(definition => definition.TypeKey == node.TypeKey) is { Category: "Connectors" } connector
            && !allowlist.Allows(node.TypeKey))
            throw new InvalidOperationException($"\"{node.Name}\" uses the {connector.DisplayName} connector, which this server doesn't allow (Automation:ConnectorAllowlist).");

        // ai.* nodes run on whatever Ollama this server has, light mode included (Grant,
        // 2026-10-09) - on the production droplet that's the small llama3.2 set only.

        return node.TypeKey switch
        {
            "core.manualTrigger" => SingleOutput("main", input),
            "core.webhookTrigger" => SingleOutput("main", input),
            "core.scheduleTrigger" => SingleOutput("main", input),
            "database.rowChangedTrigger" => SingleOutput("main", input),
            "crm.dealStageChangedTrigger" => SingleOutput("main", input),
            "cms.pagePublishedTrigger" => SingleOutput("main", input),
            "sentinel.chatPromptSubmittedTrigger" => SingleOutput("main", input),
            "support.ticketCreatedTrigger" => SingleOutput("main", input),
            "support.ticketRepliedTrigger" => SingleOutput("main", input),
            "support.ticketSlaBreachedTrigger" => SingleOutput("main", input),
            "cms.formSubmittedTrigger" => SingleOutput("main", input),
            "news.articlesFoundTrigger" => SingleOutput("main", input),
            "bi.goalCrossedTrigger" => SingleOutput("main", input),
            "civic.billStatusChangedTrigger" => SingleOutput("main", input),
            "wiki.pageChangedTrigger" => SingleOutput("main", input),
            "growth.socialPostPublishedTrigger" => SingleOutput("main", input),
            "cj.listOffers" => await ExecuteCjListOffersAsync(node, input, nodeOutputsByName, cancellationToken),
            "cj.createPlacement" => await ExecuteCjCreatePlacementAsync(node, input, nodeOutputsByName, cancellationToken),
            "storage.listMedia" => await ExecuteStorageListMediaAsync(node, input, nodeOutputsByName, cancellationToken),
            "storage.saveMedia" => await ExecuteStorageSaveMediaAsync(node, input, nodeOutputsByName, cancellationToken),
            "database.setRowProperty" => await ExecuteSetRowPropertyAsync(node, input, workflowOwnerUsername, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "database.addRow" => await ExecuteAddRowAsync(node, input, workflowOwnerUsername, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "database.completeSubItems" => await ExecuteCompleteSubItemsAsync(node, input, workflowOwnerUsername, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "wiki.createPage" => await ExecuteWikiCreatePageAsync(node, input, workflowOwnerUsername, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "wiki.appendBlock" => await ExecuteWikiAppendBlockAsync(node, input, workflowOwnerUsername, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "wiki.updatePage" => await ExecuteWikiUpdatePageAsync(node, input, workflowOwnerUsername, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "wiki.findPages" => await ExecuteWikiFindPagesAsync(node, input, workflowOwnerUsername, nodeOutputsByName, cancellationToken),
            "wiki.recentChanges" or "wiki.stalePages" or "wiki.orphanPages" => await ExecuteCaretakerAsync(node, input, workflowOwnerUsername, cancellationToken),
            "automation.subWorkflow" => await ExecuteSubWorkflowAsync(node, input, subWorkflowChain, cancellationToken),
            "core.notify" => await ExecuteNotifyAsync(node, input, nodeOutputsByName, cancellationToken),
            "crm.setDealStage" => await ExecuteCrmSetDealStageAsync(node, input, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "crm.saveContact" => await ExecuteCrmSaveContactAsync(node, input, nodeOutputsByName, cancellationToken),
            "cms.savePage" => await ExecuteCmsSavePageAsync(node, input, nodeOutputsByName, allowDownstreamTriggers, cancellationToken),
            "growth.publishSocialPost" => await ExecuteGrowthPublishSocialPostAsync(node, input, nodeOutputsByName, cancellationToken),
            "core.set" => ExecuteSet(node, input, nodeOutputsByName),
            "core.if" => ExecuteIf(node, input, nodeOutputsByName),
            "core.httpRequest" => await ExecuteHttpAsync(node, input, credentialJson, nodeOutputsByName, cancellationToken),
            "civic.extractEvents" => ExecuteExtractEvents(node, input, nodeOutputsByName),
            "threatintel.knownExploited" => await ExecuteKnownExploitedAsync(node, input, cancellationToken),
            "threatintel.lookupCve" => await ExecuteLookupCveAsync(node, input, nodeOutputsByName, cancellationToken),
            "threatintel.checkIndicator" => await ExecuteCheckIndicatorAsync(node, input, nodeOutputsByName, cancellationToken),
            "core.splitOut" => ExecuteSplitOut(node, input),
            "core.batch" => ExecuteBatch(node, input),
            "core.merge" => SingleOutput("main", input),
            "core.limit" => ExecuteLimit(node, input),
            "core.sort" => ExecuteSort(node, input),
            "core.removeDuplicates" => ExecuteRemoveDuplicates(node, input),
            "core.template" => ExecuteTemplate(node, input, nodeOutputsByName),
            AutomationCodeStep.TypeKey => await ExecuteCodeAsync(node, input, nodeOutputsByName, cancellationToken),
            "core.dateTime" => ExecuteDateTime(node, input),
            "core.noOp" => SingleOutput("main", input),
            "core.stopError" => throw new InvalidOperationException(ResolveText(ParseObject(node.ParametersJson, node.Name)["message"]?.GetValue<string>() ?? "Workflow stopped.", input, nodeOutputsByName)),
            "core.wait" or "core.approval" => throw new InvalidOperationException($"{node.Name} must be paused and resumed by the execution engine, not called directly."),
            "ai.modelAdvisor" => await ExecuteModelAdvisorAsync(node, input, cancellationToken),
            "ai.allInstalledModelsAdvisor" => await ExecuteAllInstalledModelsAdvisorAsync(node, input, cancellationToken),
            "ai.sentinelSynthesize" => await ExecuteSentinelSynthesisAsync(node, input, cancellationToken),
            "ai.saveApprovedLesson" => await ExecuteSaveApprovedLessonAsync(node, input, cancellationToken),
            "slack.sendMessage" => await ExecuteSlackSendMessageAsync(node, input, credentialJson, nodeOutputsByName, cancellationToken),
            "gmail.sendEmail" => await ExecuteGmailSendEmailAsync(node, input, credentialJson, nodeOutputsByName, cancellationToken),
            "calendar.createEvent" => await ExecuteCalendarCreateEventAsync(node, input, credentialJson, nodeOutputsByName, cancellationToken),
            "ai.agent" => await ExecuteAgentAsync(node, input, credentialJson, cancellationToken),
            "ai.sentinelCommand" => await ExecuteSentinelCommandAsync(node, workflowOwnerUsername, cancellationToken),
            _ => throw new InvalidOperationException($"Node type '{node.TypeKey}' is not executable.")
        };
    }

    private async Task<AutomationNodeRunResult> ExecuteModelAdvisorAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        CancellationToken cancellationToken)
    {
        var ai = ollama ?? throw new InvalidOperationException("Ollama is not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var model = RequireSafeModelName(parameters["model"]?.GetValue<string>(), node.Name);
        var role = parameters["role"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(role))
            throw new InvalidOperationException($"{node.Name} requires a specialist role.");
        var promptPath = parameters["promptPath"]?.GetValue<string>()?.Trim() ?? "prompt";
        var outputField = RequireSafeFieldName(parameters["outputField"]?.GetValue<string>() ?? "advice", node.Name);
        var prompt = FindString(source, promptPath)
            ?? throw new InvalidOperationException($"{node.Name} could not find a non-empty prompt at '{promptPath}'.");

        var systemPrompt =
            $"{role} Return independent advisory analysis, not a final user-facing answer. " +
            "Challenge unsupported assumptions. Separate verified facts from inference. " +
            "Never claim that an action ran. Keep the response under 700 words and do not request or reveal secrets.";
        var advice = (await ai.GenerateAsync(
            model,
            systemPrompt,
            $"REQUEST:\n{LimitText(prompt, 12_000)}\n\nWORKFLOW CONTEXT:\n{LimitText(source.ToJsonString(), 12_000)}",
            cancellationToken)).Trim();
        if (advice.Length == 0) throw new InvalidOperationException($"{model} returned empty specialist advice.");

        var output = source.DeepClone().AsObject();
        output[outputField] = LimitText(advice, 8_000);
        output[$"{outputField}Model"] = model;
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    // Same output shape as N copies of ai.modelAdvisor (advisor1Advice/advisor1Model,
    // advisor2Advice/advisor2Model, ...) so it plugs straight into ai.sentinelSynthesize's
    // existing FindPropertiesEndingWith(source, "Advice") without that method needing to know
    // this node exists. Runs models sequentially rather than in parallel - OllamaWorkloadScheduler
    // only ever lets one Ollama call run at a time app-wide, so parallel calls here would just
    // queue behind each other anyway for no benefit, with more complexity.
    private async Task<AutomationNodeRunResult> ExecuteAllInstalledModelsAdvisorAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        CancellationToken cancellationToken)
    {
        var ai = ollama ?? throw new InvalidOperationException("Ollama is not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var role = parameters["role"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(role))
            throw new InvalidOperationException($"{node.Name} requires a specialist role.");
        var promptPath = parameters["promptPath"]?.GetValue<string>()?.Trim() ?? "prompt";
        var excludeModel = parameters["excludeModel"]?.GetValue<string>()?.Trim();
        excludeModel = string.IsNullOrWhiteSpace(excludeModel) ? "sentinelgpt" : excludeModel;
        var maxModels = Math.Clamp(parameters["maxModels"]?.GetValue<int>() ?? 3, 1, 10);
        var prompt = FindString(source, promptPath)
            ?? throw new InvalidOperationException($"{node.Name} could not find a non-empty prompt at '{promptPath}'.");

        var installedModels = await ai.ListModelsAsync(cancellationToken);
        var candidateModels = installedModels
            .Where(model => !string.IsNullOrWhiteSpace(model) && !IsSameModel(model, excludeModel))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxModels)
            .ToList();

        var output = source.DeepClone().AsObject();
        if (candidateModels.Count == 0)
        {
            output["advisorModelsUsed"] = new JsonArray();
            return SingleOutput("main", JsonSerializer.SerializeToElement(output));
        }

        var systemPrompt =
            $"{role} Return independent advisory analysis, not a final user-facing answer. " +
            "Challenge unsupported assumptions. Separate verified facts from inference. " +
            "Never claim that an action ran. Keep the response under 700 words and do not request or reveal secrets.";
        var workflowContext = LimitText(source.ToJsonString(), 12_000);
        var requestText = LimitText(prompt, 12_000);
        var usedModels = new JsonArray();
        for (var i = 0; i < candidateModels.Count; i++)
        {
            var model = RequireSafeModelName(candidateModels[i], node.Name);
            var advice = (await ai.GenerateAsync(
                model,
                systemPrompt,
                $"REQUEST:\n{requestText}\n\nWORKFLOW CONTEXT:\n{workflowContext}",
                cancellationToken)).Trim();
            // One model returning nothing (or erroring - GenerateAsync itself would throw and
            // abort the whole node, which is fine) shouldn't be treated differently from it just
            // having less to say; skip it rather than failing the entire fan-out over one model.
            if (advice.Length == 0) continue;

            var ordinal = i + 1;
            output[$"advisor{ordinal}Advice"] = LimitText(advice, 8_000);
            output[$"advisor{ordinal}Model"] = model;
            usedModels.Add(model);
        }

        if (usedModels.Count == 0)
            throw new InvalidOperationException($"{node.Name} found no installed model (besides {excludeModel}) that returned advice.");

        output["advisorModelsUsed"] = usedModels;
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    // Ollama treats a bare model name and its ":latest" tag as the same model, so
    // "sentinelgpt" must exclude "sentinelgpt:latest" too - compare only the part before ':'.
    private static bool IsSameModel(string model, string other) =>
        string.Equals(model.Split(':')[0].Trim(), other.Split(':')[0].Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task<AutomationNodeRunResult> ExecuteSentinelSynthesisAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        CancellationToken cancellationToken)
    {
        var ai = ollama ?? throw new InvalidOperationException("Ollama is not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var model = RequireSafeModelName(parameters["model"]?.GetValue<string>() ?? "sentinelgpt", node.Name);
        var promptPath = parameters["promptPath"]?.GetValue<string>()?.Trim() ?? "prompt";
        var answerField = RequireSafeFieldName(parameters["answerField"]?.GetValue<string>() ?? "sentinelAnswer", node.Name);
        var prompt = FindStringRecursive(source, promptPath)
            ?? throw new InvalidOperationException($"{node.Name} could not find a non-empty prompt at '{promptPath}'.");
        var advice = FindPropertiesEndingWith(source, "Advice")
            .Select(item => $"{item.Key}:\n{item.Value}")
            .ToList();
        if (advice.Count == 0)
            throw new InvalidOperationException($"{node.Name} requires at least one specialist advice field.");

        var systemPrompt =
            "You are SentinelGPT acting as the final judge. Reconcile the specialist opinions, but do not treat them as factual sources. " +
            "Prefer supplied verified evidence, identify disagreements, correct faulty premises, and produce the strongest practical answer. " +
            "Do not claim that any application action succeeded. Keep the answer under 1,200 words.";
        var combinedAdvice = string.Join("\n\n", advice);
        var answer = (await ai.GenerateAsync(
            model,
            systemPrompt,
            $"ORIGINAL REQUEST:\n{LimitText(prompt, 12_000)}\n\nSPECIALIST ADVICE:\n{LimitText(combinedAdvice, 16_000)}",
            cancellationToken)).Trim();
        if (answer.Length == 0) throw new InvalidOperationException("SentinelGPT returned an empty synthesis.");

        var output = source.DeepClone().AsObject();
        output["prompt"] = prompt;
        output[answerField] = LimitText(answer, 12_000);
        output[$"{answerField}Model"] = model;
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteSaveApprovedLessonAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        CancellationToken cancellationToken)
    {
        var factory = dbContextFactory
            ?? throw new InvalidOperationException("Learning-memory storage is not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var approved = ResolveNode(source, "_approval.approved")?.GetValue<bool>() == true;
        var output = source.DeepClone().AsObject();
        if (!approved)
        {
            output["learningMemory"] = new JsonObject { ["saved"] = false, ["reason"] = "Human approval is required." };
            return SingleOutput("main", JsonSerializer.SerializeToElement(output));
        }

        var promptPath = parameters["promptPath"]?.GetValue<string>()?.Trim() ?? "prompt";
        var answerPath = parameters["answerPath"]?.GetValue<string>()?.Trim() ?? "sentinelAnswer";
        var prompt = FindStringRecursive(source, promptPath)
            ?? throw new InvalidOperationException($"{node.Name} could not find the lesson prompt.");
        var answer = FindStringRecursive(source, answerPath)
            ?? throw new InvalidOperationException($"{node.Name} could not find the approved lesson answer.");
        var now = DateTimeOffset.UtcNow;
        var lesson = new SentinelAiRun
        {
            ConversationId = Guid.NewGuid(),
            Action = "teacherWorkflow",
            Instruction = LimitText(prompt, 12_000),
            Output = LimitText(answer, 24_000),
            Status = SentinelAiRunStatuses.Approved,
            Model = "sentinelgpt",
            ReviewedAt = now,
            ReviewedBy = "workflow-approval",
            CreatedAt = now,
            CreatedBy = "sentinel-learning-workflow",
            CitationsJson = "[]"
        };
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.SentinelAiRuns.Add(lesson);
        await db.SaveChangesAsync(cancellationToken);
        output["learningMemory"] = new JsonObject
        {
            ["saved"] = true,
            ["lessonId"] = lesson.Id.ToString(),
            ["savedAt"] = now.ToString("O")
        };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteSetRowPropertyAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var wikiDatabaseService = serviceProvider?.GetService(typeof(IWikiDatabaseService)) as IWikiDatabaseService
            ?? throw new InvalidOperationException("Database writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var wikiDatabaseId = ParseRequiredGuid(parameters["wikiDatabaseId"]?.GetValue<string>(), node.Name, "wikiDatabaseId");
        var rowIdText = ResolveText(parameters["rowId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var rowId = ParseRequiredGuid(rowIdText, node.Name, "rowId");
        var propertyId = ParseRequiredGuid(parameters["propertyId"]?.GetValue<string>(), node.Name, "propertyId");
        var value = ResolveText(parameters["value"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);

        // This node can write to ANY Sentinel database/row by id, with no ownership or scoping
        // check - previously contained only by both Automation and Wiki being AdminOnly routes
        // (an Admin using this node could already do the same edit directly). Wiki now admits
        // Author/Contributor accounts too (SentinelAccessService.CanAccessAsync gates what they
        // can open/edit there), so this node needed the same real check rather than continuing
        // to bypass it - an Admin-authored workflow still has unrestricted access (Admins
        // aren't subject to SentinelResourcePermission grants anywhere else either), but a
        // Contributor's workflow is now held to the same per-resource Edit access they'd need
        // through the Wiki UI itself.
        await EnsureCanEditDatabaseAsync(wikiDatabaseId, workflowOwnerUsername, node.Name, cancellationToken);

        // F-515: evaluate "=formula" automation values against the target row's properties.
        if (SentinelCanvasFormulas.IsFormulaValue(value))
        {
            var database = await wikiDatabaseService.GetDatabaseAsync(wikiDatabaseId, cancellationToken);
            var targetRow = database?.Rows.FirstOrDefault(r => r.Id == rowId);
            if (database is not null && targetRow is not null)
            {
                var rowValues = WikiPropertyValues.ParseObject(targetRow.PropertyValuesJson);
                value = SentinelCanvasFormulas.EvaluateAutomationValue(
                    value, database.Properties.ToList(), rowValues, workflowOwnerUsername ?? "automation-engine");
            }
        }

        // "automation-engine" (see WikiDatabaseService.SaveRowAsync) is the actor that skips
        // re-firing database.rowChangedTrigger, preventing an automation loop. When the
        // workflow has explicitly opted in (AllowDownstreamAutomationTriggers), use a
        // different actor instead so the trigger DOES fire for downstream automations -
        // WikiDatabaseService's actor check only special-cases the literal string
        // "automation-engine", so any other value already gets this for free.
        await wikiDatabaseService.SaveInlineCellAsync(
            wikiDatabaseId, rowId, propertyId, value, ChainingActor(allowDownstreamTriggers), cancellationToken);

        var output = source.DeepClone().AsObject();
        output["databaseWrite"] = new JsonObject
        {
            ["saved"] = true,
            ["wikiDatabaseId"] = wikiDatabaseId.ToString(),
            ["rowId"] = rowId.ToString(),
            ["propertyId"] = propertyId.ToString()
        };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteCompleteSubItemsAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var boards = serviceProvider?.GetService(typeof(Boards.IKanbanBoardService)) as Boards.IKanbanBoardService
            ?? throw new InvalidOperationException("Database writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);
        var wikiDatabaseId = ParseRequiredGuid(parameters["wikiDatabaseId"]?.GetValue<string>(), node.Name, "wikiDatabaseId");
        var rowId = ParseRequiredGuid(ResolveText(parameters["rowId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName), node.Name, "rowId");
        // Same access model and actor rule as Set Database Row Property.
        await EnsureCanEditDatabaseAsync(wikiDatabaseId, workflowOwnerUsername, node.Name, cancellationToken);

        var completed = await boards.CompleteSubItemsAsync(wikiDatabaseId, rowId, ChainingActor(allowDownstreamTriggers), cancellationToken);
        var output = source.DeepClone().AsObject();
        output["subItemsCompleted"] = completed;
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteAddRowAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var wikiDatabaseService = serviceProvider?.GetService(typeof(IWikiDatabaseService)) as IWikiDatabaseService
            ?? throw new InvalidOperationException("Database writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var wikiDatabaseId = ParseRequiredGuid(parameters["wikiDatabaseId"]?.GetValue<string>(), node.Name, "wikiDatabaseId");
        // Same access model as Set Database Row Property - see EnsureCanEditDatabaseAsync's own
        // comment for why an Admin-authored workflow bypasses this while others don't.
        await EnsureCanEditDatabaseAsync(wikiDatabaseId, workflowOwnerUsername, node.Name, cancellationToken);

        var parentRowIdText = ResolveText(parameters["parentRowId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var parentRowId = Guid.TryParse(parentRowIdText, out var parsedParentRowId) ? parsedParentRowId : (Guid?)null;

        // Same per-key resolution as core.set's "values": string leaves support {{ $json.path }}
        // expressions and F-515 "=formula" expressions, everything else (numbers/booleans/arrays
        // already shaped for a specific property type) is copied through unchanged.
        var values = new JsonObject();
        var formulaKeys = new List<string>();
        if (parameters["propertyValues"] is JsonObject propertyValues)
        {
            foreach (var pair in propertyValues)
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                {
                    var resolved = ResolveText(text, input, nodeOutputsByName);
                    values[pair.Key] = JsonValue.Create(resolved);
                    if (SentinelCanvasFormulas.IsFormulaValue(resolved))
                    {
                        formulaKeys.Add(pair.Key);
                    }
                }
                else
                {
                    values[pair.Key] = pair.Value?.DeepClone();
                }
            }
        }

        if (formulaKeys.Count > 0)
        {
            var database = await wikiDatabaseService.GetDatabaseAsync(wikiDatabaseId, cancellationToken);
            if (database is not null)
            {
                var props = database.Properties.ToList();
                foreach (var key in formulaKeys)
                {
                    var rawFormula = values[key]?.GetValue<string>();
                    values[key] = JsonValue.Create(SentinelCanvasFormulas.EvaluateAutomationValue(
                        rawFormula, props, values, workflowOwnerUsername ?? "automation-engine"));
                }
            }
        }

        // Same actor-selection rule as Set Database Row Property - see ChainingActor.
        var row = await wikiDatabaseService.SaveRowAsync(wikiDatabaseId, new WikiDatabaseRowEditor
        {
            ParentRowId = parentRowId,
            Values = values.ToDictionary(pair => pair.Key, pair => pair.Value)
        }, ChainingActor(allowDownstreamTriggers), cancellationToken);

        var output = source.DeepClone().AsObject();
        output["databaseRow"] = new JsonObject
        {
            ["created"] = true,
            ["wikiDatabaseId"] = wikiDatabaseId.ToString(),
            ["rowId"] = row.Id.ToString()
        };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteWikiCreatePageAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var wikiService = serviceProvider?.GetService(typeof(IWikiService)) as IWikiService
            ?? throw new InvalidOperationException("Sentinel page writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var title = ResolveText(parameters["title"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException($"{node.Name} requires a title.");

        var parentIdText = ResolveText(parameters["parentWikiPageId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var parentWikiPageId = Guid.TryParse(parentIdText, out var parsedParentId) ? parsedParentId : (Guid?)null;
        if (parentWikiPageId is { } definiteParentId)
        {
            // Creating under an existing page nests it into that page's tree, so it needs the
            // same Edit-access check as writing to it directly would - same reasoning as
            // EnsureCanEditDatabaseAsync, just against the parent rather than the new page
            // itself (which does not exist yet to check access against).
            await EnsureCanEditPageAsync(definiteParentId, workflowOwnerUsername, node.Name, cancellationToken);
        }

        var blocksJson = parameters["blocksJson"]?.GetValue<string>() ?? "[]";
        var editor = new WikiPageEditorModel
        {
            Title = title,
            BlocksJson = string.IsNullOrWhiteSpace(blocksJson) ? "[]" : blocksJson,
            ParentWikiPageId = parentWikiPageId
        };
        var page = await wikiService.SavePageAsync(editor, ChainingActor(allowDownstreamTriggers), createRevisionCheckpoint: false, cancellationToken: cancellationToken);

        var output = source.DeepClone().AsObject();
        output["wikiPage"] = new JsonObject { ["created"] = true, ["wikiPageId"] = page.Id.ToString(), ["title"] = page.Title };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteWikiAppendBlockAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var wikiService = serviceProvider?.GetService(typeof(IWikiService)) as IWikiService
            ?? throw new InvalidOperationException("Sentinel page writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var wikiPageId = ParseRequiredGuid(parameters["wikiPageId"]?.GetValue<string>(), node.Name, "wikiPageId");
        await EnsureCanEditPageAsync(wikiPageId, workflowOwnerUsername, node.Name, cancellationToken);

        var text = ResolveText(parameters["text"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (string.IsNullOrWhiteSpace(text)) throw new InvalidOperationException($"{node.Name} requires text.");

        var page = await wikiService.GetPageAsync(wikiPageId, cancellationToken)
            ?? throw new InvalidOperationException($"{node.Name} could not find a Sentinel page with that id.");

        var blocks = WikiBlockJson.ParseBlocks(page.BlocksJson).ToList();
        blocks.Add(new WikiBlock(Guid.NewGuid(), WikiBlockTypes.Paragraph, 0, [new WikiRichTextSpan(text)], new Dictionary<string, string>()));
        var appendedBlocksJson = WikiBlockJson.Serialize(blocks);

        var editor = new WikiPageEditorModel
        {
            WikiPageId = page.Id,
            ExpectedContentVersion = page.ContentVersion,
            Title = page.Title,
            Slug = page.Slug,
            BlocksJson = appendedBlocksJson,
            // Read and appended-to in the same call, so under normal (non-racing) execution
            // this exactly equals the pre-append content - supplying it costs nothing and lets
            // a genuine concurrent edit resolve as a block-level merge instead of an outright
            // concurrency exception, same safety net WikiService.SavePageAsync already gives
            // any other caller that provides a base snapshot.
            BaseBlocksJson = page.BlocksJson,
            Icon = page.Icon,
            CoverImageUrl = page.CoverImageUrl,
            ParentWikiPageId = page.ParentWikiPageId,
            IsFullWidth = page.IsFullWidth,
            FontStyle = page.FontStyle
        };
        var saved = await wikiService.SavePageAsync(editor, ChainingActor(allowDownstreamTriggers), createRevisionCheckpoint: false, cancellationToken: cancellationToken);

        var output = source.DeepClone().AsObject();
        output["wikiPage"] = new JsonObject { ["wikiPageId"] = saved.Id.ToString(), ["blockCount"] = blocks.Count };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    // Verified finding: wiki.createPage and wiki.appendBlock exist, but nothing could edit a
    // page's already-existing content - only create a new one or add a single paragraph.
    // Mirrors ExecuteWikiAppendBlockAsync's editor construction almost exactly, replacing the
    // body outright instead of appending to it.
    private async Task<AutomationNodeRunResult> ExecuteWikiUpdatePageAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var wikiService = serviceProvider?.GetService(typeof(IWikiService)) as IWikiService
            ?? throw new InvalidOperationException("Sentinel page writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var wikiPageId = ParseRequiredGuid(parameters["wikiPageId"]?.GetValue<string>(), node.Name, "wikiPageId");
        await EnsureCanEditPageAsync(wikiPageId, workflowOwnerUsername, node.Name, cancellationToken);

        var page = await wikiService.GetPageAsync(wikiPageId, cancellationToken)
            ?? throw new InvalidOperationException($"{node.Name} could not find a Sentinel page with that id.");

        var requestedTitle = ResolveText(parameters["title"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var blocksJson = parameters["blocksJson"]?.GetValue<string>() ?? "[]";

        var editor = new WikiPageEditorModel
        {
            WikiPageId = page.Id,
            ExpectedContentVersion = page.ContentVersion,
            Title = string.IsNullOrWhiteSpace(requestedTitle) ? page.Title : requestedTitle,
            Slug = page.Slug,
            BlocksJson = string.IsNullOrWhiteSpace(blocksJson) ? "[]" : blocksJson,
            Icon = page.Icon,
            CoverImageUrl = page.CoverImageUrl,
            ParentWikiPageId = page.ParentWikiPageId,
            IsFullWidth = page.IsFullWidth,
            FontStyle = page.FontStyle
        };
        var saved = await wikiService.SavePageAsync(editor, ChainingActor(allowDownstreamTriggers), createRevisionCheckpoint: false, cancellationToken: cancellationToken);

        var output = source.DeepClone().AsObject();
        output["wikiPage"] = new JsonObject { ["wikiPageId"] = saved.Id.ToString(), ["title"] = saved.Title };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteWikiFindPagesAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? workflowOwnerUsername,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var workspaceService = serviceProvider?.GetService(typeof(ISentinelWorkspaceService)) as ISentinelWorkspaceService
            ?? throw new InvalidOperationException("Sentinel search is not available to the automation engine.");
        if (string.IsNullOrWhiteSpace(workflowOwnerUsername))
        {
            throw new InvalidOperationException($"{node.Name} could not determine the workflow's owner to check page access.");
        }
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var query = ResolveText(parameters["query"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var limit = Math.Clamp(parameters["limit"]?.GetValue<int>() ?? 10, 1, 50);

        // SearchAsync already filters every result to what workflowOwnerUsername can view (the
        // same access-controlled hybrid keyword + semantic search behind the top Quick Find bar
        // and SentinelGPT's search_wiki tool) - nothing further to check here.
        var results = string.IsNullOrWhiteSpace(query)
            ? []
            : await workspaceService.SearchAsync(query, workflowOwnerUsername, limit, cancellationToken);

        var output = source.DeepClone().AsObject();
        output["pages"] = JsonSerializer.SerializeToNode(results.Select(result => new
        {
            id = result.Id,
            isDatabase = result.IsDatabase,
            title = result.Title,
            preview = result.Preview
        }));
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    // Caretaker nodes (Sentinel item 27), all limited to what the workflow's owner can view.
    private async Task<AutomationNodeRunResult> ExecuteCaretakerAsync(
        AutomationNodeSnapshot node, JsonElement input, string? workflowOwnerUsername, CancellationToken cancellationToken)
    {
        var caretaker = serviceProvider?.GetService(typeof(ISentinelCaretakerService)) as ISentinelCaretakerService
            ?? throw new InvalidOperationException("Sentinel caretaker tools are not available to the automation engine.");
        if (string.IsNullOrWhiteSpace(workflowOwnerUsername))
            throw new InvalidOperationException($"{node.Name} could not determine the workflow's owner to check page access.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var output = RequireObject(input, node.Name).DeepClone().AsObject();
        switch (node.TypeKey)
        {
            case "wiki.recentChanges":
            {
                var days = Math.Clamp(parameters["days"]?.GetValue<int>() ?? 7, 1, 90);
                var pages = await caretaker.RecentChangesAsync(workflowOwnerUsername, days, cancellationToken);
                output["pages"] = JsonSerializer.SerializeToNode(pages.Select(p => new { id = p.Id, title = p.Title, updatedBy = p.UpdatedBy, updatedAt = p.UpdatedAt }));
                output["summary"] = $"{pages.Count} page{(pages.Count == 1 ? "" : "s")} changed in the last {days} days: {string.Join(", ", pages.Take(10).Select(p => p.Title))}";
                output["blocksJson"] = WikiBlockJson.Serialize(SentinelCaretaker.ChangesBlocks(pages, days));
                output["weekOf"] = DateTimeOffset.UtcNow.ToLocalTime().ToString("dd-MM-yy", System.Globalization.CultureInfo.InvariantCulture);
                break;
            }
            case "wiki.stalePages":
            {
                var days = Math.Clamp(parameters["days"]?.GetValue<int>() ?? 180, 7, 3650);
                var pages = await caretaker.StalePagesAsync(workflowOwnerUsername, days, cancellationToken);
                var nudged = parameters["nudgeOwners"]?.GetValue<bool>() == true ? await caretaker.NudgeOwnersAsync(pages, days, cancellationToken) : 0;
                output["pages"] = JsonSerializer.SerializeToNode(pages.Select(p => new { id = p.Id, title = p.Title, owner = p.Owner, lastEdited = p.LastEdited }));
                output["summary"] = $"{pages.Count} owned page{(pages.Count == 1 ? "" : "s")} not edited in {days} days.";
                output["nudged"] = nudged;
                break;
            }
            default:
            {
                var limit = Math.Clamp(parameters["limit"]?.GetValue<int>() ?? 20, 1, 50);
                var pages = await caretaker.OrphanPagesAsync(workflowOwnerUsername, limit, cancellationToken);
                output["pages"] = JsonSerializer.SerializeToNode(pages.Select(p => new { id = p.Id, title = p.Title, linkFrom = p.LinkFrom.Select(l => new { id = l.Id, title = l.Title }) }));
                output["summary"] = $"{pages.Count} page{(pages.Count == 1 ? " has" : "s have")} no links pointing to them.";
                output["blocksJson"] = WikiBlockJson.Serialize(SentinelCaretaker.OrphanBlocks(pages));
                break;
            }
        }
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    // Same is-admin-bypass access model as EnsureCanEditDatabaseAsync, against a Sentinel page
    // instead of a database - kept as a separate method rather than a shared isDatabase
    // parameter so neither call site risks a copy/paste mistake flipping the wrong resource kind.
    private async Task EnsureCanEditPageAsync(
        Guid wikiPageId, string? workflowOwnerUsername, string nodeName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workflowOwnerUsername))
        {
            throw new InvalidOperationException($"{nodeName} could not determine the workflow's owner to check page access.");
        }

        var factory = dbContextFactory
            ?? throw new InvalidOperationException($"{nodeName} cannot verify page access without database access itself.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var isAdmin = await db.AppUsers.AsNoTracking()
            .AnyAsync(user => user.Username == workflowOwnerUsername && user.Role == AppRoles.Admin, cancellationToken);
        if (isAdmin)
        {
            return;
        }

        var accessService = serviceProvider?.GetService(typeof(ISentinelAccessService)) as ISentinelAccessService
            ?? throw new InvalidOperationException($"{nodeName} cannot verify page access right now.");
        var canEdit = await accessService.CanAccessAsync(
            wikiPageId, isDatabase: false, workflowOwnerUsername, SentinelAccessLevels.Edit, cancellationToken);
        if (!canEdit)
        {
            throw new InvalidOperationException(
                $"{nodeName} cannot write to this page - '{workflowOwnerUsername}' (this workflow's owner) does not have Edit access to it.");
        }
    }

    // Bounds automation.subWorkflow's ancestor chain - a flat depth cap rather than attempted
    // static cycle detection across workflow graphs (that would need to walk every other
    // workflow's own graph, including ones that could change after this workflow was last
    // saved). Mutual/self recursion (A -> B -> A) is rejected outright by the chain-membership
    // check in ExecuteSubWorkflowAsync; this only caps otherwise-acyclic chains that go too deep.
    private const int MaxSubWorkflowDepth = 10;

    private async Task<AutomationNodeRunResult> ExecuteSubWorkflowAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlySet<Guid>? subWorkflowChain,
        CancellationToken cancellationToken)
    {
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var childWorkflowId = ParseRequiredGuid(parameters["workflowId"]?.GetValue<string>(), node.Name, "workflowId");

        // Checked before touching serviceProvider so a cycle/depth violation always fails with
        // this specific, actionable message rather than a generic "not available" error on
        // whichever service happens to resolve first.
        var chain = subWorkflowChain ?? new HashSet<Guid>();
        if (chain.Contains(childWorkflowId))
        {
            throw new InvalidOperationException(
                $"{node.Name} would create a recursive sub-workflow cycle - workflow {childWorkflowId} is already running earlier in this call chain.");
        }
        if (chain.Count >= MaxSubWorkflowDepth)
        {
            throw new InvalidOperationException($"{node.Name} exceeded the maximum sub-workflow call depth of {MaxSubWorkflowDepth}.");
        }

        var executionService = serviceProvider?.GetService(typeof(IAutomationExecutionService)) as IAutomationExecutionService
            ?? throw new InvalidOperationException("Sub-workflow execution is not available to the automation engine.");
        var workflowService = serviceProvider?.GetService(typeof(IAutomationWorkflowService)) as IAutomationWorkflowService
            ?? throw new InvalidOperationException("Sub-workflow lookup is not available to the automation engine.");

        var childSnapshot = await workflowService.GetPublishedSnapshotAsync(childWorkflowId, cancellationToken)
            ?? throw new InvalidOperationException($"{node.Name} targets a workflow that has never been published.");

        var nextChain = new HashSet<Guid>(chain) { childWorkflowId };
        var childExecution = await executionService.ExecuteAsync(
            childWorkflowId, input.GetRawText(), AutomationExecutionModes.SubWorkflow, null, nextChain, cancellationToken: cancellationToken);

        if (childExecution.Status == AutomationExecutionStatuses.Waiting)
        {
            throw new InvalidOperationException(
                $"{node.Name} cannot call '{childSnapshot.Name}' because it paused on a Wait or Approval node - sub-workflows must " +
                "complete synchronously. Redesign the child workflow to avoid pausing, or move that step into this workflow directly.");
        }
        if (childExecution.Status != AutomationExecutionStatuses.Succeeded)
        {
            throw new InvalidOperationException($"{node.Name}'s sub-workflow '{childSnapshot.Name}' failed: {childExecution.ErrorMessage}");
        }

        var childOutputJson = string.IsNullOrWhiteSpace(childExecution.OutputJson) ? "{}" : childExecution.OutputJson;
        var output = new JsonObject
        {
            ["result"] = JsonNode.Parse(childOutputJson),
            ["subWorkflowExecutionId"] = childExecution.Id.ToString(),
            ["subWorkflowId"] = childWorkflowId.ToString()
        };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteCrmSetDealStageAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var crmService = serviceProvider?.GetService(typeof(ICrmService)) as ICrmService
            ?? throw new InvalidOperationException("CRM writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var dealIdText = ResolveText(parameters["dealId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var dealId = ParseRequiredGuid(dealIdText, node.Name, "dealId");
        var stage = ResolveText(parameters["stage"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (string.IsNullOrWhiteSpace(stage)) throw new InvalidOperationException($"{node.Name} requires a stage.");

        var deal = await crmService.SetDealStageAsync(dealId, stage, ChainingActor(allowDownstreamTriggers), cancellationToken);

        var output = source.DeepClone().AsObject();
        output["crmDeal"] = new JsonObject { ["dealId"] = deal.Id.ToString(), ["stage"] = deal.Stage };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteCrmSaveContactAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var crmService = serviceProvider?.GetService(typeof(ICrmService)) as ICrmService
            ?? throw new InvalidOperationException("CRM writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var contactIdText = ResolveText(parameters["contactId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var fullName = ResolveText(parameters["fullName"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (string.IsNullOrWhiteSpace(fullName)) throw new InvalidOperationException($"{node.Name} requires a fullName.");

        var editor = new ContactEditorModel
        {
            ContactId = Guid.TryParse(contactIdText, out var parsedContactId) ? parsedContactId : null,
            FullName = fullName,
            Email = NullIfBlank(ResolveText(parameters["email"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName)),
            Company = NullIfBlank(ResolveText(parameters["company"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName)),
            Status = ResolveText(parameters["status"]?.GetValue<string>() ?? ContactStatuses.Lead, input, nodeOutputsByName)
        };
        var contact = await crmService.SaveContactAsync(editor, cancellationToken);

        var output = source.DeepClone().AsObject();
        output["crmContact"] = new JsonObject { ["contactId"] = contact.Id.ToString(), ["fullName"] = contact.FullName };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteCmsSavePageAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        bool allowDownstreamTriggers,
        CancellationToken cancellationToken)
    {
        var cmsBuilderService = serviceProvider?.GetService(typeof(ICmsBuilderService)) as ICmsBuilderService
            ?? throw new InvalidOperationException("CMS writes are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var siteId = ParseRequiredGuid(parameters["siteId"]?.GetValue<string>(), node.Name, "siteId");
        var pageIdText = ResolveText(parameters["pageId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var title = ResolveText(parameters["title"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (string.IsNullOrWhiteSpace(title)) throw new InvalidOperationException($"{node.Name} requires a title.");

        var editor = new CmsPageEditorModel
        {
            PageId = Guid.TryParse(pageIdText, out var parsedPageId) ? parsedPageId : null,
            SiteId = siteId,
            Title = title,
            Slug = ResolveText(parameters["slug"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName),
            BlocksJson = parameters["blocksJson"]?.GetValue<string>() ?? "[]"
        };
        var page = await cmsBuilderService.SavePageAsync(editor, ChainingActor(allowDownstreamTriggers), cancellationToken);

        var output = source.DeepClone().AsObject();
        output["cmsPage"] = new JsonObject { ["pageId"] = page.Id.ToString(), ["title"] = page.Title };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteGrowthPublishSocialPostAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var socialPublishingService = serviceProvider?.GetService(typeof(ISocialPublishingService)) as ISocialPublishingService
            ?? throw new InvalidOperationException("Social publishing is not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var postIdText = ResolveText(parameters["postId"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var postId = ParseRequiredGuid(postIdText, node.Name, "postId");

        var result = await socialPublishingService.PublishAsync(postId, cancellationToken);
        if (!result.IsSuccess) throw new InvalidOperationException($"{node.Name} failed to publish post {postId}: {result.Message}");

        var output = source.DeepClone().AsObject();
        output["socialPublish"] = new JsonObject { ["postId"] = postId.ToString(), ["message"] = result.Message };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private async Task<AutomationNodeRunResult> ExecuteNotifyAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var emailSender = serviceProvider?.GetService(typeof(IGrowthReportEmailSender)) as IGrowthReportEmailSender
            ?? throw new InvalidOperationException("Email notifications are not available to the automation engine.");
        var parameters = ParseObject(node.ParametersJson, node.Name);
        var source = RequireObject(input, node.Name);

        var to = ResolveText(parameters["to"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (string.IsNullOrWhiteSpace(to)) throw new InvalidOperationException($"{node.Name} requires a recipient email address.");
        var subject = ResolveText(parameters["subject"]?.GetValue<string>() ?? "GWS Automation Notification", input, nodeOutputsByName);
        var message = ResolveText(parameters["message"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);

        await emailSender.SendAsync(new GrowthReportEmail(to, subject, message, string.Empty), cancellationToken);

        var output = source.DeepClone().AsObject();
        output["notified"] = new JsonObject { ["to"] = to, ["subject"] = subject };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    // "automation-engine" suppresses database.rowChangedTrigger re-firing (WikiDatabaseService
    // .SaveRowAsync's exact-string actor check); any other value doesn't. This is the one place
    // that decision is made, so both write nodes stay in sync automatically if the opt-in flag's
    // implementation ever changes.
    private static string ChainingActor(bool allowDownstreamTriggers) =>
        allowDownstreamTriggers ? "automation-engine:chained" : "automation-engine";

    private static Guid ParseRequiredGuid(string? value, string nodeName, string parameterName) =>
        Guid.TryParse(value, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"{nodeName} requires a valid {parameterName}.");

    // Admins bypass SentinelResourcePermission everywhere else in the app (Wiki.razor's
    // CanAccessPageOrDatabaseAsync does the same _isAdmin short-circuit), so this mirrors that
    // rather than introducing a second, different access model for automation specifically.
    private async Task EnsureCanEditDatabaseAsync(
        Guid wikiDatabaseId, string? workflowOwnerUsername, string nodeName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(workflowOwnerUsername))
        {
            throw new InvalidOperationException($"{nodeName} could not determine the workflow's owner to check database access.");
        }

        var factory = dbContextFactory
            ?? throw new InvalidOperationException($"{nodeName} cannot verify database access without database access itself.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var isAdmin = await db.AppUsers.AsNoTracking()
            .AnyAsync(user => user.Username == workflowOwnerUsername && user.Role == AppRoles.Admin, cancellationToken);
        if (isAdmin)
        {
            return;
        }

        var accessService = serviceProvider?.GetService(typeof(ISentinelAccessService)) as ISentinelAccessService
            ?? throw new InvalidOperationException($"{nodeName} cannot verify database access right now.");
        var canEdit = await accessService.CanAccessAsync(
            wikiDatabaseId, isDatabase: true, workflowOwnerUsername, SentinelAccessLevels.Edit, cancellationToken);
        if (!canEdit)
        {
            throw new InvalidOperationException(
                $"{nodeName} cannot write to this database - '{workflowOwnerUsername}' (this workflow's owner) does not have Edit access to it.");
        }
    }

    // Unlike core.batch/core.limit (which already clamp their size parameters), splitOut had
    // no ceiling at all: each output item becomes its own queued execution step, and every
    // step re-serializes the *entire remaining frontier* to the DB (AutomationExecutionService
    // .RunLoopAsync's checkpoint) - an ordinary large array turned into O(n^2) CPU/DB-write
    // work with no malice required. A silent truncation would quietly drop items from a
    // "process every row" workflow, which is worse than failing loudly, so this throws with an
    // actionable fix (chunk through core.batch first) rather than truncating.
    private const int MaxSplitOutItems = 2_000;

    private static AutomationNodeRunResult ExecuteSplitOut(AutomationNodeSnapshot node, JsonElement input)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var field = root["field"]?.GetValue<string>()?.Trim() ?? "items";
        var source = RequireObject(input, node.Name);
        var array = ResolveNode(source, field) as JsonArray
            ?? throw new InvalidOperationException($"{node.Name} expected '{field}' to be an array.");
        if (array.Count > MaxSplitOutItems)
        {
            throw new InvalidOperationException(
                $"{node.Name} would fan out into {array.Count} items, which exceeds the {MaxSplitOutItems:N0} item safety limit. " +
                "Insert a core.batch node before this one to process the array in smaller chunks instead.");
        }
        var includeSource = root["includeSource"]?.GetValue<bool>() ?? false;
        var items = new List<JsonElement>();
        foreach (var value in array)
        {
            JsonNode? output = value?.DeepClone();
            if (includeSource)
            {
                var wrapper = source.DeepClone().AsObject();
                wrapper[field.Split('.').Last()] = output;
                output = wrapper;
            }
            items.Add(JsonSerializer.SerializeToElement(output));
        }
        return MultipleOutput("main", items);
    }

    private static AutomationNodeRunResult ExecuteBatch(AutomationNodeSnapshot node, JsonElement input)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var field = root["field"]?.GetValue<string>()?.Trim() ?? "items";
        var size = Math.Clamp(root["batchSize"]?.GetValue<int>() ?? 10, 1, 1000);
        var source = RequireObject(input, node.Name);
        var array = ResolveNode(source, field) as JsonArray
            ?? throw new InvalidOperationException($"{node.Name} expected '{field}' to be an array.");
        var batches = array.Select(item => item?.DeepClone()).Chunk(size)
            .Select(chunk => JsonSerializer.SerializeToElement(new JsonObject
            {
                ["items"] = new JsonArray(chunk.ToArray()),
                ["count"] = chunk.Length
            })).ToList();
        return MultipleOutput("main", batches);
    }

    private static AutomationNodeRunResult ExecuteLimit(AutomationNodeSnapshot node, JsonElement input)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var field = root["field"]?.GetValue<string>()?.Trim() ?? "items";
        var max = Math.Clamp(root["maxItems"]?.GetValue<int>() ?? 10, 0, 10_000);
        var source = RequireObject(input, node.Name);
        var array = ResolveNode(source, field) as JsonArray
            ?? throw new InvalidOperationException($"{node.Name} expected '{field}' to be an array.");
        var values = string.Equals(root["keep"]?.GetValue<string>(), "last", StringComparison.OrdinalIgnoreCase)
            ? array.Skip(Math.Max(0, array.Count - max))
            : array.Take(max);
        return SingleOutput("main", ReplaceArray(source, field, values));
    }

    private static AutomationNodeRunResult ExecuteSort(AutomationNodeSnapshot node, JsonElement input)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var field = root["field"]?.GetValue<string>()?.Trim() ?? "items";
        var sortBy = root["sortBy"]?.GetValue<string>()?.Trim() ?? string.Empty;
        var source = RequireObject(input, node.Name);
        var array = ResolveNode(source, field) as JsonArray
            ?? throw new InvalidOperationException($"{node.Name} expected '{field}' to be an array.");
        var values = array.Select(item => item?.DeepClone()).ToList();
        values.Sort((left, right) => CompareNodes(ResolveNode(left, sortBy), ResolveNode(right, sortBy)));
        if (string.Equals(root["direction"]?.GetValue<string>(), "descending", StringComparison.OrdinalIgnoreCase)) values.Reverse();
        return SingleOutput("main", ReplaceArray(source, field, values));
    }

    private static AutomationNodeRunResult ExecuteRemoveDuplicates(AutomationNodeSnapshot node, JsonElement input)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var field = root["field"]?.GetValue<string>()?.Trim() ?? "items";
        var compareBy = root["compareBy"]?.GetValue<string>()?.Trim() ?? string.Empty;
        var source = RequireObject(input, node.Name);
        var array = ResolveNode(source, field) as JsonArray
            ?? throw new InvalidOperationException($"{node.Name} expected '{field}' to be an array.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var values = array.Where(item => seen.Add((ResolveNode(item, compareBy) ?? item)?.ToJsonString() ?? "null"))
            .Select(item => item?.DeepClone());
        return SingleOutput("main", ReplaceArray(source, field, values));
    }

    private async Task<AutomationNodeRunResult> ExecuteCodeAsync(
        AutomationNodeSnapshot node, JsonElement input, IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName, CancellationToken cancellationToken)
    {
        var runner = serviceProvider?.GetService(typeof(IAutomationCodeRunner)) as IAutomationCodeRunner
            ?? throw new InvalidOperationException("The Code step isn't available on this server.");
        var code = ParseObject(node.ParametersJson, node.Name)["code"]?.GetValue<string>() ?? string.Empty;
        var items = await runner.RunAsync(code, input, nodeOutputsByName, cancellationToken);
        return items.Count == 1 ? SingleOutput("main", items[0]) : MultipleOutput("main", items);
    }

    private static AutomationNodeRunResult ExecuteTemplate(
        AutomationNodeSnapshot node, JsonElement input, IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var output = input.ValueKind == JsonValueKind.Object ? JsonNode.Parse(input.GetRawText())!.AsObject() : new JsonObject { ["value"] = JsonNode.Parse(input.GetRawText()) };
        output[root["outputField"]?.GetValue<string>()?.Trim() ?? "text"] = ResolveText(root["template"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private static AutomationNodeRunResult ExecuteDateTime(AutomationNodeSnapshot node, JsonElement input)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var field = root["outputField"]?.GetValue<string>()?.Trim() ?? "timestamp";
        var output = input.ValueKind == JsonValueKind.Object ? JsonNode.Parse(input.GetRawText())!.AsObject() : new JsonObject { ["value"] = JsonNode.Parse(input.GetRawText()) };
        var now = DateTimeOffset.UtcNow;
        output[field] = new JsonObject { ["iso"] = now.ToString("O"), ["unixSeconds"] = now.ToUnixTimeSeconds() };
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private static AutomationNodeRunResult ExecuteSet(
        AutomationNodeSnapshot node, JsonElement input, IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var output = input.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(input.GetRawText())!.AsObject()
            : new JsonObject { ["value"] = JsonNode.Parse(input.GetRawText()) };
        if (root["values"] is JsonObject values)
        {
            foreach (var pair in values)
            {
                output[pair.Key] = pair.Value is JsonValue value && value.TryGetValue<string>(out var text)
                    ? JsonValue.Create(ResolveText(text, input, nodeOutputsByName))
                    : pair.Value?.DeepClone();
            }
        }
        return SingleOutput("main", JsonSerializer.SerializeToElement(output));
    }

    private static AutomationNodeRunResult ExecuteIf(
        AutomationNodeSnapshot node, JsonElement input, IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var left = ResolveText(root["left"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var right = ResolveText(root["right"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        var op = root["operator"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "equals";
        var isTrue = op switch
        {
            "equals" => string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
            "notequals" => !string.Equals(left, right, StringComparison.OrdinalIgnoreCase),
            "contains" => left.Contains(right, StringComparison.OrdinalIgnoreCase),
            // An empty list or object (a Person or Multi-select cleared) is as empty as no value.
            "exists" => !string.IsNullOrWhiteSpace(left) && left.Trim() is not ("[]" or "{}"),
            "greaterthan" => decimal.TryParse(left, out var l) && decimal.TryParse(right, out var r) && l > r,
            "lessthan" => decimal.TryParse(left, out var l) && decimal.TryParse(right, out var r) && l < r,
            _ => throw new InvalidOperationException($"If node operator '{op}' is not supported.")
        };
        return SingleOutput(isTrue ? "true" : "false", input);
    }

    // A desktop or mobile browser's User-Agent ("Mozilla/5.0 (Macintosh; ...) AppleWebKit/... Chrome/...").
    // A self-identifying one ("Mozilla/5.0 (compatible; MyBot/1.0; +https://...)") is not impersonation.
    public static bool IsBrowserImpersonation(string userAgent) =>
        userAgent.Contains("Mozilla/", StringComparison.OrdinalIgnoreCase)
        && !userAgent.Contains("compatible;", StringComparison.OrdinalIgnoreCase)
        && (userAgent.Contains("AppleWebKit/", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("Gecko/", StringComparison.OrdinalIgnoreCase)
            || userAgent.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) || userAgent.Contains("Safari/", StringComparison.OrdinalIgnoreCase)
            || userAgent.Contains("Firefox/", StringComparison.OrdinalIgnoreCase));

    private async Task<AutomationNodeRunResult> ExecuteHttpAsync(
        AutomationNodeSnapshot node,
        JsonElement input,
        string? credentialJson,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName,
        CancellationToken cancellationToken)
    {
        var root = ParseObject(node.ParametersJson, node.Name);
        var methodText = root["method"]?.GetValue<string>()?.Trim().ToUpperInvariant() ?? "GET";
        var url = ResolveText(root["url"]?.GetValue<string>() ?? string.Empty, input, nodeOutputsByName);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("HTTP Request URL must be an absolute HTTP or HTTPS URL.");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddHeaders(headers, root["headers"] as JsonObject, input, nodeOutputsByName);
        // Node evidence (AutomationNodeExecution.OutputJson) stores this method's return value
        // verbatim, at-rest-unencrypted, visible in the Automation UI's execution history. A
        // credential's decrypted header VALUES are real secrets - an endpoint that reflects
        // request headers back (an echo/debug endpoint, or just a misconfigured API) would
        // otherwise leak them straight into that plaintext history, undoing the point of
        // encrypting the credential in the first place. Collected here so the response can be
        // scanned for them below, regardless of whether they show up in its body or headers.
        var credentialSecretValues = new List<string>();
        if (!string.IsNullOrWhiteSpace(credentialJson))
        {
            var credential = ParseObject(credentialJson, "Credential");
            AddHeaders(headers, credential["headers"] as JsonObject, input, nodeOutputsByName);
            if (credential["headers"] is JsonObject credentialHeaders)
            {
                foreach (var pair in credentialHeaders)
                {
                    if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                        credentialSecretValues.Add(ResolveText(text, input, nodeOutputsByName));
                }
            }
        }
        // House rule (AGENTS.md): never get past bot protection by posing as a browser. A workflow's
        // own User-Agent is kept unless it impersonates one; then the engine's honest one is sent
        // (21-11-26: the Local events starter posed as Chrome to reach Eventbrite).
        if (headers.TryGetValue("User-Agent", out var userAgent) && IsBrowserImpersonation(userAgent)) headers.Remove("User-Agent");
        var body = root["body"] is JsonValue bodyValue && bodyValue.TryGetValue<string>(out var bodyText)
            ? ResolveText(bodyText, input, nodeOutputsByName)
            : root["body"]?.ToJsonString();
        var response = await httpClient.SendAsync(new AutomationHttpRequest(
            new HttpMethod(methodText), uri.ToString(), body, headers), cancellationToken);

        JsonNode? parsedBody;
        try { parsedBody = JsonNode.Parse(response.Body); }
        catch (JsonException) { parsedBody = JsonValue.Create(response.Body); }
        var output = new JsonObject
        {
            ["statusCode"] = response.StatusCode,
            ["body"] = parsedBody,
            ["headers"] = JsonSerializer.SerializeToNode(response.Headers)
        };
        var cloned = JsonSerializer.SerializeToElement(output).Clone();

        // Outputs (real data flow to downstream nodes) stays unredacted - a legitimate
        // workflow could genuinely need an unredacted value from the response (e.g. a
        // refreshed token a downstream node re-uses). DisplayOutputJson (what actually gets
        // persisted to AutomationNodeExecution.OutputJson, at rest, visible in the execution
        // history UI) is the only thing redacted - see the credentialSecretValues comment
        // above for why this is necessary at all.
        var displayOutputJson = credentialSecretValues.Count == 0
            ? cloned.GetRawText()
            : RedactSecrets(cloned.GetRawText(), credentialSecretValues);
        return new AutomationNodeRunResult(
            new Dictionary<string, IReadOnlyList<JsonElement>>(StringComparer.OrdinalIgnoreCase) { ["main"] = [cloned] },
            displayOutputJson);
    }

    private static string RedactSecrets(string text, IReadOnlyList<string> secrets)
    {
        foreach (var secret in secrets)
        {
            if (text.Contains(secret, StringComparison.Ordinal))
                text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        }
        return text;
    }

    private static void AddHeaders(
        Dictionary<string, string> destination, JsonObject? source, JsonElement input, IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName)
    {
        if (source is null) return;
        foreach (var pair in source)
            if (pair.Value is JsonValue value && value.TryGetValue<string>(out var text))
                destination[pair.Key] = ResolveText(text, input, nodeOutputsByName);
    }

    // Turns a fetched page into a list of events. Pair it with core.httpRequest ("html" defaults
    // to that node's body) and then database.addRow, and a scheduled workflow becomes a working
    // event scraper for any site that publishes schema.org markup - without new C# per source,
    // which is the whole point of it being a node rather than another hard-coded service.
    private static AutomationNodeRunResult ExecuteExtractEvents(
        AutomationNodeSnapshot node,
        JsonElement input,
        IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName)
    {
        var parameters = ParseObject(node.ParametersJson, node.Name);

        // The body arrives as a JSON string when the fetched page was HTML (core.httpRequest only
        // parses it when it is valid JSON), so resolve the expression and take the text either way.
        var htmlParameter = parameters["html"] is JsonValue htmlValue && htmlValue.TryGetValue<string>(out var htmlText)
            ? ResolveText(htmlText, input, nodeOutputsByName)
            : parameters["html"]?.ToJsonString() ?? string.Empty;

        var includeOnline = parameters["includeOnline"]?.GetValue<bool>() ?? false;
        var maxMiles = parameters["maxMiles"]?.GetValue<double>() ?? 0;
        var limit = parameters["limit"]?.GetValue<int>() ?? 50;

        var extracted = SchemaOrgEventExtractor.Extract(htmlParameter).AsEnumerable();

        if (!includeOnline)
        {
            // Webinars are listed under a town but happen nowhere near it - excluded by default so
            // a "what is on near me" feed stays about places you could actually drive to.
            extracted = extracted.Where(e => !e.IsOnline);
        }

        if (maxMiles > 0)
        {
            // An event with no resolvable distance is excluded rather than assumed nearby.
            extracted = extracted.Where(e => e.MilesFromHome is { } miles && miles <= maxMiles);
        }

        var results = extracted.Take(Math.Clamp(limit, 1, 500)).ToList();

        var items = new JsonArray();
        foreach (var e in results)
        {
            items.Add(new JsonObject
            {
                ["title"] = e.Title,
                ["url"] = e.Url,
                ["startAt"] = e.StartAt?.ToString("o"),
                ["endAt"] = e.EndAt?.ToString("o"),
                ["venue"] = e.Venue,
                ["city"] = e.City,
                ["latitude"] = e.Latitude,
                ["longitude"] = e.Longitude,
                ["milesFromHome"] = e.MilesFromHome,
                ["isOnline"] = e.IsOnline,
                ["imageUrl"] = e.ImageUrl,
                ["description"] = e.Description
            });
        }

        var output = new JsonObject { ["count"] = results.Count, ["events"] = items };
        var cloned = JsonSerializer.SerializeToElement(output).Clone();
        return new AutomationNodeRunResult(
            new Dictionary<string, IReadOnlyList<JsonElement>>(StringComparer.OrdinalIgnoreCase) { ["main"] = [cloned] },
            cloned.GetRawText());
    }

    private static AutomationNodeRunResult SingleOutput(string port, JsonElement value)
    {
        var cloned = value.Clone();
        return new AutomationNodeRunResult(
            new Dictionary<string, IReadOnlyList<JsonElement>>(StringComparer.OrdinalIgnoreCase) { [port] = [cloned] },
            cloned.GetRawText());
    }

    private static AutomationNodeRunResult MultipleOutput(string port, IReadOnlyList<JsonElement> values)
    {
        var cloned = values.Select(value => value.Clone()).ToList();
        return new AutomationNodeRunResult(
            new Dictionary<string, IReadOnlyList<JsonElement>>(StringComparer.OrdinalIgnoreCase) { [port] = cloned },
            JsonSerializer.Serialize(cloned));
    }

    private static JsonObject RequireObject(JsonElement input, string nodeName) => input.ValueKind == JsonValueKind.Object
        ? JsonNode.Parse(input.GetRawText())!.AsObject()
        : throw new InvalidOperationException($"{nodeName} requires an object input.");

    private static JsonNode? ResolveNode(JsonNode? root, string path)
    {
        if (root is null || string.IsNullOrWhiteSpace(path)) return root;
        var current = root;
        foreach (var segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            current = current is JsonObject obj && obj.TryGetPropertyValue(segment, out var next) ? next : null;
        return current;
    }

    private static string? FindString(JsonNode root, string path)
    {
        var value = ResolveNode(root, path);
        var text = value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var stringValue)
            ? stringValue
            : value?.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    private static string? FindStringRecursive(JsonNode? root, string propertyName)
    {
        if (root is JsonObject obj)
        {
            if (obj.TryGetPropertyValue(propertyName, out var direct))
            {
                var text = direct is JsonValue value && value.TryGetValue<string>(out var stringValue)
                    ? stringValue
                    : direct?.ToString();
                if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
            }
            foreach (var child in obj)
            {
                var found = FindStringRecursive(child.Value, propertyName);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        else if (root is JsonArray array)
        {
            foreach (var child in array)
            {
                var found = FindStringRecursive(child, propertyName);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        return null;
    }

    private static IEnumerable<KeyValuePair<string, string>> FindPropertiesEndingWith(JsonNode? root, string suffix)
    {
        if (root is JsonObject obj)
        {
            foreach (var property in obj)
            {
                if (property.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                    && property.Value is JsonValue value
                    && value.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                {
                    yield return new KeyValuePair<string, string>(property.Key, text.Trim());
                }
                foreach (var nested in FindPropertiesEndingWith(property.Value, suffix)) yield return nested;
            }
        }
        else if (root is JsonArray array)
        {
            foreach (var child in array)
                foreach (var nested in FindPropertiesEndingWith(child, suffix))
                    yield return nested;
        }
    }

    private static string RequireSafeModelName(string? value, string nodeName)
    {
        var model = value?.Trim() ?? string.Empty;
        if (!Regex.IsMatch(model, "^[A-Za-z0-9][A-Za-z0-9._:/-]{0,99}$"))
            throw new InvalidOperationException($"{nodeName} requires a valid installed Ollama model name.");
        return model;
    }

    private static string RequireSafeFieldName(string value, string nodeName)
    {
        var field = value.Trim();
        if (!Regex.IsMatch(field, "^[A-Za-z][A-Za-z0-9_]{0,63}$"))
            throw new InvalidOperationException($"{nodeName} output fields must start with a letter and contain only letters, numbers, or underscores.");
        return field;
    }

    private static string LimitText(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static JsonElement ReplaceArray(JsonObject source, string field, IEnumerable<JsonNode?> values)
    {
        var output = source.DeepClone().AsObject();
        var segments = field.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        JsonObject parent = output;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (parent[segments[index]] is not JsonObject child) parent[segments[index]] = child = new JsonObject();
            parent = child;
        }
        parent[segments.Last()] = new JsonArray(values.Select(value => value?.DeepClone()).ToArray());
        return JsonSerializer.SerializeToElement(output);
    }

    private static int CompareNodes(JsonNode? left, JsonNode? right)
    {
        if (left is null) return right is null ? 0 : -1;
        if (right is null) return 1;
        if (decimal.TryParse(left.ToString(), out var leftNumber) && decimal.TryParse(right.ToString(), out var rightNumber))
            return leftNumber.CompareTo(rightNumber);
        return string.Compare(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static JsonObject ParseObject(string json, string label)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json)?.AsObject() ?? new JsonObject(); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException($"{label} parameters are not a JSON object: {ex.Message}");
        }
    }

    // {{ expressions }} in node parameters - see AutomationExpressions for the language.
    private static string ResolveText(string template, JsonElement input, IReadOnlyDictionary<string, JsonElement>? nodeOutputsByName = null) =>
        AutomationExpressions.Render(template, input, nodeOutputsByName);

}
