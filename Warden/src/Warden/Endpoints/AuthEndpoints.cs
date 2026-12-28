using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Warden.Configuration;
using Warden.Services;
using Warden.Services.Layout;
using Warden.Services.Rendering;

namespace Warden.Endpoints;

internal static class AuthEndpoints
{
    public const string SubjectClaim = "sub";

    public const string AdminPolicy = "warden-admin";

    /// <summary>local path length cap; blocks cookie bloat.</summary>
    internal const int MaxReturnUrlLength = 512;

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app, AuthOptions options)
    {
        app.MapGet($"{options.AuthPath}/login", async (HttpContext ctx, string? returnUrl, ILogger<AuthOptions> logger) =>
        {
            // single-use cookie; never cache.
            ctx.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate, private";
            ctx.Response.Headers.Pragma = "no-cache";
            try
            {
                await ctx.ChallengeAsync(
                    OpenIdConnectDefaults.AuthenticationScheme,
                    new AuthenticationProperties { RedirectUri = SafeReturnUrl(returnUrl, ctx.Request.PathBase, options.AdminPath) });
            }
            catch (InvalidOperationException ex)
            {
                logger.LogError(ex, "Sign-in failed: no OIDC metadata from {Issuer}", options.Issuer);
                await WriteSignInFailedAsync(ctx, options, StatusCodes.Status503ServiceUnavailable);
            }
        }).RequireRateLimiting(RateLimitPolicies.Auth);

        // post only; validated by hand, no bound form.
        app.MapPost($"{options.AuthPath}/logout", async (HttpContext ctx, IAntiforgery antiforgery, ILogger<AuthOptions> logger) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(ctx);
            }
            catch (AntiforgeryValidationException)
            {
                ctx.Response.Redirect($"{ctx.Request.PathBase}{options.AdminPath}?flash=stale-form");
                return;
            }

            var home = $"{ctx.Request.PathBase}/";
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            try
            {
                await ctx.SignOutAsync(OpenIdConnectDefaults.AuthenticationScheme, new AuthenticationProperties { RedirectUri = home });
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning(ex, "Signed out locally only: no end session endpoint from {Issuer}", options.Issuer);
                ctx.Response.Redirect(home);
            }
        }).RequireRateLimiting(RateLimitPolicies.Auth);

        return app;
    }

    internal static async Task WarmMetadataAsync(IServiceProvider services, CancellationToken ct)
    {
        var oidc = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OpenIdConnectDefaults.AuthenticationScheme);
        try
        {
            await oidc.ConfigurationManager!.GetConfigurationAsync(ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            services.GetRequiredService<ILogger<AuthOptions>>()
                .LogError(ex, "No OIDC metadata from {Issuer}; the next sign-in retries", oidc.Authority);
        }
    }

    internal static async Task OnRemoteFailure(RemoteFailureContext context)
    {
        var services = context.HttpContext.RequestServices;
        services.GetRequiredService<ILogger<AuthOptions>>().LogWarning(context.Failure, "Sign-in failed at the OIDC callback");
        await WriteSignInFailedAsync(context.HttpContext, services.GetRequiredService<AuthOptions>(), StatusCodes.Status400BadRequest);
        context.HandleResponse();
    }

    private static Task WriteSignInFailedAsync(HttpContext ctx, AuthOptions options, int statusCode)
    {
        var l = Localization.Current;
        var responder = ctx.RequestServices.GetRequiredService<PageResponder>();
        ctx.Response.StatusCode = statusCode;
        return responder.WriteAsync(ctx, new PageView(
            Title: l.AuthFailedTitle,
            ContentHtml: $"<h1>{LayoutProvider.HtmlEncode(l.AuthFailedTitle)}</h1><p>{LayoutProvider.HtmlEncode(l.AuthFailedMessage)}</p>"
                + $"<p><a href=\"{responder.BasePath}{options.AuthPath}/login\">{LayoutProvider.HtmlEncode(l.AuthSignIn)}</a></p>",
            Prose: true,
            NoIndex: true,
            NoStore: true));
    }

    // blocks open redirect; rejects control chars.
    internal static string SafeReturnUrl(string? returnUrl, string pathBase = "", string adminPath = "/admin") =>
        returnUrl is { Length: > 0 and <= MaxReturnUrlLength }
        && returnUrl.StartsWith('/')
        && !returnUrl.StartsWith("//", StringComparison.Ordinal)
        && !returnUrl.Any(c => char.IsControl(c) || c == '\\')
            ? returnUrl
            : $"{pathBase}{adminPath}";
}
