using Microsoft.AspNetCore.Builder.Extensions;
using System.IO.Compression;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.FileProviders;
using Serilog;
using System.Threading.RateLimiting;
using Warden.Configuration;
using Warden.Endpoints;
using Warden.Models;
using Warden.Serialization;
using Warden.Services;
using Warden.Services.Admin;
using Warden.Services.MarkdownExtensions;

Directory.CreateDirectory("log");

var cliArgs = CliArguments.Parse(args);
var exportDir = cliArgs.ExportDir;
var exportBaseUrl = cliArgs.ExportBaseUrl;
var isExport = exportDir is not null;

try
{
    var builder = WebApplication.CreateBuilder(args);
    var config = builder.Configuration;

    Log.Logger = new LoggerConfiguration().ReadFrom.Configuration(config).CreateLogger();
    builder.Host.UseSerilog();
    config.AddEnvironmentAliases(Environment.GetEnvironmentVariable);

    // docs
    var docsOptions = config.GetSection("Docs").Get<DocsOptions>() ?? new DocsOptions();
    var basePath = NormalizeBasePath(cliArgs.BasePath ?? docsOptions.BasePath);
    docsOptions = docsOptions with
    {
        BasePath = basePath,
        EnableHotReload = docsOptions.EnableHotReload && !isExport,
    };
    builder.Services.AddSingleton(docsOptions);

    var publicBaseUrl = PageRequestSettings.ResolvePublicBaseUrl(exportBaseUrl, docsOptions.PublicBaseUrl, config["PublicBaseUrl"]);
    var publicHttps = publicBaseUrl?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ?? false;

    var docsRootAbsolute = Path.GetFullPath(docsOptions.RootPath).Replace(Path.DirectorySeparatorChar, '/');
    var webRootPath = builder.Environment.WebRootPath ?? Path.Combine(builder.Environment.ContentRootPath, "wwwroot");

    // monitoring
    var monitoringOptions = config.GetSection("Monitoring").Get<MonitoringOptions>() ?? new MonitoringOptions();
    if (config["DatabasePath"] is { Length: > 0 } databasePathAlias)
        monitoringOptions = monitoringOptions with { DatabasePath = databasePathAlias };
    builder.Services.AddSingleton(monitoringOptions);
    builder.Services.AddSingleton<HeartbeatStore>();
    builder.Services.AddSingleton<AdminOverrideStore>();

    var dbDir = Path.GetDirectoryName(Path.GetFullPath(monitoringOptions.DatabasePath, AppContext.BaseDirectory))!;
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dbDir, "keys")));

    builder.Services.AddHttpClient(MonitorScheduler.HttpClientName, ConfigureMonitorClient);
    builder.Services.AddHttpClient(MonitorScheduler.InsecureHttpClientName, ConfigureMonitorClient)
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        });

    // git sync
    var gitSyncOptions = config.GetSection("Git").Get<GitSyncOptions>() ?? new GitSyncOptions();
    // compose passes `- GIT_CRON="*/5 * * * *"` with the quotes still on
    gitSyncOptions = gitSyncOptions with { Cron = gitSyncOptions.Cron.Trim().Trim('"', '\'') };
    var usingGitRoot = !string.IsNullOrWhiteSpace(gitSyncOptions.Root);
    var gitRoot = usingGitRoot
        ? Path.GetFullPath(gitSyncOptions.Root!).Replace(Path.DirectorySeparatorChar, '/')
        : docsRootAbsolute;

    if (!isExport)
        builder.Services.AddHostedService(sp => new GitContentSyncService(
            gitSyncOptions, gitRoot, sp.GetRequiredService<ILogger<GitContentSyncService>>()));

    // fail early with the fix, not a stack trace
    foreach (var dir in new[] { dbDir, gitSyncOptions.Enabled && !isExport ? gitRoot : null })
    {
        if (dir is null || IsWritable(dir)) continue;
        Log.Fatal("{Dir} is not writable by this process. Run: chown -R 1654:1654 {Name}   (SELinux hosts: also add :Z to the volume)", dir, Path.GetFileName(dir.TrimEnd('/')));
        Environment.ExitCode = 1;
        return;
    }

    // admin
    var authOptions = AuthOptions.FromEnvironment() with
    {
        IsExport = isExport,
        IncidentPath = AuthOptions.ResolveIncidentPath(gitRoot, docsRootAbsolute),
    };
    builder.Services.AddSingleton(authOptions);

    if (!string.IsNullOrEmpty(authOptions.Issuer) && !authOptions.Enabled)
        Log.Warning("Admin panel off: OIDC_ISSUER is set but the config is incomplete. Needs an https issuer (http only on loopback), OIDC_CLIENT_ID, OIDC_CLIENT_SECRET at least one OIDC_ALLOWED_SUBJECTS, and AUTH_PATH and ADMIN_PATH made of letters, digits, '/', '-', '_' and '.'");

    var adminEnabled = authOptions.AdminEnabled;
    if (adminEnabled)
    {
        var cookieSecure = publicHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(opts =>
            {
                opts.Cookie.Name = publicHttps && basePath.Length == 0 ? "__Host-warden_admin" : "warden_admin";
                opts.Cookie.HttpOnly = true;
                opts.Cookie.SameSite = SameSiteMode.Lax;
                opts.Cookie.SecurePolicy = cookieSecure;
                opts.LoginPath = $"{authOptions.AuthPath}/login";
                opts.SlidingExpiration = false;
                opts.ExpireTimeSpan = TimeSpan.FromHours(12);
            })
            .AddOpenIdConnect(opts =>
            {
                opts.Authority = authOptions.Issuer;
                opts.ClientId = authOptions.ClientId;
                opts.ClientSecret = authOptions.ClientSecret;
                opts.ResponseType = "code";
                opts.ResponseMode = "query";
                opts.CorrelationCookie.SameSite = SameSiteMode.Lax;
                opts.CorrelationCookie.SecurePolicy = cookieSecure;
                opts.NonceCookie.SameSite = SameSiteMode.Lax;
                opts.NonceCookie.SecurePolicy = cookieSecure;
                opts.MapInboundClaims = false;
                opts.TokenValidationParameters.NameClaimType = AuthEndpoints.SubjectClaim;
                opts.Events.OnRemoteFailure = AuthEndpoints.OnRemoteFailure;
                opts.UsePkce = true;
                opts.RequireHttpsMetadata = authOptions.RequiresHttpsMetadata;
                opts.SaveTokens = false;
                opts.Scope.Clear();
                opts.Scope.Add("openid");
                opts.CallbackPath = $"{authOptions.AuthPath}/callback";
                opts.SignedOutCallbackPath = $"{authOptions.AuthPath}/signed-out";
                opts.RemoteSignOutPath = $"{authOptions.AuthPath}/signout";
                opts.GetClaimsFromUserInfoEndpoint = false;
            });

        builder.Services.AddAntiforgery(opts => opts.Cookie.Name = "warden_admin_af");
        builder.Services.AddSingleton<AdminConfigWriter>();

        // allowlist checked per request
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(AuthEndpoints.AdminPolicy, policy => policy
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx => authOptions.Permits(
                    ctx.User.FindFirst(AuthEndpoints.SubjectClaim)?.Value
                    ?? ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value)));
    }

    // proxy
    var proxyOptions = config.GetSection("Proxy").Get<ProxyOptions>() ?? new ProxyOptions();
    builder.Services.Configure<ForwardedHeadersOptions>(options => ForwardedHeaderSetup.Configure(options, proxyOptions));

    if (adminEnabled && !publicHttps && !proxyOptions.TrustAny && proxyOptions.Trusted.Length == 0 && !authOptions.IsLoopbackIssuer)
        Log.Warning("Admin panel is on but no proxy is trusted, so https is not detected behind a reverse proxy and the session cookie is sent without Secure. Set PUBLIC_BASE_URL to the https origin, or PROXY_TRUSTED to your proxy's IP or CIDR");

    // altcha
    var altchaOptions = config.GetSection("Altcha").Get<AltchaOptions>() ?? new AltchaOptions();
    if (altchaOptions.Enabled)
        builder.Services.AddAltchaGate(altchaOptions);

    // theme
    var themeDir = Path.Combine(usingGitRoot ? gitRoot : webRootPath, "theme");
    try { Directory.CreateDirectory(themeDir); }
    catch (IOException ex) { Log.Debug(ex, "Could not create theme directory {ThemeDir}", themeDir); }

    var themeOptions = config.GetSection("Docs:Themes").Get<ThemeOptions>()
        ?? ThemeJsonLoader.Load(themeDir)
        ?? new ThemeOptions();
    builder.Services.AddSingleton(themeOptions);

    // code group icons
    var codeGroupIconOptions = config.GetSection("Docs:CodeGroupIcons").Get<CodeGroupIconOptions>() ?? new CodeGroupIconOptions();
    if (codeGroupIconOptions.Enabled && codeGroupIconOptions.BaseUrl.StartsWith('/') && !codeGroupIconOptions.BaseUrl.StartsWith("//"))
    {
        var available = ScanIconSlugs(Path.Combine(webRootPath, codeGroupIconOptions.BaseUrl.Trim('/')), codeGroupIconOptions.Format);
        if (available.Count > 0)
            codeGroupIconOptions = codeGroupIconOptions with { Available = available };
    }
    builder.Services.AddSingleton(codeGroupIconOptions);

    // rendering
    builder.Services.AddSingleton<ISyntaxHighlighter, TextMateSyntaxHighlighter>();
    builder.Services.AddSingleton<MathRenderer>();
    builder.Services.AddSingleton(sp => new MarkdownService(
        sp.GetRequiredService<ISyntaxHighlighter>(), basePath,
        sp.GetRequiredService<CodeGroupIconOptions>(),
        sp.GetRequiredService<MathRenderer>(),
        sp.GetRequiredService<ILogger<MarkdownService>>()));
    builder.Services.AddSingleton<ContentService>();

    // content first so scheduler sees config
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ContentService>());
    builder.Services.AddHostedService<MonitorScheduler>();

    var customCsp = config["Docs:ContentSecurityPolicy"] is { } csp && !string.IsNullOrWhiteSpace(csp) ? csp : null;

    builder.Services.AddSingleton(new PageRequestSettings(
        BasePath: basePath,
        CustomCsp: customCsp,
        ThemeDir: themeDir,
        WebRootPath: webRootPath,
        DocsRootAbsolute: docsRootAbsolute,
        PublicBaseUrl: publicBaseUrl,
        CliTheme: cliArgs.Theme));
    builder.Services.AddSingleton<PageResponder>();
    builder.Services.AddSingleton<PageRequestHandler>();

    // http
    builder.Services.ConfigureHttpJsonOptions(opts =>
        opts.SerializerOptions.TypeInfoResolverChain.Insert(0, WardenJsonContext.Default));

    builder.Services.AddResponseCompression(opts =>
    {
        opts.EnableForHttps = true;
        opts.Providers.Add<BrotliCompressionProvider>();
        opts.Providers.Add<GzipCompressionProvider>();
    });
    builder.Services.Configure<BrotliCompressionProviderOptions>(opts => opts.Level = CompressionLevel.Fastest);
    builder.Services.Configure<GzipCompressionProviderOptions>(opts => opts.Level = CompressionLevel.Fastest);

    builder.WebHost.ConfigureKestrel(KestrelHardening.Configure);

    builder.Services.AddRateLimiter(options =>
    {
        options.AddPolicy(RateLimitPolicies.Api, PerIp(30));
        options.AddPolicy(RateLimitPolicies.Auth, PerIp(30));
        options.AddPolicy(RateLimitPolicies.Admin, PerIp(120));
        options.AddPolicy(RateLimitPolicies.Altcha, PerIp(60));
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    });

    LogApplicationBanner();

    var app = builder.Build();

    if (cliArgs.ExportDb is { } exportDb)
    {
        app.Services.GetRequiredService<HeartbeatStore>().ExportTo(exportDb);
        Log.Information("History exported to {Path}", exportDb);
        return;
    }
    if (cliArgs.ImportDb is { } importDb)
    {
        var added = app.Services.GetRequiredService<HeartbeatStore>().ImportFrom(importDb);
        Log.Information("Imported {Count} heartbeats from {Path}", added, importDb);
        return;
    }

    if (!app.Environment.IsDevelopment() && publicBaseUrl is null)
        Log.Warning("PUBLIC_BASE_URL is not set; canonical URLs and robots.txt use the request's Host header. Set PUBLIC_BASE_URL=https://your-host in production");

    // before content service renders
    await app.Services.GetRequiredService<ISyntaxHighlighter>().InitializeAsync(CancellationToken.None);

    app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
    {
        var error = ctx.Features.Get<IExceptionHandlerPathFeature>()?.Error;
        Log.Error(error, "Unhandled exception for {Path}", ctx.Request.Path);
        await ctx.RequestServices.GetRequiredService<PageResponder>().Write500Async(ctx);
    }));

    app.UseForwardedHeaders();
    app.UsePublicScheme(publicBaseUrl);

    // Keep endpoint routing after static files so the catch-all cannot shadow mounted assets.
    if (basePath.Length > 0)
        app.UseMiddleware<UsePathBaseMiddleware>(new PathString(basePath));

    app.UseSecurityHeaders(customCsp, publicHttps);
    app.UseResponseCompression();

    // static files
    var defaultWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot-default");
    if (Directory.Exists(defaultWebRoot) && Directory.Exists(webRootPath))
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new CompositeFileProvider(new PhysicalFileProvider(webRootPath), new PhysicalFileProvider(defaultWebRoot)),
            OnPrepareResponse = SandboxSvg
        });
    else
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = SandboxSvg });

    if (usingGitRoot)
        app.UseStaticFiles(new StaticFileOptions { FileProvider = new ContentLinks.NoLinkFileProvider(themeDir), RequestPath = "/theme", OnPrepareResponse = SandboxSvg });

    var assetsDir = Path.Combine(Path.GetFullPath(docsOptions.RootPath), "assets");
    AssetVersioning.Current = new AssetVersioning(assetsDir);
    if (Directory.Exists(assetsDir))
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new ContentLinks.NoLinkFileProvider(assetsDir),
            RequestPath = "/assets",
            ContentTypeProvider = AssetContentTypes.Provider(),
            ServeUnknownFileTypes = false,
            OnPrepareResponse = ctx =>
            {
                ctx.Context.Response.Headers.CacheControl =
                    !app.Environment.IsDevelopment() && ctx.Context.Request.Query.ContainsKey("v")
                        ? "public,max-age=31536000,immutable"
                        : "no-cache";

                SandboxSvg(ctx);
            }
        });

    // pipeline
    if (altchaOptions.Enabled && !isExport)
        app.UseAltchaGate(adminEnabled ? authOptions.AuthPath : null, adminEnabled ? authOptions.AdminPath : null);

    app.UseRouting();

    if (adminEnabled)
    {
        app.UseAuthentication();
        app.UseAuthorization();
    }

    app.UseRateLimiter();

    // endpoints
    if (altchaOptions.Enabled)
        app.MapAltchaEndpoints();

    if (adminEnabled)
    {
        app.UseAntiforgery();
        app.MapAuthEndpoints(authOptions);
        app.MapAdminEndpoints(authOptions);
    }

    app.MapHealthEndpoints();
    app.MapApiEndpoints();
    app.MapSeoEndpoints();
    app.MapStatusEndpoints();
    app.MapAssetEndpoints();
    app.MapContentEndpoints();

    if (exportDir is not null)
    {
        await StaticSiteExporter.RunAsync(app, exportDir, exportBaseUrl, CancellationToken.None);
        Log.Information("Static export written to {Dir}", exportDir);
        return;
    }

    // run
    var urls = app.Urls.Count > 0
        ? [.. app.Urls]
        : (config["urls"] ?? "http://localhost:5000").Split(';');

    if (!PortAvailabilityChecker.TryEnsureUrlsAvailable(urls, out var conflictingPort))
    {
        Log.Fatal("Port {Port} is already in use. Stop the existing process and try again.", conflictingPort);
        return;
    }

    Log.Information("Application is hosted on the following URLs:");
    foreach (var url in urls)
    {
        Log.Information("   {Url}", url.Trim());
        Log.Information("");
    }

    app.Lifetime.ApplicationStarted.Register(() =>
        Log.Information("Admin panel: {State}", adminEnabled ? $"enabled; auth issuer: {authOptions.Issuer}" : "off"));

    if (adminEnabled)
        app.Lifetime.ApplicationStarted.Register(() => _ = AuthEndpoints.WarmMetadataAsync(app.Services, app.Lifetime.ApplicationStopping));

    app.Lifetime.ApplicationStopping.Register(() =>
    {
        Log.Information("");
        Log.Information("Application shutting down...");
        Log.CloseAndFlush();
    });

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal("");
    Log.Fatal(ex, "Application failed to start.");
    Environment.ExitCode = 1;
}
finally
{
    Log.CloseAndFlush();
}

