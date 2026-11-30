using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Warden.Configuration;
using Warden.Services;

namespace Warden.Tests;

public sealed class AltchaSessionTests
{
    [Fact]
    public void CookieIsScopedToMountSchemeAndPort()
    {
        var protection = new EphemeralDataProtectionProvider();
        var root = IssueCookie("", "http", "example.test", protection);
        var nested = IssueCookie("/docs", "http", "example.test:80", protection);
        var https = IssueCookie("/docs", "https", "example.test:80", protection);
        var otherPort = IssueCookie("/docs", "http", "example.test:8080", protection);

        Assert.Equal("/", root.Path.Value);
        Assert.Equal("/docs", nested.Path.Value);
        Assert.True(nested.HttpOnly);
        Assert.False(nested.Secure);
        Assert.True(https.Secure);
        Assert.NotEqual(root.Name, nested.Name);
        Assert.NotEqual(nested.Name, https.Name);
        Assert.NotEqual(nested.Name, otherPort.Name);
        Assert.Equal(nested.Name, IssueCookie("/docs", "http", "example.test", protection).Name);
    }

    private static SetCookieHeaderValue IssueCookie(string basePath, string scheme, string host, IDataProtectionProvider protection)
    {
        using var services = new ServiceCollection()
            .AddSingleton(new PageRequestSettings(basePath, null, "", "", "", null))
            .AddSingleton(new AltchaOptions())
            .AddSingleton(protection)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host);

        AltchaGate.IssueSessionCookie(context);

        return SetCookieHeaderValue.Parse(Assert.Single(context.Response.Headers.SetCookie)!);
    }
}
