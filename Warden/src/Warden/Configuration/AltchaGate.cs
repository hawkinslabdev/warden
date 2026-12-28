using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Ixnas.AltchaNet;
using Microsoft.AspNetCore.DataProtection;
using Warden.Models;
using Warden.Services;
using Warden.Services.Layout;
using Warden.Services.Rendering;
using Warden.Services.Theming;

namespace Warden.Configuration;

public static class AltchaGate
{
    private const string CookieNamePrefix = "warden_altcha_";
    private const string ProtectorPurpose = "Warden.Altcha.Session";

    public static IServiceCollection AddAltchaGate(this IServiceCollection services, AltchaOptions options)
    {
        services.AddSingleton(options);
        services.AddDataProtection();

        var key = new byte[64];
        RandomNumberGenerator.Fill(key);
        var store = new AltchaInMemoryStore();

        services.AddSingleton(_ => Altcha.CreateService(new AltchaSha256Configuration
        {
            Key = AltchaKey.FromBytes(key),
            StoreFactory = () => store,
        }));
        return services;
    }

    public static IApplicationBuilder UseAltchaGate(this IApplicationBuilder app, string? authPath = null, string? adminPath = null) =>
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            // challenge mid-redirect breaks oidc callback.
            // feed readers cannot solve a challenge
            if (path.StartsWithSegments("/altcha") || path.StartsWithSegments("/health") || path.StartsWithSegments("/api")
                || path.Equals("/incidents/feed.xml", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/warden.css", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/warden.js", StringComparison.OrdinalIgnoreCase)
                || (adminPath is not null && path.StartsWithSegments(adminPath))
                || (authPath is not null && path.StartsWithSegments(authPath)))
            {
                await next(context);
                return;
            }

            var cookieName = SessionCookieName(context);
            if (context.Request.Cookies.TryGetValue(cookieName, out var token) && IsValidSession(context, cookieName, token))
            {
                await next(context);
                return;
            }

