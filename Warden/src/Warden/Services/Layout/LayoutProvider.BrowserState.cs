using Warden.Models;

namespace Warden.Services.Layout;

public static partial class LayoutProvider
{
    internal static string GetThemeAttribute(ThemeMode mode) => mode switch
    {
        ThemeMode.Dark => " data-theme=\"dark\"",
        ThemeMode.Light => " data-theme=\"light\"",
        _ => "",
    };

    internal static string GetBrowserStateHead(string basePath, ThemeMode mode, string? nonce)
    {
        var colorScheme = mode switch
        {
            ThemeMode.Dark => "dark",
            ThemeMode.Light => "light",
            _ => "light dark",
        };

        var nonceAttr = nonce is { Length: > 0 } ? $" nonce=\"{nonce}\"" : "";
        return $$"""
    <meta name="color-scheme" content="{{colorScheme}}">
    <script{{nonceAttr}} data-base-path="{{HtmlEncode(basePath)}}">
    (function() {
        // Web Storage already separates schemes, hosts and ports. The base path separates mounts.
        const prefix = 'warden:v1:' + encodeURIComponent(document.currentScript.dataset.basePath) + ':';
        const root = document.documentElement;
        const scheme = document.querySelector('meta[name="color-scheme"]');
        const preferences = getStorage();
        const pending = new Map();

        function getStorage() {
            try { return window.localStorage; } catch { return null; }
        }
        function read(name) {
            if (pending.has(name)) return pending.get(name);
            try { return preferences?.getItem(prefix + name) ?? null; } catch { return null; }
        }
        function write(name, value) {
            pending.set(name, value);
            if (!preferences) return;
            try {
                if (value === null) preferences.removeItem(prefix + name);
                else preferences.setItem(prefix + name, value);
                pending.delete(name);
            } catch { /* Keep the choice in memory if storage is unavailable. */ }
        }

        let resolvedTheme = scheme.content;
        window.wardenState = { read, write, isDark: () => resolvedTheme === 'dark' };
        if (resolvedTheme !== 'light dark') return;

        const systemDark = window.matchMedia('(prefers-color-scheme: dark)');
        const systemTheme = () => systemDark.matches ? 'dark' : 'light';
        let toggle;
        let transitionFrame;

        function applyTheme() {
            const stored = read('theme');
            const override = stored === 'light' || stored === 'dark' ? stored : null;
            const next = override ?? systemTheme();
            const changed = resolvedTheme !== next;
            if (changed && document.body) {
                root.classList.add('no-theme-transition');
                cancelAnimationFrame(transitionFrame);
                transitionFrame = requestAnimationFrame(() => {
                    transitionFrame = requestAnimationFrame(() => root.classList.remove('no-theme-transition'));
                });
            }
            if (override) root.dataset.theme = override;
            else delete root.dataset.theme;
            scheme.content = override ?? 'light dark';
            resolvedTheme = next;
            toggle?.setAttribute('aria-checked', String(next === 'dark'));
            if (changed && document.body) document.dispatchEvent(new Event('warden-theme-change'));
        }

        applyTheme();
        document.addEventListener('DOMContentLoaded', () => {
            toggle = document.getElementById('theme-toggle');
            if (!toggle) return;
            toggle.setAttribute('aria-checked', String(resolvedTheme === 'dark'));
            toggle.addEventListener('click', () => {
                const next = resolvedTheme === 'dark' ? 'light' : 'dark';
                write('theme', next === systemTheme() ? null : next);
                applyTheme();
            });
        });
        systemDark.addEventListener('change', applyTheme);
        window.addEventListener('storage', event => {
            if (event.storageArea === preferences && (event.key === prefix + 'theme' || event.key === null)) applyTheme();
        });
        window.addEventListener('pageshow', event => {
            if (event.persisted) applyTheme();
        });
    })();
    </script>
    """;
    }
}
