using Microsoft.Extensions.Configuration;
using Warden.Configuration;

namespace Warden.Tests;

public sealed class EnvironmentAliasesTests
{
    private static Func<string, string?> Env(params (string Name, string Value)[] vars) =>
        name => vars.FirstOrDefault(v => v.Name == name).Value;

    private static IConfiguration Build(Func<string, string?> env, params (string Key, string Value)[] appsettings)
    {
        var builder = new ConfigurationBuilder()
            .AddInMemoryCollection(appsettings.ToDictionary(v => v.Key, v => (string?)v.Value))
            .AddEnvironmentVariables();
        builder.AddEnvironmentAliases(env);
        return builder.Build();
    }

    [Fact]
    public void FlatName_MapsToKey()
    {
        var values = EnvironmentAliases.Resolve(Env(("GIT_URL", "https://x/y.git"), ("DATABASE_PATH", "/data/w.db")));

        Assert.Equal("https://x/y.git", values["Git:Url"]);
        Assert.Equal("/data/w.db", values["Monitoring:DatabasePath"]);
    }

    [Fact]
    public void FlatName_OutranksAppsettings()
    {
        var config = Build(Env(("DOCS_ROOT_PATH", "repo/content")), ("Docs:RootPath", "content"));

        Assert.Equal("repo/content", config["Docs:RootPath"]);
    }

    [Fact]
    public void DoubleUnderscoreEnvVar_OutranksFlatName()
    {
        var name = "Docs__Themes__Name";
        Environment.SetEnvironmentVariable(name, "ocean");
        try
        {
            var config = Build(Env(("DOCS_THEME", "forest")));
            Assert.Equal("ocean", config["Docs:Themes:Name"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Theory]
    [InlineData("1", "true")]
    [InlineData("0", "false")]
    [InlineData("true", "true")]
    public void BoolFlag_AcceptsOneAndZero(string raw, string expected)
    {
        var values = EnvironmentAliases.Resolve(Env(("GIT_ENABLED", raw)));

        Assert.Equal(expected, values["Git:Enabled"]);
    }

    [Fact]
    public void ProxyTrusted_SplitsCommaList()
    {
        var config = Build(Env(("PROXY_TRUSTED", "10.0.0.0/8, 172.18.0.5")));

        Assert.Equal(["10.0.0.0/8", "172.18.0.5"], config.GetSection("Proxy").Get<ProxyOptions>()!.Trusted);
    }

    [Fact]
    public void EveryBoundOption_HasAnAlias()
    {
        var keys = EnvironmentAliases.Aliases.Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sections = new (string Section, Type Type)[]
        {
            ("Docs", typeof(DocsOptions)), ("Git", typeof(GitSyncOptions)),
            ("Proxy", typeof(ProxyOptions)), ("Altcha", typeof(AltchaOptions)),
            ("Monitoring", typeof(MonitoringOptions)),
        };

        var missing = sections
            .SelectMany(s => s.Type.GetProperties().Select(p => $"{s.Section}:{p.Name}"))
            .Where(k => !keys.Contains(k))
            .ToList();

        Assert.Empty(missing);
    }
}
