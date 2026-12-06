namespace Warden.Services.Theming.Themes;

/// <summary>Faint violet paper, deep violet accent, matching the brand mark. Used when none is configured.</summary>
public sealed class DefaultTheme : IWardenTheme
{
    public string Name => "default";

    public string Label => "Default";

    public IReadOnlyDictionary<string, string> LightTokens { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["--bg-color"] = "#FBFAFD",
        ["--sidebar-bg"] = "#F4F2F9",
        ["--text-color"] = "#1C1A22",
        ["--text-muted"] = "#5E5A6B",
        ["--accent"] = "#5B3FB0",
        ["--accent-light"] = "#EEEAF8",
        // Alpha, not a hex literal: the hairline has to sit on paper and on tinted cards alike.
        ["--border"] = "rgba(28, 20, 48, 0.09)",
        ["--code-bg"] = "#F4F2F9",
        ["--status-ok"] = "#23754F",
        ["--status-warn"] = "#8A5300",
        ["--status-down"] = "#B4232F",
        ["--status-maint"] = "#5B3FB0"
    };

    public IReadOnlyDictionary<string, string> DarkTokens { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["--bg-color"] = "#111113",
        ["--sidebar-bg"] = "#18181B",
        ["--text-color"] = "#E8E8EA",
        ["--text-muted"] = "#A1A1A8",
        ["--accent"] = "#B39DF5",
        ["--accent-light"] = "#221C33",
        ["--border"] = "rgba(255, 255, 255, 0.10)",
        ["--code-bg"] = "#18181B",
        ["--status-ok"] = "#5CC29A",
        ["--status-warn"] = "#E0B34A",
        ["--status-down"] = "#F2796B",
        ["--status-maint"] = "#B39DF5"
    };

    /// <summary>Empty: the base stylesheet is this theme.</summary>
    public string ComponentCss => string.Empty;
}
