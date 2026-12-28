using System.Net;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Warden.Configuration;
using Warden.Endpoints;

namespace Warden.Tests;

public class OidcFactory : WardenWebApplicationFactory
{
    protected virtual string? PublicBaseUrl => null;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Environment.SetEnvironmentVariable("OIDC_ISSUER", "https://idp.invalid");
        Environment.SetEnvironmentVariable("OIDC_CLIENT_ID", "warden");
        Environment.SetEnvironmentVariable("OIDC_CLIENT_SECRET", "s3cret");
        Environment.SetEnvironmentVariable("OIDC_ALLOWED_SUBJECTS", "operator-1");
        base.ConfigureWebHost(builder);
        builder.UseSetting("Docs:PublicBaseUrl", PublicBaseUrl);
        builder.ConfigureTestServices(services => services.PostConfigure<OpenIdConnectOptions>(
            OpenIdConnectDefaults.AuthenticationScheme,
            opts => opts.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                new OpenIdConnectConfiguration { AuthorizationEndpoint = "https://idp.invalid/authorize" })));
    }

    protected override void Dispose(bool disposing)
    {
        foreach (var name in new[] { "OIDC_ISSUER", "OIDC_CLIENT_ID", "OIDC_CLIENT_SECRET", "OIDC_ALLOWED_SUBJECTS" })
            Environment.SetEnvironmentVariable(name, null);
        base.Dispose(disposing);
    }

    public async Task<HttpResponseMessage> GetAsync(string url)
    {
        using var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        return await client.GetAsync(url, CancellationToken.None);
    }
}

public sealed class PublicHttpsOidcFactory : OidcFactory
{
    protected override string PublicBaseUrl => "https://status.example.com";
}

public sealed class OidcSignInTests(OidcFactory factory) : IClassFixture<OidcFactory>
{
    [Fact]
    public async Task PlainHttp_HandlerCookiesAreLaxAndNotSecure()
    {
        var response = await factory.GetAsync("/auth/login");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.DoesNotContain("response_mode=form_post", response.Headers.Location!.Query);
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        Assert.Equal(2, cookies.Count);
        Assert.All(cookies, c =>
        {
            Assert.Contains("samesite=lax", c);
            Assert.DoesNotContain("secure", c);
        });
    }

    [Fact]
    public async Task SignInButton_ReturnsToTheCurrentPage()
    {
        var page = await factory.GetAsync("/posts/hello-world");
        var html = await page.Content.ReadAsStringAsync(CancellationToken.None);
        const string loginUrl = "/auth/login?returnUrl=%2Fposts%2Fhello-world%2F";
        Assert.Contains($"href=\"{loginUrl}\"", html);

        var login = await factory.GetAsync(loginUrl);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(login.Headers.Location!.Query)["state"];
        var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OpenIdConnectDefaults.AuthenticationScheme);
        Assert.Equal("/posts/hello-world/", options.StateDataFormat.Unprotect(state)!.RedirectUri);
    }

    [Fact]
    public async Task InvalidCallback_ReturnsSignInFailedPage()
    {
        var response = await factory.GetAsync("/auth/callback?code=abc&state=def");
        var html = await response.Content.ReadAsStringAsync(CancellationToken.None);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Sign-in failed", html);
        Assert.Contains("href=\"/auth/login\"", html);
        Assert.Contains("href=\"/auth/login?returnUrl=%2F\"", html);
    }

    [Fact]
    public void Session_HasAnAbsoluteLifetime() =>
        Assert.False(factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).SlidingExpiration);
}

public sealed class PublicHttpsOidcTests(PublicHttpsOidcFactory factory) : IClassFixture<PublicHttpsOidcFactory>
{
    [Fact]
    public async Task UntrustedProxy_RedirectUriAndCookiesAreHttps()
    {
        var response = await factory.GetAsync("http://status.example.com/auth/login");

        Assert.Contains("redirect_uri=https%3A%2F%2Fstatus.example.com%2Fauth%2Fcallback", response.Headers.Location!.Query);
        Assert.All(response.Headers.GetValues("Set-Cookie"), c => Assert.Contains("secure", c));
    }

    [Fact]
    public async Task OtherHost_KeepsItsOwnScheme()
    {
        var response = await factory.GetAsync("http://10.0.0.5/auth/login");

        Assert.Contains("redirect_uri=http%3A%2F%2F10.0.0.5%2F", response.Headers.Location!.Query);
    }

    [Fact]
    public void AdminCookie_HasHostPrefix()
    {
        var cookie = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).Cookie;

        Assert.Equal("__Host-warden_admin", cookie.Name);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, cookie.SecurePolicy);
    }
}

public sealed class OidcMetadataUnavailableTests(CustomAdminPathFactory factory) : IClassFixture<CustomAdminPathFactory>
{
    [Fact]
    public async Task Login_Returns503WithRetryLink()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/auth/login", CancellationToken.None);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("Sign-in failed", await response.Content.ReadAsStringAsync(CancellationToken.None));
    }
}

public sealed class AdminLimitTests
{
    [Theory]
    [InlineData("/admin", true)]
    [InlineData("/_/auth", true)]
    [InlineData("/", false)]
    [InlineData("/{x}", false)]
    [InlineData("/my admin", false)]
    [InlineData("/a//b", false)]
    [InlineData("/a/../b", false)]
    public void IsPlainPath_RejectsRouteSyntax(string path, bool expected) =>
        Assert.Equal(expected, AuthOptions.IsPlainPath(path));

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(60, 3650, false)]
    [InlineData(5, 30, false)]
    [InlineData(5, 3650, true)]
    public void ExceedsHistoryLimit_BoundsRowsPerMonitor(int? interval, int? retention, bool expected) =>
        Assert.Equal(expected, AdminEndpoints.ExceedsHistoryLimit(interval, retention));
}
