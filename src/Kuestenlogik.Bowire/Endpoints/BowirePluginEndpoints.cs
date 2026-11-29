// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Plugins;
using Kuestenlogik.Bowire.Semantics.Extensions;
using Kuestenlogik.Bowire.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Kuestenlogik.Bowire.Projects;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// Plugin marketplace endpoints — list installed plugins and search
/// NuGet for available ones. Installation runs the <c>dotnet tool</c>
/// flow server-side (same as <c>bowire plugin install</c> CLI).
///
/// These endpoints power the in-UI plugin browser so users can
/// discover and install protocol plugins without leaving Bowire.
/// </summary>
internal static class BowirePluginEndpoints
{
    // Was BowirePaths.Resolve(Data, "plugins") — correct for the default
    // and blind to `Bowire:PluginDir`, which is how a host started with
    // --plugin-dir X ended up listing a directory it does not load from
    // (#549). BowirePluginRoot still falls through to that resolve.
    private static string PluginDir => BowirePluginRoot.Current;

    public static IEndpointRouteBuilder MapBowirePluginEndpoints(
        this IEndpointRouteBuilder endpoints, string basePath)
    {
        // List every plugin Bowire knows about — sibling-installed
        // (writable under ~/.bowire/plugins/) and bundled (shipped
        // inside the bowire tool itself, read-only). Each entry
        // carries `source: "sibling" | "bundled"` so the UI can
        // surface both in one list but disable the lifecycle buttons
        // on the bundled half — they're only updated by re-running
        // `dotnet tool update -g Kuestenlogik.Bowire.Tool` (or the
        // package-manager equivalent).
        endpoints.MapGet($"{basePath}/api/plugins", () =>
        {
            var plugins = new List<object>();

            // #167 — Build an assembly-name → IBowireProtocol[] map up
            // front so both the sibling and bundled paths can enrich
            // every plugin row with the protocol's user-facing
            // DisplayName + Description without re-walking the
            // registry per row.
            var registry = BowireEndpointHelpers.GetRegistry();
            var byAssembly = registry.Protocols
                .Where(p => p is not null)
                .GroupBy(p => p.GetType().Assembly.GetName().Name ?? "",
                    StringComparer.OrdinalIgnoreCase)
                .Where(g => !string.IsNullOrEmpty(g.Key))
                .ToDictionary(
                    g => g.Key,
                    g => g.ToList(),
                    StringComparer.OrdinalIgnoreCase);

            // #691 — descriptionKey travels beside description so the
            // workbench can translate it. The key is taken from the same
            // protocol the description came from, not the first one that
            // has any key: an assembly contributing two protocols would
            // otherwise pair one's key with the other's text.
            static (string displayName, string description, string descriptionKey) DescribeAssembly(
                string packageId, IReadOnlyDictionary<string, List<IBowireProtocol>> map)
            {
                if (!map.TryGetValue(packageId, out var list) || list.Count == 0)
                    return ("", "", "");
                var names = list.Select(p => p.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.Ordinal).ToArray();
                var displayName = string.Join(" / ", names);
                var described = list.FirstOrDefault(p => !string.IsNullOrEmpty(p.Description));
                return (displayName,
                    described?.Description ?? "",
                    described?.DescriptionKey ?? "");
            }

            // ---- Sibling plugins (writable, lifecycle-acted-on) ----
            // Same plugin-dir walk the original endpoint did, but each
            // entry gets source="sibling" so the merged view can
            // distinguish them. plugin.json may carry displayName /
            // description fields directly — when present they win;
            // otherwise we fall back to the in-process registry lookup
            // by assembly name (same as bundled plugins) so first-party
            // ones with a published manifest still get nice labels.
            // Both tiers, user first, one row per package id (#28 Phase D).
            // A machine-wide plugin this host loads has to appear, or the
            // list stops describing what is running; the overlay rule lives
            // in EnumeratePackages so a locally installed copy replaces the
            // machine-wide one rather than appearing beside it.
            foreach (var (dir, _, pluginTier) in BowirePluginRoot.EnumeratePackages())
            {
                {
                    var metaPath = Path.Combine(dir, "plugin.json");
                    string siblingPackageId;
                    Dictionary<string, object?> dict;
                    if (File.Exists(metaPath))
                    {
                        try
                        {
                            var json = File.ReadAllText(metaPath);
                            var meta = JsonSerializer.Deserialize<JsonElement>(json);
                            dict = meta.EnumerateObject()
                                .ToDictionary(p => p.Name, p => (object?)p.Value);
                        }
                        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                        {
                            // Skip plugin directories with corrupt / unreadable
                            // plugin.json — the next iteration picks up the
                            // healthy ones.
                            _ = ex;
                            continue;
                        }
                        siblingPackageId = dict.TryGetValue("packageId", out var sidVal) && sidVal is JsonElement se
                            ? se.GetString() ?? Path.GetFileName(dir)
                            : Path.GetFileName(dir);
                    }
                    else
                    {
                        siblingPackageId = Path.GetFileName(dir);
                        dict = new Dictionary<string, object?>
                        {
                            ["packageId"] = siblingPackageId,
                            ["version"] = "unknown",
                            ["files"] = Directory.GetFiles(dir, "*.dll").Length,
                        };
                    }
                    static bool IsMissingOrEmptyString(IDictionary<string, object?> d, string key)
                    {
                        if (!d.TryGetValue(key, out var v) || v is null) return true;
                        if (v is JsonElement je && je.ValueKind == JsonValueKind.String)
                            return string.IsNullOrEmpty(je.GetString());
                        if (v is JsonElement js && js.ValueKind == JsonValueKind.Null) return true;
                        return v is string sv && string.IsNullOrEmpty(sv);
                    }
                    if (IsMissingOrEmptyString(dict, "displayName"))
                    {
                        var (dn, _, _) = DescribeAssembly(siblingPackageId, byAssembly);
                        if (!string.IsNullOrEmpty(dn)) dict["displayName"] = dn;
                    }
                    if (IsMissingOrEmptyString(dict, "description"))
                    {
                        var (_, de, dk) = DescribeAssembly(siblingPackageId, byAssembly);
                        if (!string.IsNullOrEmpty(de)) dict["description"] = de;
                        // #691 — only when the description came from the
                        // registry too. A plugin.json that carries its own
                        // description has no catalogue key for it.
                        if (!string.IsNullOrEmpty(de) && !string.IsNullOrEmpty(dk))
                            dict["descriptionKey"] = dk;
                    }
                    dict["source"] = "sibling";
                    // Which tier it came from (#28 Phase D). The UI needs it
                    // to explain why a plugin has no Uninstall button: a
                    // machine-wide one is an administrator's to remove, and
                    // offering the action anyway would produce a permission
                    // error where a sentence belongs.
                    dict["tier"] = pluginTier == BowirePluginTier.Machine ? "machine" : "user";
                    plugins.Add(dict);
                }
            }

            // ---- Bundled plugins (read-only, shipped in the tool) ----
            // Walk the loaded AppDomain assemblies for anything named
            // Kuestenlogik.Bowire.Protocol.* / Extension.* — those are
            // the in-process plugins the host carries. Version comes
            // from AssemblyInformationalVersion (set by the tool's
            // release pipeline); falls back to AssemblyVersion.
            var siblingIds = new HashSet<string>(
                plugins.Select(p =>
                {
                    if (p is IDictionary<string, object?> d &&
                        d.TryGetValue("packageId", out var v))
                    {
                        return v?.ToString() ?? "";
                    }
                    return "";
                }).Where(s => !string.IsNullOrEmpty(s)),
                StringComparer.OrdinalIgnoreCase);

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var name = asm.GetName().Name;
                if (string.IsNullOrEmpty(name)) continue;
                if (!IsBowirePluginAssemblyName(name)) continue;
                if (siblingIds.Contains(name)) continue; // sibling overrides bundled if both present

                var infoVersion = asm
                    .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                    .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                    .FirstOrDefault()
                    ?.InformationalVersion;
                var version = infoVersion ?? asm.GetName().Version?.ToString() ?? "unknown";
                // AssemblyInformationalVersion sometimes carries SourceLink build
                // metadata (e.g. "1.5.1+abc1234"); strip after '+' for display.
                var plus = version.IndexOf('+', StringComparison.Ordinal);
                if (plus > 0) version = version[..plus];

                var (displayName, description, descriptionKey) = DescribeAssembly(name, byAssembly);
                plugins.Add(new
                {
                    packageId = name,
                    displayName,
                    description,
                    descriptionKey,
                    version,
                    source = "bundled",
                });
            }

            // Extensions list. The Settings → Plugins page renders
            // protocols above and UI extensions below; piggybacking on the
            // same /api/plugins round-trip keeps the page responsive
            // without bolting on a second fetch. The extension registry
            // is the same cached snapshot the /api/ui/extensions endpoint
            // serves, so no extra assembly sweep here.
            //
            // Each row carries id + the kinds it claims + capability
            // strings the JS side can render straight into pills. We
            // intentionally pick a flat shape rather than nesting under
            // the plugin row — extensions and protocol plugins are
            // orthogonal (a single nupkg can ship both), and the
            // operator-facing page treats them as two stacked sections.
            var extensionRegistry = BowireSemanticsEndpoints.GetExtensionRegistry();
            var extensionRows = new List<object>(extensionRegistry.UiExtensions.Count);
            foreach (var ext in extensionRegistry.UiExtensions)
            {
                var asm = extensionRegistry.GetDeclaringAssembly(ext.Id);
                var packageId = asm?.GetName().Name ?? "";
                extensionRows.Add(new
                {
                    id = ext.Id,
                    packageId,
                    bowireApi = ext.BowireApiRange,
                    kinds = ext.Kinds,
                    capabilities = BowireSemanticsEndpoints.CapabilitiesToStrings(ext.Capabilities),
                });
            }

            // pluginDir travels with the listing so the UI can name the
            // directory these rows came from instead of asserting the
            // default. The whole confusion in #549 was a list that looked
            // right while describing somewhere else.
            return Results.Ok(new
            {
                plugins,
                extensions = extensionRows,
                pluginDir = PluginDir,
                pluginDirConfigured = BowirePluginRoot.IsConfigured,
            });
        }).ExcludeFromDescription();

