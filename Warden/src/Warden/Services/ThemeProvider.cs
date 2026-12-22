using Warden.Models;
using Warden.Services.Layout;

namespace Warden.Services;

public static class ThemeProvider
{
    public static string BuildThemeCss(ThemeOptions? theme, string? nonce = null)
    {
        if (theme is null)
            return string.Empty;

        var vars = new List<string>();

        AddVar(vars, "--primary-color", theme.PrimaryColor);
        AddVar(vars, "--accent", theme.PrimaryColor);
        AddVar(vars, "--bg-color", theme.BgColor);
        AddVar(vars, "--sidebar-bg", theme.SidebarBg);
        AddVar(vars, "--text-color", theme.TextColor);
        AddVar(vars, "--text-muted", theme.TextMuted);
        AddVar(vars, "--border", theme.BorderColor);
        AddVar(vars, "--code-bg", theme.CodeBg);
        AddVar(vars, "--accent-light", theme.AccentLight);
        AddVar(vars, "--font-sans", theme.FontSans);
        AddVar(vars, "--font-mono", theme.FontMono);

        var darkVars = new List<string>();
        if (ResolveMode(theme) != ThemeMode.Light)
        {
            AddVar(darkVars, "--primary-color", theme.PrimaryColorDark);
            AddVar(darkVars, "--accent", theme.PrimaryColorDark);
            AddVar(darkVars, "--accent-light", theme.AccentLightDark);
        }

        if (vars.Count == 0 && darkVars.Count == 0)
            return string.Empty;

        var nonceAttr = nonce is { Length: > 0 } ? $" nonce=\"{nonce}\"" : string.Empty;
        var blocks = "";
        // Plain :root loses to dark blocks.
        if (vars.Count > 0)
            blocks += ":root {\n" + string.Join("\n", vars) + "\n}\n";
        // Same selectors, emitted later, so these win.
        if (darkVars.Count > 0)
        {
            var dark = string.Join("\n", darkVars);
            blocks += "@media (prefers-color-scheme: dark) {\n:root:not([data-theme=\"light\"]) {\n" + dark + "\n}\n}\n" +
                      ":root[data-theme=\"dark\"] {\n" + dark + "\n}\n";
        }

        return $"<style{nonceAttr}>\n{blocks}</style>";
    }

    public static string BuildCustomCssLink(ThemeOptions? theme, string themeDir, string basePath = "")
    {
        var url = theme?.CustomCssUrl is { Length: > 0 } configured
            ? LayoutProvider.ResolveAssetUrl(configured, basePath)
            : (File.Exists(Path.Combine(themeDir, "custom.css")) ? $"{basePath}/theme/custom.css" : null);
        return url is { Length: > 0 }
            ? $"<link rel=\"stylesheet\" href=\"{LayoutProvider.HtmlEncode(url)}\">"
            : string.Empty;
    }

    public static string BuildCustomJsScript(ThemeOptions? theme, string themeDir, string basePath = "")
    {
        var url = theme?.CustomJsUrl is { Length: > 0 } configured
            ? LayoutProvider.ResolveAssetUrl(configured, basePath)
            : (File.Exists(Path.Combine(themeDir, "custom.js")) ? $"{basePath}/theme/custom.js" : null);
        return url is { Length: > 0 }
            ? $"<script defer src=\"{LayoutProvider.HtmlEncode(url)}\"></script>"
            : string.Empty;
    }

    public static string GetBrandText(ThemeOptions? theme)
    {
        if (theme?.BrandText is { Length: > 0 } brand)
            return System.Net.WebUtility.HtmlEncode(brand);
        return "Warden";
    }

    public static ThemeMode ResolveMode(ThemeOptions? theme) =>
        theme?.Mode?.Trim().ToLowerInvariant() switch
        {
            "dark" => ThemeMode.Dark,
            "light" => ThemeMode.Light,
            "auto" => ThemeMode.Auto,
            _ => (theme?.DarkMode ?? true) ? ThemeMode.Auto : ThemeMode.Light,
        };

    public static bool ShowScrollIndicator(ThemeOptions? theme) => theme?.ShowScrollIndicator ?? true;

    private static void AddVar(List<string> vars, string name, string? value)
    {
        if (value is { Length: > 0 })
            // CSS-escaped, so a value cannot spell </style> and close the block.
            vars.Add($"    {name}: {value.Replace("<", "\\3C ")};");
    }
}
