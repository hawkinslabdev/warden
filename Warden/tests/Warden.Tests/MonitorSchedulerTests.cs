using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Warden.Configuration;
using Warden.Models;
using Warden.Services;

namespace Warden.Tests;

public sealed class MonitorSchedulerTests
{
    [Theory]
    [InlineData(null, null, 90)]   // defaults: 30 retention, 90 bar -> keep 90
    [InlineData(1, null, 90)]      // retention shorter than bar -> bar wins
    [InlineData(0, 7, 7)]          // 0 is not "forever"; still keeps what is drawn
    [InlineData(120, null, 120)]   // longer retention untouched
    [InlineData(1, 1000, 365)]     // history clamps to 365
    public void RetentionDays_NeverBelowDisplayedHistory(int? retention, int? history, int expected)
    {
        var config = new MonitoringConfig(null, null, retention, null, null, null, null, history);
        Assert.Equal(expected, MonitorScheduler.RetentionDays(config));
    }

    [Theory]
    [InlineData("""{"status":"ok"}""", "$.status", "ok")]
    [InlineData("""{"data":{"db":"up"}}""", "$.data.db", "up")]
    [InlineData("""{"pools":[{"name":"main","ok":true},{"name":"replica","ok":true}]}""", "$.pools[?@.ok==false]", null)]
    [InlineData("""{"pools":["down","up","up"]}""", "$.pools[0]", "down")]
    public void ExtractJsonValue_SupportsFullJsonPathSyntax(string json, string path, string? expected)
    {
        var node = JsonNode.Parse(json);
        Assert.Equal(expected, MonitorScheduler.ExtractJsonValue(node, path));
    }

    [Fact]
    public void ExtractJsonValue_MissingSegmentReturnsNull()
    {
        var node = JsonNode.Parse("""{"status":"ok"}""");
        Assert.Null(MonitorScheduler.ExtractJsonValue(node, "$.missing.path"));
    }

    [Fact]
    public void EvaluateCertExpiry_UpWhenWellBeforeWarningWindow()
    {
        var now = new DateTime(2026, 1, 1);
        var (up, error) = MonitorScheduler.EvaluateCertExpiry(now.AddDays(60), warnDaysBefore: 30, now);
        Assert.True(up);
        Assert.Null(error);
    }

    [Fact]
    public void EvaluateCertExpiry_DownWithinWarningWindow()
    {
        var now = new DateTime(2026, 1, 1);
        var (up, error) = MonitorScheduler.EvaluateCertExpiry(now.AddDays(10), warnDaysBefore: 30, now);
        Assert.False(up);
        Assert.Contains("expires in", error);
    }

    [Fact]
    public void EvaluateCertExpiry_DownWhenAlreadyExpired()
    {
        var now = new DateTime(2026, 1, 1);
        var (up, error) = MonitorScheduler.EvaluateCertExpiry(now.AddDays(-1), warnDaysBefore: 30, now);
        Assert.False(up);
        Assert.Contains("expired", error);
    }

