using Warden.Models;
using Warden.Services.Layout;

namespace Warden.Services;

// content/incidents/*.md is scanned as ordinary pages by ContentService; this just filters/sorts that set for the status page and /api/status
internal enum IncidentPhase { Planned, Active, Ended }

internal static class IncidentContent
{
    private const string FolderPrefix = "incidents/";
    public const int DefaultIncidentWindowDays = 7;
    public const int DefaultIncidentMaxShown = 10;
    public const int DefaultMaintenanceWindowDays = 14;
    public const int DefaultMaintenanceMaxShown = 10;

    public static DateTimeOffset StartOf(DocumentationPage page) => page.Date is { } date ? ToInstant(date) : default;

    public static DateTimeOffset? EndOf(DocumentationPage page) => page.End is { } end ? ToInstant(end) : null;

    public static IncidentPhase PhaseOf(DocumentationPage page, DateTimeOffset now) =>
        now < StartOf(page) ? IncidentPhase.Planned
        : EndOf(page) is { } end && end <= now ? IncidentPhase.Ended
        : IncidentPhase.Active;

    private static DateTimeOffset ElapsedEndOf(DocumentationPage page, DateTimeOffset now) =>
        EndOf(page) is { } end && end < now ? end : now;

    // yaml hands back utc for Z, local for an explicit offset, unspecified for none; unspecified means server tz
    internal static DateTimeOffset ToInstant(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value).ToUniversalTime(),
        _ => new DateTimeOffset(value, TimeZoneInfo.Local.GetUtcOffset(value)).ToUniversalTime(),
    };

    private static IEnumerable<DocumentationPage> InFolder(IReadOnlyList<DocumentationPage> pages, bool maintenance) =>
        pages.Where(p => p.OriginalRelativePath?.StartsWith(FolderPrefix, StringComparison.Ordinal) == true
                          && p.Maintenance == maintenance);

    // ongoing and pinned always show; a resolved one ages out after windowDays; pinned first, then newest
    public static List<DocumentationPage> RecentIncidents(IReadOnlyList<DocumentationPage> pages, DateTimeOffset now, int windowDays, int maxShown) =>
        [.. InFolder(pages, maintenance: false)
              .Where(p => p.Pinned || EndOf(p) is not { } end || end >= now.AddDays(-windowDays))
              .OrderByDescending(p => p.Pinned)
              .ThenByDescending(StartOf)
              .Take(maxShown)];

    // an active window always shows; a planned one ages in once it's within windowDays of starting
    public static List<DocumentationPage> UpcomingMaintenance(IReadOnlyList<DocumentationPage> pages, DateTimeOffset now, int windowDays, int maxShown) =>
        [.. InFolder(pages, maintenance: true)
              .Where(p => EndOf(p) >= now && StartOf(p) <= now.AddDays(windowDays))
              .OrderBy(StartOf)
              .Take(maxShown)];

    // explicit lookup for one calendar day (via the history-bar tick filter); ignores the rolling window so older/further-out items are still findable
    public static List<DocumentationPage> IncidentsOnDay(IReadOnlyList<DocumentationPage> pages, DateOnly day, int maxShown) =>
        [.. InFolder(pages, maintenance: false)
              .Where(p => OverlapsDay(StartOf(p), EndOf(p) ?? DateTimeOffset.UtcNow, day))
              .OrderByDescending(StartOf)
              .Take(maxShown)];

    public static List<DocumentationPage> MaintenanceOnDay(IReadOnlyList<DocumentationPage> pages, DateOnly day, int maxShown) =>
        [.. InFolder(pages, maintenance: true)
              .Where(p => EndOf(p) is { } end && OverlapsDay(StartOf(p), end, day))
              .OrderBy(StartOf)
              .Take(maxShown)];

    private static bool OverlapsDay(DateTimeOffset start, DateTimeOffset end, DateOnly day)
    {
        var dayStart = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        return start < dayStart.AddDays(1) && end >= dayStart;
    }

    private static IEnumerable<string> ExpandMonitors(IReadOnlyList<string> monitors, IReadOnlyList<string> allMonitorIds) =>
        monitors.Any(id => string.Equals(id, "all", StringComparison.OrdinalIgnoreCase)) ? allMonitorIds : monitors;

    // uptime-kuma-style: a monitor named in an active window's `monitors:` list shows Maintenance instead of Up/Down, and is excluded from the "some systems down" banner
    public static HashSet<string> ActiveMaintenanceMonitorIds(IReadOnlyList<DocumentationPage> pages, DateTimeOffset now, IReadOnlyList<string> allMonitorIds)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in InFolder(pages, maintenance: true))
        {
            if (page.Monitors is not { Count: > 0 } monitors || page.End is null || PhaseOf(page, now) != IncidentPhase.Active)
                continue;
            foreach (var id in ExpandMonitors(monitors, allMonitorIds))
                ids.Add(id);
        }
        return ids;
    }

    // same idea, for an unresolved incident's `monitors:` list; a declared incident is more authoritative than
    // the raw heartbeat (it covers what a simple up/down ping can't, like "API responses degraded"), so this
    // wins over both the heartbeat and an active maintenance window on the same monitor - see StatusOverride
    public static Dictionary<string, MonitorStatus> ActiveIncidentMonitorIds(IReadOnlyList<DocumentationPage> pages, DateTimeOffset now, IReadOnlyList<string> allMonitorIds)
    {
        var ids = new Dictionary<string, MonitorStatus>(StringComparer.Ordinal);
        foreach (var page in InFolder(pages, maintenance: false))
        {
            if (page.Monitors is not { Count: > 0 } monitors || PhaseOf(page, now) != IncidentPhase.Active || IsNotice(page))
                continue;
            var status = IncidentStatus(page);
            foreach (var id in ExpandMonitors(monitors, allMonitorIds))
                // two open incidents on one monitor: the harsher one wins, so a degraded note can never soften a real outage
                if (!ids.TryGetValue(id, out var existing) || existing != MonitorStatus.Down)
                    ids[id] = status;
        }
        return ids;
    }

    // only "degraded" is recognised; anything else (including unset) keeps the historical meaning, a full outage
    public static MonitorStatus IncidentStatus(DocumentationPage page) =>
        string.Equals(page.Status, "degraded", StringComparison.OrdinalIgnoreCase) ? MonitorStatus.Degraded : MonitorStatus.Down;

    // informational: listed, never changes a monitor or the banner
    public static bool IsNotice(DocumentationPage page) =>
        string.Equals(page.Status, "notice", StringComparison.OrdinalIgnoreCase);

    // day-filtered counterpart of ActiveIncidentMonitorIds: "active" becomes "overlapped that calendar day"
    public static Dictionary<string, MonitorStatus> IncidentMonitorIdsOnDay(IReadOnlyList<DocumentationPage> pages, DateOnly day, IReadOnlyList<string> allMonitorIds)
    {
        var ids = new Dictionary<string, MonitorStatus>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        foreach (var page in InFolder(pages, maintenance: false))
        {
            if (page.Monitors is not { Count: > 0 } monitors || PhaseOf(page, now) == IncidentPhase.Planned || !OverlapsDay(StartOf(page), ElapsedEndOf(page, now), day) || IsNotice(page))
                continue;
            var status = IncidentStatus(page);
            foreach (var id in ExpandMonitors(monitors, allMonitorIds))
                if (!ids.TryGetValue(id, out var existing) || existing != MonitorStatus.Down)
                    ids[id] = status;
        }
        return ids;
    }

    // day-filtered counterpart of ActiveMaintenanceMonitorIds
    public static HashSet<string> MaintenanceMonitorIdsOnDay(IReadOnlyList<DocumentationPage> pages, DateOnly day, IReadOnlyList<string> allMonitorIds)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var page in InFolder(pages, maintenance: true))
        {
            if (page.Monitors is not { Count: > 0 } monitors || EndOf(page) is not { } end || !OverlapsDay(StartOf(page), end, day))
                continue;
            foreach (var id in ExpandMonitors(monitors, allMonitorIds))
                ids.Add(id);
        }
        return ids;
    }

    // declared downtime per day
    public sealed record IncidentDay(TimeSpan Down, TimeSpan Degraded)
    {
        public static readonly IncidentDay None = new(TimeSpan.Zero, TimeSpan.Zero);
        public double UpPercent => 100.0 * (1 - Down.TotalSeconds / TimeSpan.FromDays(1).TotalSeconds);
    }

    // history bar input
    public static Dictionary<string, Dictionary<DateOnly, IncidentDay>> IncidentDays(IReadOnlyList<DocumentationPage> pages, DateOnly from, DateOnly to, IReadOnlyList<string> allMonitorIds)
    {
        var result = new Dictionary<string, Dictionary<DateOnly, IncidentDay>>(StringComparer.Ordinal);
        var now = DateTimeOffset.UtcNow;
        foreach (var page in InFolder(pages, maintenance: false))
        {
            if (page.Monitors is not { Count: > 0 } monitors || IsNotice(page))
                continue;
            var degraded = IncidentStatus(page) == MonitorStatus.Degraded;
            var start = StartOf(page);
            var end = ElapsedEndOf(page, now);
            var first = DateOnly.FromDateTime(start.UtcDateTime);
            var last = DateOnly.FromDateTime(end.UtcDateTime);
            if (first < from) first = from;
            if (last > to) last = to;
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                var dayStart = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var covered = (end < dayStart.AddDays(1) ? end : dayStart.AddDays(1)) - (start > dayStart ? start : dayStart);
                if (covered <= TimeSpan.Zero) continue;
                foreach (var id in ExpandMonitors(monitors, allMonitorIds))
                {
                    var days = result.TryGetValue(id, out var d) ? d : result[id] = [];
                    var so_far = days.GetValueOrDefault(day, IncidentDay.None);
                    days[day] = degraded ? so_far with { Degraded = so_far.Degraded + covered } : so_far with { Down = so_far.Down + covered };
                }
            }
        }
        return result;
    }

    // precedence: an active incident beats an active maintenance window beats the real heartbeat
    public static MonitorStatus? StatusOverride(string monitorId, IReadOnlyDictionary<string, MonitorStatus> incidentMonitorIds, HashSet<string> maintenanceMonitorIds) =>
        incidentMonitorIds.TryGetValue(monitorId, out var declared) ? declared
        : maintenanceMonitorIds.Contains(monitorId) ? MonitorStatus.Maintenance
        : null;

    public static string IncidentBadgeClass(DocumentationPage page, DateTimeOffset now) =>
        PhaseOf(page, now) == IncidentPhase.Ended ? "resolved"
        : IsNotice(page) ? "notice"
        : PhaseOf(page, now) == IncidentPhase.Planned ? "planned"
        : IncidentStatus(page) == MonitorStatus.Degraded ? "degraded"
        : "down";

    public static string? MaintenanceBadgeClass(DocumentationPage page, DateTimeOffset now) =>
        page.End is null ? null : PhaseOf(page, now) switch
        {
            IncidentPhase.Planned => "planned",
            IncidentPhase.Active => "active",
            _ => "ended",
        };

    public static string BadgeText(Rendering.Localization l, string badgeClass) => badgeClass switch
    {
        "resolved" => l.StatusResolved,
        "notice" => l.StatusNotice,
        "degraded" => l.StatusDegraded,
        "planned" => l.StatusMaintenancePlanned,
        "active" => l.StatusMaintenanceActive,
        "ended" => l.StatusMaintenanceEnded,
        _ => l.StatusDown,
    };

    // server-rendered UTC fallback (no-JS, screen readers before hydration); a script rewrites this to the viewer's own locale/timezone on load
    public static string TimeHtml(DateTimeOffset when)
    {
        var iso = when.ToString("O");
        var fallback = when.UtcDateTime.ToString("d MMM yyyy, HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
        return $"<span class=\"status-time\" data-iso=\"{iso}\">{LayoutProvider.HtmlEncode(fallback)}</span>";
    }
}
