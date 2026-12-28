namespace Warden.Services.Layout;

public static partial class LayoutProvider
{
    private static GeneratedAsset? _jsAsset;

    private static string GetScriptsTag(bool enableLiveReload, long buildVersion, string basePath)
    {
        var asset = GetScriptsAsset(enableLiveReload, buildVersion, basePath);
        return $"<script defer src=\"{basePath}/warden.js?v={asset.Version}\"></script>";
    }

    internal static GeneratedAsset GetScriptsAsset(bool enableLiveReload, long buildVersion, string basePath) =>
        GetOrBuildAsset(ref _jsAsset, $"{enableLiveReload} {buildVersion} {basePath}",
            () => BuildScriptsBody(enableLiveReload, buildVersion, basePath));

    private static string BuildScriptsBody(bool enableLiveReload, long buildVersion, string basePath)
    {
        return MinifyJs($@"
        document.addEventListener('DOMContentLoaded', function() {{
            function wardenCopy(text) {{
                return Promise.resolve().then(function() {{ return navigator.clipboard.writeText(text); }});
            }}
            var scrollIndicator = document.getElementById('scroll-indicator');

            if ({(enableLiveReload ? "true" : "false")}) {{
                var currentBuildVersion = {buildVersion};
                setInterval(function() {{
                    fetch('{basePath}/api/build-version')
                        .then(function(r) {{ return r.json(); }})
                        .then(function(data) {{
                            if (data.version !== currentBuildVersion) {{
                                location.reload();
                            }}
                        }})
                        ['catch'](function() {{}});
                }}, 5000);
            }}

            var mobileNav = window.matchMedia('(max-width: 620px)');
            function onMediaChange(mq, fn) {{
                if (mq.addEventListener) mq.addEventListener('change', fn);
                else if (mq.addListener) mq.addListener(fn);
            }}
            var siteNav = document.querySelector('.site-nav');
            var siteNavWrap = document.querySelector('.site-nav-wrap');
            var topbar = document.querySelector('.topbar');
            function expandTopbar() {{
                if (topbar) topbar.classList.remove('topbar-condensed');
            }}
            function navScrollMax() {{
                return siteNav ? siteNav.scrollWidth - siteNav.clientWidth : 0;
            }}
            function navIsScrollable() {{
                return navScrollMax() > 2;
            }}
            function updateNavScrollHints() {{
                if (!siteNav || !siteNavWrap) return;
                var max = navScrollMax();
                var scrollable = max > 2;
                siteNavWrap.classList.toggle('can-scroll-left', scrollable && siteNav.scrollLeft > 2);
                siteNavWrap.classList.toggle('can-scroll-right', scrollable && siteNav.scrollLeft < max - 2);
            }}
            if (siteNav && siteNavWrap) {{
                var navHintQueued = false;
                siteNav.addEventListener('scroll', function() {{
                    if (navHintQueued) return;
                    navHintQueued = true;
                    requestAnimationFrame(function() {{
                        navHintQueued = false;
                        updateNavScrollHints();
                    }});
                }}, {{ passive: true }});
                window.addEventListener('resize', updateNavScrollHints);
                if (window.ResizeObserver) new ResizeObserver(updateNavScrollHints).observe(siteNav);
                updateNavScrollHints();

                var currentNavItem = siteNav.querySelector('.here, .top-nav-link.active');
                if (currentNavItem && navIsScrollable()) {{
                    var target = currentNavItem.closest('.top-nav-item') || currentNavItem;
                    siteNav.scrollLeft = Math.max(0, target.offsetLeft - (siteNav.clientWidth - target.offsetWidth) / 2);
                    updateNavScrollHints();
                }}
            }}

            var navDropdowns = Array.prototype.slice.call(document.querySelectorAll('.site-nav .top-nav-item.has-dropdown'));
            navDropdowns.forEach(function(item) {{
                // Cache it now: once the menu is portaled out, item.querySelector no longer finds it.
                item.navMenu = item.querySelector('.top-nav-dropdown-menu');
                item.navButton = item.querySelector('.top-nav-link');
            }});
            function anyNavDropdownOpen() {{
                for (var i = 0; i < navDropdowns.length; i++) {{
                    if (navDropdowns[i].classList.contains('open')) return true;
                }}
                return false;
            }}
            function navEventInsideDropdown(item, target) {{
                return item.contains(target) || (item.navMenu && item.navMenu.contains(target));
            }}
            function resetNavDropdownPosition(menu) {{
                if (!menu) return;
                menu.style.position = '';
                menu.style.top = '';
                menu.style.left = '';
                menu.style.right = '';
                menu.style.transform = '';
            }}
            // iOS WebKit clips position:fixed descendants of the nav strip's scroller, so an open menu must move to <body>.
            function portalNavMenu(item) {{
                var menu = item.navMenu;
                if (!menu || menu.parentNode === document.body) return;
                menu.classList.add('top-nav-portal');
                document.body.appendChild(menu);
            }}
            function restoreNavMenu(item) {{
                var menu = item.navMenu;
                if (!menu || menu.parentNode === item) return;
                menu.classList.remove('top-nav-portal');
                resetNavDropdownPosition(menu);
                item.appendChild(menu);
            }}
            function positionNavDropdown(item) {{
                var menu = item.navMenu;
                if (!menu) return;
                if (!mobileNav.matches) {{
                    resetNavDropdownPosition(menu);
                    return;
                }}
                menu.style.position = 'fixed';
                menu.style.right = 'auto';
                menu.style.transform = 'none';
                var rect = item.getBoundingClientRect();
                var vw = document.documentElement.clientWidth || window.innerWidth;
                var vh = document.documentElement.clientHeight || window.innerHeight;
                var left = Math.min(Math.max(8, rect.left), Math.max(8, vw - menu.offsetWidth - 8));
                var top = rect.bottom + 6;
                // Portaled to <body>, so viewport coordinates apply directly with no offset parent.
                menu.style.left = left + 'px';
                menu.style.top = top + 'px';
                menu.style.maxHeight = Math.max(120, vh - top - 8) + 'px';
            }}
            function repositionOpenNavDropdowns() {{
                for (var i = 0; i < navDropdowns.length; i++) {{
                    if (navDropdowns[i].classList.contains('open')) positionNavDropdown(navDropdowns[i]);
                }}
            }}
            function closeNavDropdown(item) {{
                item.classList.remove('open');
                if (item.navButton) item.navButton.setAttribute('aria-expanded', 'false');
                if (item.navMenu) item.navMenu.style.maxHeight = '';
                restoreNavMenu(item);
            }}
            function closeAllNavDropdowns() {{
                navDropdowns.forEach(closeNavDropdown);
            }}
            function openNavDropdown(item, btn) {{
                closeAllNavDropdowns();
                // The trigger only exists while the bar is expanded, so never open into a collapsing bar.
                expandTopbar();
                if (mobileNav.matches && siteNav) {{
                    // Nudge a half-scrolled trigger fully into view so the pinned menu lines up under it.
                    var navRect = siteNav.getBoundingClientRect();
                    var itemRect = item.getBoundingClientRect();
                    if (itemRect.left < navRect.left + 8) siteNav.scrollLeft -= (navRect.left + 8 - itemRect.left);
                    else if (itemRect.right > navRect.right - 8) siteNav.scrollLeft += (itemRect.right - (navRect.right - 8));
                    portalNavMenu(item);
                }}
                item.classList.add('open');
                btn.setAttribute('aria-expanded', 'true');
                positionNavDropdown(item);
            }}
            navDropdowns.forEach(function(item) {{
                var btn = item.navButton;
                if (!btn) return;
                btn.setAttribute('aria-expanded', item.classList.contains('open') ? 'true' : 'false');
                btn.addEventListener('click', function(e) {{
                    e.preventDefault();
                    e.stopPropagation();
                    if (item.classList.contains('open')) closeAllNavDropdowns();
                    else openNavDropdown(item, btn);
                }});
            }});
            if (navDropdowns.length && window.matchMedia('(hover: hover) and (pointer: fine)').matches) {{
                // CSS opens these on hover; mirror it in aria without letting it desync from .open.
                navDropdowns.forEach(function(item) {{
                    var btn = item.querySelector('.top-nav-link');
                    if (!btn) return;
                    function sync(expanded) {{
                        if (!expanded && item.classList.contains('open')) return;
                        btn.setAttribute('aria-expanded', expanded ? 'true' : 'false');
                    }}
                    item.addEventListener('mouseenter', function() {{ sync(true); }});
                    item.addEventListener('mouseleave', function() {{ sync(false); }});
                    item.addEventListener('focusin', function() {{ sync(true); }});
                    item.addEventListener('focusout', function() {{
                        setTimeout(function() {{
                            if (!item.matches(':focus-within')) sync(false);
                        }}, 0);
                    }});
                }});
            }}
            if (navDropdowns.length) {{
                var navDropdownTicking = false;
                function queueNavDropdownReposition() {{
                    if (navDropdownTicking || !anyNavDropdownOpen()) return;
                    navDropdownTicking = true;
                    requestAnimationFrame(function() {{
                        navDropdownTicking = false;
                        repositionOpenNavDropdowns();
                    }});
                }}
                if (siteNav) siteNav.addEventListener('scroll', queueNavDropdownReposition, {{ passive: true }});
                // The menu is viewport-anchored, so anything that moves the topbar restages it.
                window.addEventListener('scroll', queueNavDropdownReposition, {{ passive: true }});
                window.addEventListener('resize', queueNavDropdownReposition);
                window.addEventListener('orientationchange', closeAllNavDropdowns);
                if (window.visualViewport) {{
                    window.visualViewport.addEventListener('resize', queueNavDropdownReposition);
                    window.visualViewport.addEventListener('scroll', queueNavDropdownReposition);
                }}
                onMediaChange(mobileNav, function() {{
                    expandTopbar();
                    navDropdowns.forEach(function(item) {{
                        closeNavDropdown(item);
                        resetNavDropdownPosition(item.querySelector('.top-nav-dropdown-menu'));
                    }});
                }});
            }}

            if (topbar) {{
                var lastScrollY = window.pageYOffset || 0;
                var lastViewportHeight = window.innerHeight;
                var topbarTicking = false;
                var revealAbove = 120;
                var condenseThreshold = 24;
                var revealThreshold = 2;
                var bottomDeadzone = 24;

                function condenseTopbar() {{
                    if (topbar.classList.contains('topbar-condensed')) return;
                    if (anyNavDropdownOpen()) return;
                    topbar.classList.add('topbar-condensed');
                }}
                function updateTopbar() {{
                    var raw = window.pageYOffset || 0;
                    var maxY = Math.max(0, document.documentElement.scrollHeight - window.innerHeight);
                    var y = Math.min(Math.max(raw, 0), maxY);
                    // A sliding mobile URL bar shifts scroll with no gesture behind it; resync instead of reading a swipe.
                    if (window.innerHeight !== lastViewportHeight) {{
                        lastViewportHeight = window.innerHeight;
                        lastScrollY = y;
                        return;
                    }}
                    if (raw < 0 || raw > maxY) {{
                        lastScrollY = y;
                        return;
                    }}
                    if (!mobileNav.matches || y <= revealAbove) {{
                        expandTopbar();
                        lastScrollY = y;
                        return;
                    }}
                    if (anyNavDropdownOpen()) {{
                        lastScrollY = y;
                        return;
                    }}
                    var delta = y - lastScrollY;
                    // Reveal eagerly, hide reluctantly: a nav that is missing costs more than one that lingers.
                    if (delta <= -revealThreshold) {{
                        expandTopbar();
                        lastScrollY = y;
                        return;
                    }}
                    if (maxY - y < bottomDeadzone) return;
                    if (delta < condenseThreshold) return;
                    condenseTopbar();
                    lastScrollY = y;
                }}

                window.addEventListener('scroll', function() {{
                    if (topbarTicking) return;
                    topbarTicking = true;
                    requestAnimationFrame(function() {{
                        topbarTicking = false;
                        updateTopbar();
                    }});
                }}, {{ passive: true }});
                topbar.addEventListener('focusin', expandTopbar);
                // Reaching for the bar is a request for the nav, whether or not the nav is on screen yet.
                topbar.addEventListener('pointerdown', expandTopbar);
                window.addEventListener('pageshow', function() {{
                    closeAllNavDropdowns();
                    expandTopbar();
                    lastViewportHeight = window.innerHeight;
                    lastScrollY = window.pageYOffset || 0;
                }});
                onMediaChange(mobileNav, function() {{
                    lastViewportHeight = window.innerHeight;
                    lastScrollY = window.pageYOffset || 0;
                }});
            }}
            if (navDropdowns.length) {{
                function closeNavDropdownsOutside(e) {{
                    navDropdowns.forEach(function(item) {{
                        if (item.classList.contains('open') && !navEventInsideDropdown(item, e.target)) closeNavDropdown(item);
                    }});
                }}
                // Touch taps on non-interactive elements do not reliably produce a click, so watch both.
                document.addEventListener('pointerdown', closeNavDropdownsOutside);
                document.addEventListener('click', closeNavDropdownsOutside);
                document.addEventListener('keydown', function(e) {{
                    if (e.key === 'Escape') closeAllNavDropdowns();
                }});
            }}

            var topbarEl = document.querySelector('.topbar');
            if (topbarEl) {{
                var syncTopbarHeight = function() {{
                    document.documentElement.style.setProperty('--topbar-height', topbarEl.offsetHeight + 'px');
                }};
                syncTopbarHeight();
                window.addEventListener('resize', syncTopbarHeight);
                if (window.ResizeObserver) new ResizeObserver(syncTopbarHeight).observe(topbarEl);
            }}

            if (scrollIndicator && !CSS.supports('animation-timeline', 'scroll()')) {{
                window.addEventListener('scroll', function() {{
                    var height = document.documentElement.scrollHeight - document.documentElement.clientHeight;
                    scrollIndicator.style.transform = 'scaleX(' + (height > 0 ? window.scrollY / height : 0) + ')';
                }}, {{ passive: true }});
            }}

            // Wrap wide tables in scroll container; overflow-x:auto on table itself doesn't reliably contain it.
            var tables = document.querySelectorAll('.content table');
            tables.forEach(function(table) {{
                var wrapper = document.createElement('div');
                wrapper.className = 'table-wrapper';
                table.parentNode.insertBefore(wrapper, table);
                wrapper.appendChild(table);
            }});


            var codeBlocks = document.querySelectorAll('.content pre');
            codeBlocks.forEach(function(pre) {{
                var wrapper = document.createElement('div');
                wrapper.className = 'code-block-wrapper';
                pre.parentNode.insertBefore(wrapper, pre);
                wrapper.appendChild(pre);

                var buttons = document.createElement('div');
                buttons.className = 'code-block-buttons';

                var copyStatus = document.createElement('span');
                copyStatus.className = 'sr-only';
                copyStatus.setAttribute('role', 'status');
                wrapper.appendChild(copyStatus);
                function announceCopy(message) {{
                    copyStatus.textContent = '';
                    setTimeout(function() {{ copyStatus.textContent = message; }}, 50);
                    setTimeout(function() {{ copyStatus.textContent = ''; }}, 2000);
                }}

                var iconCopy = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><rect width=""14"" height=""14"" x=""8"" y=""8"" rx=""2"" ry=""2""/><path d=""M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2""/></svg>';
                var iconCheck = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2.5"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><path d=""M20 6 9 17l-5-5""/></svg>';
                var iconX = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><path d=""M18 6 6 18""/><path d=""m6 6 12 12""/></svg>';
                var iconDownload = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><path d=""M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4""/><polyline points=""7 10 12 15 17 10""/><line x1=""12"" x2=""12"" y1=""3"" y2=""15""/></svg>';
                var iconSpin = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" class=""spin"" aria-hidden=""true""><path d=""M21 12a9 9 0 1 1-6.219-8.56""/></svg>';

                // Diff-removed lines are rendered for reading, but must not land in the clipboard or the file.
                function codeText() {{
                    var lines = pre.querySelectorAll('code .line');
                    if (!lines.length) {{
                        var code = pre.querySelector('code');
                        return code ? code.textContent : pre.textContent;
                    }}
                    var kept = [];
                    lines.forEach(function(line) {{
                        if (!line.classList.contains('remove')) kept.push(line.textContent);
                    }});
                    return kept.join('\n');
                }}

                function flash(btn, base, icon, cls) {{
                    btn.innerHTML = icon;
                    btn.classList.add(cls);
                    setTimeout(function() {{
                        btn.innerHTML = base;
                        btn.classList.remove(cls);
                    }}, 2000);
                }}
                var iconResult = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><path d=""M2 12s3.6-7 10-7 10 7 10 7-3.6 7-10 7-10-7-10-7z""/><circle cx=""12"" cy=""12"" r=""3""/></svg>';
                var iconDiff = '<svg xmlns=""http://www.w3.org/2000/svg"" width=""17"" height=""17"" viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><path d=""M12 3v6M9 6h6""/><path d=""M9 18h6""/><path d=""M4 12h16""/></svg>';

                var diffBlock = pre.closest('[class^=""language-""]');
                if (diffBlock && pre.querySelector('.line.diff.remove')) {{
                    var resultBtn = document.createElement('button');
                    resultBtn.innerHTML = iconResult;
                    resultBtn.setAttribute('aria-pressed', 'false');
                    resultBtn.setAttribute('aria-label', 'Show result');
                    resultBtn.setAttribute('title', 'Show result');
                    resultBtn.addEventListener('click', function() {{
                        var showing = diffBlock.classList.toggle('show-result');
                        resultBtn.innerHTML = showing ? iconDiff : iconResult;
                        resultBtn.setAttribute('aria-pressed', showing ? 'true' : 'false');
                        resultBtn.setAttribute('aria-label', showing ? 'Show diff' : 'Show result');
                        resultBtn.setAttribute('title', showing ? 'Show diff' : 'Show result');
                    }});
                    buttons.appendChild(resultBtn);
                }}

                var copyBtn = document.createElement('button');
                copyBtn.innerHTML = iconCopy;
                copyBtn.setAttribute('aria-label', 'Copy code');
                copyBtn.setAttribute('title', 'Copy code');
                copyBtn.addEventListener('click', function() {{
                    wardenCopy(codeText()).then(function() {{
                        flash(copyBtn, iconCopy, iconCheck, 'copied');
                        announceCopy('Copied!');
                    }})['catch'](function() {{
                        flash(copyBtn, iconCopy, iconX, 'failed');
                        announceCopy('Copy failed');
                    }});
                }});
                buttons.appendChild(copyBtn);

                var downloadBtn = document.createElement('button');
                downloadBtn.innerHTML = iconDownload;
                downloadBtn.setAttribute('aria-label', 'Download code');
                downloadBtn.setAttribute('title', 'Download code');
                downloadBtn.addEventListener('click', function() {{
                    if (downloadBtn.disabled) return;
                    downloadBtn.disabled = true;
                    downloadBtn.innerHTML = iconSpin;
                    // Blob build is synchronous; yield once so the spinner paints before it runs.
                    setTimeout(function() {{
                        var url = URL.createObjectURL(new Blob([codeText()], {{ type: 'text/plain' }}));
                        var a = document.createElement('a');
                        a.href = url;
                        var langBlock = pre.closest('[class^=""language-""]');
                        a.download = (langBlock && langBlock.dataset.filename) || 'code.txt';
                        document.body.appendChild(a);
                        a.click();
                        document.body.removeChild(a);
                        URL.revokeObjectURL(url);
                        downloadBtn.disabled = false;
                        flash(downloadBtn, iconDownload, iconCheck, 'copied');
                    }}, 0);
                }});
                buttons.appendChild(downloadBtn);

                wrapper.appendChild(buttons);
            }});

            var codeGroups = document.querySelectorAll('.warden-code-group');
            codeGroups.forEach(function(group) {{
                var inputs = group.querySelectorAll('.tabs input');
                var labels = group.querySelectorAll('.tabs label');
                var blocks = group.querySelectorAll('.blocks > [class^=""language-""]');
                inputs.forEach(function(input, index) {{
                    input.addEventListener('change', function() {{
                        blocks.forEach(function(block, blockIndex) {{
                            block.classList.toggle('active', blockIndex === index);
                        }});
                        labels.forEach(function(label, labelIndex) {{
                            label.classList.toggle('active-tab', labelIndex === index);
                        }});
                    }});
                    if (input.checked) labels[index] && labels[index].classList.add('active-tab');
                }});
            }});

            // Mermaid ignores CSS variables, so the active theme tokens are passed in when rendering.
            var mermaidBlocks = document.querySelectorAll('.mermaid');
            if (mermaidBlocks.length && window.mermaid) {{
                var sources = Array.from(mermaidBlocks, function(block) {{ return block.textContent; }});
                var renderId = 0;
                var renders = Promise.resolve();
                function renderMermaid() {{
                    var rootStyle = getComputedStyle(document.documentElement);
                    function themeToken(name) {{ return rootStyle.getPropertyValue(name).trim(); }}
                    window.mermaid.initialize({{
                        startOnLoad: false,
                        theme: 'base',
                        themeVariables: {{
                            darkMode: window.wardenState?.isDark() ?? (rootStyle.colorScheme === 'dark'),
                            fontFamily: themeToken('--font-sans'),
                            background: themeToken('--bg-color'),
                            primaryColor: themeToken('--accent-light'),
                            primaryTextColor: themeToken('--text-color'),
                            primaryBorderColor: themeToken('--accent'),
                            secondaryColor: themeToken('--code-bg'),
                            tertiaryColor: themeToken('--sidebar-bg'),
                            mainBkg: themeToken('--accent-light'),
                            nodeBorder: themeToken('--accent'),
                            clusterBkg: themeToken('--sidebar-bg'),
                            clusterBorder: themeToken('--border'),
                            lineColor: themeToken('--text-muted'),
                            textColor: themeToken('--text-color'),
                            titleColor: themeToken('--text-color'),
                            edgeLabelBackground: themeToken('--bg-color'),
                            noteBkgColor: themeToken('--code-bg'),
                            noteTextColor: themeToken('--text-color'),
                            noteBorderColor: themeToken('--border'),
                            // Alert hues, not accent tints: slices derived from one accent are indistinguishable.
                            pie1: themeToken('--accent'),
                            pie2: themeToken('--alert-note'),
                            pie3: themeToken('--alert-tip'),
                            pie4: themeToken('--alert-warning'),
                            pie5: themeToken('--alert-important'),
                            pie6: themeToken('--alert-caution'),
                            pieStrokeColor: themeToken('--bg-color'),
                            pieOuterStrokeColor: themeToken('--border'),
                            pieSectionTextColor: themeToken('--bg-color'),
                            pieTitleTextColor: themeToken('--text-color'),
                            pieLegendTextColor: themeToken('--text-color')
                        }}
                    }});
                    return Promise.all(Array.from(mermaidBlocks, function(block, index) {{
                        var id = 'warden-mermaid-' + renderId++;
                        return window.mermaid.render(id, sources[index]).then(function(result) {{
                            block.innerHTML = result.svg;
                            block.setAttribute('data-processed', 'true');
                            if (result.bindFunctions) result.bindFunctions(block);
                        }})['catch'](function() {{
                            document.getElementById('d' + id)?.remove();
                        }});
                    }}));
                }}
                function queueMermaidRender() {{
                    renders = renders.then(renderMermaid);
                }}
                queueMermaidRender();
                document.addEventListener('warden-theme-change', queueMermaidRender);
            }}

            // Self-hosted Leaflet maps. Tiles from OpenStreetMap; popups built via textContent (no HTML injection).
            var mapEls = document.querySelectorAll('.warden-map');
            if (mapEls.length && window.L) {{
                var iconBase = '{basePath}/css/images/';
                var mapIcon = window.L.icon({{
                    iconUrl: iconBase + 'marker-icon.png',
                    iconRetinaUrl: iconBase + 'marker-icon-2x.png',
                    shadowUrl: iconBase + 'marker-shadow.png',
                    iconSize: [25, 41], iconAnchor: [12, 41], popupAnchor: [1, -34], shadowSize: [41, 41]
                }});
                mapEls.forEach(function(el) {{
                    if (el.dataset.rendered) return;
                    el.dataset.rendered = '1';
                    var pins;
                    try {{ pins = JSON.parse(el.dataset.pins || '[]'); }} catch (e) {{ pins = []; }}
                    var map = window.L.map(el, {{ scrollWheelZoom: false }});
                    window.L.tileLayer('https://tile.openstreetmap.org/{{z}}/{{x}}/{{y}}.png', {{
                        maxZoom: 19,
                        attribution: '&copy; <a href=""https://www.openstreetmap.org/copyright"">OpenStreetMap</a> contributors'
                    }}).addTo(map);
                    var markers = [];
                    pins.forEach(function(p) {{
                        if (typeof p.lat !== 'number' || typeof p.lng !== 'number') return;
                        var m = window.L.marker([p.lat, p.lng], {{ icon: mapIcon }}).addTo(map);
                        var box = document.createElement('div');
                        box.className = 'map-popup';
                        function row(node) {{ var d = document.createElement('div'); d.appendChild(node); box.appendChild(d); }}
                        if (p.name) {{ var h = document.createElement('strong'); h.textContent = p.name; row(h); }}
                        if (p.text) {{ var t = document.createElement('p'); t.textContent = p.text; box.appendChild(t); }}
                        if (p.phone) {{ var a = document.createElement('a'); a.href = 'tel:' + p.phone.replace(/\s+/g, ''); a.textContent = p.phone; row(a); }}
                        if (p.contact) {{
                            if (p.contact.indexOf('@') > -1) {{ var e = document.createElement('a'); e.href = 'mailto:' + p.contact; e.textContent = p.contact; row(e); }}
                            else {{ var c = document.createElement('span'); c.textContent = p.contact; row(c); }}
                        }}
                        if (p.url) {{ var u = document.createElement('a'); u.href = p.url; u.rel = 'noopener'; u.target = '_blank'; u.textContent = 'Website'; row(u); }}
                        m.bindPopup(box);
                        markers.push(m);
                    }});
                    var zoom = el.dataset.zoom ? parseInt(el.dataset.zoom, 10) : null;
                    if (el.dataset.center) {{
                        var c = el.dataset.center.split(',');
                        map.setView([parseFloat(c[0]), parseFloat(c[1])], zoom || 13);
                    }} else if (markers.length) {{
                        map.fitBounds(window.L.featureGroup(markers).getBounds().pad(0.2), {{ maxZoom: zoom || 15 }});
                    }} else {{
                        map.setView([0, 0], zoom || 2);
                    }}
                }});
            }}

            var pageControlsToggle = document.querySelector('.page-controls-toggle');
            var pageControlsMenu = document.querySelector('.page-controls-menu');
            if (pageControlsToggle && pageControlsMenu) {{
                function closePageControls() {{
                    pageControlsMenu.hidden = true;
                    pageControlsToggle.setAttribute('aria-expanded', 'false');
                }}
                function openPageControls() {{
                    pageControlsMenu.hidden = false;
                    pageControlsToggle.setAttribute('aria-expanded', 'true');
                    var rect = pageControlsMenu.getBoundingClientRect();
                    if (rect.left < 8) {{
                        pageControlsMenu.style.right = 'auto';
                        pageControlsMenu.style.left = '0';
                    }} else {{
                        pageControlsMenu.style.right = '';
                        pageControlsMenu.style.left = '';
                    }}
                    var first = pageControlsMenu.querySelector('.page-controls-item');
                    if (first) first.focus();
                }}
                pageControlsToggle.addEventListener('click', function(e) {{
                    e.stopPropagation();
                    if (!pageControlsMenu.hidden) {{ closePageControls(); }} else {{ openPageControls(); }}
                }});
                document.addEventListener('click', function(e) {{
                    if (!pageControlsMenu.hidden && !pageControlsMenu.contains(e.target))
                        closePageControls();
                }});
                document.addEventListener('keydown', function(e) {{
                    if (e.key === 'Escape' && !pageControlsMenu.hidden) {{ closePageControls(); pageControlsToggle.focus(); }}
                }});
                pageControlsMenu.addEventListener('keydown', function(e) {{
                    var items = Array.prototype.slice.call(pageControlsMenu.querySelectorAll('.page-controls-item'));
                    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {{
                        e.preventDefault();
                        var idx = items.indexOf(document.activeElement);
                        idx = e.key === 'ArrowDown' ? (idx + 1) % items.length : (idx - 1 + items.length) % items.length;
                        items[idx].focus();
                    }} else if (e.key === 'Enter' || e.key === ' ') {{
                        var focused = document.activeElement;
                        if (focused && pageControlsMenu.contains(focused) && !focused.href) {{
                            e.preventDefault();
                            focused.click();
                        }}
                    }}
                }});

                var copiedHtml = '<svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true"" width=""14"" height=""14""><polyline points=""20 6 9 17 4 12""/></svg>Copied!';
                var errorHtml = '<svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true"" width=""14"" height=""14""><line x1=""18"" y1=""6"" x2=""6"" y2=""18""/><line x1=""6"" y1=""6"" x2=""18"" y2=""18""/></svg>Failed';
                function showResult(btn, html) {{
                    btn.idleHtml = btn.idleHtml || btn.innerHTML;
                    btn.innerHTML = html;
                    clearTimeout(btn.idleTimer);
                    btn.idleTimer = setTimeout(function() {{ btn.innerHTML = btn.idleHtml; }}, 2000);
                }}
                function showCopied(btn) {{
                    showResult(btn, copiedHtml);
                    setTimeout(function() {{ closePageControls(); }}, 600);
                }}
                function showError(btn) {{
                    showResult(btn, errorHtml);
                }}

                pageControlsMenu.querySelectorAll('[data-copy-url]').forEach(function(btn) {{
                    btn.addEventListener('click', function() {{
                        if (btn.classList.contains('loading')) return;
                        btn.classList.add('loading');
                        fetch(btn.getAttribute('data-copy-url'))
                            .then(function(r) {{ if (!r.ok) throw new Error(); return r.text(); }})
                            .then(wardenCopy)
                            .then(function() {{ btn.classList.remove('loading'); showCopied(btn); }})
                            ['catch'](function() {{ btn.classList.remove('loading'); showError(btn); }});
                    }});
                }});

                pageControlsMenu.querySelectorAll('[data-copy-value]').forEach(function(btn) {{
                    btn.addEventListener('click', function() {{
                        var value = new URL(btn.getAttribute('data-copy-value'), window.location.href).href;
                        wardenCopy(value)
                            .then(function() {{ showCopied(btn); }})
                            ['catch'](function() {{ showError(btn); }});
                    }});
                }});
            }}

            var promoBar = document.getElementById('promo-bar');
            var promoClose = document.getElementById('promo-bar-close');
            if (promoBar && promoClose) {{
                promoClose.addEventListener('click', function() {{
                    window.wardenState?.write('promo-dismissed', promoBar.getAttribute('data-promo-id') || '1');
                    var removed = false;
                    var removeBar = function() {{ if (!removed) {{ removed = true; promoBar.remove(); }} }};
                    promoBar.addEventListener('transitionend', function(e) {{
                        if (e.propertyName === 'grid-template-rows') removeBar();
                    }});
                    setTimeout(removeBar, 400);
                    promoBar.classList.add('promo-bar-hiding');
                }});
            }}

            // tooltip is a ::after pseudo-element JS can't measure, so this renderds against the CSS `max-width: min(15rem, 60vw)` upper bound instead of real rendered width
            function positionAbbrTip(e) {{
                var abbr = e.target.closest && e.target.closest('abbr[data-tip], .status-tick[data-tip], .icon-btn[data-tip], .status-monitor-name');
                if (!abbr) return;
                var vw = document.documentElement.clientWidth || window.innerWidth;
                var rootFontPx = parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
                var half = Math.min(7.5 * rootFontPx, vw * 0.3);
                var rect = abbr.getBoundingClientRect();
                var center = rect.left + rect.width / 2;
                var shift = 0;
                if (center - half < 8) shift = 8 - (center - half);
                else if (center + half > vw - 8) shift = (vw - 8) - (center + half);
                abbr.style.setProperty('--tip-shift', shift + 'px');
            }}
            document.addEventListener('mouseover', positionAbbrTip);
            document.addEventListener('focusin', positionAbbrTip);

            if (window.matchMedia('(hover: none), (pointer: coarse)').matches) {{
                document.addEventListener('click', function(e) {{
                    var name = e.target.closest && e.target.closest('.status-monitor-name');
                    var tip = name && name.querySelector('.status-monitor-name-tip');
                    document.querySelectorAll('.status-monitor-name-tip.tip-open').forEach(function(el) {{
                        if (el !== tip) el.classList.remove('tip-open');
                    }});
                    if (tip) {{
                        tip.classList.toggle('tip-open');
                        positionAbbrTip(e);
                    }}
                }});
            }}

            // server renders a UTC fallback; this rewrites it to the viewer's own locale, in whatever
            // timezone is currently selected (device default until the timezone picker below overrides it)
            function currentTimezone() {{
                return window.wardenState?.read('timezone') || Intl.DateTimeFormat().resolvedOptions().timeZone;
            }}
            function formatLocalMoment(iso) {{
                try {{
                    return new Date(iso).toLocaleString(undefined, {{ day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit', timeZone: currentTimezone() }});
                }} catch (e) {{ return iso; }}
            }}
            function applyTimezone() {{
                document.querySelectorAll('.status-time[data-iso]').forEach(function(el) {{
                    el.textContent = formatLocalMoment(el.getAttribute('data-iso'));
                }});
            }}
            applyTimezone();

            // swaps a clicked day tick's or Clear filter's link in place instead of a full reload; falls back to a real navigation if fetch fails or JS is off
            document.addEventListener('click', function(e) {{
                var link = e.target.closest && e.target.closest('.status-tick[href], .status-filter-clear[href], .status-monitor-badge[href]');
                if (!link) return;
                var url = link.classList.contains('status-tick--active-day')
                    ? new URL('{basePath}/#status-incidents', window.location.href)
                    : new URL(link.getAttribute('href'), window.location.href);
                if (url.origin !== window.location.origin) return;
                e.preventDefault();
                loadDayFilter(url);
            }});

            // live status: re-fetch every check interval while visible
            var lastRefresh = Date.now();
            var viewRequest = 0;
            var viewSearch = window.location.search;
            async function refreshStatus() {{
                var article = document.querySelector('article.content');
                var live = article && article.querySelector('[data-refresh]');
                var sel = window.getSelection();
                if (!live || document.hidden || article.contains(document.activeElement) || (sel && !sel.isCollapsed && article.contains(sel.anchorNode))) return;
                if (Date.now() - lastRefresh < Math.max(60, parseInt(live.getAttribute('data-refresh'), 10) || 60) * 1000) return;
                lastRefresh = Date.now();
                var request = viewRequest;
                try {{
                    var response = await fetch(window.location.href, {{ headers: {{ 'X-Requested-With': 'fetch' }}, cache: 'no-store' }});
                    if (!response.ok) return;
                    var next = new DOMParser().parseFromString(await response.text(), 'text/html').querySelector('article.content');
                    // the gate page or a filtered view has no live banner
                    if (request !== viewRequest || !next || !next.querySelector('[data-refresh]')) return;
                    // anchor: first monitor row in view
                    var rows = article.querySelectorAll('.status-monitor');
                    var anchorIndex = Array.prototype.findIndex.call(rows, function(r) {{ return r.getBoundingClientRect().bottom > 0; }});
                    var anchorTop = anchorIndex >= 0 && window.scrollY > 0 ? rows[anchorIndex].getBoundingClientRect().top : null;
                    // banner stays in place so its live heading announces changes
                    var oldBanner = article.querySelector('.status-banner');
                    var newBanner = next.querySelector('.status-banner');
                    var oldTitle = oldBanner && oldBanner.querySelector('.status-banner-title');
                    var newTitle = newBanner.querySelector('.status-banner-title');
                    if (oldTitle && newTitle) {{
                        oldBanner.className = newBanner.className;
                        if (oldTitle.textContent !== newTitle.textContent) oldTitle.textContent = newTitle.textContent;
                        Array.from(oldBanner.children).forEach(function(c) {{ if (c !== oldTitle) c.remove(); }});
                        Array.from(newBanner.children).forEach(function(c) {{ if (c !== newTitle) oldBanner.append(c); }});
                        newBanner.remove();
                        Array.from(article.childNodes).forEach(function(n) {{ if (n !== oldBanner) n.remove(); }});
                        article.append(...next.childNodes);
                    }} else {{
                        article.replaceChildren(...next.childNodes);
                    }}
                    applyTimezone();
                    var anchor = anchorTop === null ? null : article.querySelectorAll('.status-monitor')[anchorIndex];
                    if (anchor) window.scrollBy(0, anchor.getBoundingClientRect().top - anchorTop);
                }} catch (e) {{ }}
            }}
            setInterval(refreshStatus, 15000);
            document.addEventListener('visibilitychange', refreshStatus);

            window.addEventListener('popstate', function() {{
                viewRequest++;
                if (window.location.search !== viewSearch) loadDayFilter(new URL(window.location.href), true);
            }});

            async function loadDayFilter(url, restoring) {{
                var request = ++viewRequest;
                var article = document.querySelector('article.content');
                if (!article) {{ window.location.href = url.href; return; }}
                try {{
                    var response = await fetch(url.href, {{ headers: {{ 'X-Requested-With': 'fetch' }} }});
                    if (!response.ok) throw new Error('bad response');
                    var html = await response.text();
                    var next = new DOMParser().parseFromString(html, 'text/html').querySelector('article.content');
                    if (request !== viewRequest) return;
                    if (!next) throw new Error('no content in response');
                    article.replaceChildren(...next.childNodes);
                }} catch (e) {{
                    if (request !== viewRequest) return;
                    if (restoring) window.location.reload();
                    else window.location.href = url.href;
                    return;
                }}

                if (!restoring) history.pushState(null, '', url.href);
                viewSearch = url.search;
                applyTimezone();

                // the swap already gave every tick a fresh, unhighlighted element; this just marks the filtered day's, and stays until the next swap replaces them again
                var day = url.searchParams.get('on');
                if (day) {{
                    document.querySelectorAll('.status-monitor-bar .status-tick[href*=""on=' + day + '""]').forEach(function(t) {{
                        t.classList.add('status-tick--active-day');
                    }});
                }}
            }}

            var tzToggle = document.getElementById('timezone-toggle');
            var tzDropdown = document.getElementById('timezone-dropdown');
            if (tzToggle && tzDropdown && typeof Intl.supportedValuesOf === 'function') {{
                var tzSearch = document.getElementById('timezone-search');
                var tzOptions = document.getElementById('timezone-options');
                var allZones = Intl.supportedValuesOf('timeZone');
                var MAX_RESULTS = 40;
                // the zone name shows as a hover/focus tooltip (existing [data-tip] bubble), not inline text,
                // so it also has to ride along in aria-label for anyone not hovering a mouse
                var tzBaseLabel = tzToggle.getAttribute('aria-label');

                function setTzBadge(zone) {{
                    tzToggle.setAttribute('data-tip', zone);
                    tzToggle.setAttribute('aria-label', tzBaseLabel + ' (' + zone + ')');
                    var isOverridden = zone !== Intl.DateTimeFormat().resolvedOptions().timeZone;
                    tzToggle.classList.toggle('timezone-toggle--overridden', isOverridden);
                }}

                function storedTimezone() {{ return window.wardenState?.read('timezone'); }}

                var TZ_ICON_AUTO = '<svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><circle cx=""12"" cy=""12"" r=""10""/><path d=""M12 6v6l4 2""/></svg>';
                var TZ_ICON_CURRENT = '<svg viewBox=""0 0 24 24"" fill=""none"" stroke=""currentColor"" stroke-width=""2"" stroke-linecap=""round"" stroke-linejoin=""round"" aria-hidden=""true""><path d=""M12 21s-7-6.5-7-11a7 7 0 0 1 14 0c0 4.5-7 11-7 11z""/><circle cx=""12"" cy=""10"" r=""2.5""/></svg>';

                function makeOption(zone, iconSvg, tagLabel, highlight) {{
                    var btn = document.createElement('button');
                    btn.type = 'button';
                    btn.className = highlight ? 'timezone-option timezone-option--current' : 'timezone-option';
                    btn.setAttribute('data-tz', zone);
                    if (iconSvg) {{
                        var tag = document.createElement('span');
                        tag.className = 'timezone-option-tag';
                        tag.title = tagLabel;
                        tag.innerHTML = iconSvg;
                        btn.appendChild(tag);
                    }}
                    btn.appendChild(document.createTextNode(zone.replace(/_/g, ' ')));
                    btn.addEventListener('click', function() {{ selectTimezone(zone); }});
                    return btn;
                }}

                function renderOptions(query) {{
                    var q = query.trim().toLowerCase();
                    tzOptions.innerHTML = '';
                    if (q === '') {{
                        var autoZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
                        var stored = storedTimezone();
                        tzOptions.appendChild(makeOption(autoZone, TZ_ICON_AUTO, 'Auto'));
                        if (stored && stored !== autoZone) tzOptions.appendChild(makeOption(stored, TZ_ICON_CURRENT, 'Current', true));
                        var divider = document.createElement('div');
                        divider.className = 'timezone-options-divider';
                        tzOptions.appendChild(divider);
                    }}
                    var matches = (q === '' ? allZones : allZones.filter(function(z) {{ return z.toLowerCase().indexOf(q) !== -1; }})).slice(0, MAX_RESULTS);
                    matches.forEach(function(zone) {{ tzOptions.appendChild(makeOption(zone)); }});
                }}

                function selectTimezone(zone) {{
                    var autoZone = Intl.DateTimeFormat().resolvedOptions().timeZone;
                    window.wardenState?.write('timezone', zone === autoZone ? null : zone);
                    setTzBadge(currentTimezone());
                    applyTimezone();
                    closeTimezoneDropdown();
                    tzToggle.focus();
                }}

                function openTimezoneDropdown() {{
                    tzDropdown.hidden = false;
                    tzToggle.setAttribute('aria-expanded', 'true');
                    tzSearch.value = '';
                    renderOptions('');
                    tzSearch.focus();
                }}
                function closeTimezoneDropdown() {{
                    tzDropdown.hidden = true;
                    tzToggle.setAttribute('aria-expanded', 'false');
                }}

                setTzBadge(currentTimezone());
                tzToggle.addEventListener('click', function(e) {{
                    e.stopPropagation();
                    if (tzDropdown.hidden) openTimezoneDropdown(); else closeTimezoneDropdown();
                }});
                document.addEventListener('click', function(e) {{
                    if (!tzDropdown.hidden && !tzDropdown.contains(e.target) && e.target !== tzToggle)
                        closeTimezoneDropdown();
                }});
                document.addEventListener('keydown', function(e) {{
                    if (e.key === 'Escape' && !tzDropdown.hidden) {{ closeTimezoneDropdown(); tzToggle.focus(); }}
                }});
                tzSearch.addEventListener('input', function() {{ renderOptions(tzSearch.value); }});
                tzSearch.addEventListener('keydown', function(e) {{
                    if (e.key === 'ArrowDown') {{
                        e.preventDefault();
                        var first = tzOptions.querySelector('.timezone-option');
                        if (first) first.focus();
                    }} else if (e.key === 'Enter') {{
                        e.preventDefault();
                        var top = tzOptions.querySelector('.timezone-option');
                        if (top) selectTimezone(top.getAttribute('data-tz'));
                    }}
                }});
                tzOptions.addEventListener('keydown', function(e) {{
                    var items = Array.prototype.slice.call(tzOptions.querySelectorAll('.timezone-option'));
                    var idx = items.indexOf(document.activeElement);
                    if (e.key === 'ArrowDown') {{
                        e.preventDefault();
                        items[Math.min(idx + 1, items.length - 1)].focus();
                    }} else if (e.key === 'ArrowUp') {{
                        e.preventDefault();
                        if (idx <= 0) tzSearch.focus(); else items[idx - 1].focus();
                    }}
                }});
            }} else if (tzToggle) {{
                tzToggle.style.display = 'none';
            }}

            // one More panel open at a time
            var morePanels = document.querySelectorAll('.admin-more');
            morePanels.forEach(function(d) {{
                d.addEventListener('toggle', function() {{
                    if (d.open) morePanels.forEach(function(o) {{ if (o !== d) o.open = false; }});
                }});
            }});
            document.addEventListener('click', function(e) {{
                morePanels.forEach(function(d) {{ if (d.open && !d.contains(e.target)) d.open = false; }});
            }});
            document.addEventListener('keydown', function(e) {{
                if (e.key !== 'Escape') return;
                morePanels.forEach(function(d) {{
                    if (!d.open) return;
                    d.open = false;
                    d.querySelector('summary').focus();
                }});
            }});

            // vendored Air Datepicker, labels from Intl in the page language
            var dateFields = document.querySelectorAll('[data-datetime]');
            if (dateFields.length && window.AirDatepicker) {{
                var lang = document.documentElement.lang || undefined;
                function names(opts, count, at) {{
                    var fmt = new Intl.DateTimeFormat(lang, opts), out = [];
                    for (var i = 0; i < count; i++) out.push(fmt.format(at(i)));
                    return out;
                }}
                function dayAt(i) {{ return new Date(2024, 0, 7 + i); }}
                function monthAt(i) {{ return new Date(2024, i, 1); }}
                var shortDays = names({{ weekday: 'short' }}, 7, dayAt);
                function parseStamp(v) {{
                    var m = /^(\d{{4}})-(\d{{2}})-(\d{{2}}) (\d{{2}}):(\d{{2}})$/.exec(v || '');
                    return m ? new Date(+m[1], m[2] - 1, +m[3], +m[4], +m[5]) : null;
                }}
                dateFields.forEach(function(input) {{
                    var initial = parseStamp(input.value);
                    new window.AirDatepicker(input, {{
                        locale: {{
                            days: names({{ weekday: 'long' }}, 7, dayAt),
                            daysShort: shortDays,
                            daysMin: shortDays.map(function(d) {{ return d.slice(0, 2); }}),
                            months: names({{ month: 'long' }}, 12, monthAt),
                            monthsShort: names({{ month: 'short' }}, 12, monthAt),
                            today: input.getAttribute('data-today'),
                            clear: input.getAttribute('data-clear'),
                            dateFormat: 'yyyy-MM-dd',
                            timeFormat: 'HH:mm',
                            firstDay: 1
                        }},
                        timepicker: true,
                        selectedDates: initial ? [initial] : [],
                        buttons: [
                            {{ content: input.getAttribute('data-today'), onClick: function(dp) {{ dp.selectDate(new Date(), {{ updateTime: true }}); }} }},
                            'clear'
                        ]
                    }});
                }});
            }}

            var settingsForm = document.getElementById('admin-settings');
            var actionBar = document.getElementById('admin-actionbar');
            if (settingsForm && actionBar) {{
                var orderInput = document.getElementById('admin-order');
                var orderList = document.getElementById('monitor-order');
                var fields = Array.prototype.slice.call(
                    settingsForm.querySelectorAll('input:not([type=hidden]), textarea, select'));

                function fieldValue(el) {{
                    return el.type === 'checkbox' || el.type === 'radio' ? (el.checked ? '1' : '0') : el.value;
                }}
                function readOrder() {{
                    var ids = [];
                    if (orderList) Array.prototype.forEach.call(orderList.children, function(row) {{
                        ids.push(row.getAttribute('data-monitor-id'));
                    }});
                    return ids.join(',');
                }}
                fields.forEach(function(el) {{ el.setAttribute('data-base', fieldValue(el)); }});
                var timing = settingsForm.querySelector('[data-history-limit]');
                var interval = timing.querySelector('[name=intervalSeconds]');
                var retention = timing.querySelector('[name=retentionDays]');
                function numberOf(el) {{ return Number(el.value || el.placeholder); }}
                var hookRows = Array.prototype.slice.call(settingsForm.querySelectorAll('[data-hook]'));
                var baseOrder = readOrder();

                function dirtyCount() {{
                    var n = 0;
                    fields.forEach(function(el) {{ if (fieldValue(el) !== el.getAttribute('data-base')) n++; }});
                    if (readOrder() !== baseOrder) n++;
                    return n;
                }}
                function sync() {{
                    var order = readOrder();
                    // an empty value tells the server to leave the stored order alone, so only a real move is sent
                    if (orderInput) orderInput.value = order === baseOrder ? '' : order;
                    // always shown; enabled only with changes
                    var checks = 86400 * numberOf(retention) / numberOf(interval);
                    retention.setCustomValidity(checks > Number(timing.getAttribute('data-history-limit'))
                        ? timing.getAttribute('data-history-message') : '');
                    hookRows.forEach(function(row) {{
                        var url = row.querySelector('[name=url]');
                        var name = row.querySelector('[name=headerName]');
                        var moved = [url, name].some(function(el) {{ return el.value !== el.getAttribute('data-base'); }});
                        row.querySelector('[name=headerValue]').required = !!(url.value && name.value && moved);
                    }});
                    var clean = dirtyCount() === 0;
                    actionBar.querySelector('.admin-actionbar-count').hidden = clean;
                    actionBar.querySelectorAll('button').forEach(function(b) {{ b.disabled = clean; }});
                }}
                settingsForm.addEventListener('input', sync);
                settingsForm.addEventListener('change', sync);

                var discard = document.getElementById('admin-discard');
                if (discard) discard.addEventListener('click', function() {{
                    fields.forEach(function(el) {{
                        var base = el.getAttribute('data-base');
                        if (el.type === 'checkbox' || el.type === 'radio') el.checked = base === '1';
                        else el.value = base;
                    }});
                    hookRows.forEach(function(row) {{ row.hidden = false; }});
                    if (orderList) baseOrder.split(',').forEach(function(id) {{
                        var row = orderList.querySelector('[data-monitor-id=""' + id.replace(/""/g, '') + '""]');
                        if (row) orderList.appendChild(row);
                    }});
                    sync();
                }});

                settingsForm.querySelectorAll('[data-hook-remove]').forEach(function(btn) {{
                    btn.addEventListener('click', function(e) {{
                        e.preventDefault();
                        var row = btn.closest('[data-hook]');
                        row.querySelector('[name=url]').value = '';
                        row.hidden = true;
                        sync();
                        settingsForm.querySelector('.admin-add > summary').focus();
                    }});
                }});

                settingsForm.addEventListener('invalid', function(e) {{
                    var panel = e.target.closest('details');
                    if (panel) panel.open = true;
                }}, true);

                var saving = false;
                var retentionDialog = document.getElementById('retention-dialog');
                var confirmed = false;
                var afterConfirm = null;
                function askRetention(next) {{
                    afterConfirm = next;
                    retentionDialog.returnValue = '';
                    retentionDialog.showModal();
                }}
                retentionDialog.addEventListener('close', function() {{
                    if (retentionDialog.returnValue === 'confirm') afterConfirm();
                }});
                settingsForm.addEventListener('submit', function(e) {{
                    var before = Number(retention.getAttribute('data-base') || retention.placeholder);
                    if (numberOf(retention) < before && !confirmed) {{
                        e.preventDefault();
                        askRetention(function() {{ confirmed = true; settingsForm.requestSubmit(); }});
                        return;
                    }}
                    confirmed = false;
                    saving = true;
                }});
                var restoreTiming = document.querySelector('[form=restore-form][value=timing]');
                if (restoreTiming) restoreTiming.addEventListener('click', function(e) {{
                    e.preventDefault();
                    askRetention(function() {{ restoreTiming.form.requestSubmit(restoreTiming); }});
                }});
                window.addEventListener('beforeunload', function(e) {{
                    if (saving) {{ saving = false; return; }}
                    if (dirtyCount() === 0) return;
                    e.preventDefault();
                    e.returnValue = '';
                }});

                if (orderList) {{
                    var dragged = null;
                    Array.prototype.forEach.call(orderList.children, function(row) {{
                        var grip = row.querySelector('[data-grip]');
                        if (!grip) return;
                        // only the handle starts a drag, so a text selection inside a field never does
                        grip.addEventListener('mousedown', function() {{ row.draggable = true; }});
                        grip.addEventListener('touchstart', function() {{ row.draggable = true; }}, {{ passive: true }});
                        row.addEventListener('dragstart', function(e) {{
                            dragged = row;
                            row.classList.add('is-dragging');
                            if (e.dataTransfer) e.dataTransfer.effectAllowed = 'move';
                        }});
                        row.addEventListener('dragend', function() {{
                            row.classList.remove('is-dragging');
                            row.draggable = false;
                            dragged = null;
                            sync();
                        }});
                        row.addEventListener('dragover', function(e) {{
                            if (!dragged || dragged === row) return;
                            e.preventDefault();
                            var box = row.getBoundingClientRect();
                            orderList.insertBefore(dragged, (e.clientY - box.top) > box.height / 2 ? row.nextSibling : row);
                        }});
                        // arrow keys move the row in place; nothing posts until Save, so focus never round-trips the server
                        grip.addEventListener('keydown', function(e) {{
                            if (e.key === 'ArrowUp' && row.previousElementSibling) {{
                                e.preventDefault();
                                orderList.insertBefore(row, row.previousElementSibling);
                            }} else if (e.key === 'ArrowDown' && row.nextElementSibling) {{
                                e.preventDefault();
                                orderList.insertBefore(row.nextElementSibling, row);
                            }} else return;
                            grip.focus();
                            sync();
                        }});
                    }});
                }}
                sync();
            }}

            var toastStack = document.getElementById('toast-stack');
            if (toastStack) {{
                if (/[?&]flash=/.test(location.search)) history.replaceState(null, '', location.pathname);
                Array.prototype.forEach.call(toastStack.querySelectorAll('.toast:not(.toast--fixed)'), function(toast) {{
                    function dismiss() {{
                        toast.classList.add('is-leaving');
                        window.setTimeout(function() {{ toast.remove(); }}, 220);
                    }}
                    toast.addEventListener('click', dismiss);
                }});
            }}

            var resetDialog = document.getElementById('reset-dialog');
            if (resetDialog) {{
                var resetForm = document.getElementById('reset-form');
                var resetId = document.getElementById('reset-id');
                var resetName = document.getElementById('reset-name');
                Array.prototype.forEach.call(document.querySelectorAll('[data-reset]'), function(btn) {{
                    btn.addEventListener('click', function() {{
                        resetId.value = btn.getAttribute('data-reset');
                        resetName.textContent = btn.getAttribute('data-reset-name');
                        resetDialog.showModal();
                    }});
                }});
                resetDialog.addEventListener('close', function() {{
                    if (resetDialog.returnValue === 'confirm') resetForm.submit();
                }});
                resetDialog.addEventListener('mousedown', function(e) {{
                    if (e.target !== resetDialog || resetDialog.classList.contains('is-cancelling')) return;
                    resetDialog.classList.add('is-cancelling');
                    window.setTimeout(function() {{
                        resetDialog.classList.remove('is-cancelling');
                        resetDialog.close('cancel');
                    }}, 160);
                }});
            }}
        }});
");
    }

    // never joins lines, so a `//` comment still ends where the source newline says
    private static string MinifyJs(string js)
    {
        var lines = js.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("//", StringComparison.Ordinal))
                continue;
            kept.Add(trimmed);
        }
        return string.Join('\n', kept);
    }
}
