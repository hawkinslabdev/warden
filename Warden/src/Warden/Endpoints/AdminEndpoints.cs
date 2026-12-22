using System.Text.Json.Nodes;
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
    private const int MaxHeartbeatsPerMonitor = 6_000_000;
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
        admin.MapPost("/reset", ResetMonitor);
        admin.MapPost("/incident", ComposeIncident);
        admin.MapPost("/webhook-test", TestWebhook);
        admin.MapPost("/webhook-remove", RemoveWebhook);
        return app;
    }

    private static Task RenderAdmin(HttpContext ctx, ContentService content, HeartbeatStore store, PageResponder responder, AuthOptions auth, IAntiforgery antiforgery) =>
        WriteAdminAsync(ctx, content, store, responder, auth, antiforgery, ctx.Request.Query["flash"].ToString(), draft: null);

    private static async Task WriteAdminAsync(HttpContext ctx, ContentService content, HeartbeatStore store, PageResponder responder, AuthOptions auth, IAntiforgery antiforgery, string? flash, string? draft)
    {
        var monitoring = content.SiteConfig?.Monitoring;
        var html = AdminPage.Render(
            monitoring,
            await LiveStatusesAsync(content, store, monitoring, ctx.RequestAborted),
            auth,
            responder.BasePath,
            antiforgery.GetAndStoreTokens(ctx),
            Subject(ctx),
            flash,
            draft);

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
        var ids = (monitoring?.Targets ?? []).Select(t => t.Id).ToList();
        var pages = await content.GetAllPagesAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var incidents = IncidentContent.ActiveIncidentMonitorIds(pages, now, ids);
        var maintained = IncidentContent.ActiveMaintenanceMonitorIds(pages, now, ids);
        return ids.ToDictionary(id => id, id =>
            IncidentContent.StatusOverride(id, incidents, maintained)
            ?? (store.GetLatest(id) is { } beat ? (beat.Data.Up ? MonitorStatus.Up : MonitorStatus.Down) : MonitorStatus.Unknown));
    }

    private static async Task<IResult> SaveSettings(HttpContext ctx, AdminConfigWriter writer, ContentService content, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);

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
        if (ReadWebhooks(form, out var webhooks) is { } webhookError)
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

        var ok = await writer.UpdateMonitoringAsync(monitoring =>
        {
            foreach (var edit in edits)
            {
                var target = AdminConfigWriter.GetOrAddTarget(monitoring, edit.Id);
                AdminConfigWriter.SetFlag(target, "enabled", edit.Enabled, omitWhen: true);
                AdminConfigWriter.SetFlag(target, "hidden", edit.Hidden, omitWhen: false);
                AdminConfigWriter.SetInt(target, "retries", edit.Retries is > 0 ? edit.Retries : null);
            }

            ApplyOrder(monitoring, order);

            if (webhooksPosted)
                ApplyWebhooks(monitoring, webhooks);

            if (timingPosted)
            {
                AdminConfigWriter.SetInt(monitoring, "intervalSeconds", interval);
                AdminConfigWriter.SetInt(monitoring, "retentionDays", retention);
                AdminConfigWriter.SetInt(monitoring, "webhookCooldownMinutes", cooldown is > 0 ? cooldown : null);
            }
        }, ct);

        if (ok) await content.ForceRebuildAsync(ct);
        return Back(ctx, ok ? "saved" : "write-failed");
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
    private static string? ReadWebhooks(IFormCollection form, out List<WebhookEdit> webhooks)
    {
        webhooks = [];
        var urls = form["url"];
        var headerNames = form["headerName"];
        var headerValues = form["headerValue"];

        for (var i = 0; i < urls.Count && webhooks.Count < MaxWebhooks; i++)
        {
            var url = (urls[i] ?? "").Trim();
            if (url.Length == 0)
                continue;
            if (!IsPostableUrl(url))
                return "bad-webhook-url";
            var name = Nth(headerNames, i);
            var value = Nth(headerValues, i);
            // a blank name means "no header"; a blank value means "keep the stored secret"
            if (!string.IsNullOrWhiteSpace(name) && !MonitorScheduler.IsSafeHeader(name, value))
                return "bad-webhook-header";
            webhooks.Add(new WebhookEdit(url, name, value, Enabled: form[$"webhookEnabled:{i}"] == "on"));
        }

        return null;
    }

    private sealed record WebhookEdit(string Url, string? Name, string? Value, bool Enabled);

    private static void ApplyWebhooks(JsonObject monitoring, IReadOnlyList<WebhookEdit> webhooks)
    {
        var existing = ExistingHeaders(monitoring);
        if (webhooks.Count == 0)
        {
            // empty array, not removed key.
            monitoring["webhooks"] = new JsonArray();
            return;
        }

        var array = new JsonArray();
        foreach (var (url, name, value, enabled) in webhooks)
        {
            var node = new JsonObject { ["url"] = url };
            if (!enabled)
                node["enabled"] = false;
            // ponytail: blank keeps the stored secret; one header per webhook, repeated rows if two are needed
            var headers = string.IsNullOrWhiteSpace(name)
                ? null
                : string.IsNullOrEmpty(value)
                    ? existing.GetValueOrDefault(url)
                    : new JsonObject { [name!] = value };
            if (headers is not null)
                node["headers"] = headers.DeepClone();
            array.Add(node);
        }
        monitoring["webhooks"] = array;
    }

    private static Dictionary<string, JsonNode> ExistingHeaders(JsonObject monitoring)
    {
        var map = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        if (monitoring["webhooks"] is not JsonArray array)
            return map;
        foreach (var node in array.OfType<JsonObject>())
            if ((string?)node["url"] is { } url && node["headers"] is { } headers)
                map[url] = headers;
        return map;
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
        await WriteAdminAsync(ctx, content, store, responder, auth, antiforgery, "draft-ready", draft.Markdown());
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
        if (url.Length == 0 || !(content.SiteConfig?.Monitoring?.Webhooks ?? []).Any(w => w.Url == url))
            return Back(ctx, "write-failed");

        var ok = await writer.UpdateMonitoringAsync(monitoring =>
        {
            if (monitoring["webhooks"] is JsonArray array
                && array.OfType<JsonObject>().FirstOrDefault(n => (string?)n["url"] == url) is { } node)
                array.Remove(node);
        }, ct);

        if (ok) await content.ForceRebuildAsync(ct);
        return Back(ctx, ok ? "webhook-removed" : "write-failed");
    }

    private static IResult Back(HttpContext ctx, string flash)
    {
        var adminPath = ctx.RequestServices.GetRequiredService<AuthOptions>().AdminPath;
        return Results.Redirect($"{ctx.Request.PathBase}{adminPath}?flash={flash}");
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