            await RenderChallengePage(context);
        });

    private static bool IsValidSession(HttpContext context, string cookieName, string token)
    {
        try
        {
            GetProtector(context, cookieName).Unprotect(token, out _);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    internal static void IssueSessionCookie(HttpContext context)
    {
        var lifetime = TimeSpan.FromHours(context.RequestServices.GetRequiredService<AltchaOptions>().SessionHours);
        var cookieName = SessionCookieName(context);
        var token = GetProtector(context, cookieName).Protect("ok", lifetime);
        context.Response.Cookies.Append(cookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            MaxAge = lifetime,
            Path = SessionCookiePath(context),
        });
    }

    private static string SessionCookieName(HttpContext context)
    {
        var request = context.Request;
        var port = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        var scope = $"{request.Scheme}:{port}:{SessionCookiePath(context)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(scope));
        return CookieNamePrefix + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    private static string SessionCookiePath(HttpContext context)
    {
        var basePath = context.RequestServices.GetRequiredService<PageRequestSettings>().BasePath;
        return basePath.Length == 0 ? "/" : new PathString(basePath).ToUriComponent();
    }

    private static ITimeLimitedDataProtector GetProtector(HttpContext context, string cookieName) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(ProtectorPurpose, cookieName)
            .ToTimeLimitedDataProtector();

    private static Task RenderChallengePage(HttpContext context)
    {
        var themeOptions = context.RequestServices.GetRequiredService<ThemeOptions>();
        var settings = context.RequestServices.GetRequiredService<PageRequestSettings>();
        var content = context.RequestServices.GetRequiredService<ContentService>();
        var config = content.SiteConfig;
        var selection = ThemeSelection.Resolve(themeOptions, settings.CliTheme, config?.Theme);
        var lang = Config.ResolveLocale(config)?.Code ?? "en";

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = "3600";
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.CacheControl = "no-store";
        // Drops 'unsafe-inline' on this gate: an XSS elsewhere can't script its way past the challenge without the nonce.
        // style-src stays unnonced: altcha.min.js injects an unnonced <style> into its shadow root to stay hidden.
        context.Response.Headers.ContentSecurityPolicy =
            SecurityHeaders.BuildNonceCsp(context.Response.Headers.ContentSecurityPolicy.ToString(), nonce, nonceStyles: false) + "; worker-src 'self' blob:";
        var customCssLink = ThemeProvider.BuildCustomCssLink(themeOptions, settings.ThemeDir, settings.BasePath);
        return context.Response.WriteAsync(BuildChallengePageHtml(selection, lang, customCssLink, nonce, settings.BasePath));
    }

    private static string BuildChallengePageHtml(ThemeSelection selection, string lang, string customCssLink, string nonce, string basePath)
    {
        var l = Localization.Current;
        var (activeTheme, mode) = selection;
        var lightVars = ThemeCssBuilder.BuildMinimalLightTokenCss(activeTheme)
            + "            --gate-error: #cf222e;\n";
        var darkVars = ThemeCssBuilder.BuildMinimalTokenCss(activeTheme)
            + ";--gate-error:#f85149;";
        var darkCss = ThemeCssBuilder.BuildMinimalDarkModeCss(mode, darkVars);
        var browserStateHead = LayoutProvider.GetBrowserStateHead(basePath, mode, nonce);
        var forcedThemeAttr = LayoutProvider.GetThemeAttribute(mode);
        var encodedBasePath = LayoutProvider.HtmlEncode(basePath);

        return $$"""
            <!doctype html>
            <html lang="{{LayoutProvider.HtmlEncode(lang)}}" class="theme-{{activeTheme.Name}}"{{forcedThemeAttr}}>
            <head>
            <meta charset="utf-8">
            {{browserStateHead}}
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex,nofollow">
            <title>{{LayoutProvider.HtmlEncode(l.AltchaGateTitle)}}</title>
            <script type="module" src="{{encodedBasePath}}/js/altcha.min.js" nonce="{{nonce}}"></script>
            <style nonce="{{nonce}}">
                :root {
                    background-color: var(--bg-color);
                {{lightVars}}    --font-sans: system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
                }
                {{darkCss}}
                * { box-sizing: border-box; margin: 0; padding: 0; }
                body {
                font-family: var(--font-sans);
                background-color: var(--bg-color);
                color: var(--text-color);
                display: flex;
                align-items: center;
                justify-content: center;
                min-height: 100vh;
                line-height: 1.6;
                }
                .gate { text-align: center; max-width: 22rem; padding: 0 1.5rem; }
                .gate-bar { width: 8rem; height: 3px; margin: 0 auto 1.5rem; border-radius: 3px; background: color-mix(in srgb, var(--accent) 18%, transparent); overflow: hidden; position: relative; }
                .gate-bar::after { content: ""; position: absolute; inset: 0; width: 40%; border-radius: 3px; background: var(--accent); animation: warden-altcha-scan 1.1s ease-in-out infinite; }
                @keyframes warden-altcha-scan { 0% { transform: translateX(-100%); } 100% { transform: translateX(350%); } }
                @media (prefers-reduced-motion: reduce) { .gate-bar::after { animation: none; width: 100%; transform: none; } }
                .gate h1 { font-size: 1.3rem; font-weight: 600; letter-spacing: -0.02em; margin-bottom: .5rem; }
                .gate p { color: var(--text-muted); }
                .gate-error { display: none; }
                .gate.is-error .gate-bar, .gate.is-error .gate-progress { display: none; }
                .gate.is-error .gate-error { display: block; }
                .gate.is-error h1 { color: var(--gate-error); }
            </style>
            {{customCssLink}}
            </head>
            <body>
            <main id="gate" class="gate" role="status" aria-live="polite" aria-atomic="true">
              <div class="gate-bar" aria-hidden="true"></div>
              <div class="gate-progress">
                <h1>{{LayoutProvider.HtmlEncode(l.AltchaGateTitle)}}</h1>
                <p>{{LayoutProvider.HtmlEncode(l.AltchaGateDetail)}}</p>
              </div>
              <div class="gate-error">
                <h1>{{LayoutProvider.HtmlEncode(l.AltchaGateErrorTitle)}}</h1>
                <p>{{LayoutProvider.HtmlEncode(l.AltchaGateErrorDetail)}}</p>
              </div>
            </main>
            <altcha-widget challenge="{{encodedBasePath}}/altcha/challenge" data-verify-url="{{encodedBasePath}}/altcha/verify" auto="onload" display="invisible" configuration='{"minDuration":800}'></altcha-widget>
            <noscript><style nonce="{{nonce}}">#gate { display: none; }</style><p class="gate">{{LayoutProvider.HtmlEncode(l.AltchaGateNoScript)}}</p></noscript>
            <script nonce="{{nonce}}">
                (function () {
                "use strict";
                var gate = document.getElementById("gate");

                function fail() {
                    gate.classList.add("is-error");
                }

                var widget = document.querySelector("altcha-widget");
                widget.addEventListener("statechange", function (ev) {
                    var state = ev.detail.state;
                    if (state === "error") { fail(); return; }
                    if (state !== "verified") return;

                    var fd = new FormData();
                    fd.set("altcha", ev.detail.payload);
                    fetch(widget.dataset.verifyUrl, { method: "POST", body: fd, credentials: "same-origin" })
                    .then(function (r) { if (r.ok) { location.reload(); } else { fail(); } })
                    .catch(fail);
                });
                })();
            </script>
            </body></html>
            """;
    }

}

internal sealed class AltchaInMemoryStore : IAltchaChallengeStore
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _stored = new();
    private long _nextSweepTicks;

    public Task Store(string challenge, DateTimeOffset expiryUtc)
    {
        _stored[challenge] = expiryUtc;
        Sweep();
        return Task.CompletedTask;
    }

    // At most one full pass a minute; without it, a challenge that is never looked up again stays forever.
    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        var due = Interlocked.Read(ref _nextSweepTicks);
        if (now.UtcTicks < due
            || Interlocked.CompareExchange(ref _nextSweepTicks, now.AddMinutes(1).UtcTicks, due) != due)
            return;

        foreach (var (challenge, expiryUtc) in _stored)
            if (expiryUtc <= now)
                _stored.TryRemove(challenge, out _);
    }

    public Task<bool> Exists(string challenge)
    {
        if (!_stored.TryGetValue(challenge, out var expiryUtc))
            return Task.FromResult(false);

        if (expiryUtc <= DateTimeOffset.UtcNow)
        {
            _stored.TryRemove(challenge, out _);
            return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }
}
