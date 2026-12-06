using Microsoft.AspNetCore.Http.HttpResults;
using Warden.Configuration;
using Warden.Models;
using Warden.Services;

namespace Warden.Endpoints;

internal static class ApiEndpoints
{
    private static readonly TimeSpan UptimeWindow = TimeSpan.FromHours(24);

    public static IEndpointRouteBuilder MapApiEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");
        api.MapMethods("/pages", HttpVerbs.GetAndHead, GetPages).RequireRateLimiting(RateLimitPolicies.Api);
        api.MapMethods("/status", HttpVerbs.GetAndHead, GetStatus).RequireRateLimiting(RateLimitPolicies.Api);
        // NOT rate-limited; the hot-reload script polls this every few seconds
        api.MapMethods("/build-version", HttpVerbs.GetAndHead, GetBuildVersion);
        return app;
    }

    // public page metadata only; no OriginalRelativePath or other server file paths
    internal static async Task<Ok<List<PageSummary>>> GetPages(ContentService docs, CancellationToken cancellationToken)
    {
        var pages = await docs.GetAllPagesAsync(cancellationToken);
        var items = pages
            .OrderBy(p => p.Path)
            .Select(p => new PageSummary(p.Path, p.Title, p.Description, p.LastModified))
            .ToList();
        return TypedResults.Ok(items);
    }

    internal static async Task<Ok<StatusApiResponse>> GetStatus(HeartbeatStore store, ContentService content, CancellationToken cancellationToken)
    {
        var monitoring = content.SiteConfig?.Monitoring;
        var targets = (monitoring?.Targets ?? []).Where(t => t.Hidden != true && t.Enabled != false).ToList();
        var pages = await content.GetAllPagesAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        // stored/compared in UTC; converted to the TZ env var's zone only for the response, matching the reported `tz`
        DateTimeOffset ToLocal(DateTimeOffset dto) => TimeZoneInfo.ConvertTime(dto, TimeZoneInfo.Local);
        DateTimeOffset? ToLocalOrNull(DateTimeOffset? dto) => dto is { } d ? ToLocal(d) : null;

        var allMonitorIds = targets.Select(t => t.Id).ToList();
        var incidentMonitorIds = IncidentContent.ActiveIncidentMonitorIds(pages, now, allMonitorIds);
        var maintainedIds = IncidentContent.ActiveMaintenanceMonitorIds(pages, now, allMonitorIds);
        var staleAfter = StatusEndpoints.StaleAfter(TimeSpan.FromSeconds(Math.Max(5, monitoring?.IntervalSeconds ?? MonitorScheduler.DefaultIntervalSeconds)));
        var monitors = targets.Select(t =>
        {
            var latest = store.GetLatest(t.Id);
            var overridden = IncidentContent.StatusOverride(t.Id, incidentMonitorIds, maintainedIds);
            var status = overridden switch
            {
                MonitorStatus.Down => "down",
                MonitorStatus.Maintenance => "maintenance",
                MonitorStatus.Degraded => "degraded",
                _ => StatusEndpoints.LatestStatus(store, t.Id, staleAfter) switch
                {
                    MonitorStatus.Up => "up",
                    MonitorStatus.Down => "down",
                    _ => "unknown",
                },
            };
            var uptime = store.GetUptime(t.Id, UptimeWindow);
            var pct = uptime?.Percent is { } p ? Math.Round(p, 2) : (double?)null;
            return new ApiMonitorStatus(t.Name.ToLowerInvariant(), status, pct, ToLocalOrNull(latest?.Timestamp));
        }).ToList();

        var incidents = IncidentContent
            .RecentIncidents(pages, now, monitoring?.IncidentWindowDays ?? IncidentContent.DefaultIncidentWindowDays, monitoring?.IncidentMaxShown ?? IncidentContent.DefaultIncidentMaxShown)
            .Select(p => new ApiIncident(p.Path, p.Title, p.Description, ToLocal(IncidentContent.StartOf(p)), ToLocalOrNull(IncidentContent.EndOf(p)), IncidentContent.IncidentBadgeClass(p), p.Pinned))
            .ToList();

        var maintenance = IncidentContent
            .UpcomingMaintenance(pages, now, monitoring?.MaintenanceWindowDays ?? IncidentContent.DefaultMaintenanceWindowDays, monitoring?.MaintenanceMaxShown ?? IncidentContent.DefaultMaintenanceMaxShown)
            .Select(p => new ApiMaintenanceWindow(p.Path, p.Title, ToLocal(IncidentContent.StartOf(p)), ToLocal(IncidentContent.EndOf(p)!.Value), p.Description, IncidentContent.MaintenanceBadgeClass(p, now)))
            .ToList();

        return TypedResults.Ok(new StatusApiResponse(monitors, incidents, maintenance, TimeZoneInfo.Local.Id));
    }

    internal static Ok<BuildVersionResponse> GetBuildVersion(HttpContext context, ContentService docs)
    {
        // "no-store" not just "no-cache"; the hot-reload poll needs the live value every time.
        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        context.Response.Headers.Pragma = "no-cache";
        return TypedResults.Ok(new BuildVersionResponse(docs.BuildVersion));
    }
}