        // Search NuGet for Bowire plugins
        endpoints.MapGet($"{basePath}/api/plugins/search", async (HttpContext ctx) =>
        {
            var query = ctx.Request.Query["q"].ToString();
            // Default search: look for the bowire-plugin tag so both
            // official and third-party plugins are discoverable. Users
            // can override with a custom query string.
            if (string.IsNullOrWhiteSpace(query)) query = "tags:bowire-plugin";

            using var http = new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            try
            {
                // NuGet v3 search supports packageType filter — use it
                // when available so only BowirePlugin-typed packages
                // appear. Falls back to tag-based search otherwise.
                var nugetUrl = $"https://api-v2v3search-0.nuget.org/query?q={Uri.EscapeDataString(query)}&take=20&prerelease=false&packageType=BowirePlugin";
                var resp = await http.GetStringAsync(new Uri(nugetUrl));
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(resp);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException)
            {
                // NuGet search-feed transport: HTTP failure, timeout,
                // client disconnect.
                ctx.Response.StatusCode = 502;
                ctx.Response.ContentType = "application/problem+json";
                await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    type = "urn:bowire:plugin:search-failed",
                    title = "Plugin feed search failed",
                    status = 502,
                    detail = ex.Message,
                    instance = "/api/plugins/search"
                }));
            }
        }).ExcludeFromDescription();

        // Plugin load health — surfaces the PluginLoadResult set the
        // loader produced at startup. Operators looking at "0 services"
        // can hit this endpoint to see WHY a sibling plugin failed
        // (contract major mismatch after a tool update, manifest
        // missing, etc.) instead of debugging in the dark. Empty
        // array before the first LoadPlugins call (no plugin dir
        // configured / no plugins installed).
        endpoints.MapGet($"{basePath}/api/plugins/health", () =>
        {
            var latest = PluginLoading.PluginLoadResultStore.Latest;
            var entries = latest.Select(r => new
            {
                packageId = r.PackageId,
                directory = r.DirectoryPath,
                status = r.Status.ToString(),
                errorMessage = r.ErrorMessage,
            }).ToArray();

            // Lifecycle status for every protocol currently visible to
            // the host — "active" when in the live registry, "disabled"
            // when sitting in the runtime DisabledPlugins store, "errored"
            // when the loader recorded a non-Loaded status for the same
            // package id. The frontend keys on plugin id so the same row
            // can render the load-result + the runtime-disabled badge
            // without two round-trips.
            var registry = BowireEndpointHelpers.GetRegistry();
            var disabled = BowireDisabledPluginsStore.Snapshot();
            // #638 — the caller's own preference, which is a different thing
            // from `disabled`: that one unloaded the plugin for everybody,
            // this one only says who wants to look at it. It rides along on
            // the row rather than filtering the list, so the rail can offer
            // a way back.
            var hidden = BowireHiddenProtocolsStore.Snapshot();
            var loaderById = latest
                .GroupBy(r => r.PackageId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var lifecycleRows = new List<object>();
            foreach (var protocol in registry.Protocols)
            {
                lifecycleRows.Add(new
                {
                    id = protocol.Id,
                    name = protocol.Name,
                    lifecycle = disabled.Contains(protocol.Id) ? "disabled" : "active",
                    hidden = hidden.Contains(protocol.Id),
                });
            }
            foreach (var id in disabled)
            {
                if (registry.GetById(id) is not null) continue;
                lifecycleRows.Add(new
                {
                    id,
                    name = id,
                    lifecycle = "disabled",
                    hidden = hidden.Contains(id),
                });
            }
            foreach (var (packageId, result) in loaderById)
            {
                if (result.Status == PluginLoading.PluginLoadStatus.Loaded ||
                    result.Status == PluginLoading.PluginLoadStatus.AlreadyLoaded)
                    continue;
                // Loader failed before the protocol could be discovered —
                // surface it as "errored" so the UI can still render a
                // row for the operator to act on.
                lifecycleRows.Add(new
                {
                    id = packageId,
                    name = packageId,
                    lifecycle = "errored",
                    hidden = hidden.Contains(packageId),
                });
            }

            return Results.Ok(new { plugins = entries, lifecycle = lifecycleRows });
        }).ExcludeFromDescription();

        // List the protocol ids currently registered in the
        // BowireProtocolRegistry — what the in-process replay path
        // can actually dispatch to. Distinct from /api/plugins (which
        // walks the plugins dir): a package can be installed but not
        // loaded if a previous restart picked it up. The recording
        // manager diffs the recording's protocols against this list
        // so it can pop a "missing plugins" modal before replay starts.
        // The catalog map lets the modal offer an install command for
        // every protocol Bowire knows about without duplicating the
        // hardcoded protocol→package mapping on the JS side.
        endpoints.MapGet($"{basePath}/api/plugins/protocols", () =>
        {
            var registry = BowireEndpointHelpers.GetRegistry();
            var loaded = registry.Protocols
                .Select(p => p.Id)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var catalog = PluginLoading.PluginPackageMap.Snapshot();
            return Results.Ok(new { loaded, catalog });
        }).ExcludeFromDescription();

        // Install a plugin (runs dotnet nuget download + extract)

        endpoints.MapPost($"{basePath}/api/plugins/install", async (HttpContext ctx) =>
        {
            // #636 — this downloads a package and puts assemblies where the
            // next start loads them into the server process, sharing the
            // host's own Kuestenlogik.Bowire* and System.* identities with
            // them. On a shared install that is code execution as the server,
            // reachable by the least-privileged identity on it.
            if (BowireAdminGate.RequireAdministrator(ctx, "install a plugin") is { } refusal)
                return refusal;

            // A package the operator already has on disk. The CLI has
            // taken `--file` since it shipped; the UI had no counterpart,
            // so anyone holding a .nupkg had to leave the workbench for a
            // terminal. A browser never hands out a path, so this is an
            // upload: the bytes land in a temp file, the same CLI runs
            // against it, and the temp file goes away again.
            if (ctx.Request.HasFormContentType)
                return await InstallFromUploadAsync(ctx);

            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);
            var req = JsonSerializer.Deserialize<JsonElement>(body);
            var packageId = req.TryGetProperty("packageId", out var pid) ? pid.GetString() : null;
            var version = req.TryGetProperty("version", out var ver) ? ver.GetString() : null;
            var prerelease = req.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True;

            if (string.IsNullOrWhiteSpace(packageId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "packageId is required",
                    status: 400,
                    instance: ctx.Request.Path);

            return await RunBowirePluginCommandAsync("install", packageId, version, prerelease);
        }).ExcludeFromDescription();

        // Update a single installed plugin (or all when packageId == "all")
        endpoints.MapPost($"{basePath}/api/plugins/{{packageId}}/update", async (string packageId, HttpContext ctx) =>
        {
            // Same reach as install: an update names a version, and a version
            // is an assembly.
            if (BowireAdminGate.RequireAdministrator(ctx, "update a plugin") is { } refusal)
                return refusal;

            string? version = null;
            var prerelease = false;
            if (ctx.Request.ContentLength is > 0)
            {
                using var reader = new StreamReader(ctx.Request.Body);
                var body = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    var req = JsonSerializer.Deserialize<JsonElement>(body);
                    if (req.TryGetProperty("version", out var ver)) version = ver.GetString();
                    if (req.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True)
                        prerelease = true;
                }
            }

            // packageId "all" → bowire plugin update (no id, updates everything).
            // The CLI's update command treats omitted id as 'update all'.
            var idForCli = string.Equals(packageId, "all", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : packageId;
            return await RunBowirePluginCommandAsync("update", idForCli, version, prerelease);
        }).ExcludeFromDescription();

        // Uninstall an installed plugin
        endpoints.MapDelete($"{basePath}/api/plugins/{{packageId}}", async (string packageId, HttpContext ctx) =>
        {
            // Removing a protocol everyone is using is an administrator's
            // call too — the tier check below already refuses the machine
            // tier, and this refuses the identity rather than the directory.
            if (BowireAdminGate.RequireAdministrator(ctx, "uninstall a plugin") is { } refusal)
                return refusal;

            if (string.IsNullOrWhiteSpace(packageId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "packageId is required",
                    status: 400,
                    instance: "/api/plugins/{packageId}");

            // A machine-wide plugin is not this user's to remove (#28 Phase
            // D). Shelling out anyway would reach the CLI, find nothing in
            // the user tier and report "not installed" about a plugin the
            // workbench is listing — or, running elevated, quietly remove it
            // for every account on the host. Refuse here, and say whose call
            // it is.
            if (!Directory.Exists(Path.Combine(PluginDir, packageId))
                && Directory.Exists(Path.Combine(BowirePluginRoot.MachineRoot, packageId)))
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:plugin:machine-wide",
                    title: "That plugin is installed machine-wide",
                    status: 403,
                    detail: $"'{packageId}' serves every account on this host and is an administrator's to remove. "
                          + "An administrator can do it from a terminal with "
                          + $"`bowire plugin uninstall {packageId} --plugin-dir \"{BowirePluginRoot.MachineRoot}\"`.",
                    instance: "/api/plugins/{packageId}",
                    extensions: new Dictionary<string, object?>
                    {
                        ["packageId"] = packageId,
                        ["tier"] = "machine",
                        ["directory"] = BowirePluginRoot.MachineRoot,
                    });
            }

            return await RunBowirePluginCommandAsync("uninstall", packageId, version: null, prerelease: false);
        }).ExcludeFromDescription();

        // Look up the latest version of a plugin on the configured feed.
        // Used by the UI's "update available" hint — compared client-side
        // against the installed version returned by GET /api/plugins.
        endpoints.MapGet($"{basePath}/api/plugins/{{packageId}}/latest", async (string packageId, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(packageId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "packageId is required",
                    status: 400,
                    instance: ctx.Request.Path);

            var prerelease = ctx.Request.Query["prerelease"].ToString() == "true";
            // NuGet v3 registration index — same source the package
            // manager uses. Stable resolution: pick the latest version
            // (or the latest prerelease when the flag is on). Stays
            // dependency-free — no NuGet.Protocol pull into the host.
            using var http = new HttpClient();
            http.Timeout = TimeSpan.FromSeconds(10);
            try
            {
                // NuGet's v3-flatcontainer requires lowercase package
                // ids — the CA1308 'use ToUpperInvariant' guidance
                // doesn't apply to URL path segments.
#pragma warning disable CA1308
                var idLower = packageId.ToLowerInvariant();
#pragma warning restore CA1308
                var indexUrl = $"https://api.nuget.org/v3-flatcontainer/{idLower}/index.json";
                var resp = await http.GetStringAsync(new Uri(indexUrl));
                using var doc = JsonDocument.Parse(resp);
                var versions = doc.RootElement.GetProperty("versions").EnumerateArray()
                    .Select(v => v.GetString())
                    .Where(v => !string.IsNullOrEmpty(v))
                    .ToList();
                string? latest;
                if (prerelease)
                {
                    latest = versions.LastOrDefault();
                }
                else
                {
                    latest = versions.LastOrDefault(v =>
                        v is not null && !v.Contains('-', StringComparison.Ordinal));
                }
                return latest is null
                    ? BowireEndpointHelpers.Problem(
                        type: "urn:bowire:plugin:no-versions",
                        title: $"No versions found for {packageId}",
                        status: 404,
                        instance: ctx.Request.Path,
                        extensions: new Dictionary<string, object?> { ["packageId"] = packageId })
                    : Results.Ok(new { packageId, latest, prerelease });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or KeyNotFoundException or IOException)
            {
                // NuGet flatcontainer transport (HttpRequestException /
                // IOException), timeout (TaskCanceledException),
                // malformed response (JsonException), missing 'versions'
                // property (KeyNotFoundException from GetProperty).
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:plugin:registry-error",
                    title: $"Couldn't reach the plugin registry for {packageId}",
                    status: 502,
                    detail: ex.Message,
                    instance: ctx.Request.Path,
                    extensions: new Dictionary<string, object?> {
                        ["packageId"] = packageId,
                        ["exceptionType"] = ex.GetType().Name,
                    });
            }
        }).ExcludeFromDescription();

        // Manual update check: hit nuget.org for every installed
        // sibling plugin's latest version. Powers the "Check now"
        // button in the plugin manage panel. Always available (it's
        // a direct user action) — the opt-in flag only gates the
        // *background* check, not on-demand requests.
        endpoints.MapGet($"{basePath}/api/plugins/check-updates", async (HttpContext ctx) =>
        {
            var prerelease = ctx.Request.Query["prerelease"].ToString() == "true";
            var svc = ctx.RequestServices.GetRequiredService<PluginUpdateCheckService>();
            try
            {
                var snapshot = await svc.CheckAsync(prerelease, ctx.RequestAborted)
                    .ConfigureAwait(false);
                return Results.Ok(snapshot);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or IOException)
            {
                // PluginUpdateCheckService.CheckAsync wraps NuGet calls;
                // see the registry endpoint above for the surface.
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:plugin:check-failed",
                    title: "Plugin update check failed",
                    status: 502,
                    detail: ex.Message,
                    instance: ctx.Request.Path,
                    extensions: new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
            }
        }).ExcludeFromDescription();

        // Per-plugin lifecycle endpoint — Settings → Plugins surfaces
        // Load / Unload / Restart / Reset-storage buttons per loaded
        // plugin. Implementation is per-action: protocol plugins get
        // the full set, contribution-only packages (rails / modules /
        // UI extensions) get an informative 501 because their lifecycle
        // hooks land alongside the IBowireContributionLifecycle contract
        // in a later release.
        // #640 — the values behind the schemas plugins declare. They used to
        // live in the browser's localStorage and go nowhere; a plugin asked
        // for its own setting and got nothing, so four shipped a control that
        // looked like it worked. Workspace-scoped: a probe window is a
        // property of what you are pointed at, not of who you are.
        endpoints.MapGet($"{basePath}/api/plugins/settings", (HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<BowirePluginSettingsStore>();
            if (store is null) return Results.Ok(new { settings = new Dictionary<string, object>() });

            return Results.Ok(new { settings = store.Snapshot() });
        }).ExcludeFromDescription();

        endpoints.MapPut($"{basePath}/api/plugins/settings/{{pluginId}}/{{key}}",
            async (string pluginId, string key, HttpContext ctx) =>
        {
            var store = ctx.RequestServices.GetService<BowirePluginSettingsStore>();
            if (store is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:plugin-settings:unavailable",
                    title: "This host does not store plugin settings.",
                    status: 501,
                    instance: ctx.Request.Path);

            if (BowirePluginSettingsScope.Current is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:plugin-settings:no-workspace",
                    title: "Name a workspace to save a plugin setting.",
                    status: 400,
                    detail: "Plugin settings are stored per workspace; the request named none.",
                    instance: ctx.Request.Path);

            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted);

            string? value;
            try
            {
                var req = JsonSerializer.Deserialize<JsonElement>(body);
                // A null value clears the setting, which is how "back to the
                // default" stays distinguishable from "set to nothing".
                value = req.ValueKind == JsonValueKind.Object && req.TryGetProperty("value", out var v)
                    ? v.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => v.GetString(),
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
                        _ => null,
                    }
                    : null;
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Body is not valid JSON",
                    status: 400,
                    detail: ex.Message,
                    instance: ctx.Request.Path);
            }

            var changed = store.Set(pluginId, key, value);
            return Results.Ok(new { ok = true, pluginId, key, value, changed });
        }).ExcludeFromDescription();

        // #638 — "I don't use MQTT; stop showing it to me". Deliberately not
        // behind the admin gate: hiding a row in your own workbench changes
        // nothing about the install, which is what separates it from the
        // lifecycle actions below. Nothing on an execution path reads it —
        // invoke, channel, discovery and the MCP adapter all ignore it, so a
        // hidden protocol still answers when something calls it.
        endpoints.MapPost($"{basePath}/api/plugins/{{pluginId}}/visibility",
            async (string pluginId, HttpContext ctx) =>
            {
                if (string.IsNullOrWhiteSpace(pluginId))
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:invalid-input",
                        title: "pluginId is required",
                        status: 400,
                        instance: ctx.Request.Path);

                bool hidden;
                using (var reader = new StreamReader(ctx.Request.Body))
                {
                    var body = await reader.ReadToEndAsync(ctx.RequestAborted);
                    if (string.IsNullOrWhiteSpace(body))
                        return BowireEndpointHelpers.Problem(
                            type: "urn:bowire:invalid-input",
                            title: "A body of { \"hidden\": true | false } is required",
                            status: 400,
                            instance: ctx.Request.Path);

                    JsonElement req;
                    try { req = JsonSerializer.Deserialize<JsonElement>(body); }
                    catch (JsonException ex)
                    {
                        return BowireEndpointHelpers.Problem(
                            type: "urn:bowire:invalid-input",
                            title: "Body is not valid JSON",
                            status: 400,
                            detail: ex.Message,
                            instance: ctx.Request.Path);
                    }

                    if (req.ValueKind != JsonValueKind.Object
                        || !req.TryGetProperty("hidden", out var flag)
                        || (flag.ValueKind != JsonValueKind.True && flag.ValueKind != JsonValueKind.False))
                    {
                        return BowireEndpointHelpers.Problem(
                            type: "urn:bowire:invalid-input",
                            title: "\"hidden\" must be true or false",
                            status: 400,
                            instance: ctx.Request.Path);
                    }

                    hidden = flag.ValueKind == JsonValueKind.True;
                }

                var changed = BowireHiddenProtocolsStore.SetHidden(pluginId, hidden);
                return Results.Ok(new { ok = true, pluginId, hidden, changed });
            }).ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/plugins/{{pluginId}}/lifecycle/{{action}}",
            (string pluginId, string action, HttpContext ctx) =>
                // Starting and stopping a plugin changes what every session on
                // this process sees, not just the caller's.
                BowireAdminGate.RequireAdministrator(ctx, "start or stop a plugin") is { } refusal
                    ? refusal
                    : HandleLifecycleAction(pluginId, action, ctx))
            .ExcludeFromDescription();

        // Read the last persisted snapshot + whether the background
        // checker is enabled. Used by the sidebar badge to render
        // "N updates available" without hitting the network on every
        // page load. Returns 200 with `cached=null` when no check has
        // run yet (background disabled + manual button never pressed).
        endpoints.MapGet($"{basePath}/api/plugins/check-updates/status", (HttpContext ctx) =>
        {
            var opts = ctx.RequestServices.GetRequiredService<IOptions<BowirePluginUpdateCheckOptions>>();
            var cfg = opts.Value;
            return Results.Ok(new
            {
                enabled = cfg.Enabled,
                intervalHours = cfg.IntervalHours,
                includePrerelease = cfg.IncludePrerelease,
                cached = PluginUpdateCheckService.ReadCached(),
            });
        }).ExcludeFromDescription();

        return endpoints;
    }

    /// <summary>
    /// Lifecycle-action dispatcher. Each verb gets its own private
    /// implementation; this method just routes by action name and
    /// surfaces a uniform <c>{ ok, error?, type? }</c> body. Telemetry
    /// + structured log line emitted once per call regardless of
    /// outcome.
    /// </summary>
    private static IResult HandleLifecycleAction(
        string pluginId, string action, HttpContext ctx)
    {
        var logger = BowireEndpointHelpers.GetLogger(ctx);
        // Action names are wire-controlled tokens (restart / unload / …);
        // OrdinalIgnoreCase via switch comparison would be cleaner but
        // we need a normalised value to ship back to the caller too,
        // so a single lowercase pass is the simplest path. CA1308's
        // "use ToUpperInvariant" guidance doesn't apply — we never
        // compare against an external upper string.
#pragma warning disable CA1308
        var normalisedAction = (action ?? "").ToLowerInvariant();
#pragma warning restore CA1308
        var safePluginId = pluginId ?? "";

        if (string.IsNullOrWhiteSpace(safePluginId))
        {
            EmitLifecycleTelemetry(safePluginId, normalisedAction, "bad-request");
            return LifecycleProblem(
                status: 400,
                type: "urn:bowire:plugin:lifecycle-bad-id",
                error: "pluginId is required",
                instance: ctx.Request.Path,
                pluginId: safePluginId, action: normalisedAction);
        }

        switch (normalisedAction)
        {
            case "restart":
                return RestartPlugin(safePluginId, ctx, logger);
            case "unload":
                return UnloadPlugin(safePluginId, ctx, logger);
            case "load":
                return LoadPlugin(safePluginId, ctx, logger);
            case "reset-storage":
                return ResetPluginStorage(safePluginId, ctx, logger);
            default:
                EmitLifecycleTelemetry(safePluginId, normalisedAction, "unknown-action");
                return LifecycleProblem(
                    status: 400,
                    type: "urn:bowire:plugin:lifecycle-unknown-action",
                    error: $"Unknown lifecycle action '{action}'. Valid actions: restart, unload, load, reset-storage.",
                    instance: ctx.Request.Path,
                    pluginId: safePluginId, action: normalisedAction);
        }
    }

    private static IResult RestartPlugin(string pluginId, HttpContext ctx, ILogger logger)
    {
        var registry = BowireEndpointHelpers.GetRegistry();
        var existing = registry.GetById(pluginId);
        if (existing is null)
        {
            EmitLifecycleTelemetry(pluginId, "restart", "not-found");
            return LifecycleProblem(
                status: 404,
                type: "urn:bowire:plugin:lifecycle-not-found",
                error: $"Plugin '{pluginId}' is not in the live registry. Use 'load' to bring a disabled plugin back online.",
                instance: ctx.Request.Path,
                pluginId: pluginId, action: "restart");
        }

        var type = existing.GetType();
        IBowireProtocol fresh;
        try
        {
            if (Activator.CreateInstance(type) is not IBowireProtocol candidate)
            {
                EmitLifecycleTelemetry(pluginId, "restart", "ctor-returned-null");
                return LifecycleProblem(
                    status: 500,
                    type: "urn:bowire:plugin:lifecycle-construct-failed",
                    error: $"Activator.CreateInstance returned null for {type.FullName}.",
                    instance: ctx.Request.Path,
                    pluginId: pluginId, action: "restart");
            }
            fresh = candidate;
        }
#pragma warning disable CA1031 // Plugin ctors are unbounded — anything they throw is a "restart failed" outcome.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            EmitLifecycleTelemetry(pluginId, "restart", "ctor-threw");
            PluginLifecycleLog.RestartFailed(logger, pluginId, ex);
            return LifecycleProblem(
                status: 500,
                type: "urn:bowire:plugin:lifecycle-construct-failed",
                error: $"Reconstructing {type.FullName} threw {ex.GetType().Name}: {ex.Message}",
                instance: ctx.Request.Path,
                pluginId: pluginId, action: "restart",
                extraExtensions: new Dictionary<string, object?>
                {
                    ["exceptionType"] = ex.GetType().Name,
                });
        }

        // Dispose the outgoing instance after the fresh one is built so a
        // ctor failure leaves the live plugin intact.
        if (existing is IDisposable disposable)
        {
            try { disposable.Dispose(); }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PluginLifecycleLog.DisposeFailed(logger, pluginId, ex);
            }
        }

        registry.Replace(fresh);
        try { fresh.Initialize(ctx.RequestServices); }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // The fresh instance is already in the registry; Initialize
            // failing leaves it half-wired. Surface the failure but
            // keep the instance so a follow-up restart can retry.
            EmitLifecycleTelemetry(pluginId, "restart", "init-threw");
            PluginLifecycleLog.RestartFailed(logger, pluginId, ex);
            return LifecycleProblem(
                status: 500,
                type: "urn:bowire:plugin:lifecycle-init-failed",
                error: $"Initialize on {type.FullName} threw {ex.GetType().Name}: {ex.Message}",
                instance: ctx.Request.Path,
                pluginId: pluginId, action: "restart",
                extraExtensions: new Dictionary<string, object?>
                {
                    ["exceptionType"] = ex.GetType().Name,
                });
        }

        EmitLifecycleTelemetry(pluginId, "restart", "ok");
        PluginLifecycleLog.RestartOk(logger, pluginId);
        return Results.Ok(new
        {
            ok = true,
            message = $"Plugin '{pluginId}' restarted.",
            pluginId,
            action = "restart",
        });
    }

    private static IResult UnloadPlugin(string pluginId, HttpContext ctx, ILogger logger)
    {
        var registry = BowireEndpointHelpers.GetRegistry();
        var existing = registry.Unregister(pluginId);
        var wasInRegistry = existing is not null;
        if (existing is IDisposable disposable)
        {
            try { disposable.Dispose(); }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PluginLifecycleLog.DisposeFailed(logger, pluginId, ex);
            }
        }

        var persisted = BowireDisabledPluginsStore.Disable(pluginId);
        EmitLifecycleTelemetry(pluginId, "unload", "ok");
        PluginLifecycleLog.Unloaded(logger, pluginId);

        return Results.Ok(new
        {
            ok = true,
            message = wasInRegistry
                ? $"Plugin '{pluginId}' unloaded and added to disabled list."
                : $"Plugin '{pluginId}' was not active; added to disabled list.",
            pluginId,
            action = "unload",
            persisted,
            wasActive = wasInRegistry,
        });
    }

    private static IResult LoadPlugin(string pluginId, HttpContext ctx, ILogger logger)
    {
        // Drop the id from the runtime disabled list, then re-run
        // discovery against the merged disabled set. Discover() works
        // off the loaded AppDomain assemblies — the plugin's DLL has
        // to already be in-process for "load" to surface it (i.e. it
        // was disabled at startup, or unloaded during this session).
        // Adding a brand-new plugin from disk is the dotnet-tool install
        // flow, not lifecycle/load.
        var removed = BowireDisabledPluginsStore.Enable(pluginId);
        var options = ctx.RequestServices.GetService<IOptions<BowireOptions>>()?.Value;
        var baseline = options?.DisabledPlugins;
        var merged = BowireDisabledPluginsStore.MergeWith(baseline);

        BowireProtocolRegistry refreshed;
        try
        {
            refreshed = BowireProtocolRegistry.Discover(merged, logger);
        }
#pragma warning disable CA1031
        catch (Exception ex)
#pragma warning restore CA1031
        {
            EmitLifecycleTelemetry(pluginId, "load", "discover-threw");
            PluginLifecycleLog.LoadFailed(logger, pluginId, ex);
            return LifecycleProblem(
                status: 500,
                type: "urn:bowire:plugin:lifecycle-discover-failed",
                error: $"Plugin discovery threw {ex.GetType().Name}: {ex.Message}",
                instance: ctx.Request.Path,
                pluginId: pluginId, action: "load");
        }

        // Initialize freshly-discovered instances so their service
        // provider is wired before the swap.
        foreach (var protocol in refreshed.Protocols)
        {
            try { protocol.Initialize(ctx.RequestServices); }
#pragma warning disable CA1031
            catch (Exception ex)
#pragma warning restore CA1031
            {
                PluginLifecycleLog.LoadFailed(logger, protocol.Id, ex);
            }
        }
        BowireEndpointHelpers.SetRegistry(refreshed);
        ctx.RequestServices.GetService<BowireHostRegistry>()?.Set(refreshed);

        var loaded = refreshed.GetById(pluginId) is not null;
        EmitLifecycleTelemetry(pluginId, "load", loaded ? "ok" : "not-found");

        if (!loaded)
        {
            return LifecycleProblem(
                status: 404,
                type: "urn:bowire:plugin:lifecycle-not-loadable",
                error: $"Plugin '{pluginId}' could not be loaded — no IBowireProtocol type with that id is present in any loaded assembly. Install the plugin package first (POST /api/plugins/install).",
                instance: ctx.Request.Path,
                pluginId: pluginId, action: "load");
        }

        PluginLifecycleLog.Loaded(logger, pluginId);
        return Results.Ok(new
        {
            ok = true,
            message = removed
                ? $"Plugin '{pluginId}' removed from disabled list and loaded."
                : $"Plugin '{pluginId}' loaded.",
            pluginId,
            action = "load",
        });
    }

    private static IResult ResetPluginStorage(string pluginId, HttpContext ctx, ILogger logger)
    {
        // Two storage layers Bowire knows about per-plugin:
        //   1. On-disk state under ~/.bowire/plugins/<id>/state/
        //   2. Browser localStorage keys prefixed bowire_plugin_<id>_
        // Layer 1 is wiped here; layer 2 is returned as a key prefix the
        // JS side flushes (Window.localStorage isn't reachable from the
        // server). The two-sided design matches how the rest of Bowire
        // handles split storage (recordings, environments).
        var stateDir = Path.Combine(PluginDir, pluginId, "state");
        var diskCleared = false;
        string? diskError = null;
        if (Directory.Exists(stateDir))
        {
            try
            {
                Directory.Delete(stateDir, recursive: true);
                diskCleared = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                diskError = ex.Message;
                PluginLifecycleLog.ResetStorageFailed(logger, pluginId, ex);
            }
        }

        if (diskError is not null)
        {
            EmitLifecycleTelemetry(pluginId, "reset-storage", "disk-failed");
            return LifecycleProblem(
                status: 500,
                type: "urn:bowire:plugin:lifecycle-reset-failed",
                error: $"Couldn't delete plugin state directory: {diskError}",
                instance: ctx.Request.Path,
                pluginId: pluginId, action: "reset-storage",
                extraExtensions: new Dictionary<string, object?>
                {
                    ["stateDirectory"] = stateDir,
                });
        }

        EmitLifecycleTelemetry(pluginId, "reset-storage", "ok");
        PluginLifecycleLog.ResetStorage(logger, pluginId);
        return Results.Ok(new
        {
            ok = true,
            message = diskCleared
                ? $"Cleared {stateDir} and signalled localStorage prefix bowire_plugin_{pluginId}_."
                : $"No on-disk state at {stateDir}; signalled localStorage prefix bowire_plugin_{pluginId}_.",
            pluginId,
            action = "reset-storage",
            diskCleared,
            stateDirectory = stateDir,
            localStorageKeyPrefix = $"bowire_plugin_{pluginId}_",
        });
    }

    private static IResult LifecycleProblem(
        int status, string type, string error, PathString instance,
        string pluginId, string action,
        IDictionary<string, object?>? extraExtensions = null)
    {
        var ext = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ok"] = false,
            ["pluginId"] = pluginId,
            ["action"] = action,
            ["error"] = error,
        };
        if (extraExtensions is not null)
        {
            foreach (var kv in extraExtensions) ext[kv.Key] = kv.Value;
        }
        return BowireEndpointHelpers.Problem(
            type: type,
            title: error,
            status: status,
            instance: instance,
            extensions: ext);
    }

    private static void EmitLifecycleTelemetry(string pluginId, string action, string outcome)
    {
        BowireTelemetry.PluginLifecycle.Add(1, new TagList
        {
            { "plugin", pluginId },
            { "action", action },
            { "outcome", outcome },
        });
    }

    /// <summary>
    /// Shared shell-out wrapper for the plugin-mutation endpoints
    /// (install / update / uninstall). All three call the in-PATH
    /// 'bowire' CLI so the host doesn't have to re-implement the
    /// PluginManager flow over HTTP. Returns the CLI's exit code +
    /// stdout for the caller to surface to the user.
    /// </summary>
    /// <summary>
    /// Whitelist for plugin / version identifiers — alphanumerics
    /// plus dots, dashes, underscores, plus '+' for SemVer build
    /// metadata. Anything else (shell metacharacters, slashes,
    /// spaces) trips the input-validation guard. Matches the
    /// character set NuGet itself accepts in package ids and SemVer.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex SafeIdentifier =
        new(@"^[A-Za-z0-9][A-Za-z0-9._+\-]*$",
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Build the child-process argv for <c>bowire plugin &lt;verb&gt;</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Separate from the process launch so the argument list can be asserted
    /// without starting anything — which is what #549 needed, because the
    /// bug was entirely in what this list did not contain.
    /// </para>
    /// <para>
    /// <paramref name="pluginDir"/> is passed rather than read from
    /// <see cref="BowirePluginRoot"/> in here: a test can then pin a
    /// directory without touching process-global state, and the caller
    /// keeps one place that decides which directory is in force.
    /// </para>
    /// </remarks>
    internal static List<string> BuildPluginArgv(
        string verb, string packageIdOrEmpty, string? version, bool prerelease, string pluginDir,
        string? file = null)
    {
        // `--plugin-dir` is an option on the ROOT command, so it only
        // parses before the subcommand token. Appended after
        // `plugin install <id>` — where it used to go — the child exits 1
        // with "Command or argument '--plugin-dir' not recognized", which
        // is every install, update and uninstall driven from the
        // workbench UI. The tests below asserted the flag was present and
        // followed by the directory, and both were true; neither said
        // where it sat, and nothing ran the child.
        var argv = new List<string> { "--plugin-dir", pluginDir, "plugin", verb };
        if (!string.IsNullOrEmpty(packageIdOrEmpty))
            argv.Add(packageIdOrEmpty);
        // `--file` names the package instead of resolving one from a feed,
        // so the id is not passed with it: the CLI reads it out of the
        // package itself, and a mismatched pair would be a way to install
        // one thing under another thing's name.
        if (!string.IsNullOrEmpty(file))
        {
            argv.Add("--file");
            argv.Add(file);
        }
        if (!string.IsNullOrEmpty(version))
        {
            argv.Add("--version");
            argv.Add(version);
        }
        if (prerelease && (verb == "install" || verb == "update"))
            argv.Add("--prerelease");

        // The directory is the half of #549 the child could not work out
        // for itself. It inherits the parent's environment, so
        // BOWIRE_PLUGIN_DIR carried over and that spelling happened to
        // work — while --plugin-dir and an appsettings.json entry did not,
        // because neither survives a process boundary. Which of the three
        // ways of naming one directory worked depended on which one you
        // picked. Passing the resolved path explicitly makes the child
        // install where this host reads from, however it was configured.
        return argv;
    }

    /// <summary>
    /// <paramref name="text"/> without the lines that mention
    /// <paramref name="path"/>, or unchanged when there is no path to hide.
    /// </summary>
    internal static string WithoutPath(string text, string? path)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(text)) return text;

        var kept = text
            .Split('\n')
            .Where(line => line.IndexOf(path, StringComparison.OrdinalIgnoreCase) < 0);
        return string.Join('\n', kept).Trim('\r', '\n');
    }

    /// <summary>Package shapes <c>plugin install --file</c> understands.</summary>
    private static readonly string[] UploadExtensions = [".nupkg", ".zip"];

    /// <summary>
    /// The largest upload accepted, 200 MB. Sized off the biggest thing a
    /// plugin actually is — Surgewave ships 14 files and 22 packages — with
    /// room to spare, and small enough that a stray multi-gigabyte body
    /// does not fill the disk before anything looks at it.
    /// </summary>
    private const long MaxUploadBytes = 200L * 1024 * 1024;

    /// <summary>
    /// Install from a package the operator uploaded, rather than from a
    /// feed: write it to a private temp file, hand that to
    /// <c>plugin install --file</c>, and remove it either way.
    /// </summary>
    /// <remarks>
    /// The file name is never trusted for anything but its extension. The
    /// temp file gets a generated name in a directory made for this one
    /// call, so a name like <c>..\..\evil.nupkg</c> — or one that collides
    /// with a concurrent install — has nowhere to go. The admin gate on
    /// the endpoint already applies: this path executes the same installer
    /// as the feed path, and #636 is about what that installer can do.
    /// </remarks>
    private static async Task<IResult> InstallFromUploadAsync(HttpContext ctx)
    {
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var file = form.Files.GetFile("package") ?? (form.Files.Count > 0 ? form.Files[0] : null);

        if (file is null || file.Length == 0)
            return BowireEndpointHelpers.Problem(
                type: "urn:bowire:invalid-input",
                title: "A package file is required",
                status: 400,
                detail: "Send the .nupkg or sidecar .zip as a multipart form field named `package`.",
                instance: ctx.Request.Path);

        if (file.Length > MaxUploadBytes)
            return BowireEndpointHelpers.Problem(
                type: "urn:bowire:invalid-input",
                title: "Package is too large",
                status: 413,
                detail: $"{file.Length} bytes; the limit is {MaxUploadBytes} bytes.",
                instance: ctx.Request.Path);

        // The uploaded name is read for its extension and then discarded.
        // What ends up in the path is the matching entry from the allow
        // list -- a constant -- so no byte the caller sent reaches the file
        // system, which is also what keeps CA3003 quiet rather than
        // suppressed.
        var sent = Path.GetExtension(file.FileName);
        var extension = Array.Find(
            UploadExtensions, known => string.Equals(known, sent, StringComparison.OrdinalIgnoreCase));
        if (extension is null)
            return BowireEndpointHelpers.Problem(
                type: "urn:bowire:invalid-input",
                title: "Unsupported package type",
                status: 400,
                detail: $"Expected one of {string.Join(", ", UploadExtensions)}; got "
                    + (string.IsNullOrEmpty(sent) ? "no extension" : sent) + ".",
                instance: ctx.Request.Path);

        var scratch = Path.Combine(Path.GetTempPath(), "bowire-plugin-upload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var path = Path.Combine(scratch, "package" + extension);
        try
        {
            await using (var target = File.Create(path))
                await file.CopyToAsync(target, ctx.RequestAborted);

            return await RunBowirePluginCommandAsync(
                "install", packageIdOrEmpty: string.Empty, version: null, prerelease: false, file: path);
        }
        finally
        {
            try { Directory.Delete(scratch, recursive: true); }
            catch (IOException) { /* a locked temp file is not worth failing a successful install over */ }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The <c>bowire</c> to run for a plugin command: the apphost next to
    /// this assembly when there is one, otherwise whatever <c>bowire</c>
    /// the PATH resolves to.
    /// </summary>
    /// <remarks>
    /// Naming <c>"bowire"</c> outright assumes the global tool is
    /// installed and on the PATH. Anyone running the workbench from a
    /// build output — <c>dotnet bowire.dll</c>, which is the dev loop and
    /// what the repo's own docs show — has no such PATH entry, and the
    /// UI's install button came back with the OS failing to start a
    /// process, in the OS's language. The apphost is right there beside
    /// the managed assembly; prefer it, and keep the PATH lookup for a
    /// genuinely global install.
    /// </remarks>
    internal static string ResolveBowireExecutable()
    {
        var name = OperatingSystem.IsWindows() ? "bowire.exe" : "bowire";
        var beside = Path.Combine(AppContext.BaseDirectory, name);
        return File.Exists(beside) ? beside : "bowire";
    }

    private static async Task<IResult> RunBowirePluginCommandAsync(
        string verb, string packageIdOrEmpty, string? version, bool prerelease, string? file = null)
    {
        // Input validation — packageId / version come straight off the
        // HTTP request body. Refuse anything that isn't NuGet-shape so
        // shell metacharacters, path separators, --flags etc. can't
        // sneak into the child process's argument list. The
        // ArgumentList approach below already prevents shell parsing,
        // but the whitelist is a defence-in-depth against the case
        // where the input would otherwise reach the bowire CLI's own
        // argument parser as a malformed value.
        if (!string.IsNullOrEmpty(packageIdOrEmpty) && !SafeIdentifier.IsMatch(packageIdOrEmpty))
        {
            return BowireEndpointHelpers.Problem(
                type: "urn:bowire:plugin:invalid-id",
                title: "Invalid packageId",
                status: 400,
                detail: "Plugin ids must match [A-Za-z0-9][A-Za-z0-9._+-]* — alphanumerics plus dots / dashes / underscores / +. Anything else trips the input-validation guard.",
                instance: "/api/plugins",
                extensions: new Dictionary<string, object?> { ["packageId"] = packageIdOrEmpty });
        }
        if (!string.IsNullOrEmpty(version) && !SafeIdentifier.IsMatch(version))
        {
            return BowireEndpointHelpers.Problem(
                type: "urn:bowire:plugin:invalid-version",
                title: "Invalid version",
                status: 400,
                detail: "Versions must match [A-Za-z0-9][A-Za-z0-9._+-]* (NuGet / SemVer character set).",
                instance: "/api/plugins",
                extensions: new Dictionary<string, object?> { ["version"] = version });
        }

        try
        {
            var psi = new ProcessStartInfo(ResolveBowireExecutable())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // ArgumentList builds the child-process argv directly —
            // each element becomes one argv slot, no shell parsing,
            // no interpolation of metacharacters from the operator
            // input into a single command string.
            foreach (var arg in BuildPluginArgv(verb, packageIdOrEmpty, version, prerelease, PluginDir, file))
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null) return Results.StatusCode(500);

            var output = await proc.StandardOutput.ReadToEndAsync();
            var err = await proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            // The temp file is ours, not the caller's. Its path appears in
            // the CLI's "Installing X from <path>..." line, which turned the
            // workbench's result banner into a tour of the temp directory;
            // the line after it names the package and where it landed, which
            // is what anyone actually wants to read.
            output = WithoutPath(output, file);
            err = WithoutPath(err, file);

            return proc.ExitCode == 0
                ? Results.Ok(new { ok = true, verb, packageId = packageIdOrEmpty, output })
                : BowireEndpointHelpers.Problem(
                    type: "urn:bowire:plugin:cli-failed",
                    title: $"bowire plugin {verb} failed (exit {proc.ExitCode})",
                    status: 500,
                    detail: string.IsNullOrEmpty(err) ? output : err,
                    instance: "/api/plugins",
                    extensions: new Dictionary<string, object?> {
                        ["verb"] = verb,
                        ["packageId"] = packageIdOrEmpty,
                        ["exitCode"] = proc.ExitCode,
                        ["stdout"] = output,
                    });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or FileNotFoundException or PlatformNotSupportedException)
        {
            // Process.Start surface: Win32Exception (bowire CLI missing
            // / refused), InvalidOperationException (psi misconfigured),
            // IOException (stdout / stderr pipe failure),
            // FileNotFoundException (binary not on PATH),
            // PlatformNotSupportedException (sandbox).
            return BowireEndpointHelpers.Problem(
                type: "urn:bowire:plugin:cli-error",
                title: $"Couldn't run `bowire plugin {verb}`",
                status: 500,
                detail: ex.Message,
                instance: "/api/plugins",
                extensions: new Dictionary<string, object?> {
                    ["verb"] = verb,
                    ["exceptionType"] = ex.GetType().Name,
                });
        }
    }

    /// <summary>
    /// True for assembly names that correspond to first-party Bowire
    /// plugins (protocols + UI extensions + asyncapi). Walks the
    /// dotted-name prefix only — the IsHostProvided runtime check in
    /// NuGetPackageInstaller does the deeper work; here we just need
    /// a fast filter to populate the bundled half of /api/plugins.
    /// </summary>
    private static bool IsBowirePluginAssemblyName(string assemblyName) =>
        assemblyName.StartsWith("Kuestenlogik.Bowire.Protocol.", StringComparison.OrdinalIgnoreCase) ||
        // Legacy .Extension.* prefix kept for 3rd-party / pre-v2.0
        // packages (e.g. Extension.MapLibre 1.3.0-rc.1) until they
        // re-publish under the simpler name.
        assemblyName.StartsWith("Kuestenlogik.Bowire.Extension.", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.AsyncApi", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Mcp", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Mock", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Security.Scanner", StringComparison.OrdinalIgnoreCase) ||
        // First-party optional packages without the .Extension. prefix
        // (Ai / Help / Telemetry / Map). All ship as separate NuGets the
        // embedded host pulls in explicitly.
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Map", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Ai", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Help", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Telemetry", StringComparison.OrdinalIgnoreCase) ||
        // Per-version OpenAPI adapter packages — the REST plugin's
        // Microsoft.OpenApi seam (IBowireOpenApiAdapter). Embedded hosts
        // pick the line that matches their app's other OpenAPI
        // consumers; standalone CLI bundles one of these transitively.
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Protocol.Rest.OpenApi2", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(assemblyName, "Kuestenlogik.Bowire.Protocol.Rest.OpenApi3", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Source-generated logger wrappers for the lifecycle action handlers
/// in <see cref="BowirePluginEndpoints"/>. Keeps CA1873 happy (the
/// generator emits the <c>IsEnabled</c>-gated dispatch the analyzer
/// wants) and groups every lifecycle log message at one stable
/// EventId block (2000-2099).
/// </summary>
internal static partial class PluginLifecycleLog
{
    [LoggerMessage(EventId = 2001, Level = LogLevel.Information,
        Message = "Plugin '{PluginId}' restarted via lifecycle endpoint.")]
    public static partial void RestartOk(ILogger logger, string pluginId);

    [LoggerMessage(EventId = 2002, Level = LogLevel.Warning,
        Message = "Plugin '{PluginId}' restart via lifecycle endpoint failed.")]
    public static partial void RestartFailed(ILogger logger, string pluginId, Exception ex);

    [LoggerMessage(EventId = 2003, Level = LogLevel.Information,
        Message = "Plugin '{PluginId}' unloaded via lifecycle endpoint.")]
    public static partial void Unloaded(ILogger logger, string pluginId);

    [LoggerMessage(EventId = 2004, Level = LogLevel.Information,
        Message = "Plugin '{PluginId}' loaded via lifecycle endpoint.")]
    public static partial void Loaded(ILogger logger, string pluginId);

    [LoggerMessage(EventId = 2005, Level = LogLevel.Warning,
        Message = "Plugin '{PluginId}' load via lifecycle endpoint failed.")]
    public static partial void LoadFailed(ILogger logger, string pluginId, Exception ex);

    [LoggerMessage(EventId = 2006, Level = LogLevel.Information,
        Message = "Plugin '{PluginId}' storage reset via lifecycle endpoint.")]
    public static partial void ResetStorage(ILogger logger, string pluginId);

    [LoggerMessage(EventId = 2007, Level = LogLevel.Warning,
        Message = "Plugin '{PluginId}' storage reset via lifecycle endpoint failed.")]
    public static partial void ResetStorageFailed(ILogger logger, string pluginId, Exception ex);

    [LoggerMessage(EventId = 2008, Level = LogLevel.Warning,
        Message = "Disposing previous instance of plugin '{PluginId}' threw.")]
    public static partial void DisposeFailed(ILogger logger, string pluginId, Exception ex);
}
