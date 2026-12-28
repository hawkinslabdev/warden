using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Warden.Configuration;
using Warden.Models;
using Warden.Services;
using Warden.Services.Admin;

namespace Warden.Tests;

public sealed class AdminFailSafeTests : IDisposable
{
    private readonly AdminWebApplicationFactory _factory = new();
    private readonly HttpClient _client;

    public AdminFailSafeTests()
    {
        _client = _factory.SignedInClient();
        File.WriteAllText(Path.Combine(_factory.ContentDir, "config.json"), """
            {
              "monitoring": {
                "intervalSeconds": 60,
                "webhookCooldownMinutes": 15,
                "targets": [
                  { "id": "alpha", "name": "Alpha", "url": "https://alpha.invalid" },
                  { "id": "beta", "name": "Beta", "url": "https://beta.invalid", "hidden": true }
                ],
                "webhooks": [
                  { "url": "https://hooks.invalid/git", "headers": { "Authorization": "Bearer from-git" } },
                  { "url": "https://hooks.invalid/other" }
                ]
              }
            }
            """);
        Rebuild().GetAwaiter().GetResult();
    }

    private Task Rebuild() => _factory.Services.GetRequiredService<ContentService>().ForceRebuildAsync(CancellationToken.None);

    private async Task<Dictionary<string, string>> Tokens()
    {
        var html = await _client.GetStringAsync("/admin", CancellationToken.None);
        string Value(string name) => Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"").Groups[1].Value;
        return new()
        {
            ["__RequestVerificationToken"] = WebUtility.HtmlDecode(Value("__RequestVerificationToken")),
            ["revision"] = Value("revision"),
        };
    }

    private async Task<string> Post(string action, Dictionary<string, string> tokens, params (string Key, string Value)[] fields)
    {
        var response = await _client.PostAsync("/admin/" + action, new FormUrlEncodedContent(
            tokens.Concat(fields.Select(f => KeyValuePair.Create(f.Key, f.Value)))), CancellationToken.None);
        return response.Headers.Location!.ToString();
    }

    [Fact]
    public async Task ATimingSaveOverridesOnlyTheChangedField()
    {
        var location = await Post("settings", await Tokens(),
            ("monitorId", "alpha"), ("enabled:alpha", "on"),
            ("monitorId", "beta"), ("enabled:beta", "on"), ("hidden:beta", "on"),
            ("intervalSeconds", "120"), ("webhookCooldownMinutes", "15"));

        Assert.Contains("flash=saved&undo=1", location, StringComparison.Ordinal);
        var saved = await _factory.Services.GetRequiredService<AdminOverrideStore>().GetMonitoringAsync(CancellationToken.None);
        Assert.Equal(["intervalSeconds"], saved!.Select(p => p.Key));
    }

    [Fact]
    public async Task ABlankSecretKeepsTheHeaderDeclaredInConfigJson()
    {
        await Post("settings", await Tokens(),
            ("url", "https://hooks.invalid/git"), ("headerName", "Authorization"), ("headerValue", ""));

        var hook = Assert.Single(_factory.Monitoring().Webhooks!);
        Assert.Equal("Bearer from-git", hook.Headers!["Authorization"]);
        Assert.Equal(false, hook.Enabled);
    }

    [Theory]
    [InlineData("https://hooks.invalid/moved", "Authorization")]
    [InlineData("https://hooks.invalid/git", "X-Renamed")]
    public async Task AChangedUrlOrHeaderNameWithoutAValueIsRefused(string url, string name)
    {
        var location = await Post("settings", await Tokens(), ("url", url), ("headerName", name), ("headerValue", ""));

        Assert.Contains("flash=missing-webhook-secret", location, StringComparison.Ordinal);
        Assert.Equal(2, _factory.Monitoring().Webhooks!.Count);
    }

    [Fact]
    public async Task MoreThanTheWebhookLimitIsRefused()
    {
        var urls = Enumerable.Range(0, 21).Select(i => ("url", $"https://hooks.invalid/{i}")).ToArray();

        Assert.Contains("flash=too-many-webhooks", await Post("settings", await Tokens(), urls), StringComparison.Ordinal);
        Assert.Equal(2, _factory.Monitoring().Webhooks!.Count);
    }

    [Fact]
    public async Task AWebhookDeclaredInConfigJsonCanBeRemovedAndUndone()
    {
        await Post("webhook-remove", await Tokens(), ("remove", "https://hooks.invalid/git"));
        Assert.Equal(["https://hooks.invalid/other"], _factory.Monitoring().Webhooks!.Select(w => w.Url));

        Assert.Contains("flash=undone", await Post("undo", await Tokens()), StringComparison.Ordinal);
        Assert.Equal("Bearer from-git", _factory.Monitoring().Webhooks![0].Headers!["Authorization"]);
    }

    [Fact]
    public async Task ZeroCooldownOverridesConfigJson()
    {
        await Post("settings", await Tokens(), ("webhookCooldownMinutes", "0"));

        Assert.Equal(0, _factory.Monitoring().WebhookCooldownMinutes);
    }

    [Fact]
    public async Task AStalePageCannotOverwriteNewerSettings()
    {
        var stale = await Tokens();
        await Post("settings", stale, ("intervalSeconds", "120"));

        Assert.Contains("flash=settings-changed", await Post("settings", stale, ("intervalSeconds", "300")), StringComparison.Ordinal);
        Assert.Contains("flash=settings-changed", await Post("undo", stale), StringComparison.Ordinal);
        Assert.Contains("flash=settings-changed", await Post("restore", stale, ("section", "timing")), StringComparison.Ordinal);
        Assert.Equal(120, _factory.Monitoring().IntervalSeconds);
    }

    [Fact]
    public async Task RestoringASectionLeavesTheOthersOverridden()
    {
        await Post("settings", await Tokens(), ("intervalSeconds", "120"), ("webhookCooldownMinutes", "5"));

        await Post("restore", await Tokens(), ("section", "timing"));

        Assert.Equal(60, _factory.Monitoring().IntervalSeconds);
        Assert.Equal(5, _factory.Monitoring().WebhookCooldownMinutes);
        var html = await _client.GetStringAsync("/admin", CancellationToken.None);
        Assert.Contains("name=\"section\" value=\"webhooks\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("name=\"section\" value=\"timing\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("undo")]
    [InlineData("restore")]
    public async Task TheNewRoutesNeedAnAntiforgeryToken(string action) =>
        Assert.Contains("flash=stale-form", await Post(action, [], ("section", "timing")), StringComparison.Ordinal);

    [Fact]
    public async Task AnInvalidConfigJsonKeepsTheLastValidSettingsAndReportsTheLine()
    {
        File.WriteAllText(Path.Combine(_factory.ContentDir, "config.json"), "{\n  \"monitoring\": {\n    oops\n");
        await Rebuild();

        Assert.Equal(2, _factory.Targets().Count);
        var html = await _client.GetStringAsync("/admin", CancellationToken.None);
        Assert.Contains("config.json is invalid at line 3.", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnreadableOverridesFallBackToConfigJson()
    {
        await _factory.Services.GetRequiredService<AdminOverrideStore>().SetMonitoringAsync(
            new() { ["intervalSeconds"] = "soon", ["webhooks"] = "none" }, CancellationToken.None);

        await Rebuild();

        Assert.Equal(60, _factory.Monitoring().IntervalSeconds);
        Assert.Equal(2, _factory.Monitoring().Webhooks!.Count);
    }

    [Fact]
    public async Task AStaleHeartbeatIsNotShownAsOperational()
    {
        _factory.Services.GetRequiredService<HeartbeatStore>().Record("alpha", DateTimeOffset.UtcNow.AddHours(-2), up: true, 1);

        var html = await _client.GetStringAsync("/admin", CancellationToken.None);

        Assert.DoesNotContain("admin-row--up", html, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }
}
