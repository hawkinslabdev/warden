using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;

namespace Warden.Configuration;

/// <summary>
/// Plain SCREAMING_SNAKE_CASE env var names (<c>GIT_URL</c>, <c>DOCS_PAGE_SIZE</c>, ...) for the
/// settings, so nobody has to learn the double-underscore form. The <c>Section__Key</c> form still
/// works and wins when both are set.
/// </summary>
public static class EnvironmentAliases
{
    public static readonly IReadOnlyList<(string Name, string Key)> Aliases =
    [
        ("DOCS_ROOT_PATH", "Docs:RootPath"),
        ("DOCS_ENABLE_HOT_RELOAD", "Docs:EnableHotReload"),
        ("DOCS_DEFAULT_PAGE", "Docs:DefaultPage"),
        ("DOCS_BASE_PATH", "Docs:BasePath"),
        ("PUBLIC_BASE_URL", "Docs:PublicBaseUrl"),
        ("DOCS_CONTENT_SECURITY_POLICY", "Docs:ContentSecurityPolicy"),
        ("DOCS_THEME", "Docs:Themes:Name"),
        ("GIT_ENABLED", "Git:Enabled"),
        ("GIT_URL", "Git:Url"),
        ("GIT_USERNAME", "Git:Username"),
        ("GIT_PASSWORD", "Git:Password"),
        ("GIT_ROOT", "Git:Root"),
        ("GIT_CRON", "Git:Cron"),
        ("PROXY_TRUSTED", "Proxy:Trusted"),
        ("PROXY_TRUST_ANY", "Proxy:TrustAny"),
        ("ALTCHA_ENABLED", "Altcha:Enabled"),
        ("ALTCHA_SESSION_HOURS", "Altcha:SessionHours"),
        ("ALLOWED_HOSTS", "AllowedHosts"),
        ("DATABASE_PATH", "Monitoring:DatabasePath"),
    ];

    private static readonly HashSet<string> BoolKeys =
        new(["Docs:EnableHotReload", "Git:Enabled", "Proxy:TrustAny", "Altcha:Enabled"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Adds the alias values just below the environment variables source, so they outrank appsettings
    /// but a <c>Section__Key</c> env var still wins.
    /// </summary>
    public static void AddEnvironmentAliases(this IConfigurationBuilder builder, Func<string, string?> getEnvironmentVariable)
    {
        var source = new MemoryConfigurationSource { InitialData = Resolve(getEnvironmentVariable) };
        var sources = builder.Sources;
        var index = -1;
        for (var i = 0; i < sources.Count; i++)
            if (sources[i] is EnvironmentVariablesConfigurationSource { Prefix: null or "" })
                index = i;

        if (index < 0)
            sources.Add(source);
        else
            sources.Insert(index, source);
    }

    /// <summary>Maps each alias that is set onto its config key.</summary>
    public static Dictionary<string, string?> Resolve(Func<string, string?> getEnvironmentVariable)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, key) in Aliases)
        {
            var value = getEnvironmentVariable(name);
            if (value is null)
                continue;

            if (key == "Proxy:Trusted")
            {
                // An array in config; the flat name takes a comma-separated list.
                var entries = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                for (var i = 0; i < entries.Length; i++)
                    values[$"{key}:{i}"] = entries[i];
                continue;
            }

            // The binder only accepts true/false; 1/0 is what people type in a .env file.
            values[key] = BoolKeys.Contains(key) ? value.Trim() switch { "1" => "true", "0" => "false", var v => v } : value;
        }
        return values;
    }
}
