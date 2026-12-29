// @generated
// This file is a fragment of the assembled `wwwroot/bowire.js` bundle —
// the MSBuild step at compile-time concatenates every <BowireJsFragment>
// in `.csproj` into a single runtime file. The fragment opens an IIFE
// that init.js closes; per-file it is syntactically incomplete and
// would be invalid JS on its own. The `@generated` marker above tells
// CodeQL (and other static analysers) to skip parse-level checks here
// — the assembled bundle is what actually runs in the browser.
/**
 * Bowire — Interactive gRPC Browser
 * Pure vanilla JS, no framework dependencies.
 */
(function () {
    'use strict';

    /**
     * Hand a step to the recorder — a no-op when the OPTIONAL Recordings
     * package (Kuestenlogik.Bowire.Recordings) isn't part of this build.
     *
     * Core fragments call this after every invoke / stream / channel so a
     * running recording captures the step. `captureRecordingStep` itself
     * lives in the package's fragment, so calling it directly from core
     * threw `ReferenceError: captureRecordingStep is not defined` in
     * embedded hosts that only reference Kuestenlogik.Bowire — the error
     * surfaced INSTEAD of the response the user asked for. One guarded
     * helper beats a `typeof` at every call site (and beats a core-side
     * fallback declaration, which would collide with the package's own
     * function in the shared IIFE scope).
     */
    function bowireCaptureStep(step) {
        if (typeof captureRecordingStep !== 'function') return;
        if (step && step.metadata) step = Object.assign({}, step, { metadata: redactCookieValues(withoutBowireMarkers(step.metadata)) });
        captureRecordingStep(step);
    }

    /**
     * The metadata without Bowire's internal markers (__bowireMtls__,
     * __bowireHttpAuth__, __bowireAwsSigV4__, ...). They carry plugin
     * configuration - private keys, passwords, secret keys - resolved for one
     * call. A recording or a history entry is kept and exported, so it gets
     * the headers and never the markers (#679); the auth helper adds them
     * again on the next call.
     */
    /**
     * #681 - cookie values are credentials. A recorded Cookie header keeps its
     * name and loses its value, unless the user switched "keep cookie values
     * in recordings" on (the environment's cookie section).
     */
    function redactCookieValues(headers) {
        if (!headers || typeof headers !== 'object') return headers;
        var keep = false;
        try { keep = localStorage.getItem('bowire_record_cookie_values') === 'true'; } catch (e) { keep = false; }
        if (keep) return headers;
        var out = {};
        Object.keys(headers).forEach(function (k) {
            var lower = k.toLowerCase();
            out[k] = (lower === 'cookie' || lower === 'set-cookie') ? '***redacted***' : headers[k];  // i18n-exempt: a stored placeholder value, the same one the HAR export writes
        });
        return out;
    }

    function withoutBowireMarkers(metadata) {
        if (!metadata || typeof metadata !== 'object') return metadata;
        var out = {};
        Object.keys(metadata).forEach(function (k) {
            if (k.toLowerCase().indexOf('__bowire') !== 0) out[k] = metadata[k];
        });
        return out;
    }

    const config = window.__BOWIRE_CONFIG__ || {
        title: 'Bowire',  // i18n-exempt: the product name
        description: t('app.tagline'),
        prefix: '/bowire',
        theme: 'dark',
        showInternalServices: false
    };

    // #1065 — is an optional package's endpoint contribution mapped in this
    // host? The server lists their feature ids in config.features, so the page
    // asks a package only when it is there instead of probing for a 404.
    function hasFeature(id) {
        return ((config && config.features) || []).indexOf(id) >= 0;
    }

    // ---- UI Mode ----
    // Determined once at boot from the host config — never changes at
    // runtime. Controls whether the URL bar is visible and editable.
    //
    //   embedded:   No config URLs, no lock → plugin discovery via
    //               IServiceProvider, URL bar hidden.
    //   standalone: Config has URLs or user needs to enter them.
    //     - editable: URLs can be added/removed
    //     - locked:   URLs are read-only (central hosted test tool)
    // embeddedMode is the authoritative signal from the host
    // (BrowserUiHost sets BowireMode.Standalone for the CLI; embedded
    // hosts that MapBowire() inside their own app set embeddedMode=true).
    // Earlier code fell back to "do we have URLs?" to guess the mode,
    // which made the standalone CLI launched without --url look like an
    // embedded host → the URL bar was hidden → no way to add a URL (#81).
    // Trust the flag.
    var uiMode = config.embeddedMode
        ? 'embedded'
        : (config.lockServerUrl ? 'standalone-locked' : 'standalone');

    // Boot-order pin — activeWorkspaceId has to be set BEFORE the
    // first wsKey() call, otherwise every per-workspace store
    // (server URLs, recordings, collections, &c.) reads from the
    // orphan namespace instead of the workspace the operator was
    // actually using. The full workspaces list + auto-create-on-
    // first-run dance still happens later at module scope; this
    // early read just claims the active id so the load-fns below
    // route correctly. Safe to re-read later — the value doesn't
    // change between this line and the workspace block.
    var activeWorkspaceId = null;
    try {
        var earlyActive = localStorage.getItem('bowire_active_workspace');
        if (earlyActive) activeWorkspaceId = earlyActive;
    } catch { /* localStorage disabled — fall through; orphan path applies */ }

    // ---- Server URL State (standalone mode) ----
    // Multi-URL: a list of discovery URLs, each fetched independently. The
    // legacy single-URL config (config.serverUrl) and old localStorage entries
    // are migrated into the list on first load.
    const SERVER_URLS_KEY = 'bowire_server_urls';

    function loadInitialServerUrls() {
        // Locked mode: trust whatever the host shipped via config.serverUrls
        if (config.lockServerUrl) {
            if (Array.isArray(config.serverUrls) && config.serverUrls.length > 0) return config.serverUrls.slice();
            if (config.serverUrl) return [config.serverUrl];
            return [];
        }

        // Editable mode: start from localStorage (user choices survive
        // reloads), then MERGE in any config.serverUrls that aren't
        // already in the list. This ensures host-configured URLs
        // (e.g. mqtt://broker or odata/$metadata) are always present
        // even if localStorage has an older/empty set.
        var urls = [];
        try {
            var raw = localStorage.getItem(wsKey(SERVER_URLS_KEY));
            if (raw) {
                var parsed = JSON.parse(raw);
                if (Array.isArray(parsed)) urls = parsed;
            }
        } catch { /* ignore corrupt storage */ }

        // Merge config URLs that aren't already in the user's list
        var configUrls = Array.isArray(config.serverUrls) ? config.serverUrls : [];
        if (config.serverUrl && configUrls.indexOf(config.serverUrl) === -1) {
            configUrls = [config.serverUrl].concat(configUrls);
        }
        for (var ci = 0; ci < configUrls.length; ci++) {
            if (urls.indexOf(configUrls[ci]) === -1) {
                urls.push(configUrls[ci]);
            }
        }

        return urls;
    }

    let serverUrls = loadInitialServerUrls();
    // Per-URL connection status: { [url]: 'disconnected' | 'connecting' | 'connected' | 'error' }
    let connectionStatuses = {};
    serverUrls.forEach(function (u) { connectionStatuses[u] = 'disconnected'; });

    function persistServerUrls() {
        if (config.lockServerUrl) return;
        // #537 — never persist a URL the catalogue merged in. Those rows
        // live in `serverUrls` so discovery and the sidebar pick them up,
        // but they belong to the provider: writing them to localStorage
        // would freeze them there, and an entry removed upstream would
        // keep haunting the workspace forever. Explicit adoption (the
        // catalogue browser's Add button) clears the flag, which is what
        // makes an adopted entry stick.
        //
        // isCatalogueUrl is a hoisted function declaration in catalogue.js
        // (a much later fragment) that defends against its own `var`
        // binding, so this is safe even if a save ever fires during boot.
        var toPersist = (typeof isCatalogueUrl === 'function')
            ? serverUrls.filter(function (u) { return !isCatalogueUrl(u); })
            : serverUrls;
        try { localStorage.setItem(wsKey(SERVER_URLS_KEY), JSON.stringify(toPersist)); markSaved(t('save.urls')); }
        catch (e) { markSaveFailed(t('save.urls'), e); }
    }

    // ---- Per-URL aliases ---------------------------------------------
    // The sidebar, the discover-tree source header, the connection
    // popover, and the per-URL filter all show this name in place of
    // the (often very long) URL. Aliases are unique within a workspace
    // and survive URL edits — when the user retypes a URL we move the
    // existing alias over so the friendly name doesn't reset on every
    // change. localStorage shape is a plain { [url]: alias } dict.
    const SERVER_URL_ALIASES_KEY = 'bowire_server_url_aliases';
    let serverUrlAliases = (function () {
        try {
            var raw = localStorage.getItem(wsKey(SERVER_URL_ALIASES_KEY));
            if (!raw) return {};
            var parsed = JSON.parse(raw);
            return (parsed && typeof parsed === 'object') ? parsed : {};
        } catch { return {}; }
    })();

    function persistServerUrlAliases() {
        try { localStorage.setItem(wsKey(SERVER_URL_ALIASES_KEY), JSON.stringify(serverUrlAliases)); markSaved(t('save.urlAliases')); }
        catch (e) { markSaveFailed(t('save.urlAliases'), e); }
    }

    // Best-effort short label for a URL — host + last meaningful path
    // segment, slugged so it's safe as a filter id / DOM token. Used as
    // the auto-suggested alias when the user first adds a URL.
    function defaultAliasForUrl(url) {
        if (!url) return '';
        var base = '';
        try {
            var u = new URL(url);
            var host = (u.host || '').replace(/^www\./i, '');
            // Pick the longest path segment (drops "/v3/openapi.json" → "openapi"
            // pattern that's usually less informative than the host).
            var segs = (u.pathname || '').split('/').filter(Boolean);
            var lastSeg = segs.length > 0 ? segs[segs.length - 1].replace(/\.[a-z0-9]+$/i, '') : '';
            base = lastSeg ? host.split('.')[0] + '-' + lastSeg : host.split('.')[0];
        } catch {
            base = url;
        }
        // Slug — lowercase, strip everything that isn't a word char or '-'.
        base = String(base).toLowerCase()
            .replace(/[^a-z0-9-]+/g, '-')
            .replace(/^-+|-+$/g, '');
        if (!base) base = 'url';
        // Truncate so the alias stays a "short" name.
        if (base.length > 24) base = base.slice(0, 24).replace(/-+$/, '');
        return base;
    }

    // Find an unused alias starting from `seed`, appending -2, -3, … on
    // collision. Optionally ignores `forUrl` so re-suggesting for an
    // existing entry doesn't collide with itself.
    function uniqueAlias(seed, forUrl) {
        var used = {};
        if (typeof urlMeta !== 'undefined') {
            for (var k0 in urlMeta) {
                if (Object.prototype.hasOwnProperty.call(urlMeta, k0)
                    && k0 !== forUrl
                    && urlMeta[k0] && urlMeta[k0].name) {
                    used[urlMeta[k0].name] = true;
                }
            }
        }
        for (var k in serverUrlAliases) {
            if (Object.prototype.hasOwnProperty.call(serverUrlAliases, k) && k !== forUrl) {
                used[serverUrlAliases[k]] = true;
            }
        }
        if (!used[seed]) return seed;
        for (var i = 2; i < 1000; i++) {
            var candidate = seed + '-' + i;
            if (!used[candidate]) return candidate;
        }
        return seed + '-' + Date.now();
    }

    // Assign an auto-alias when a URL gains its first appearance.
    // Never overwrites an existing alias — the user's manual choice
    // wins — and never overwrites a name already in urlMeta. Writes
    // through to urlMeta so the consolidated store stays in sync.
    function ensureAliasForUrl(url) {
        if (!url) return;
        if (typeof urlMeta !== 'undefined' && urlMeta[url] && urlMeta[url].name) return;
        if (serverUrlAliases[url]) return;
        var seeded = uniqueAlias(defaultAliasForUrl(url), url);
        if (typeof setUrlMeta === 'function') setUrlMeta(url, { name: seeded });
        else { serverUrlAliases[url] = seeded; persistServerUrlAliases(); }
    }

    // Single source of truth for the URL → friendly-name mapping:
    // urlMeta[url].name. The legacy serverUrlAliases store is kept
    // as a read-fallback for workspaces that were saved before the
    // consolidation but is no longer written to — every rename
    // (URL-bar alias input AND Sources-rail rename) lands in
    // urlMeta now, so the discover tree, the connection popover,
    // the filter chips and the Sources rail all read the same
    // value.
    function aliasForUrl(url) {
        if (!url) return '';
        if (typeof urlMeta !== 'undefined' && urlMeta[url] && urlMeta[url].name) return urlMeta[url].name;
        if (serverUrlAliases[url]) return serverUrlAliases[url];
        return url;
    }

    // Manually set an alias. Returns { ok: true } on success or
    // { ok: false, error } when the requested name is empty / collides
    // with another URL's alias / contains illegal characters. Writes
    // through to urlMeta[url].name — the single source of truth — and
    // also cleans the legacy serverUrlAliases entry if one exists, so
    // a workspace that's mid-migration doesn't keep shadowing the new
    // value via the read-fallback in aliasForUrl().
    function setUrlAlias(url, requested) {
        if (!url) return { ok: false, error: 'No URL to label' };
        var trimmed = String(requested || '').trim();
        if (!trimmed) return { ok: false, error: 'Alias cannot be empty' };
        if (!/^[A-Za-z0-9._-]{1,40}$/.test(trimmed)) {
            return { ok: false, error: 'Use letters, digits, dot, dash, underscore (max 40)' };
        }
        // Uniqueness check spans BOTH stores so a name from the
        // legacy aliases blocks a duplicate just as a urlMeta name
        // would.
        if (typeof urlMeta !== 'undefined') {
            for (var k1 in urlMeta) {
                if (Object.prototype.hasOwnProperty.call(urlMeta, k1)
                    && k1 !== url
                    && urlMeta[k1] && urlMeta[k1].name === trimmed) {
                    return { ok: false, error: 'Alias already used by another URL' };
                }
            }
        }
        for (var k2 in serverUrlAliases) {
            if (Object.prototype.hasOwnProperty.call(serverUrlAliases, k2)
                && k2 !== url
                && serverUrlAliases[k2] === trimmed) {
                return { ok: false, error: 'Alias already used by another URL' };
            }
        }
        if (typeof setUrlMeta === 'function') {
            setUrlMeta(url, { name: trimmed });
        }
        if (serverUrlAliases[url]) {
            delete serverUrlAliases[url];
            persistServerUrlAliases();
        }
        return { ok: true };
    }

    function removeAliasForUrl(url) {
        if (!url) return;
        if (typeof urlMeta !== 'undefined' && urlMeta[url] && urlMeta[url].name) {
            delete urlMeta[url].name;
            if (typeof persistUrlMeta === 'function') persistUrlMeta();
        }
        if (serverUrlAliases[url]) {
            delete serverUrlAliases[url];
            persistServerUrlAliases();
        }
    }

    // Migrate alias when the user edits an existing URL in place — the
    // user just retyped the address, not "this is a different
    // resource", so preserve the friendly name they already picked.
    function renameAliasForUrl(oldUrl, newUrl) {
        if (!oldUrl || !newUrl || oldUrl === newUrl) return;
        var existing = aliasForUrl(oldUrl);
        if (existing === oldUrl) {
            // No alias to carry over — just seed the new URL.
            ensureAliasForUrl(newUrl);
            return;
        }
        // If the destination already has a name, drop the old one.
        if (aliasForUrl(newUrl) !== newUrl) {
            removeAliasForUrl(oldUrl);
            return;
        }
        if (typeof setUrlMeta === 'function') setUrlMeta(newUrl, { name: existing });
        removeAliasForUrl(oldUrl);
    }

    // Seed aliases for whatever URLs are already in the list on boot
    // (migration for workspaces saved before this feature shipped).
    serverUrls.forEach(ensureAliasForUrl);

    // Toggle the discovery connection for a single source URL. Used
    // by the plug button on each source-panel header in the discover
    // tree. Connected → drop the URL's services from the in-memory
    // list and flag the URL as disconnected. Disconnected / error /
    // first-run → kick off a fresh fetchServicesForUrl and splice
    // the returned services back into the list when it resolves.
    function toggleSourceConnection(url) {
        if (!url) return;
        var st = connectionStatuses[url] || 'disconnected';
        if (st === 'connected' || st === 'connecting') {
            connectionStatuses[url] = 'disconnected';
            if (Array.isArray(services)) {
                // urlMatchesService, not ===: the backend strips the
                // `proto@` hint from originUrl while the source list
                // keeps the raw URL, so a strict compare never drops
                // the services of a prefixed source.
                services = services.filter(function (s) { return !urlMatchesService(url, s); });
            }
            render();
            return;
        }
        refreshSourceServices(url);
    }

    // Force a fresh discovery against a single source URL while
    // leaving its connection state alone (connected stays connected,
    // disconnected becomes connecting → connected on success). Used
    // by the refresh button on each source-panel header so the user
    // can re-pull a schema mid-session without flipping the URL off
    // and back on. Surfaces a delta toast when the new schema has
    // gained / lost services or methods so the operator sees the
    // result of their click without having to scan the tree.
    function refreshSourceServices(url) {
        if (!url || typeof fetchServicesForUrl !== 'function') return;

        // Snapshot the pre-refresh state so we can compute a delta
        // when the fetch resolves.
        var prev = (Array.isArray(services) ? services : [])
            .filter(function (s) { return urlMatchesService(url, s); });
        var prevSvcCount = prev.length;
        var prevMethodCount = prev.reduce(function (acc, s) {
            return acc + (Array.isArray(s.methods) ? s.methods.length : 0);
        }, 0);

        connectionStatuses[url] = 'connecting';
        render();
        Promise.resolve(fetchServicesForUrl(url)).then(function (fresh) {
            if (!Array.isArray(services)) services = [];
            services = services.filter(function (s) { return !urlMatchesService(url, s); });
            if (Array.isArray(fresh) && fresh.length) {
                services = services.concat(fresh);
            }
            render();

            // Delta toast — only fired when something actually
            // changed. Mirrors the schema-watch language so the two
            // surfaces feel consistent. Sign-prefixed numbers + a
            // count-aware plural for each piece. Silent on no-op so
            // the operator isn't toast-spammed by routine refreshes.
            var freshList = Array.isArray(fresh) ? fresh : [];
            var newSvcCount = freshList.length;
            var newMethodCount = freshList.reduce(function (acc, s) {
                return acc + (Array.isArray(s.methods) ? s.methods.length : 0);
            }, 0);
            var svcDelta = newSvcCount - prevSvcCount;
            var methodDelta = newMethodCount - prevMethodCount;
            if (typeof toast !== 'function') return;
            if (svcDelta === 0 && methodDelta === 0) {
                toast(t('schemaDelta.none', { url: url }), 'info');
                return;
            }
            // #688 - the sign rides with the number; only the noun has two
            // shapes, and the layer cannot yet express even that one.
            var parts = [];
            // Both keys spelled out at the call site rather than assembled from
            // pieces. A key built by concatenation cannot be found by grepping
            // for it, and the orphan check in locales.test.mjs cannot see it
            // either — it read these four as keys nothing reads.
            function deltaPart(delta, oneKey, manyKey) {
                if (delta === 0) return;
                var signed = (delta > 0 ? '+' : '') + delta;
                parts.push(t(Math.abs(delta) === 1 ? oneKey : manyKey, { delta: signed }));
            }
            deltaPart(svcDelta, 'schemaDelta.service.one', 'schemaDelta.service.many');
            deltaPart(methodDelta, 'schemaDelta.method.one', 'schemaDelta.method.many');
            toast(t('schemaWatch.changed', { summary: parts.join(', ') }), 'info');
        }).catch(function () {
            render();
        });
    }

    // Backwards-compat aliases for code paths that haven't been refactored yet
    function getPrimaryServerUrl() { return serverUrls.length > 0 ? serverUrls[0] : ''; }

    // ---- Protocol State ----
    let protocols = [];          // Available protocols [{id, name, icon}]
    // #752 — why the last /api/protocols did not load, or null when it did.
    // { status, retryAfter }: status 0 means the server did not answer at
    // all; retryAfter is the throttle's own Retry-After in seconds, when it
    // sent one. Kept apart from `protocols` so a failed pass can say so
    // without throwing away a list an earlier pass loaded.
    let protocolsLoadError = null;
    // /api/plugins/health snapshot. Populated lazily by settings.js
    // when the Plugins tab opens — the workbench surfaces failed
    // plugin loads (ContractMajorMismatch, ManifestMissing, …) as a
    // banner so operators don't have to curl the endpoint by hand to
    // find out why a sibling plugin silently disappeared after a tool
    // update. Empty array before the first fetch / between fetches.
    let pluginHealth = [];
    // Multi-select filter: Set of protocol ids that should remain visible
    // in the service list. Empty set = no filter = show everything. The
    // filter lives in a popup next to the search bar (renderProtocolFilter
    // in render-sidebar.js). Persisted as a JSON array in localStorage.
    const PROTOCOL_FILTER_KEY = 'bowire_protocol_filter';
    let protocolFilter = (function () {
        try {
            var raw = localStorage.getItem(PROTOCOL_FILTER_KEY);
            if (!raw) return new Set();
            var arr = JSON.parse(raw);
            return new Set(Array.isArray(arr) ? arr : []);
        } catch { return new Set(); }
    })();
    function persistProtocolFilter() {
        try {
            localStorage.setItem(PROTOCOL_FILTER_KEY, JSON.stringify(Array.from(protocolFilter)));
        } catch {}
    }
    // Derived single-protocol selector, kept in sync with protocolFilter.
    // Many code paths (API invocations, recording, landing) use this as a
    // fallback protocol id when selectedService.source isn't set. Rule:
    // `selectedProtocol` is meaningful only when the filter unambiguously
    // points at one protocol; otherwise null.
    let selectedProtocol = null;
    function refreshSelectedProtocolFromFilter() {
        if (protocolFilter.size === 1) {
            selectedProtocol = protocolFilter.values().next().value;
        } else {
            selectedProtocol = null;
        }
    }
    refreshSelectedProtocolFromFilter();
    // Method-type filter: Set of method type strings (Unary,
    // ServerStreaming, ClientStreaming, Duplex) that should remain
    // visible. Empty = no filter = show everything. Persisted to
    // localStorage alongside the protocol filter.
    const METHOD_TYPE_FILTER_KEY = 'bowire_method_type_filter';
    let methodTypeFilter = (function () {
        try {
            var raw = localStorage.getItem(METHOD_TYPE_FILTER_KEY);
            if (!raw) return new Set();
            var arr = JSON.parse(raw);
            return new Set(Array.isArray(arr) ? arr : []);
        } catch { return new Set(); }
    })();
    function persistMethodTypeFilter() {
        try {
            localStorage.setItem(METHOD_TYPE_FILTER_KEY, JSON.stringify(Array.from(methodTypeFilter)));
        } catch {}
    }
    // URL filter: Set of originUrl strings the user has narrowed the
    // service list to. Empty = no filter = show services from every
    // discovery URL. Useful in multi-URL setups (think gateway + admin
    // backend + a staging clone) where the same protocol shows up at
    // several origins and the user wants to focus on just one. The
    // dropdown only renders this section when serverUrls.length > 1,
    // because a one-URL filter is trivially the empty-or-everything
    // toggle.
    const URL_FILTER_KEY = 'bowire_url_filter';
    let urlFilter = (function () {
        try {
            var raw = localStorage.getItem(URL_FILTER_KEY);
            if (!raw) return new Set();
            var arr = JSON.parse(raw);
            return new Set(Array.isArray(arr) ? arr : []);
        } catch { return new Set(); }
    })();
    function persistUrlFilter() {
        try {
            localStorage.setItem(URL_FILTER_KEY, JSON.stringify(Array.from(urlFilter)));
        } catch {}
    }

    // #47 — sidebar label mode. An HTTP endpoint carries two names: the
    // method name from the contract (`GetForecast`) and the route it
    // answers on (`/api/Weather/forecast/{city}`). Which one identifies
    // it depends on what the reader is holding. Someone with the service
    // definition open scans method names; someone with a browser devtools
    // log, an nginx access log or a customer's bug report has only the
    // route, and translating it back to a method name by hand is exactly
    // the friction this toggle removes.
    //
    //   'name'  — always the method name (default; behaviour before #47)
    //   'route' — the HTTP path where the method has one, name otherwise
    //
    // Sticky rather than per-workspace: it encodes a reading habit, which
    // belongs to the person sitting in front of the tool, not to the
    // project they happen to have open.
    const METHOD_LABEL_MODE_KEY = 'bowire_method_label_mode';
    let methodLabelMode = (function () {
        try {
            return localStorage.getItem(METHOD_LABEL_MODE_KEY) === 'route' ? 'route' : 'name';
        } catch { return 'name'; }
    })();
    function persistMethodLabelMode() {
        try { localStorage.setItem(METHOD_LABEL_MODE_KEY, methodLabelMode); } catch {}
    }
    function setMethodLabelMode(mode) {
        methodLabelMode = mode === 'route' ? 'route' : 'name';
        persistMethodLabelMode();
    }

    // Controls the visibility of the filter popup (anchored next to the
    // search bar). Closed by an outside-click handler when open.
    let protocolFilterOpen = false;

    // #156 — favorites-only toggle. Persists per workspace so each
    // project remembers whether the operator likes the focused view.
    // Hydrated below where wsKey() / activeWorkspaceId are reachable.
    let favoritesOnly = false;
    function setFavoritesOnly(v) {
        favoritesOnly = !!v;
        try { localStorage.setItem(wsKey('bowire_favorites_only'), favoritesOnly ? '1' : '0'); }
        catch { /* ignore */ }
    }

    // ---- Command palette / global search ----
    // The topbar has a central search input that both live-filters the
    // sidebar list (via the legacy `searchQuery` state below) AND opens a
    // suggestions dropdown for quick navigation. The dropdown is a mix of
    // methods-that-match, "apply as name filter", protocol-filter actions,
    // and environment switches.
    //
    // Name filter is a distinct, persistent filter surfaced as a chip in
    // the sidebar. `searchQuery` is the transient input value (clears on
    // Esc), `nameFilter` is the promoted-to-chip version (clears only via
    // the chip × or "Clear all"). Both are AND-ed in getFilteredServices.
    // ---- Theme preference (auto / dark / light) ----
    // Three-state cycle: auto → dark → light → auto.
    // 'auto' follows the OS `prefers-color-scheme` media query live via
    // a matchMedia listener wired in init.js. 'dark' / 'light' pin an
    // explicit value and ignore the OS setting.
    //
    // The DOM data-theme attribute always carries the effective theme
    // ('dark' or 'light'), never 'auto' — CSS selectors stay simple.
    const THEME_PREF_KEY = 'bowire_theme_pref';
    let themePreference = (function () {
        try {
            var v = localStorage.getItem(THEME_PREF_KEY);
            return (v === 'dark' || v === 'light' || v === 'auto') ? v : 'auto';
        } catch { return 'auto'; }
    })();
    function getSystemTheme() {
        try {
            return window.matchMedia('(prefers-color-scheme: dark)').matches ? 'dark' : 'light';
        } catch {
            return 'dark';
        }
    }
    function getEffectiveTheme() {
        return themePreference === 'auto' ? getSystemTheme() : themePreference;
    }
    function applyTheme() {
        document.documentElement.setAttribute('data-theme', getEffectiveTheme());
    }
    function setThemePreference(pref) {
        themePreference = (pref === 'dark' || pref === 'light') ? pref : 'auto';
        try { localStorage.setItem(THEME_PREF_KEY, themePreference); } catch {}
        applyTheme();
    }

    const NAME_FILTER_KEY = 'bowire_name_filter';
    let nameFilter = (function () {
        try { return localStorage.getItem(NAME_FILTER_KEY) || ''; }
        catch { return ''; }
    })();
    function setNameFilter(v) {
        nameFilter = v || '';
        try {
            if (nameFilter) localStorage.setItem(NAME_FILTER_KEY, nameFilter);
            else localStorage.removeItem(NAME_FILTER_KEY);
        } catch {}
    }
    let searchSuggestionsOpen = false;
    let searchSuggestionIndex = 0;
    // Cache of the last built suggestion list so keyboard nav can resolve
    // the selected index without rebuilding on every keydown.
    let searchSuggestionCache = [];

    // ---- State ----
    let services = [];
    let selectedMethod = null;
    let selectedService = null;
    // Expanded-state of service groups in the sidebar. Persisted to
    // localStorage so the user's layout survives page reloads — tiny
    // quality-of-life fix for people who repeatedly open the same few
    // service groups. persistExpandedServices() is called from every
    // toggle site and from the auto-expand path in fetchServices.
    const EXPANDED_SERVICES_KEY = 'bowire_expanded_services';
    let expandedServices = (function () {
        try {
            var raw = localStorage.getItem(EXPANDED_SERVICES_KEY);
            if (!raw) return new Set();
            var arr = JSON.parse(raw);
            return new Set(Array.isArray(arr) ? arr : []);
        } catch { return new Set(); }
    })();
    function persistExpandedServices() {
        try {
            localStorage.setItem(EXPANDED_SERVICES_KEY, JSON.stringify(Array.from(expandedServices)));
        } catch {}
    }

    // Expanded-state of source-URL panels in the discover tree. Each
    // URL is a top-level expansion panel that wraps its services so
    // the sidebar reads as "this URL → these services" instead of a
    // flat list. The default is "everything open" (Set holds the
    // explicitly-collapsed entries) — first-time users see their
    // services without having to click a toggle, returning users get
    // their last layout back. Stored as the URLs the user has
    // collapsed so a new URL added later shows up open by default.
    const COLLAPSED_SOURCES_KEY = 'bowire_collapsed_sources';
    let collapsedSources = (function () {
        try {
            var raw = localStorage.getItem(COLLAPSED_SOURCES_KEY);
            if (!raw) return new Set();
            var arr = JSON.parse(raw);
            return new Set(Array.isArray(arr) ? arr : []);
        } catch { return new Set(); }
    })();
    function persistCollapsedSources() {
        try {
            localStorage.setItem(COLLAPSED_SOURCES_KEY, JSON.stringify(Array.from(collapsedSources)));
        } catch {}
    }
    function isSourceExpanded(originUrl) {
        return !collapsedSources.has(originUrl || '');
    }
    function toggleSourceExpanded(originUrl) {
        var key = originUrl || '';
        if (collapsedSources.has(key)) collapsedSources.delete(key);
        else collapsedSources.add(key);
        persistCollapsedSources();
    }
    let searchQuery = '';

    // ---- Discovery State ----
    // Drives the empty-state landing page in render-main.js so the user
    // gets a context-sensitive view depending on what's currently in
    // flight or has failed. fetchServices flips isLoadingServices around
    // its work and writes per-URL error messages to discoveryErrors;
    // landing.js' detectLandingState reads both to pick a state.
    let isLoadingServices = false;
    let discoveryErrors = {};   // { [url]: error message }
    // #534 — per-plugin discovery diagnostics. The /api/services
    // ProblemDetails body carries an `attempts` array (one entry per
    // probed plugin, outcome ok|empty|error|timeout) and an optional
    // `hint`; api.js' _recordDiscoveryProblem is the only writer,
    // landing.js' renderDiscoveryDiagnostics the only reader. Keyed
    // exactly like discoveryErrors: a server URL, or the literal
    // '(embedded)' for the URL-less host probe.
    let discoveryAttempts = {};          // { [key]: [{pluginId, plugin, outcome, servicesFound, durationMs, message}] }
    let discoveryHints = {};             // { [key]: hint string }
    let discoveryDiagnosticsOpen = new Set(); // keys whose attempt list is expanded
    // AI drawer (#90). Was a tab in the response pane; now a workbench-
    // wide side drawer that persists across method/service switches and
    // coexists with the response view. Open state mirrored to
    // localStorage so the user's preference is sticky across reloads.
    let aiDrawerOpen = false;
    try { aiDrawerOpen = localStorage.getItem('bowire_ai_drawer_open') === '1'; } catch { /* ignore */ }
    // #299 — unified right-side drawer. When Assistant + Help are
    // both open, they share one chrome with a tab strip; this tracks
    // which tab is active. Defaults to 'assistant'; flipped by the
    // toggle handlers whenever the user opens (or clicks the tab of)
    // a specific panel.
    let rightDrawerActiveTab = 'assistant';
    try {
        var _rd = localStorage.getItem('bowire_right_drawer_active_tab');
        // #324 — Help moved out of the drawer into its own rail;
        // 'help' is no longer a valid right-drawer tab id, so a stale
        // value falls back to 'assistant'. Console lives as a bottom-
        // attached drawer per #164 v2 and was never a right-drawer
        // tab. Tests + Activity stay valid.
        // #251 — 'shelf' joins the valid set.
        if (_rd === 'assistant' || _rd === 'tests' || _rd === 'activity' || _rd === 'shelf') rightDrawerActiveTab = _rd;
    } catch { /* ignore */ }
    // #164 — Tests drawer state. Mirrors aiDrawerOpen / helpDrawerOpen;
    // when on, Tests joins the unified right-drawer tab strip with its
    // own pass/fail accessory + per-method assertions UI. Persisted so
    // the operator's choice is sticky across reloads.
    let testsDrawerOpen = false;
    try { testsDrawerOpen = localStorage.getItem('bowire_tests_drawer_open') === '1'; } catch { /* ignore */ }
    // #164 v2 — Console height for the bottom-attached drawer.
    // Clamped at render time (80 px floor, 70 % viewport ceiling) but
    // stored as raw px so resize survives reloads. Default 240 px is
    // wide enough to show 3-4 log rows without dominating the workbench.
    // #164 v3 — Activity-rail overflow popover. Opens when the user
    // clicks the '…' button that appears once a mode no longer fits in
    // the vertical rail (e.g. console drawer eats half the height).
    // Session-only; resetting on reload is fine because the menu is
    // ephemeral by nature.
    /// #696 — run `fn` after the current task, for POST-MOUNT WIRING: code
    /// that re-resolves nodes by id and attaches behaviour to them.
    ///
    /// A frame is the right moment when there is going to be one. A hidden
    /// tab has none — browsers do not service requestAnimationFrame while
    /// `document.visibilityState === "hidden"` — and every callback queued
    /// there simply never runs. Measured in a running workbench: 7
    /// scheduled, 0 run. So a workbench restored into a background tab used
    /// to mount with its wiring absent, and anything that latched a flag
    /// before scheduling stayed latched for the rest of the session.
    ///
    /// Callers that MEASURE (offsetWidth, getBoundingClientRect, scroll
    /// positions) or animate must keep calling requestAnimationFrame
    /// directly: a hidden tab reports zero-sized boxes, so running them
    /// early would compute a wrong layout rather than no layout. Those sites
    /// carry a one-line note saying so.
    function afterRender(fn) {
        if (typeof requestAnimationFrame !== 'function') { setTimeout(fn, 16); return; }
        try {
            if (typeof document !== 'undefined' && document.visibilityState === 'hidden') {
                setTimeout(fn, 0);
                return;
            }
        } catch { /* no document — fall through to the frame */ }
        requestAnimationFrame(fn);
    }

    let railOverflowOpen = false;
    // #249 Phase 2 — the "add a rail" picker at the bottom of the strip.
    // Separate from railOverflowOpen: that one lists rails already on but
    // out of vertical room, this one lists rails the operator has never
    // switched on. Same popover chrome, different question.
    let railAddOpen = false;
    // #250 — the split-toggle's right-click picker. Separate from the
    // click cycle: the cycle is for "next one please", this is for
    // "that one".
    let splitModeMenuOpen = false;
    let consoleHeight = 240;
    try {
        var _ch = parseInt(localStorage.getItem('bowire_console_height') || '', 10);
        if (_ch > 0 && _ch < 4000) consoleHeight = _ch;
    } catch { /* ignore */ }
    function persistConsoleHeight() {
        try { localStorage.setItem('bowire_console_height', String(consoleHeight)); }
        catch { /* ignore */ }
    }
    // #1243 — the right drawer's width in px, set with its splitter as the
    // sidebar's is with its own. 0 means "the stylesheet's default" (360 px).
    let rightDrawerWidth = 0;
    try {
        var _rdw = parseInt(localStorage.getItem('bowire_right_drawer_width') || '', 10);
        if (_rdw > 0 && _rdw < 4000) rightDrawerWidth = _rdw;
    } catch { /* ignore */ }
    function persistRightDrawerWidth() {
        try {
            if (rightDrawerWidth > 0) localStorage.setItem('bowire_right_drawer_width', String(rightDrawerWidth));
            else localStorage.removeItem('bowire_right_drawer_width');
        } catch { /* ignore */ }
    }
    // #168 / #194 — Workbench-wide action log. Central record of every
    // reversible operator action; surfaces as the Statusbar Activity
    // pill + an Activity tab in the unified right drawer + Ctrl/Cmd+Z
    // + per-rail undo trail strip.
    //
    // State shape (in-memory):
    //   { id, ts, kind, title, rail, undoFn, redoFn, undoSpec, status }
    //     status: 'available' | 'undone' | 'expired'
    //     rail:   optional sidebar rail id ('recordings' | 'workspaces'
    //             | 'collections' | 'environments' | 'flows' | 'favorites'
    //             | 'settings'); drives the per-rail trail visualisation.
    //     undoSpec: serializable instructions consumed by a kind-specific
    //               resolver. When present, the entry survives reload —
    //               the resolver runs at hydrate-time to rebuild undoFn /
    //               redoFn from durable state. When absent, the entry
    //               degrades to 'expired' after reload (legacy closure-
    //               only path, kept for one-off mutations that can't be
    //               cheaply serialised).
    //
    // Persistence: metadata + undoSpec. Reload pipes each entry through
    // _ACTION_RESOLVERS[kind]; resolvers rebuild the undoFn / redoFn
    // from the spec so Ctrl/Cmd+Z keeps working after a workbench
    // restart. Entries whose kind has no resolver (or whose undoSpec
    // got dropped) come back as 'expired' so the timeline still tells
    // the operator what happened. TTL aligned with the trash (30
    // days); cap at ACTION_LOG_MAX entries so the log doesn't grow
    // unbounded under a long session.
    const ACTION_LOG_KEY = 'bowire_action_log';
    const ACTION_LOG_MAX = 200;
    const ACTION_LOG_TTL_MS = 30 * 24 * 60 * 60 * 1000;
    let actionLog = [];
    let actionLogRedoStack = [];
    let activityDrawerOpen = false;
    try { activityDrawerOpen = localStorage.getItem('bowire_activity_drawer_open') === '1'; } catch { /* ignore */ }

    // #194 — Activity-tab multi-select. Tracks which entry ids the
    // operator has checked in the drawer so 'Undo selected' can
    // sequentially roll back several entries in newest-first order.
    // Session-only; resets on reload + drawer-close so a stale
    // selection doesn't haunt the next visit.
    let activitySelected = new Set();

    // #194 — Resolver registry. Each `kind` registers a small handler
    // that converts a serialisable undoSpec back into mutations of the
    // live workbench state. The resolver is the only piece that knows
    // how to re-apply the inverse of a given mutation; the action log
    // itself only manages the timeline + ordering. Resolvers must
    // tolerate stale data — by the time hydrate runs the rest of the
    // workbench may have moved on (entity gone, workspace switched,
    // …), so they return a no-op fn when reconstitution isn't safe
    // rather than throwing.
    var _ACTION_RESOLVERS = {};
    function registerActionResolver(kind, fn) {
        if (!kind || typeof fn !== 'function') return;
        _ACTION_RESOLVERS[kind] = fn;
    }

    function _resolveUndoFn(entry) {
        if (!entry || !entry.kind) return null;
        var resolver = _ACTION_RESOLVERS[entry.kind];
        if (!resolver) return null;
        try {
            var resolved = resolver(entry.undoSpec || {}, entry);
            if (!resolved) return null;
            // Resolvers return either a plain fn (undo only) or
            // { undo, redo } so a hydrated entry can support redo
            // too.
            if (typeof resolved === 'function') return { undo: resolved, redo: null };
            return {
                undo: typeof resolved.undo === 'function' ? resolved.undo : null,
                redo: typeof resolved.redo === 'function' ? resolved.redo : null
            };
        } catch (e) {
            console.warn('[actionLog] resolver failed', entry.kind, e);
            return null;
        }
    }

    function _loadActionLogFromStorage() {
        try {
            var raw = localStorage.getItem(wsKey(ACTION_LOG_KEY));
            if (!raw) return [];
            var parsed = JSON.parse(raw);
            if (!Array.isArray(parsed)) return [];
            var cutoff = Date.now() - ACTION_LOG_TTL_MS;
            return parsed
                .filter(function (e) { return e && typeof e.ts === 'number' && e.ts > cutoff; })
                .map(function (e) {
                    // #194 — rehydrate undoFn / redoFn from undoSpec
                    // via the kind's resolver. When no resolver is
                    // registered (or the entry has no spec — legacy
                    // closure-only path), the entry degrades to
                    // 'expired' as before.
                    var rehydrated = (e.status === 'available') ? _resolveUndoFn(e) : null;
                    if (rehydrated && rehydrated.undo) {
                        e.status = 'available';
                        e.undoFn = rehydrated.undo;
                        e.redoFn = rehydrated.redo || null;
                    } else {
                        e.status = 'expired';
                        e.undoFn = null;
                        e.redoFn = null;
                    }
                    return e;
                });
        } catch { return []; }
    }
    function _persistActionLog() {
        try {
            var slim = actionLog.map(function (e) {
                return {
                    id: e.id,
                    ts: e.ts,
                    kind: e.kind,
                    // #689 — the key and its data, not the sentence. A rendered
                    // title freezes whichever language was active when the action
                    // happened, and nothing afterwards knows what it once meant.
                    titleKey: e.titleKey || null,
                    titleParams: e.titleParams || null,
                    // Entries written before the change carry this and no key.
                    title: e.title || null,
                    rail: e.rail || null,
                    undoSpec: e.undoSpec || null,
                    status: e.status === 'available' ? 'available' : e.status
                };
            });
            localStorage.setItem(wsKey(ACTION_LOG_KEY), JSON.stringify(slim));
        } catch { /* quota / disabled — non-fatal */ }
    }
    /**
     * What an action-log entry reads as, resolved now rather than when it happened
     * (#689).
     *
     * The drawer used to paint `entry.title`, a sentence translated once and written
     * to storage. Switching the interface language left every existing row in the old
     * one, and a row recorded before a translation existed stayed English for good.
     * A translated string written into data is worse than an untranslated one: it
     * freezes a language, it travels through a `.bww` export into somebody else's
     * workspace, and nothing can correct it later because nothing knows what it meant.
     *
     * Entries from before this carry `title` and no key; they keep rendering verbatim,
     * which is the most that can be done for them. The log is not migrated — it is a
     * rolling window, and the old rows age out on their own.
     */
    function actionTitle(entry) {
        if (!entry) return '';
        if (entry.titleKey) return t(entry.titleKey, entry.titleParams || undefined);
        return entry.title || entry.kind || '';
    }

    function recordAction(opts) {
        if (!opts) return null;
        // Either a runtime closure or a resolvable spec is required.
        // No spec + no fn = nothing to undo, drop silently.
        if (typeof opts.undo !== 'function' && !opts.undoSpec) return null;
        var entry = {
            id: 'act_' + Math.random().toString(36).slice(2, 10),
            ts: Date.now(),
            kind: opts.kind || 'unknown',
            // #689 — `titleKey` + `titleParams` is the shape to use. `title` stays
            // for the entries already in storage and for a caller that genuinely has
            // no key; actionTitle() below reads whichever is there.
            //
            // The parameters are operator data — a workspace name, a count — and
            // they are stored as data, interpolated when the row is painted. A
            // workspace renamed afterwards still reads under its old name in the
            // log, which is right: that is what the entry is about.
            titleKey: opts.titleKey || null,
            titleParams: opts.titleParams || null,
            title: opts.title || null,
            rail: opts.rail || null,
            undoSpec: opts.undoSpec || null,
            undoFn: typeof opts.undo === 'function' ? opts.undo : null,
            redoFn: typeof opts.redo === 'function' ? opts.redo : null,
            status: 'available'
        };
        // If only a spec was passed, materialise the undoFn through
        // the resolver so the in-session undo works immediately —
        // otherwise the operator would have to reload to get the
        // first undo to fire, which would defeat the point.
        if (!entry.undoFn && entry.undoSpec) {
            var resolved = _resolveUndoFn(entry);
            if (resolved && resolved.undo) {
                entry.undoFn = resolved.undo;
                entry.redoFn = entry.redoFn || resolved.redo || null;
            }
        }
        if (!entry.undoFn) return null;
        actionLog.unshift(entry);
        if (actionLog.length > ACTION_LOG_MAX) actionLog.length = ACTION_LOG_MAX;
        // Recording a new action invalidates the redo stack (matches
        // VS Code / IntelliJ semantics — a new edit after an undo
        // drops the redoable future).
        actionLogRedoStack = [];
        _persistActionLog();
        return entry;
    }
    function undoLastAction() {
        var i = actionLog.findIndex(function (e) {
            return e.status === 'available' && typeof e.undoFn === 'function';
        });
        if (i < 0) return null;
        var entry = actionLog[i];
        try {
            entry.undoFn();
            entry.status = 'undone';
            if (entry.redoFn) actionLogRedoStack.unshift(entry);
            _persistActionLog();
            return entry;
        } catch (err) {
            console.warn('[actionLog] undo failed', entry.kind, err);
            return null;
        }
    }
    function redoLastAction() {
        if (actionLogRedoStack.length === 0) return null;
        var entry = actionLogRedoStack.shift();
        if (!entry || typeof entry.redoFn !== 'function') return null;
        try {
            entry.redoFn();
            entry.status = 'available';
            _persistActionLog();
            return entry;
        } catch (err) {
            console.warn('[actionLog] redo failed', entry.kind, err);
            return null;
        }
    }
    // #194 — Bulk undo. Walks N available entries from the head of
    // the log, calling their undoFn in order. Returns the entries
    // actually rolled back so the caller can report a count. Used by
    // Ctrl/Cmd+Z auto-repeat (each keydown calls undoLastAction once
    // — handled in init.js) and by the Activity tab's 'Undo selected'
    // button.
    function undoActionsByIds(ids) {
        if (!Array.isArray(ids) || ids.length === 0) return [];
        // Walk in the order the entries appear in the log (newest
        // first) so undoing 'rename foo' then 'delete foo' applies
        // the inverse in the original order — same semantics as
        // pressing Ctrl/Cmd+Z N times.
        var idSet = {};
        ids.forEach(function (id) { idSet[id] = true; });
        var rolled = [];
        for (var i = 0; i < actionLog.length; i++) {
            var entry = actionLog[i];
            if (!idSet[entry.id]) continue;
            if (entry.status !== 'available') continue;
            if (typeof entry.undoFn !== 'function') continue;
            try {
                entry.undoFn();
                entry.status = 'undone';
                if (entry.redoFn) actionLogRedoStack.unshift(entry);
                rolled.push(entry);
            } catch (err) {
                console.warn('[actionLog] bulk-undo failed', entry.kind, err);
            }
        }
        if (rolled.length > 0) _persistActionLog();
        return rolled;
    }
    function availableActionCount() {
        var n = 0;
        for (var i = 0; i < actionLog.length; i++) {
            if (actionLog[i].status === 'available') n++;
        }
        return n;
    }
    // #296 — next-action labels for the topbar Undo / Redo button
    // tooltips. Mirrors the same lookup undoLastAction does (first
    // available entry from the head of the log) so the tooltip
    // accurately previews the action a click will roll back.
    function nextUndoLabel() {
        for (var i = 0; i < actionLog.length; i++) {
            if (actionLog[i].status === 'available'
                && typeof actionLog[i].undoFn === 'function') {
                return actionLog[i].title || actionLog[i].kind || null;
            }
        }
        return null;
    }
    function nextRedoLabel() {
        if (!Array.isArray(actionLogRedoStack) || actionLogRedoStack.length === 0) return null;
        var head = actionLogRedoStack[0];
        return head ? (head.title || head.kind || null) : null;
    }
    function clearActionLog() {
        actionLog = [];
        actionLogRedoStack = [];
        activitySelected.clear();
        _persistActionLog();
    }
    // One-shot hydrate guard. wsKey() resolves off activeWorkspaceId
    // which isn't set until much later in prologue's init, so the load
    // can't run at the declaration site. render() calls this on every
    // pass; the flag means we only pay the localStorage read once.
    let _actionLogHydrated = false;
    function hydrateActionLog() {
        if (_actionLogHydrated) return;
        _actionLogHydrated = true;
        actionLog = _loadActionLogFromStorage();
    }

    // Security drawer (#111). Peer of the AI drawer, lives on the
    // right edge of the body with its own topbar toggle. Hosts the
    // threat-model + template-suggest surfaces that used to live
    // inside the AI drawer; the AI drawer stays focused on hints +
    // chat. Open state mirrored to localStorage so the user's
    // preference is sticky across reloads.
    let securityDrawerOpen = false;
    try { securityDrawerOpen = localStorage.getItem('bowire_security_drawer_open') === '1'; } catch { /* ignore */ }

    // #129 — topbar overflow menu (Theme + About + Settings). Session-
    // only; not persisted to localStorage so a reload starts with the
    // menu closed. Closes on Esc / outside click via init.js handlers.
    let topbarOverflowOpen = false;
    // #297 — responsive horizontal overflow for the topbar's right
    // cluster. When the cluster doesn't fit, low-priority buttons
    // (About → Help → Theme → AI → Trash → Redo → Undo, in collapse
    // order) fold into a ⋮ menu opened with this flag. Session-only —
    // reloads start closed, the layout pass re-decides what's hidden
    // each render. Mirrors railOverflowOpen (#164 v3) one-for-one.
    let topbarRightOverflowOpen = false;
    // #116 workspace switcher menu — open/closed.
    let workspaceMenuOpen = false;
    // #296 — "Add to…" menu in the method header. Anchored to the
    // header button so clicking outside closes it. Stays as a single
    // boolean because at most one method header is on screen at a time.
    let methodAddToMenuOpen = false;
    // #166 — Keyboard shortcut sheet (Ctrl/Cmd+/). Session-only; the
    // sheet is informational, no benefit in remembering it across
    // reloads.
    let shortcutSheetOpen = false;

    // #169 — Hint dismiss store. Single localStorage key holds an
    // object { hintId → { dismissedAt, scope: 'session'|'permanent',
    // label? } }. Session-scoped entries are echoed to sessionStorage
    // so they vanish on cold start; permanent ones survive until the
    // operator re-enables them from Settings → General → "Hints and
    // warnings". The store is the single source of truth for both
    // renderAlertBar and renderEmptyCard so the Settings list can
    // show every dismissed hint regardless of which surface dismissed
    // it.
    const BOWIRE_DISMISSED_HINTS_KEY = 'bowire_dismissed_hints';
    let bowireDismissedHints = {};
    try {
        var rawDH = localStorage.getItem(BOWIRE_DISMISSED_HINTS_KEY);
        if (rawDH) {
            var parsedDH = JSON.parse(rawDH);
            if (parsedDH && typeof parsedDH === 'object') bowireDismissedHints = parsedDH;
        }
    } catch { /* corrupt — start fresh */ }
    function persistDismissedHints() {
        try { localStorage.setItem(BOWIRE_DISMISSED_HINTS_KEY, JSON.stringify(bowireDismissedHints)); }
        catch { /* quota / disabled storage — survive gracefully */ }
    }
    function isHintDismissed(hintId) {
        if (!hintId) return false;
        var entry = bowireDismissedHints[hintId];
        if (entry && entry.scope === 'permanent') return true;
        if (entry && entry.scope === 'session') {
            try { return sessionStorage.getItem('bowire_hint_session_' + hintId) === '1'; }
            catch { return true; }
        }
        return false;
    }
    function dismissHint(hintId, scope, label) {
        if (!hintId) return;
        var when = Date.now();
        bowireDismissedHints[hintId] = {
            dismissedAt: when,
            scope: scope === 'permanent' ? 'permanent' : 'session',
            label: label || bowireDismissedHints[hintId]?.label || hintId
        };
        persistDismissedHints();
        if (scope === 'session') {
            try { sessionStorage.setItem('bowire_hint_session_' + hintId, '1'); }
            catch { /* ignore */ }
        }
    }
    function undismissHint(hintId) {
        if (!hintId) return;
        delete bowireDismissedHints[hintId];
        persistDismissedHints();
        try { sessionStorage.removeItem('bowire_hint_session_' + hintId); }
        catch { /* ignore */ }
    }
    function resetAllDismissedHints() {
        var ids = Object.keys(bowireDismissedHints);
        bowireDismissedHints = {};
        persistDismissedHints();
        for (var i = 0; i < ids.length; i++) {
            try { sessionStorage.removeItem('bowire_hint_session_' + ids[i]); }
            catch { /* ignore */ }
        }
    }
    function listDismissedHints() {
        return Object.keys(bowireDismissedHints).map(function (id) {
            var e = bowireDismissedHints[id];
            return {
                id: id,
                label: e.label || id,
                scope: e.scope,
                dismissedAt: e.dismissedAt
            };
        }).sort(function (a, b) { return (b.dismissedAt || 0) - (a.dismissedAt || 0); });
    }
    // #116 — selected workspace in the rail-mode detail view.
    let workspacesSelectedId = null;
    // #192 — Workspaces tree state. Per-workspace expansion + an
    // optional sub-node selection so the operator can click e.g. a
    // specific URL leaf and the main pane jumps straight to that URL's
    // editor. Persisted across reloads so collapse state survives.
    let workspaceTreeExpanded = {};
    try {
        var rawWTE = localStorage.getItem('bowire_workspace_tree_expanded');
        if (rawWTE) {
            var parsedWTE = JSON.parse(rawWTE);
            if (parsedWTE && typeof parsedWTE === 'object') workspaceTreeExpanded = parsedWTE;
        }
    } catch { /* corrupt — start fresh */ }
    function persistWorkspaceTreeExpanded() {
        try { localStorage.setItem('bowire_workspace_tree_expanded', JSON.stringify(workspaceTreeExpanded)); }
        catch { /* quota / disabled — survive */ }
    }
    function isWorkspaceTreeNodeExpanded(key, defaultOpen) {
        if (workspaceTreeExpanded[key] === undefined) return !!defaultOpen;
        return !!workspaceTreeExpanded[key];
    }
    function toggleWorkspaceTreeNode(key, defaultOpen) {
        var cur = isWorkspaceTreeNodeExpanded(key, defaultOpen);
        workspaceTreeExpanded[key] = !cur;
        persistWorkspaceTreeExpanded();
    }
    // Sub-selection inside a workspace subtree: { wsId, kind, value }
    // kind ∈ 'workspace' | 'sources' | 'url' | 'environments' |
    //        'collections' | 'recordings' | 'settings'
    let workspaceTreeSelection = { kind: 'workspace' };
    // #276 — Workspaces sidebar search + sort. Search is session-only
    // (Postman-style: each rail starts unfiltered after reload). Sort
    // persists so the operator's preferred order survives reload.
    //
    // #279 — default changed from 'lastUsed' to 'alphabetical'. The
    // last-used mode auto-promotes whichever workspace the operator
    // just switched to, which feels like the list is "jumping under
    // them" — every workspace switch reshuffled the sidebar / chip /
    // overview. Alphabetical is the least-surprising default; the old
    // last-used behaviour is still available as an explicit opt-in,
    // and a brand-new 'manual' mode lets the operator pin a custom
    // order via drag-drop on the overview.
    //
    //   'alphabetical' (default) → A→Z by display name (stable)
    //   'created'                → newest first by createdAt
    //   'lastUsed'               → most-recently-switched-to first
    //                              (opt-in: reorders on every switch)
    //   'manual'                 → operator-defined order via drag-drop
    //                              in the overview; persisted as an
    //                              explicit id array
    let workspacesSearchQuery = '';
    let workspacesSortBy = 'alphabetical';
    try {
        var rawWsSort = localStorage.getItem('bowire_workspaces_sort');
        if (rawWsSort === 'lastUsed' || rawWsSort === 'alphabetical'
            || rawWsSort === 'created' || rawWsSort === 'manual') {
            workspacesSortBy = rawWsSort;
        }
    } catch { /* corrupt — keep default */ }
    function setWorkspacesSortBy(mode) {
        if (mode !== 'lastUsed' && mode !== 'alphabetical'
            && mode !== 'created' && mode !== 'manual') return;
        workspacesSortBy = mode;
        try { localStorage.setItem('bowire_workspaces_sort', mode); }
        catch { /* quota / disabled — survive */ }
    }
    // #279 — manual ordering. Explicit array of workspace ids; positions
    // not in the array fall back to the end (sorted alphabetically
    // amongst themselves) so a brand-new workspace doesn't vanish from
    // the list. Persisted per browser as a cross-workspace user
    // preference (not per-workspace) — the order is a property of the
    // list, not of any single workspace.
    const WORKSPACES_MANUAL_ORDER_KEY = 'bowire_workspaces_manual_order';
    let workspacesManualOrder = [];
    try {
        var rawWsManual = localStorage.getItem(WORKSPACES_MANUAL_ORDER_KEY);
        if (rawWsManual) {
            var parsedWsManual = JSON.parse(rawWsManual);
            if (Array.isArray(parsedWsManual)) {
                workspacesManualOrder = parsedWsManual.filter(function (v) {
                    return typeof v === 'string';
                });
            }
        }
    } catch { /* corrupt — start empty */ }
    function persistWorkspacesManualOrder() {
        try { localStorage.setItem(WORKSPACES_MANUAL_ORDER_KEY, JSON.stringify(workspacesManualOrder)); }
        catch { /* quota / disabled — survive */ }
    }
    function setWorkspacesManualOrder(ids) {
        if (!Array.isArray(ids)) return;
        workspacesManualOrder = ids.filter(function (v) {
            return typeof v === 'string';
        });
        persistWorkspacesManualOrder();
    }
    // Move workspace `id` to position `toIdx` in the manual order. Used
    // by the overview's drag-drop handler. Re-anchors the manual order
    // against the current visible list so positions don't drift when
    // workspaces have been added/removed since the order was last set.
    function moveWorkspaceManualOrder(id, toIdx) {
        if (!id || typeof toIdx !== 'number') return;
        // Build the "current" order: start from the persisted manual
        // order, drop ids no longer in workspaces, then append any
        // workspaces that aren't yet in the order (alphabetical so the
        // tail is deterministic).
        var present = {};
        workspaces.forEach(function (w) { present[w.id] = true; });
        var current = workspacesManualOrder.filter(function (x) { return present[x]; });
        var missing = workspaces
            .filter(function (w) { return current.indexOf(w.id) === -1; })
            .sort(function (a, b) { return (a.name || '').localeCompare(b.name || ''); })
            .map(function (w) { return w.id; });
        current = current.concat(missing);
        var fromIdx = current.indexOf(id);
        if (fromIdx < 0) return;
        if (toIdx < 0) toIdx = 0;
        if (toIdx > current.length) toIdx = current.length;
        // Single-step splice — remove then re-insert. Match the
        // semantics flows.js / proxy use: the caller passes the
        // intended final position assuming the item has already been
        // lifted from its current spot.
        current.splice(fromIdx, 1);
        if (toIdx > fromIdx) toIdx--;
        current.splice(toIdx, 0, id);
        setWorkspacesManualOrder(current);
    }
    // Reset the sort back to the canonical alphabetical order. Also
    // clears any manual order so a stale drag-drop arrangement doesn't
    // resurface the next time the operator flips back to 'manual'.
    function resetWorkspacesSort() {
        setWorkspacesSortBy('alphabetical');
        workspacesManualOrder = [];
        persistWorkspacesManualOrder();
    }
    // Shared sorter — every surface (sidebar tree, topbar dropdown,
    // overview list) routes through here so the four modes are
    // implemented in exactly one place.
    function _sortWorkspaceList(list) {
        if (workspacesSortBy === 'alphabetical') {
            list.sort(function (a, b) {
                return (a.name || '').localeCompare(b.name || '');
            });
        } else if (workspacesSortBy === 'created') {
            list.sort(function (a, b) {
                return (b.createdAt || 0) - (a.createdAt || 0);
            });
        } else if (workspacesSortBy === 'manual') {
            // Index lookup: known ids carry their persisted position,
            // anything not yet in the manual order anchors past the
            // end (Infinity) so brand-new workspaces append to the
            // tail rather than silently jumping to position 0. Ties at
            // the tail break alphabetically so the trailing block is
            // deterministic.
            var idx = {};
            workspacesManualOrder.forEach(function (id, i) { idx[id] = i; });
            list.sort(function (a, b) {
                var aI = (a.id in idx) ? idx[a.id] : Infinity;
                var bI = (b.id in idx) ? idx[b.id] : Infinity;
                if (aI !== bI) return aI - bI;
                return (a.name || '').localeCompare(b.name || '');
            });
        } else {
            // lastUsed — most recently opened first, falling back to
            // createdAt so a workspace that was never explicitly
            // switched-to (e.g. just imported) still has a sensible
            // anchor.
            list.sort(function (a, b) {
                var aL = a.lastOpenedAt || a.createdAt || 0;
                var bL = b.lastOpenedAt || b.createdAt || 0;
                return bL - aL;
            });
        }
        return list;
    }
    // Sort-only (no filter) — used by surfaces that don't have their
    // own search input (topbar dropdown, workspaces overview list).
    // The sort setting applies cross-cuttingly via the shared
    // workspacesSortBy state; only the sidebar's filterbar layers
    // the search filter on top via getSortedFilteredWorkspaces.
    function getSortedWorkspaces() {
        var list = Array.isArray(workspaces) ? workspaces.slice() : [];
        return _sortWorkspaceList(list);
    }
    function getSortedFilteredWorkspaces() {
        var list = Array.isArray(workspaces) ? workspaces.slice() : [];
        var q = (workspacesSearchQuery || '').trim().toLowerCase();
        if (q) {
            list = list.filter(function (w) {
                return (w.name || '').toLowerCase().indexOf(q) !== -1;
            });
        }
        return _sortWorkspaceList(list);
    }
    // #152 — selected URL in the Sources rail-mode detail view.
    let sourcesSelectedUrl = null;
    // #152 v3 — multi-select state on the Sources list (reuses the
    // #143 selection model: Set of urls + anchor index).
    let sourcesSelected = new Set();
    // #362 — Sources sidebar search + sort (session-only search).
    let sourcesSearchQuery = '';
    let sourcesSortBy = '';
    let sourcesSelectionAnchor = null;

    // #152 v2 — per-URL header bag. Keys are URLs (the full string
    // the operator typed, including the 'rest@' / 'graphql@' prefix
    // if present); values are { header: value } maps. Applied to
    // every request invoked against the matching URL by api.js's
    // request-header builder.
    //
    // Storage key wsKey-wrapped so each workspace owns its own set
    // — Auth tokens for 'staging' shouldn't bleed into 'production'.
    let urlHeaders = {};
    try {
        var rawUrlHeaders = localStorage.getItem(wsKey('bowire_url_headers'));
        if (rawUrlHeaders) urlHeaders = JSON.parse(rawUrlHeaders) || {};
    } catch { /* corrupt; reset */ }
    function persistUrlHeaders() {
        try { localStorage.setItem(wsKey('bowire_url_headers'), JSON.stringify(urlHeaders)); markSaved(t('save.urlHeaders')); }
        catch (e) { markSaveFailed(t('save.urlHeaders'), e); }
    }
    function getUrlHeaders(url) {
        if (!url) return {};
        return Object.assign({}, urlHeaders[url] || {});
    }
    function setUrlHeader(url, key, value) {
        if (!url || !key) return;
        if (!urlHeaders[url]) urlHeaders[url] = {};
        urlHeaders[url][key] = value;
        persistUrlHeaders();
    }
    function deleteUrlHeader(url, key) {
        if (!url || !key) return;
        if (!urlHeaders[url]) return;
        delete urlHeaders[url][key];
        if (Object.keys(urlHeaders[url]).length === 0) delete urlHeaders[url];
        persistUrlHeaders();
    }

    // #152 v3 — per-URL metadata. Sister bag to urlHeaders. Carries
    // operator-visible identity for a URL (custom name shown in
    // dropdowns, color dot in the source list) without rewriting
    // the serverUrls[] array shape — entries there stay raw URL
    // strings so existing code paths keep working.
    // `var` (not `let`) so that the alias helpers above can do a
    // safe `typeof urlMeta` check before this block runs at boot —
    // ensureAliasForUrl is invoked via serverUrls.forEach() earlier
    // in the module, and `let` would throw on temporal-dead-zone
    // access from there. `var` is hoisted to `undefined` so the
    // typeof guard returns 'undefined' cleanly until the assignment
    // below replaces it with the live store.
    var urlMeta = {};
    try {
        var rawUrlMeta = localStorage.getItem(wsKey('bowire_url_meta'));
        if (rawUrlMeta) urlMeta = JSON.parse(rawUrlMeta) || {};
    } catch { /* corrupt; reset */ }
    function persistUrlMeta() {
        try { localStorage.setItem(wsKey('bowire_url_meta'), JSON.stringify(urlMeta)); markSaved(t('save.urlMeta')); }
        catch (e) { markSaveFailed(t('save.urlMeta'), e); }
    }
    function getUrlMeta(url) {
        if (!url) return {};
        // Boot-order guard: var urlMeta = {} (line 956) is hoisted to
        // undefined but only ASSIGNED later, while these accessors are
        // hoisted as function declarations and reachable from boot-time
        // call paths like serverUrls.forEach(ensureAliasForUrl) at line
        // 293. Without the guard, the very first ensureAliasForUrl call
        // — which routes through setUrlMeta — explodes with
        // "Cannot read properties of undefined (reading '<url>')".
        if (typeof urlMeta === 'undefined' || urlMeta == null) return {};
        return Object.assign({}, urlMeta[url] || {});
    }
    function setUrlMeta(url, patch) {
        if (!url || !patch) return;
        if (typeof urlMeta === 'undefined' || urlMeta == null) return;
        if (!urlMeta[url]) urlMeta[url] = {};
        Object.assign(urlMeta[url], patch);
        persistUrlMeta();
    }
    function removeUrlMeta(url) {
        if (!url) return;
        if (typeof urlMeta === 'undefined' || urlMeta == null) return;
        if (urlMeta[url]) { delete urlMeta[url]; persistUrlMeta(); }
    }

    // Extract a protocol hint from the URL's prefix syntax
    // (rest@..., graphql@..., grpc@...). Returns null when no
    // prefix is present — discovery still finds the protocol.
    function getUrlProtocolHint(url) {
        if (!url) return null;
        var m = String(url).match(/^([a-z]+)@/i);
        return m ? m[1].toLowerCase() : null;
    }

    // Stable normaliser for service-count lookups. Some code paths
    // store originUrl as the raw user input (prefix included), some
    // as the resolved URL minus prefix. Compare both forms so the
    // count in the Sources sidebar matches reality.
    function _stripUrlPrefix(url) {
        if (!url) return url;
        return String(url).replace(/^[a-z]+@/i, '');
    }
    function urlMatchesService(url, svc) {
        if (!svc || !svc.originUrl || !url) return false;
        if (svc.originUrl === url) return true;
        return _stripUrlPrefix(svc.originUrl) === _stripUrlPrefix(url);
    }

    // #254 — Per-URL "auto-discover prompt already offered" set.
    //
    // The Freeform request-builder offers a one-shot prompt after a
    // successful 2xx invoke against a URL that ISN'T in the workspace's
    // Sources list yet, asking the operator if they want to discover
    // the schema for that URL. The prompt must appear only ONCE per
    // URL — accepting OR dismissing it parks the URL here, so a
    // subsequent successful call against the same URL stays quiet.
    //
    // Workspace-scoped: each workspace tracks its own asked set.
    // Switching between workspaces ('staging' vs 'production' vs a
    // throwaway scratch ws) gives each one its own first-time prompt.
    // Storage shape is a plain { [normalisedUrl]: { at, action } }
    // dict — the timestamp helps with debugging, `action` records
    // whether the operator accepted ('discover') or dismissed ('skip').
    //
    // Normalisation: URLs are keyed by origin + pathname (no query,
    // no fragment) so retrying the same endpoint with different
    // query strings doesn't re-trigger the prompt. Malformed URLs
    // fall back to the raw string so we never crash the response
    // pane on a typo.
    const AUTO_DISCOVER_ASKED_KEY = 'bowire_auto_discover_asked';
    let autoDiscoverAsked = {};
    try {
        var rawADA = localStorage.getItem(wsKey(AUTO_DISCOVER_ASKED_KEY));
        if (rawADA) {
            var parsedADA = JSON.parse(rawADA);
            if (parsedADA && typeof parsedADA === 'object') autoDiscoverAsked = parsedADA;
        }
    } catch { /* corrupt — start fresh */ }
    function persistAutoDiscoverAsked() {
        try {
            localStorage.setItem(wsKey(AUTO_DISCOVER_ASKED_KEY),
                JSON.stringify(autoDiscoverAsked));
        } catch { /* quota / disabled — non-fatal */ }
    }
    function _autoDiscoverKey(url) {
        if (!url) return '';
        var raw = _stripUrlPrefix(String(url).trim());
        if (!raw) return '';
        try {
            var u = new URL(raw);
            // origin captures scheme + host + port; pathname captures
            // the path. Query + hash are intentionally dropped so the
            // 'asked' flag is keyed on the endpoint, not the args.
            return u.origin + u.pathname;
        } catch {
            return raw;
        }
    }
    function wasAutoDiscoverAsked(url) {
        var k = _autoDiscoverKey(url);
        if (!k) return false;
        return !!autoDiscoverAsked[k];
    }
    function markAutoDiscoverAsked(url, action) {
        var k = _autoDiscoverKey(url);
        if (!k) return;
        autoDiscoverAsked[k] = {
            at: Date.now(),
            action: action === 'discover' ? 'discover' : 'skip'
        };
        persistAutoDiscoverAsked();
    }

    // #143 Phase 2 — Trash-store per list. localStorage-persisted
    // so a missed Undo toast isn't a permanent loss. Each entry
    // carries the original item + a deletedAt timestamp. The
    // sidebar's 'Recently deleted' section reads from these.
    // Auto-purge after 30 days happens on startup below.
    let recordingsTrash = [];
    let collectionsTrash = [];
    try {
        var rawRTrash = localStorage.getItem(wsKey('bowire_recordings_trash'));
        if (rawRTrash) recordingsTrash = JSON.parse(rawRTrash) || [];
        var rawCTrash = localStorage.getItem(wsKey('bowire_collections_trash'));
        if (rawCTrash) collectionsTrash = JSON.parse(rawCTrash) || [];
    } catch { /* ignore */ }
    // Drop anything older than 30 days.
    (function purgeOldTrash() {
        var cutoff = Date.now() - 30 * 24 * 60 * 60 * 1000;
        recordingsTrash = recordingsTrash.filter(function (tab) { return tab.deletedAt > cutoff; });
        collectionsTrash = collectionsTrash.filter(function (tab) { return tab.deletedAt > cutoff; });
    })();
    function persistRecordingsTrash() {
        try { localStorage.setItem(wsKey('bowire_recordings_trash'), JSON.stringify(recordingsTrash)); } catch { /* ignore */ }
    }
    function persistCollectionsTrash() {
        try { localStorage.setItem(wsKey('bowire_collections_trash'), JSON.stringify(collectionsTrash)); } catch { /* ignore */ }
    }
    // Trash-section open/closed per sidebar — session-only.
    let recordingsTrashOpen = false;
    let collectionsTrashOpen = false;

    // #296 — recently-closed request-tabs ring. closeTab() used to
    // hard-delete; now it captures the tab into this bucket so the
    // global Trash drawer can surface "8 recently closed tabs" and
    // restore one with a click. Same 30-day TTL as the other trash
    // buckets; cap the ring to TABS_TRASH_MAX so a chatty user
    // doesn't blow localStorage quota.
    const TABS_TRASH_MAX = 50;
    let tabsTrash = [];
    try {
        var rawTTrash = localStorage.getItem(wsKey('bowire_request_tabs_trash'));
        if (rawTTrash) tabsTrash = JSON.parse(rawTTrash) || [];
    } catch { /* ignore */ }
    (function purgeOldTabsTrash() {
        var cutoff = Date.now() - 30 * 24 * 60 * 60 * 1000;
        tabsTrash = tabsTrash.filter(function (tab) { return tab.deletedAt > cutoff; });
        if (tabsTrash.length > TABS_TRASH_MAX) tabsTrash.length = TABS_TRASH_MAX;
    })();
    function persistTabsTrash() {
        try { localStorage.setItem(wsKey('bowire_request_tabs_trash'), JSON.stringify(tabsTrash)); }
        catch { /* ignore */ }
    }

    // #296 — global trash drawer state. Modal-style overlay opened
    // from the topbar trash icon. The list itself is a unified,
    // searchable + filter-chipped view (no per-section
    // expand/collapse anymore — see globalTrashFilterState below).
    let globalTrashOpen = false;

    // Refactor: the per-bucket sections are now a unified, searchable
    // + filter-chipped list. The chip toggles + the search query
    // persist across sessions so the operator's last filter is still
    // applied next time the drawer opens. Storage failures are
    // swallowed (storage full / disabled) — the drawer just falls
    // back to the default (all chips ON, empty query).
    let globalTrashFilterState = (function () {
        var dflt = {
            query: '',
            kinds: { recordings: true, collections: true, tabs: true, workspaces: true }
        };
        try {
            var raw = localStorage.getItem('bowire_trash_filter_state');
            if (!raw) return dflt;
            var parsed = JSON.parse(raw);
            if (!parsed || typeof parsed !== 'object') return dflt;
            return {
                query: typeof parsed.query === 'string' ? parsed.query : '',
                kinds: {
                    recordings: parsed.kinds && parsed.kinds.recordings !== false,
                    collections: parsed.kinds && parsed.kinds.collections !== false,
                    tabs: parsed.kinds && parsed.kinds.tabs !== false,
                    workspaces: parsed.kinds && parsed.kinds.workspaces !== false
                }
            };
        } catch { return dflt; }
    })();
    function persistGlobalTrashFilterState() {
        try {
            localStorage.setItem(
                'bowire_trash_filter_state',
                JSON.stringify(globalTrashFilterState)
            );
        } catch { /* storage full / disabled — fail gracefully */ }
    }
    // Debounce handle for the search input so we don't re-render the
    // overlay on every keystroke. Module-scope (not closure) so a
    // subsequent render-pass cancels a pending timer from the
    // previous one.
    let _globalTrashSearchTimer = null;

    // #125 Phase 2 — vars-autocomplete dropdown state. Single
    // floating popover; only one active across the whole document
    // because at most one input/textarea has the caret.
    let varsACState = null;   // { target, anchorPos, query, suggestions, selectedIdx } | null

    // #143 Phase 3 — multi-select state per list. Session-only so a
    // refresh clears it. Anchor tracks the last single-click for
    // shift-range expansion.
    let recordingsSelected = new Set();
    let recordingsSelectionAnchor = null;
    let collectionsSelected = new Set();
    let collectionsSelectionAnchor = null;
    // Generic helper — applies the click modifier rules to a Set.
    // Returns true if the modifier-aware click should be treated as
    // a selection (ctrl/meta/shift); false means it's a plain click
    // that the caller wants to fall through to single-row select.
    function applyListSelectionClick(set, anchorIdx, ids, idx, e) {
        if (e && (e.shiftKey)) {
            // Shift+click: extend the range from anchor (or 0 if no
            // anchor yet) to this idx. Plain set semantics — we add
            // every id in the range without clearing existing.
            var from = anchorIdx == null ? idx : Math.min(anchorIdx, idx);
            var to = anchorIdx == null ? idx : Math.max(anchorIdx, idx);
            for (var i = from; i <= to && i < ids.length; i++) set.add(ids[i]);
            return true;
        }
        if (e && (e.ctrlKey || e.metaKey)) {
            // Ctrl/Cmd+click: toggle single row in set.
            if (set.has(ids[idx])) set.delete(ids[idx]);
            else set.add(ids[idx]);
            return true;
        }
        return false;
    }

    // #133 — activity-rail mode. Persisted per-workspace once #116
    // lands; for now scoped globally to localStorage. Phase 1 only
    // wires the Discover mode to the existing sidebar content; the
    // rest of the icons render with a "coming soon" tooltip until
    // their dedicated sidebar templates land in Phase 2-4.
    // #139 — Home mode is the first-launch default. Returning users
    // restore their last-active mode from localStorage.
    let railMode = 'home';

    // ---- #248 — Optional rail modules (Phase 1: plumbing) ----
    //
    // Make every non-essential rail user-toggleable so operators
    // can trim the rail catalogue to the workflows they actually
    // use. Three rails are ALWAYS visible because Bowire is barely
    // usable without them:
    //   - home        (the cross-workflow landing surface)
    //   - discover    (the core "what services exist" view)
    //   - workspaces  (the workspace switcher / tree)
    //
    // Every other rail in _railModes (recordings, mocks, flows,
    // proxy, benchmarks, security, …) defaults to ENABLED on
    // upgrade — no surprise hide — but the operator can flip
    // individual modules off via Settings → Rail modes.
    //
    // Storage: bowire_enabled_rails localStorage key (cross-
    // workspace per-user preference). Value is a JSON array of
    // mode IDs the operator has opted INTO. Migration: when the
    // key is missing or invalid, isRailEnabled returns true for
    // every toggleable rail (the always-on set is hard-coded so
    // it never depends on the stored value at all).
    //
    // Per-workspace overrides are out of scope for Phase 1 — see
    // #249 for the v2.4 follow-up that builds on this mechanic.
    // #294 — Always-on set now derives from the rail-contribution
    // descriptors flagged AlwaysOn=true in C#. The four core rails
    // (Home / Discover / Compose / Workspaces) carry the flag in
    // their BuiltInRails.cs entries; third-party rails can opt-in by
    // setting the same property on their descriptor. Built lazily
    // off __BOWIRE_CONFIG__.rails so the value is always in sync
    // with whatever the host shipped — no parallel JS list to drift.
    function _computeAlwaysOnRailModes() {
        var cfg = (typeof window !== 'undefined' && window.__BOWIRE_CONFIG__) || {};
        var raw = Array.isArray(cfg.rails) ? cfg.rails : [];
        var ids = raw.filter(function (r) { return r && r.alwaysOn; })
                     .map(function (r) { return r.id; });
        // Defensive fallback for the legacy embed path (older Bowire
        // versions shipped without `alwaysOn` on the descriptor) —
        // keep the four core rails always-on so operators don't get
        // surprise-empty rails on the upgrade.
        if (ids.length === 0) ids = ['home', 'discover', 'compose', 'workspaces'];
        return ids;
    }
    const ALWAYS_ON_RAIL_MODES = _computeAlwaysOnRailModes();
    const ENABLED_RAILS_KEY = 'bowire_enabled_rails';
    let _enabledRailsCache = null;
    function getEnabledRails() {
        if (_enabledRailsCache !== null) return _enabledRailsCache;
        try {
            var raw = localStorage.getItem(ENABLED_RAILS_KEY);
            if (raw) {
                var parsed = JSON.parse(raw);
                if (Array.isArray(parsed)) {
                    _enabledRailsCache = parsed;
                    return parsed;
                }
            }
        } catch { /* corrupt → fall through to default */ }
        _enabledRailsCache = null; // sentinel: "no preference set yet"
        return null;
    }
    function setRailEnabled(id, enabled) {
        if (ALWAYS_ON_RAIL_MODES.indexOf(id) >= 0) return; // ignore — always on
        var current = getEnabledRails();
        // First write seeds the cache from the default-all-enabled
        // state so toggling one rail off doesn't accidentally turn
        // off everything else.
        if (current === null) {
            current = _allToggleableRailIds();
        } else {
            current = current.slice();
        }
        var idx = current.indexOf(id);
        if (enabled && idx < 0) current.push(id);
        else if (!enabled && idx >= 0) current.splice(idx, 1);
        _enabledRailsCache = current;
        try {
            localStorage.setItem(ENABLED_RAILS_KEY, JSON.stringify(current));
            markSaved(t('save.railModes'));
        } catch (e) { markSaveFailed(t('save.railModes'), e); }
    }
    function isRailEnabled(id) {
        if (ALWAYS_ON_RAIL_MODES.indexOf(id) >= 0) return true;
        var pref = getEnabledRails();
        if (pref === null) {
            // No preference set → fall back to the descriptor's
            // DefaultEnabled flag (#304 introduced default-off rails;
            // Collections ships disabled, since the Compose rail's
            // side panel is now the primary surface). Built lazily
            // off _railModes so it stays in sync with whatever the
            // host shipped.
            if (typeof _railModes !== 'undefined' && Array.isArray(_railModes)) {
                for (var ri = 0; ri < _railModes.length; ri++) {
                    if (_railModes[ri].id === id) {
                        return _railModes[ri].defaultEnabled !== false;
                    }
                }
            }
            return true;
        }
        return pref.indexOf(id) >= 0;
    }
    /// #249 Phase 2 — rails the operator could switch on but has not:
    /// toggleable (neither always-on nor hidden from the strip) and
    /// currently disabled. A default-off rail (#304) lands here on a fresh
    /// install without ever having been touched, which is the whole reason
    /// the rail needs an affordance of its own: Settings is not a place
    /// people visit to discover what exists.
    function addableRailModes() {
        if (typeof _railModes === 'undefined' || !Array.isArray(_railModes)) return [];
        return _railModes
            .filter(function (m) { return !m.hideFromRail; })
            .filter(function (m) { return ALWAYS_ON_RAIL_MODES.indexOf(m.id) < 0; })
            .filter(function (m) { return !isRailEnabled(m.id); });
    }
    function _allToggleableRailIds() {
        // Lazy-evaluated against the live _railModes catalogue
        // (declared in render-sidebar.js, hoisted into the IIFE
        // scope). Filter out hideFromRail entries and the always-on
        // set — they're not user-toggleable. Default-off rails
        // (#304) are excluded too so that the first seed of the
        // enabled-rails list doesn't accidentally turn them on.
        if (typeof _railModes === 'undefined' || !Array.isArray(_railModes)) return [];
        return _railModes
            .filter(function (m) { return !m.hideFromRail; })
            .filter(function (m) { return ALWAYS_ON_RAIL_MODES.indexOf(m.id) < 0; })
            .filter(function (m) { return m.defaultEnabled !== false; })
            .map(function (m) { return m.id; });
    }

    // ---- #310 — Module enable/disable (mirrors rails) ----
    //
    // Modules contributed by IBowireModuleContribution (AI / Assistant /
    // future variable-resolver, …) ship with their own Enabled flag in
    // Settings → Modules. Persistence is WORKSPACE-SCOPED via wsKey()
    // — different projects may legitimately want different module sets
    // (an internal QA workspace might disable AI; a personal sandbox
    // keeps it on). The cross-workspace rail toggle uses a flat
    // localStorage key by contrast because rails are about UI shell
    // chrome; modules are about which behavioural surfaces a workspace
    // pulls in.
    //
    // Storage key: `bowire_enabled_modules` under the active workspace
    // scope. Value: JSON array of module ids the operator has opted INTO,
    // or `null` (key missing) which means "honour each module's
    // DefaultEnabled". This way a module that ships with
    // DefaultEnabled=false stays off until the operator flips it on,
    // and DefaultEnabled=true stays on until they flip it off.
    //
    // When a module is disabled, callers gate their own surfaces:
    //   - The AI drawer toggle hides from the topbar (render-env-auth)
    //   - window.__bowireAi.hintCount returns 0 (no badge)
    //   - The AI tab in Settings stays accessible (so the operator can
    //     turn it back on from the same place they turned it off — but
    //     the renderer shows a "module disabled" banner first).
    var ENABLED_MODULES_KEY = 'bowire_enabled_modules';
    var _enabledModulesCache = null;
    var _enabledModulesCacheKey = null;
    function _moduleDescriptorsConfig() {
        var cfg = (typeof window !== 'undefined' && window.__BOWIRE_CONFIG__) || {};
        return Array.isArray(cfg.modules) ? cfg.modules : [];
    }
    function _moduleDefaultEnabled(id) {
        var mods = _moduleDescriptorsConfig();
        for (var i = 0; i < mods.length; i++) {
            if (mods[i] && mods[i].id === id) return mods[i].defaultEnabled !== false;
        }
        return true;
    }
    function _enabledModulesStorageKey() {
        try { return wsKey(ENABLED_MODULES_KEY); }
        catch { return ENABLED_MODULES_KEY; }
    }
    function _readEnabledModules() {
        var key = _enabledModulesStorageKey();
        if (_enabledModulesCache !== null && _enabledModulesCacheKey === key) {
            return _enabledModulesCache;
        }
        _enabledModulesCacheKey = key;
        try {
            var raw = localStorage.getItem(key);
            if (raw) {
                var parsed = JSON.parse(raw);
                if (Array.isArray(parsed)) {
                    _enabledModulesCache = parsed;
                    return parsed;
                }
            }
        } catch { /* corrupt → fall through to default */ }
        _enabledModulesCache = null; // sentinel: "no preference set yet"
        return null;
    }
    // Public — every render path that wires up a module-contributed
    // surface should guard the wiring with `isModuleEnabled(id)`. Hosts
    // that don't reference the package return false (descriptor never
    // shows up in __BOWIRE_CONFIG__.modules) — that's the
    // package-not-installed path; the runtime-toggle path returns false
    // when the operator has explicitly switched it off.
    function isModuleEnabled(id) {
        var mods = _moduleDescriptorsConfig();
        var known = false;
        for (var i = 0; i < mods.length; i++) {
            if (mods[i] && mods[i].id === id) { known = true; break; }
        }
        if (!known) return false; // package not installed
        var pref = _readEnabledModules();
        if (pref === null) return _moduleDefaultEnabled(id);
        return pref.indexOf(id) >= 0;
    }
    function setModuleEnabled(id, enabled) {
        var current = _readEnabledModules();
        // First write seeds the cache from the default-enabled state so
        // toggling one module off doesn't accidentally turn off every
        // other module that defaults to ON.
        if (current === null) {
            var mods = _moduleDescriptorsConfig();
            current = mods.filter(function (m) { return m && m.defaultEnabled !== false; })
                          .map(function (m) { return m.id; });
        } else {
            current = current.slice();
        }
        var idx = current.indexOf(id);
        if (enabled && idx < 0) current.push(id);
        else if (!enabled && idx >= 0) current.splice(idx, 1);
        _enabledModulesCache = current;
        try {
            localStorage.setItem(_enabledModulesStorageKey(), JSON.stringify(current));
            markSaved('modules');
        } catch (e) { markSaveFailed('modules', e); }
    }
    // No workspace-switch hook needed: switchWorkspace() does a full
    // window.location.reload(), which resets the cache implicitly.
    // App-drawer (MudBlazor-style responsive). Toggled by the B/burger
    // logo button. Slides in from the left, lists every rail mode +
    // workspace/theme shortcuts. Closed by backdrop click, Esc or
    // selecting a mode.
    let appDrawerOpen = false;
    // Landing rail. The default is mode-derived (#535): in an embedded
    // workbench the host's own API IS the subject — it is already
    // discovered before first paint (fetchServices() hits /api/services
    // with no URL and the endpoint falls back to the request origin), so
    // Home's Continue / Favorites / Recent bands are all empty and read
    // as a dead end. Standalone still needs the operator to add a URL
    // first, so Home (with its "Create your first workspace" CTA) stays
    // the right landing spot there.
    //
    // Deliberately NOT persisted: the stored value keeps winning the
    // moment the operator picks any rail, so this is self-correcting and
    // no "was this a first run?" flag has to be threaded through boot.
    var _defaultRailMode = (uiMode === 'embedded') ? 'discover' : 'home';

    // #735 — `?rail=<id>` deep link. Documented in three places since the
    // rail strip shipped and read by nothing: the parameter was parsed
    // nowhere, so a link somebody shared opened whatever rail the recipient
    // had left open. The stored mode is the recipient's own history; an id
    // in the URL is a decision made now, so it wins — and it is persisted,
    // because otherwise the next reload throws the shared link away.
    //
    // A deep link to a rail that is loaded but hidden from the strip works
    // on purpose: hiding the icon suppresses the button, not the surface.
    // Only an id this build does not have is refused, and out loud — see
    // _railDeepLinkNotice below.
    //
    // Retired ids are not mapped here. They go through the same boot
    // migration as a stored value a few lines down, so a link and a
    // localStorage entry naming the same retired rail land on the same
    // successor — one table, not two that can drift.
    var _RETIRED_RAIL_IDS = [
        'sources', 'environments', 'collections',
        'mocks', 'traffic', 'proxy', 'intercepted'
    ];

    /**
     * What `?rail=` asks for. Pure — reads no storage and sets nothing.
     *
     * @param {string} search Query string, with or without the leading '?'.
     * @param {string[]} knownIds Rail ids this build ships.
     * @returns {{requested: string|null, id: string|null, status: string}}
     *   `status` is 'none' (no parameter at all), 'known' (a rail this
     *   build has), 'retired' (an id the boot migration rewrites) or
     *   'unknown'. `id` is what boot should adopt, or null to leave the
     *   stored mode standing.
     */
    function _railDeepLinkFrom(search, knownIds) {
        var params = null;
        try { params = new URLSearchParams(search || ''); }
        catch { params = null; }
        var raw = params ? params.get('rail') : null;
        // #736 — `topic` travels with the rail, and is read only when the
        // link names Help (init.js checks that). A bare `?topic=` belongs
        // to whoever put it there — an MQTT topic in a shared request link,
        // say — and Bowire has no business claiming the name.
        var topicRaw = params ? params.get('topic') : null;
        var topic = (typeof topicRaw === 'string' && topicRaw.trim())
            ? topicRaw.trim() : null;
        if (raw === null) {
            return { requested: null, id: null, status: 'none', topic: null };
        }
        var requested = String(raw).trim();
        // `?rail=` with nothing after it is a typo, not a request for the
        // default — saying so beats landing somewhere unexplained.
        if (!requested) {
            return { requested: '', id: null, status: 'unknown', topic: topic };
        }
        var ids = Array.isArray(knownIds) ? knownIds : [];
        if (ids.indexOf(requested) >= 0) {
            return { requested: requested, id: requested, status: 'known', topic: topic };
        }
        if (_RETIRED_RAIL_IDS.indexOf(requested) >= 0) {
            return { requested: requested, id: requested, status: 'retired', topic: topic };
        }
        return { requested: requested, id: null, status: 'unknown', topic: topic };
    }

    /** The rail ids this build ships, off the boot config. */
    function _configuredRailIds() {
        try {
            var cfg = (typeof window !== 'undefined' && window.__BOWIRE_CONFIG__) || {};
            var rails = Array.isArray(cfg.rails) ? cfg.rails : [];
            return rails
                .map(function (r) { return r && r.id; })
                .filter(function (id) { return typeof id === 'string' && id.length > 0; });
        } catch { return []; }
    }

    var _railDeepLink = _railDeepLinkFrom(
        (typeof window !== 'undefined' && window.location && window.location.search) || '',
        _configuredRailIds());
    if (_railDeepLink.id) {
        railMode = _railDeepLink.id;
        try { localStorage.setItem('bowire_rail_mode', railMode); } catch { /* ignore */ }
    } else {
        try { railMode = localStorage.getItem('bowire_rail_mode') || _defaultRailMode; }
        catch { railMode = _defaultRailMode; }
    }
    // Boot migration — the legacy 'sources' rail was retired in favour
    // of the Workspace-detail pane (workspaces own their sources now).
    // 'recordings' / 'environments' are still standalone rails, so they
    // stay untouched.
    if (railMode === 'sources') {
        railMode = 'workspaces';
        try { localStorage.setItem('bowire_rail_mode', 'workspaces'); } catch { /* ignore */ }
    }
    // v2.2 — Environments rail descriptor dropped (R2). The 'environments'
    // surface continues to render inside Workspaces (per-workspace env
    // variables); operators that addressed the rail directly land on the
    // Workspaces switcher instead of a dangling id.
    if (railMode === 'environments') {
        railMode = 'workspaces';
        try { localStorage.setItem('bowire_rail_mode', 'workspaces'); } catch { /* ignore */ }
    }
    // Collections rail retired in v2.1 — Compose rail's side panel
    // (#295) is the canonical Collections + Presets surface. Operators
    // who had explicitly selected the standalone Collections rail land
    // on Compose after upgrade instead of an empty 'home' fallback.
    if (railMode === 'collections') {
        railMode = 'compose';
        try { localStorage.setItem('bowire_rail_mode', 'compose'); } catch { /* ignore */ }
    }
    // v2.2 rail-IA refactor — Mocks + Traffic (+ the already-hidden
    // Intercepted + Proxy descriptors) merge into the unified 'intercept'
    // rail with four sub-tabs: captured / live-overrides / mock-servers
    // / settings. All four legacy ids rewrite to 'intercept' on first
    // paint, and the sub-tab discriminator is seeded based on which
    // surface the operator was last on so the upgrade lands them on
    // the equivalent sub-tab instead of the default. Idempotent: a
    // second pass through the migration sees railMode === 'intercept'
    // and does nothing.
    //
    // Sub-tab seeding rules:
    //   railMode='mocks'          → sub-tab='mock-servers'
    //   railMode='traffic' + sub  → carries the bowire_traffic_sub_view
    //                               value forward: flows → captured,
    //                               mocks → live-overrides, settings →
    //                               settings.
    //   railMode='proxy'/         → sub-tab='captured' (proxy was the
    //   'intercepted'                standalone version of the same
    //                               surface; live-overrides is server-
    //                               provided and would be empty there).
    //
    // The bowire_enabled_rails list (when present) gets the same merge
    // pass — 'mocks' / 'traffic' entries collapse into a single
    // 'intercept'.
    if (railMode === 'mocks' || railMode === 'traffic'
        || railMode === 'proxy' || railMode === 'intercepted') {
        var _legacyMode = railMode;
        railMode = 'intercept';
        try { localStorage.setItem('bowire_rail_mode', 'intercept'); } catch { /* ignore */ }
        try {
            // Sub-tab discriminator. Seed only when not already set so
            // an operator who already landed on 'intercept' via the
            // refactor doesn't get their pick clobbered by a second
            // upgrade pass.
            var existingSub = null;
            try { existingSub = localStorage.getItem('bowire_intercept_sub_tab'); } catch { /* ignore */ }
            if (!existingSub) {
                var nextSub = 'captured';
                if (_legacyMode === 'mocks') {
                    nextSub = 'mock-servers';
                } else if (_legacyMode === 'traffic') {
                    var trafficSub = null;
                    try { trafficSub = localStorage.getItem('bowire_traffic_sub_view'); } catch { /* ignore */ }
                    if (trafficSub === 'mocks') nextSub = 'live-overrides';
                    else if (trafficSub === 'settings') nextSub = 'settings';
                    else nextSub = 'captured';
                }
                localStorage.setItem('bowire_intercept_sub_tab', nextSub);
            }
        } catch { /* ignore */ }
        try {
            var storedSidebarView = localStorage.getItem('bowire_sidebar_view');
            if (storedSidebarView === 'proxy' || storedSidebarView === 'intercepted'
                || storedSidebarView === 'traffic' || storedSidebarView === 'mocks') {
                localStorage.setItem('bowire_sidebar_view', 'intercept');
            }
        } catch { /* ignore */ }
    }
    // Merge enabled-rails entries — collapse 'mocks' + 'traffic' into a
    // single 'intercept'. Same idempotency contract: once the stored
    // list contains 'intercept' and not the legacy ids, the pass is a
    // no-op.
    try {
        var enabledRaw = localStorage.getItem('bowire_enabled_rails');
        if (enabledRaw) {
            var enabledList = JSON.parse(enabledRaw);
            if (Array.isArray(enabledList)) {
                var needsMerge = false;
                for (var _eri = 0; _eri < enabledList.length; _eri++) {
                    if (enabledList[_eri] === 'mocks' || enabledList[_eri] === 'traffic') {
                        needsMerge = true; break;
                    }
                }
                if (needsMerge) {
                    var merged = [];
                    var sawIntercept = false;
                    for (var _eri2 = 0; _eri2 < enabledList.length; _eri2++) {
                        var _id = enabledList[_eri2];
                        if (_id === 'mocks' || _id === 'traffic') {
                            if (!sawIntercept) { merged.push('intercept'); sawIntercept = true; }
                        } else if (_id === 'intercept') {
                            if (!sawIntercept) { merged.push('intercept'); sawIntercept = true; }
                        } else {
                            merged.push(_id);
                        }
                    }
                    localStorage.setItem('bowire_enabled_rails', JSON.stringify(merged));
                }
            }
        }
    } catch { /* corrupt key — leave alone, isRailEnabled fallback handles it */ }
    // #735 — what to tell the operator about the deep link, once there is
    // a DOM to say it in (init.js). Two cases are worth a word: an id this
    // build does not have, which would otherwise read as "this is the rail
    // you were sent to" when it is merely the last one open; and a retired
    // id the migration above moved, which lands somewhere the link did not
    // name. A link that worked says nothing.
    var _railDeepLinkNotice = null;
    if (_railDeepLink.status === 'unknown') {
        _railDeepLinkNotice = {
            kind: 'unknown', requested: _railDeepLink.requested, landed: railMode
        };
    } else if (_railDeepLink.id && railMode !== _railDeepLink.id) {
        _railDeepLinkNotice = {
            kind: 'moved', requested: _railDeepLink.requested, landed: railMode
        };
    }
    // #133 Phase 2 — Mocks mode selection. Session-only;
    // re-derived from the live mocksList every render so a stopped
    // mock automatically deselects.
    let mockSelectedId = null;

    // #135 — request/response split orientation. 'horizontal' (today's
    // default) renders the two panes side-by-side; 'vertical' stacks
    // them (request on top, response below). Persisted globally for
    // now; per-tab persistence lands in a follow-up. Validate against
    // the known values so a stale localStorage entry from a previous
    // version doesn't break rendering.
    let splitMode = 'horizontal';
    try {
        var storedSplit = localStorage.getItem('bowire_split_mode');
        if (storedSplit === 'vertical' || storedSplit === 'horizontal' || storedSplit === 'auto') {
            splitMode = storedSplit;
        }
    } catch { /* ignore */ }

    // #135 — resolve the user-facing splitMode ('vertical' | 'horizontal' |
    // 'auto') down to the layout the renderer applies ('vertical' |
    // 'horizontal'). 'auto' picks horizontal on landscape monitors ≥1400 px
    // wide, vertical on everything narrower / portrait. The pick happens
    // at render time only — no live resize-driven flip, so the layout
    // doesn't jump while the operator drags the window.
    function resolveSplitMode(mode) {
        if (mode === 'auto') {
            try {
                var landscape = (window.innerWidth || 0) >= 1400
                    && (window.innerWidth || 0) > (window.innerHeight || 0);
                return landscape ? 'horizontal' : 'vertical';
            } catch { return 'horizontal'; }
        }
        return mode === 'vertical' ? 'vertical' : 'horizontal';
    }

    // Cycle next-state for the split-toggle button click.
    // vertical → horizontal → auto → vertical.
    function nextSplitMode(current) {
        if (current === 'vertical') return 'horizontal';
        if (current === 'horizontal') return 'auto';
        return 'vertical';
    }

    // #250 — per-tab split mode. `splitMode` above is the DEFAULT a new
    // tab inherits; the mode actually rendered belongs to the active tab,
    // so comparing a wide JSON response side by side in one tab does not
    // force that layout on every other open method.
    //
    // Reads go through currentSplitMode() rather than the bare variable,
    // and writes through setCurrentSplitMode() so the tab record and the
    // inherited default move together.
    function activeTabRecord() {
        if (typeof requestTabs === 'undefined' || !Array.isArray(requestTabs)) return null;
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === activeTabId) return requestTabs[i];
        }
        return null;
    }
    function currentSplitMode(tab) {
        tab = tab || activeTabRecord();
        var mode = tab && tab.splitMode;
        return (mode === 'vertical' || mode === 'horizontal' || mode === 'auto') ? mode : splitMode;
    }
    function setCurrentSplitMode(mode) {
        if (mode !== 'vertical' && mode !== 'horizontal' && mode !== 'auto') return;
        var tab = activeTabRecord();
        if (tab) {
            tab.splitMode = mode;
            try { persistRequestTabs(); } catch { /* tab strip is session state */ }
        }
        // The last explicit choice also becomes what the NEXT tab opens
        // with — an operator who works horizontally should not have to
        // say so once per method.
        splitMode = mode;
        try { localStorage.setItem('bowire_split_mode', mode); } catch { /* ignore */ }
    }

    // #250 — the saved drag-handle position used to have a second home
    // here (bowire_split_pos_<layout>), written by nothing and read by
    // nothing, while initResizer persisted the real thing under its own
    // key. The dead pair is gone; initResizer's key is now workspace-
    // scoped, so there is one place the divider position lives.

    // #116 — Workspaces Phase 1. UI surface + naming only; actual
    // state isolation (per-workspace URLs / envs / collections /
    // recordings / AI config) lands in Phase 2. For now the
    // workspace acts as a labelled folder for the operator's
    // context — switching swaps the visible name + the save-pill
    // label but the underlying state stays global. Once Phase 2
    // wires the storage prefix into every persist fn, switching
    // becomes structural.
    let workspaces = [];
    // activeWorkspaceId was already claimed at the top of the module
    // (early boot-order pin so wsKey() routes correctly during the
    // initial load-fns). Re-read here too — covers the edge case
    // where the early read missed (localStorage temporarily blocked).
    try {
        var rawWs = localStorage.getItem('bowire_workspaces');
        if (rawWs) {
            var parsed = JSON.parse(rawWs);
            if (Array.isArray(parsed)) workspaces = parsed;
        }
        if (!activeWorkspaceId) {
            activeWorkspaceId = localStorage.getItem('bowire_active_workspace') || null;
        }
    } catch { /* ignore */ }
    // First-run behaviour (#535). Three layers, highest precedence first,
    // and the layer that decided is reported back as `source` so
    // Settings → General can label the row honestly instead of showing a
    // mode default as "forced by the host".
    //
    //   1. 'host'         — config.autoCreateInitialWorkspace is a real
    //                       boolean (appsettings Bowire:AutoCreateInitial
    //                       Workspace, the --auto-create-initial-workspace
    //                       CLI flag, env BOWIRE_Bowire__AutoCreateInitial
    //                       Workspace, or options.AutoCreateInitialWorkspace
    //                       on an embedded host). It is `null` when the
    //                       host has no stance — that is the tri-state
    //                       contract, do not coerce it to false.
    //   2. 'browser'      — the per-browser Settings → General toggle.
    //   3. 'mode-default' — embedded seeds, standalone does not. An
    //                       embedded host's own API is discovered before
    //                       first paint, so a workspace is pure upside
    //                       there; a standalone operator has nothing to
    //                       put in a workspace yet and learns the concept
    //                       from the empty-Home CTA instead.
    //
    // Hoisted function declaration in the shared IIFE — settings.js calls
    // the same resolver so the Settings row can never disagree with what
    // boot actually did.
    function resolveAutoCreateInitialWorkspace() {
        if (config && typeof config.autoCreateInitialWorkspace === 'boolean') {
            return { value: config.autoCreateInitialWorkspace, source: 'host' };
        }
        var stored = null;
        try {
            stored = localStorage.getItem('bowire_auto_create_initial_workspace');
        } catch { /* localStorage blocked — fall through to the mode default */ }
        if (stored === 'true') return { value: true, source: 'browser' };
        if (stored === 'false') return { value: false, source: 'browser' };
        return { value: uiMode === 'embedded', source: 'mode-default' };
    }
    var autoCreateInitial = resolveAutoCreateInitialWorkspace().value;
    // Gate on the ABSENCE of the bowire_workspaces key, not on an empty
    // list: deleteWorkspace() ends in persistWorkspaces(), which writes
    // `[]`, so the key exists from the first deliberate delete onward and
    // a re-seed here would resurrect a workspace the operator removed on
    // purpose. `rawWs` is the var read a few lines up (undefined when
    // localStorage threw, which we treat as "never seeded").
    if (workspaces.length === 0 && rawWs == null && autoCreateInitial) {
        workspaces.push({
            id: 'personal',
            // Embedded: name it after the host app so the topbar chip
            // says what you are actually looking at. config.hostName
            // resolves host-side (Title → entry assembly → request
            // origin) and is never empty.
            name: (uiMode === 'embedded' && config && config.hostName)
                ? config.hostName
                : 'Personal',  // i18n-exempt: a default written into the workspace and carried out through the .bww export
            color: '#6366f1',
            createdAt: Date.now(),
            lastOpenedAt: Date.now(),
            storage: 'disk'
        });
        activeWorkspaceId = 'personal';
        // Deliberately NOT persisted here. persistWorkspaces() calls
        // markSaved(), which writes saveStateClearTimer — a `let`
        // declared much further down, i.e. still in the temporal dead
        // zone at module-eval time. The ReferenceError would escape (the
        // catch arm's markSaveFailed has the identical problem) and blank
        // the workbench. The seed is deterministic (fixed id 'personal'),
        // so it re-materialises identically on every boot until some
        // post-boot path persists it.
    }
    if (workspaces.length === 0) {
        // No workspaces at all (first-run, auto-create off). Leave
        // activeWorkspaceId null so wsKey() falls through to its
        // base-key shape and downstream code that gates on
        // `activeWorkspace()` doesn't crash. Home renders the
        // "Create your first workspace" CTA in this state.
        activeWorkspaceId = null;
    } else if (!activeWorkspaceId || !workspaces.find(function (w) { return w.id === activeWorkspaceId; })) {
        activeWorkspaceId = workspaces[0].id;
    }
    // #116 Phase 2 — wraps a flat storage key into a workspace-
    // scoped one ('bowire_recordings' → 'bowire_ws_<id>_recordings').
    // Global UI prefs (theme, sidebar width, drawer state, etc.) do
    // NOT route through this — they intentionally stay shared. The
    // per-workspace store sites call wsKey at every localStorage
    // setItem / getItem so a workspace switch picks up a fresh slate.
    function wsKey(baseKey) {
        // No active workspace = no scope. Route to a one-off orphan
        // namespace instead of the unscoped legacy key, so a
        // "delete all workspaces" sweep doesn't accidentally surface
        // v1.x global recordings / collections / &c. when the next
        // workspace is created. The orphan namespace gets cleared by
        // the deleteWorkspace cascade below.
        if (!activeWorkspaceId) {
            return 'bowire_ws_orphan_' + String(baseKey).replace(/^bowire_/, '');
        }
        return 'bowire_ws_' + activeWorkspaceId + '_'
            + String(baseKey).replace(/^bowire_/, '');
    }
    // #192 — read a per-workspace localStorage key for a workspace
    // *other* than the active one. Used by the Workspaces tree to
    // surface source counts / URL lists for collapsed-but-not-active
    // workspaces without having to switch to them.
    function wsKeyFor(workspaceId, baseKey) {
        if (!workspaceId) return baseKey;
        return 'bowire_ws_' + workspaceId + '_'
            + String(baseKey).replace(/^bowire_/, '');
    }
    function readWorkspaceUrls(workspaceId) {
        if (workspaceId === activeWorkspaceId) return serverUrls.slice();
        try {
            var raw = localStorage.getItem(wsKeyFor(workspaceId, SERVER_URLS_KEY));
            if (!raw) return [];
            var parsed = JSON.parse(raw);
            return Array.isArray(parsed) ? parsed : [];
        } catch { return []; }
    }
    function readWorkspaceJsonList(workspaceId, baseKey) {
        if (!workspaceId) return [];
        try {
            var raw = localStorage.getItem(wsKeyFor(workspaceId, baseKey));
            if (!raw) return [];
            var parsed = JSON.parse(raw);
            return Array.isArray(parsed) ? parsed : [];
        } catch { return []; }
    }

    // #156 — late hydration of favoritesOnly now that wsKey() is
    // reachable. Declared as `let` at the top of the module so the
    // state is module-scoped; only the read-from-localStorage happens
    // here once activeWorkspaceId is set.
    try { favoritesOnly = localStorage.getItem(wsKey('bowire_favorites_only')) === '1'; }
    catch { /* ignore */ }

    // #146 — one-shot migration of envs from per-workspace bucketed
    // storage to a single shared store + per-workspace inclusion
    // lists. Walks every bowire_ws_<id>_environments key, collects
    // into the shared list (de-duped by name; later wins), populates
    // each workspace's includedEnvironmentIds from the bucket they
    // originated in. Also flattens bowire_ws_<id>_global_vars into
    // the shared global-vars store (merging keys; later wins).
    // Marker bowire_envs_shared_migrated_v1 prevents re-running.
    (function migrateEnvsToSharedStore() {
        try {
            if (localStorage.getItem('bowire_envs_shared_migrated_v1') === '1') return;
            if (!Array.isArray(workspaces) || workspaces.length === 0) return;
            var shared = [];
            var byName = new Map(); // name → id in shared list
            var sharedGlobals = {};
            try {
                var existingSharedRaw = localStorage.getItem('bowire_environments_shared');
                if (existingSharedRaw) {
                    var parsed = JSON.parse(existingSharedRaw);
                    if (Array.isArray(parsed)) {
                        for (var si = 0; si < parsed.length; si++) {
                            shared.push(parsed[si]);
                            byName.set(parsed[si].name, parsed[si].id);
                        }
                    }
                }
            } catch { /* ignore */ }
            for (var wi = 0; wi < workspaces.length; wi++) {
                var w = workspaces[wi];
                var bucketKey = 'bowire_ws_' + w.id + '_environments';
                var bucket = [];
                try {
                    var raw = localStorage.getItem(bucketKey);
                    if (raw) {
                        var arr = JSON.parse(raw);
                        if (Array.isArray(arr)) bucket = arr;
                    }
                } catch { /* ignore */ }
                w.includedEnvironmentIds = w.includedEnvironmentIds || [];
                for (var ei = 0; ei < bucket.length; ei++) {
                    var env = bucket[ei];
                    if (!env || !env.id) continue;
                    if (byName.has(env.name)) {
                        // 'later wins' — overwrite the shared entry
                        // with this workspace's copy. We keep the
                        // SHARED id (so other workspaces that already
                        // included the original keep referencing the
                        // same record).
                        var sharedId = byName.get(env.name);
                        for (var ti = 0; ti < shared.length; ti++) {
                            if (shared[ti].id === sharedId) { shared[ti] = Object.assign({}, env, { id: sharedId }); break; }
                        }
                        if (w.includedEnvironmentIds.indexOf(sharedId) === -1) {
                            w.includedEnvironmentIds.push(sharedId);
                        }
                    } else {
                        shared.push(env);
                        byName.set(env.name, env.id);
                        w.includedEnvironmentIds.push(env.id);
                    }
                }
                // Merge per-workspace globals into shared globals.
                try {
                    var gKey = 'bowire_ws_' + w.id + '_global_vars';
                    var rawG = localStorage.getItem(gKey);
                    if (rawG) {
                        var gObj = JSON.parse(rawG);
                        if (gObj && typeof gObj === 'object') {
                            for (var gk in gObj) {
                                if (Object.prototype.hasOwnProperty.call(gObj, gk)) sharedGlobals[gk] = gObj[gk];
                            }
                        }
                    }
                } catch { /* ignore */ }
            }
            try {
                localStorage.setItem('bowire_environments_shared', JSON.stringify(shared));
                if (Object.keys(sharedGlobals).length > 0) {
                    var existingG = {};
                    try {
                        var rawExist = localStorage.getItem('bowire_global_vars_shared');
                        if (rawExist) existingG = JSON.parse(rawExist) || {};
                    } catch { /* ignore */ }
                    var mergedG = Object.assign({}, existingG, sharedGlobals);
                    localStorage.setItem('bowire_global_vars_shared', JSON.stringify(mergedG));
                }
                localStorage.setItem('bowire_envs_shared_migrated_v1', '1');
                // persist the updated workspace meta with inclusion lists
                localStorage.setItem('bowire_workspaces', JSON.stringify(workspaces));
            } catch { /* localStorage write may fail — skip */ }
        } catch { /* never crash boot over a migration */ }
    })();

    // #A — Self-contained workspaces. Reverses the #146 (Phase 2)
    // collapse: for every workspace, copy the envs it was including
    // out of the global shared store back into its own per-workspace
    // bucket (wsKey(ENVIRONMENTS_KEY) → bowire_ws_<id>_environments).
    // The shared store stays put — leaving it behind is the rollback
    // path if this migration ever needs to be reverted. After this
    // ran once, getEnvironments / saveEnvironments only see the
    // workspace's own list.
    //
    // The migration also strips includeAllEnvironments +
    // includedEnvironmentIds from the workspace meta so the new code
    // doesn't have to special-case the legacy shape.
    //
    // Marker bowire_envs_workspace_owned_v1 prevents re-running.
    (function migrateEnvsToWorkspaceOwned() {
        try {
            if (localStorage.getItem('bowire_envs_workspace_owned_v1') === '1') return;
            if (!Array.isArray(workspaces) || workspaces.length === 0) {
                localStorage.setItem('bowire_envs_workspace_owned_v1', '1');
                return;
            }
            var shared = [];
            try {
                var rawShared = localStorage.getItem('bowire_environments_shared');
                if (rawShared) {
                    var parsed = JSON.parse(rawShared);
                    if (Array.isArray(parsed)) shared = parsed;
                }
            } catch { /* ignore */ }
            for (var wi = 0; wi < workspaces.length; wi++) {
                var w = workspaces[wi];
                var includedIds;
                if (w.includeAllEnvironments) {
                    includedIds = shared.map(function (e) { return e.id; });
                } else if (Array.isArray(w.includedEnvironmentIds)) {
                    includedIds = w.includedEnvironmentIds;
                } else {
                    // Workspace had no explicit inclusion meta — give
                    // it everything. Empty workspaces stay empty.
                    includedIds = shared.map(function (e) { return e.id; });
                }
                var includedSet = new Set(includedIds);
                var workspaceEnvs = shared.filter(function (e) { return includedSet.has(e.id); });
                // Deep-clone so two workspaces that both included the
                // same env don't end up sharing references to the same
                // vars object — mutating one would otherwise leak into
                // the other.
                var copies;
                try { copies = JSON.parse(JSON.stringify(workspaceEnvs)); }
                catch { copies = workspaceEnvs.slice(); }
                try {
                    localStorage.setItem(
                        'bowire_ws_' + w.id + '_environments',
                        JSON.stringify(copies)
                    );
                } catch { /* skip on quota / SecurityError */ }
                // Drop inclusion meta — workspace is self-contained now.
                delete w.includeAllEnvironments;
                delete w.includedEnvironmentIds;
            }
            try {
                localStorage.setItem('bowire_workspaces', JSON.stringify(workspaces));
                localStorage.setItem('bowire_envs_workspace_owned_v1', '1');
            } catch { /* ignore */ }
        } catch { /* never crash boot over a migration */ }
    })();

    // #116 Phase 2 — one-shot migration. On first boot with the
    // workspace-prefixed storage layout, copy the existing flat
    // keys into the active workspace's namespace so the operator's
    // pre-Phase-2 state shows up where they expect. Doesn't delete
    // the originals — a downgrade still reads them. Marked done in
    // localStorage so we don't churn on every load.
    (function migrateToWorkspacedStorage() {
        try {
            if (localStorage.getItem('bowire_ws_v2_migrated') === '1') return;
            var keys = [
                'bowire_server_urls', 'bowire_history', 'bowire_favorites',
                'bowire_environments', 'bowire_active_env', 'bowire_global_vars',
                'bowire_method_scripts', 'bowire_recent_methods',
                'bowire_recordings', 'bowire_collections',
                'bowire_recordings_trash', 'bowire_collections_trash',
                'bowire_request_tabs', 'bowire_flows',
            ];
            for (var i = 0; i < keys.length; i++) {
                var src = keys[i];
                var dst = wsKey(src);
                if (src === dst) continue;
                var val = localStorage.getItem(src);
                if (val == null) continue;
                if (localStorage.getItem(dst) != null) continue; // never overwrite
                localStorage.setItem(dst, val);
            }
            localStorage.setItem('bowire_ws_v2_migrated', '1');
        } catch { /* localStorage may be disabled — skip */ }
    })();

    function persistWorkspaces() {
        try {
            localStorage.setItem('bowire_workspaces', JSON.stringify(workspaces));
            if (activeWorkspaceId) localStorage.setItem('bowire_active_workspace', activeWorkspaceId);
            markSaved('workspace');
        } catch (e) { markSaveFailed('workspace', e); }
        scheduleWorkspaceInventorySync();
    }

    // #646 — the inventory is the identity's, not the browser's.
    //
    // Everything *inside* a workspace already resolved into the signed-in
    // identity's slot; the list naming those workspaces did not. Two people
    // sharing a browser profile saw one list, one person on two machines saw
    // two, and neither deprovisioning nor `bowire users migrate` could reach
    // it because it was never on disk. localStorage stays as the cache that
    // makes the first paint instant — it is no longer the record.
    //
    // NOTE: `bowire_active_workspace` deliberately stays local. Which
    // workspace *this window* is looking at is view state; syncing it would
    // make opening a second tab move the first one.
    // Sent immediately, and with keepalive.
    //
    // The debounce this started with was copied from the collections sync,
    // where it earns its keep because a caller edits a collection while
    // typing. Nothing calls this from a keystroke — every caller is a discrete
    // act: create, rename, duplicate, delete, reorder, switch. So the timer
    // bought nothing and cost a workspace.
    //
    // Concretely: the REST workspace template seeds its state and then calls
    // window.location.reload(). With a 400 ms timer the request was not merely
    // in flight when the page went away, it had not been created yet — so the
    // server never heard about the workspace, the reconcile on the way back up
    // found an empty list, and the workspace the operator had just named was
    // gone. keepalive covers the remaining case, where the request is out but
    // the document is being torn down around it.
    function scheduleWorkspaceInventorySync() {
        fetch(config.prefix + '/api/workspaces', {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ workspaces: workspaces }),
            keepalive: true
        }).catch(function () { /* offline / embedded host without a slot */ });
    }

    // Boot reconcile. Must finish before anything workspace-scoped hydrates,
    // because wsKey() routes on activeWorkspaceId and that id has to be one
    // the server agrees exists.
    function reconcileWorkspaceInventory() {
        return fetch(config.prefix + '/api/workspaces')
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                if (!data) return;
                var fromServer = Array.isArray(data.workspaces) ? data.workspaces : null;

                if (data.everSaved && fromServer) {
                    // The server wins once it holds anything — including an
                    // empty list, which means the person deleted their last
                    // workspace and must not have it resurrected from a
                    // browser that never noticed. That is why `everSaved`
                    // travels separately from the array's length: the two
                    // states look identical on the wire otherwise, and
                    // collapsing them is what #612 cost the collections.
                    var previousActive = activeWorkspaceId;
                    workspaces = fromServer;
                    if (!activeWorkspaceId
                        || !workspaces.find(function (w) { return w.id === activeWorkspaceId; })) {
                        activeWorkspaceId = workspaces.length > 0 ? workspaces[0].id : null;
                    }
                    try {
                        localStorage.setItem('bowire_workspaces', JSON.stringify(workspaces));
                        if (activeWorkspaceId) {
                            localStorage.setItem('bowire_active_workspace', activeWorkspaceId);
                        } else {
                            localStorage.removeItem('bowire_active_workspace');
                        }
                    } catch { /* quota / disabled — the in-memory list is still right */ }

                    // We were looking at a workspace the server does not
                    // have, so the synchronous part of boot read per-workspace
                    // storage under an id that is now wrong. That is the same
                    // event switchWorkspace() handles, and it handles it with
                    // a reload, because every per-workspace store routes
                    // through wsKey() and re-pointing them by hand means
                    // walking every load-fn.
                    //
                    // Only when there WAS a previous workspace. Adopting an id
                    // where there was none reads nothing wrong — with
                    // activeWorkspaceId null the synchronous boot used
                    // wsKey()'s base-key shape, and the disk hydrators run
                    // after this function resolves, so they see the adopted
                    // id. Reloading there would fire on every boot of a
                    // browser with cleared storage against a server that has
                    // workspaces, which is an ordinary situation and not one
                    // worth a page load.
                    //
                    // When it does fire it fires once: the reconciled list and
                    // id are in localStorage above, so the next boot reads
                    // them synchronously and finds nothing changed.
                    if (previousActive && previousActive !== activeWorkspaceId) {
                        try { window.location.reload(); } catch { /* embedded host */ }
                    }
                    return;
                }

                // Nothing saved yet. `mayAdoptLocal` is the server's answer,
                // not ours: it is true only in single-user mode, where there
                // is exactly one identity and the browser's list can only be
                // theirs. On a shared install the first person to sign in
                // would otherwise adopt whatever the previous one left behind.
                // This is the once-per-install path every existing operator
                // takes, and it is why an upgrade loses nothing.
                if (data.mayAdoptLocal && workspaces.length > 0) {
                    scheduleWorkspaceInventorySync();
                }
            })
            .catch(function () { /* keep the local list; nothing to reconcile against */ });
    }
    function activeWorkspace() {
        // Explicit null = "no active workspace" (e.g. after deleting
        // the last one). Don't auto-fallback to workspaces[0] — that
        // hides the null state and the topbar chip would show a
        // workspace the operator didn't pick. The fallback only kicks
        // in when activeWorkspaceId points at a stale id that no
        // longer exists (e.g. an externally-edited bowire_active_workspace
        // file) — there's still at least one workspace, just nothing
        // currently selected, so the first-listed entry is a sane
        // landing.
        if (!activeWorkspaceId) return null;
        var hit = workspaces.find(function (w) { return w.id === activeWorkspaceId; });
        if (hit) return hit;
        return workspaces.length > 0 ? workspaces[0] : null;
    }
    // Workspace names must be unique. Case-insensitive trim-compared so
    // "Staging" / "staging " / "STAGING" don't sneak past as duplicates.
    // v2.2 W1 — ALSO check the workspaces-trash bucket so a soft-deleted
    // workspace can't be silently shadowed by a fresh create of the same
    // name. The operator's recourse is documented in
    // _toastIfTrashCollision below: restore-or-purge.
    function _isWorkspaceNameTaken(name, excludeId) {
        var norm = String(name || '').trim().toLowerCase();
        if (!norm) return false;
        var liveHit = workspaces.some(function (w) {
            return w.id !== excludeId
                && String(w.name || '').trim().toLowerCase() === norm;
        });
        if (liveHit) return true;
        if (Array.isArray(workspacesTrash)) {
            var trashHit = workspacesTrash.some(function (tab) {
                return tab && tab.workspace && tab.workspace.id !== excludeId
                    && String(tab.workspace.name || '').trim().toLowerCase() === norm;
            });
            if (trashHit) return true;
        }
        return false;
    }
    // v2.2 W1 — surface the trash collision specifically so the operator
    // knows WHY their create attempt failed: a name lives in the trash
    // bucket, not in the live list. Without the distinct toast the
    // operator sees "name taken" and starts hunting for a workspace
    // that doesn't visibly exist.
    function _toastIfTrashCollision(name) {
        var norm = String(name || '').trim().toLowerCase();
        if (!norm || !Array.isArray(workspacesTrash)) return false;
        var hit = workspacesTrash.find(function (tab) {
            return tab && tab.workspace
                && String(tab.workspace.name || '').trim().toLowerCase() === norm;
        });
        if (!hit) return false;
        if (typeof toast === 'function') {
            toast(
                t('main.ws.inTrash', { name: hit.workspace.name || name }),
                'error',
                { duration: 6000 }
            );
        }
        return true;
    }
    // Picks the next free "Workspace N" — used only when the caller
    // didn't supply an explicit name (e.g. quick-create flows). For
    // user-supplied names we reject duplicates rather than silently
    // suffixing; consistency with renameWorkspace's behaviour.
    function _nextDefaultWorkspaceName() {
        var n = workspaces.length + 1;
        while (_isWorkspaceNameTaken('Workspace ' + n)) n++;  // i18n-exempt: a default written into the workspace and carried out through the .bww export; a translated one would freeze one language into somebody else's Bowire
        return 'Workspace ' + n;
    }
    // Returns the new workspace on success, or null if the explicit
    // name was already taken. Callers should toast on null so the
    // operator sees why their create attempt didn't land.
    function createWorkspace(name, color) {
        var requested = String(name || '').trim();
        if (requested) {
            if (_isWorkspaceNameTaken(requested)) {
                // v2.2 W1 — distinguish trash-collision vs live-collision
                // so the operator knows to restore-or-purge instead of
                // chasing a phantom workspace.
                if (!_toastIfTrashCollision(requested)) {
                    if (typeof toast === 'function') {
                        toast(t('workspace.nameTaken', { name: requested }), 'error');
                    }
                }
                return null;
            }
        } else {
            requested = _nextDefaultWorkspaceName();
        }
        var id = 'ws_' + Math.random().toString(36).slice(2, 10);
        var ws = {
            id: id,
            name: requested,
            color: color || '#6366f1',
            createdAt: Date.now(),
            lastOpenedAt: Date.now(),
            // Self-contained workspaces (#A): envs live under
            // wsKey(ENVIRONMENTS_KEY), not in a cross-workspace shared
            // pool, so there's no inclusion list to track. Workspaces
            // start empty; the operator creates envs via the env
            // dropdown's "+ New environment…" item or via the env
            // overview's "+ New environment" button.
            // #212 Phase 0 — workspace storage mode. Drives every
            // entity store (recordings, env-sync, future collections /
            // flows). Default 'disk' (~/.bowire/workspaces/<id>/);
            // operator can opt into 'browser-only' via Settings →
            // General → Storage.
            storage: 'disk',
        };
        workspaces.push(ws);
        activeWorkspaceId = id;
        persistWorkspaces();
        return ws;
    }

    // #127 follow-up — "Save As" / Fork-Workspace affordance. v1.9
    // had Save-As at the workspace dropdown; v2.0's auto-save model
    // dropped explicit Save-As. This helper rebuilds the path: create
    // a fresh workspace under <newName> + clone every _WORKSPACE_DATA_KEYS
    // value + every preset-mode bucket from the source workspace's
    // localStorage namespace into the new one. Returns the new
    // workspace, or null when the create itself fails (name taken).
    function duplicateWorkspace(sourceId, newName) {
        var source = workspaces.find(function (w) { return w.id === sourceId; });
        if (!source) return null;
        var fresh = createWorkspace(newName || (source.name + ' (copy)'), source.color);
        if (!fresh) return null;
        // _WORKSPACE_DATA_KEYS is the canonical "everything this
        // workspace owns" list; iterating it covers URLs / envs /
        // collections / recordings / flows / pins / favorites /
        // benchmarks / open tabs without bespoke per-key code.
        try {
            _WORKSPACE_DATA_KEYS.forEach(function (k) {
                var raw = localStorage.getItem(wsKeyFor(sourceId, k));
                if (raw !== null) {
                    localStorage.setItem(wsKeyFor(fresh.id, k), raw);
                }
            });
            // Presets framework storage — same shape as data keys but
            // keyed under bowire_presets_<mode> per workspace. Copy
            // each known mode bucket so saved configs travel too.
            if (Array.isArray(_WORKSPACE_PRESET_MODES)) {
                _WORKSPACE_PRESET_MODES.forEach(function (mode) {
                    var pkey = 'bowire_presets_' + mode;
                    var raw = localStorage.getItem(wsKeyFor(sourceId, pkey));
                    if (raw !== null) {
                        localStorage.setItem(wsKeyFor(fresh.id, pkey), raw);
                    }
                });
            }
            markSaved('duplicate');
        } catch (e) {
            console.warn('[bowire] duplicateWorkspace failed mid-copy', e);
        }
        return fresh;
    }

    function switchWorkspace(id) {
        var ws = workspaces.find(function (w) { return w.id === id; });
        if (!ws) return;
        activeWorkspaceId = id;
        ws.lastOpenedAt = Date.now();
        persistWorkspaces();
        // #116 Phase 2 — every per-workspace store routes through
        // wsKey(...) keyed off activeWorkspaceId. A full reload
        // is the cleanest way to swap recordings / collections /
        // env / URLs / tabs / scripts to the new namespace; an
        // in-place re-fetch would have to walk every load-fn,
        // re-render every cached widget, and clear the URL bar's
        // discovery state — significantly more surface to get
        // wrong. Wallclock cost is one paint.
        try { window.location.reload(); } catch { /* embedded host */ }
    }
    // #146 — workspace-level switch: include all shared environments
    // #212 Phase 0 — workspace-level storage decision. One toggle per
    // workspace drives every entity store (recordings, env-sync,
    // future collections / flows). Replaces the per-subsystem
    // recordingStorageMode field (kept as a legacy alias for
    // back-compat in case any caller still reads it).
    //
    //   'disk'         (default) → ~/.bowire/workspaces/<id>/ is the
    //                              source of truth. localStorage acts
    //                              as a best-effort cache and silently
    //                              degrades on quota errors (so a huge
    //                              recording doesn't blow the tab).
    //                              Recordings initial-load is manifest-
    //                              only; step bodies hydrate on demand.
    //   'browser-only'           → localStorage is the only store;
    //                              no disk writes for ANY entity.
    //                              Subject to the ~5-10 MB browser
    //                              quota; useful for sandbox / privacy
    //                              workflows.
    //
    // #196 will add a 'git' value (workspace lives as a checked-out
    // folder); browser-only is rejected on a git workspace.
    function getWorkspaceStorageMode(ws) {
        var target = ws || (typeof activeWorkspace === 'function' ? activeWorkspace() : null);
        if (!target) return 'disk';
        var s = target.storage;
        if (s === 'browser-only') return 'browser-only';
        if (s === 'disk') return 'disk';
        // Fallback to the retired recordingStorageMode for workspaces
        // that haven't been migrated yet (migration runs once on
        // boot, but a freshly-imported pre-#212 workspace can land
        // here mid-session).
        var legacy = target.recordingStorageMode;
        if (legacy === 'browser-only') return 'browser-only';
        return 'disk';
    }
    function setWorkspaceStorageMode(id, mode) {
        var ws = workspaces.find(function (w) { return w.id === id; });
        if (!ws) return;
        ws.storage = (mode === 'browser-only') ? 'browser-only' : 'disk';
        // Mirror onto the legacy field so any old caller still sees
        // the same answer. Recordings code reads through
        // getRecordingStorageMode → getWorkspaceStorageMode, so this
        // mirror is just defensive.
        ws.recordingStorageMode = ws.storage;
        persistWorkspaces();
    }

    // #196 Phase 2.3 — per-workspace storage root override. When set
    // (typically by the operator pointing the workspace at a checked-
    // out git folder), backend stores resolve under it via
    // BowireUserContext.GetWorkspacePath(workspaceId, storageRoot, …)
    // instead of the legacy ~/.bowire/workspaces/<id>/ layout. Only
    // meaningful for storage === 'disk'; the value is persisted but
    // ignored for 'browser-only'. Empty string clears the override.
    function getWorkspaceStorageRoot(ws) {
        var target = ws || (typeof activeWorkspace === 'function' ? activeWorkspace() : null);
        if (!target) return null;
        var raw = target.storageRoot;
        if (typeof raw !== 'string') return null;
        var trimmed = raw.trim();
        return trimmed.length > 0 ? trimmed : null;
    }
    function setWorkspaceStorageRoot(id, path) {
        var ws = workspaces.find(function (w) { return w.id === id; });
        if (!ws) return;
        var trimmed = (typeof path === 'string') ? path.trim() : '';
        if (trimmed.length === 0) {
            // Clear → drop the field so the workspace JSON stays clean
            // for installs that never opted in. delete is fine on a
            // plain workspace object; persistWorkspaces serialises
            // whatever shape is left.
            delete ws.storageRoot;
        } else {
            ws.storageRoot = trimmed;
        }
        persistWorkspaces();
    }

    // #299 — Per-workspace external proxy endpoint. Optional URL of an
    // externally-running `bowire proxy` instance that the workbench's
    // Proxy rail should talk to. When unset:
    //   - standalone: fall back to BOWIRE_PROXY_DEFAULT_API_URL (the
    //     loopback the CLI binds to), preserving v1.x behaviour.
    //   - embedded:   the rail renders a "CLI-only or external URL"
    //     empty state instead of auto-connecting to loopback, since
    //     there is no in-host proxy listener in embedded mode.
    // Workspace-scoped so a project can pin its team's shared proxy
    // host (e.g. http://proxy.dev.internal:8889) via the .bww file.
    var PROXY_ENDPOINT_KEY = 'bowire_proxy_endpoint';
    function getWorkspaceProxyEndpoint(wsId) {
        var id = wsId || activeWorkspaceId;
        if (!id) return '';
        try {
            var raw = localStorage.getItem(_wsKeyFor(id, PROXY_ENDPOINT_KEY));
            return (typeof raw === 'string') ? raw.trim() : '';
        } catch { return ''; }
    }
    function setWorkspaceProxyEndpoint(wsId, url) {
        var id = wsId || activeWorkspaceId;
        if (!id) return false;
        var trimmed = (typeof url === 'string') ? url.trim() : '';
        try {
            if (trimmed.length === 0) {
                localStorage.removeItem(_wsKeyFor(id, PROXY_ENDPOINT_KEY));
            } else {
                localStorage.setItem(_wsKeyFor(id, PROXY_ENDPOINT_KEY), trimmed);
            }
            return true;
        } catch { return false; }
    }

    // #193 Phase 2 — plugin pins (Dictionary<protocolId, semverString>)
    // declared in the .bww file's `pluginPins` field. Lives in
    // localStorage under wsKey('bowire_plugin_pins'), so the existing
    // workspace export/import machinery round-trips it via
    // _WORKSPACE_DATA_KEYS without bespoke wiring. Empty / missing
    // means no requirement, current behaviour preserved.
    var PLUGIN_PINS_KEY = 'bowire_plugin_pins';
    function getWorkspacePluginPins(wsId) {
        var id = wsId || activeWorkspaceId;
        if (!id) return {};
        try {
            var raw = localStorage.getItem(_wsKeyFor(id, PLUGIN_PINS_KEY));
            if (!raw) return {};
            var parsed = JSON.parse(raw);
            return (parsed && typeof parsed === 'object' && !Array.isArray(parsed))
                ? parsed : {};
        } catch { return {}; }
    }
    function setWorkspacePluginPins(wsId, pins) {
        var id = wsId || activeWorkspaceId;
        if (!id) return false;
        var safe = (pins && typeof pins === 'object' && !Array.isArray(pins))
            ? pins : {};
        // Drop empty-string versions silently — they're noise, not a
        // valid semver constraint. Keep null + non-string values out
        // for the same reason; the .bww schema is Dictionary<string, string>.
        var cleaned = {};
        Object.keys(safe).forEach(function (k) {
            var v = safe[k];
            if (typeof v === 'string' && v.length > 0) cleaned[k] = v;
        });
        try {
            if (Object.keys(cleaned).length === 0) {
                localStorage.removeItem(_wsKeyFor(id, PLUGIN_PINS_KEY));
            } else {
                localStorage.setItem(_wsKeyFor(id, PLUGIN_PINS_KEY),
                    JSON.stringify(cleaned));
            }
            return true;
        } catch { return false; }
    }

    // #193 Phase 2 — pin-check against loaded protocol registry on
    // workspace open. Result shape mirrors checkMissingPlugins(rec)
    // in recording.js so a future unified pin-check modal can share
    // the rendering surface. The diff is computed client-side from
    // /api/plugins/protocols (already loaded for the recording-side
    // pin check) — no new endpoint required.
    //
    // Per-session ignore-list keyed by workspace id so the operator
    // can dismiss the banner for the current workspace + Bowire
    // session without persisting. Crossing a restart re-surfaces the
    // check so an operator who forgot can't silently keep replaying
    // against a missing protocol.
    var _pinCheckIgnoredThisSession = {};
    async function checkWorkspacePluginPins(wsId) {
        var id = wsId || activeWorkspaceId;
        if (!id) return { missing: [], wrongVersion: [], catalog: {} };
        var pins = getWorkspacePluginPins(id);
        var pinIds = Object.keys(pins);
        if (pinIds.length === 0) return { missing: [], wrongVersion: [], catalog: {} };

        var info = null;
        try {
            var r = await fetch(config.prefix + '/api/plugins/protocols');
            if (r.ok) info = await r.json();
        } catch { /* offline / embedded — treat as 'all ok' so we don't nag */ }
        if (!info) return { missing: [], wrongVersion: [], catalog: {} };

        var loaded = {};
        (info.loaded || []).forEach(function (pid) { loaded[String(pid).toLowerCase()] = true; });
        var catalog = info.catalog || {};
        var missing = [];
        pinIds.forEach(function (pid) {
            var lower = String(pid).toLowerCase();
            if (loaded[lower]) return;
            missing.push({ id: lower, packageId: catalog[lower] || null, version: pins[pid] });
        });
        // wrongVersion left empty in Phase 2.1 — assemblies don't
        // expose their semver through /api/plugins/protocols today.
        // Folded in as soon as the registry surfaces it (#196 follow-up).
        return { missing: missing, wrongVersion: [], catalog: catalog };
    }
    function ignoreWorkspacePinCheckForSession(wsId) {
        var id = wsId || activeWorkspaceId;
        if (id) _pinCheckIgnoredThisSession[id] = true;
    }
    function isWorkspacePinCheckIgnored(wsId) {
        var id = wsId || activeWorkspaceId;
        return id ? !!_pinCheckIgnoredThisSession[id] : false;
    }

    // Cached result for the active workspace so render() can render
    // synchronously. null = not checked yet / hidden; {missing,
    // installing, perPackage, error, wsId} = banner active. Shape
    // mirrors recording.js's pluginCheckState so the existing
    // "post-install restart" modal in renderPluginCheckModal can be
    // reused for the workspace flow once item 3 lands.
    var workspacePinCheckState = null;

    async function triggerWorkspacePinCheck(wsId) {
        var id = wsId || activeWorkspaceId;
        if (!id) { workspacePinCheckState = null; return; }
        if (isWorkspacePinCheckIgnored(id)) { workspacePinCheckState = null; return; }
        var result = await checkWorkspacePluginPins(id);
        if (result.missing.length === 0 && result.wrongVersion.length === 0) {
            workspacePinCheckState = null;
        } else {
            workspacePinCheckState = {
                wsId: id,
                missing: result.missing,
                wrongVersion: result.wrongVersion,
                installing: false,
                installedAll: false,
                error: null,
                perPackage: {}
            };
        }
        try { if (typeof render === 'function') render(); } catch { /* embedded host without render */ }
    }
    function dismissWorkspacePinCheck() {
        if (workspacePinCheckState) ignoreWorkspacePinCheckForSession(workspacePinCheckState.wsId);
        workspacePinCheckState = null;
        try { if (typeof render === 'function') render(); } catch { /* ignore */ }
    }
    // Cached /api/plugins/protocols result so the pin editor's
    // "available protocols" dropdown and the pin-check banner share
    // one fetch. Shape: { loaded: [<id>], catalog: { <id>: <packageId> } }.
    // First read kicks off the fetch + a re-render; subsequent reads
    // hit the cache. Invalidate by setting _pluginCatalogCache = null
    // (e.g. after a plugin install to surface a freshly-loaded one).
    var _pluginCatalogCache = null;
    var _pluginCatalogFetching = false;
    function ensurePluginCatalog() {
        if (_pluginCatalogCache || _pluginCatalogFetching) return;
        _pluginCatalogFetching = true;
        fetch(config.prefix + '/api/plugins/protocols')
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (info) {
                _pluginCatalogCache = info || { loaded: [], catalog: {} };
                _pluginCatalogFetching = false;
                try { if (typeof render === 'function') render(); } catch { /* ignore */ }
            })
            .catch(function () {
                _pluginCatalogCache = { loaded: [], catalog: {} };
                _pluginCatalogFetching = false;
                try { if (typeof render === 'function') render(); } catch { /* ignore */ }
            });
    }
    function getCachedPluginCatalog() {
        return _pluginCatalogCache || { loaded: [], catalog: {} };
    }
    function invalidatePluginCatalogCache() { _pluginCatalogCache = null; }

    async function installAllWorkspacePins() {
        var st = workspacePinCheckState;
        if (!st || st.installing) return;
        st.installing = true; st.error = null;
        render();
        var anyFailed = false;
        for (var i = 0; i < st.missing.length; i++) {
            var entry = st.missing[i];
            if (!entry.packageId) {
                st.perPackage[entry.id] = 'failed';
                anyFailed = true;
                continue;
            }
            st.perPackage[entry.id] = 'installing';
            render();
            try {
                var resp = await fetch(config.prefix + '/api/plugins/install', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ packageId: entry.packageId })
                });
                if (!resp.ok) throw new Error('HTTP ' + resp.status);
                st.perPackage[entry.id] = 'done';
            } catch {
                st.perPackage[entry.id] = 'failed';
                anyFailed = true;
            }
            render();
        }
        st.installing = false;
        st.installedAll = !anyFailed;
        if (anyFailed) st.error = 'Some installs failed. Check the workbench logs.';
        render();
    }

    // #196 Phase 2.4 — git-backed FS-watch SSE subscriber. Opens an
    // EventSource against the standalone CLI's /api/workspace/events
    // route and surfaces a sticky toast with a "Reload" action on any
    // received event. The watcher debounces server-side at 300 ms, so
    // the burst from an editor save lands as one or two events at most.
    //
    // Per-session state so a workspace switch (which triggers a full
    // page reload) starts fresh, and so subsequent events within one
    // session don't stack a second toast on top of an undismissed one
    // — the existing toast is the operator's signal that "the disk
    // moved since you last reloaded"; nagging twice is noise.
    var _fsWatchSource = null;
    var _fsWatchToast = null;
    function startWorkspaceFsWatchSubscriber(storageRoot) {
        if (!storageRoot || _fsWatchSource) return;
        var url = config.prefix + '/api/workspace/events?storageRoot=' + encodeURIComponent(storageRoot);
        try {
            _fsWatchSource = new EventSource(url);
        } catch (e) {
            _fsWatchSource = null;
            return;
        }
        _fsWatchSource.onmessage = function (evt) {
            if (_fsWatchToast || typeof toast !== 'function') return;
            var payload = null;
            try { payload = JSON.parse(evt.data); } catch { /* tolerate */ }
            var hint = (payload && payload.path)
                ? t('fsWatch.pathChanged', { path: payload.path })
                : t('fsWatch.filesChanged');
            _fsWatchToast = toast(t('fsWatch.reloadPrompt', { what: hint }), 'info', {
                duration: 0, // sticky — explicit dismiss only
                action: {
                    label: t('fsWatch.reload'),
                    onClick: function () {
                        try { window.location.reload(); }
                        catch { /* embedded host */ }
                    }
                }
            });
            // Clear the deduplicating reference when the operator
            // dismisses the toast (either via the close button or
            // the action button — both pull the node out of the DOM).
            // Poll on rAF so a future event can re-surface the toast
            // without us needing to monkey-patch dismissToast.
            var _watchDismissed = function () {
                if (!_fsWatchToast || !_fsWatchToast.isConnected) {
                    _fsWatchToast = null;
                    return;
                }
                afterRender(_watchDismissed);
            };
            afterRender(_watchDismissed);
        };
        _fsWatchSource.onerror = function () {
            // 501 from an embedded host without AddBowireGitWorkspace,
            // 4xx from a bad storageRoot, or transient connection
            // drop — close cleanly so a stale handle doesn't pin a
            // connection. The next workspace open re-arms.
            try { _fsWatchSource && _fsWatchSource.close(); } catch { /* ignore */ }
            _fsWatchSource = null;
        };
    }

    // Back-compat aliases — recording.js + any other caller still
    // imports these names. Both delegate to the workspace-level
    // helpers. Drop these once every call site has migrated.
    function getRecordingStorageMode(ws) { return getWorkspaceStorageMode(ws); }
    function setWorkspaceRecordingStorageMode(id, mode) { setWorkspaceStorageMode(id, mode); }

    // One-shot migration: derive workspace.storage from the legacy
    // recordingStorageMode for every existing workspace. Stamps a
    // marker so subsequent boots skip the walk. Runs before any UI
    // reads workspace.storage so the toggle reflects the migrated
    // value on first render.
    function migrateWorkspaceStorage() {
        var marker = 'bowire_workspace_storage_v1';
        try {
            if (localStorage.getItem(marker) === 'done') return;
        } catch { /* ignore */ }
        var dirty = false;
        for (var i = 0; i < workspaces.length; i++) {
            var w = workspaces[i];
            if (w.storage === 'disk' || w.storage === 'browser-only') continue;
            // 'both' / 'disk-only' / undefined all collapse to 'disk'.
            // 'browser-only' carries through.
            w.storage = (w.recordingStorageMode === 'browser-only') ? 'browser-only' : 'disk';
            dirty = true;
        }
        if (dirty) persistWorkspaces();
        try { localStorage.setItem(marker, 'done'); } catch { /* ignore */ }
    }
    try { migrateWorkspaceStorage(); } catch { /* ignore */ }

    // Retired with the self-contained workspaces refactor (#A) — envs
    // are workspace-owned, not subscribed-to. Stub stays for any
    // straggler call sites; a follow-up sweep removes them.
    function setWorkspaceIncludeAllEnvs(_id, _value) { /* no-op */ }

    function renameWorkspace(id, name) {
        var ws = workspaces.find(function (w) { return w.id === id; });
        if (!ws) return false;
        var trimmed = String(name || '').trim();
        if (!trimmed) return false;
        if (_isWorkspaceNameTaken(trimmed, id)) {
            if (typeof toast === 'function') {
                toast(t('workspace.nameTaken', { name: trimmed }), 'error');
            }
            return false;
        }
        ws.name = trimmed;
        persistWorkspaces();
        return true;
    }
    // #194 — Workspaces trash. Cross-workspace store (a global
    // browser preference, not per-workspace — the workspace IS the
    // thing being soft-deleted) shaped like recordingsTrash /
    // collectionsTrash so the global Trash drawer can render the
    // bucket with the same chrome. Each entry carries the workspace
    // metadata (id, name, color, …), the per-workspace localStorage
    // payload as a `data` map, and a `deletedAt` timestamp. TTL +
    // purge live alongside the other trash sections.
    const WORKSPACES_TRASH_KEY = 'bowire_workspaces_trash';
    let workspacesTrash = [];
    // v2.2 W2a — module-scope side channel for the last delete's
    // snapshot, keyed by workspace id. The toast / action-log call
    // site reads from here so the undoSpec carries the snapshot
    // directly (Option B: decouple action log from Trash). Drops
    // the entry on read so a stale snapshot doesn't leak when the
    // same id is reused.
    let _lastWorkspaceDeleteSnapshot = {};
    try {
        var rawWsTrash = localStorage.getItem(WORKSPACES_TRASH_KEY);
        if (rawWsTrash) {
            var parsedWsTrash = JSON.parse(rawWsTrash);
            if (Array.isArray(parsedWsTrash)) workspacesTrash = parsedWsTrash;
        }
    } catch { /* corrupt — start empty */ }
    function persistWorkspacesTrash() {
        try { localStorage.setItem(WORKSPACES_TRASH_KEY, JSON.stringify(workspacesTrash)); }
        catch { /* quota / disabled — non-fatal */ }
    }

    // Snapshot the per-workspace localStorage namespace into a plain
    // object so the workspace can be re-hydrated on restore. Includes
    // the data buckets, the browser-state buckets, and the preset
    // mode buckets — the same three lists deleteWorkspace clears.
    function _snapshotWorkspaceData(id) {
        var data = {};
        function _read(k) {
            try { return localStorage.getItem(_wsKeyFor(id, k)); }
            catch { return null; }
        }
        if (Array.isArray(_WORKSPACE_DATA_KEYS)) {
            _WORKSPACE_DATA_KEYS.forEach(function (k) {
                var v = _read(k);
                if (v != null) data[k] = v;
            });
        }
        if (Array.isArray(_WORKSPACE_BROWSER_STATE_KEYS)) {
            _WORKSPACE_BROWSER_STATE_KEYS.forEach(function (k) {
                var v = _read(k);
                if (v != null) data[k] = v;
            });
        }
        if (Array.isArray(_WORKSPACE_PRESET_MODES)) {
            _WORKSPACE_PRESET_MODES.forEach(function (mode) {
                var pk = 'bowire_presets_' + mode;
                var v = _read(pk);
                if (v != null) data[pk] = v;
            });
        }
        return data;
    }

    // Re-write a snapshot back into the per-workspace localStorage
    // namespace. Used by restoreWorkspaceFromTrash + the undo
    // resolver. Tolerates a partial snapshot (only the buckets that
    // were populated round-trip).
    function _restoreWorkspaceData(id, data) {
        if (!data || typeof data !== 'object') return;
        try {
            Object.keys(data).forEach(function (k) {
                var v = data[k];
                if (v == null) return;
                localStorage.setItem(_wsKeyFor(id, k), v);
            });
        } catch { /* quota / disabled — best-effort */ }
    }

    function _purgeWorkspaceData(id) {
        try {
            if (Array.isArray(_WORKSPACE_DATA_KEYS)) {
                _WORKSPACE_DATA_KEYS.forEach(function (k) {
                    localStorage.removeItem(wsKeyFor(id, k));
                });
            }
            if (Array.isArray(_WORKSPACE_BROWSER_STATE_KEYS)) {
                _WORKSPACE_BROWSER_STATE_KEYS.forEach(function (k) {
                    localStorage.removeItem(wsKeyFor(id, k));
                });
            }
            if (Array.isArray(_WORKSPACE_PRESET_MODES)) {
                _WORKSPACE_PRESET_MODES.forEach(function (mode) {
                    localStorage.removeItem(wsKeyFor(id, 'bowire_presets_' + mode));
                });
            }
        } catch { /* localStorage quota / disabled — best-effort cleanup */ }
    }

    // v2.2 W1 — disk-side counterpart to _purgeWorkspaceData. Fires a
    // DELETE against the host's workspace-folder endpoint so a hard-
    // delete (or a Trash-bucket purge) doesn't leave gigabytes of
    // recording chunks orphaned under ~/.bowire/workspaces/<id>/.
    //
    // Best-effort: embedded hosts refuse the call (the endpoint is
    // standalone-only), and browser-storage-only workspaces never
    // wrote any disk bytes. Either way the JS-side localStorage purge
    // already happened, so a failed disk-side wipe is logged but not
    // surfaced to the operator — the trash entry / action log have
    // already disappeared from the UI by the time this lands.
    function _purgeWorkspaceDiskStorage(id) {
        if (!id) return;
        try {
            // Match the prefix convention every other api caller uses
            // (window.config.prefix is the mount path; empty string in
            // standalone, '/bowire' when MapBowire() is embedded).
            var prefix = (typeof config !== 'undefined'
                && config && typeof config.prefix === 'string')
                ? config.prefix : '';
            var url = prefix + '/api/workspace/' + encodeURIComponent(id);
            // fetch is fire-and-forget — the JS side has already
            // committed the localStorage purge by this point, so the
            // operator's mental model is "deleted". The disk wipe is a
            // pure background hygiene operation.
            if (typeof fetch === 'function') {
                fetch(url, { method: 'DELETE' }).then(function (resp) {
                    if (!resp.ok && resp.status !== 403 && resp.status !== 404) {
                        console.warn('[workspace-purge] disk wipe failed', resp.status, id);
                    }
                }).catch(function (e) {
                    console.warn('[workspace-purge] disk wipe network error', e);
                });
            }
        } catch (e) { console.warn('[workspace-purge] disk wipe threw', e); }
    }

    // #194 — Restore a workspace from the trash bucket. Re-inserts at
    // the original index when possible (falls back to append), pipes
    // every persisted bucket back into the per-workspace namespace,
    // and emits a render so every rail re-reads from the rehydrated
    // store immediately.
    function restoreWorkspaceFromTrash(trashEntry) {
        if (!trashEntry || !trashEntry.workspace) return false;
        var ws = trashEntry.workspace;
        // Strip a stale 'deletedAt' marker that may have been added
        // earlier so the restored workspace looks like a clean
        // record again.
        delete ws.deletedAt;
        if (workspaces.find(function (w) { return w.id === ws.id; })) return false;
        var idx = typeof trashEntry.originalIdx === 'number'
            ? trashEntry.originalIdx : workspaces.length;
        if (idx < 0) idx = 0;
        if (idx > workspaces.length) idx = workspaces.length;
        workspaces.splice(idx, 0, ws);
        _restoreWorkspaceData(ws.id, trashEntry.data || {});
        // Drop the entry from the trash list now that it's back.
        var ti = workspacesTrash.indexOf(trashEntry);
        if (ti >= 0) workspacesTrash.splice(ti, 1);
        persistWorkspacesTrash();
        persistWorkspaces();
        // If there's no active workspace (because the deletion of the
        // last workspace cleared activeWorkspaceId), auto-activate the
        // restored one — the operator's mental model is 'I restored
        // it, why is the UI still saying No workspace?'. switchWorkspace
        // does the full state rehydration via a page reload so the
        // in-memory caches (serverUrls / recordings / collections / …)
        // get refilled from the restored per-workspace localStorage
        // namespace. Without it, the topbar chip + every rail keeps
        // pointing at the empty fallback state. Operator feedback: 'a
        // restored workspace should actually be activated
        // automatically, because it is the only one'.
        if (!activeWorkspaceId && typeof switchWorkspace === 'function') {
            switchWorkspace(ws.id);
        }
        return true;
    }

    // v2.2 W2a — Re-hydrate a workspace from a SNAPSHOT (not from a
    // trash entry). Used by the action-log resolver when undoing a
    // workspace-delete in hard mode, where there's no trash entry to
    // consult. Mirrors restoreWorkspaceFromTrash's spliceback logic
    // but reads the snapshot off the action-log entry directly.
    function restoreWorkspaceFromSnapshot(snapshot) {
        if (!snapshot || !snapshot.workspace) return false;
        var ws = JSON.parse(JSON.stringify(snapshot.workspace));
        delete ws.deletedAt;
        if (workspaces.find(function (w) { return w.id === ws.id; })) return false;
        var idx = typeof snapshot.originalIdx === 'number'
            ? snapshot.originalIdx : workspaces.length;
        if (idx < 0) idx = 0;
        if (idx > workspaces.length) idx = workspaces.length;
        workspaces.splice(idx, 0, ws);
        _restoreWorkspaceData(ws.id, snapshot.data || {});
        persistWorkspaces();
        if (!activeWorkspaceId && typeof switchWorkspace === 'function') {
            switchWorkspace(ws.id);
        }
        return true;
    }

    // Hard-delete a workspace from the trash (no recovery). Mirrors
    // the per-bucket 'delete forever' affordance on every other
    // trash section.
    // v2.2 W1 — ALSO trigger the disk-storage purge so per-workspace
    // recording chunks under ~/.bowire/workspaces/<id>/ don't outlive
    // the trash entry. _purgeWorkspaceData was already called by
    // deleteWorkspace before the entry landed in the trash (so the
    // localStorage namespace is gone), but the disk wipe was missing
    // — that's the leak this closes.
    function purgeWorkspaceFromTrash(trashEntry) {
        if (!trashEntry || !trashEntry.workspace) return;
        var id = trashEntry.workspace.id;
        _purgeWorkspaceData(id);
        _purgeWorkspaceDiskStorage(id);
        var ti = workspacesTrash.indexOf(trashEntry);
        if (ti >= 0) workspacesTrash.splice(ti, 1);
        persistWorkspacesTrash();
    }

    // v2.2 W2 — read the operator's Soft/Hard workspace-delete preference
    // from localStorage. Defaults to 'soft' so installs that never opt
    // in see the v2.1 behaviour. Centralised here so deleteWorkspace +
    // the call sites + the confirm-dialog copy all read from the same
    // source of truth.
    function getWorkspaceDeleteMode() {
        try {
            var v = localStorage.getItem('bowire_workspace_delete_mode');
            return v === 'hard' ? 'hard' : 'soft';
        } catch { return 'soft'; }
    }

    function deleteWorkspace(id) {
        var idx = workspaces.findIndex(function (w) { return w.id === id; });
        if (idx < 0) return false;
        var removed = workspaces[idx];
        // #194 / v2.2 W2 — Snapshot ALWAYS taken. In soft mode it lands
        // both in the trash bucket (for the Trash drawer surface) AND
        // is returned to the caller (action-log resolver in W2a reads
        // it via the entry's undoSpec). In hard mode we skip the trash
        // bucket entirely — the snapshot still travels with the
        // action-log entry so Ctrl/Cmd+Z works for the brief window
        // before the action log times out.
        var snapshot = _snapshotWorkspaceData(id);
        var mode = getWorkspaceDeleteMode();
        if (mode !== 'hard') {
            workspacesTrash.unshift({
                workspace: JSON.parse(JSON.stringify(removed)),
                data: snapshot,
                originalIdx: idx,
                deletedAt: Date.now()
            });
            persistWorkspacesTrash();
        }
        // Stash the snapshot on a module-scope side channel keyed by
        // id so the toast / action-log call site can read it without
        // a second _snapshotWorkspaceData walk. The key drops itself
        // on read so a stale entry doesn't leak.
        try { _lastWorkspaceDeleteSnapshot[id] = {
            workspace: JSON.parse(JSON.stringify(removed)),
            data: snapshot,
            originalIdx: idx,
            deletedAt: Date.now(),
            mode: mode
        }; } catch { /* ignore */ }
        workspaces.splice(idx, 1);

        // Workspace = project folder (#155): per-workspace localStorage
        // namespace gets purged on delete so a leftover wsKeyFor(id, ...)
        // entry doesn't haunt the next workspace that happens to share
        // a key. The trash entry (soft mode) holds the data snapshot
        // for restore; here we drop the live namespace so a freshly-
        // created workspace can claim the same id without colliding.
        _purgeWorkspaceData(id);
        // v2.2 W1 — hard-delete: also wipe disk-side storage so per-
        // workspace recording chunks don't leak. In soft mode the disk
        // wipe is deferred to purgeWorkspaceFromTrash (the operator
        // may still restore from Trash, in which case the disk bytes
        // are still useful as the soft-delete snapshot can't recreate
        // them — the chunks are too large for the data snapshot).
        if (mode === 'hard') {
            _purgeWorkspaceDiskStorage(id);
        }

        if (activeWorkspaceId === id) {
            if (workspaces.length === 0) {
                // Honest empty state: no workspace = no scope.
                // Auto-seeding a "Personal" workspace looked plausible
                // in the dropdown + settings tree but quietly broke
                // every per-workspace persist path (in-memory caches
                // still pointed at the deleted namespace; new URLs /
                // recordings didn't render because the load-fns ran
                // against the old state). The user-facing fix is to
                // mirror reality — empty workspaces[] means no active
                // workspace, every rail surfaces the same "create one
                // to start" empty state, and the topbar switcher reads
                // "[no workspace]".
                activeWorkspaceId = null;
                try {
                    if (Array.isArray(_WORKSPACE_DATA_KEYS)) {
                        _WORKSPACE_DATA_KEYS.forEach(function (k) {
                            localStorage.removeItem('bowire_ws_orphan_'
                                + String(k).replace(/^bowire_/, ''));
                        });
                    }
                    if (Array.isArray(_WORKSPACE_BROWSER_STATE_KEYS)) {
                        _WORKSPACE_BROWSER_STATE_KEYS.forEach(function (k) {
                            localStorage.removeItem('bowire_ws_orphan_'
                                + String(k).replace(/^bowire_/, ''));
                        });
                    }
                } catch { /* best-effort */ }
            } else {
                // v2.2 W1 — switch to the first remaining workspace.
                // The state reset + reload of the NEW active workspace's
                // data both happen below so neither branch leaks state
                // from the deleted workspace into the surviving one.
                activeWorkspaceId = workspaces[0].id;
            }
            // v2.2 W1 — reset the in-memory state UNCONDITIONALLY
            // when the active workspace was deleted (previously the
            // reset only fired in the workspaces.length===0 branch,
            // so deleting a non-last workspace left the deleted
            // workspace's URLs / recordings / collections sitting in
            // the surviving workspace's view until a full reload).
            // Then re-hydrate from the NEW active workspace's namespace
            // if there's still one to land on — otherwise the
            // surviving workspace would render the empty defaults
            // even though its localStorage namespace is populated.
            try {
                if (typeof serverUrls !== 'undefined' && Array.isArray(serverUrls)) serverUrls.length = 0;
                if (typeof serverUrlAliases !== 'undefined' && serverUrlAliases) {
                    Object.keys(serverUrlAliases).forEach(function (k) { delete serverUrlAliases[k]; });
                }
                if (typeof recordingsList !== 'undefined' && Array.isArray(recordingsList)) recordingsList.length = 0;
                if (typeof collectionsList !== 'undefined' && Array.isArray(collectionsList)) collectionsList.length = 0;
                if (typeof flowsList !== 'undefined' && Array.isArray(flowsList)) flowsList.length = 0;
                if (typeof environments !== 'undefined' && Array.isArray(environments)) environments.length = 0;
                if (typeof services !== 'undefined' && Array.isArray(services)) services.length = 0;
                if (typeof favorites !== 'undefined' && Array.isArray(favorites)) favorites.length = 0;
            } catch { /* defensive — some arrays may not be declared yet */ }

            // Re-hydrate the in-memory caches from the new active
            // workspace's localStorage namespace so the surviving
            // rails render the surviving workspace's content instead
            // of empty defaults. Each cache is restored inline (the
            // module doesn't expose dedicated load-fns for every
            // entity); guard each block so a corrupt bucket degrades
            // to the empty state already set above rather than
            // throwing.
            if (activeWorkspaceId) {
                try {
                    var rawU = localStorage.getItem(wsKey(SERVER_URLS_KEY));
                    if (rawU) {
                        var parsedU = JSON.parse(rawU);
                        if (Array.isArray(parsedU)
                            && typeof serverUrls !== 'undefined' && Array.isArray(serverUrls)) {
                            for (var ui = 0; ui < parsedU.length; ui++) serverUrls.push(parsedU[ui]);
                        }
                    }
                } catch { /* leave empty */ }
                try {
                    var rawA = localStorage.getItem(wsKey(SERVER_URL_ALIASES_KEY));
                    if (rawA) {
                        var parsedA = JSON.parse(rawA);
                        if (parsedA && typeof parsedA === 'object'
                            && typeof serverUrlAliases !== 'undefined' && serverUrlAliases) {
                            Object.keys(parsedA).forEach(function (k) {
                                serverUrlAliases[k] = parsedA[k];
                            });
                        }
                    }
                } catch { /* leave empty */ }
                try {
                    if (typeof loadCollections === 'function'
                        && typeof collectionsList !== 'undefined'
                        && Array.isArray(collectionsList)) {
                        var fresh = loadCollections();
                        if (Array.isArray(fresh)) {
                            for (var ci = 0; ci < fresh.length; ci++) collectionsList.push(fresh[ci]);
                        }
                    }
                } catch { /* leave empty */ }
                // recordings / flows / favorites / envs read through
                // their getter-on-demand path
                // (getRecordings / getFlows / getFavorites /
                // getEnvironments), so the next render lands fresh
                // values without an explicit re-hydrate.
            }
        }
        persistWorkspaces();
        return true;
    }

    // #194 — Register kind-specific resolvers for the action log.
    // Resolvers are pure rehydrators: they take an undoSpec from the
    // persisted log and return { undo, redo } closures that operate
    // on the live workbench state. Run at hydrate-time so an entry
    // recorded before the workbench reloaded still has a working
    // Undo button. Each resolver tolerates stale data by returning a
    // no-op fn rather than throwing — the entry falls back to
    // 'expired' through _resolveUndoFn's null guard.
    //
    // Resolver-style serialisable undos for the Phase 1 'clear' sites
    // (history-clear, favorites-clear) are wired here too so a
    // reload doesn't kill the undo affordance for those routes.
    function _findTrashEntryByWorkspaceId(wsId) {
        if (!wsId || !Array.isArray(workspacesTrash)) return null;
        for (var i = 0; i < workspacesTrash.length; i++) {
            var tab = workspacesTrash[i];
            if (tab && tab.workspace && tab.workspace.id === wsId) return tab;
        }
        return null;
    }

    registerActionResolver('workspace-delete', function (spec) {
        if (!spec || !spec.workspaceId) return null;
        return {
            undo: function () {
                // v2.2 W2a — prefer the snapshot the action-log entry
                // carries (Option B: decoupled from Trash). The trash
                // bucket is a user-facing curation surface; if the
                // operator emptied it the action-log undo still works.
                if (spec.workspace && spec.data
                    && typeof restoreWorkspaceFromSnapshot === 'function'
                    && restoreWorkspaceFromSnapshot({
                        workspace: spec.workspace,
                        data: spec.data,
                        originalIdx: spec.originalIdx
                    })) {
                    if (typeof render === 'function') render();
                    return;
                }
                // Fallback (back-compat) — entries persisted BEFORE
                // v2.2 W2a only carried { workspaceId } and read the
                // snapshot from the trash bucket. Walk that path so
                // existing logs keep working; log a one-shot console
                // note so it's visible during the migration window.
                var tab = _findTrashEntryByWorkspaceId(spec.workspaceId);
                if (tab && restoreWorkspaceFromTrash(tab)) {
                    if (typeof render === 'function') render();
                    if (!_warnedLegacyWorkspaceDelete) {
                        _warnedLegacyWorkspaceDelete = true;
                        console.info('[action-log] resolved legacy workspace-delete entry via trash fallback; new entries carry the snapshot inline.');
                    }
                    return;
                }
                if (typeof toast === 'function') {
                    toast(t('workspace.restoreExpired'), 'error');
                }
            },
            redo: function () {
                if (typeof deleteWorkspace === 'function') deleteWorkspace(spec.workspaceId);
                if (typeof render === 'function') render();
            }
        };
    });
    // One-shot diagnostic — flips true the first time a v2.1 entry
    // is replayed via the trash fallback. Keeps the console signal
    // useful without spamming on every undo of every legacy entry.
    var _warnedLegacyWorkspaceDelete = false;

    // workspace-create — symmetric to workspace-delete. Undo soft-
    // deletes the freshly-created workspace (routes through
    // deleteWorkspace so the data snapshot lands in workspacesTrash),
    // redo restores it from that trash entry. deleteWorkspace itself
    // doesn't recordAction, so there's no risk of an undo/redo loop
    // re-logging entries on the way back through.
    registerActionResolver('workspace-create', function (spec) {
        if (!spec || !spec.workspaceId) return null;
        return {
            undo: function () {
                if (typeof deleteWorkspace === 'function') deleteWorkspace(spec.workspaceId);
                if (typeof render === 'function') render();
            },
            redo: function () {
                var tab = _findTrashEntryByWorkspaceId(spec.workspaceId);
                if (tab && restoreWorkspaceFromTrash(tab)) {
                    if (typeof render === 'function') render();
                    return;
                }
                if (typeof toast === 'function') {
                    toast(t('workspace.restorePurged'), 'error');
                }
            }
        };
    });

    registerActionResolver('workspace-rename', function (spec) {
        if (!spec || !spec.workspaceId) return null;
        return {
            undo: function () {
                var ws = workspaces.find(function (w) { return w.id === spec.workspaceId; });
                if (!ws) return;
                ws.name = spec.prevName;
                persistWorkspaces();
                if (typeof render === 'function') render();
            },
            redo: function () {
                var ws = workspaces.find(function (w) { return w.id === spec.workspaceId; });
                if (!ws) return;
                ws.name = spec.nextName;
                persistWorkspaces();
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('workspace-color', function (spec) {
        if (!spec || !spec.workspaceId) return null;
        return {
            undo: function () {
                var ws = workspaces.find(function (w) { return w.id === spec.workspaceId; });
                if (!ws) return;
                ws.color = spec.prevColor;
                persistWorkspaces();
                if (typeof render === 'function') render();
            },
            redo: function () {
                var ws = workspaces.find(function (w) { return w.id === spec.workspaceId; });
                if (!ws) return;
                ws.color = spec.nextColor;
                persistWorkspaces();
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('recording-create', function (spec) {
        if (!spec || !spec.recordingId) return null;
        return {
            undo: function () {
                // Soft-delete via the same path the trash-bin uses so
                // redo can restore from recordingsTrash. deleteRecording
                // doesn't call recordAction itself, so the undo path
                // can't loop back into the action log.
                if (typeof deleteRecording === 'function') deleteRecording(spec.recordingId);
                if (typeof render === 'function') render();
            },
            redo: function () {
                // Restore from trash — mirror the recording-delete
                // resolver's undo branch. Walk recordingsTrash for the
                // matching entry, splice it back into recordingsList,
                // and drop the trash entry so the recording doesn't
                // end up in two places.
                if (!Array.isArray(recordingsList)) return;
                if (recordingsList.find(function (r) { return r.id === spec.recordingId; })) return;
                if (!Array.isArray(recordingsTrash)) return;
                for (var i = 0; i < recordingsTrash.length; i++) {
                    var tab = recordingsTrash[i];
                    if (!tab || !tab.entry || tab.entry.id !== spec.recordingId) continue;
                    var idx = (typeof tab.originalIdx === 'number')
                        ? Math.min(tab.originalIdx, recordingsList.length)
                        : recordingsList.length;
                    recordingsList.splice(idx, 0, tab.entry);
                    recordingsTrash.splice(i, 1);
                    if (typeof persistRecordings === 'function') persistRecordings();
                    if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                    break;
                }
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('recording-delete', function (spec) {
        if (!spec || !spec.entry) return null;
        return {
            undo: function () {
                if (!Array.isArray(recordingsList)) return;
                if (recordingsList.find(function (r) { return r.id === spec.entry.id; })) return;
                var idx = (typeof spec.originalIdx === 'number')
                    ? Math.min(spec.originalIdx, recordingsList.length)
                    : recordingsList.length;
                recordingsList.splice(idx, 0, spec.entry);
                if (typeof persistRecordings === 'function') persistRecordings();
                // Drop the matching trash entry if it's still there
                // so the recording doesn't end up in two places.
                if (Array.isArray(recordingsTrash)) {
                    for (var i = 0; i < recordingsTrash.length; i++) {
                        var tab = recordingsTrash[i];
                        if (tab && tab.entry && tab.entry.id === spec.entry.id) {
                            recordingsTrash.splice(i, 1);
                            if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                            break;
                        }
                    }
                }
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (typeof deleteRecording === 'function') deleteRecording(spec.entry.id);
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('recording-rename', function (spec) {
        if (!spec || !spec.recordingId) return null;
        return {
            undo: function () {
                if (typeof renameRecording === 'function') renameRecording(spec.recordingId, spec.prevName);
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (typeof renameRecording === 'function') renameRecording(spec.recordingId, spec.nextName);
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('favorite-remove', function (spec) {
        if (!spec || !spec.service || !spec.method) return null;
        // Resolver paths use the raw toggle helper so re-applying
        // the inverse doesn't trigger a fresh action-log record. The
        // in-session closures captured in history-env.js do the
        // same dance via _suppressFavoriteLog.
        return {
            undo: function () {
                if (typeof _toggleFavoriteRaw === 'function'
                    && typeof isFavorite === 'function'
                    && !isFavorite(spec.service, spec.method)) {
                    _toggleFavoriteRaw(spec.service, spec.method);
                }
            },
            redo: function () {
                if (typeof _toggleFavoriteRaw === 'function'
                    && typeof isFavorite === 'function'
                    && isFavorite(spec.service, spec.method)) {
                    _toggleFavoriteRaw(spec.service, spec.method);
                }
            }
        };
    });

    registerActionResolver('history-clear', function (spec) {
        if (!spec || !Array.isArray(spec.entries)) return null;
        return {
            undo: function () {
                if (typeof restoreHistory === 'function') restoreHistory(spec.entries);
            },
            redo: function () {
                if (typeof clearHistory === 'function') clearHistory();
            }
        };
    });

    registerActionResolver('favorites-clear', function (spec) {
        if (!spec) return null;
        return {
            undo: function () {
                try {
                    var key = (typeof FAVORITES_KEY !== 'undefined') ? FAVORITES_KEY : 'bowire_favorites';
                    localStorage.setItem(wsKey(key), JSON.stringify(spec.entries || []));
                } catch { /* quota / disabled — non-fatal */ }
                if (typeof render === 'function') render();
            },
            redo: function () {
                try {
                    var key = (typeof FAVORITES_KEY !== 'undefined') ? FAVORITES_KEY : 'bowire_favorites';
                    localStorage.removeItem(wsKey(key));
                } catch { /* ignore */ }
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('settings-reset', function (spec) {
        if (!spec || !Array.isArray(spec.entries)) return null;
        return {
            undo: function () {
                try {
                    spec.entries.forEach(function (pair) {
                        if (pair && typeof pair.key === 'string' && pair.value != null) {
                            localStorage.setItem(pair.key, pair.value);
                        }
                    });
                } catch { /* ignore */ }
                if (typeof toast === 'function') {
                    toast(t('settings.restored'), 'info');
                }
            },
            redo: function () {
                try { localStorage.clear(); } catch { /* ignore */ }
                if (typeof toast === 'function') {
                    toast(t('settings.resetReapplied'), 'info');
                }
            }
        };
    });

    registerActionResolver('recordings-clear', function (spec) {
        if (!spec || !Array.isArray(spec.entries)) return null;
        return {
            undo: function () {
                if (!Array.isArray(recordingsList)) return;
                // Splice back at remembered indices when possible.
                var sorted = spec.entries.slice().sort(function (a, b) {
                    return (a.originalIdx || 0) - (b.originalIdx || 0);
                });
                sorted.forEach(function (item) {
                    if (recordingsList.find(function (r) { return r.id === item.entry.id; })) return;
                    var idx = Math.min(item.originalIdx || recordingsList.length, recordingsList.length);
                    recordingsList.splice(idx, 0, item.entry);
                });
                if (typeof persistRecordings === 'function') persistRecordings();
                // Drop matching trash entries so the recordings aren't double-counted.
                if (Array.isArray(recordingsTrash)) {
                    var ids = {};
                    spec.entries.forEach(function (item) { if (item.entry) ids[item.entry.id] = true; });
                    for (var i = recordingsTrash.length - 1; i >= 0; i--) {
                        var tab = recordingsTrash[i];
                        if (tab && tab.entry && ids[tab.entry.id]) recordingsTrash.splice(i, 1);
                    }
                    if (typeof persistRecordingsTrash === 'function') persistRecordingsTrash();
                }
                if (typeof render === 'function') render();
            }
        };
    });

    // #194 — collection-create undo. Soft-deletes the just-created
    // collection (hand-off to collectionsTrash so the 30-day TTL
    // affordance still applies, matching the manual Delete path).
    // Redo restores from trash. Neither branch records a fresh
    // action: deleteCollection() in prologue doesn't auto-log, and
    // redo splices directly into collectionsList instead of going
    // through createCollection (which would re-record).
    registerActionResolver('collection-create', function (spec) {
        if (!spec || !spec.collectionId) return null;
        return {
            undo: function () {
                // deleteCollection() already moves into collectionsTrash
                // and persists; no logging side-effect (the manual
                // Delete UI is where collection-delete is recorded).
                if (typeof deleteCollection === 'function') {
                    deleteCollection(spec.collectionId);
                }
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (!Array.isArray(collectionsTrash)) return;
                // Walk newest-first so the most recent trash entry for
                // this id wins (the undo we just performed).
                for (var i = 0; i < collectionsTrash.length; i++) {
                    var tab = collectionsTrash[i];
                    if (!tab || !tab.entry || tab.entry.id !== spec.collectionId) continue;
                    if (Array.isArray(collectionsList)
                        && !collectionsList.find(function (c) { return c.id === spec.collectionId; })) {
                        var idx = Math.min(tab.originalIdx || collectionsList.length, collectionsList.length);
                        collectionsList.splice(idx, 0, tab.entry);
                        if (typeof persistCollections === 'function') persistCollections();
                    }
                    collectionsTrash.splice(i, 1);
                    if (typeof persistCollectionsTrash === 'function') persistCollectionsTrash();
                    break;
                }
                if (typeof render === 'function') render();
            }
        };
    });

    registerActionResolver('collections-clear', function (spec) {
        if (!spec || !Array.isArray(spec.entries)) return null;
        return {
            undo: function () {
                if (!Array.isArray(collectionsList)) return;
                var sorted = spec.entries.slice().sort(function (a, b) {
                    return (a.originalIdx || 0) - (b.originalIdx || 0);
                });
                sorted.forEach(function (item) {
                    if (collectionsList.find(function (c) { return c.id === item.entry.id; })) return;
                    var idx = Math.min(item.originalIdx || collectionsList.length, collectionsList.length);
                    collectionsList.splice(idx, 0, item.entry);
                });
                if (typeof persistCollections === 'function') persistCollections();
                if (Array.isArray(collectionsTrash)) {
                    var ids = {};
                    spec.entries.forEach(function (item) { if (item.entry) ids[item.entry.id] = true; });
                    for (var i = collectionsTrash.length - 1; i >= 0; i--) {
                        var tab = collectionsTrash[i];
                        if (tab && tab.entry && ids[tab.entry.id]) collectionsTrash.splice(i, 1);
                    }
                    if (typeof persistCollectionsTrash === 'function') persistCollectionsTrash();
                }
                if (typeof render === 'function') render();
            }
        };
    });

    // flow-create — undo deletes the flow that was just created; redo
    // re-pushes the snapshot back onto flowsList. Counterpart to
    // flow-delete below so both create + delete are reversible across
    // reload (in-session is already covered by the closures wired up
    // in flows.js).
    registerActionResolver('flow-create', function (spec) {
        if (!spec || !spec.flow || !spec.flow.id) return null;
        return {
            undo: function () {
                if (typeof flowsList === 'undefined' || !Array.isArray(flowsList)) return;
                if (typeof deleteFlow === 'function') deleteFlow(spec.flow.id);
                else flowsList = flowsList.filter(function (f) { return f.id !== spec.flow.id; });
                if (typeof persistFlows === 'function') persistFlows();
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (typeof flowsList === 'undefined' || !Array.isArray(flowsList)) return;
                if (flowsList.find(function (f) { return f.id === spec.flow.id; })) return;
                flowsList.push(JSON.parse(JSON.stringify(spec.flow)));
                if (typeof persistFlows === 'function') persistFlows();
                if (typeof render === 'function') render();
            }
        };
    });

    // flow-delete — undo re-pushes the deleted flow onto flowsList;
    // redo deletes it again. Mirrors recording-delete's restore-from-
    // snapshot path (flows don't have a soft-delete trash array; the
    // toast carries the only copy until the entry expires).
    registerActionResolver('flow-delete', function (spec) {
        if (!spec || !spec.flow || !spec.flow.id) return null;
        return {
            undo: function () {
                if (typeof flowsList === 'undefined' || !Array.isArray(flowsList)) return;
                if (flowsList.find(function (f) { return f.id === spec.flow.id; })) return;
                flowsList.push(JSON.parse(JSON.stringify(spec.flow)));
                if (typeof persistFlows === 'function') persistFlows();
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (typeof flowsList === 'undefined' || !Array.isArray(flowsList)) return;
                if (typeof deleteFlow === 'function') deleteFlow(spec.flow.id);
                else flowsList = flowsList.filter(function (f) { return f.id !== spec.flow.id; });
                if (typeof persistFlows === 'function') persistFlows();
                if (typeof render === 'function') render();
            }
        };
    });

    // environment-create — undo removes the env; redo restores via
    // restoreEnvironment (the same helper env-delete's in-session
    // closure uses) so colour + vars + name round-trip exactly.
    registerActionResolver('environment-create', function (spec) {
        if (!spec || !spec.env || !spec.env.id) return null;
        return {
            undo: function () {
                if (typeof deleteEnvironment === 'function') deleteEnvironment(spec.env.id);
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (typeof getEnvironments === 'function'
                    && getEnvironments().find(function (e) { return e.id === spec.env.id; })) return;
                if (typeof restoreEnvironment === 'function') {
                    restoreEnvironment(JSON.parse(JSON.stringify(spec.env)));
                }
                if (typeof render === 'function') render();
            }
        };
    });

    // env-delete — undo re-adds the env via restoreEnvironment; redo
    // removes it again. Counterpart to environment-create above so
    // both directions survive a reload.
    registerActionResolver('env-delete', function (spec) {
        if (!spec || !spec.env || !spec.env.id) return null;
        return {
            undo: function () {
                if (typeof getEnvironments === 'function'
                    && getEnvironments().find(function (e) { return e.id === spec.env.id; })) return;
                if (typeof restoreEnvironment === 'function') {
                    restoreEnvironment(JSON.parse(JSON.stringify(spec.env)));
                }
                if (typeof render === 'function') render();
            },
            redo: function () {
                if (typeof deleteEnvironment === 'function') deleteEnvironment(spec.env.id);
                if (typeof render === 'function') render();
            }
        };
    });

    // mock-create — undo stops the server-side mock host (DELETE
    // /api/mocks/{id}); redo re-POSTs the captured recording so the
    // host comes back. The recording payload is held inline in
    // undoSpec because there's no trash array for mocks (the host
    // lives in the backend, not in workspace localStorage).
    registerActionResolver('mock-create', function (spec) {
        if (!spec || !spec.mockId || !spec.recording) return null;
        return {
            undo: function () {
                if (typeof stopMock === 'function') stopMock(spec.mockId);
            },
            redo: function () {
                if (typeof startMockFromRecording === 'function') {
                    // silent=true so the redo doesn't append a fresh
                    // mock-create entry of its own.
                    startMockFromRecording(JSON.parse(JSON.stringify(spec.recording)), spec.port || 0, true);
                }
            }
        };
    });

    // ---- Workspace Export / Import (A1) ----
    //
    // A workspace is the project folder; export turns it into a
    // portable .bowire.json blob the operator can move between
    // machines or share with a teammate. Import has three modes:
    //   'new'         — create a fresh workspace and load everything
    //                   into its namespace
    //   'merge-into'  — concat arrays / Object.assign maps into the
    //                   target workspace's existing data
    //   'replace'     — wipe target workspace's data and load
    //                   payload's into it
    //
    // Secrets are intentionally NOT exported (session-only, would leak
    // credentials in a shared file). Schemas uploaded server-side
    // (/api/proto/upload) are also out of scope for v1 — they live on
    // the server, not in workspace localStorage.

    function _wsKeyFor(wsId, baseKey) {
        if (!wsId) return baseKey;
        return 'bowire_ws_' + wsId + '_'
            + String(baseKey).replace(/^bowire_/, '');
    }

    // The set of per-workspace keys we round-trip. Add new keys here
    // when new workspace-scoped state lands. Order doesn't matter.
    var _WORKSPACE_DATA_KEYS = [
        'bowire_server_urls',
        // Short-name (alias) per server URL — { [url]: alias }. Lives
        // alongside the URL list so the friendly names the user picked
        // round-trip with the workspace through export / import.
        'bowire_server_url_aliases',
        'bowire_url_meta',
        'bowire_collections',
        'bowire_collections_trash',
        'bowire_recordings',
        'bowire_recordings_trash',
        'bowire_favorites',
        'bowire_benchmarks',
        'bowire_flows',
        // #A — self-contained workspaces. Envs are workspace-owned, so
        // the export must carry them with the workspace; otherwise an
        // import would land an env-less workspace and the operator
        // would have to re-create every staging / prod env by hand.
        'bowire_environments',
        'bowire_active_env',
        // #193 Phase 2 — plugin pins for the .bww schema. Carries the
        // project's required-protocol set (Dictionary<protocolId,
        // semverString>) so a team member opening the workspace gets
        // the "install missing plugins" banner instead of cryptic
        // "no such protocol" errors at first request. Empty / absent
        // means no requirement, current behaviour preserved.
        'bowire_plugin_pins',
        // #299 — External proxy endpoint (string). When set the
        // workbench's Proxy rail talks to this URL instead of the
        // CLI's loopback default; required for embedded hosts that
        // can't run `bowire proxy` in-process. Empty / absent ⇒
        // current behaviour (loopback default in standalone, "no
        // proxy here" empty state in embedded).
        'bowire_proxy_endpoint',
        // #126 — pre/post-script source per method. Lives on the
        // method (so it travels with collections + recordings) and
        // is round-tripped through workspace export so a team
        // member opening the .bww file gets the same dynamic
        // behaviour the author wrote.
        'bowire_method_scripts',
        // #290 — Request-builder history (last N executed Hopp requests).
        // Per-workspace; capped at RB_HISTORY_CAP (50) at write time
        // in request-builder.js. Survives reload + round-trips through .bww
        // so a team member opening the workspace gets the same recent
        // request set the author had at export time. Disk-mode exports
        // ship []; browser-mode exports fill the bucket.
        'bowire_request_builder_history',
        // #95 - Header Library. Named, scoped header sets. Belongs to the
        // workspace (a team's API conventions travel with the project, not
        // with whoever's browser opened it), so it round-trips through .bww
        // as `headerLibrary` alongside collections and environments.
        'bowire_header_library',
        // v2.2 W1 — backfill of every wsKey()'d project-content bucket
        // that was missing from the canonical set. Without these
        // entries the disk-purge cascade leaked orphaned per-workspace
        // localStorage namespaces (hard-delete from Trash spliced the
        // trash array but left the buckets behind). Each entry was
        // verified via `wsKey('<name>')` grep in the JS tree.
        //
        // bowire_history — call history (last N executed methods).
        'bowire_history',
        // bowire_recent_methods — MRU method picker list.
        'bowire_recent_methods',
        // bowire_ad_hoc_requests — the catch-all "freeform request"
        // bucket maintained by the request builder when the operator
        // hasn't filed the request under a collection yet.
        'bowire_ad_hoc_requests',
        // bowire_catalogue_draft — settings.js' catalogue editor
        // keeps its mid-edit draft per workspace so switching
        // workspaces doesn't smear an unsaved draft across them.
        'bowire_catalogue_draft',
        // bowire_url_headers — default headers per server URL
        // ({ [url]: { [name]: value } }). Workspace-scoped because
        // the same URL shows up in different workspaces with
        // different auth conventions.
        'bowire_url_headers',
        // bowire_global_vars — workspace-scoped global variables
        // (the cross-env constants, surfaced in the Environments
        // tab as the "Globals" bucket). NOT the shared multi-
        // workspace store, that's bowire_global_vars_shared and
        // intentionally NOT per-workspace.
        'bowire_global_vars',
        // bowire_enabled_modules — per-workspace module enablement
        // list (which IBowireModuleContribution surfaces are active).
        // Workspace-scoped via wsKey(ENABLED_MODULES_KEY).
        'bowire_enabled_modules',
        // bowire_parallel_defaults_v1 — collections.js parallel-
        // run defaults (concurrency / delay) per workspace.
        'bowire_parallel_defaults_v1',
        // v2.2 T3 — Regression coverage surface. Per-method run-log
        // ring buffer (capped at RUN_HISTORY_CAP, default 500). Carries
        // the workbench's "have I covered this method? when was it
        // last exercised?" answer. Project content (an operator's
        // QA-against-this-target footprint travels with the workspace
        // through .bww export so a colleague opening the file sees
        // the same coverage state at hand-off time).
        'bowire_run_history'
        // bowire_request_tabs intentionally NOT listed here — open
        // tabs are browser session state (which row I happened to be
        // looking at), not project content. Persisted under wsKey()
        // so the strip survives a reload but is NOT round-tripped
        // through workspace export / import. Cleaned up on workspace
        // delete via _WORKSPACE_BROWSER_STATE_KEYS below so the
        // localStorage entry doesn't leak.
    ];

    // Per-workspace keys that survive a reload but are NOT part of
    // the project content. Wiped on workspace delete so deleting a
    // workspace fully reclaims its localStorage footprint; skipped
    // by exportWorkspaceJson so a .bww file carries the project,
    // not the author's accidental UI state.
    var _WORKSPACE_BROWSER_STATE_KEYS = [
        'bowire_request_tabs',
        // #293 — Compose rail open-tab list. Same convention as
        // bowire_request_tabs: browser session state (which builders
        // I happened to have open), not project content. Wiped on
        // workspace delete, NOT round-tripped through .bww export.
        'bowire_compose_tabs',
        // #296 — Recently-closed-tabs trash ring. Browser session
        // history (which tabs I just closed), not project content,
        // so wiped on workspace delete and not round-tripped through
        // .bww export. Same lifecycle as bowire_request_tabs above.
        'bowire_request_tabs_trash',
        // v2.2 W1 — additional per-workspace UI / session flags.
        // None of these are project content (the operator hasn't
        // expressed an intent that should travel with the .bww file),
        // they're transient per-browser preferences that just happen
        // to be workspace-scoped so each workspace remembers them
        // independently. Wiped on workspace delete to close the leak.
        //
        // bowire_favorites_only — #156 favorites-only toggle for
        // the sidebar list view.
        'bowire_favorites_only',
        // bowire_auto_discover_asked — one-shot "we already prompted
        // the operator about auto-discovery" flag so re-opening the
        // workspace doesn't ask twice.
        'bowire_auto_discover_asked',
        // bowire_vars_dollar_snoozed — toast-suppression flag
        // (vars-deprecation.js); per-workspace because the deprecation
        // banner targets workspace content.
        'bowire_vars_dollar_snoozed',
        // #185 — per-workspace Schema Watch interval override
        // (workspace-detail General tab). A per-browser preference,
        // not project content: the .bww travels without it, and the
        // delete cascade reclaims the key.
        'bowire_watch_interval'
    ];
    // Modes that store per-method presets via the presets framework.
    // Each maps to a `bowire_presets_<mode>` key under wsKey().
    var _WORKSPACE_PRESET_MODES = [
        'discover', 'flows', 'benchmarks', 'mocks', 'proxy', 'security'
    ];

    // #282 — Map localStorage bucket keys to the v2 canonical
    // `data` field names. Keeps the on-the-wire schema independent
    // of internal storage naming so renames inside Bowire don't
    // break round-trip. Unmapped keys pass through with their raw
    // bucket name (defensive — better to over-include than drop).
    var _V2_DATA_KEY_MAP = {
        bowire_server_urls:          'urls',
        bowire_url_meta:             'urlMeta',
        bowire_server_url_aliases:   'urlAliases',
        bowire_environments:         'environments',
        bowire_active_env:           'activeEnvironmentId',
        bowire_global_vars:          'globals',
        bowire_collections:          'collections',
        bowire_collections_trash:    'collectionsTrash',
        bowire_recordings:           'recordings',
        bowire_recordings_trash:     'recordingsTrash',
        bowire_favorites:            'favorites',
        bowire_benchmarks:           'benchmarks',
        bowire_flows:                'flows',
        // #126 — per-method script source. Round-trips through
        // .bww as `methodScripts` keyed by `service::method`.
        bowire_method_scripts:       'methodScripts',
        // #290 — Request-builder history (per-workspace). Browser-mode
        // workspaces fill this; disk-mode exporters ship []. Cap
        // enforced at write time inside request-builder.js (RB_HISTORY_CAP).
        bowire_request_builder_history:         'requestBuilderHistory',
        // #95 - named, scoped header sets.
        bowire_header_library:       'headerLibrary'
    };
    // Inverse of _V2_DATA_KEY_MAP — used by importWorkspaceJson to
    // route v2-canonical field names back to the localStorage bucket
    // they originally lived in. Built once at module load.
    var _V2_DATA_REVERSE_KEY_MAP = (function () {
        var inv = {};
        Object.keys(_V2_DATA_KEY_MAP).forEach(function (k) {
            inv[_V2_DATA_KEY_MAP[k]] = k;
        });
        return inv;
    })();

    // Default empty containers per v2 field so freshly-exported
    // workspaces with sparse data still serialise every bucket.
    // Lets downstream readers iterate without defensive null checks.
    var _V2_DATA_DEFAULTS = {
        urls:                [],
        urlMeta:             {},
        urlAliases:          {},
        environments:        [],
        activeEnvironmentId: null,
        globals:             {},
        collections:         [],
        collectionsTrash:    [],
        recordings:          [],
        recordingsTrash:     [],
        favorites:           [],
        benchmarks:          [],
        flows:               [],
        scripts:             [],   // disk-only; browser exports as []
        methodScripts:       {},   // #126 — per-method pre/post-script source
        requestBuilderHistory:      [],   // #290 — recent Request-builder request executions
        presets:             {},
        headerLibrary:       []    // #95 - named, scoped header sets
    };

    function exportWorkspaceJson(wsId) {
        var ws = workspaces.find(function (w) { return w.id === wsId; });
        if (!ws) return null;
        function readJson(key) {
            try {
                var raw = localStorage.getItem(_wsKeyFor(wsId, key));
                return raw ? JSON.parse(raw) : null;
            } catch { return null; }
        }
        // Seed with defaults so every v2 field is always present
        // (even empty), then overlay each populated bucket.
        var data = Object.assign({}, _V2_DATA_DEFAULTS);
        _WORKSPACE_DATA_KEYS.forEach(function (rawKey) {
            // pluginPins is workspace identity, not data — handled
            // separately below.
            if (rawKey === 'bowire_plugin_pins') return;
            var v = readJson(rawKey);
            if (v === null || v === undefined) return;
            var canonical = _V2_DATA_KEY_MAP[rawKey] || rawKey;
            data[canonical] = v;
        });
        // Presets — per-mode arrays consolidated under a single
        // presets object.
        var presets = {};
        _WORKSPACE_PRESET_MODES.forEach(function (mode) {
            var p = readJson('bowire_presets_' + mode);
            if (Array.isArray(p) && p.length > 0) presets[mode] = p;
        });
        data.presets = presets;
        // Plugin pins ride on workspace identity in v2, not data.
        var pluginPins = readJson('bowire_plugin_pins') || null;
        return {
            format: 'bowire-workspace',
            version: 2,
            exportedAt: new Date().toISOString(),
            workspace: {
                id: wsId,
                name: ws.name,
                color: ws.color,
                description: ws.description || '',
                // #212 Phase 0 — workspace-level storage decision.
                // Exported so a recipient sees the same disk-vs-browser
                // posture the source workspace was running with.
                storage: ws.storage || 'disk',
                // Legacy field mirrored on export for pre-#212
                // importers; new importers prefer `storage` and fall
                // back to this if absent.
                recordingStorageMode: ws.recordingStorageMode || 'both',
                pluginPins: pluginPins
            },
            data: data
        };
    }

    /**
     * #681 - the cookie jars live on the server (the workspace's cookies.json),
     * not in localStorage, so the export asks for them. A server that does
     * not answer leaves the export without cookies rather than failing it.
     */
    function _workspaceScopeQuery(wsId) {
        var ws = workspaces.find(function (w) { return w.id === wsId; });
        return '?workspaceId=' + encodeURIComponent(wsId)
            + (ws && ws.storageRoot ? '&storageRoot=' + encodeURIComponent(ws.storageRoot) : '');
    }

    function withCookieJars(payload, wsId) {
        if (!payload || !payload.data) return Promise.resolve(payload);
        return fetch(config.prefix + '/api/auth/cookie-jars' + _workspaceScopeQuery(wsId))
            .then(function (r) { return r.ok ? r.json() : null; })
            .catch(function () { return null; })
            .then(function (jars) {
                if (jars && typeof jars === 'object' && Object.keys(jars).length > 0) payload.data.cookies = jars;
                return payload;
            });
    }

    function downloadWorkspaceExport(wsId) {
        var payload = exportWorkspaceJson(wsId);
        if (!payload) return false;
        withCookieJars(payload, wsId).then(function (withJars) { _saveWorkspaceExport(withJars, wsId); });
        return true;
    }

    function _saveWorkspaceExport(payload, wsId) {
        var ws = workspaces.find(function (w) { return w.id === wsId; });
        var safeName = (ws && ws.name ? ws.name : wsId)
            .replace(/[^a-zA-Z0-9_-]+/g, '-').replace(/^-+|-+$/g, '');
        // Filename = just the workspace name + .bww. The
        // 'bowire-workspace-' prefix was noise — the file's HEADER
        // (carrying type='bowire-workspace' + version) is what the
        // import side validates, not the filename. .bww is the
        // Bowire-workspace canonical extension; importers accept
        // it alongside plain .json.
        var fileName = (safeName || wsId) + '.bww';
        try {
            var blob = new Blob([JSON.stringify(payload, null, 2)],
                { type: 'application/json' });
            var url = URL.createObjectURL(blob);
            var a = document.createElement('a');
            a.href = url; a.download = fileName;
            document.body.appendChild(a);
            a.click();
            document.body.removeChild(a);
            URL.revokeObjectURL(url);
            return true;
        } catch (e) {
            console.error('[workspace-export] failed', e);
            return false;
        }
    }

    // #282 — Detect + migrate legacy .bww shapes to the v2 canonical
    // schema. Two pre-v2 shapes ship in v2.0:
    //   1. UI-v1: { format: 'bowire-workspace', version: 1, workspace, data }
    //   2. CLI-v1: { workspaceFormatVersion: 1, exportedAt, environments,
    //               collections, recordings, scripts, flows }
    // Detection runs before the schema validator so both shapes get
    // rewritten in-memory; the rest of the reader sees v2 only. The
    // shim is retired in v3.0.0 (#283).
    function _migrateLegacyWorkspaceShape(payload) {
        if (!payload || typeof payload !== 'object') return payload;
        // CLI-v1: no format header, but workspaceFormatVersion + at
        // least one per-kind array at the top level.
        if (payload.format !== 'bowire-workspace'
            && typeof payload.workspaceFormatVersion !== 'undefined') {
            var cliData = {
                urls: [],
                urlMeta: {},
                environments: Array.isArray(payload.environments) ? payload.environments : [],
                activeEnvironmentId: null,
                globals: {},
                collections: Array.isArray(payload.collections) ? payload.collections : [],
                recordings: Array.isArray(payload.recordings) ? payload.recordings : [],
                scripts: Array.isArray(payload.scripts) ? payload.scripts : [],
                flows: Array.isArray(payload.flows) ? payload.flows : [],
                presets: {}
            };
            return {
                format: 'bowire-workspace',
                version: 2,
                exportedAt: payload.exportedAt || new Date().toISOString(),
                workspace: {
                    // CLI export carried no workspace identity. Default to
                    // 'Imported' (operator can rename); .id is allocated
                    // by createWorkspace, not preserved.
                    name: 'Imported',
                    color: '#6366f1',
                    description: '',
                    pluginPins: null
                },
                data: cliData,
                _migratedFrom: 'cli-v1'
            };
        }
        // UI-v1: same envelope shape as v2, but data fields use the
        // raw localStorage bucket names (bowire_server_urls,
        // bowire_environments, …). Translate them to v2 canonical
        // names + backfill missing buckets with empty defaults.
        if (payload.format === 'bowire-workspace' && payload.version === 1) {
            var d = payload.data || {};
            var uiData = Object.assign({}, _V2_DATA_DEFAULTS);
            Object.keys(d).forEach(function (rawKey) {
                if (rawKey === 'presets') { uiData.presets = d.presets; return; }
                var canonical = _V2_DATA_KEY_MAP[rawKey] || rawKey;
                uiData[canonical] = d[rawKey];
            });
            // pluginPins lived in data under the raw key in v1 — lift
            // up onto workspace identity for v2.
            var workspace = Object.assign({}, payload.workspace || {});
            if (d.bowire_plugin_pins && !workspace.pluginPins) {
                workspace.pluginPins = d.bowire_plugin_pins;
            }
            return {
                format: 'bowire-workspace',
                version: 2,
                exportedAt: payload.exportedAt || new Date().toISOString(),
                workspace: workspace,
                data: uiData,
                _migratedFrom: 'ui-v1'
            };
        }
        return payload;
    }

    function importWorkspaceJson(payload, opts) {
        opts = opts || {};
        payload = _migrateLegacyWorkspaceShape(payload);
        if (!payload || typeof payload !== 'object'
            || payload.format !== 'bowire-workspace') {
            throw new Error('Not a Bowire workspace file (missing format marker)');
        }
        if (payload.version !== 2) {
            throw new Error('Unsupported workspace format version: ' + payload.version
                + ' (expected 2; legacy 1 shapes are auto-migrated, anything else is rejected)');
        }
        var mode = opts.mode || 'new';
        var wsMeta = payload.workspace || {};
        var data = payload.data || {};

        var targetId;
        if (mode === 'new') {
            var ws = createWorkspace(wsMeta.name || 'Imported',
                safeColor(wsMeta.color, '#6366f1'));
            ws.description = wsMeta.description || '';
            // #212 Phase 0 — prefer the workspace-level storage
            // field; fall back to the legacy recordingStorageMode
            // value if the export came from a pre-#212 workspace.
            if (wsMeta.storage === 'browser-only' || wsMeta.storage === 'disk') {
                ws.storage = wsMeta.storage;
            } else if (wsMeta.recordingStorageMode === 'browser-only') {
                ws.storage = 'browser-only';
            } else {
                ws.storage = 'disk';
            }
            ws.recordingStorageMode = wsMeta.recordingStorageMode || 'both';
            persistWorkspaces();
            targetId = ws.id;
        } else {
            if (!opts.target) throw new Error('merge/replace requires opts.target');
            if (!workspaces.find(function (w) { return w.id === opts.target; })) {
                throw new Error('target workspace not found: ' + opts.target);
            }
            targetId = opts.target;
        }

        var isReplace = (mode === 'replace' || mode === 'new');

        function writeKey(key, value) {
            var k = _wsKeyFor(targetId, key);
            if (isReplace) {
                localStorage.setItem(k, JSON.stringify(value));
                return;
            }
            // Merge: array → concat, object → assign keys (incoming wins),
            // scalar → overwrite.
            var existing = null;
            try {
                var raw = localStorage.getItem(k);
                if (raw) existing = JSON.parse(raw);
            } catch { /* ignore */ }
            if (Array.isArray(value)) {
                var merged = Array.isArray(existing)
                    ? existing.concat(value) : value.slice();
                localStorage.setItem(k, JSON.stringify(merged));
            } else if (value && typeof value === 'object') {
                var assigned = Object.assign({}, existing || {}, value);
                localStorage.setItem(k, JSON.stringify(assigned));
            } else {
                localStorage.setItem(k, JSON.stringify(value));
            }
        }

        // v2 envelope carries canonical-named fields ('urls', 'environments',
        // 'globals'…) under data; legacy reader code keyed off raw
        // localStorage bucket names ('bowire_server_urls' etc.). Map
        // canonical → raw via the reverse of _V2_DATA_KEY_MAP so we
        // write to the correct localStorage bucket.
        Object.keys(data).forEach(function (canonical) {
            if (canonical === 'presets') return; // handled below
            var rawKey = _V2_DATA_REVERSE_KEY_MAP[canonical] || canonical;
            writeKey(rawKey, data[canonical]);
        });
        // Plugin pins live on workspace identity in v2; persist via
        // the pluginPins bucket.
        if (wsMeta.pluginPins && typeof wsMeta.pluginPins === 'object') {
            writeKey('bowire_plugin_pins', wsMeta.pluginPins);
        }
        if (data.presets && typeof data.presets === 'object') {
            Object.keys(data.presets).forEach(function (m) {
                if (Array.isArray(data.presets[m])) {
                    writeKey('bowire_presets_' + m, data.presets[m]);
                }
            });
        }
        // #681 - the cookie jars go back to the server, into the new
        // workspace's cookies.json. Fire and forget: the workspace itself is
        // imported either way.
        if (data.cookies && typeof data.cookies === 'object' && Object.keys(data.cookies).length > 0) {
            fetch(config.prefix + '/api/auth/cookie-jars' + _workspaceScopeQuery(targetId), {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(data.cookies)
            }).catch(function () { /* the rest of the import stands */ });
        }
        return targetId;
    }

    // #124 v2 — module-level slot for the omnibox palette DOM. The
    // topbar's renderTopbar builds the palette every render cycle
    // (with all the up-to-date suggestion bindings); body-render
    // appends it inside a modal overlay when searchSuggestionsOpen
    // is true. Storing the reference here keeps the build in one
    // place without forcing renderTopbar to know about modal
    // mounting.
    let _omniboxPaletteForModal = null;

    // #127 — auto-save tracking. Every persist fn calls markSaved
    // after a successful write so the statusbar can show a small
    // "Saved" pill that fades after 2 s. State {kind, at, target}:
    //  kind = 'idle' | 'saved' | 'failed'
    //  at = timestamp of the last transition (drives the fade)
    //  target = which slot was written ('tabs', 'urls', ...)
    let saveState = { kind: 'idle', at: 0, target: '' };
    let saveStateClearTimer = null;

    // #127 follow-up — dirty-tracker for the manual "Save now" button.
    // Bowire's persist functions run immediately on each mutation, so
    // there are no "unsaved changes" in the v1.9 sense. But Cmd+S /
    // "Save now" exists as a "force-flush every slot at once" path,
    // and the button should grey out when nothing has been autosaved
    // since the last force-flush — otherwise the operator hits Save
    // and gets no visible consequence.
    //
    // hasUnflushedChanges flips true on every markSaved call EXCEPT
    // the ones called from inside flushAllPersists (gated by
    // _flushInProgress so a flush-internal markSaved doesn't
    // re-dirty the state it just cleaned).
    let _hasUnflushedChanges = false;
    let _flushInProgress = false;
    function hasUnflushedChanges() { return _hasUnflushedChanges; }

    // #127 — folder-open capability. Set once at boot from
    // /api/workspace/can-open-folder. Embedded hosts get { available:
    // false } back so the save-pill click is gated off (the host is
    // typically a production server, spawning a desktop process there
    // makes zero sense). Standalone tool: true.
    let canOpenWorkspaceFolder = false;

    // #172 — the .bowire/project.json manifest discovered at boot (or
    // null when the host serves no project). Populated by the /api/project
    // probe in init.js; carries { name, sources, suites, security, rules }
    // so surfaces can name the repo's declared API config. Null → no-op.
    let discoveredProject = null;

    // #154 Phase 1 — in-app help capability. Set once at boot from
    // /api/help/available. true = IBowireHelpProvider is registered
    // (the Kuestenlogik.Bowire.Help package was installed); false =
    // workbench renders Help affordances as disabled with an "install
    // the Help package" tooltip. Phase 3 ships the Help drawer + F1
    // binding that consume this state.
    let helpAvailable = false;

    // #154 Phase 3 — Help drawer state.
    //  helpDrawerOpen    — visibility, mirrored to localStorage
    //  helpTopics        — list of { id, title, categoryId }; lazy-
    //                      loaded on first open
    //  helpTopicsLoaded  — fetch dedup
    //  helpSelectedId    — currently-rendered topic id
    //  helpSelectedTopic — { id, title, markdown, categoryId } or null
    //  helpSearchQuery   — search input text
    //  helpSearchHits    — [{ id, title, excerpt, score }] when query non-empty
    let helpDrawerOpen = false;
    try { helpDrawerOpen = localStorage.getItem('bowire_help_drawer_open') === '1'; }
    catch { /* ignore */ }
    let helpTopics = [];
    let helpTopicsLoaded = false;
    let helpSelectedId = null;
    let helpSelectedTopic = null;
    let helpSearchQuery = '';
    let helpSearchHits = [];
    // #324 — remember the rail the operator was on when they opened
    // Help, so closing Help (or clicking 'Back to Bowire' on the
    // standalone /help/topic/{id} page) returns there. Defaults to
    // 'home' when the operator boots straight into Help via a deep
    // link or a saved rail-mode.
    let helpRailReturnTo = null;

    // #127 — Cmd+S Force-Flush. Calls every top-level persist*()
    // function in sequence so a Cmd+S press writes EVERY known slot,
    // not just whatever's about to autosave. Wraps each call in
    // try/catch so a single broken slot doesn't abort the rest. All
    // persist*() functions live in this IIFE (declared in their own
    // fragment file) and are reachable via function hoisting; the
    // per-fragment try/catch protects the flush from a single broken
    // call breaking the whole sweep.
    function flushAllPersists() {
        var ok = 0, fail = 0;
        function tryRun(label, fn) {
            try { fn(); ok++; }
            catch (e) { console.warn('[bowire] flush ' + label + ' failed', e); fail++; }
        }
        _flushInProgress = true;
        try {
            tryRun('serverUrls',      function () { persistServerUrls(); });
            tryRun('protocolFilter',  function () { persistProtocolFilter(); });
            tryRun('methodTypeFilter',function () { persistMethodTypeFilter(); });
            tryRun('urlFilter',       function () { persistUrlFilter(); });
            tryRun('methodLabelMode', function () { persistMethodLabelMode(); });
            tryRun('headerLibrary',   function () { persistHeaderLibrary(); });
            tryRun('expandedServices',function () { persistExpandedServices(); });
            tryRun('urlHeaders',      function () { persistUrlHeaders(); });
            tryRun('urlMeta',         function () { persistUrlMeta(); });
            tryRun('recordingsTrash', function () { persistRecordingsTrash(); });
            tryRun('collectionsTrash',function () { persistCollectionsTrash(); });
            tryRun('workspaces',      function () { persistWorkspaces(); });
            tryRun('requestTabs',     function () { persistRequestTabs(); });
            tryRun('collections',     function () { persistCollections(); });
            // Optional-package slots: skipped outright when the package
            // isn't part of this build, so a minimal host doesn't log three
            // warnings and show a permanently-erroring save indicator on
            // every flush.
            tryRun('recordings',      function () { if (typeof persistRecordings === 'function') persistRecordings(); });
            tryRun('flows',           function () { if (typeof persistFlows === 'function') persistFlows(); });
            tryRun('benchmarks',      function () { if (typeof persistBenchmarks === 'function') persistBenchmarks(); });
        } finally {
            _flushInProgress = false;
        }
        // Reset dirty tracker — every persist slot just got written.
        _hasUnflushedChanges = false;
        markSaved(fail > 0 ? ('flush (' + ok + ' ok, ' + fail + ' err)') : 'all');  // i18n-exempt: a save-state marker, not shown as prose
        // The markSaved above re-set _hasUnflushedChanges=true because
        // _flushInProgress is now false. Clear it again — the flush
        // itself isn't new dirty state.
        _hasUnflushedChanges = false;
    }

    // ---- #115 App-Version-Marker + Cosmetic-State-Reset ----
    //
    // Pragmatic alternative to the bowire_v2_*-prefix-sweep originally
    // listed in #115. Instead of rewriting every storage key on a
    // major version bump (risky: a per-key migration that loses data
    // is worse than the staleness it tries to prevent), we keep ONE
    // marker that records the major version of the install and reset
    // only the cosmetic UI state when the major changes.
    //
    // Data keys (workspaces, environments, recordings, collections,
    // history, favorites, server-urls, request-tabs, …) carry their
    // own per-key migrations with markers like bowire_envs_shared_
    // migrated_v1. Those don't need a prefix rewrite; they already
    // handle their own schema evolution.
    //
    // Persistent user settings (theme, watch-interval, vars-dollar-
    // snooze) also stay — the user chose those deliberately, a major
    // version bump shouldn't nuke them.
    //
    // What WE reset is pure UI state: which drawer was open, what
    // the split mode was, what rail mode the user was last in,
    // sidebar width, filter chips. Stale values here can point at
    // surfaces that changed shape across the major bump. A reset
    // means the user sees the new shell with new defaults.
    var APP_VERSION_KEY = 'bowire_app_version';
    var COSMETIC_KEYS_RESET_ON_BUMP = [
        'bowire_ai_drawer_open',
        'bowire_security_drawer_open',
        'bowire_split_mode',
        'bowire_rail_mode',
        'bowire_expanded_services',
        'bowire_sidebar_width',
        'bowire_sidebar_view',
        'bowire_protocol_filter',
        'bowire_method_type_filter',
        'bowire_url_filter',
        'bowire_name_filter',
        'bowire_source_mode',
        'bowire_transcoding_mode'
    ];

    function _appMajorVersion() {
        var v = (config && config.version) || '';
        // Match leading MAJOR.MINOR from strings like "2.0.1-rc.3" or
        // "0.9.4" so a patch release doesn't trigger the cosmetic
        // reset — only minor + major bumps do.
        var m = String(v).match(/^(\d+\.\d+)/);
        return m ? m[1] : '';
    }

    function checkAppVersionMarker() {
        var current = _appMajorVersion();
        if (!current) return; // version unknown — don't gamble
        var stored;
        try { stored = localStorage.getItem(APP_VERSION_KEY); }
        catch { return; }
        if (stored === current) return; // happy path: same version

        // First boot (stored===null) doesn't toast — there was no
        // previous install to warn about. Just record the marker.
        if (stored !== null) {
            for (var i = 0; i < COSMETIC_KEYS_RESET_ON_BUMP.length; i++) {
                try { localStorage.removeItem(COSMETIC_KEYS_RESET_ON_BUMP[i]); }
                catch { /* ignore */ }
            }
            // Toast deferred so it lands AFTER the main render — the
            // toast container is appended to document.body by toast()
            // but morphdom replaces #bowire-app on every render, and
            // popping the toast mid-boot can race.
            setTimeout(function () {
                if (typeof toast === 'function') {
                    toast(
                        t('main.upgraded', { from: stored, to: current }),
                        'info',
                        { duration: 8000 }
                    );
                }
            }, 500);
        }
        try { localStorage.setItem(APP_VERSION_KEY, current); }
        catch { /* quota — best-effort */ }
    }

    function markSaved(target) {
        saveState = { kind: 'saved', at: Date.now(), target: target || 'state' };
        // Dirty-tracker — only count autosaves outside a force-flush
        // sweep; the markSaved a flush itself emits at the end is
        // bookkeeping, not new dirty state.
        if (!_flushInProgress) {
            _hasUnflushedChanges = true;
        }
        if (saveStateClearTimer) clearTimeout(saveStateClearTimer);
        saveStateClearTimer = setTimeout(function () {
            saveState = { kind: 'idle', at: 0, target: '' };
            saveStateClearTimer = null;
            try { render(); } catch { /* harmless */ }
        }, 2000);
        try { render(); } catch { /* harmless */ }
    }
    function markSaveFailed(target, error) {
        saveState = { kind: 'failed', at: Date.now(), target: target || 'state', error: error };
        if (saveStateClearTimer) clearTimeout(saveStateClearTimer);
        // Failures linger longer (4 s) so the operator catches them.
        saveStateClearTimer = setTimeout(function () {
            saveState = { kind: 'idle', at: 0, target: '' };
            saveStateClearTimer = null;
            try { render(); } catch { /* harmless */ }
        }, 4000);
        try { render(); } catch { /* harmless */ }
    }
    let activeRequestTab = 'body';
    // Home-page "Recent activity" surface — 'grid' shows the
    // Home list drawer — when set ('favorites' / 'recent'), a right-
    // side overlay drawer pops over Home showing the full list. Used
    // instead of the prior in-place expansion (homeFavView /
    // homeRecentView) which made Home itself scrollable. Null = no
    // drawer; section titles toggle it.
    let homeListDrawer = null;
    // Recording detail-pane Export ▾ popup — when set to a recording
    // id, the export menu for that recording is open. Single slot
    // (opening another recording's menu closes the prior).
    let recordingExportMenuOpenId = null;
    // When the user starts dragging a method-tree row, this holds
    // { service, method }. A side-panel of drop-targets (Collections)
    // pops in on the right while the drag is live; cleared on drop
    // or dragend.
    let methodDragPayload = null;
    // Sub-tab within the Body tab. For GraphQL methods the Body tab
    // composes from three surfaces (Query / Variables form / Selection
    // set picker) — historically all three rendered stacked, which
    // ate vertical space and forced scrolling. The sub-tab strip
    // gates rendering to one surface at a time (#85). Source-of-truth
    // sub-tab wins as the default ("query" for GraphQL).
    let activeBodySubTab = 'query';
    let activeResponseTab = 'response';

    // Active-jobs tracking. Set of "service::method" keys that are
    // currently executing (unary in-flight, streaming, channel open).
    // Used to show a running indicator on methods in the sidebar and
    // favorites — so the user can see at a glance which methods are
    // still in flight even after switching to a different method.
    let activeJobs = new Set();
    function markJobActive(svcName, methodName) {
        activeJobs.add(svcName + '::' + methodName);
    }
    function markJobDone(svcName, methodName) {
        activeJobs.delete(svcName + '::' + methodName);
    }
    function isJobActive(svcName, methodName) {
        return activeJobs.has(svcName + '::' + methodName);
    }
    let sidebarCollapsed = false;
    try { sidebarCollapsed = localStorage.getItem('bowire_sidebar_collapsed') === '1'; }
    catch { /* ignore */ }
    function setSidebarCollapsed(v) {
        sidebarCollapsed = !!v;
        try { localStorage.setItem('bowire_sidebar_collapsed', sidebarCollapsed ? '1' : '0'); }
        catch { /* ignore */ }
    }
    function toggleSidebarCollapsed() {
        // Modes without a sidebar (sidebar.kind === 'none') have
        // nothing to collapse — skip the toggle so Ctrl+B doesn't
        // appear to do nothing.
        if (typeof currentRailSidebarSpec === 'function') {
            var spec = currentRailSidebarSpec();
            if (spec && spec.kind === 'none') return;
        }
        setSidebarCollapsed(!sidebarCollapsed);
        render();
    }
    // ---- Streaming UI state (Wireshark-style: list of messages + detail pane) ----
    let streamSelectedIndex = null;     // null = follow latest; otherwise index into streamMessages
    let streamAutoScroll = true;        // Auto-scroll list + auto-select latest while live
    let streamDetailMaximized = false;  // Hide list, show detail full-height
    let streamListSizePct = 45;         // Splitter position: list pane height as % (10..90)
    let streamFilterQuery = '';         // Substring or key:value filter applied to the visible stream list
    let streamFilterPanelOpen = false;  // Whether the collapsible filter panel above the list is expanded
    let widgetPaneMaximized = false;    // When true, the split-pane widget slot (map, future viewers) fills the viewport
    // Active sub-tab inside the response pane when the widget's layout
    // is `tab` instead of `split-horizontal`. 'json' is the default
    // landing — the JSON tree stays in the slot it has always occupied,
    // and the user opts into the Map (or future viewer) tab via the
    // strip. Persisted in module state so a re-render (invoke, F5,
    // morphdom diff) keeps the operator on whichever tab they last
    // had open; reset to 'json' on method switch via the same path
    // `widgetPaneMaximized` resets.
    let widgetActiveTab = 'json';
    // Phase 3.1 — multi-select selection set for the Streaming-Frames
    // pane. Ctrl/Cmd-click toggles membership, Shift-click extends a
    // range from the last anchor, plain click replaces with a single-
    // member set. Empty set = "no manual selection" (the detail pane
    // still follows `streamSelectedIndex` for the active item).
    //
    // The set holds frame `id` strings minted by api.js/protocols.js
    // (`${service}/${method}#${index}`) so a snapshot is portable across
    // tabs and recordings. Snapshots dispatched on
    // `bowire:frames-selection-changed` carry the full N-member array
    // exactly once per logical change — never one event per delta.
    let streamSelectedIds = new Set();
    let streamSelectionAnchorIdx = null;   // last single-click index for shift-range
    let responseViewMode = 'tree';      // retained for any older code path; new render always uses the collapsible tree
    let showAllHistory = false; // Whether history tab shows all methods or filtered

    // ---- Per-tab request and response state (#695) ----
    //
    // Everything the operator types into a method, and everything that
    // came back, belongs to the tab that shows it. There is no module-
    // level copy: a renderer reads the state of the tab it is drawing, an
    // invocation writes to the state of the tab it started from, and
    // switching tabs changes which state is on screen — nothing is swapped
    // in or out. Two tabs can hold two live responses, or two open
    // streams, at once; that is what the cross-tab pane split (#250)
    // needs, and what the old save/restore around one set of globals could
    // never give it.
    //
    // In-memory only, by design: request bodies carry tokens and other
    // secrets that must not land on disk. A reload restores the tab strip
    // (persistRequestTabs) with a fresh state per tab.
    function newTabState(method) {
        var input = method ? method.inputType : undefined;
        return {
            // request
            formValues: {},                       // { dottedFieldKey: value }
            requestMessages: [input !== undefined ? generateDefaultJson(input, 0) : ''],
            requestInputMode: (input !== undefined && hasDeepNesting(input, 0)) ? 'json' : 'form',
            // response
            isExecuting: false,
            sseSource: null,                      // server-streaming EventSource while live
            responseData: null,
            responseError: null,
            streamMessages: [],
            statusInfo: null,
            // channel (duplex / client streaming)
            duplexConnected: false,
            duplexChannel: null,      // the open channel (bowireOpenChannel)
            sentCount: 0,
            receivedCount: 0,
            channelError: null,
            // Client->server messages with their send-timestamp offset (ms
            // since channelStartMs); mock replay paces the session with it.
            sentMessages: [],
            channelStartMs: 0
        };
    }
    // Where reads and writes go when no tab is active: the landing page,
    // a freeform request before Compose adopted it. Replaced whenever the
    // last tab closes so nothing leaks into the next one opened.
    let detachedTabState = newTabState();
    function tabState(tab) {
        if (!tab) return detachedTabState;
        if (!tab.state) tab.state = newTabState(tab.method);
        return tab.state;
    }
    function activeTab() {
        if (activeTabId === null) return null;
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === activeTabId) return requestTabs[i];
        }
        return null;
    }
    function activeState() { return tabState(activeTab()); }
    function methodStateKey(svcName, methodName) {
        return svcName + '::' + methodName;
    }
    /// Whether a tab has something in flight that would be lost if the
    /// tab were reused for another method: an open channel, a running
    /// stream, a unary call still waiting.
    function tabHasLiveWork(tab) {
        var s = tab && tab.state;
        return !!(s && (s.isExecuting || s.sseSource || s.duplexConnected || s.duplexChannel));
    }
    /// Close whatever a tab's state keeps open. The tab is the stream's
    /// home; when the tab goes, or is given to another method, there is
    /// nowhere left to show what the stream sends.
    function releaseTabState(tab) {
        var s = tab && tab.state;
        if (!s) return;
        if (s.sseSource) { try { s.sseSource.close(); } catch { /* ignore */ } s.sseSource = null; }
        if (s.duplexChannel) { try { s.duplexChannel.abort(); } catch { /* ignore */ } s.duplexChannel = null; }
        s.duplexConnected = false;
        s.isExecuting = false;
        // #1131 — the registry holds one entry per method. Another tab of
        // the same method may be the one running it; leave its stream be.
        if (tab.serviceKey && tab.methodKey && !otherTabRuns(tab)) {
            markJobDone(tab.serviceKey, tab.methodKey);
            unregisterSubscription(tab.serviceKey, tab.methodKey);
        }
    }
    /// Whether a tab other than `tab` on the same method has something live.
    function otherTabRuns(tab) {
        for (var i = 0; i < requestTabs.length; i++) {
            var other = requestTabs[i];
            if (other !== tab && other.serviceKey === tab.serviceKey && other.methodKey === tab.methodKey
                && tabHasLiveWork(other)) return true;
        }
        return false;
    }
    /// The view-level knobs that belong to "what is on screen" rather
    /// than to a tab: stream selection, maximised panes, validation
    /// marks, the diff view. Reset whenever another tab comes to the
    /// front, as they always were.
    function resetTabViewState() {
        streamSelectedIndex = null;
        streamSelectedIds = new Set();
        streamSelectionAnchorIdx = null;
        streamAutoScroll = true;
        streamDetailMaximized = false;
        widgetPaneMaximized = false;
        widgetActiveTab = 'json';
        formValidationErrors = {};
        diffViewOpen = false;
        diffSnapshotA = null;
        diffSnapshotB = null;
        showAllHistory = false;
    }

    // ---- Per-method Scripts (pre-request / post-response) ----
    // #1059 — the workspace's scripts.json is the source of truth (served by
    // /api/scripts), so `bowire call` and the MCP tool bowire.invoke run a
    // method with the scripts written here. localStorage stays the cache the
    // page reads synchronously and the copy that holds while offline.
    const METHOD_SCRIPTS_KEY = 'bowire_method_scripts';

    function loadAllMethodScripts() {
        try { return JSON.parse(localStorage.getItem(wsKey(METHOD_SCRIPTS_KEY)) || '{}'); }
        catch { return {}; }
    }

    function _methodScriptsWsQuery() {
        var wsId = (typeof activeWorkspaceId === 'string' && activeWorkspaceId) ? activeWorkspaceId : '';
        if (!wsId) return '';
        var ws = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
        return '?workspaceId=' + encodeURIComponent(wsId)
            + (ws && ws.storageRoot ? '&storageRoot=' + encodeURIComponent(ws.storageRoot) : '');
    }

    var _methodScriptsSyncTimer = null;
    function scheduleMethodScriptsDiskSync() {
        if (_methodScriptsSyncTimer) clearTimeout(_methodScriptsSyncTimer);
        _methodScriptsSyncTimer = setTimeout(function () {
            _methodScriptsSyncTimer = null;
            try {
                fetch(config.prefix + '/api/scripts' + _methodScriptsWsQuery(), {
                    method: 'PUT',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ scripts: loadAllMethodScripts() })
                }).catch(function () { /* offline — the browser copy still holds */ });
            } catch { /* fetch threw synchronously */ }
        }, 400);
    }

    function saveAllMethodScripts(map) {
        try { localStorage.setItem(wsKey(METHOD_SCRIPTS_KEY), JSON.stringify(map)); } catch {}
        scheduleMethodScriptsDiskSync();
    }

    // At boot: the file wins when it holds scripts; otherwise the scripts the
    // browser held before #1059 are lifted into it, once.
    function loadMethodScriptsFromDisk() {
        return fetch(config.prefix + '/api/scripts' + _methodScriptsWsQuery())
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                var fromDisk = data && data.scripts && typeof data.scripts === 'object' ? data.scripts : null;
                var local = loadAllMethodScripts();
                if (fromDisk && (Object.keys(fromDisk).length > 0 || Object.keys(local).length === 0)) {
                    try { localStorage.setItem(wsKey(METHOD_SCRIPTS_KEY), JSON.stringify(fromDisk)); } catch {}
                } else if (Object.keys(local).length > 0) {
                    scheduleMethodScriptsDiskSync();
                }
            })
            .catch(function () { /* the browser copy stays */ });
    }

    function getMethodScripts(svcName, methodName) {
        var key = methodStateKey(svcName, methodName);
        var all = loadAllMethodScripts();
        var entry = all[key];
        return {
            preScript: (entry && entry.preScript) || '',
            postScript: (entry && entry.postScript) || ''
        };
    }

    function setMethodScript(svcName, methodName, field, value) {
        var key = methodStateKey(svcName, methodName);
        var all = loadAllMethodScripts();
        if (!all[key]) all[key] = { preScript: '', postScript: '' };
        all[key][field] = value || '';
        saveAllMethodScripts(all);
    }

    // Recently-used methods (MRU). Drives the empty-query state of the
    // command palette so users get a quick re-jump back to the methods
    // they touched last. Stored as { service, method } pairs in newest-
    // first order; capped at MAX_RECENT_METHODS. Persisted because the
    // identifiers themselves are not sensitive — unlike the per-method
    // request bodies on the tab state (#695).
    const RECENT_METHODS_KEY = 'bowire_recent_methods';
    const MAX_RECENT_METHODS = 10;
    function getRecentMethods() {
        try {
            var raw = localStorage.getItem(wsKey(RECENT_METHODS_KEY));
            if (!raw) return [];
            var arr = JSON.parse(raw);
            return Array.isArray(arr) ? arr : [];
        } catch { return []; }
    }
    function addRecentMethod(svcName, methodName) {
        if (!svcName || !methodName) return;
        var list = getRecentMethods();
        // De-dupe: if this exact pair is already in the list, drop the
        // old entry so the freshly-touched copy lands at the top — with
        // a fresh timestamp.
        list = list.filter(function (r) {
            return !(r.service === svcName && r.method === methodName);
        });
        var ts;
        try { ts = Date.now(); } catch { ts = 0; }
        list.unshift({ service: svcName, method: methodName, ts: ts });
        if (list.length > MAX_RECENT_METHODS) list.length = MAX_RECENT_METHODS;
        try { localStorage.setItem(wsKey(RECENT_METHODS_KEY), JSON.stringify(list)); } catch {}
    }

    // ---- Channel State (Duplex / Client Streaming) ----
    // Lives on the tab (newTabState): duplexConnected, duplexChannel,
    // sentCount, receivedCount, channelError,
    // sentMessages, channelStartMs. The subscription registry below is
    // the cross-tab index of what is open.
    function channelStoreKey(svcName, methodName) {
        return svcName + '::' + methodName;
    }

    // ---- Active Subscription Registry ----
    // Single source of truth for "what streams are open right now",
    // keyed by service::method. The sources themselves live on the tab
    // state that opened them (#695); this is the cross-tab index the
    // statusbar pill and the per-pane state badge read, spanning both
    // the server-streaming and the channel families. Entries:
    //   { kind, service, method, sseSource, startedAt, lastFrameAt,
    //     receivedCount, sentCount, connected, channelError }
    var subscriptionRegistry = {};
    // Per-pill change listeners — keeps the statusbar pill in sync
    // without a full render() per frame. The streaming pane state
    // badge listens separately via a direct DOM update.
    var subscriptionListeners = [];
    function notifySubscriptionsChanged() {
        for (var i = 0; i < subscriptionListeners.length; i++) {
            try { subscriptionListeners[i](); } catch (e) { /* swallow */ }
        }
    }
    function onSubscriptionsChanged(cb) {
        if (typeof cb === 'function') subscriptionListeners.push(cb);
    }
    function registerSubscription(svcName, methodName, kind, sseSource) {
        if (!svcName || !methodName) return;
        var key = channelStoreKey(svcName, methodName);
        var now = Date.now();
        subscriptionRegistry[key] = {
            kind: kind || 'server',
            service: svcName,
            method: methodName,
            sseSource: sseSource || null,
            startedAt: now,
            lastFrameAt: now,
            receivedCount: 0,
            sentCount: 0,
            connected: true,
            channelError: null
        };
        notifySubscriptionsChanged();
    }
    function markSubscriptionFrame(svcName, methodName, direction) {
        if (!svcName || !methodName) return;
        var entry = subscriptionRegistry[channelStoreKey(svcName, methodName)];
        if (!entry) return;
        entry.lastFrameAt = Date.now();
        if (direction === 'sent') entry.sentCount++;
        else entry.receivedCount++;
        notifySubscriptionsChanged();
    }
    function markSubscriptionError(svcName, methodName, message) {
        if (!svcName || !methodName) return;
        var entry = subscriptionRegistry[channelStoreKey(svcName, methodName)];
        if (!entry) return;
        entry.channelError = message || 'Error';
        entry.connected = false;
        notifySubscriptionsChanged();
    }
    function markSubscriptionClosed(svcName, methodName) {
        if (!svcName || !methodName) return;
        var entry = subscriptionRegistry[channelStoreKey(svcName, methodName)];
        if (!entry) return;
        entry.connected = false;
        notifySubscriptionsChanged();
    }
    function unregisterSubscription(svcName, methodName) {
        if (!svcName || !methodName) return;
        var key = channelStoreKey(svcName, methodName);
        var entry = subscriptionRegistry[key];
        if (entry && entry.sseSource) {
            try { entry.sseSource.close(); } catch {}
        }
        delete subscriptionRegistry[key];
        notifySubscriptionsChanged();
    }
    function findSubscription(svcName, methodName) {
        if (!svcName || !methodName) return null;
        return subscriptionRegistry[channelStoreKey(svcName, methodName)] || null;
    }
    function getActiveSubscriptions() {
        var out = [];
        for (var k in subscriptionRegistry) {
            if (Object.prototype.hasOwnProperty.call(subscriptionRegistry, k)) {
                out.push(subscriptionRegistry[k]);
            }
        }
        return out;
    }
    // Idle is a visual hint only — does not close the stream. Tunable
    // for tests; the canonical value matches the operator's spec.
    var SUBSCRIPTION_IDLE_MS = 5000;
    function subscriptionState(entry) {
        if (!entry) return 'closed';
        if (entry.channelError) return 'error';
        if (!entry.connected) return 'closed';
        if (entry.receivedCount === 0) return 'subscribed';
        if ((Date.now() - entry.lastFrameAt) > SUBSCRIPTION_IDLE_MS) return 'idle';
        return 'receiving';
    }
    // Tick once per second so the per-row age + idle state on the
    // pill / dropdown stays fresh. The interval is cheap (no DOM
    // when nothing's subscribed) and only triggers listeners that
    // already debounce their own updates.
    var _subscriptionTicker = null;
    function ensureSubscriptionTicker() {
        if (_subscriptionTicker) return;
        _subscriptionTicker = setInterval(function () {
            // Skip the notify when there are no active subs — saves
            // the listener walk on every idle tick.
            for (var _ in subscriptionRegistry) {
                notifySubscriptionsChanged();
                return;
            }
        }, 1000);
    }

    // ---- GraphQL State ----
    // Per-method query overrides — when the user edits the auto-generated
    // operation in the Query pane, we keep that override here keyed by
    // 'service::method'. handleExecute / channelSend wrap the user's
    // variables together with this override into the standard
    // { query, variables } payload before sending to the server.
    let graphqlQueryOverrides = {};

    // ---- WebSocket State ----
    // Per-method outgoing frame type — 'text' or 'binary'. Persisted in
    // memory only (no localStorage). channelSend wraps the editor value
    // into { type, text/base64 } based on this.
    let websocketFrameType = 'text';
    // When the user picked a binary file via the upload button, we keep its
    // base64 payload here so the next channelSend uses it instead of the
    // editor content.
    let websocketPendingBinary = null;

    // ---- History Search State ----
    // Free-text search over service / method / body / status, applied on
    // top of the existing showAllHistory toggle. Status filter buckets the
    // entries into "all" / "ok" / "error" so the user can scan failures
    // without scrolling. Both live in memory only — refreshing the page
    // resets them, but the underlying history records are still on disk.
    let historySearchQuery = '';
    let historyStatusFilter = 'all'; // 'all' | 'ok' | 'error'

    // ---- Code Export State ----
    // Per-method preference for the export language. The set of available
    // languages depends on the protocol — see codeExportTargetsFor in code-export.js.
    let codeExportLang = null;

    // #538 — the two knobs the "Bowire CLI" export adds to the Code tab.
    // They live here rather than in cli-export.js because let/const do NOT
    // hoist across the concatenated fragments: prologue.js is first, so
    // every later fragment can read them, whereas a `let` in cli-export.js
    // would be a temporal-dead-zone ReferenceError for anything that ran
    // earlier.
    //
    // cliExportShell stays null until an operator picks one; the generator
    // resolves null → 'powershell' on a Windows client, 'posix' elsewhere.
    // Resolving lazily rather than seeding here keeps the render path free
    // of writes, and keeps navigator out of the fragment-sandbox tests.
    let cliExportShell = null;              // null | 'posix' | 'powershell'
    let cliExportKeepVars = false;          // emit --var pairs instead of baking values in
    // #673 — .http keeps {{refs}} by default: http-client.env.json resolves them.
    let httpExportKeepVars = true;

    // ---- Form Validation State ----
    // Per-field validation errors keyed by the same dotted formValues key
    // ('user.address.zip', 'tags.0', etc.). Populated by handleExecute on
    // submit, cleared per-field as the user edits, fully cleared when the
    // selected method changes.
    let formValidationErrors = {};

    // ---- Request Tabs State ----
    // Multiple request methods can be open simultaneously. Each tab
    // represents an open method with its own service/method reference.
    // The active tab drives selectedService/selectedMethod. When the
    // user clicks a sidebar method, openTab() either focuses an
    // existing tab or creates a new one.
    let requestTabs = [];   // [{ id, serviceKey, methodKey, service, method, paneId, state }]
    let activeTabId = null;

    // ---- Panes (#250) ----
    // The main area holds up to three panes in one row. Each pane has
    // its own tab strip and its own active tab; a tab belongs to exactly
    // one pane (`tab.paneId`), and `requestTabs` stays the single ordered
    // registry — a pane's strip is the registry filtered by pane, in
    // registry order. `activeTabId`, `selectedMethod` and
    // `selectedService` keep meaning "the tab in front": with several
    // panes that is the active tab of the FOCUSED pane, which is where a
    // sidebar click lands, what Ctrl+Enter runs, and what the action bar
    // of the other panes is not.
    //
    // A flat row, never a tree (Phase 2, decided 2026-09-28). All panes
    // sit side by side or all are stacked — `paneOrientation` is one
    // value for the whole row, switched on its own. Nesting (split one
    // pane down, keep its neighbour beside it) is the layout algebra this
    // still leaves out: a tree of rows and columns, a divider per node,
    // drop targets on every edge of every leaf. Three covers comparing
    // two endpoints while watching a third stream, which is what people
    // split for.
    let requestPanes = [{ id: 'pane_1', activeTab: null, width: 50 }];
    let focusedPaneId = 'pane_1';
    // 'row' = side by side, 'column' = stacked. Meaningless with one pane,
    // and reset to 'row' when the row folds back to one, so the gesture
    // that opens the next split decides it afresh.
    let paneOrientation = 'row';
    var PANE_MAX = 3;
    var PANE_MIN_WIDTH_PCT = 20;

    function paneById(id) {
        for (var i = 0; i < requestPanes.length; i++) {
            if (requestPanes[i].id === id) return requestPanes[i];
        }
        return null;
    }
    function focusedPane() {
        return paneById(focusedPaneId) || requestPanes[0];
    }
    /// The tabs of a pane, in strip order.
    function paneTabs(pane) {
        var out = [];
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].paneId === pane.id) out.push(requestTabs[i]);
        }
        return out;
    }
    function paneActiveTab(pane) {
        if (!pane || !pane.activeTab) return null;
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === pane.activeTab && requestTabs[i].paneId === pane.id) return requestTabs[i];
        }
        return null;
    }
    function tabById(id) {
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === id) return requestTabs[i];
        }
        return null;
    }
    /// The pane after `pane` in the row, or the one before it when it is
    /// the last. With two panes that is simply "the other one"; with three
    /// it is the one a tab moving on, or a pane folding away, hands over to.
    function neighbourPane(pane) {
        var i = requestPanes.indexOf(pane);
        if (i < 0) return null;
        return requestPanes[i + 1] || requestPanes[i - 1] || null;
    }
    /// Size every pane evenly — a fresh split, a pane gone, a pane added.
    function evenPaneSizes() {
        requestPanes.forEach(function (p) { p.width = 100 / requestPanes.length; });
    }
    function nextPaneId() {
        var n = 0;
        for (var i = 0; i < requestPanes.length; i++) {
            var m = /^pane_(\d+)$/.exec(requestPanes[i].id);
            if (m && +m[1] > n) n = +m[1];
        }
        return 'pane_' + (n + 1);
    }
    /// Make `pane` the focused pane and `tabId` (or its current active
    /// tab) the tab in front. Every path that changes what is in front
    /// funnels through here so `activeTabId` / `selectedMethod` /
    /// `selectedService` cannot drift from the pane model.
    function focusPaneTab(pane, tabId) {
        if (!pane) return;
        var tab = tabId ? tabById(tabId) : paneActiveTab(pane);
        if (tab && tab.paneId !== pane.id) tab = null;
        if (!tab) tab = paneTabs(pane)[0] || null;
        pane.activeTab = tab ? tab.id : null;
        focusedPaneId = pane.id;
        activeTabId = tab ? tab.id : null;
        selectedMethod = tab ? tab.method : null;
        selectedService = tab ? tab.service : null;
    }
    function focusPane(paneId) {
        var pane = paneById(paneId);
        if (!pane || pane.id === focusedPaneId) return;
        focusPaneTab(pane, null);
        freeformRequest = paneActiveTab(pane) ? (paneActiveTab(pane).freeform || null) : null;
        resetTabViewState();
        persistRequestTabs();
        render();
    }
    /// Move a tab into another pane (at the end of its strip). The pane
    /// it leaves picks a neighbour as its active tab, or collapses when
    /// that was its last tab and it is not the only pane.
    function moveTabToPane(tabId, targetPaneId, opts) {
        opts = opts || {};
        var tab = tabById(tabId);
        var target = paneById(targetPaneId);
        if (!tab || !target || tab.paneId === target.id) return false;
        var source = paneById(tab.paneId);
        var sourceTabs = source ? paneTabs(source) : [];
        var idxInSource = sourceTabs.indexOf(tab);
        tab.paneId = target.id;
        if (source && source.activeTab === tab.id) {
            var remaining = paneTabs(source);
            var neighbour = remaining[Math.min(idxInSource, remaining.length - 1)] || null;
            source.activeTab = neighbour ? neighbour.id : null;
        }
        if (source && paneTabs(source).length === 0 && requestPanes.length > 1) {
            removePane(source);
        }
        if (opts.activate !== false) {
            focusPaneTab(target, tab.id);
        } else if (!target.activeTab) {
            target.activeTab = tab.id;
        }
        persistRequestTabs();
        return true;
    }
    /// Whether splitting this tab would open a pane — as opposed to
    /// moving it on. The labels and the disabled state read this so the
    /// control says what it will do.
    function canSplitTab(tabId) {
        var tab = tabById(tabId);
        var source = tab ? paneById(tab.paneId) : null;
        // A lone tab has nothing to split away from: its pane would fold
        // in the same gesture and the operator would be back where they
        // started, one animation later.
        return !!source && requestPanes.length < PANE_MAX && paneTabs(source).length > 1;
    }

    /// Split a tab into a new pane beside its own, or — when that cannot
    /// open one — move it on to the neighbouring pane.
    ///
    /// `axis` is 'row' (split right) or 'column' (split down), and only
    /// counts while there is one pane: from two on, the row has an
    /// orientation, and splitting adds to it. Turning the whole row is its
    /// own control (`setPaneOrientation`) rather than a side effect of a
    /// menu item that says "split".
    ///
    /// The move-on half is what keeps Ctrl+\ cycling a tab across the
    /// panes: pressed on a lone tab it carries it to the neighbour, and a
    /// pane left empty folds.
    function splitTab(tabId, axis) {
        var tab = tabById(tabId);
        if (!tab) return;
        var source = paneById(tab.paneId);
        if (!source) return;
        if (canSplitTab(tabId)) {
            if (requestPanes.length === 1) paneOrientation = axis === 'column' ? 'column' : 'row';
            var fresh = { id: nextPaneId(), activeTab: null, width: 50 };
            requestPanes.splice(requestPanes.indexOf(source) + 1, 0, fresh);
            evenPaneSizes();
            moveTabToPane(tab.id, fresh.id);
        } else {
            var target = neighbourPane(source);
            if (!target) return;
            moveTabToPane(tab.id, target.id);
        }
        resetTabViewState();
        render();
    }
    /// The pane actions in a tab's context menu.
    ///
    /// With one pane both directions are on offer, because that choice is
    /// what sets the row's orientation. From two panes on, only the split
    /// along the row is — the other direction would mean turning every pane,
    /// and that is the orientation button's job, not a menu item's. Moving
    /// is offered per destination: with three panes "the other pane" is two
    /// panes, and naming them is shorter than explaining which one.
    function paneMenuEntries(tabId) {
        var tab = tabById(tabId);
        if (!tab) return [];
        var entries = [];
        var splittable = canSplitTab(tabId);
        var single = requestPanes.length === 1;
        if (single || paneOrientation === 'row') {
            entries.push({
                label: t('main.tabs.splitRight'), icon: 'columns',
                disabled: !splittable,
                onClick: function () { splitTab(tabId, 'row'); }
            });
        }
        if (single || paneOrientation === 'column') {
            entries.push({
                label: t('main.tabs.splitDown'), icon: 'rows',
                disabled: !splittable,
                onClick: function () { splitTab(tabId, 'column'); }
            });
        }
        requestPanes.forEach(function (p, i) {
            if (p.id === tab.paneId) return;
            entries.push({
                label: t('main.tabs.moveToPane', { n: i + 1 }),
                onClick: function () {
                    if (moveTabToPane(tabId, p.id)) { resetTabViewState(); render(); }
                }
            });
        });
        return entries;
    }

    /// Kept for the callers that only ever meant "along the row".
    function splitTabRight(tabId) { splitTab(tabId, 'row'); }

    /// Stack the panes, or put them side by side again. The sizes carry
    /// over: they are shares of the row, whichever way it runs.
    function setPaneOrientation(orientation) {
        var next = orientation === 'column' ? 'column' : 'row';
        if (next === paneOrientation || requestPanes.length < 2) return;
        paneOrientation = next;
        persistRequestTabs();
        render();
    }
    // #250 — the tab in flight, or null. `dataTransfer` is readable only on
    // drop, never during dragover, so the zone the pointer is over cannot be
    // decided from the event alone; the highlight needs its own handle on
    // what is being dragged.
    let draggingTabId = null;

    /// Where a tab dropped on a pane lands.
    ///
    /// `zone` is read off the pointer's position in the pane: the outer
    /// quarters mean "open a pane on that side and put it there", the middle
    /// means "into this pane's strip". Two panes is the maximum (see the note
    /// on `requestPanes`), so once both exist every drop is a move — there is
    /// no third place to open, and refusing the drop would leave the operator
    /// holding a tab with nowhere to put it.
    function dropTabOnPane(tabId, targetPaneId, zone) {
        var tab = tabById(tabId);
        var target = paneById(targetPaneId);
        if (!tab || !target) return false;

        var axis = (zone === 'left' || zone === 'right') ? 'row'
            : (zone === 'top' || zone === 'bottom') ? 'column' : null;
        // An edge only opens a pane while there is room, and — from two
        // panes on — only along the row's orientation. paneDropZone never
        // offers the others, so this is the same rule twice, kept here so
        // a drop the hint did not advertise cannot open a pane anyway.
        var wantsNewPane = axis !== null
            && requestPanes.length < PANE_MAX
            && (requestPanes.length === 1 || axis === paneOrientation);
        if (!wantsNewPane) {
            if (tab.paneId === target.id) return false;
            var moved = moveTabToPane(tabId, target.id);
            if (moved) { resetTabViewState(); render(); }
            return moved;
        }

        // A lone tab dropped on its own pane's edge has nothing to split
        // away from. Dropped on ANOTHER pane's edge it is a move to a new
        // place in the row — its old pane folds, and that is the point.
        var source = paneById(tab.paneId);
        if (source === target && paneTabs(source).length < 2) return false;

        if (requestPanes.length === 1) paneOrientation = axis;
        var fresh = { id: nextPaneId(), activeTab: null, width: 50 };
        var before = zone === 'left' || zone === 'top';
        var at = requestPanes.indexOf(target);
        requestPanes.splice(before ? at : at + 1, 0, fresh);
        evenPaneSizes();
        moveTabToPane(tabId, fresh.id);
        resetTabViewState();
        render();
        return true;
    }

    /// The drop zone a pointer is in, for a pane occupying `rect`.
    ///
    /// Only zones that will actually do something are returned, because
    /// the zone is also the hint on screen and a hint that promises a split
    /// the drop will not make is a lie (it did, before Phase 2: with two
    /// panes the band still showed while the drop only moved the tab).
    ///   - one pane:  all four edges — this is how a row or a stack begins;
    ///   - more:      the two edges along the row's orientation;
    ///   - full row:  no edges at all, everything is "into this pane".
    /// The outer quarters are the edges; a narrow pane would otherwise be
    /// all edge and never offer the middle. In a corner the nearer edge
    /// wins.
    ///
    /// Pure on purpose — the pane count and orientation come in as
    /// arguments, so the rule can be tested without a workbench.
    function paneDropZone(rect, clientX, clientY, paneCount, orientation) {
        if (!rect || !rect.width || !rect.height) return 'center';
        if (paneCount >= PANE_MAX) return 'center';
        var fx = (clientX - rect.left) / rect.width;
        var fy = (clientY - rect.top) / rect.height;
        var candidates = [];
        var horizontal = paneCount <= 1 || orientation !== 'column';
        var vertical = paneCount <= 1 || orientation === 'column';
        if (horizontal && fx < 0.25) candidates.push(['left', fx]);
        if (horizontal && fx > 0.75) candidates.push(['right', 1 - fx]);
        if (vertical && fy < 0.25) candidates.push(['top', fy]);
        if (vertical && fy > 0.75) candidates.push(['bottom', 1 - fy]);
        if (candidates.length === 0) return 'center';
        candidates.sort(function (a, b) { return a[1] - b[1]; });
        return candidates[0][0];
    }

    /// The tab id off a drop, whichever channel carried it.
    ///
    /// The dataTransfer is the honest source — it is what the browser hands
    /// over on drop, and the only one that survives a drag begun elsewhere.
    /// `draggingTabId` is the fallback for a browser that returns an empty
    /// payload, which some do when the drag never left the page.
    function draggedTabId(e) {
        var id = '';
        try { id = e.dataTransfer.getData('text/x-bowire-tab') || ''; }
        catch { /* some browsers throw when read outside a real drop */ }
        if (!id) {
            try { id = e.dataTransfer.getData('text/plain') || ''; } catch { /* same */ }
        }
        return tabById(id) ? id : (draggingTabId || null);
    }

    /// Take every drop hint off the page.
    ///
    /// dragleave does not fire reliably when a drag ends over a child node or
    /// is cancelled with Escape, so the hints are also swept on dragend —
    /// otherwise a pane keeps a highlight for a drop that never happened.
    function clearPaneDropHints() {
        var marked = document.querySelectorAll(
            '.bowire-request-tabs.drop-target, [data-drop-zone]');
        for (var i = 0; i < marked.length; i++) {
            marked[i].classList.remove('drop-target');
            marked[i].removeAttribute('data-drop-zone');
        }
    }

    /// The two pane-surface drag handlers, shared by the one-pane and
    /// two-pane shapes so the gesture cannot drift between them.
    function _paneDragOver(e, pane) {
        if (!draggingTabId) return;
        var dragged = tabById(draggingTabId);
        if (!dragged) return;
        var zone = paneDropZone(e.currentTarget.getBoundingClientRect(),
            e.clientX, e.clientY, requestPanes.length, paneOrientation);
        // Dropping a tab back into the middle of its own pane is a no-op, and
        // an accepted drop that does nothing reads as a bug. The edges are
        // still live there: that is how a second pane is opened.
        if (zone === 'center' && dragged.paneId === pane.id) {
            e.currentTarget.removeAttribute('data-drop-zone');
            return;
        }
        e.preventDefault();
        e.dataTransfer.dropEffect = 'move';
        e.currentTarget.setAttribute('data-drop-zone', zone);
    }

    function _paneDrop(e, pane) {
        e.preventDefault();
        var zone = paneDropZone(e.currentTarget.getBoundingClientRect(),
            e.clientX, e.clientY, requestPanes.length, paneOrientation);
        e.currentTarget.removeAttribute('data-drop-zone');
        var id = draggedTabId(e);
        if (id) dropTabOnPane(id, pane.id, zone);
    }

    function removePane(pane) {
        var idx = requestPanes.indexOf(pane);
        if (idx < 0 || requestPanes.length < 2) return;
        requestPanes.splice(idx, 1);
        // The survivors share the room evenly; a fresh split starts even.
        evenPaneSizes();
        if (requestPanes.length === 1) paneOrientation = 'row';
        if (focusedPaneId === pane.id) focusedPaneId = requestPanes[Math.min(idx, requestPanes.length - 1)].id;
    }
    /// The tab whose state object is `S`, if any — the way a stream
    /// callback or a DOM helper that only holds a state finds its pane.
    function tabForState(S) {
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].state === S) return requestTabs[i];
        }
        return null;
    }
    function paneForState(S) {
        var tab = tabForState(S);
        return tab ? paneById(tab.paneId) : null;
    }
    /// Element ids inside a pane's surface carry the pane as a suffix so
    /// two panes never share one — morphdom keys on ids, and a shared id
    /// would let it hand one pane the other's nodes. The first pane's
    /// ids stay bare: it always exists, everything that only knows the
    /// one-pane world (tests, older wiring) keeps working, and a
    /// workbench that never splits renders exactly what it did before.
    function paneIdFn(pane) {
        var sfx = (pane && pane.id !== 'pane_1') ? '-' + pane.id : '';
        return function (base) { return base + sfx; };
    }
    /// The DOM subtree a pane renders into — its column when the main
    /// area is split, the document otherwise. Field queries on the
    /// request surface (editors, metadata rows, form inputs) go through
    /// here so the other pane's fields are never mistaken for this one's.
    function surfaceEl(pane) {
        if (!pane || requestPanes.length < 2) return document;
        return document.getElementById('bowire-tab-pane-' + pane.id) || document;
    }
    function focusedSurfaceEl() { return surfaceEl(focusedPane()); }
    /// Move the boundary between a pane and the one after it.
    ///
    /// `leadShare` is the leading pane's share of the two together, 0-100 —
    /// a divider only ever trades room between its two neighbours, and the
    /// third pane keeps its size. Each side keeps at least the minimum,
    /// measured against the whole row so a pane never shrinks below what
    /// its tab strip needs.
    function setPaneSplit(leadId, leadShare) {
        var lead = paneById(leadId);
        var i = requestPanes.indexOf(lead);
        var trail = i >= 0 ? requestPanes[i + 1] : null;
        if (!lead || !trail) return;
        var pair = lead.width + trail.width;
        var min = Math.min(PANE_MIN_WIDTH_PCT, pair / 2);
        var w = pair * Math.max(0, Math.min(100, leadShare)) / 100;
        w = Math.max(min, Math.min(pair - min, w));
        lead.width = w;
        trail.width = pair - w;
        persistRequestTabs();
    }
    /// Kept for the two-pane callers: the leading pane's share of the row.
    function setPaneWidth(paneId, pct) { setPaneSplit(paneId, pct); }
    // #123 — open-tab persistence. Save the (serviceKey, methodKey,
    // id) triplets to localStorage on every tab mutation; rehydrate
    // service/method object references lazily once discovery
    // surfaces the right service. Stale entries (service no longer
    // discovered) are dropped silently — opening the same workbench
    // against a different schema shouldn't surface phantom tabs.
    function persistRequestTabs() {
        // #753 — one writer for the strip: the main window. A pop-out holds
        // one tab of it and writes nothing; a tab that is away in a pop-out
        // is left out, so a reload does not give it a second owner.
        if (typeof popoutMode !== 'undefined' && popoutMode) return;
        try {
            var data = {
                tabs: requestTabs.filter(function (tab) { return !tab.poppedOut; }).map(function (tab) {
                    return {
                        id: tab.id, serviceKey: tab.serviceKey, methodKey: tab.methodKey,
                        empty: tab.empty || undefined,
                        // #250 — omitted when the tab never diverged from the
                        // default, so an untouched strip stores what it did before.
                        splitMode: tab.splitMode || undefined,
                        // #250 — omitted for the first pane, so a strip that
                        // was never split stores what it did before.
                        pane: tab.paneId !== 'pane_1' ? tab.paneId : undefined,
                    };
                }),
                active: activeTabId,
            };
            localStorage.setItem(wsKey('bowire_request_tabs'), JSON.stringify(data));
            // #250 — the panes themselves: which tab each shows, how wide
            // each is, which one is focused. Kept apart from the tab list
            // so a workbench without a split writes nothing new.
            if (requestPanes.length > 1 || requestPanes[0].id !== 'pane_1') {
                localStorage.setItem(wsKey('bowire_panes'), JSON.stringify({
                    panes: requestPanes.map(function (p) {
                        return { id: p.id, activeTab: p.activeTab, width: p.width };
                    }),
                    focused: focusedPaneId,
                    // Omitted side by side, so a split stored before Phase 2
                    // and one stored after read the same.
                    orientation: paneOrientation === 'column' ? 'column' : undefined,
                }));
            } else {
                localStorage.removeItem(wsKey('bowire_panes'));
            }
            // Tabs are browser session state, not project content — the
            // localStorage write is just so the strip survives a reload.
            // No markSaved() because the "Saved tabs" toast that used
            // to fire on every method click implied the user had to
            // care about persisting which row they had open, which is
            // backwards. The catch arm still surfaces real failures
            // (quota exceeded, &c.) — that's a legit thing to know.
        } catch (e) { markSaveFailed('tabs', e); }
    }
    function restoreRequestTabsFromStorage() {
        try {
            var raw = localStorage.getItem(wsKey('bowire_request_tabs'));
            if (!raw) return null;
            var data = JSON.parse(raw);
            if (!data || !Array.isArray(data.tabs)) return null;
            try {
                var rawPanes = localStorage.getItem(wsKey('bowire_panes'));
                var panes = rawPanes ? JSON.parse(rawPanes) : null;
                if (panes && Array.isArray(panes.panes)) data.panes = panes;
            } catch { /* a broken pane record just means one pane */ }
            return data;
        } catch { return null; }
    }
    // One-shot rehydrate guard. The first render() call that finds
    // requestTabs empty + services populated + a saved tab set in
    // localStorage will rehydrate; subsequent renders skip even if
    // the user manually closes every tab. Without the guard we'd
    // resurrect tabs the user just closed on the next render.
    let requestTabsRehydrated = false;
    function rehydrateRequestTabs() {
        // #753 — a pop-out builds its one tab from what the main window handed over.
        if (typeof popoutMode !== 'undefined' && popoutMode) { popoutTryAdopt(); return; }
        if (requestTabsRehydrated) return;
        if (requestTabs.length > 0) { requestTabsRehydrated = true; return; }
        if (!Array.isArray(services) || services.length === 0) return;
        var data = restoreRequestTabsFromStorage();
        if (!data || data.tabs.length === 0) { requestTabsRehydrated = true; return; }
        requestTabsRehydrated = true;
        var seenIds = Object.create(null);
        for (var i = 0; i < data.tabs.length; i++) {
            var tab = data.tabs[i];
            // Drop tabs whose id collides with one already restored
            // — corrupt persisted state should not resurrect the
            // duplicate that originally produced the two-active-
            // tabs symptom.
            if (seenIds[tab.id]) continue;
            // Empty placeholder tabs carry no service/method — restore
            // them as-is so a spawned-but-unfilled tab survives reload.
            if (tab.empty) {
                seenIds[tab.id] = true;
                requestTabs.push({
                    id: tab.id, empty: true, serviceKey: null, methodKey: null,
                    service: null, method: null, splitMode: tab.splitMode,
                    paneId: tab.pane || 'pane_1',
                });
                continue;
            }
            var svc = services.find(function (s) { return s.name === tab.serviceKey; });
            if (!svc) continue;
            var meth = (svc.methods || []).find(function (m) { return m.name === tab.methodKey; });
            if (!meth) continue;
            seenIds[tab.id] = true;
            requestTabs.push({
                id: tab.id,
                serviceKey: tab.serviceKey,
                methodKey: tab.methodKey,
                service: svc,
                method: meth,
                splitMode: tab.splitMode,
                paneId: tab.pane || 'pane_1',
            });
        }
        rehydratePanes(data.panes);
        if (requestTabs.length > 0) {
            // Pick the previously-active tab when it survived,
            // otherwise default to the first restored tab.
            var activeStillAround = requestTabs.find(function (x) { return x.id === data.active; });
            var firstTab = activeStillAround || requestTabs[0];
            focusPaneTab(paneById(firstTab.paneId) || requestPanes[0], firstTab.id);
        }
        // Make sure the in-process counter starts above every
        // restored id so the next '+' / Ctrl-click / context-menu
        // tab can't collide with a tab we just rehydrated.
        bumpTabIdCounterPast(requestTabs);
    }

    /// Rebuild the pane list from storage around the tabs just restored.
    /// A pane record that names no surviving tab is dropped; a tab whose
    /// pane record is gone lands in the first pane. Whatever the record
    /// said, the result is one or two panes that each hold at least one
    /// tab — the invariant everything else relies on.
    function rehydratePanes(saved) {
        var panes = [];
        var records = (saved && Array.isArray(saved.panes)) ? saved.panes : [];
        for (var i = 0; i < records.length && panes.length < PANE_MAX; i++) {
            var r = records[i];
            if (!r || typeof r.id !== 'string') continue;
            if (panes.some(function (p) { return p.id === r.id; })) continue;
            panes.push({ id: r.id, activeTab: r.activeTab || null, width: (typeof r.width === 'number' && r.width > 0) ? r.width : 50 });
        }
        if (!panes.some(function (p) { return p.id === 'pane_1'; })) {
            panes.unshift({ id: 'pane_1', activeTab: null, width: 50 });
            if (panes.length > PANE_MAX) panes.length = PANE_MAX;
        }
        requestTabs.forEach(function (tab) {
            if (!panes.some(function (p) { return p.id === tab.paneId; })) tab.paneId = 'pane_1';
        });
        requestPanes = panes.filter(function (p) { return p.id === 'pane_1' || paneTabs(p).length > 0; });
        requestPanes.forEach(function (p) {
            if (!paneActiveTab(p)) p.activeTab = (paneTabs(p)[0] || {}).id || null;
            p.width = requestPanes.length > 1 ? p.width : 100;
        });
        if (requestPanes.length > 1) {
            var total = requestPanes.reduce(function (a, p) { return a + p.width; }, 0);
            if (total <= 0) total = 1;
            requestPanes.forEach(function (p) { p.width = Math.max(PANE_MIN_WIDTH_PCT, p.width * 100 / total); });
        }
        focusedPaneId = (saved && paneById(saved.focused)) ? saved.focused : requestPanes[0].id;
        paneOrientation = (requestPanes.length > 1 && saved && saved.orientation === 'column')
            ? 'column' : 'row';
    }

    let _tabIdCounter = 0;
    function nextTabId() {
        // Walk the counter forward until it produces an id that
        // isn't already in use. Rehydrate restores tabs with their
        // original ids before bumping the counter (see
        // bumpTabIdCounterPast below); without this loop a counter
        // bump that missed an outlier would still let two tabs
        // share the same id, which is what produced the "two
        // active tabs" symptom — every tab whose id === activeTabId
        // got the .active CSS class, including the unintended
        // duplicate.
        for (;;) {
            var id = 'tab_' + (++_tabIdCounter);
            var clash = false;
            for (var i = 0; i < requestTabs.length; i++) {
                if (requestTabs[i].id === id) { clash = true; break; }
            }
            if (!clash) return id;
        }
    }

    function bumpTabIdCounterPast(tabs) {
        // Move _tabIdCounter past the highest tab_<n> id we just
        // restored from localStorage so the next nextTabId() can't
        // hand back one of the restored ids by accident. Ignores
        // ids that don't fit the tab_<n> pattern (defensive).
        if (!Array.isArray(tabs)) return;
        for (var i = 0; i < tabs.length; i++) {
            var id = tabs[i] && tabs[i].id;
            if (typeof id !== 'string') continue;
            var m = id.match(/^tab_(\d+)$/);
            if (!m) continue;
            var n = parseInt(m[1], 10);
            if (n > _tabIdCounter) _tabIdCounter = n;
        }
    }

    /**
     * Open a tab for the given service + method. If a tab already
     * exists for that pair, switch to it; otherwise create a new tab
     * and make it active.
     */
    function openTab(svc, method, opts) {
        opts = opts || {};
        // #182 — opening a method means the operator is done with the
        // compare surface; close it so the request/response layout shows.
        if (typeof serviceCompareOpen !== 'undefined') serviceCompareOpen = false;
        // De-dupe by (service, method): ONLY when there is no active
        // tab to repurpose (landing page, every tab closed). In that
        // case we fall back to switching to an existing tab that
        // already holds this method. With an active tab present the
        // normal path always repurposes it, even if another tab
        // happens to hold the same method — otherwise a pinned tab
        // hijacks the focus the moment the user clicks something
        // matching in the tree, and the active tab they were just
        // editing snaps away. The `inNewTab` path skips the de-dupe
        // unconditionally (it's how the user explicitly pins a
        // second copy).
        if (!opts.inNewTab && activeTabId === null) {
            var existing = null;
            for (var i = 0; i < requestTabs.length; i++) {
                if (requestTabs[i].serviceKey === svc.name
                    && requestTabs[i].methodKey === method.name) {
                    existing = requestTabs[i];
                    break;
                }
            }
            if (existing) {
                switchTab(existing.id);
                return;
            }
        }
        // Clear freeform mode if active — opening a tab exits freeform
        freeformRequest = null;

        // Browser/Hoppscotch-style tab semantics: by default, the
        // active tab adopts the new method (replacing what was open
        // there). A separate, explicit `inNewTab: true` opens a fresh
        // tab — that path is taken by the '+' button on the strip,
        // by Ctrl/Cmd+click on a method row, and by middle-click.
        // The previous behaviour ('every method click = new tab')
        // produced an ever-growing tab strip on normal navigation.
        var pane = focusedPane();
        var current = (!opts.inNewTab && activeTabId !== null) ? activeTab() : null;
        // #695 — a tab with something live is not reused. Its state is
        // the stream's only home, so the new method opens beside it
        // rather than over it.
        if (current && tabHasLiveWork(current)) current = null;
        var tab;
        if (current) {
            // Repurpose the active tab. Keep the id stable so
            // persisted state + UI focus don't flicker. Clearing the
            // `empty` flag fills a placeholder tab in place (case a:
            // "empty tabs get filled on selection").
            var sameMethod = current.serviceKey === svc.name && current.methodKey === method.name;
            // Another method means another state; the same method
            // clicked again keeps what was typed and what came back.
            // #1131 — released while the tab still names the method it
            // held: under the new one's name it would let go of a stream
            // another tab runs.
            if (!sameMethod) releaseTabState(current);
            current.serviceKey = svc.name;
            current.methodKey = method.name;
            current.service = svc;
            current.method = method;
            current.empty = false;
            if (!sameMethod) current.state = newTabState(method);
            tab = current;
        } else {
            tab = {
                id: nextTabId(),
                serviceKey: svc.name,
                methodKey: method.name,
                service: svc,
                method: method,
                paneId: pane.id,
                state: newTabState(method)
            };
            requestTabs.push(tab);
        }
        focusPaneTab(pane, tab.id);
        // #1083 — a caller that opens the method with a request already
        // filled in (a widget's action) sets it before the first render,
        // which would otherwise read the default editor back into it.
        if (Array.isArray(opts.requestMessages) && opts.requestMessages.length > 0) {
            tab.state.requestMessages = opts.requestMessages.slice();
            try {
                if (typeof syncJsonToForm === 'function') syncJsonToForm(tab.state);
            } catch { /* no form for this method */ }
        }
        persistRequestTabs();
        resetTabViewState();
        addRecentMethod(svc.name, method.name);
        expandedServices.add(svc.name);
        persistExpandedServices();
        // Mirror the focus into the source-panel expansion state so
        // the user lands on an open tree row when they navigate via
        // a freshly-opened tab too (not just on switchTab).
        if (typeof collapsedSources !== 'undefined') {
            var srcUrl0 = (svc && svc.originUrl) || '';
            if (collapsedSources.has(srcUrl0)) {
                collapsedSources.delete(srcUrl0);
                if (typeof persistCollapsedSources === 'function') persistCollapsedSources();
            }
        }
        if (isMobile()) sidebarCollapsed = true;
        render();
    }

    /**
     * Spawn an empty placeholder tab and make it active. Carries no
     * service/method — the render path shows the landing card (e.g. the
     * "add a discovery URL" hint when no URL is configured). Selecting a
     * method while an empty tab is active repurposes it in place (see
     * openTab's `empty = false`), so multiple empty tabs are harmless
     * and fill on demand. Case a of the Discover '+' behaviour.
     */
    function openEmptyTab() {
        freeformRequest = null;
        var pane = focusedPane();
        var tab = {
            id: nextTabId(),
            empty: true,
            serviceKey: null,
            methodKey: null,
            service: null,
            method: null,
            paneId: pane.id,
            state: newTabState()
        };
        requestTabs.push(tab);
        focusPaneTab(pane, tab.id);
        resetTabViewState();
        persistRequestTabs();
        render();
    }

    /**
     * Case b of the Discover '+' behaviour: a URL configured but nothing
     * selected yet. Open a dropdown anchored to the '+' offering
     * URL → service → method, so a fresh tab can be filled without the
     * sidebar (which may be collapsed/hidden). Picking a method opens it
     * in a new tab; if nothing has been discovered yet, fall back to an
     * empty tab. Built on the shared showContextMenu primitive: each
     * service is a disabled header (name + origin URL as meta), its
     * methods the clickable rows below.
     */
    function openNewTabPicker(anchorEl) {
        if (!Array.isArray(services) || services.length === 0) {
            openEmptyTab();
            return;
        }
        var items = [];
        services.forEach(function (svc) {
            if (!svc) return;
            var methods = (svc.methods || []);
            if (methods.length === 0) return;
            if (items.length > 0) items.push({ separator: true });
            items.push({
                label: svc.name,
                meta: (svc.originUrl || '').replace(/^https?:\/\//, ''),
                disabled: true
            });
            methods.forEach(function (m) {
                items.push({
                    label: m.name,
                    meta: (typeof methodBadgeText === 'function') ? methodBadgeText(m) : '',
                    onClick: function () { openTab(svc, m, { inNewTab: true }); }
                });
            });
        });
        if (items.length === 0) { openEmptyTab(); return; }
        var rect = (anchorEl && anchorEl.getBoundingClientRect)
            ? anchorEl.getBoundingClientRect()
            : { left: 120, bottom: 120 };
        if (typeof showContextMenu === 'function') {
            showContextMenu(rect.left, rect.bottom + 4, items);
        } else {
            openEmptyTab();
        }
    }

    /**
     * Switch to an existing tab by id. The target tab's own state comes
     * to the front; the one being left keeps its state where it is.
     */
    function switchTab(tabId) {
        if (activeTabId === tabId && !freeformRequest) return;
        var tab = null;
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === tabId) { tab = requestTabs[i]; break; }
        }
        if (!tab) return;

        // Persist any live freeform draft onto the tab the operator
        // is leaving so a quick detour into another method tab + back
        // restores the same draft instead of snapping to the
        // discovered method's original shape. The freeform record
        // captures the editable state (URL, body, headers, …) and is
        // re-hydrated by the target-tab restore branch below.
        // A request Compose owns is not this tab's draft, so it is not
        // pinned onto it either.
        if (freeformRequest && activeTabId && !isComposeTabRequest(freeformRequest)) {
            for (var oi = 0; oi < requestTabs.length; oi++) {
                if (requestTabs[oi].id === activeTabId) {
                    requestTabs[oi].freeform = freeformRequest;
                    break;
                }
            }
        }
        // Restore the target tab's pinned freeform draft (if any) —
        // clearing freeformRequest unconditionally turned every
        // 'As new request' clone into a one-shot detour that lost
        // its state the moment the operator alt-tabbed to compare
        // against another method.
        freeformRequest = tab.freeform || null;

        focusPaneTab(paneById(tab.paneId) || focusedPane(), tab.id);
        persistRequestTabs();

        // Mirror the tab switch into the tree: expand the owning
        // service so the active method-row is visible (otherwise
        // the .active highlight in the sidebar lives behind a
        // collapsed service header) AND the owning source panel so
        // disconnected / explicitly-collapsed panels open back up
        // when the user navigates into them via a tab.
        if (tab.service && tab.service.name && typeof expandedServices !== 'undefined') {
            expandedServices.add(tab.service.name);
            if (typeof persistExpandedServices === 'function') persistExpandedServices();
        }
        if (tab.service && typeof collapsedSources !== 'undefined') {
            var srcUrl = tab.service.originUrl || '';
            if (collapsedSources.has(srcUrl)) {
                collapsedSources.delete(srcUrl);
                if (typeof persistCollapsedSources === 'function') persistCollapsedSources();
            }
        }

        resetTabViewState();
        render();
    }

    /**
     * Close a tab by id. If it was the active tab, activate an
     * adjacent tab (prefer the one to the right, fall back to left).
     * If no tabs remain, clear the selection.
     */
    function closeTab(tabId) {
        var idx = -1;
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === tabId) { idx = i; break; }
        }
        if (idx < 0) return;

        // #296 — capture the closed tab into the recently-closed-tabs
        // ring so the global Trash drawer can surface + restore it.
        // We snapshot the live tab object directly; tab objects are
        // small (serviceKey / methodKey / freeform draft) and the ring
        // is capped + TTL-purged at boot.
        var closed = requestTabs[idx];
        if (closed) {
            try {
                tabsTrash.unshift({
                    entry: closed,
                    deletedAt: Date.now(),
                    originalIdx: idx
                });
                if (tabsTrash.length > TABS_TRASH_MAX) tabsTrash.length = TABS_TRASH_MAX;
                persistTabsTrash();
            } catch { /* ignore */ }
        }

        // #250 — the neighbour is picked within the tab's own pane:
        // prefer right, fall back to left, in strip order.
        var pane = paneById(closed.paneId) || requestPanes[0];
        var stripBefore = paneTabs(pane);
        var stripIdx = stripBefore.indexOf(closed);
        requestTabs.splice(idx, 1);
        // #695 — the tab was the home of whatever it had open; close it
        // rather than leave a stream running into a state nobody shows.
        releaseTabState(closed);

        var strip = paneTabs(pane);
        var next = strip.length ? strip[Math.min(stripIdx, strip.length - 1)] : null;
        var wasInFront = activeTabId === tabId;
        var wasPaneActive = pane.activeTab === tabId;
        if (strip.length === 0 && requestPanes.length > 1) {
            // Last tab of a pane: the pane collapses and the other one
            // takes the whole width — with its own active tab in front
            // whenever the closed tab was the one there.
            var survivor = neighbourPane(pane);
            removePane(pane);
            if (wasInFront) {
                focusPaneTab(survivor, null);
                var front = paneActiveTab(survivor);
                freeformRequest = front ? (front.freeform || null) : null;
                resetTabViewState();
            }
        } else if (wasPaneActive) {
            pane.activeTab = next ? next.id : null;
            if (wasInFront) {
                if (!next) {
                    activeTabId = null;
                    selectedMethod = null;
                    selectedService = null;
                    detachedTabState = newTabState();
                    // Last tab closed → the freeform draft has no home
                    // anymore, clear it so the landing page renders
                    // instead of an orphaned builder.
                    freeformRequest = null;
                } else {
                    focusPaneTab(pane, next.id);
                    // Rehydrate the freeform draft from the neighbor's
                    // stash (set to null when the neighbor never spawned
                    // a 'As new request' clone). Without this, closing the
                    // freeform tab kept the module-scope freeformRequest
                    // alive and the next render kept showing the builder
                    // — the user expected the neighbor's original
                    // discovered-method pane.
                    freeformRequest = next.freeform || null;
                    resetTabViewState();
                }
            }
        }
        persistRequestTabs();
        render();
    }

    // #296 — restore a closed-tab trash entry. Rehydrates the
    // service / method handles off the live services catalogue (a
    // tab persisted from a previous session may carry stale refs)
    // and re-inserts at the original position when possible, falling
    // back to the end. Returns true if the restore succeeded so the
    // caller can drop the trash row.
    function restoreClosedTab(tab) {
        if (!tab || !tab.entry) return false;
        var stub = tab.entry;
        var svc = null;
        var meth = null;
        if (Array.isArray(services)) {
            svc = services.find(function (s) { return s.name === stub.serviceKey; }) || null;
            if (svc) {
                meth = (svc.methods || []).find(function (m) { return m.name === stub.methodKey; }) || null;
            }
        }
        // Skip clashes with currently-open tab ids; mint a new one if
        // the original id has been reused since.
        var clash = false;
        for (var i = 0; i < requestTabs.length; i++) {
            if (requestTabs[i].id === stub.id) { clash = true; break; }
        }
        var newTab = {
            id: clash && typeof nextTabId === 'function' ? nextTabId() : stub.id,
            serviceKey: stub.serviceKey,
            methodKey: stub.methodKey,
            service: svc || stub.service || null,
            method: meth || stub.method || null,
            freeform: stub.freeform || null,
            // #250 — back into the pane it left when that pane is still
            // there; otherwise into the focused one.
            paneId: paneById(stub.paneId) ? stub.paneId : focusedPane().id
        };
        var insertAt = Math.min(
            typeof tab.originalIdx === 'number' ? tab.originalIdx : requestTabs.length,
            requestTabs.length
        );
        requestTabs.splice(insertAt, 0, newTab);
        persistRequestTabs();
        return true;
    }

    // ---- Response Diff State ----
    // Per-method FIFO ring of the last 5 unary responses, keyed by
    // 'service::method'. Each entry: { timestamp, status, durationMs, body }.
    // The diff view lets the user pick any two snapshots to compare side by
    // side. In-memory only — responses can carry secrets.
    const MAX_RESPONSE_SNAPSHOTS = 5;
    let responseSnapshots = {};   // { [methodKey]: [ snapshot, ... ] }
    let diffViewOpen = false;
    let diffSnapshotA = null;     // index into responseSnapshots[key]
    let diffSnapshotB = null;     // index into responseSnapshots[key]

    // ---- #182 — Side-by-side service compare surface ----
    // Full-pane compare mode, toggled from the Discover toolbar. State
    // owned by service-compare.js (_freshCompareState); declared here so
    // the render-main dispatch and the toolbar button can read the flag.
    let serviceCompareOpen = false;
    let serviceCompareState = null;

    // ---- Keyboard Shortcuts Overlay State ----
    let showShortcutsOverlay = false;

    const HISTORY_KEY = 'bowire_history';
    const FAVORITES_KEY = 'bowire_favorites';
    const ENVIRONMENTS_KEY = 'bowire_environments';
    const ACTIVE_ENV_KEY = 'bowire_active_env';
    const GLOBAL_VARS_KEY = 'bowire_global_vars';
    const SOURCE_MODE_KEY = 'bowire_source_mode';
    const SIDEBAR_WIDTH_KEY = 'bowire_sidebar_width';
    const SIDEBAR_VIEW_KEY = 'bowire_sidebar_view';
    const MAX_HISTORY = 50;

    // ---- Sidebar view mode (services list vs. favorites-only list) ----
    // 'services' = default — full service/method tree with protocol filter.
    // 'favorites' = flat list of user-pinned methods across all protocols.
    // The switch is a pair of pills at the top of the sidebar; the chosen
    // view survives page reloads via localStorage.
    let sidebarView = (function () {
        try {
            var v = localStorage.getItem(SIDEBAR_VIEW_KEY);
            // #368 — 'intercept' is the unified value; a legacy stored or
            // deep-linked 'proxy' / 'intercepted' migrates to it (both
            // rails merged into Intercept and their renderers were
            // retired, so returning them verbatim would dead-end).
            if (v === 'proxy' || v === 'intercepted') return 'intercept';
            if (v === 'favorites' || v === 'environments'
                || v === 'intercept') return v;
            // 'flows' only when the optional Flows package is part of this
            // build: the value survives in localStorage across hosts (and
            // across origins that share one), so a minimal embedded host
            // would otherwise boot straight into a rail whose renderer
            // doesn't exist.
            if (v === 'flows' && typeof loadFlows === 'function') return v;
            return 'services';
        } catch { return 'services'; }
    })();
    function setSidebarView(v) {
        if (v === 'proxy' || v === 'intercepted') v = 'intercept'; // #368 migrate
        if (v === 'flows' && typeof loadFlows !== 'function') v = 'services'; // package absent
        sidebarView = (v === 'favorites' || v === 'environments' || v === 'flows'
            || v === 'intercept') ? v : 'services';
        try { localStorage.setItem(SIDEBAR_VIEW_KEY, sidebarView); } catch {}
    }

    // ---- Sidebar width (drag-to-resize splitter between sidebar and main) ----
    // Default is the CSS var `--bowire-sidebar-width` (400 px). User-set
    // values persist across reloads. 0 means "use CSS default" — lets the
    // responsive breakpoints in bowire.css take over on tablet/mobile.
    //
    // Min is set so all four view tabs (Services / Favorites /
    // Environments / Flows) still fit on a single row — below 360 the
    // 'Environments' label pushes 'Flows' onto a wrapped second line
    // (or worse, off the edge) and the user loses sight of features.
    // The CSS keeps `flex-wrap: wrap` as a safety net, but the
    // resize handle won't push you into that state by accident.
    const SIDEBAR_WIDTH_MIN = 360;
    const SIDEBAR_WIDTH_MAX = 720;
    let sidebarWidth = (function () {
        try {
            var saved = localStorage.getItem(SIDEBAR_WIDTH_KEY);
            if (!saved) return 0;
            var n = parseInt(saved, 10);
            if (!isFinite(n)) return 0;
            if (n < SIDEBAR_WIDTH_MIN || n > SIDEBAR_WIDTH_MAX) return 0;
            return n;
        } catch { return 0; }
    })();

    // ---- Source Mode (URL reflection vs. .proto file upload) ----
    // The two are alternative ways to discover services. The selector at the
    // top of the sidebar lets the user switch between them. Persisted across
    // reloads in localStorage. Ignored entirely when the URL is locked
    // (embedded mode testing only the host's own service).
    let sourceMode = (function () {
        try { return localStorage.getItem(SOURCE_MODE_KEY) || 'url'; }
        catch { return 'url'; }
    })();

    function setSourceMode(mode) {
        sourceMode = mode;
        try { localStorage.setItem(SOURCE_MODE_KEY, mode); } catch {}
    }

    // ---- Transcoding Mode (per method, gRPC vs HTTP) ----
    // For transcoded gRPC methods (those that carry an httpMethod annotation
    // pulled from google.api.http), the user can choose to invoke them via
    // gRPC OR via HTTP. The choice is per-method and lives in localStorage so
    // it survives reloads and method-switching.
    const TRANSCODING_MODE_KEY = 'bowire_transcoding_mode';
    let transcodingModes = (function () {
        try { return JSON.parse(localStorage.getItem(TRANSCODING_MODE_KEY) || '{}') || {}; }
        catch { return {}; }
    })();

    function transcodingKey(service, method) { return service + '::' + method; }

    function getTranscodingMode(service, method) {
        // Default: 'grpc' (the original protocol). User can opt into 'http'.
        return transcodingModes[transcodingKey(service, method)] || 'grpc';
    }

    function setTranscodingMode(service, method, mode) {
        transcodingModes[transcodingKey(service, method)] = mode;
        try { localStorage.setItem(TRANSCODING_MODE_KEY, JSON.stringify(transcodingModes)); } catch {}
    }

    function methodSupportsTranscoding(method) {
        // Transcoding only makes sense for gRPC methods that carry a
        // google.api.http annotation — one method, two transports
        // (native gRPC vs. transcoded HTTP). REST methods are always
        // populated with httpMethod/httpPath because REST *is* HTTP;
        // checking those alone made the toggle render on every REST
        // endpoint (#86), where it has nothing to switch.
        return !!(method && method.source === 'grpc' && method.httpMethod && method.httpPath);
    }

    /**
     * The "via HTTP" path requires the REST plugin to be loaded — it provides
     * the IInlineHttpInvoker that core dispatches through. When the REST
     * plugin isn't installed, transcoded gRPC methods still SHOW their HTTP
     * verb + path (read-only) but the toggle is hidden so users don't try
     * to invoke through a path that has no implementation.
     */
    function isHttpInvocationAvailable() {
        return Array.isArray(protocols)
            && protocols.some(function (p) { return p && p.id === 'rest'; });
    }

    // ---- Environments State ----
    let envManagerOpen = false;
    let envManagerSelectedId = null; // currently edited env in the manager modal
    let envManagerTab = 'env';        // 'env' or 'global'
    let envManagerDiffTargetId = null; // when set, the right panel shows a diff
                                       // against this env instead of the editor
    let envEditorTab = 'variables';    // 'variables' | 'secrets' | 'auth' | 'compare'
    // Active tab inside the workspace settings pane. Mirrors the env
    // editor's tab idiom so the two settings surfaces share one shape:
    // General (name + color + description + danger zone + …), Variables
    // (workspace-scope `{{vars}}`), Secrets (workspace-scope
    // `{{secret.X}}`). Module-scoped so a render() preserves the
    // active tab across re-renders.
    let workspaceSettingsTab = 'general'; // 'general' | 'variables' | 'secrets'

    // ---- Recordings State ----
    // A recording is a named, ordered sequence of captured invocations that
    // can be replayed (re-runs every step in order with current env vars),
    // exported (HAR 1.2 / .http / .json), or converted into per-method test
    // assertions. Postman feature parity for "Collection Runner" without
    // re-creating the whole collection concept — Bowire already has Favorites
    // for "save this one call" and now Recordings for "save this sequence".
    //
    // Storage shape (mirrors environments — localStorage cache + disk source
    // of truth at ~/.bowire/recordings.json):
    //   bowire_recordings → [{ id, name, description, createdAt, steps: [
    //                           { id, protocol, service, method, methodType,
    //                             body, messages[], metadata, status,
    //                             durationMs, response, capturedAt }, ... ] }, ... ]
    const RECORDINGS_KEY = 'bowire_recordings';
    let recordingsList = [];          // all known recordings
    let recordingActiveId = null;     // id of the recording currently being captured to (null = not recording)
    // recordingManagerOpen retired — Recordings rail mode owns the surface.
    let recordingManagerSelectedId = null; // selected recording in the manager left panel
    let recordingReplayState = null;  // { recordingId, stepIndex, status, errors[] } during replay
    // #362 — Recordings sidebar search + sort (session-only search).
    let recordingsSearchQuery = '';
    let recordingsSortBy = '';

    // ---- Freeform Request State ----
    // When freeformRequest is non-null, the main pane shows the
    // freeform request builder instead of a discovered method's
    // request/response layout. The user picks a protocol, enters
    // a URL + method name + body, and hits Execute.
    let freeformRequest = null;

    /// Whether `fr` is the request of an open Compose tab. Compose mirrors
    /// its active tab's request into freeformRequest on every render and
    /// leaves it there when the operator moves to another rail, so a
    /// request found there can be Compose's rather than a draft of the
    /// Discover tab in front.
    function isComposeTabRequest(fr) {
        if (!fr || typeof composeTabs === 'undefined' || !Array.isArray(composeTabs)) return false;
        return composeTabs.some(function (tab) { return tab && tab.request === fr; });
    }

    /// Let go of the Compose mirror before Discover renders. Read as a draft,
    /// it sends Discover's renderer down the stray-request branch, which
    /// switches the rail to Compose: the method just opened from Discover
    /// then shows the old Compose tab instead of its own form. A request no
    /// Compose tab owns stays — that branch still adopts a real stray.
    function dropComposeRequestMirror() {
        if (isComposeTabRequest(freeformRequest)) freeformRequest = null;
    }
    // Shape: { protocol: 'grpc'|'rest'|..., serverUrl: '', service: '',
    //          method: '', body: '{}', metadata: {}, methodType: 'Unary',
    //          mockResponse: '', mockStatus: 'OK' }
    // mockResponse / mockStatus feed the GUI-Mock-Builder "Save as Mock
    // Step" path — the user can author a mock response without ever
    // hitting a live backend. A successful Execute auto-populates them
    // so the user can tweak the real response before freezing it.
    let freeformMockExpanded = false;
    // #246 — Open/close state for the freeform-builder header's
    // '+ Add to…' collection picker. Same pattern as
    // methodAddToMenuOpen for discovered methods.
    let freeformAddToMenuOpen = false;
    // Open/close state for the freeform-builder protocol picker —
    // native <select> can't render icons next to options, so the
    // picker is a custom popover anchored on a button.
    let freeformProtocolPickerOpen = false;
    // Active tab inside the freeform builder's request pane. Mirrors
    // discovered-method's activeRequestTab — Payload / Metadata / Mock.
    let freeformActiveRequestTab = 'body';

    function startFreeformRequest(opts) {
        opts = opts || {};
        // #252 — urlMode discriminator: 'inline' = self-contained URL
        // lives on the request, 'source' = URL is a reference to one
        // of the workspace's centrally-managed Source URLs (changes
        // there propagate to this request). Default 'inline' matches
        // the previous behaviour. The freeform-builder URL row reads
        // this to render either a free-text field or a Source picker.
        var urlMode = (opts.urlMode === 'source') ? 'source' : 'inline';
        var resolvedProtocol = opts.protocol
            || (protocols.length > 0 ? protocols[0].id : 'grpc');
        // #256 — for ad-hoc REST, the URL field is the FULL request
        // URL (e.g. https://api.example.com/users/123), NOT a base
        // URL pointing at a discovery source. Pre-filling from the
        // workspace's serverUrls[0] (the OpenAPI source URL) mixed
        // the two concepts — operators often don't even HAVE a spec
        // they could fetch. Leave empty for REST unless the caller
        // explicitly passes a URL (As-new-request from a discovered
        // method).
        var initialServerUrl;
        if (opts.serverUrl || opts.sourceUrl) {
            initialServerUrl = opts.serverUrl || opts.sourceUrl;
        } else if (resolvedProtocol === 'rest') {
            initialServerUrl = '';
        } else {
            initialServerUrl = serverUrls.length > 0 ? serverUrls[0] : '';
        }
        // #995 - a stream or channel of the previous freeform request ends with it.
        if (typeof stopFreeformCall === 'function') stopFreeformCall();
        freeformRequest = {
            protocol: resolvedProtocol,
            serverUrl: initialServerUrl,
            urlMode: urlMode,
            service: '',
            method: '',
            body: '{}',
            metadata: {},
            methodType: 'Unary',
            mockResponse: '',
            mockStatus: 'OK'
        };
        // selectedMethod / selectedService intentionally NOT cleared
        // — see openAdHocRequest for rationale. Clearing flipped the
        // [+]-tab function from "pin current method" to "open
        // freeform" without warning, which read as the button's
        // function changing.
        if (typeof railMode !== 'undefined' && railMode !== 'discover') {
            railMode = 'discover';
            try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch { /* ignore */ }
            if (typeof sidebarView !== 'undefined') sidebarView = 'services';
        }
        render();
    }

    // #252 — Source-URL picker. Lists the workspace's Source URLs as
    // a centred floating list; clicking one opens the freeform
    // builder with urlMode='source' bound to that URL. Backdrop dim
    // + Escape closes; click outside closes too. Single-source
    // workspaces skip the picker entirely.
    function openNewFromSourceDialog() {
        if (typeof serverUrls === 'undefined'
            || !Array.isArray(serverUrls)
            || serverUrls.length === 0) {
            if (typeof toast === 'function') {
                toast(t('freeform.noSources'), 'error');
            }
            return;
        }
        if (serverUrls.length === 1) {
            startFreeformRequest({ urlMode: 'source', sourceUrl: serverUrls[0] });
            return;
        }
        var backdrop = document.createElement('div');
        backdrop.className = 'bowire-from-source-backdrop';
        var card = document.createElement('div');
        card.className = 'bowire-from-source-card';
        var title = document.createElement('div');
        title.className = 'bowire-from-source-title';
        title.textContent = t('main.src.pickUrl');
        var desc = document.createElement('div');
        desc.className = 'bowire-from-source-desc';
        desc.textContent = t('main.src.pickUrlBody');
        card.appendChild(title);
        card.appendChild(desc);
        var list = document.createElement('div');
        list.className = 'bowire-from-source-list';
        function close() {
            if (backdrop.parentNode) backdrop.parentNode.removeChild(backdrop);
            document.removeEventListener('keydown', onKey);
        }
        function onKey(e) { if (e.key === 'Escape') close(); }
        serverUrls.forEach(function (url) {
            var row = document.createElement('button');
            row.type = 'button';
            row.className = 'bowire-from-source-row';
            row.textContent = url;
            row.onclick = function () {
                close();
                startFreeformRequest({ urlMode: 'source', sourceUrl: url });
            };
            list.appendChild(row);
        });
        card.appendChild(list);
        var actions = document.createElement('div');
        actions.className = 'bowire-from-source-actions';
        var cancelBtn = document.createElement('button');
        cancelBtn.type = 'button';
        cancelBtn.className = 'bowire-from-source-cancel';
        cancelBtn.textContent = t('common.cancel');
        cancelBtn.onclick = close;
        actions.appendChild(cancelBtn);
        card.appendChild(actions);
        backdrop.appendChild(card);
        backdrop.addEventListener('click', function (e) {
            if (e.target === backdrop) close();
        });
        document.body.appendChild(backdrop);
        document.addEventListener('keydown', onKey);
    }

    function cancelFreeformRequest() {
        freeformRequest = null;
        render();
    }

    // ---- #246 — Ad-hoc Requests storage ----
    //
    // Persistent counterpart to the transient `freeformRequest` builder
    // state. An ad-hoc request is a SAVED single-invocation recipe —
    // URL + verb + headers + body + metadata + auth — that lives
    // outside any discovered service tree. Storage key
    // `bowire_ws_<id>_ad_hoc_requests` holds the workspace's list;
    // each record:
    //
    //   { id: 'ahr_<random>', name: 'scratch — POST /pet',
    //     createdAt: <epoch>, lastInvokedAt: <epoch>,
    //     request: { url, verb, service, method, body, metadata,
    //                methodType, protocol },
    //     lineage: { kind: 'compose' | 'cloned-from-discovered' |
    //                'promoted-from-preset',
    //                sourceMethod?: '<service>/<method>' } }
    //
    // The lineage discriminator lets the Collections-rail UI surface
    // "where this ad-hoc came from" without an extra DB lookup. #245
    // (As new request) sets kind='cloned-from-discovered'; #246's
    // compose flow sets kind='compose'.
    const AD_HOC_REQUESTS_KEY = 'bowire_ad_hoc_requests';
    let adHocRequests = [];
    try {
        var rawAhr = localStorage.getItem(wsKey(AD_HOC_REQUESTS_KEY));
        if (rawAhr) {
            var parsedAhr = JSON.parse(rawAhr);
            if (Array.isArray(parsedAhr)) adHocRequests = parsedAhr;
        }
    } catch { /* corrupt → reset */ }
    function persistAdHocRequests() {
        try { localStorage.setItem(wsKey(AD_HOC_REQUESTS_KEY), JSON.stringify(adHocRequests)); markSaved(t('save.adHoc')); }
        catch (e) { markSaveFailed(t('save.adHoc'), e); }
    }

    function _newAdHocId() {
        return 'ahr_' + Math.random().toString(36).slice(2, 10);
    }

    function _defaultAdHocName(request, lineage) {
        if (request && request.method) {
            var verbPart = (request.methodType === 'Unary' && request.method) ? request.method
                : (request.service ? request.service + '/' + request.method : request.method);
            return verbPart;
        }
        if (lineage && lineage.sourceMethod) return 'cloned: ' + lineage.sourceMethod;
        return t('main.untitledRequest');
    }

    // Persist the current freeformRequest as an ad-hoc record. If
    // freeformRequest already carries an _adHocId field (set when
    // opening a saved record), update that record in place instead of
    // creating a new one. Returns the resulting record's id.
    function saveCurrentFreeformAsAdHoc(opts) {
        opts = opts || {};
        if (!freeformRequest) throw new Error('No active freeform request to save.');
        var existingId = freeformRequest._adHocId;
        var existing = existingId
            ? adHocRequests.find(function (r) { return r.id === existingId; })
            : null;
        var lineage = opts.lineage || (existing && existing.lineage)
            || { kind: 'compose' };
        var requestSnapshot = {
            protocol: freeformRequest.protocol,
            serverUrl: freeformRequest.serverUrl,
            service: freeformRequest.service,
            method: freeformRequest.method,
            methodType: freeformRequest.methodType || 'Unary',
            body: freeformRequest.body,
            metadata: freeformRequest.metadata || {},
            mockResponse: freeformRequest.mockResponse || '',
            mockStatus: freeformRequest.mockStatus || 'OK'
        };
        if (existing) {
            existing.name = opts.name || existing.name || _defaultAdHocName(requestSnapshot, lineage);
            existing.request = requestSnapshot;
            existing.lineage = lineage;
            existing.lastInvokedAt = opts.markInvoked ? Date.now() : (existing.lastInvokedAt || 0);
            persistAdHocRequests();
            return existing.id;
        }
        var record = {
            id: _newAdHocId(),
            name: opts.name || _defaultAdHocName(requestSnapshot, lineage),
            createdAt: Date.now(),
            lastInvokedAt: opts.markInvoked ? Date.now() : 0,
            request: requestSnapshot,
            lineage: lineage
        };
        adHocRequests.unshift(record);
        persistAdHocRequests();
        if (freeformRequest) freeformRequest._adHocId = record.id;
        return record.id;
    }

    // Open a saved ad-hoc request into the freeformRequest builder so
    // the operator can tweak + re-execute. Drives the click handler on
    // the Collections-rail's ad-hoc list.
    function openAdHocRequest(id) {
        var rec = adHocRequests.find(function (r) { return r.id === id; });
        if (!rec) return;
        freeformRequest = Object.assign({}, rec.request, { _adHocId: rec.id });
        // selectedMethod / selectedService intentionally NOT cleared.
        // The renderMain early-return on freeformRequest takes
        // priority, so the discovered-method pane doesn't paint, BUT
        // peripheral handlers (the '[+]' tab's "pin current method"
        // logic, breadcrumbs, command-palette context) still see the
        // last-active discovered method. Clearing them flipped the
        // '[+]' tab from "pin current" to "open freeform" silently,
        // which read as the [+] button's function changing.
        if (typeof railMode !== 'undefined' && railMode !== 'discover') {
            railMode = 'discover';
            try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch { /* ignore */ }
            if (typeof sidebarView !== 'undefined') sidebarView = 'services';
        }
        render();
    }

    function deleteAdHocRequest(id) {
        var idx = adHocRequests.findIndex(function (r) { return r.id === id; });
        if (idx < 0) return;
        adHocRequests.splice(idx, 1);
        persistAdHocRequests();
        if (freeformRequest && freeformRequest._adHocId === id) {
            freeformRequest = null;
        }
        render();
    }

    function renameAdHocRequest(id, newName) {
        var rec = adHocRequests.find(function (r) { return r.id === id; });
        if (!rec) return;
        var trimmed = String(newName || '').trim();
        if (!trimmed) return;
        rec.name = trimmed;
        persistAdHocRequests();
    }

    // Spawn a fresh ad-hoc compose flow. Mirrors startFreeformRequest
    // but tags the new freeformRequest with a brand-new ad-hoc id so
    // the FIRST save sticks (no "scratch" state that auto-deletes).
    function startNewAdHocRequest(opts) {
        opts = opts || {};
        var protocol = opts.protocol
            || (protocols.length > 0 ? protocols[0].id : 'grpc');
        var supported = (typeof getSupportedMethodTypes === 'function')
            ? getSupportedMethodTypes(protocol) : ['Unary'];
        freeformRequest = {
            protocol: protocol,
            serverUrl: opts.serverUrl || (serverUrls.length > 0 ? serverUrls[0] : ''),
            service: opts.service || '',
            method: opts.method || '',
            body: opts.body || '{}',
            metadata: opts.metadata || {},
            methodType: opts.methodType || supported[0] || 'Unary',
            mockResponse: opts.mockResponse || '',
            mockStatus: opts.mockStatus || 'OK',
            _pendingAdHoc: true   // hint to the save flow that this is a fresh compose
        };
        // selectedMethod / selectedService intentionally NOT cleared
        // — see openAdHocRequest for rationale.
        if (typeof railMode !== 'undefined' && railMode !== 'discover') {
            railMode = 'discover';
            try { localStorage.setItem('bowire_rail_mode', 'discover'); } catch { /* ignore */ }
            if (typeof sidebarView !== 'undefined') sidebarView = 'services';
        }
        render();
    }

    // ---- Collections State ----
    // Named groups of saved requests, independent of recordings.
    // Each item has: { id, protocol, service, method, methodType,
    // body, metadata, expectedStatus }. Persisted to localStorage
    // + disk sync like recordings/environments.
    const COLLECTIONS_KEY = 'bowire_collections';
    let collectionsList = [];
    // collectionManagerOpen retired — Collections rail mode owns the surface.
    let collectionManagerSelectedId = null;
    let collectionRunState = null; // { collectionId, stepIndex, status, results[] }

    function loadCollections() {
        try {
            var raw = localStorage.getItem(wsKey(COLLECTIONS_KEY));
            var list = raw ? JSON.parse(raw) : [];
            return Array.isArray(list) ? list : [];
        } catch { return []; }
    }

    // Pull collections from disk on init so the list survives browser
    // changes and CLI usage. Mirrors loadRecordingsFromDisk: disk wins
    // over the localStorage cache when both are present (the cache
    // only matters for instant updates between roundtrips).
    // #612 — the server call is workspace-scoped, same convention as the
    // presets and schema-change syncs. Without it every workspace hit one
    // global file, so this function handed whatever another workspace had
    // saved to the current one — and overwrote the localStorage copy with
    // it, which is how a freshly seeded template collection disappeared.
    function _collectionsWsQuery() {
        var wsId = (typeof activeWorkspaceId === 'string' && activeWorkspaceId)
            ? activeWorkspaceId : '';
        if (!wsId) return '';
        var ws = (typeof activeWorkspace === 'function') ? activeWorkspace() : null;
        return '?workspaceId=' + encodeURIComponent(wsId)
            + (ws && ws.storageRoot ? '&storageRoot=' + encodeURIComponent(ws.storageRoot) : '');
    }

    function loadCollectionsFromDisk() {
        return fetch(config.prefix + '/api/collections' + _collectionsWsQuery())
            .then(function (r) { return r.ok ? r.json() : null; })
            .then(function (data) {
                var fromDisk = (data && Array.isArray(data.collections)) ? data.collections : null;
                var local = loadCollections();

                // An empty response means "this workspace has never saved",
                // which is not the same as "this workspace is empty". The
                // server cannot tell those apart — it only sees a missing
                // file — so the decision is made here, where the local copy
                // is also in hand.
                //
                // #612: without this, a workspace seeded by a template lost
                // that seed on the very next boot, because the empty disk
                // answer was written straight over it. Disk still wins
                // whenever it actually holds something: that is what makes
                // collections survive a browser change or a CLI edit.
                if (fromDisk && (fromDisk.length > 0 || local.length === 0)) {
                    collectionsList = fromDisk;
                    try { localStorage.setItem(wsKey(COLLECTIONS_KEY), JSON.stringify(collectionsList)); } catch { /* ignore */ }
                } else {
                    collectionsList = local;
                    // Push the local state up so the two sides agree from
                    // here on — otherwise every boot re-runs this branch.
                    if (fromDisk && local.length > 0) scheduleCollectionsDiskSync();
                }
            })
            .catch(function () {
                collectionsList = loadCollections();
            });
    }

    function persistCollections() {
        try {
            localStorage.setItem(wsKey(COLLECTIONS_KEY), JSON.stringify(collectionsList));
            markSaved('collections');
        } catch (e) { markSaveFailed('collections', e); }
        scheduleCollectionsDiskSync();
    }

    var _collectionsDiskSyncTimer = null;
    function scheduleCollectionsDiskSync() {
        if (_collectionsDiskSyncTimer) clearTimeout(_collectionsDiskSyncTimer);
        _collectionsDiskSyncTimer = setTimeout(function () {
            _collectionsDiskSyncTimer = null;
            fetch(config.prefix + '/api/collections' + _collectionsWsQuery(), {
                method: 'PUT',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ collections: collectionsList })
            }).catch(function () {});
        }, 400);
    }

    function nextCollectionId() {
        return 'col_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
    }

    function nextCollectionItemId() {
        return 'ci_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
    }

    // #194 — internal flag: when true, createCollection still mutates
    // state but skips the action-log record. Used by undo/redo
    // resolvers (so re-running the inverse doesn't pollute the log)
    // and by any future code that needs to spawn a collection without
    // surfacing it as a user-initiated 'collection-create'.
    var _suppressCollectionCreateLog = false;

    function createCollection(name) {
        var col = {
            id: nextCollectionId(),
            name: name || ('Collection ' + new Date().toLocaleString()),
            items: [],
            createdAt: Date.now()
        };
        collectionsList.push(col);
        persistCollections();
        // #194 — toast the create so the operator gets an immediate
        // confirmation + a 4 s Undo affordance. Mirrors the
        // collection-delete toast at the detail-toolbar Delete button:
        // logAction joins the workbench-wide action log so Ctrl/Cmd+Z
        // works after the toast expires + the Activity drawer surfaces
        // it. We log every entry path (sidebar New, Save-to-Collection,
        // Postman import, flow→collection) because they're all
        // user-initiated; only resolver-driven rehydrate paths flip the
        // suppress flag.
        if (!_suppressCollectionCreateLog && typeof toast === 'function') {
            var _colId = col.id;
            var _colName = col.name || t('collections.unnamed');
            toast(t('collections.created', { name: _colName }), 'info', {
                undo: function () {
                    if (typeof deleteCollection === 'function') deleteCollection(_colId);
                    if (typeof render === 'function') render();
                },
                logAction: {
                    kind: 'collection-create',
                    rail: 'collections',
                    titleKey: 'actionLog.collectionCreated',
                    titleParams: { name: _colName },
                    undoSpec: { collectionId: _colId },
                    // Mirror the collection-create resolver so in-session
                    // Ctrl+Shift+Z restores the collection from
                    // collectionsTrash (where undo just dropped it) right
                    // away instead of waiting for a reload.
                    redo: function () {
                        if (!Array.isArray(collectionsTrash)) return;
                        for (var i = 0; i < collectionsTrash.length; i++) {
                            var entry = collectionsTrash[i];
                            if (!entry || !entry.entry || entry.entry.id !== _colId) continue;
                            if (Array.isArray(collectionsList)
                                && !collectionsList.find(function (c) { return c.id === _colId; })) {
                                var idx = Math.min(entry.originalIdx || collectionsList.length, collectionsList.length);
                                collectionsList.splice(idx, 0, entry.entry);
                                if (typeof persistCollections === 'function') persistCollections();
                            }
                            collectionsTrash.splice(i, 1);
                            if (typeof persistCollectionsTrash === 'function') persistCollectionsTrash();
                            break;
                        }
                        if (typeof render === 'function') render();
                    }
                }
            });
        }
        return col;
    }

    function deleteCollection(id) {
        var idx = collectionsList.findIndex(function (c) { return c.id === id; });
        if (idx < 0) return;
        var removed = collectionsList[idx];
        collectionsList.splice(idx, 1);
        if (collectionManagerSelectedId === id) collectionManagerSelectedId = null;
        persistCollections();
        // Trash hand-off — same shape as the inline-sidebar delete
        // path, so the central deleteCollection() doesn't hard-delete
        // and bypass the "Recently deleted" affordance. The 30-day TTL
        // sweep in prologue still applies; the user sees the entry in
        // the trash section at the bottom of the Collections sidebar.
        if (typeof collectionsTrash !== 'undefined' && removed) {
            collectionsTrash.unshift({
                entry: removed,
                deletedAt: Date.now(),
                originalIdx: idx
            });
            if (typeof persistCollectionsTrash === 'function') persistCollectionsTrash();
        }
    }

    function addToCollection(collectionId, item) {
        var col = collectionsList.find(function (c) { return c.id === collectionId; });
        if (!col) return;
        col.items.push(Object.assign({ id: nextCollectionItemId() }, item));
        persistCollections();
    }

    function removeFromCollection(collectionId, itemId) {
        var col = collectionsList.find(function (c) { return c.id === collectionId; });
        if (!col) return;
        var idx = col.items.findIndex(function (i) { return i.id === itemId; });
        if (idx >= 0) col.items.splice(idx, 1);
        persistCollections();
    }

    function saveCurrentRequestToCollection(collectionId) {
        var S = activeState();
        if (!selectedService || !selectedMethod) return;
        var body = S.requestMessages[0] || '{}';
        var meta = {};
        var metaRows = focusedSurfaceEl().querySelectorAll('.bowire-metadata-row');
        for (var i = 0; i < metaRows.length; i++) {
            var inputs = metaRows[i].querySelectorAll('.bowire-metadata-input');
            if (inputs.length === 2 && inputs[0].value.trim()) {
                meta[inputs[0].value.trim()] = inputs[1].value;
            }
        }
        addToCollection(collectionId, {
            protocol: (selectedService && selectedService.source) || selectedProtocol || 'grpc',
            service: selectedService.name,
            method: selectedMethod.name,
            methodType: selectedMethod.methodType || 'Unary',
            body: body,
            messages: S.requestMessages.slice(),
            metadata: Object.keys(meta).length > 0 ? meta : null,
            serverUrl: (selectedService && selectedService.originUrl) || (serverUrls[0] || null)
        });
        toast(t('collections.saved'), 'success');
    }

    // ---- Console / Log View State ----
    // Chronological ring buffer of all request/response activity. Distinct
    // from history (which is method-centric and persisted) — the console is
    // session-centric and ephemeral. Useful for debugging request sequences,
    // chaining, and watching streams in real time.
    const CONSOLE_MAX = 200;
    let consoleLog = [];          // [{ id, time, type, method, status, durationMs, body, expanded }]
    let consoleOpen = false;
    let consoleNextId = 1;

    // Per-row selection set (entry id → selected). Drives the
    // "Download selected" affordance in the toolbar; selection
    // survives until cleared explicitly or the entry leaves the
    // ring buffer.
    let consoleSelected = new Set();
    // Last clicked row id — anchor for shift-range selection. Stays
    // valid across renders because ids are stable (consoleNextId is
    // monotonic and entries only ever leave the buffer at the head
    // when CONSOLE_MAX trims).
    let consoleSelectionAnchor = null;
    // When true, every new entry pins the view to the bottom (live
    // tail). When the user scrolls up the body, this auto-flips to
    // false so they can read mid-history without the latest entry
    // yanking them away; toggling the pin button at the top of the
    // drawer re-arms auto-scroll.
    let consoleAutoScroll = true;
    // Type-filter — empty Set means "all types". Populated with
    // strings ('request' / 'response' / 'error' / 'channel') by the
    // type pills in the toolbar.
    let consoleTypeFilter = new Set();
    // Time-filter — minutes back from now. 0 = no time filter.
    // Driven by the dropdown ("Last 1 / 5 / 15 / 60 min", "All").
    let consoleTimeFilterMin = 0;
    // Free-text needle that matches against method/status/body of
    // each entry. Composes with the structured chip filters above.
    // Empty string = no text filter.
    let consoleTextFilter = '';
    // Toggle for the filter bar that lives below the drawer header.
    // The funnel button in the header shows/hides the bar; chips
    // and the search input live inside it.
    let consoleFilterBarOpen = false;

    function filteredConsoleLog() {
        var needle = (consoleTextFilter || '').trim().toLowerCase();
        if (consoleTypeFilter.size === 0 && consoleTimeFilterMin === 0 && !needle) return consoleLog;
        var cutoff = consoleTimeFilterMin > 0
            ? Date.now() - consoleTimeFilterMin * 60 * 1000
            : 0;
        return consoleLog.filter(function (e) {
            if (consoleTypeFilter.size > 0 && !consoleTypeFilter.has(e.type)) return false;
            if (cutoff && e.time < cutoff) return false;
            if (needle) {
                // #739 — searched against the resolved text, not the key: the
                // operator types what the row shows them.
                var hayBody = e.bodyKey ? consoleBody(e) : e.body;
                var hay = ((e.method || '') + ' '
                    + consoleStatus(e) + ' '
                    + (e.type || '') + ' '
                    + (typeof hayBody === 'string' ? hayBody : JSON.stringify(hayBody || ''))
                ).toLowerCase();
                if (hay.indexOf(needle) === -1) return false;
            }
            return true;
        });
    }

    /**
     * The console's own text, resolved at paint time (#739).
     *
     * The console is not the action log and does not need its reasoning: nothing
     * here reaches `localStorage` or a `.bww` export, so no language is frozen into
     * anybody's data. What it does need is the other half — the drawer repaints on
     * every draw, so a row written before a language switch can follow it, which a
     * sentence translated at the call site never could.
     *
     * It also cannot be translated at the call site: `consoleEntryClass` reads the
     * status to colour the row, so a German `status` would paint every response
     * amber. The key is the stable thing; the sentence is what a reader sees.
     *
     * An entry with no key — protocol vocabulary like `Streaming`, or a server's own
     * message — renders what it carries, which is what it is for.
     */
    function consoleStatus(entry) {
        if (!entry) return '';
        if (entry.statusKey) return t(entry.statusKey, entry.statusParams || undefined);
        return entry.status || '';
    }

    /** @see consoleStatus — the same rule for the entry's body. */
    function consoleBody(entry) {
        if (!entry) return '';
        if (entry.bodyKey) return t(entry.bodyKey, entry.bodyParams || undefined);
        return entry.body || '';
    }

    // Serialise a list of console entries as a downloadable plain-
    // text log. Each entry becomes "<time> <TYPE> <method> <status>
    // <duration> <body>" on one line; expanded bodies are pretty-
    // printed indented underneath.
    //
    // #739 — the download is a snapshot of what the operator is looking at, so it
    // resolves the same way the rows do: the file reads in the language on screen.
    function serializeConsoleEntries(entries) {
        return entries.map(function (e) {
            var date = new Date(e.time).toISOString();
            var status = consoleStatus(e);
            var rawBody = e.bodyKey ? consoleBody(e) : e.body;
            var line = '[' + date + '] '
                + String(e.type || '').toUpperCase()
                + (e.method ? ' ' + e.method : '')
                + (status ? ' ' + status : '')
                + (typeof e.durationMs === 'number' ? ' ' + e.durationMs + 'ms' : '');
            var body = '';
            if (rawBody) {
                try {
                    var parsed = typeof rawBody === 'string' ? JSON.parse(rawBody) : rawBody;
                    body = JSON.stringify(parsed, null, 2);
                } catch {
                    body = String(rawBody);
                }
            }
            return body ? line + '\n' + body : line;
        }).join('\n\n');
    }

    function downloadConsoleEntries(entries, filename) {
        if (!entries.length) return;
        var blob = new Blob([serializeConsoleEntries(entries)], { type: 'text/plain;charset=utf-8' });
        var url = URL.createObjectURL(blob);
        var a = document.createElement('a');
        a.href = url;
        a.download = filename || ('bowire-console.log');
        document.body.appendChild(a);
        a.click();
        document.body.removeChild(a);
        setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
    }

    function addConsoleEntry(entry) {
        var e = Object.assign({
            id: consoleNextId++,
            time: Date.now(),
            expanded: false
        }, entry);
        consoleLog.push(e);
        if (consoleLog.length > CONSOLE_MAX) {
            consoleLog.splice(0, consoleLog.length - CONSOLE_MAX);
        }
        // Fast-path: when the Console tab is mounted, try to append
        // the new entry in place instead of forcing a full render.
        // This keeps streaming responses from re-rendering the whole
        // workbench on every frame. Falls back to render() when the
        // in-place append misses (e.g. the drawer isn't mounted yet).
        if (consoleOpen && appendConsoleEntry(e)) {
            if (typeof renderConsolePanel === 'function') renderConsolePanel(true);
            return;
        }
        if (consoleOpen && typeof render === 'function') render();
    }

    function clearConsole() {
        consoleLog = [];
        if (typeof render === 'function') render();
    }

    function toggleConsole() {
        consoleOpen = !consoleOpen;
        if (typeof render === 'function') render();
    }

    // ---- Performance Benchmark State ----
    // Repeats a unary call N times and computes latency stats. Sequential or
    // limited concurrency. Each iteration runs through the full pipeline
    // (substitute, auth, fetch) so ${now}/${uuid} regenerate per call and
    // headers are always fresh. Numbers only — no response bodies are kept,
    // so memory stays bounded even for large N.
    let benchmark = {
        running: false,
        cancelled: false,
        total: 0,
        completed: 0,
        success: 0,
        failure: 0,
        durations: [],          // ms per call (success only)
        statusCounts: {},       // status name → count
        // #231 — Per-iteration target labels. Populated by the envelope
        // runner when a 'random' target is picked so the post-run UI
        // can slice percentiles per endpoint. Each entry is an array of
        // labels ('service/method' or 'collection:<id>'/'recording:<id>')
        // for the targets actually invoked on that iteration. Stays
        // empty for legacy (non-envelope) runBenchmark() runs.
        iterationTargets: [],
        // #234 — Per-iteration trace for result-export (CSV / k6-summary
        // / OTLP). Captures the minimum schema both successful and
        // failed iterations need to round-trip into a spreadsheet or
        // a k6 dashboard: when the iteration ran, which target it hit,
        // and what came back. Kept in declaration order (the
        // _runEnvelopePhase workers append as they finish), so the
        // CSV row order is meaningful for time-series scrubbing.
        iterations: [],         // [{ i, target, durationMs, status, pass, ranAt }]
        targetStats: {},        // targetKey → { label, count, errors, durations[], statusCounts{} }
        // #620 — time to first chunk of each successful streamed call;
        // `streamed` says whether any target streamed at all, so a run
        // without streams reports the metric as absent, not as zero.
        firstChunks: [],
        streamed: false,
        startTime: 0,
        endTime: 0,
        config: { n: 100, concurrency: 1 }
    };

    function resetBenchmark(config) {
        benchmark = {
            running: false,
            cancelled: false,
            total: config ? config.n : 0,
            completed: 0,
            success: 0,
            failure: 0,
            durations: [],
            statusCounts: {},
            iterationTargets: [],
            iterations: [],
            targetStats: {},
            firstChunks: [],
            streamed: false,
            startTime: 0,
            endTime: 0,
            config: config || benchmark.config
        };
    }

    function stopBenchmark() {
        benchmark.cancelled = true;
    }

    async function runBenchmark(n, concurrency) {
        var S = activeState();
        if (!selectedMethod || !selectedService) return;
        if (benchmark.running) return;

        // Snapshot the current request body and metadata once. Each iteration
        // re-substitutes so ${now}/${uuid} change per call.
        var bodyTemplates;
        if (S.requestInputMode === 'form' && selectedMethod && selectedMethod.inputType) {
            syncFormToJson();
            bodyTemplates = [S.requestMessages[0] || '{}'];
        } else {
            var editors = $$('.bowire-message-editor', focusedSurfaceEl());
            if (editors.length > 0) {
                bodyTemplates = editors.map(function (e) { return e.value || '{}'; });
            } else {
                var single = $('.bowire-editor', focusedSurfaceEl());
                bodyTemplates = [single ? single.value : '{}'];
            }
        }

        // Snapshot metadata template (with raw values — substituted per call)
        var metadataTemplate = {};
        var rows = $$('.bowire-metadata-row', focusedSurfaceEl());
        for (var ri = 0; ri < rows.length; ri++) {
            var inputs = rows[ri].querySelectorAll('.bowire-metadata-input');
            if (inputs.length === 2 && inputs[0].value.trim()) {
                metadataTemplate[inputs[0].value.trim()] = inputs[1].value;
            }
        }

        var service = selectedService.name;
        var method = selectedMethod.name;
        var fullName = service + '/' + method;
        var protocolId = selectedService.source || selectedProtocol || undefined;
        // Snapshot the invocation URL so each iteration routes to the right
        // host — honours the #253 per-method override, not just originUrl.
        var benchServerUrl = serverUrlForService(selectedService, selectedMethod);

        resetBenchmark({ n: n, concurrency: Math.max(1, Math.min(concurrency, 20)) });
        benchmark.running = true;
        benchmark.startTime = performance.now();
        addConsoleEntry({
            type: 'request', method: fullName, status: 'Benchmark',  // i18n-exempt: status token, and what the row's colour is decided on
            bodyKey: n === 1 ? 'console.body.benchmarkStarting.one' : 'console.body.benchmarkStarting.many',
            bodyParams: { count: n, concurrency: concurrency }
        });
        render();

        var nextIndex = 0;
        async function worker() {
            while (true) {
                if (benchmark.cancelled) return;
                var idx = nextIndex++;
                if (idx >= n) return;

                // Per-call substitution + auth so ${now}/${uuid} are fresh
                var messages = bodyTemplates.map(substituteVars);
                var meta = {};
                for (var k in metadataTemplate) {
                    meta[k] = substituteVars(metadataTemplate[k]);
                }
                meta = await applyAuth(meta);

                var t0 = performance.now();
                try {
                    var result = null;
                    try {
                        result = await bowireInvoke({ serverUrl: benchServerUrl, service: service, method: method, messages: messages, metadata: Object.keys(meta).length > 0 ? meta : null, protocol: protocolId });
                    } catch (callError) {
                        if (!(callError instanceof BowireCallError)) throw callError;
                    }
                    var elapsed = performance.now() - t0;
                    if (!result) {
                        benchmark.failure++;
                        benchmark.statusCounts['Error'] = (benchmark.statusCounts['Error'] || 0) + 1;
                    } else {
                        benchmark.success++;
                        benchmark.durations.push(elapsed);
                        var status = result.status || 'OK';
                        benchmark.statusCounts[status] = (benchmark.statusCounts[status] || 0) + 1;
                    }
                } catch (e) {
                    benchmark.failure++;
                    benchmark.statusCounts['NetworkError'] = (benchmark.statusCounts['NetworkError'] || 0) + 1;
                }
                benchmark.completed++;

                // Throttle re-renders to ~10/s for large runs
                if (benchmark.completed % Math.max(1, Math.floor(n / 50)) === 0 || benchmark.completed === n) {
                    render();
                }
            }
        }

        // Spawn workers
        var workers = [];
        for (var w = 0; w < benchmark.config.concurrency; w++) workers.push(worker());
        await Promise.all(workers);

        benchmark.endTime = performance.now();
        benchmark.running = false;
        var totalMs = benchmark.endTime - benchmark.startTime;
        // v2.2 T3 — legacy live-benchmark runner emits ONE coverage
        // entry per spec. Bucketed as 'ok' when every call succeeded;
        // 'fail' when at least one call failed; 'error' when the run
        // was cancelled mid-flight. Per-iteration entries would
        // flood the ring buffer (a 1000-call benchmark drains the
        // default 500-entry cap from a single run) so we record
        // the aggregate result instead.
        if (typeof safeRecordMethodRun === 'function') {
            var _bmOutcome = benchmark.cancelled ? 'error' :
                (benchmark.failure === 0 ? 'ok' : 'fail');
            safeRecordMethodRun({
                service: service, method: method, source: 'benchmark',
                startedAt: Date.now() - Math.round(totalMs),
                durationMs: Math.round(totalMs),
                outcome: _bmOutcome,
                errorMessage: benchmark.failure > 0
                    ? (benchmark.failure + ' of ' + n + ' calls failed') : null
            });
        }
        addConsoleEntry({
            type: 'response',
            method: fullName,
            status: benchmark.cancelled ? 'Cancelled' : undefined,  // i18n-exempt: status token, and what the row's colour is decided on
            statusKey: benchmark.cancelled ? undefined : 'console.status.benchmarkComplete',
            durationMs: Math.round(totalMs),
            bodyKey: 'console.body.benchmarkOutcome',
            bodyParams: { ok: benchmark.success, failed: benchmark.failure }
        });
        render();
    }

    function computeBenchmarkStats() {
        if (benchmark.durations.length === 0) return null;
        var sorted = benchmark.durations.slice().sort(function (a, b) { return a - b; });
        function percentile(p) {
            if (sorted.length === 0) return 0;
            var idx = Math.ceil((p / 100) * sorted.length) - 1;
            return sorted[Math.max(0, Math.min(idx, sorted.length - 1))];
        }
        var sum = 0;
        for (var i = 0; i < sorted.length; i++) sum += sorted[i];
        var totalSec = (benchmark.endTime - benchmark.startTime) / 1000;
        return {
            count: sorted.length,
            min: sorted[0],
            max: sorted[sorted.length - 1],
            avg: sum / sorted.length,
            p50: percentile(50),
            p90: percentile(90),
            p95: percentile(95),
            p99: percentile(99),
            throughput: totalSec > 0 ? (sorted.length / totalSec) : 0,
            totalSeconds: totalSec,
            ttfc: benchmark.streamed ? computeFirstChunkStats(benchmark.firstChunks) : null
        };
    }

    // #620 — time-to-first-chunk statistics over a run's streamed calls,
    // nearest-rank like the latency ones (and BowireBenchmarkStats).
    function computeFirstChunkStats(samples) {
        var sorted = (samples || []).slice().sort(function (a, b) { return a - b; });
        function percentile(p) {
            if (sorted.length === 0) return 0;
            var idx = Math.ceil((p / 100) * sorted.length) - 1;
            return sorted[Math.max(0, Math.min(idx, sorted.length - 1))];
        }
        var sum = 0;
        for (var i = 0; i < sorted.length; i++) sum += sorted[i];
        return {
            count: sorted.length,
            min: sorted.length > 0 ? sorted[0] : 0,
            max: sorted.length > 0 ? sorted[sorted.length - 1] : 0,
            avg: sorted.length > 0 ? sum / sorted.length : 0,
            p50: percentile(50),
            p90: percentile(90),
            p95: percentile(95),
            p99: percentile(99)
        };
    }

    // ---- #131 Benchmarks rail-mode state ----
    // Per-workspace list of saved benchmark specs + their last result.
    // Hydrated lazily in loadBenchmarks() (benchmarks.js). The legacy
    // `benchmark` object above stays as the live-run scratchpad for the
    // in-progress execution; once a run completes the renderer copies
    // the relevant fields onto the spec's `lastRun` property and the
    // scratchpad resets.
    let benchmarksList = null;       // null = not yet loaded; [] = loaded, empty

    // ---- #125 Phase 4 — secret.* + ai.* source-prefix state ----
    //
    // secrets: in-memory Map per workspace, populated through the
    // Workspace-detail Settings section. Phase 4 is intentionally
    // session-local — no disk plaintext until Phase 5 wraps an
    // OS-keyring (Windows Credential Manager / macOS Keychain /
    // libsecret). The map carries names → values; the resolver
    // surfaces the real value to the request pipeline but the chip
    // renders masked, and recording / export sanitisers replace the
    // value with '***' before it leaves the workbench.
    //
    // ai-cache: a session-scoped Object keyed by the full `ai.<path>`
    // reference. prefetchAiVars(template) scans the template once
    // before send-time, calls sendChat with a short prompt
    // ("suggest a value for X in context Y"), parses the answer and
    // writes the cache. substituteVars then returns the cached value
    // synchronously the same way it does for env vars.
    var _workspaceSecrets = {};      // workspaceId → { name → value }
    var _envSecrets = {};            // envId → { name → value } (session-only, per Environment)
    var _aiVarsCache = {};           // 'ai.NAME' → resolved value (string)
    var _aiVarsInflight = {};        // 'ai.NAME' → Promise (dedup concurrent prefetches)
    // #208 Phase 5 — OS-keyring source. Same session-cache shape as the
    // ai.* vars: prefetchKeyringVars(template) scans the template for
    // {{keyring.service/account}} refs before send-time and POSTs them
    // to /api/vars/keyring (which reads Windows Credential Manager /
    // macOS Keychain / libsecret via the optional Kuestenlogik.Bowire.
    // Keyring package). substituteVars then reads the cache synchronously.
    // Keyed by the full prefix-stripped ref ('service/account'). Never
    // persisted — cleared on reload like secrets, and scrubbed to '***'
    // at every export boundary.
    var _keyringVarsCache = {};      // 'service/account' → resolved value (string)
    var _keyringVarsInflight = {};   // 'service/account' → Promise (dedup)

    function getWorkspaceSecrets(workspaceId) {
        var id = workspaceId || activeWorkspaceId;
        if (!id) return {};
        return _workspaceSecrets[id] || (_workspaceSecrets[id] = {});
    }
    function setWorkspaceSecret(name, value, workspaceId) {
        var bag = getWorkspaceSecrets(workspaceId);
        if (value === null || value === undefined || value === '') delete bag[name];
        else bag[name] = String(value);
    }
    function listWorkspaceSecrets(workspaceId) {
        return Object.keys(getWorkspaceSecrets(workspaceId));
    }
    // Per-Environment secrets. Same shape as workspace secrets (session-
    // only Map, masked in UI, sanitised on export) but keyed by env id.
    // Resolver looks here first (active env), then falls through to the
    // workspace-level bag so a workspace secret stays the baseline and
    // the env can override or add its own.
    function getEnvSecrets(envId) {
        if (!envId) return {};
        return _envSecrets[envId] || (_envSecrets[envId] = {});
    }
    function setEnvSecret(envId, name, value) {
        if (!envId) return;
        var bag = getEnvSecrets(envId);
        if (value === null || value === undefined || value === '') delete bag[name];
        else bag[name] = String(value);
    }
    function listEnvSecrets(envId) {
        return Object.keys(getEnvSecrets(envId));
    }
    function resolveSecret(name) {
        var envId = (typeof getActiveEnvId === 'function') ? getActiveEnvId() : null;
        if (envId) {
            var envBag = getEnvSecrets(envId);
            if (Object.prototype.hasOwnProperty.call(envBag, name)) return envBag[name];
        }
        var wsBag = getWorkspaceSecrets();
        return Object.prototype.hasOwnProperty.call(wsBag, name) ? wsBag[name] : null;
    }
    function resolveAiVar(key) {
        // key is the full prefix-stripped name, e.g. 'next_pet_id'.
        // Cache lookup uses the unprefixed key.
        return Object.prototype.hasOwnProperty.call(_aiVarsCache, key)
            ? _aiVarsCache[key] : null;
    }
    function clearAiVarsCache() { _aiVarsCache = {}; _aiVarsInflight = {}; }

    // #208 Phase 5 — OS-keyring resolver + prefetch. resolveKeyringVar is
    // the synchronous cache read substituteVars calls; prefetchKeyringVars
    // is the async populate that runs before send-time (mirrors
    // prefetchAiVars). The read only ever fires for refs a template
    // literally contains, so the OS store is touched on-demand, never
    // enumerated.
    function resolveKeyringVar(ref) {
        // ref is the full prefix-stripped reference, e.g. 'github.com/deploy-bot'.
        return Object.prototype.hasOwnProperty.call(_keyringVarsCache, ref)
            ? _keyringVarsCache[ref] : null;
    }
    function clearKeyringVarsCache() { _keyringVarsCache = {}; _keyringVarsInflight = {}; }
    if (typeof window !== 'undefined') window.bowirePrefetchKeyringVars = function (list) { return prefetchKeyringVars(list); };

    async function prefetchKeyringVars(templates) {
        // Gated on the keyring module being installed + enabled — a host
        // that doesn't reference Kuestenlogik.Bowire.Keyring (or an
        // operator who switched it off) never issues the call.
        if (typeof isModuleEnabled === 'function' && !isModuleEnabled('keyring')) return;
        if (typeof templates === 'string') templates = [templates];
        if (!Array.isArray(templates) || templates.length === 0) return;

        // Scan both placeholder forms the resolver understands so
        // ${keyring.…} resolves in the workbench too, not only {{keyring.…}}.
        var refs = new Set();
        var reCurly = /\{\{\s*keyring\.([^}\s]+)\s*\}\}/g;
        var reDollar = /\$\{\s*keyring\.([^}\s]+)\s*\}/g;
        templates.forEach(function (tpl) {
            if (typeof tpl !== 'string') return;
            var m;
            while ((m = reCurly.exec(tpl)) !== null) { refs.add(m[1]); }
            while ((m = reDollar.exec(tpl)) !== null) { refs.add(m[1]); }
        });
        if (refs.size === 0) return;

        // Only ask for refs not already cached / not already in flight.
        var wanted = [];
        refs.forEach(function (ref) {
            if (resolveKeyringVar(ref) !== null) return;
            if (_keyringVarsInflight[ref]) return;
            wanted.push(ref);
        });
        if (wanted.length === 0) {
            // Still await any in-flight prefetches for the referenced refs.
            var waiting = [];
            refs.forEach(function (ref) {
                if (_keyringVarsInflight[ref]) waiting.push(_keyringVarsInflight[ref]);
            });
            await Promise.all(waiting);
            return;
        }

        // One batch call for every wanted ref. Register the shared promise
        // against each ref so a concurrent send dedups against it.
        var batch = fetch(config.prefix + '/api/vars/keyring', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ refs: wanted })
        }).then(function (resp) {
            return resp.ok ? resp.json() : null;
        }).then(function (data) {
            if (!data || !data.enabled || !data.values) return;
            for (var ref in data.values) {
                if (Object.prototype.hasOwnProperty.call(data.values, ref)) {
                    _keyringVarsCache[ref] = String(data.values[ref]);
                }
            }
        }).catch(function () {
            // Leave cache unset; substituteVars returns the placeholder and
            // the operator sees the unresolved {{keyring.…}} in the request.
        }).finally(function () {
            wanted.forEach(function (ref) { delete _keyringVarsInflight[ref]; });
        });
        wanted.forEach(function (ref) { _keyringVarsInflight[ref] = batch; });
        await batch;
    }

    // #682 — secret stores: {{vault.secret/app#token}}, {{awssm.…}}, and
    // whichever other store the host has a package for. Same session-cache
    // shape as the keyring: prefetchSecretSourceVars(templates) reads the
    // references a request names from /api/v1/secrets:resolve before a send,
    // and substituteVars reads the cache synchronously. Keyed by the full
    // reference ('vault.secret/app#token'). Never persisted, and scrubbed to
    // '***' at every export boundary. The prefixes come from the host's
    // /api/v1/secret-sources, so a store the host does not know is no secret.
    var _secretSourceCache = {};       // 'vault.secret/app#token' → value
    var _secretSourceInflight = {};    // full reference → Promise (dedup)
    var _secretSourceReported = {};    // full reference → true once its error was shown
    var _secretSourcePrefixes = [];    // e.g. ['akv', 'awssm', 'vault']
    var _secretSourcePrefixesLoad = null;

    function _escapeSecretPrefix(p) { return String(p).replace(/[.*+?^${}()|[\]\\]/g, '\\$&'); }

    // The reference prefixes no export may resolve into its text: workspace
    // secrets, keyring entries and every secret store, as a regex alternation.
    function secretRefPrefixPattern() {
        return ['secret', 'keyring'].concat(_secretSourcePrefixes).map(_escapeSecretPrefix).join('|');
    }
    function isSecretSourceKey(key) {
        var dot = typeof key === 'string' ? key.indexOf('.') : -1;
        return dot > 0 && _secretSourcePrefixes.indexOf(key.substring(0, dot)) >= 0;
    }
    function resolveSecretSourceVar(key) {
        return Object.prototype.hasOwnProperty.call(_secretSourceCache, key)
            ? _secretSourceCache[key] : null;
    }
    function clearSecretSourceCache() { _secretSourceCache = {}; _secretSourceInflight = {}; _secretSourceReported = {}; }

    // The host's secret-store prefixes, every page of them, once per session.
    function loadSecretSourcePrefixes() {
        if (typeof isModuleEnabled === 'function' && !isModuleEnabled('secret-sources')) return Promise.resolve([]);
        if (_secretSourcePrefixesLoad) return _secretSourcePrefixesLoad;
        _secretSourcePrefixesLoad = (async function () {
            var found = [];
            var token = '';
            do {
                var url = config.prefix + '/api/v1/secret-sources?pageSize=100'
                    + (token ? '&pageToken=' + encodeURIComponent(token) : '');
                var resp = await fetch(url);
                if (!resp.ok) throw new Error('secret-sources ' + resp.status);
                var data = await resp.json();
                (data.sources || []).forEach(function (src) { if (src && src.prefix) found.push(src.prefix); });
                token = data.nextPageToken || '';
            } while (token);
            _secretSourcePrefixes = found;
            return found;
        })().catch(function () {
            // Try again on the next send rather than never.
            _secretSourcePrefixesLoad = null;
            return [];
        });
        return _secretSourcePrefixesLoad;
    }
    if (typeof window !== 'undefined') window.bowirePrefetchSecretSourceVars = function (list) { return prefetchSecretSourceVars(list); };

    async function prefetchSecretSourceVars(templates) {
        if (typeof isModuleEnabled === 'function' && !isModuleEnabled('secret-sources')) return;
        if (typeof templates === 'string') templates = [templates];
        if (!Array.isArray(templates) || templates.length === 0) return;
        if (!templates.some(function (tpl) { return typeof tpl === 'string' && (tpl.indexOf('{{') >= 0 || tpl.indexOf('${') >= 0); })) return;

        var prefixes = await loadSecretSourcePrefixes();
        if (!prefixes || prefixes.length === 0) return;
        var alt = prefixes.map(_escapeSecretPrefix).join('|');
        var re = new RegExp('\\{\\{\\s*((?:' + alt + ')\\.[^}\\s]+)\\s*\\}\\}|\\$\\{\\s*((?:' + alt + ')\\.[^}\\s]+)\\s*\\}', 'g'); // i18n-exempt: regex source
        var keys = new Set();
        templates.forEach(function (tpl) {
            if (typeof tpl !== 'string') return;
            var m;
            re.lastIndex = 0;
            while ((m = re.exec(tpl)) !== null) keys.add(m[1] || m[2]);
        });
        if (keys.size === 0) return;

        var wanted = [];
        var waiting = [];
        keys.forEach(function (key) {
            if (resolveSecretSourceVar(key) !== null) return;
            if (_secretSourceInflight[key]) { waiting.push(_secretSourceInflight[key]); return; }
            wanted.push(key);
        });

        // The service reads at most 100 references a call.
        for (var i = 0; i < wanted.length; i += 100) {
            var chunk = wanted.slice(i, i + 100);
            var batch = fetch(config.prefix + '/api/v1/secrets:resolve', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ references: chunk })
            }).then(function (resp) {
                return resp.ok ? resp.json() : null;
            }).then(function (data) {
                if (!data) return;
                var values = data.values || {};
                for (var key in values) {
                    if (Object.prototype.hasOwnProperty.call(values, key)) _secretSourceCache[key] = String(values[key]);
                }
                // A reference that could not be read stays a placeholder;
                // say why once, naming the package to install where one is missing.
                var errors = data.errors || {};
                for (var ek in errors) {
                    if (!Object.prototype.hasOwnProperty.call(errors, ek) || _secretSourceReported[ek]) continue;
                    _secretSourceReported[ek] = true;
                    if (typeof toast === 'function') toast('{{' + ek + '}}: ' + errors[ek], 'error');
                }
            }).catch(function () {
                // Leave the cache unset; the placeholder shows in the request.
            }).finally((function (keysOfChunk) {
                return function () { keysOfChunk.forEach(function (key) { delete _secretSourceInflight[key]; }); };
            })(chunk));
            chunk.forEach(function (key) { _secretSourceInflight[key] = batch; });
            waiting.push(batch);
        }
        await Promise.all(waiting);
    }

    // #125 Phase 4 — secret sanitiser. Walk a JSON-serialisable value
    // and replace any string occurrence of a current secret's value
    // with '***'. Used at every export boundary (recording step disk
    // write, recording export download, mock response capture). The
    // resolver hands the real value to the upstream request but the
    // captured response shouldn't carry it back in plaintext (an API
    // that echoes the auth header in a debug field would otherwise
    // leak it into the recording).
    //
    // Skip-cheap path: if the workspace has no secrets, return the
    // value untouched. Otherwise walk recursively. The replace is
    // string-contains, not key-aware — we don't know which fields
    // can carry the value, so we treat every string as suspect.
    function sanitiseForExport(value) {
        var bag = (typeof getWorkspaceSecrets === 'function')
            ? getWorkspaceSecrets() : {};
        var values = [];
        for (var k in bag) {
            if (Object.prototype.hasOwnProperty.call(bag, k) && bag[k]) {
                values.push(bag[k]);
            }
        }
        // #208 Phase 5 — keyring-resolved values are just as sensitive as
        // workspace secrets, so any that were fetched this session get the
        // same '***' scrub before a recording / export leaves the workbench.
        for (var kr in _keyringVarsCache) {
            if (Object.prototype.hasOwnProperty.call(_keyringVarsCache, kr) && _keyringVarsCache[kr]) {
                values.push(_keyringVarsCache[kr]);
            }
        }
        // #682 — so are the values read from a secret store.
        for (var sk in _secretSourceCache) {
            if (Object.prototype.hasOwnProperty.call(_secretSourceCache, sk) && _secretSourceCache[sk]) {
                values.push(_secretSourceCache[sk]);
            }
        }
        if (values.length === 0) return value;
        return _walkAndReplace(value, values);
    }

    function _walkAndReplace(value, secretValues) {
        if (value === null || value === undefined) return value;
        var kind = typeof value;
        if (kind === 'string') {
            var out = value;
            for (var i = 0; i < secretValues.length; i++) {
                if (out.indexOf(secretValues[i]) !== -1) {
                    out = out.split(secretValues[i]).join('***');
                }
            }
            return out;
        }
        if (kind !== 'object') return value;
        if (Array.isArray(value)) {
            return value.map(function (v) { return _walkAndReplace(v, secretValues); });
        }
        var copy = {};
        for (var k in value) {
            if (Object.prototype.hasOwnProperty.call(value, k)) {
                copy[k] = _walkAndReplace(value[k], secretValues);
            }
        }
        return copy;
    }
    let benchmarksSelectedId = null;
    let benchmarkActiveSpecId = null; // spec currently running, if any
    // #362 — sidebar search + sort state (session-only search).
    let benchmarksSearchQuery = '';
    let benchmarksSortBy = '';
    // #233 — diff banner expand state. Keyed by spec id so collapsing
    // one envelope's banner doesn't bleed into another when the
    // operator hops between specs. Session-local — the next reload
    // collapses every banner so the operator doesn't pay last
    // session's expand cost on first paint.
    let benchmarkDiffBannerExpanded = {};

    // ---- Request Chaining State ----
    // Holds the parsed JSON of the last successful response so subsequent
    // requests can reference its fields via ${response.path.to.field}.
    // Streaming and channel methods overwrite with each received message
    // (last message wins). Reset on page reload — never persisted to disk
    // because responses can contain tokens or other secrets.
    let lastResponseJson = null;

    function captureResponse(rawText) {
        if (typeof rawText !== 'string' || !rawText) return;
        try { lastResponseJson = JSON.parse(rawText); }
        catch { lastResponseJson = rawText; }
    }

    function captureResponseValue(value) {
        // For pre-parsed objects (e.g. SSE event payloads)
        if (value === null || value === undefined) return;
        lastResponseJson = value;
    }

    /**
     * Resolve a path against an arbitrary JSON value: the short form
     * (items.0.id) or JSONPath from `$` (#676, json-path.js). Returns the
     * value, an array of the matches for a path that can select several,
     * or undefined when nothing matches or the path does not parse.
     */
    function walkJsonPath(value, path) {
        if (value == null) return undefined;
        if (!path) return value;
        try {
            var r = bowireJsonPathResolve(value, path);
            return r.found ? r.value : undefined;
        } catch (e) {
            return undefined;
        }
    }

    function resolveResponseVar(path) {
        if (lastResponseJson == null) return null;
        var v = walkJsonPath(lastResponseJson, path);
        if (v === undefined) return null;
        if (v === null) return 'null';
        if (typeof v === 'object') return JSON.stringify(v);
        return String(v);
    }

