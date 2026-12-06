using Warden.Models;
using Warden.Services;
using Warden.Services.Layout;
using Warden.Services.Rendering;
using Warden.Services.Theming;

namespace Warden.Endpoints;

internal static class StatusEndpoints
{
    // uptime percentage window
    // ticks in history bar
    internal const int HistoryDays = 90;
    // latency chart window
    private const int ResponseChartDays = 30;
    // ticks in card bar, 90 is noise at card width
    // cap so config typo can't flood page
    internal const int MaxHistoryDays = 365;

    // a type this dictionary doesn't know about (a custom deployment's own check) still gets a readable group heading
    private static readonly Dictionary<string, string> TypeGroupLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["http"] = "HTTP",
        ["service_backend"] = "Service health",
        ["ping"] = "Ping",
        ["tcp"] = "TCP",
        ["ftp"] = "FTP",
        ["sftp"] = "SFTP",
        ["database"] = "Database",
        ["dns"] = "DNS",
        ["ssl"] = "SSL certificates",
    };

    // exact routes outrank the content catch-all, so this always wins "/" regardless of registration order
    public static IEndpointRouteBuilder MapStatusEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/", HttpVerbs.GetAndHead, RenderStatus);
        return app;
    }

    private static async Task RenderStatus(HttpContext ctx, HeartbeatStore store, ContentService content, PageResponder responder)
    {
        var l = Localization.Current;
        var monitoring = content.SiteConfig?.Monitoring;
        var authenticated = ctx.User.Identity?.IsAuthenticated == true;
        var targets = (monitoring?.Targets ?? []).Where(t => (authenticated || t.Hidden != true) && t.Enabled != false).ToList();
        var filterDay = ParseFilterDay(ctx.Request.Query["on"]);
        // banner verdict is the h1
        var html = targets.Count == 0
            ? $"<header class=\"page-header\"><h1 class=\"page-title\">{LayoutProvider.HtmlEncode(l.StatusPageTitle)}</h1></header><p class=\"status-unavailable\">{LayoutProvider.HtmlEncode(l.StatusUnavailable)}</p>"
            : BuildStatusHtml(store, targets, await content.GetAllPagesAsync(ctx.RequestAborted), monitoring, filterDay, responder.BasePath, content.SiteConfig?.ShowOverallUptime ?? true);

        var noIndexStatus = content.SiteConfig?.NoIndex?.Status ?? false;
        await responder.WriteAsync(ctx, new PageView(
            Title: l.StatusPageTitle,
            ContentHtml: html,
            CanonicalPath: "",
            Prose: true,
            NoIndex: filterDay is not null || noIndexStatus));
    }

    private static DateOnly? ParseFilterDay(string? raw) =>
        DateOnly.TryParseExact(raw, "yyyy-MM-dd", out var day) ? day : null;

    private static string BuildHeaderFilterIndicator(Localization l, DateOnly day, string basePath) =>
        "<span class=\"status-filter-clear--header\"><span>"
        + LayoutProvider.HtmlEncode(l.StatusFilterShowing(DateFormatter.Current.Medium(day.ToDateTime(TimeOnly.MinValue))))
        + "</span><a href=\"" + basePath + "/#status-incidents\" class=\"status-filter-clear\">"
        + LayoutProvider.HtmlEncode(l.StatusFilterClear) + "</a></span>";

    private static string BuildStatusHtml(HeartbeatStore store, IReadOnlyList<MonitorTarget> targets, IReadOnlyList<DocumentationPage> pages, MonitoringConfig? monitoring, DateOnly? filterDay, string basePath, bool showOverallUptime)
    {
        var l = Localization.Current;
        var allMonitorIds = targets.Select(t => t.Id).ToList();
        // the banner always reads live health, even while a past day is filtered - only the monitor badges below travel back in time
        var expectedInterval = TimeSpan.FromSeconds(Math.Max(5, monitoring?.IntervalSeconds ?? MonitorScheduler.DefaultIntervalSeconds));
        var staleAfter = StaleAfter(expectedInterval);
        var liveIncidentMonitorIds = IncidentContent.ActiveIncidentMonitorIds(pages, DateTimeOffset.UtcNow, allMonitorIds);
        var liveMaintainedIds = IncidentContent.ActiveMaintenanceMonitorIds(pages, DateTimeOffset.UtcNow, allMonitorIds);
        var liveStatuses = targets.Select(t =>
            (t.Name, Status: IncidentContent.StatusOverride(t.Id, liveIncidentMonitorIds, liveMaintainedIds) ?? LatestStatus(store, t.Id, staleAfter))).ToList();

        var incidentMonitorIds = filterDay.HasValue
            ? IncidentContent.IncidentMonitorIdsOnDay(pages, filterDay.Value, allMonitorIds)
            : liveIncidentMonitorIds;
        var maintainedIds = filterDay.HasValue
            ? IncidentContent.MaintenanceMonitorIdsOnDay(pages, filterDay.Value, allMonitorIds)
            : liveMaintainedIds;

        var degradedBelowPercent = monitoring?.DegradedBelowPercent;
        var historyDays = Math.Clamp(monitoring?.HistoryDays ?? HistoryDays, 1, MaxHistoryDays);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var incidentDays = IncidentContent.IncidentDays(pages, today.AddDays(-(historyDays - 1)), today, allMonitorIds);
        var statuses = targets.ToDictionary(t => t.Id, t =>
            IncidentContent.StatusOverride(t.Id, incidentMonitorIds, maintainedIds)
            ?? (filterDay.HasValue ? DayStatus(store, t.Id, filterDay.Value, degradedBelowPercent) : LatestStatus(store, t.Id, staleAfter)));
        var linkedMonitorIds = new HashSet<string>(incidentMonitorIds.Keys, StringComparer.Ordinal);
        linkedMonitorIds.UnionWith(maintainedIds);

        var recentIncidents = filterDay is null
            ? IncidentContent.RecentIncidents(pages, DateTimeOffset.UtcNow, monitoring?.IncidentWindowDays ?? IncidentContent.DefaultIncidentWindowDays, monitoring?.IncidentMaxShown ?? IncidentContent.DefaultIncidentMaxShown)
            : IncidentContent.IncidentsOnDay(pages, filterDay.Value, monitoring?.IncidentMaxShown ?? IncidentContent.DefaultIncidentMaxShown);

        var sb = new System.Text.StringBuilder();
        // past days never change, so only live views refresh
        int? refreshSeconds = filterDay is null ? Math.Max(60, (int)expectedInterval.TotalSeconds) : null;
        AppendBanner(sb, l, liveStatuses, targets.Select(t => store.GetLatest(t.Id)?.Timestamp).Max(), refreshSeconds, store.ConnectivityLostAt is not null);

        if (showOverallUptime)
            AppendOverallUptime(sb, l, store, targets, expectedInterval, historyDays);
        // ongoing incidents pinned above the list
        AppendOngoingIncidents(sb, l, recentIncidents, basePath);

        AppendMonitors(sb, l, store, targets, statuses, linkedMonitorIds, basePath, monitoring?.Group, historyDays, filterDay, degradedBelowPercent, expectedInterval, incidentDays);

        // pinned ongoing incidents not repeated
        var listedIncidents = filterDay is null
            ? recentIncidents.Where(p => p.End is not null).ToList()
            : recentIncidents;
        BuildIncidentsSection(sb, l, listedIncidents, basePath, filterDay);
        BuildMaintenanceSection(sb, l, pages, monitoring, filterDay, basePath);

        return sb.ToString();
    }

    // worst live state sets the verdict
    internal static void AppendBanner(System.Text.StringBuilder sb, Localization l, IReadOnlyList<(string Name, MonitorStatus Status)> statuses, DateTimeOffset? lastChecked, int? refreshSeconds = null, bool offline = false)
    {
        var paused = offline || (lastChecked is not null && statuses.Count > 0 && statuses.All(s => s.Status == MonitorStatus.Unknown));
        var tone = paused ? MonitorStatus.Unknown
            : statuses.Any(s => s.Status == MonitorStatus.Down) ? MonitorStatus.Down
            : statuses.Any(s => s.Status == MonitorStatus.Degraded) ? MonitorStatus.Degraded
            : statuses.Any(s => s.Status == MonitorStatus.Maintenance) ? MonitorStatus.Maintenance
            : lastChecked is not null && statuses.Any(s => s.Status == MonitorStatus.Unknown) ? MonitorStatus.Unknown
            : MonitorStatus.Up;
        var names = string.Join(", ", statuses.Where(s => s.Status == tone).Select(s => s.Name));
        var title = tone switch
        {
            MonitorStatus.Unknown => paused ? l.StatusBannerPaused : l.StatusBannerNoData(names),
            MonitorStatus.Down => l.StatusBannerDown(names),
            MonitorStatus.Degraded => l.StatusBannerDegraded(names),
            MonitorStatus.Maintenance => l.StatusBannerMaintenance(names),
            _ => l.StatusAllOperational,
        };

        sb.Append("<section class=\"status-banner status-banner--").Append(StatusClass(tone)).Append('"');
        if (refreshSeconds is { } seconds)
            sb.Append(" data-refresh=\"").Append(seconds).Append('"');
        sb.Append("><h1 class=\"status-banner-title\" aria-live=\"polite\">").Append(LayoutProvider.HtmlEncode(title)).Append("</h1>");
        if (lastChecked is { } checkedAt)
            sb.Append("<p class=\"status-banner-meta\">").Append(l.StatusLastChecked(IncidentContent.TimeHtml(checkedAt))).Append("</p>");
        sb.Append("</section>");
    }

    // no history at all means the first check has not run yet; a filtered day with nothing is plain no data
    private static string BuildUptimeSpan(Localization l, (double Percent, TimeSpan Span)? uptime, bool firstRun = false) =>
        uptime is { } u
            ? $"<span class=\"status-monitor-uptime select-none\">{LayoutProvider.HtmlEncode(l.StatusUptimeLabel(u.Percent, FormatDuration(u.Span)))}</span>"
            : $"<span class=\"status-monitor-uptime select-none\">{LayoutProvider.HtmlEncode(firstRun ? l.StatusFirstCheck : l.StatusNoData)}</span>";

    private static string BuildMonitorNameSpan(Localization l, MonitorTarget target)
    {
        var name = LayoutProvider.HtmlEncode(target.Name);
        var nameSpan = string.IsNullOrWhiteSpace(target.Name)
            ? $"<span class=\"status-monitor-name\">{name}</span>"
            : $"<span class=\"status-monitor-name\" tabindex=\"0\"><span class=\"status-monitor-name-tip\" role=\"tooltip\">{name}</span><span class=\"status-monitor-name-text\">{name}</span></span>";
        if (target.Hidden != true)
            return nameSpan;
        return nameSpan + "<svg class=\"status-monitor-hidden-icon\" viewBox=\"0 0 24 24\" width=\"14\" height=\"14\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" role=\"img\" aria-label=\""
            + LayoutProvider.HtmlEncode(l.AdminHidden)
            + "\"><path d=\"M9.88 9.88a3 3 0 1 0 4.24 4.24\"/><path d=\"M10.73 5.08A10.43 10.43 0 0 1 12 5c7 0 10 7 10 7a13.16 13.16 0 0 1-1.67 2.68\"/><path d=\"M6.61 6.61A13.526 13.526 0 0 0 2 12s3 7 10 7a9.74 9.74 0 0 0 5.39-1.61\"/><line x1=\"2\" x2=\"22\" y1=\"2\" y2=\"22\"/></svg>";
    }

    private static Dictionary<DateOnly, IncidentContent.IncidentDay>? DaysFor(IReadOnlyDictionary<string, Dictionary<DateOnly, IncidentContent.IncidentDay>>? incidentDays, string monitorId) =>
        incidentDays is not null && incidentDays.TryGetValue(monitorId, out var days) ? days : null;

    private static string BuildFlatMonitorItem(Localization l, HeartbeatStore store, MonitorTarget target, MonitorStatus status, bool linked, string basePath, int historyDays, double? degradedBelowPercent, TimeSpan? expectedInterval, DateOnly? filterDay, Dictionary<DateOnly, IncidentContent.IncidentDay>? incidentDays = null)
    {
        var uptime = filterDay is { } day ? DayUptime(store, target.Id, day, degradedBelowPercent) : store.GetUptime(target.Id, TimeSpan.FromDays(historyDays), expectedInterval);
        var sb = new System.Text.StringBuilder("<li class=\"status-monitor status-monitor--").Append(StatusClass(status)).Append("\">")
          .Append(BuildMonitorNameSpan(l, target))
          .Append(BuildStatusBadge(l, status, linked, basePath));
        sb.Append(BuildUptimeSpan(l, uptime, firstRun: filterDay is null));
        sb.Append(BuildHistoryBar(store, target.Id, basePath, historyDays, degradedBelowPercent, incidentDays));
        sb.Append(BuildResponseTimeChart(store, target.Id, basePath));
        sb.Append("</li>");
        return sb.ToString();
    }

    // status header (overall uptime + pinned ongoing incidents), on for "default" and "dashboard"
    internal static void AppendOverallUptime(System.Text.StringBuilder sb, Localization l, HeartbeatStore store, IReadOnlyList<MonitorTarget> targets, TimeSpan expectedInterval, int historyDays = HistoryDays)
    {
        var measured = targets
            .Select(t => store.GetUptime(t.Id, TimeSpan.FromDays(historyDays), expectedInterval))
            .Where(u => u is not null)
            .Select(u => u!.Value)
            .ToList();
        if (measured.Count == 0) return;

        // the window is however much history actually exists, not the 90 days we asked for - a fresh
        // deployment with a minute of heartbeats must not advertise "100% over the last 90 days"
        var span = measured.Max(u => u.Span);
        // under a day, percent misleads
        var text = span < TimeSpan.FromDays(1)
            ? l.StatusOverallCollecting(FormatDuration(span))
            : l.StatusOverallUptime(measured.Average(u => u.Percent), FormatDuration(span));
        sb.Append("<p class=\"status-overall-uptime select-none\">")
          .Append(LayoutProvider.HtmlEncode(text))
          .Append("</p>");
    }

    private static void AppendOngoingIncidents(System.Text.StringBuilder sb, Localization l, List<DocumentationPage> recentIncidents, string basePath)
    {
        var ongoing = recentIncidents.Where(p => p.End is null).ToList();
        if (ongoing.Count == 0) return;

        sb.Append("<section class=\"status-ongoing-incidents\"><h2 class=\"status-group-heading select-none\">")
          .Append(LayoutProvider.HtmlEncode(l.StatusOngoingIncidentsHeading)).Append("</h2>");
        foreach (var page in ongoing)
            AppendIncidentArticle(sb, l, page, basePath);
        sb.Append("</section>");
    }

    private static string TypeLabel(MonitorTarget target) =>
        TypeGroupLabels.TryGetValue(target.Type, out var known) ? known : target.Type;

    // grouping is opt-in via monitoring.group
    internal static void AppendMonitors(System.Text.StringBuilder sb, Localization l, HeartbeatStore store, IReadOnlyList<MonitorTarget> targets, Dictionary<string, MonitorStatus> statuses, HashSet<string> linkedMonitorIds, string basePath, string? groupBy, int historyDays = HistoryDays, DateOnly? filterDay = null, double? degradedBelowPercent = null, TimeSpan? expectedInterval = null, IReadOnlyDictionary<string, Dictionary<DateOnly, IncidentContent.IncidentDay>>? incidentDays = null)
    {
        Func<MonitorTarget, string>? groupLabel = groupBy switch
        {
            "type" => TypeLabel,
            "custom" => t => string.IsNullOrWhiteSpace(t.Group) ? TypeLabel(t) : t.Group,
            _ => null,
        };

        if (groupLabel is null)
        {
            AppendMonitorSection(sb, l, store, targets, statuses, linkedMonitorIds, basePath, heading: null, historyDays, filterDay, degradedBelowPercent, expectedInterval, showFilterIndicator: true, incidentDays);
            return;
        }

        // the filter-clear indicator rides along on whichever heading renders first, so it sits next to
        // the content it actually filtered instead of duplicating up in the page header
        var first = true;
        foreach (var group in targets.GroupBy(groupLabel, StringComparer.OrdinalIgnoreCase))
        {
            AppendMonitorSection(sb, l, store, group, statuses, linkedMonitorIds, basePath, group.Key, historyDays, filterDay, degradedBelowPercent, expectedInterval, showFilterIndicator: first, incidentDays);
            first = false;
        }
    }

    private static void AppendMonitorSection(System.Text.StringBuilder sb, Localization l, HeartbeatStore store, IEnumerable<MonitorTarget> targets, Dictionary<string, MonitorStatus> statuses, HashSet<string> linkedMonitorIds, string basePath, string? heading, int historyDays, DateOnly? filterDay = null, double? degradedBelowPercent = null, TimeSpan? expectedInterval = null, bool showFilterIndicator = true, IReadOnlyDictionary<string, Dictionary<DateOnly, IncidentContent.IncidentDay>>? incidentDays = null)
    {
        sb.Append("<section class=\"status-group\">");
        if (heading is not null)
        {
            sb.Append("<h2 class=\"status-group-heading select-none\">").Append(LayoutProvider.HtmlEncode(heading));
            if (showFilterIndicator && filterDay is { } day)
                sb.Append(BuildHeaderFilterIndicator(l, day, basePath));
            sb.Append("</h2>");
        }
        sb.Append("<ul class=\"status-monitor-list\">");
        foreach (var target in targets)
        {
            var linked = linkedMonitorIds.Contains(target.Id);
            sb.Append(BuildFlatMonitorItem(l, store, target, statuses[target.Id], linked, basePath, historyDays, degradedBelowPercent, expectedInterval, filterDay, DaysFor(incidentDays, target.Id)));
        }
        sb.Append("</ul></section>");
    }

    // bar height scales to that monitor's busiest day; no successful checks yet renders no chart rather than a fake flat line; bars are real ?on=<day> links like the history ticks, so they're keyboard-focusable too
    private static string BuildResponseTimeChart(HeartbeatStore store, string monitorId, string basePath)
    {
        var l = Localization.Current;
        var days = store.GetResponseTimeHistory(monitorId, ResponseChartDays);
        var max = days.Where(d => d.AvgResponseMs is not null).Select(d => d.AvgResponseMs!.Value).DefaultIfEmpty(0).Max();
        if (max <= 0) return string.Empty;

        var sb = new System.Text.StringBuilder("<div class=\"status-response-chart\" role=\"group\" aria-label=\"")
            .Append(LayoutProvider.HtmlEncode(l.StatusResponseTimeChartLabel(ResponseChartDays))).Append("\">");
        foreach (var day in days)
        {
            var scale = day.AvgResponseMs is { } ms ? Math.Max(0.15, ms / max) : 0;
            var tip = day.AvgResponseMs is { } avg ? $"{Math.Round(avg)} ms · {DateFormatter.Current.Medium(day.Day.ToDateTime(TimeOnly.MinValue))}" : l.StatusNoData;
            sb.Append("<a href=\"").Append(basePath).Append("/?on=").Append(day.Day.ToString("yyyy-MM-dd"))
              .Append("#status-incidents\" class=\"status-tick status-response-bar\" style=\"--bar-h:")
              .Append(scale.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
              .Append("\" data-tip=\"").Append(LayoutProvider.HtmlEncode(tip)).Append("\"></a>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }

    // hand-authored content/incidents/*.md; ongoing and recently-resolved both show, newest first
    private static void BuildIncidentsSection(System.Text.StringBuilder sb, Localization l, List<DocumentationPage> incidents, string basePath, DateOnly? filterDay)
    {
        sb.Append("<section class=\"status-incidents\" id=\"status-incidents\"><h2 class=\"status-group-heading select-none\">")
          .Append(LayoutProvider.HtmlEncode(l.StatusIncidentsHeading));
        if (filterDay is { } day)
            sb.Append(BuildHeaderFilterIndicator(l, day, basePath));
        sb.Append("</h2>");
        if (incidents.Count == 0)
        {
            sb.Append("<p class=\"status-no-incidents\">").Append(LayoutProvider.HtmlEncode(l.StatusNoIncidents)).Append("</p>");
            sb.Append("</section>");
            return;
        }

        foreach (var page in incidents)
            AppendIncidentArticle(sb, l, page, basePath);
        sb.Append("</section>");
    }

    // shared by the incidents list and the ongoing-incidents panel, so a pinned-to-top incident looks like its history entry, not a second alert box
    private static void AppendIncidentArticle(System.Text.StringBuilder sb, Localization l, DocumentationPage page, string basePath)
    {
        var resolved = page.End is not null;
        var badgeClass = IncidentContent.IncidentBadgeClass(page);
        var notice = IncidentContent.IsNotice(page);
        var degraded = IncidentContent.IncidentStatus(page) == MonitorStatus.Degraded;
        var start = IncidentContent.TimeHtml(IncidentContent.StartOf(page));
        var content = resolved
            ? l.StatusOutagePeriod(start, IncidentContent.TimeHtml(IncidentContent.EndOf(page)!.Value))
            : notice ? l.StatusPostedOn(start)
            : degraded ? l.StatusDegradedSince(start)
            : l.StatusDownSince(start);
        var badge = resolved ? l.StatusResolved : notice ? l.StatusNotice : degraded ? l.StatusDegraded : l.StatusDown;
        sb.Append("<article class=\"status-incident\"><div class=\"status-incident-head\"><h3 class=\"status-incident-title\"><a href=\"")
          .Append(UrlPaths.Href(basePath, page.Path)).Append("\">")
          .Append(LayoutProvider.HtmlEncode(page.Title)).Append("</a></h3>")
          .Append("<span class=\"status-incident-badge status-incident-badge--").Append(badgeClass).Append("\">")
          .Append(LayoutProvider.HtmlEncode(badge)).Append("</span>")
          .Append("</div><div class=\"status-incident-content\">")
          .Append(content)
          .Append("</div></article>");
    }

    // hand-authored content/incidents/*.md with maintenance: true; drops off once End passes
    private static void BuildMaintenanceSection(System.Text.StringBuilder sb, Localization l, IReadOnlyList<DocumentationPage> pages, MonitoringConfig? monitoring, DateOnly? filterDay, string basePath)
    {
        var now = DateTimeOffset.UtcNow;
        var maxShown = monitoring?.MaintenanceMaxShown ?? IncidentContent.DefaultMaintenanceMaxShown;
        var upcoming = filterDay is { } day
            ? IncidentContent.MaintenanceOnDay(pages, day, maxShown)
            : IncidentContent.UpcomingMaintenance(pages, now, monitoring?.MaintenanceWindowDays ?? IncidentContent.DefaultMaintenanceWindowDays, maxShown);
        if (upcoming.Count == 0) return;

        sb.Append("<section class=\"status-maintenance\"><h2 class=\"status-group-heading select-none\">")
          .Append(LayoutProvider.HtmlEncode(l.StatusMaintenanceHeading)).Append("</h2>");
        foreach (var page in upcoming)
        {
            var start = IncidentContent.StartOf(page);
            var end = IncidentContent.EndOf(page)!.Value;
            var badgeClass = IncidentContent.MaintenanceBadgeClass(page, now);
            var badgeText = badgeClass == "active" ? l.StatusMaintenanceActive : l.StatusMaintenancePlanned;
            sb.Append("<article class=\"status-maintenance-item status-maintenance-item--").Append(badgeClass).Append("\">")
              .Append("<div class=\"status-maintenance-head\"><h3 class=\"status-maintenance-title\"><a href=\"")
              .Append(UrlPaths.Href(basePath, page.Path)).Append("\">")
              .Append(LayoutProvider.HtmlEncode(page.Title)).Append("</a></h3><span class=\"status-maintenance-badge status-maintenance-badge--").Append(badgeClass).Append("\">")
              .Append(LayoutProvider.HtmlEncode(badgeText))
              .Append("</span></div><div class=\"status-maintenance-window\">")
              .Append(l.StatusMaintenanceWindow(IncidentContent.TimeHtml(start), IncidentContent.TimeHtml(end)))
              .Append("</div>");
            if (page.Description is { Length: > 0 } description)
                sb.Append("<p class=\"status-maintenance-description\">").Append(LayoutProvider.HtmlEncode(description)).Append("</p>");
            sb.Append("</article>");
        }
        sb.Append("</section>");
    }

    internal static string FormatDuration(TimeSpan span) => span switch
    {
        { TotalDays: >= 1 } => $"{(int)Math.Round(span.TotalDays)}d",
        { TotalHours: >= 1 } => $"{(int)Math.Round(span.TotalHours)}h",
        // "min", never "m": a bare "m" next to "d"/"h" reads as months to half the people who see it
        _ => $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))} min",
    };

    // one tick per calendar day, links to ?on=<day>; the dashboard card grid passes a shorter window than the flat list's HistoryDays, since 90 ticks reads as noise at card width
    private static string BuildHistoryBar(HeartbeatStore store, string monitorId, string basePath, int windowDays = HistoryDays, double? degradedBelowPercent = null, Dictionary<DateOnly, IncidentContent.IncidentDay>? incidentDays = null)
    {
        var l = Localization.Current;
        var days = store.GetDailyStatus(monitorId, windowDays, degradedBelowPercent);
        var sb = new System.Text.StringBuilder("<div class=\"status-monitor-bar\">");

        foreach (var measured in days)
        {
            // measured down never softened
            var day = measured;
            string? declaredLabel = null;
            if (incidentDays is not null && incidentDays.TryGetValue(measured.Day, out var declared) && measured.Status != MonitorStatus.Down)
            {
                var fullDay = declared.Down >= TimeSpan.FromDays(1);
                day = measured with
                {
                    Status = fullDay ? MonitorStatus.Down : MonitorStatus.Degraded,
                    UpPercent = measured.Status == MonitorStatus.Unknown ? 100 : Math.Min(measured.UpPercent, declared.UpPercent),
                };
                // no checks that day: say what was declared
                if (measured.Status == MonitorStatus.Unknown)
                    declaredLabel = declared.Down > TimeSpan.Zero ? $"{l.StatusDown} {FormatDuration(declared.Down)}" : $"{l.StatusDegraded} {FormatDuration(declared.Degraded)}";
            }
            var cls = day.Status switch { MonitorStatus.Up => "up", MonitorStatus.Down => "down", MonitorStatus.Degraded => "degraded", _ => "unknown" };
            var label = declaredLabel ?? day.Status switch
            {
                MonitorStatus.Up => l.StatusOperational,
                MonitorStatus.Down => l.StatusDown,
                MonitorStatus.Degraded when day.UpPercent < 100 => $"{l.StatusDegraded} ({day.UpPercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}%)",
                MonitorStatus.Degraded => l.StatusDegraded,
                _ => l.StatusNoData,
            };
            var tip = LayoutProvider.HtmlEncode($"{label} · {DateFormatter.Current.Medium(day.Day.ToDateTime(TimeOnly.MinValue))}");
            // a day without data has nothing to open
            if (day.Status == MonitorStatus.Unknown)
            {
                sb.Append("<span class=\"status-tick status-tick--unknown\" data-tip=\"").Append(tip).Append("\" aria-label=\"").Append(tip).Append("\"></span>");
                continue;
            }
            sb.Append("<a href=\"").Append(basePath).Append("/?on=").Append(day.Day.ToString("yyyy-MM-dd"))
              .Append("#status-incidents\" class=\"status-tick status-tick--").Append(cls).Append("\" data-tip=\"")
              .Append(tip).Append("\" aria-label=\"").Append(tip).Append("\"></a>");
        }

        sb.Append("</div>");
        return sb.ToString();
    }

    internal static TimeSpan StaleAfter(TimeSpan expectedInterval) =>
        expectedInterval * 3 + TimeSpan.FromSeconds(MonitorScheduler.CheckTimeoutSeconds);

    internal static MonitorStatus LatestStatus(HeartbeatStore store, string monitorId, TimeSpan staleAfter) =>
        store.GetLatest(monitorId) is { } beat && beat.Timestamp >= DateTimeOffset.UtcNow - staleAfter
            ? (beat.Data.Up ? MonitorStatus.Up : MonitorStatus.Down)
            : MonitorStatus.Unknown;

    private static DailyStatus? DayEntry(HeartbeatStore store, string monitorId, DateOnly day, double? degradedBelowPercent)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var windowDays = Math.Clamp(today.DayNumber - day.DayNumber + 1, 1, MaxHistoryDays);
        return store.GetDailyStatus(monitorId, windowDays, degradedBelowPercent).FirstOrDefault(d => d.Day == day);
    }

    private static MonitorStatus DayStatus(HeartbeatStore store, string monitorId, DateOnly day, double? degradedBelowPercent) =>
        DayEntry(store, monitorId, day, degradedBelowPercent)?.Status ?? MonitorStatus.Unknown;

    private static (double Percent, TimeSpan Span)? DayUptime(HeartbeatStore store, string monitorId, DateOnly day, double? degradedBelowPercent)
    {
        var entry = DayEntry(store, monitorId, day, degradedBelowPercent);
        return entry is null || entry.Status == MonitorStatus.Unknown ? null : (entry.UpPercent, TimeSpan.FromDays(1));
    }

    private static string StatusClass(MonitorStatus status) => status switch
    {
        MonitorStatus.Up => "up",
        MonitorStatus.Down => "down",
        MonitorStatus.Maintenance => "maintenance",
        MonitorStatus.Degraded => "degraded",
        _ => "unknown",
    };

    private static string StatusLabel(Localization l, MonitorStatus status) => status switch
    {
        MonitorStatus.Up => l.StatusOperational,
        MonitorStatus.Down => l.StatusDown,
        MonitorStatus.Maintenance => l.StatusMonitorMaintenance,
        MonitorStatus.Degraded => l.StatusDegraded,
        _ => l.StatusUnknown,
    };

    // links straight to today's filtered incidents/maintenance view, reusing the same ?on= day filter the ticks use
    private static string BuildStatusBadge(Localization l, MonitorStatus status, bool linked, string basePath)
    {
        var label = LayoutProvider.HtmlEncode(StatusLabel(l, status));
        if (!linked)
            return $"<span class=\"status-monitor-badge select-none\">{label}</span>";
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime).ToString("yyyy-MM-dd");
        return $"<a href=\"{basePath}/?on={today}#status-incidents\" class=\"status-monitor-badge select-none\">{label}</a>";
    }
}
