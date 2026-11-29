namespace GwsBusinessSuite.Application.Automation;

// Built-in "New from template" starter gallery - mirrors SentinelStarterTemplates.cs's own
// pattern exactly (Wiki/SentinelStarterTemplates.cs): fixed, in-memory, never persisted as
// database rows, distinct from the user-generated AutomationWorkflowTemplate CRUD
// (AutomationTemplateService). Instantiated through the same
// IAutomationWorkflowService.CreateFromGraphAsync used for user templates and import, so no new
// plumbing was needed - only this data plus a "Starter workflows" section in the UI's
// "New from template" picker.
public sealed record AutomationStarterWorkflow(string Key, string Icon, string Description, AutomationWorkflowGraphPackage Graph);

public static class AutomationStarterWorkflows
{
    public static readonly IReadOnlyList<AutomationStarterWorkflow> All =
    [
        new("crm-deal-won-notify", "bi-graph-up-arrow",
            "Emails someone when a watched database row changes. Fill in the database id, add a Stage-equals-Won condition, and set a recipient after creating it.",
            CrmDealWonNotifyGraph()),
        new("scheduled-digest", "bi-calendar-week",
            "Every Monday at 9am, builds a short message and emails it - a starting point for a weekly digest or report.",
            ScheduledDigestGraph()),
        new("webhook-relay", "bi-arrow-left-right",
            "Receives a webhook and forwards its payload to another URL - a starting point for connecting two external systems.",
            WebhookRelayGraph()),
        new("local-events-scrape", "bi-calendar-range",
            "Every 6 hours, fetches a public events page and pulls out its listings - change the URL to add any venue, chamber or city calendar to your local watch. Add a Database Row node to keep them.",
            LocalEventsScrapeGraph()),
        // Caretaker agents (Sentinel item 27).
        new("sentinel-what-changed", "bi-clock-history",
            "Every Monday at 8am, writes a Sentinel page listing every page changed in the past week, linked.",
            WhatChangedGraph()),
        new("sentinel-stale-nudges", "bi-hourglass-split",
            "Every Monday at 9am, sends each page owner a Sentinel bell nudge about their pages nobody has edited in six months.",
            StaleNudgesGraph()),
        new("sentinel-orphan-pages", "bi-diagram-3",
            "On the 1st of each month, writes a Sentinel page listing pages nothing links to, each with related pages to link it from.",
            OrphanPagesGraph())
    ];

    private static AutomationWorkflowGraphPackage WhatChangedGraph()
    {
        var trigger = NewNode("Mondays 8am", "core.scheduleTrigger", 120, 160, "{\"intervalMinutes\":60,\"cronExpression\":\"0 8 * * 1\"}");
        var changes = NewNode("Pages changed this week", "wiki.recentChanges", 420, 160, "{\"days\":7}");
        var page = NewNode("Write the digest page", "wiki.createPage", 720, 160, "{\"title\":\"What changed - week of {{ $json.weekOf }}\",\"parentWikiPageId\":\"\",\"blocksJson\":\"{{ $json.blocksJson }}\"}");
        return new AutomationWorkflowGraphPackage(
            "Sentinel: weekly what changed",
            "Writes a Sentinel page every Monday listing the pages changed in the past week. Set a parent page to keep the digests together.",
            [trigger, changes, page],
            [Connect(trigger, "main", changes, "main"), Connect(changes, "main", page, "main")]);
    }

    private static AutomationWorkflowGraphPackage StaleNudgesGraph()
    {
        var trigger = NewNode("Mondays 9am", "core.scheduleTrigger", 120, 160, "{\"intervalMinutes\":60,\"cronExpression\":\"0 9 * * 1\"}");
        var stale = NewNode("Nudge owners of stale pages", "wiki.stalePages", 420, 160, "{\"days\":180,\"nudgeOwners\":true}");
        return new AutomationWorkflowGraphPackage(
            "Sentinel: stale page nudges",
            "Each Monday, owners of pages untouched for six months get one bell notification asking whether they're still right (at most once per six months each).",
            [trigger, stale],
            [Connect(trigger, "main", stale, "main")]);
    }

    private static AutomationWorkflowGraphPackage OrphanPagesGraph()
    {
        var trigger = NewNode("1st of the month", "core.scheduleTrigger", 120, 160, "{\"intervalMinutes\":60,\"cronExpression\":\"0 9 1 * *\"}");
        var orphans = NewNode("Find orphan pages", "wiki.orphanPages", 420, 160, "{\"limit\":20}");
        var page = NewNode("Write the to-do page", "wiki.createPage", 720, 160, "{\"title\":\"Pages to link up\",\"parentWikiPageId\":\"\",\"blocksJson\":\"{{ $json.blocksJson }}\"}");
        return new AutomationWorkflowGraphPackage(
            "Sentinel: orphan pages",
            "Monthly to-do page of pages nothing links to, with related pages to link each from.",
            [trigger, orphans, page],
            [Connect(trigger, "main", orphans, "main"), Connect(orphans, "main", page, "main")]);
    }

