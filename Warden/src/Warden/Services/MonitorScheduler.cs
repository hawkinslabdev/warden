using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using DnsClient;
using Json.Path;
using Renci.SshNet;
using Renci.SshNet.Common;
using Warden.Models;
using Warden.Serialization;

namespace Warden.Services;

// checks every target from content/config.json's "monitoring" block on an interval; reads config fresh each cycle, no restart needed to edit targets
public sealed class MonitorScheduler(
    IHttpClientFactory httpClientFactory,
    HeartbeatStore store,
    ContentService content,
    ILogger<MonitorScheduler> logger) : BackgroundService
{
    public const string HttpClientName = "monitor-check";
    public const string InsecureHttpClientName = "monitor-check-insecure";
    internal const int DefaultIntervalSeconds = 60;
    internal const int DefaultRetentionDays = 30;
    internal const int CheckTimeoutSeconds = 10;
    private const int MaxConcurrentChecks = 8;

    // never prune what the page renders (e.g. 30 or 90 days)
    internal static int RetentionDays(MonitoringConfig? monitoring)
    {
        var historyDays = Math.Clamp(monitoring?.HistoryDays ?? Endpoints.StatusEndpoints.HistoryDays, 1, Endpoints.StatusEndpoints.MaxHistoryDays);
        return Math.Max(Math.Max(1, monitoring?.RetentionDays ?? DefaultRetentionDays), historyDays);
    }
    private const int WebhookTimeoutSeconds = 10;

    // failure counts are in-memory only (reset on restart); a failure short of target.Retries is pending, not recorded, so one blip doesn't flip the public status
    private readonly Dictionary<string, MonitorState> _states = new(StringComparer.Ordinal);

    // stored down streak counts as announced
    private MonitorState StateOf(MonitorTarget target, MonitoringConfig? monitoring)
    {
        if (_states.TryGetValue(target.Id, out var state))
            return state;
        var last = store.GetLatest(target.Id);
        var staleAfter = Endpoints.StatusEndpoints.StaleAfter(CheckInterval(monitoring));
        var down = last is { Data.Up: false } && last.Timestamp >= DateTimeOffset.UtcNow - staleAfter;
        if (store.GetMonitorState(target.Id) is { } saved)
            state = saved with { Down = down && saved.Down, AlertDue = down && saved.AlertDue };
        else if (last is { Data.Up: false })
            state = new MonitorState(down, Failures: 0, AlertDue: false, RecoveryDue: true, AlertedAt: last.Timestamp);
        SetState(target.Id, state);
        return state;
    }

    private void SetState(string monitorId, MonitorState state)
    {
        var known = _states.TryGetValue(monitorId, out var previous);
        _states[monitorId] = state;
        if (!known || previous with { Failures = 0 } != state with { Failures = 0 })
            store.SaveMonitorState(monitorId, state);
    }

    private void ForgetUnchecked(IReadOnlyList<MonitorTarget> targets)
    {
        var active = targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, state) in _states.Where(s => !active.Contains(s.Key)).ToList())
            SetState(id, state with { Down = false, Failures = 0, AlertDue = false });
    }

    internal static TimeSpan CheckInterval(MonitoringConfig? monitoring) =>
        TimeSpan.FromSeconds(Math.Max(5, monitoring?.IntervalSeconds ?? DefaultIntervalSeconds));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var monitoring = content.SiteConfig?.Monitoring;
            var targets = (monitoring?.Targets ?? []).Where(t => t.Enabled != false).ToList();

            if (targets.Count == 0)
            {
                logger.LogDebug("No monitoring targets configured; nothing to check this cycle");
                if (monitoring is not null)
                    ForgetUnchecked(targets);
            }
            else
            {
                try
                {
                    await CheckAllAsync(targets, monitoring, stoppingToken);
                    store.PruneOlderThan(TimeSpan.FromDays(RetentionDays(monitoring)));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    // one bad cycle must not end the loop, or a single check bug silently kills monitoring for every target until the next deploy
                    logger.LogError(ex, "Monitor check cycle failed unexpectedly");
                }
            }

            var interval = CheckInterval(monitoring);
            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                logger.LogDebug("Monitor scheduler stopped");
            }
        }
    }

    internal static TimeSpan WebhookCooldown(MonitoringConfig? monitoring) =>
        TimeSpan.FromMinutes(Math.Max(0, monitoring?.WebhookCooldownMinutes ?? 0));

    // targets are independent I/O-bound probes with a per-check timeout, so they run with bounded concurrency instead of one-at-a-time
    internal async Task CheckAllAsync(IReadOnlyList<MonitorTarget> targets, MonitoringConfig? monitoring, CancellationToken cancellationToken)
    {
        ForgetUnchecked(targets);
        var client = httpClientFactory.CreateClient(HttpClientName);
        var insecureClient = httpClientFactory.CreateClient(InsecureHttpClientName);
        var results = new ConcurrentBag<CheckResult>();
        await Parallel.ForEachAsync(
            targets,
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentChecks, CancellationToken = cancellationToken },
            async (target, ct) =>
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(CheckTimeoutSeconds));

                var timestamp = DateTimeOffset.UtcNow;
                var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var (up, error) = await CheckOneAsync(target, target.Insecure == true ? insecureClient : client, timeoutCts.Token);
                    results.Add(new CheckResult(target, timestamp, (int)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, up, error));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    var message = ex is OperationCanceledException ? "timed out" : ex.Message;
                    results.Add(new CheckResult(target, timestamp, (int)System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, false, message));
                }
            });

        var online = await IsOnlineAsync(results, monitoring?.ConnectivityUrls, client, cancellationToken);
        UpdateConnectivity(online);
        foreach (var result in results)
        {
            if (result.Up)
                await RecordUpAsync(result, monitoring, cancellationToken);
            else if (online)
                await RecordDownAsync(result, monitoring, cancellationToken);
            else
                LogUplinkDown(result.Target, result.Error);
        }
    }

    private readonly record struct CheckResult(MonitorTarget Target, DateTimeOffset Timestamp, int ElapsedMs, bool Up, string? Error);

    private static async Task<bool> IsOnlineAsync(IReadOnlyCollection<CheckResult> results, List<string>? connectivityUrls, HttpClient client, CancellationToken ct)
    {
        if (results.All(r => r.Up))
            return true;
        if (connectivityUrls is { Count: > 0 })
            return await UplinkUpAsync(connectivityUrls, client, ct);
        return results.Any(r => r.Up) || results.Select(r => HostOf(r.Target)).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2;
    }

    private static string HostOf(MonitorTarget target) =>
        target.Host ?? (Uri.TryCreate(target.Url, UriKind.Absolute, out var uri) ? uri.Host : target.Id);

    private void UpdateConnectivity(bool online)
    {
        var lostAt = store.ConnectivityLostAt;
        if (online && lostAt is not null)
        {
            store.ConnectivityLostAt = null;
            logger.LogInformation("Connectivity restored after {Duration}; recording checks again", DateTimeOffset.UtcNow - lostAt.Value);
        }
        else if (!online && lostAt is null)
        {
            store.ConnectivityLostAt = DateTimeOffset.UtcNow;
            logger.LogWarning("Warden appears to be offline; failed checks are not recorded until connectivity returns");
        }
    }

    // own outage says nothing about target
    private void LogUplinkDown(MonitorTarget target, string? message) =>
        logger.LogWarning("[{MonitorId}] check failed but no connectivity URL answered; not recorded - {Message}", target.Id, message);

    // any HTTP response proves uplink
    private static async Task<bool> UplinkUpAsync(List<string>? urls, HttpClient client, CancellationToken ct)
    {
        if (urls is not { Count: > 0 })
            return true;
        foreach (var url in urls)
        {
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
            }
        }
        return false;
    }

    // routine "up" stays at Debug (too noisy for `docker compose logs` by default); anything worth watching - a retry, a real down, a recovery - logs at Information
    private async Task RecordUpAsync(CheckResult result, MonitoringConfig? monitoring, CancellationToken ct)
    {
        var target = result.Target;
        var state = StateOf(target, monitoring);
        store.Record(target.Id, result.Timestamp, up: true, result.ElapsedMs);
        SetState(target.Id, state with { Down = false, Failures = 0, AlertDue = false });

        if (state.Down)
            logger.LogInformation("[{MonitorId}] recovered ({Type}, {ElapsedMs}ms)", target.Id, target.Type, result.ElapsedMs);
        else
            logger.LogDebug("[{MonitorId}] up ({Type}, {ElapsedMs}ms)", target.Id, target.Type, result.ElapsedMs);

        // no "up" without delivered "down"
        if (!state.RecoveryDue)
            return;
        var active = ActiveWebhooks(monitoring);
        if (active.Count == 0 || await FireWebhooksAsync(active, new WebhookPayload(target.Id, target.Name, "up", null, result.Timestamp), ct))
            SetState(target.Id, _states[target.Id] with { RecoveryDue = false });
    }

    // a failure within target.Retries is "pending": logged but not recorded; Retries unset/0 keeps the original behavior - down on the very first failed check
    private async Task RecordDownAsync(CheckResult result, MonitoringConfig? monitoring, CancellationToken ct)
    {
        var target = result.Target;
        var state = StateOf(target, monitoring);
        var threshold = target.Retries ?? 0;
        var wentDown = false;
        if (!state.Down)
        {
            var failures = state.Failures + 1;
            wentDown = failures > threshold;
            state = state with { Down = wentDown, Failures = failures, AlertDue = wentDown };
            SetState(target.Id, state);
            if (!wentDown)
            {
                logger.LogInformation("[{MonitorId}] pending ({Type}): retry {Failures}/{Threshold} - {Message}", target.Id, target.Type, failures, threshold, result.Error);
                return;
            }
        }
        store.Record(target.Id, result.Timestamp, up: false, result.ElapsedMs, result.Error);
        logger.LogWarning("[{MonitorId}] down ({Type}): {Message}", target.Id, target.Type, result.Error);

        // retried each check until delivered
        var active = ActiveWebhooks(monitoring);
        if (!state.AlertDue || active.Count == 0)
            return;

        var cooldown = WebhookCooldown(monitoring);
        if (WithinCooldown(state.AlertedAt, result.Timestamp, cooldown))
        {
            if (wentDown)
                logger.LogInformation("[{MonitorId}] down webhook held back: last one fired {Ago:F0}m ago, cooldown is {Cooldown:F0}m",
                    target.Id, (result.Timestamp - state.AlertedAt!.Value).TotalMinutes, cooldown.TotalMinutes);
            return;
        }

        if (await FireWebhooksAsync(active, new WebhookPayload(target.Id, target.Name, "down", result.Error, result.Timestamp), ct))
            SetState(target.Id, state with { AlertDue = false, RecoveryDue = true, AlertedAt = result.Timestamp });
    }

    private static List<WebhookTarget> ActiveWebhooks(MonitoringConfig? monitoring) =>
        [.. (monitoring?.Webhooks ?? []).Where(w => w.Enabled != false)];

    internal static bool WithinCooldown(DateTimeOffset? lastFiredAt, DateTimeOffset now, TimeSpan cooldown) =>
        cooldown > TimeSpan.Zero && lastFiredAt is { } last && last <= now && now - last < cooldown;

    // best-effort notification: a webhook receiver being slow or down must never affect heartbeat recording
    // shortcut: any-accept counts; track per receiver
    private async Task<bool> FireWebhooksAsync(IReadOnlyList<WebhookTarget> active, WebhookPayload payload, CancellationToken ct)
    {
        var delivered = false;
        var client = httpClientFactory.CreateClient(HttpClientName);
        foreach (var webhook in active)
        {
            try
            {
                var status = await PostWebhookAsync(client, webhook, payload, logger, ct);
                delivered |= status is >= 200 and < 300;
                if (status is < 200 or >= 300)
                    logger.LogWarning("[{MonitorId}] webhook to {Host} responded {StatusCode}", payload.MonitorId, SafeHost(webhook.Url), status);
            }
            catch (Exception ex)
            {
                // never log webhook.Headers here: that's where an Authorization/signing value would live
                logger.LogWarning(ex, "[{MonitorId}] webhook to {Host} failed", payload.MonitorId, SafeHost(webhook.Url));
            }
        }
        return delivered;
    }

    // one POST with timeout; returns the HTTP status
    internal static async Task<int> PostWebhookAsync(HttpClient client, WebhookTarget webhook, WebhookPayload payload, ILogger logger, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(WebhookTimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post, webhook.Url)
        {
            Content = JsonContent.Create(payload, WardenJsonContext.Default.WebhookPayload),
        };
        if (webhook.Headers is { Count: > 0 })
            foreach (var (name, value) in webhook.Headers)
            {
                // TryAddWithoutValidation writes a raw CR/LF straight to the socket, so a stored
                // value could inject further headers or split the request. Rejected at the admin
                // boundary too; this is the last gate before the wire.
                if (!IsSafeHeader(name, value))
                {
                    logger.LogWarning("[{MonitorId}] webhook header {Header} dropped: control character in name or value", payload.MonitorId, name);
                    continue;
                }
                request.Headers.TryAddWithoutValidation(name, value);
            }

        using var response = await client.SendAsync(request, timeoutCts.Token);
        return (int)response.StatusCode;
    }

    /// <summary>No control character may reach an outbound header; CR/LF there is request splitting.</summary>
    internal static bool IsSafeHeader(string? name, string? value) =>
        !string.IsNullOrWhiteSpace(name)
        && !name.Any(char.IsControl)
        && (value is null || !value.Any(char.IsControl));

    // many webhook URLs (Slack, Discord, Teams) carry their auth secret in the path/query; only the host is ever safe to log
    internal static string SafeHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.IsDefaultPort ? $"{uri.Scheme}://{uri.Host}" : $"{uri.Scheme}://{uri.Host}:{uri.Port}"
            : "(invalid url)";

    private static Task<(bool Up, string? Error)> CheckOneAsync(MonitorTarget target, HttpClient client, CancellationToken ct) =>
        target.Type switch
        {
            "http" => RequireUrl(target, url => CheckHttpAsync(url, client, ct)),
            "service_backend" => RequireUrl(target, url => CheckServiceBackendAsync(target, url, client, ct)),
            "ping" => RequireHost(target, host => CheckPingAsync(host, ct)),
            "tcp" or "database" => RequireHostAndPort(target, (host, port) => CheckTcpAsync(host, port, ct)),
            "ftp" => RequireHost(target, host => CheckFtpAsync(target, host, ct)),
            "sftp" => RequireHost(target, host => CheckSftpAsync(host, target.Port ?? 22, ct)),
            "dns" => RequireHost(target, host => CheckDnsAsync(target, host, ct)),
            "ssl" => RequireHost(target, host => CheckSslAsync(target, host, ct)),
            // an unrecognized type must not silently fall back to an http check with no url to call - that's the crash this guards against
            _ => Task.FromResult<(bool, string?)>((false, $"target '{target.Id}' has unknown type '{target.Type}'")),
        };

    // config validation as data, not exceptions - throwing here would escape Parallel.ForEachAsync's catch filter below
    private static Task<(bool, string?)> RequireHost(MonitorTarget target, Func<string, Task<(bool, string?)>> check) =>
        target.Host is { } host ? check(host) : Task.FromResult<(bool, string?)>((false, $"target '{target.Id}' is missing 'host'"));

    private static Task<(bool, string?)> RequireHostAndPort(MonitorTarget target, Func<string, int, Task<(bool, string?)>> check) =>
        target.Host is not { } host ? Task.FromResult<(bool, string?)>((false, $"target '{target.Id}' is missing 'host'"))
        : target.Port is not { } port ? Task.FromResult<(bool, string?)>((false, $"target '{target.Id}' is missing 'port'"))
        : check(host, port);

    private static Task<(bool, string?)> RequireUrl(MonitorTarget target, Func<string, Task<(bool, string?)>> check) =>
        target.Url is { } url ? check(url) : Task.FromResult<(bool, string?)>((false, $"target '{target.Id}' is missing 'url'"));

    private static async Task<(bool, string?)> CheckHttpAsync(string url, HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.IsSuccessStatusCode ? (true, null) : (false, $"HTTP {(int)response.StatusCode}");
    }

    private static async Task<(bool, string?)> CheckServiceBackendAsync(MonitorTarget target, string url, HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
        var expectedStatus = target.ExpectedStatus ?? 200;
        if ((int)response.StatusCode != expectedStatus)
            return (false, $"HTTP {(int)response.StatusCode}, expected {expectedStatus}");

        if (target.ExpectedJsonPath is null)
            return (true, null);

        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var node = await JsonNode.ParseAsync(body, cancellationToken: ct);
        var actual = ExtractJsonValue(node, target.ExpectedJsonPath);
        if (actual is null)
            return (false, $"JSON path '{target.ExpectedJsonPath}' not found");
        if (target.ExpectedValue is not null && actual != target.ExpectedValue)
            return (false, $"'{target.ExpectedJsonPath}' was '{actual}', expected '{target.ExpectedValue}'");
        return (true, null);
    }

    // full RFC 9535 JSONPath (arrays, wildcards, filters); paths must start with "$" per spec
    internal static string? ExtractJsonValue(JsonNode? root, string path)
    {
        var match = JsonPath.Parse(path).Evaluate(root).Matches.FirstOrDefault()?.Value;
        return match switch
        {
            null => null,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonValue v when v.TryGetValue<bool>(out var b) => b ? "true" : "false",
            _ => match.ToJsonString(),
        };
    }

    private static async Task<(bool, string?)> CheckPingAsync(string host, CancellationToken ct)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(host, TimeSpan.FromSeconds(CheckTimeoutSeconds), cancellationToken: ct);
        return reply.Status == IPStatus.Success ? (true, null) : (false, reply.Status.ToString());
    }

    private static async Task<(bool, string?)> CheckTcpAsync(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        return (true, null);
    }

    private static async Task<(bool, string?)> CheckFtpAsync(MonitorTarget target, string host, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, target.Port ?? 21, ct);
        using var stream = client.GetStream();
        var banner = await ReadLineAsync(stream, ct);
        if (!banner.StartsWith("220", StringComparison.Ordinal))
            return (false, $"unexpected banner: {banner}");

        if (target.Secure != true)
            return (true, null);

        await WriteLineAsync(stream, "AUTH TLS", ct);
        var authReply = await ReadLineAsync(stream, ct);
        if (!authReply.StartsWith("234", StringComparison.Ordinal))
            return (false, $"AUTH TLS refused: {authReply}");

        using var ssl = new SslStream(stream, leaveInnerStreamOpen: true);
        await ssl.AuthenticateAsClientAsync(TlsOptions(target, host), ct);
        return (true, null);
    }

    // connects with throwaway credentials to force a full key exchange before the server can even reject the password; SshAuthenticationException only fires after that handshake succeeds
    private static async Task<(bool, string?)> CheckSftpAsync(string host, int port, CancellationToken ct)
    {
        using var client = new SshClient(host, port, "warden-monitor", Guid.NewGuid().ToString("N"));
        try
        {
            await client.ConnectAsync(ct);
            return (true, null);
        }
        catch (SshAuthenticationException)
        {
            return (true, null);
        }
        catch (SshConnectionException ex)
        {
            return (false, ex.Message);
        }
    }

    private static async Task<(bool, string?)> CheckDnsAsync(MonitorTarget target, string host, CancellationToken ct)
    {
        var addresses = await ResolveAsync(target, host, ct);
        if (addresses.Count == 0)
            return (false, "no addresses returned");
        if (target.ExpectedIp is null)
            return (true, null);
        return addresses.Contains(target.ExpectedIp)
            ? (true, null)
            : (false, $"resolved to [{string.Join(", ", addresses)}], expected {target.ExpectedIp}");
    }

    // the OS resolver covers the common case; DnsClient only gets pulled in when DnsServer/Family are actually set
    private static async Task<List<string>> ResolveAsync(MonitorTarget target, string host, CancellationToken ct)
    {
        if (target.DnsServer is null && target.Family is null)
            return [.. (await System.Net.Dns.GetHostAddressesAsync(host, ct)).Select(a => a.ToString())];

        var lookup = target.DnsServer is { } server ? new LookupClient(System.Net.IPAddress.Parse(server), 53) : new LookupClient();
        var queryTypes = target.Family?.ToLowerInvariant() switch
        {
            "ipv6" => (QueryType[])[QueryType.AAAA],
            "ipv4" => [QueryType.A],
            _ => [QueryType.A, QueryType.AAAA],
        };

        var addresses = new List<string>();
        foreach (var queryType in queryTypes)
        {
            var result = await lookup.QueryAsync(host, queryType, cancellationToken: ct);
            addresses.AddRange(result.Answers
                .Select(record => record switch
                {
                    DnsClient.Protocol.ARecord a => a.Address.ToString(),
                    DnsClient.Protocol.AaaaRecord aaaa => aaaa.Address.ToString(),
                    _ => null,
                })
                .Where(a => a is not null)!);
        }
        return addresses;
    }

    private static async Task<(bool, string?)> CheckSslAsync(MonitorTarget target, string host, CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, target.Port ?? 443, ct);
        using var ssl = new SslStream(client.GetStream());
        await ssl.AuthenticateAsClientAsync(TlsOptions(target, host), ct);
        var raw = ssl.RemoteCertificate ?? throw new InvalidOperationException("server presented no certificate");
        using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(raw);
        return EvaluateCertExpiry(cert.NotAfter, target.WarnDaysBefore ?? 14, DateTime.Now);
    }

    private static SslClientAuthenticationOptions TlsOptions(MonitorTarget target, string host) => new()
    {
        TargetHost = host,
        RemoteCertificateValidationCallback = target.Insecure == true ? (_, _, _, _) => true : null,
    };

    // pure so it's testable without a real TLS handshake
    internal static (bool, string?) EvaluateCertExpiry(DateTime expires, int warnDaysBefore, DateTime now)
    {
        var daysRemaining = (expires - now).TotalDays;
        if (daysRemaining < 0)
            return (false, $"certificate expired {expires:yyyy-MM-dd}");
        if (daysRemaining <= warnDaysBefore)
            return (false, $"certificate expires in {(int)daysRemaining} day(s) ({expires:yyyy-MM-dd})");
        return (true, null);
    }

    // reads exactly one CRLF-terminated line and no further - a bulk read here risks swallowing the start of whatever binary data follows (e.g. the SFTP check's KEXINIT packet)
    private static async Task<string> ReadLineAsync(NetworkStream stream, CancellationToken ct)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, ct) != 0 && one[0] != '\n')
        {
            if (one[0] != '\r')
                line.Add(one[0]);
        }
        return System.Text.Encoding.ASCII.GetString(line.ToArray());
    }

    private static Task WriteLineAsync(NetworkStream stream, string line, CancellationToken ct) =>
        stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(line + "\r\n"), ct).AsTask();
}

internal readonly record struct MonitorState(
    bool Down,
    int Failures,
    bool AlertDue,
    bool RecoveryDue,
    DateTimeOffset? AlertedAt);
