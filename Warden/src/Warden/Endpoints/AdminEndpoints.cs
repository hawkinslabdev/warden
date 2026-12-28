using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Antiforgery;
using Warden.Configuration;
using Warden.Models;
using Warden.Services;
using Warden.Services.Admin;
using Warden.Services.Layout;
using Warden.Services.Rendering;

namespace Warden.Endpoints;

internal static class AdminEndpoints
{
    private const int MaxWebhooks = 20;
    private const int MaxBodyLength = 20_000;
    internal const int MaxHeartbeatsPerMonitor = 6_000_000;
    private const int MaxTitleLength = 200;
    private const int MaxDescriptionLength = 300;

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app, AuthOptions auth)
    {
        var admin = app.MapGroup(auth.AdminPath)
            .RequireAuthorization(AuthEndpoints.AdminPolicy)
            .RequireRateLimiting(RateLimitPolicies.Admin);

        // ReadFormAsync skips UseAntiforgery's automatic validation
        admin.AddEndpointFilter(async (context, next) =>
        {
            if (!HttpMethods.IsPost(context.HttpContext.Request.Method))
                return await next(context);
            try
            {
                await context.HttpContext.RequestServices
                    .GetRequiredService<IAntiforgery>()
                    .ValidateRequestAsync(context.HttpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Back(context.HttpContext, "stale-form");
            }
            return await next(context);
        });

        admin.MapGet("", RenderAdmin);
        // one form, one write: monitors, their order, webhooks and timing land together or not at all
        admin.MapPost("/settings", SaveSettings);
        admin.MapPost("/undo", UndoSettings);
        admin.MapPost("/restore", RestoreSection);
        admin.MapPost("/reset", ResetMonitor);
        admin.MapPost("/incident", ComposeIncident);
        admin.MapPost("/webhook-test", TestWebhook);
        admin.MapPost("/webhook-remove", RemoveWebhook);
        return app;
    }

    private static Task RenderAdmin(HttpContext ctx, ContentService content, HeartbeatStore store, PageResponder responder, AuthOptions auth, IAntiforgery antiforgery) =>
        WriteAdminAsync(ctx, content, store, responder, auth, antiforgery, ctx.Request.Query["flash"].ToString(), draft: null);

    private static async Task WriteAdminAsync(HttpContext ctx, ContentService content, HeartbeatStore store, PageResponder responder, AuthOptions auth, IAntiforgery antiforgery, string? flash, IncidentDraft? draft)
    {
        var monitoring = content.SiteConfig?.Monitoring;
        var overrides = await ctx.RequestServices.GetRequiredService<AdminOverrideStore>().GetMonitoringAsync(ctx.RequestAborted);
        var html = AdminPage.Render(
            monitoring,
            await LiveStatusesAsync(content, store, monitoring, ctx.RequestAborted),
            auth,
            responder.BasePath,
            antiforgery.GetAndStoreTokens(ctx),
            Subject(ctx),
            flash,
            draft,
            Revision(monitoring),
            AdminPage.SectionKeys.Where(s => s.Value.Any(k => overrides?.ContainsKey(k) == true)).Select(s => s.Key).ToHashSet(),
            canUndo: ctx.Request.Query["undo"] == "1",
            content.ConfigError is { } error ? Localization.Current.AdminConfigInvalid(error.Line) : null);

        await responder.WriteAsync(ctx, new PageView(
            Title: Localization.Current.AdminTitle,
            ContentHtml: html,
            CanonicalPath: auth.AdminPath.TrimStart('/'),
            // a settings surface, not an article: no 680px reading measure or 1.125rem/1.7 prose rhythm
            Prose: false,
            NoIndex: true,
            NoStore: true));
    }

    // same verdict as the public page
    private static async Task<Dictionary<string, MonitorStatus>> LiveStatusesAsync(ContentService content, HeartbeatStore store, MonitoringConfig? monitoring, CancellationToken ct)
    {
        var ids = (monitoring?.Targets ?? []).Select(t => t.Id).Distinct().ToList();
        var pages = await content.GetAllPagesAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var incidents = IncidentContent.ActiveIncidentMonitorIds(pages, now, ids);
        var maintained = IncidentContent.ActiveMaintenanceMonitorIds(pages, now, ids);
        var staleAfter = StatusEndpoints.StaleAfter(MonitorScheduler.CheckInterval(monitoring));
        return ids.ToDictionary(id => id, id =>
            IncidentContent.StatusOverride(id, incidents, maintained)
            ?? StatusEndpoints.LatestStatus(store, id, staleAfter));
    }

    private static async Task<IResult> SaveSettings(HttpContext ctx, AdminConfigWriter writer, ContentService content, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        if (IsStale(form, content))
            return Back(ctx, "settings-changed");
        var current = content.SiteConfig?.Monitoring;

        // parsed and validated before the file is touched, so a rejected value never half-writes the config
        var edits = new List<MonitorEdit>();
        foreach (var raw in form["monitorId"])
        {
            if (raw is not { Length: > 0 } id)
                continue;
            if (!TryBoundedInt(form[$"retries:{id}"], 0, 100, out var retries))
                return Back(ctx, "bad-number");
            edits.Add(new MonitorEdit(
                id,
                Enabled: form[$"enabled:{id}"] == "on",
                Hidden: form[$"hidden:{id}"] == "on",
                Retries: retries));
        }

        // empty when scripting is off; the stored order is then left exactly as it is
        var order = form["order"].ToString()
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // the panel always renders at least one blank webhook row, so no "url" at all means the section
        // was not part of this post and the stored list is left alone rather than emptied
        var webhooksPosted = form["url"].Count > 0;
        if (ReadWebhooks(form, current?.Webhooks ?? [], out var webhooks) is { } webhookError)
            return Back(ctx, webhookError);

        var timingPosted = form.ContainsKey("intervalSeconds")
            || form.ContainsKey("retentionDays")
            || form.ContainsKey("webhookCooldownMinutes");
        if (!TryBoundedInt(form["intervalSeconds"], 5, 86_400, out var interval)
            || !TryBoundedInt(form["retentionDays"], 1, 3650, out var retention)
            || !TryBoundedInt(form["webhookCooldownMinutes"], 0, 10_080, out var cooldown))
            return Back(ctx, "bad-number");
        if (timingPosted && ExceedsHistoryLimit(interval, retention))
            return Back(ctx, "history-too-large");

        // the mutation cannot abort a write once it starts, so an id the config never had is refused here
        var known = (content.SiteConfig?.Monitoring?.Targets ?? []).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        if (edits.Any(e => !known.Contains(e.Id)))
            return Back(ctx, "unknown-monitor");

        var targets = current?.Targets ?? [];
        var monitorsChanged = order.Length > 0 || edits.Any(e => targets.First(t => t.Id == e.Id) is var t
            && (e.Enabled != (t.Enabled != false) || e.Hidden != (t.Hidden == true) || (e.Retries ?? 0) != (t.Retries ?? 0)));
        var webhooksChanged = webhooksPosted
            && !JsonNode.DeepEquals(WebhooksNode(webhooks), WebhooksNode(current?.Webhooks ?? []));
        var timing = new (string Key, int? Value, int? Current)[]
        {
            ("intervalSeconds", interval, current?.IntervalSeconds),
            ("retentionDays", retention, current?.RetentionDays),
            ("webhookCooldownMinutes", cooldown, current?.WebhookCooldownMinutes),
        }.Where(f => form.ContainsKey(f.Key) && f.Value != f.Current).ToList();

        if (!monitorsChanged && !webhooksChanged && timing.Count == 0)
            return Back(ctx, "saved");

        var ok = await writer.UpdateMonitoringAsync(monitoring =>
        {
            foreach (var edit in monitorsChanged ? edits : [])
            {
                var target = AdminConfigWriter.GetOrAddTarget(monitoring, edit.Id);
                AdminConfigWriter.SetFlag(target, "enabled", edit.Enabled, omitWhen: true);
                AdminConfigWriter.SetFlag(target, "hidden", edit.Hidden, omitWhen: false);
                AdminConfigWriter.SetInt(target, "retries", edit.Retries is > 0 ? edit.Retries : null);
            }

            ApplyOrder(monitoring, order);

            if (webhooksChanged)
                monitoring["webhooks"] = WebhooksNode(webhooks);

            foreach (var (key, value, _) in timing)
                AdminConfigWriter.SetInt(monitoring, key, value);
        }, ct);

        return ok ? await ApplySavedAsync(ctx, content, "saved", undo: true) : Back(ctx, "write-failed");
    }

    private sealed record MonitorEdit(string Id, bool Enabled, bool Hidden, int? Retries);

    private static void ApplyOrder(JsonObject monitoring, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0 || monitoring["targets"] is not JsonArray targets)
            return;

        var remaining = targets.OfType<JsonObject>().ToList();
        var ordered = new JsonArray();
        foreach (var id in ids)
        {
            // an id the config never had is dropped rather than invented; reordering is not a way to add targets
            if (remaining.FirstOrDefault(t => (string?)t["id"] == id) is not { } match)
                continue;
            remaining.Remove(match);
            ordered.Add(match.DeepClone());
        }

        // a target the form never mentioned keeps its place at the end rather than being dropped
        foreach (var leftover in remaining)
            ordered.Add(leftover.DeepClone());

        monitoring["targets"] = ordered;
    }

    /// <summary>Null when every row is acceptable, otherwise the flash key naming what was wrong.</summary>
    private static string? ReadWebhooks(IFormCollection form, IReadOnlyList<WebhookTarget> current, out List<WebhookTarget> webhooks)
    {
        webhooks = [];
        var urls = form["url"];
        var headerNames = form["headerName"];
        var headerValues = form["headerValue"];

        for (var i = 0; i < urls.Count; i++)
        {
            var url = (urls[i] ?? "").Trim();
            if (url.Length == 0)
                continue;
            if (webhooks.Count == MaxWebhooks)
                return "too-many-webhooks";
            if (!IsPostableUrl(url))
                return "bad-webhook-url";
            var name = Nth(headerNames, i)?.Trim();
            var value = Nth(headerValues, i);
            // a blank name means "no header"; a blank value means "keep the stored secret"
            if (!string.IsNullOrEmpty(name) && !MonitorScheduler.IsSafeHeader(name, value))
                return "bad-webhook-header";

            Dictionary<string, string>? headers = null;
            if (!string.IsNullOrEmpty(name))
            {
                headers = string.IsNullOrEmpty(value)
                    ? StoredHeaders(current, i, url, name)
                    : new Dictionary<string, string> { [name] = value };
                if (headers is null)
                    return "missing-webhook-secret";
            }
            webhooks.Add(new WebhookTarget(url, headers, form[$"webhookEnabled:{i}"] == "on" ? null : false));
        }

        return null;
    }

    private static Dictionary<string, string>? StoredHeaders(IReadOnlyList<WebhookTarget> current, int index, string url, string name)
    {
        var sameRow = index < current.Count ? current[index] : null;
        return current.Prepend(sameRow)
            .FirstOrDefault(w => w?.Url == url && w.Headers?.Keys.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
            ?.Headers;
    }

    private static readonly JsonSerializerOptions OverrideJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static JsonNode WebhooksNode(IEnumerable<WebhookTarget> webhooks) =>
        JsonSerializer.SerializeToNode(webhooks.Select(w => w with
        {
            Headers = w.Headers is { Count: > 0 } ? w.Headers : null,
            Enabled = w.Enabled == false ? false : null,
        }), OverrideJsonOptions)!;

    private static string Revision(MonitoringConfig? monitoring) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(monitoring)))[..16];

    private static bool IsStale(IFormCollection form, ContentService content) =>
        form["revision"].ToString() is { Length: > 0 } revision && revision != Revision(content.SiteConfig?.Monitoring);

    private static async Task<IResult> ApplySavedAsync(HttpContext ctx, ContentService content, string flash, bool undo)
    {
        try
        {
            await content.ForceRebuildAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            ctx.RequestServices.GetRequiredService<ILogger<AdminConfigWriter>>()
                .LogError(ex, "Settings were saved but could not be applied");
            return Back(ctx, "saved-not-applied");
        }
        return Back(ctx, flash, undo);
    }

    private static async Task<IResult> UndoSettings(HttpContext ctx, AdminConfigWriter writer, ContentService content, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        if (IsStale(form, content))
            return Back(ctx, "settings-changed");
        return await writer.UndoMonitoringAsync(ct)
            ? await ApplySavedAsync(ctx, content, "undone", undo: false)
            : Back(ctx, "write-failed");
    }

    private static async Task<IResult> RestoreSection(HttpContext ctx, AdminConfigWriter writer, ContentService content, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        if (IsStale(form, content))
            return Back(ctx, "settings-changed");
        if (!AdminPage.SectionKeys.TryGetValue(form["section"].ToString(), out var keys))
            return Back(ctx, "write-failed");

        var ok = await writer.UpdateMonitoringAsync(monitoring =>
        {
            foreach (var key in keys)
                monitoring.Remove(key);
        }, ct);
        return ok ? await ApplySavedAsync(ctx, content, "restored", undo: true) : Back(ctx, "write-failed");
    }

    private static async Task<IResult> ResetMonitor(HttpContext ctx, HeartbeatStore store, ContentService content, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        var id = form["id"].ToString();

        // configured ids only; this reaches a DELETE
        var known = (content.SiteConfig?.Monitoring?.Targets ?? []).Any(t => t.Id == id);
        if (!known)
            return Back(ctx, "unknown-monitor");

        // no rebuild: the status page reads heartbeats from the store on every render
        store.DeleteFor(id);
        return Back(ctx, "reset");
    }

    private static async Task<IResult> ComposeIncident(HttpContext ctx, AuthOptions auth, ContentService content, HeartbeatStore store, PageResponder responder, IAntiforgery antiforgery, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        var title = form["title"].ToString().Trim();
        if (title.Length is 0 or > MaxTitleLength)
            return Back(ctx, "bad-incident");

        if (!DateTimeOffset.TryParse(form["start"].ToString(), out var start))
            start = DateTimeOffset.UtcNow;
        DateTimeOffset? end = DateTimeOffset.TryParse(form["end"].ToString(), out var parsedEnd) ? parsedEnd : null;

        var kind = form["kind"].ToString();
        var maintenance = kind == "maintenance";
        if (maintenance && end is null)
            return Back(ctx, "maintenance-needs-end");
        if (end is { } e && e < start)
            return Back(ctx, "end-before-start");

        var known = (content.SiteConfig?.Monitoring?.Targets ?? []).Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        var monitors = form["monitors"].Where(m => m is not null && known.Contains(m)).Select(m => m!).ToList();

        var body = form["body"].ToString();
        var description = form["description"].ToString().Trim();
        if (body.Length > MaxBodyLength || description.Length > MaxDescriptionLength)
            return Back(ctx, "bad-incident");

        var draft = new IncidentDraft(
            title, start, end, maintenance, monitors,
            Degraded: kind == "degraded",
            Description: description,
            Body: body);

        if (draft.NewFileUrl(auth) is { } url)
            return Results.Redirect(url);

        // rendered in place; ?draft= would reflect the whole file out of the query string
        await WriteAdminAsync(ctx, content, store, responder, auth, antiforgery,
            IncidentDraft.ResolveBase(auth) is null ? "draft-ready" : "draft-too-long", draft);
        return Results.Empty;
    }

    // stored webhook only, so its saved secret header is used
    private static async Task<IResult> TestWebhook(HttpContext ctx, ContentService content, IHttpClientFactory httpClientFactory, ILogger<MonitorScheduler> logger, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        var webhooks = content.SiteConfig?.Monitoring?.Webhooks ?? [];
        if (!int.TryParse(form["test"], out var index) || index < 0 || index >= webhooks.Count)
            return Back(ctx, "webhook-test-failed");

        var payload = new WebhookPayload("warden-test", "Warden", "test", Localization.Current.AdminWebhookTestMessage, DateTimeOffset.UtcNow);
        try
        {
            var status = await MonitorScheduler.PostWebhookAsync(httpClientFactory.CreateClient(MonitorScheduler.HttpClientName), webhooks[index], payload, logger, ct);
            return Back(ctx, status is >= 200 and < 300 ? "webhook-test-ok" : "webhook-test-failed");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return Back(ctx, "webhook-test-failed");
        }
    }

    // by URL, so a git sync reorder never removes the wrong one
    private static async Task<IResult> RemoveWebhook(HttpContext ctx, AdminConfigWriter writer, ContentService content, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        var url = form["remove"].ToString();
        var webhooks = (content.SiteConfig?.Monitoring?.Webhooks ?? []).ToList();
        var index = webhooks.FindIndex(w => w.Url == url);
        if (url.Length == 0 || index < 0)
            return Back(ctx, "write-failed");
        webhooks.RemoveAt(index);

        var ok = await writer.UpdateMonitoringAsync(monitoring => monitoring["webhooks"] = WebhooksNode(webhooks), ct);
        return ok ? await ApplySavedAsync(ctx, content, "webhook-removed", undo: true) : Back(ctx, "write-failed");
    }

    private static IResult Back(HttpContext ctx, string flash, bool undo = false)
    {
        var adminPath = ctx.RequestServices.GetRequiredService<AuthOptions>().AdminPath;
        return Results.Redirect($"{ctx.Request.PathBase}{adminPath}?flash={flash}{(undo ? "&undo=1" : "")}");
    }

    private static string? Subject(HttpContext ctx) =>
        ctx.User.FindFirst(AuthEndpoints.SubjectClaim)?.Value
        ?? ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    private static string? Nth(IReadOnlyList<string?> values, int index) =>
        index < values.Count ? values[index] : null;

    // blank means unset; anything else must be an in-range integer
    internal static bool TryBoundedInt(string? raw, int min, int max, out int? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        if (!int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
            return false;
        value = parsed;
        return true;
    }

    internal static bool ExceedsHistoryLimit(int? intervalSeconds, int? retentionDays) =>
        86_400L * (retentionDays ?? MonitorScheduler.DefaultRetentionDays) / (intervalSeconds ?? MonitorScheduler.DefaultIntervalSeconds) > MaxHeartbeatsPerMonitor;

    // absolute http(s) only; this value is handed to HttpClient
    internal static bool IsPostableUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}