    // proof-of-fix: many webhook URLs (Slack/Discord/Teams) carry their auth secret in the path or query.
    // logging the raw URL on failure would leak it (OWASP A09/A02); SafeHost must strip everything but scheme+host+port.
    [Theory]
    [InlineData("https://hooks.slack.com/services/T00/B00/xoxb-super-secret-token", "https://hooks.slack.com")]
    [InlineData("https://example.com:8443/hook?token=super-secret-token", "https://example.com:8443")]
    [InlineData("https://user:pass@example.com/hook", "https://example.com")]
    public void SafeHost_NeverLeaksPathQueryOrCredentials(string webhookUrl, string expectedLoggedValue)
    {
        var safe = MonitorScheduler.SafeHost(webhookUrl);
        Assert.Equal(expectedLoggedValue, safe);
        Assert.DoesNotContain("secret", safe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", safe, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pass", safe, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SafeHost_InvalidUrl_DoesNotThrowOrEcho()
    {
        Assert.Equal("(invalid url)", MonitorScheduler.SafeHost("not a url"));
    }
}

// full cycles over fake network
public sealed class MonitorSchedulerTransitionTests : IDisposable
{
    private const string Site = "https://site.test/";
    private const string Uplink = "https://uplink.test/";
    private const string Hook = "https://hook.test/";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"warden-test-{Guid.NewGuid():N}.db");
    private readonly HeartbeatStore _store;
    private readonly FakeNetwork _net = new();
    private readonly MonitorScheduler _scheduler;
    private readonly ContentService _content;

    public MonitorSchedulerTransitionTests()
    {
        _store = new HeartbeatStore(new MonitoringOptions { DatabasePath = _dbPath }, NullLogger<HeartbeatStore>.Instance);
        _content = new ContentService(new DocsOptions { RootPath = Path.GetTempPath(), EnableHotReload = false }, new MarkdownService(), NullLogger<ContentService>.Instance);
        _scheduler = new MonitorScheduler(_net, _store, _content, NullLogger<MonitorScheduler>.Instance);
        _net.Up.Add(Uplink);
        _net.Up.Add(Hook);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            if (File.Exists(path)) File.Delete(path);
    }

    private static MonitoringConfig Config(bool uplinkProbe = false, int? cooldown = null) =>
        new(null, null, null, null, null, null, null, null,
            Webhooks: [new WebhookTarget(Hook)],
            WebhookCooldownMinutes: cooldown,
            ConnectivityUrls: uplinkProbe ? [Uplink] : null);

    private Task Cycle(MonitoringConfig config, int? retries = null) =>
        _scheduler.CheckAllAsync([new MonitorTarget("site", "Site", Site, Retries: retries)], config, CancellationToken.None);

    private bool? LatestUp => _store.GetLatest("site")?.Data.Up;

    public static TheoryData<MonitorTarget> BrokenTargets => new()
    {
        new MonitorTarget("bad", "Bad", Type: "dns", Host: "example.com", DnsServer: "not-an-ip"),
        new MonitorTarget("bad", "Bad", Type: "tcp", Host: "127.0.0.1", Port: 70_000),
        new MonitorTarget("bad", "Bad", Site, "service_backend", ExpectedJsonPath: "bogus"),
        new MonitorTarget("bad", "Bad", "https://"),
    };

    [Theory]
    [MemberData(nameof(BrokenTargets))]
    public async Task BrokenTarget_IsDown_AndOthersAreStillRecorded(MonitorTarget broken)
    {
        _net.Up.Add(Site);

        await _scheduler.CheckAllAsync([broken, new MonitorTarget("site", "Site", Site)], Config(), CancellationToken.None);

        Assert.True(LatestUp);
        Assert.False(_store.GetLatest("bad")!.Data.Up);
    }

    [Fact]
    public async Task InvalidWebhookUrl_DoesNotStopRecording()
    {
        var config = Config() with { Webhooks = [new WebhookTarget("https://")] };

        await _scheduler.CheckAllAsync([new MonitorTarget("a", "A", Site), new MonitorTarget("b", "B", Site)], config, CancellationToken.None);

        Assert.False(_store.GetLatest("a")!.Data.Up);
        Assert.False(_store.GetLatest("b")!.Data.Up);
    }

    [Fact]
    public async Task SilentTlsPeer_HandshakeHonoursCancellation()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var target = new MonitorTarget("tls", "Tls", Type: "ssl", Host: "127.0.0.1", Port: ((IPEndPoint)listener.LocalEndpoint).Port);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        var cycle = _scheduler.CheckAllAsync([target], Config(), cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SelfSignedCertificate_IsUpOnlyWhenInsecure(bool insecure)
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=localhost", key, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var peer = await listener.AcceptTcpClientAsync();
            await using var ssl = new System.Net.Security.SslStream(peer.GetStream());
            await ssl.AuthenticateAsServerAsync(cert);
            _ = await ssl.ReadAsync(new byte[1]);
        });
        var target = new MonitorTarget("tls", "Tls", Type: "ssl", Host: "localhost", Port: ((IPEndPoint)listener.LocalEndpoint).Port, Insecure: insecure);

        await _scheduler.CheckAllAsync([target], Config(), CancellationToken.None);
        await Record.ExceptionAsync(() => server);