// An .svg navigated to directly runs its own inline script in this origin; the page nonce never reaches static responses.
static void SandboxSvg(Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext ctx)
{
    if (ctx.File.Name.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        ctx.Context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
}

static bool IsWritable(string dir)
{
    try
    {
        Directory.CreateDirectory(dir);
        var probe = Path.Combine(dir, ".write-test");
        File.WriteAllText(probe, "");
        File.Delete(probe);
        return true;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}

static void ConfigureMonitorClient(HttpClient client)
{
    client.Timeout = TimeSpan.FromSeconds(10);
    client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
    // some origins reject bare user agents
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Warden-Uptime-Monitor/1.0 (+https://github.com/hawkinslabdev/warden)");
}

static Func<HttpContext, RateLimitPartition<string>> PerIp(int permitPerMinute) => httpContext =>
    RateLimitPartition.GetFixedWindowLimiter(
        httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0
        });

static HashSet<string> ScanIconSlugs(string dir, string format)
{
    var slugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    if (!Directory.Exists(dir))
        return slugs;
    foreach (var file in Directory.EnumerateFiles(dir, $"*.{format}"))
        slugs.Add(Path.GetFileNameWithoutExtension(file));
    return slugs;
}

static string NormalizeBasePath(string? raw)
{
    if (string.IsNullOrWhiteSpace(raw)) return "";
    var trimmed = "/" + raw.Trim().Trim('/');
    return trimmed == "/" ? "" : trimmed;
}

static void LogApplicationBanner()
{
    Log.Information("");
    Log.Information("Warden - An uptime status monitor, built on .NET");
    Log.Information("");
}