    public static AutomationStarterWorkflow? Find(string key) =>
        All.FirstOrDefault(item => string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase));

    // The point of shipping this one is that adding a new event source becomes "copy this, change
    // the URL" instead of new C# per site. Any page publishing schema.org Event markup works,
    // which is most venue, chamber and city calendars.
    private static AutomationWorkflowGraphPackage LocalEventsScrapeGraph()
    {
        var trigger = NewNode("Every 6 hours", "core.scheduleTrigger", 120, 160,
            "{\"intervalMinutes\":360,\"cronExpression\":\"\"}");
        // The Macon Centreplex calendar (21-11-26): it publishes schema.org events, accepts the
        // workflow engine's own User-Agent, and its robots.txt allows it. This used to fetch
        // Eventbrite posing as Chrome, which the house rules forbid (Eventbrite refuses the server
        // with an honest User-Agent, so it was dropped as a source on 28-11-26).
        var fetch = NewNode("Fetch events page", "core.httpRequest", 400, 160,
            "{\"method\":\"GET\",\"url\":\"https://www.maconcentreplex.org/events/\",\"headers\":{},\"body\":\"\"}");
        // maxMiles 25 keeps it to things worth driving to from Kathleen; online listings are
        // dropped by default because they are tagged to a town but happen nowhere near it.
        var extract = NewNode("Extract events", "civic.extractEvents", 680, 160,
            "{\"html\":\"{{ $json.body }}\",\"includeOnline\":false,\"maxMiles\":25,\"limit\":50}");
        return new AutomationWorkflowGraphPackage(
            "Local events: scrape a calendar",
            "Fetches a public events page every 6 hours and extracts its schema.org listings. Change the URL to point at any venue, chamber or city calendar, then add a Database Row node to store what it finds.",
            [trigger, fetch, extract],
            [Connect(trigger, "main", fetch, "main"), Connect(fetch, "main", extract, "main")]);
    }

    private static AutomationWorkflowGraphPackage CrmDealWonNotifyGraph()
    {
        var trigger = NewNode("Deal changed", "database.rowChangedTrigger", 120, 160,
            "{\"wikiDatabaseId\":\"\",\"conditions\":[]}");
        var notify = NewNode("Notify owner", "core.notify", 420, 160,
            "{\"to\":\"\",\"subject\":\"Deal won\",\"message\":\"A deal just moved to Won: {{ $json }}\"}");
        return new AutomationWorkflowGraphPackage(
            "CRM: Notify on deal won",
            "Emails someone when a watched database row changes - add a Stage-equals-Won condition once the database is connected.",
            [trigger, notify],
            [Connect(trigger, "main", notify, "main")]);
    }

    private static AutomationWorkflowGraphPackage ScheduledDigestGraph()
    {
        var trigger = NewNode("Weekly schedule", "core.scheduleTrigger", 120, 160, "{\"intervalMinutes\":60,\"cronExpression\":\"0 9 * * 1\"}");
        var template = NewNode("Build message", "core.template", 420, 160, "{\"outputField\":\"digest\",\"template\":\"Weekly digest for {{ $json.scheduledAt }}.\"}");
        var notify = NewNode("Send digest", "core.notify", 720, 160, "{\"to\":\"\",\"subject\":\"Weekly digest\",\"message\":\"{{ $json.digest }}\"}");
        return new AutomationWorkflowGraphPackage(
            "Scheduled digest",
            "Builds and emails a short message every Monday morning - replace the template with a real summary.",
            [trigger, template, notify],
            [Connect(trigger, "main", template, "main"), Connect(template, "main", notify, "main")]);
    }

    private static AutomationWorkflowGraphPackage WebhookRelayGraph()
    {
        var trigger = NewNode("Incoming webhook", "core.webhookTrigger", 120, 160, "{\"path\":\"incoming-relay\"}");
        var forward = NewNode("Forward payload", "core.httpRequest", 420, 160, "{\"method\":\"POST\",\"url\":\"https://example.com/webhook\",\"headers\":{},\"body\":\"{{ $json }}\"}");
        return new AutomationWorkflowGraphPackage(
            "Webhook relay",
            "Receives a webhook call and forwards its payload to another URL.",
            [trigger, forward],
            [Connect(trigger, "main", forward, "main")]);
    }

    private static AutomationNodeView NewNode(string name, string typeKey, double x, double y, string parametersJson) => new(
        Guid.NewGuid(), name, typeKey, 1, x, y, parametersJson, null, false, false, false, 1, 0, 0, string.Empty);

    private static AutomationConnectionView Connect(AutomationNodeView source, string sourceOutput, AutomationNodeView target, string targetInput) =>
        new(Guid.NewGuid(), source.Id, sourceOutput, target.Id, targetInput);
}