        Assert.Equal(insecure, _store.GetLatest("tls")!.Data.Up);
    }

    [Fact]
    public async Task UplinkDown_FailuresNotRecordedOrAnnounced()
    {
        var config = Config(uplinkProbe: true);
        _net.Up.Clear(); // provider outage

        await Cycle(config);
        await Cycle(config);

        Assert.Null(LatestUp);
        Assert.Empty(_net.Webhooks);
    }

    [Fact]
    public async Task UplinkUp_TargetDown_RecordedAndAnnounced()
    {
        var config = Config(uplinkProbe: true);

        await Cycle(config);

        Assert.False(LatestUp);
        Assert.Equal(["down"], _net.Webhooks);
    }

    [Fact]
    public async Task NoProbeConfigured_KeepsOldBehavior()
    {
        _net.Up.Remove(Uplink);
        await Cycle(Config());
        Assert.False(LatestUp);
    }

    private const string Other = "https://other.test/";

    private Task CycleTwo(MonitoringConfig config) =>
        _scheduler.CheckAllAsync([new MonitorTarget("site", "Site", Site), new MonitorTarget("other", "Other", Other)], config, CancellationToken.None);

    [Fact]
    public async Task NoProbe_EveryHostFails_TreatedAsOwnOutage()
    {
        _net.Up.Clear();

        await CycleTwo(Config());

        Assert.Null(LatestUp);
        Assert.Null(_store.GetLatest("other"));
        Assert.Empty(_net.Webhooks);
        Assert.NotNull(_store.ConnectivityLostAt);
    }

    [Fact]
    public async Task NoProbe_OneHostFails_RecordedAsDown()
    {
        _net.Up.Add(Other);

        await CycleTwo(Config());

        Assert.False(LatestUp);
        Assert.True(_store.GetLatest("other")?.Data.Up);
        Assert.Null(_store.ConnectivityLostAt);
    }

    [Fact]
    public async Task ConnectivityRestored_ClearsOutageAndRecordsAgain()
    {
        var hook = _net.Up.Contains(Hook);
        _net.Up.Clear();
        await CycleTwo(Config());

        _net.Up.Add(Other);
        if (hook) _net.Up.Add(Hook);
        await CycleTwo(Config());

        Assert.Null(_store.ConnectivityLostAt);
        Assert.False(LatestUp);
    }

    [Fact]
    public void LatestStatus_StaleBeat_IsUnknown()
    {
        var staleAfter = Warden.Endpoints.StatusEndpoints.StaleAfter(TimeSpan.FromSeconds(60));
        _store.Record("site", DateTimeOffset.UtcNow - staleAfter - TimeSpan.FromMinutes(1), up: true, 10);
        _store.Record("other", DateTimeOffset.UtcNow, up: true, 10);

        Assert.Equal(MonitorStatus.Unknown, Warden.Endpoints.StatusEndpoints.LatestStatus(_store, "site", staleAfter));
        Assert.Equal(MonitorStatus.Up, Warden.Endpoints.StatusEndpoints.LatestStatus(_store, "other", staleAfter));
    }

    [Fact]
    public async Task DownWebhookUndelivered_RetriedUntilDelivered_ThenRecovery()
    {
        var config = Config();
        _net.Up.Remove(Hook);
        await Cycle(config); // receiver unreachable
        await Cycle(config);
        _net.Up.Add(Hook);
        await Cycle(config); // receiver back, still down
        await Cycle(config);
        _net.Up.Add(Site);
        await Cycle(config);

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task DownNeverDelivered_NoLoneRecovery()
    {
        var config = Config();
        _net.Up.Remove(Hook);
        await Cycle(config);
        _net.Up.Add(Hook);
        _net.Up.Add(Site);
        await Cycle(config);

        Assert.Empty(_net.Webhooks);
    }

    [Fact]
    public async Task RetriesLoweredMidOutage_StillAnnouncesDown()
    {
        var config = Config();
        await Cycle(config, retries: 3); // pending 1/3
        await Cycle(config, retries: 3); // pending 2/3
        await Cycle(config, retries: 1); // 3 > 1: down
        _net.Up.Add(Site);
        await Cycle(config, retries: 1);

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task RetriesRaisedMidOutage_RecoveryStillSent_NextOutageAnnounced()
    {
        var config = Config();
        await Cycle(config);              // down announced
        await Cycle(config, retries: 5);  // pending by count
        _net.Up.Add(Site);
        await Cycle(config, retries: 5);
        _net.Up.Remove(Site);
        await Cycle(config);

        Assert.Equal(["down", "up", "down"], _net.Webhooks);
    }

    [Fact]
    public async Task Restart_MidOutage_NoRepeatDown_RecoveryStillSent()
    {
        var config = Config();
        await Cycle(config);
        var restarted = new MonitorScheduler(_net, _store, _content, NullLogger<MonitorScheduler>.Instance);
        var targets = new[] { new MonitorTarget("site", "Site", Site) };
        await restarted.CheckAllAsync(targets, config, CancellationToken.None);
        _net.Up.Add(Site);
        await restarted.CheckAllAsync(targets, config, CancellationToken.None);

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task Restart_AfterRecovery_NewOutageAnnounced()
    {
        var config = Config();
        _net.Up.Add(Site);
        await Cycle(config);
        _net.Up.Remove(Site);
        var restarted = new MonitorScheduler(_net, _store, _content, NullLogger<MonitorScheduler>.Instance);
        await restarted.CheckAllAsync([new MonitorTarget("site", "Site", Site)], config, CancellationToken.None);

        Assert.Equal(["down"], _net.Webhooks);
    }

    [Fact]
    public async Task DisabledWebhook_NotSent()
    {
        var config = Config() with { Webhooks = [new WebhookTarget(Hook, Enabled: false)] };
        await Cycle(config);

        Assert.False(LatestUp);
        Assert.Empty(_net.Webhooks);
    }

    [Fact]
    public async Task Flapping_WithinCooldown_NoRepeatAlerts()
    {
        var config = Config(cooldown: 60);
        await Cycle(config);
        _net.Up.Add(Site);
        await Cycle(config);
        _net.Up.Remove(Site);
        await Cycle(config); // held back
        _net.Up.Add(Site);
        await Cycle(config); // unannounced: no recovery

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task DisabledMidOutage_NextOutageAnnounced()
    {
        var config = Config();
        await Cycle(config);
        await _scheduler.CheckAllAsync([], config, CancellationToken.None);
        await Cycle(config);

        Assert.Equal(["down", "down"], _net.Webhooks);
    }

    [Fact]
    public async Task DisabledMidOutage_RecoveryStillSentAfterReenable()
    {
        var config = Config();
        await Cycle(config);
        await _scheduler.CheckAllAsync([], config, CancellationToken.None);
        _net.Up.Add(Site);
        await Cycle(config);

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task RetriesRaisedMidOutage_KeepsRecordingDown()
    {
        await Cycle(Config());
        var first = _store.GetLatest("site")!.Id;
        await Cycle(Config(), retries: 5);

        Assert.NotEqual(first, _store.GetLatest("site")!.Id);
        Assert.False(LatestUp);
    }

    [Fact]
    public async Task WebhookAddedMidOutage_GetsDownThenUp()
    {
        await Cycle(Config() with { Webhooks = [] });
        await Cycle(Config());
        _net.Up.Add(Site);
        await Cycle(Config());

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task RecoveryUndelivered_RetriedUntilDelivered()
    {
        await Cycle(Config());
        _net.Up.Add(Site);
        _net.Up.Remove(Hook);
        await Cycle(Config());
        _net.Up.Add(Hook);
        await Cycle(Config());
        await Cycle(Config());

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task Restart_AfterAStaleDown_AnnouncesAgain()
    {
        _store.Record("site", DateTimeOffset.UtcNow.AddHours(-2), up: false, 1);

        await Cycle(Config());

        Assert.Equal(["down"], _net.Webhooks);
    }

    private Task CycleAfterRestart(MonitoringConfig config) =>
        new MonitorScheduler(_net, _store, _content, NullLogger<MonitorScheduler>.Instance)
            .CheckAllAsync([new MonitorTarget("site", "Site", Site)], config, CancellationToken.None);

    [Fact]
    public async Task Restart_WithDownUndelivered_StillSendsDownThenUp()
    {
        _net.Up.Remove(Hook);
        await Cycle(Config());
        await CycleAfterRestart(Config());
        _net.Up.Add(Hook);
        await CycleAfterRestart(Config());
        await CycleAfterRestart(Config());
        _net.Up.Add(Site);
        await CycleAfterRestart(Config());

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task Restart_WithUpUndelivered_StillSendsUpOnce()
    {
        await Cycle(Config());
        _net.Up.Add(Site);
        _net.Up.Remove(Hook);
        await Cycle(Config());
        _net.Up.Add(Hook);
        await CycleAfterRestart(Config());
        await CycleAfterRestart(Config());

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task Restart_AfterDownNeverDelivered_NoLoneRecovery()
    {
        _net.Up.Remove(Hook);
        await Cycle(Config());
        _net.Up.Add(Hook);
        _net.Up.Add(Site);
        await CycleAfterRestart(Config());

        Assert.Empty(_net.Webhooks);
    }

    [Fact]
    public async Task Restart_KeepsCooldown()
    {
        await Cycle(Config(cooldown: 60));
        _net.Up.Add(Site);
        await Cycle(Config(cooldown: 60));
        _net.Up.Remove(Site);
        await CycleAfterRestart(Config(cooldown: 60));

        Assert.Equal(["down", "up"], _net.Webhooks);
    }

    [Fact]
    public async Task AlertTimeInTheFuture_DoesNotSuppressDown()
    {
        _store.SaveMonitorState("site", new MonitorState(false, 0, false, false, DateTimeOffset.UtcNow.AddYears(1)));

        await Cycle(Config(cooldown: 60));

        Assert.Equal(["down"], _net.Webhooks);
    }

    private sealed class FakeNetwork : HttpMessageHandler, IHttpClientFactory
    {
        public HashSet<string> Up { get; } = [];
        public List<string> Webhooks { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            if (!Up.Contains(url))
                throw new HttpRequestException("unreachable");
            if (url == Hook)
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                Webhooks.Add((string)body!["status"]!);
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
