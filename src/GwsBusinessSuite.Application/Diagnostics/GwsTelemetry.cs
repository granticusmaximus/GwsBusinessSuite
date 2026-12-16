using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace GwsBusinessSuite.Application.Diagnostics;

// OpenTelemetry-compatible tracing and metrics source for GWS Business Suite 1.0.
// Standard .NET ActivitySource & Meter instruments work out-of-the-box with any OTLP exporter,
// dotnet-counters, or in-process MeterListener/ActivityListener tests.
public static class GwsTelemetry
{
    public const string SourceName = "GwsBusinessSuite";
    public const string Version = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(SourceName, Version);
    public static readonly Meter Meter = new(SourceName, Version);

    public static readonly Counter<long> AutomationRunsStarted =
        Meter.CreateCounter<long>("gws.automation.runs.started", description: "Total workflow automation runs started.");

    public static readonly Counter<long> AutomationRunsCompleted =
        Meter.CreateCounter<long>("gws.automation.runs.completed", description: "Total workflow automation runs finished (tagged by status).");

    public static readonly Counter<long> AutomationNodeExecutions =
        Meter.CreateCounter<long>("gws.automation.nodes.executed", description: "Total workflow automation node executions (tagged by type, status, pinned).");

    public static readonly Histogram<double> AutomationNodeDurationMs =
        Meter.CreateHistogram<double>("gws.automation.node.duration", unit: "ms", description: "Workflow automation node execution duration in milliseconds.");

    public static readonly Counter<long> SocialPostsPublished =
        Meter.CreateCounter<long>("gws.growth.social.published", description: "Total social post destinations published.");
}
