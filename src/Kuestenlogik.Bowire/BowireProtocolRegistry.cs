// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Kuestenlogik.Bowire.Plugins.Sidecar;
using Kuestenlogik.Bowire.Telemetry;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire;

/// <summary>
/// Registry of discovered protocol plugins. Scans loaded assemblies for IBowireProtocol implementations.
/// </summary>
public sealed class BowireProtocolRegistry
{
    // Discover() walks AppDomain.CurrentDomain.GetAssemblies() and
    // calls Assembly.LoadFrom on missing siblings — both side-effecting
    // operations the CLR safely interleaves between threads MOST of
    // the time. But the assembly-load chain triggered by GetTypes() +
    // Activator.CreateInstance can race when xUnit runs MockCommand
    // tests in parallel: one thread mid-LoadFrom while another
    // enumerates the same load-triggered side-collection produces
    // 'Collection was modified; enumeration operation may not execute.'
    // (CI run 28410978369, RunAsync_RecordingWithUnknownProtocol_…).
    //
    // Serialise the static discover entry point on a single gate.
    // Production callers hit Discover() once at startup so the lock
    // cost is irrelevant; the test suite is the loud one + benefits
    // most from determinism.
    private static readonly Lock _discoveryGate = new();

    private readonly List<IBowireProtocol> _protocols = [];

    /// <summary>
    /// The protocols, in the order they were registered.
    /// </summary>
    /// <remarks>
    /// Registration order is the order <see cref="AppDomain.GetAssemblies"/>
    /// hands the assemblies back, which is not an order anybody promised:
    /// it moves with the operating system, with the build configuration, and
    /// with whatever ran earlier in the same process. Read this list to
    /// enumerate or to search by id — never index it to mean "the default
    /// one". That is <see cref="DefaultProtocol"/>, and the difference cost
    /// five days of a red <c>main</c> nobody could see (#751).
    /// </remarks>
    public IReadOnlyList<IBowireProtocol> Protocols => _protocols;

    /// <summary>
    /// The protocol to use when a caller named none, or <c>null</c> when
    /// nothing is registered.
    /// </summary>
    /// <remarks>
    /// REST when it is loaded — it is what an unqualified call has meant in
    /// practice and what the runners were built around. Otherwise the first
    /// by id, so a host without the REST plugin still answers the same way
    /// twice running. Arbitrary, but the same arbitrary everywhere, which is
    /// the whole point.
    /// </remarks>
    public IBowireProtocol? DefaultProtocol()
    {
        if (_protocols.Count == 0) return null;
        return GetById("rest")
            ?? _protocols.OrderBy(p => p.Id, StringComparer.Ordinal).First();
    }

    /// <summary>
    /// Add a protocol to the registry. No duplicate check: registering a
    /// second instance with the same id leaves both in the list.
    /// </summary>
    public void Register(IBowireProtocol protocol) => _protocols.Add(protocol);

    /// <summary>
    /// Remove the protocol with the given id from the live registry.
    /// Used by the <c>/api/plugins/{id}/lifecycle/unload</c> endpoint to
    /// hide a plugin without rebooting the host. Returns the removed
    /// instance (so the caller can dispose it when applicable), or
    /// <c>null</c> when no such id was registered.
    /// </summary>
    public IBowireProtocol? Unregister(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        var existing = _protocols.FirstOrDefault(p =>
            string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (existing is null) return null;
        _protocols.Remove(existing);
        return existing;
    }

    /// <summary>
    /// Replace an existing protocol instance with a fresh one. Used by
    /// the <c>/api/plugins/{id}/lifecycle/restart</c> endpoint to swap a
    /// stateful plugin for a re-constructed instance without changing
    /// its registry position. Falls back to <see cref="Register"/> when
    /// no instance is currently registered for the id.
    /// </summary>
    public void Replace(IBowireProtocol fresh)
    {
        ArgumentNullException.ThrowIfNull(fresh);
        for (var i = 0; i < _protocols.Count; i++)
        {
            if (string.Equals(_protocols[i].Id, fresh.Id, StringComparison.OrdinalIgnoreCase))
            {
                _protocols[i] = fresh;
                return;
            }
        }
        _protocols.Add(fresh);
    }

    /// <summary>
    /// The first registered protocol whose id equals <paramref name="id"/>
    /// (ordinal, case-sensitive), or <c>null</c> when none matches.
    /// </summary>
    public IBowireProtocol? GetById(string id) => _protocols.FirstOrDefault(p => p.Id == id);

    /// <summary>
    /// Returns the first registered protocol that also implements
    /// <see cref="IInlineHttpInvoker"/>, or null when no such plugin is loaded.
    /// Used by the invocation pipeline's transcoded HTTP path so it can
    /// dispatch over HTTP without core having any HTTP-invocation code or
    /// dependencies of its own — the REST plugin owns it.
    /// </summary>
    public IInlineHttpInvoker? FindHttpInvoker()
        => _protocols.OfType<IInlineHttpInvoker>().FirstOrDefault();

    /// <summary>
    /// Returns the first registered protocol that also implements
    /// <see cref="IInlineSseSubscriber"/>, or null when no such plugin is
    /// loaded. Used by plugins that want to consume an SSE stream without
    /// taking a hard compile-time dependency on the SSE plugin (the MCP
    /// plugin uses this for server-sent notifications, the GraphQL plugin
    /// uses it for graphql-sse subscriptions).
    /// </summary>
    public IInlineSseSubscriber? FindSseSubscriber()
        => _protocols.OfType<IInlineSseSubscriber>().FirstOrDefault();

    /// <summary>
    /// Returns the first registered protocol that also implements
    /// <see cref="IInlineWebSocketChannel"/>, or null when no such plugin is
    /// loaded. Used by plugins that want to open a raw WebSocket channel
    /// (with optional sub-protocols and request headers) without taking a
    /// hard compile-time dependency on the WebSocket plugin. The GraphQL
    /// plugin uses this for graphql-transport-ws subscriptions.
    /// </summary>
    public IInlineWebSocketChannel? FindWebSocketChannel()
        => _protocols.OfType<IInlineWebSocketChannel>().FirstOrDefault();

    /// <summary>
    /// Auto-discover protocol plugins from loaded assemblies. Pass an
    /// <see cref="ILogger"/> to surface load failures (a buggy plugin
    /// DLL or a missing dependency would otherwise vanish silently into
    /// the catch block, leaving the user wondering why their plugin
    /// doesn't show up).
    /// </summary>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    public static BowireProtocolRegistry Discover(ILogger? logger = null)
        => Discover(disabledPluginIds: null, logger: logger);

    /// <summary>
    /// Same as <see cref="Discover(ILogger?)"/> but also accepts a list
    /// of plugin ids to skip during the scan. Used for the
    /// <c>--disable-plugin</c> CLI flag and the
    /// <c>Bowire:DisabledPlugins</c> appsettings option — handy when a
    /// plugin's load path is broken or its discovery probe is too
    /// expensive for the current host's network.
    /// </summary>
    /// <param name="disabledPluginIds">
    /// Plugin ids to exclude. Matched case-insensitively against
    /// <see cref="IBowireProtocol.Id"/>. <c>null</c> or empty means
    /// "scan everything", same as the parameterless overload.
    /// </param>
    /// <param name="logger">Optional warning logger.</param>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    public static BowireProtocolRegistry Discover(
        IEnumerable<string>? disabledPluginIds,
        ILogger? logger = null)
    {
        // See _discoveryGate comment for the parallel-xUnit race this
        // serialises. Holding the lock across the WHOLE method also
        // covers Activator.CreateInstance side-effects on shared
        // plugin static ctors.
        lock (_discoveryGate)
        {
            return DiscoverLocked(disabledPluginIds, logger);
        }
    }

    private static BowireProtocolRegistry DiscoverLocked(
        IEnumerable<string>? disabledPluginIds,
        ILogger? logger)
    {
        ForceLoadReferencedBowireAssemblies(logger);

        var disabled = disabledPluginIds is null
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(disabledPluginIds, StringComparer.OrdinalIgnoreCase);

        var registry = new BowireProtocolRegistry();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.FullName?.Contains("Bowire") == true))
        {
            try
            {
                // Discovery instantiates via the default ctor. Types without
                // one (e.g. SidecarBowireProtocol, which the sidecar manifest
                // loader constructs explicitly) are not discoverable by design
                // — without this filter a single such type aborted the scan of
                // its whole assembly, which silently dropped every protocol in
                // the CORE assembly once the sidecar type moved in.
                foreach (var type in assembly.GetTypes()
                    .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IBowireProtocol).IsAssignableFrom(t)
                        && t.GetConstructor(Type.EmptyTypes) is not null))
                {
                    try
                    {
                        if (Activator.CreateInstance(type) is not IBowireProtocol protocol)
                            continue;

                        if (disabled.Contains(protocol.Id))
                        {
                            if (logger is not null)
                                ProtocolRegistryLog.SkippingDisabledPlugin(logger, protocol.Id);
                            // #29 -- still record the load attempt so the
                            // 'skipped because disabled' branch shows up
                            // in the Grafana panel separately from
                            // 'failed because instance construction
                            // threw'.
                            BowireTelemetry.PluginLoad.Add(1, new TagList
                            {
                                { "plugin", protocol.Id },
                                { "outcome", "disabled" },
                            });
                            continue;
                        }
                        registry.Register(protocol);
                        BowireTelemetry.PluginLoad.Add(1, new TagList
                        {
                            { "plugin", protocol.Id },
                            { "outcome", "loaded" },
                        });
                    }
                    // One plugin whose static/default ctor throws must not
                    // abort its sibling types — tolerate per TYPE, not just
                    // per assembly.
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex,
                            "Skipped Bowire protocol type during scan: {Type}",
                            type.FullName);
                        BowireTelemetry.PluginLoad.Add(1, new TagList
                        {
                            { "plugin", type.FullName },
                            { "outcome", "failed" },
                        });
                    }
                }
            }
            // Plugin discovery has to tolerate anything a 3rd-party DLL
            // throws from its static ctor or default ctor:
            // ReflectionTypeLoadException, TypeInitializationException,
            // MissingMethodException, BadImageFormatException,
            // FileLoadException, plus whatever Activator wraps. A single
            // bad plugin must not abort scanning the rest.
            catch (Exception ex)
            {
                logger?.LogWarning(ex,
                    "Skipped Bowire assembly during protocol scan: {Assembly}",
                    assembly.FullName);
            }
        }

        // Sidecar plugins — any-language executables (or http services) in
        // ~/.bowire/plugins/<id>/ marked by a sidecar.json manifest.
        // Registered alongside the .NET plugins; same disable list
        // applies on the manifest's protocol.id.
        foreach (var sidecar in SidecarPluginDiscovery.Discover(
            pluginRoot: null,
            disabledPluginIds: disabled,
            logger: logger))
        {
            registry.Register(sidecar);
        }

        return registry;
    }

    /// <summary>
    /// The registry of a host built with <c>AddBowire</c> (#997): the
    /// assembly scan unless <see cref="BowireOptions.ScanForProtocols"/> was
    /// turned off, the sidecar plugins in either case, and the protocols
    /// registered with <c>AddBowireProtocol&lt;T&gt;()</c>, which take the
    /// place of a scanned protocol with the same id. The disabled list
    /// applies to all of them.
    /// </summary>
    [RequiresUnreferencedCode(BowireTrimming.Unreferenced)]
    [RequiresDynamicCode(BowireTrimming.Dynamic)]
    internal static BowireProtocolRegistry ForHost(
        IServiceProvider services, IEnumerable<string>? disabledPluginIds, ILogger? logger)
    {
        var disabled = new HashSet<string>(disabledPluginIds ?? [], StringComparer.OrdinalIgnoreCase);
        var scan = services.GetService(typeof(BowireProtocolScan)) is not BowireProtocolScan { Enabled: false };

        BowireProtocolRegistry registry;
        if (scan)
        {
            registry = Discover(disabled, logger);
        }
        else
        {
            registry = new BowireProtocolRegistry();
            foreach (var sidecar in SidecarPluginDiscovery.Discover(pluginRoot: null, disabledPluginIds: disabled, logger: logger))
                registry.Register(sidecar);
        }

        if (services.GetService(typeof(IEnumerable<IBowireProtocol>)) is IEnumerable<IBowireProtocol> registered)
        {
            foreach (var protocol in registered)
            {
                if (disabled.Contains(protocol.Id))
                {
                    if (logger is not null) ProtocolRegistryLog.SkippingDisabledPlugin(logger, protocol.Id);
                    continue;
                }
                registry.Replace(protocol);
            }
        }
        return registry;
    }

    /// <summary>
    /// .NET only loads referenced assemblies on first type touch. The C#
    /// compiler strips unused references from the metadata table altogether,
    /// so walking <c>GetReferencedAssemblies()</c> isn't enough — only the
    /// references actually touched in code show up there.
    ///
    /// To find every Bowire plugin that's been deployed alongside the host,
    /// scan the entry assembly's directory for <c>Kuestenlogik.Bowire*.dll</c> and
    /// force-load any that aren't already in the AppDomain. This works for
    /// both the standalone tool and embedded mode where plugins live next to
    /// the host's binary.
    /// </summary>
    private static void ForceLoadReferencedBowireAssemblies(ILogger? logger)
    {
        var entry = Assembly.GetEntryAssembly();
        if (entry is null) return;

        string? baseDir;
        try { baseDir = Path.GetDirectoryName(entry.Location); }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or PathTooLongException)
        {
            // Single-file-published or bundled assemblies have an empty
            // Location, or Path.GetDirectoryName rejects the format —
            // skip the auto-load step in those cases.
            logger?.LogDebug(ex,
                "Couldn't determine entry assembly directory; plugin auto-load skipped");
            return;
        }
        if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) return;

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.FullName)
            .Where(n => n is not null))
        {
            loaded.Add(name!.Split(',')[0].Trim());
        }

        foreach (var dll in Directory.EnumerateFiles(baseDir, "Kuestenlogik.Bowire*.dll"))
        {
            var simpleName = Path.GetFileNameWithoutExtension(dll);
            if (loaded.Contains(simpleName)) continue;
            try
            {
                Assembly.LoadFrom(dll);
            }
            catch (Exception ex) when (ex is FileLoadException or BadImageFormatException or FileNotFoundException or IOException or UnauthorizedAccessException)
            {
                // Common load failures for a sidecar DLL: corrupt assembly,
                // missing transitive ref, locked file, ACL denial. Keep
                // going so one bad DLL doesn't break the rest of the scan.
                logger?.LogWarning(ex,
                    "Failed to auto-load Bowire plugin assembly: {Dll}", dll);
            }
        }
    }
}

/// <summary>
/// Source-generated logger wrappers for
/// <see cref="BowireProtocolRegistry"/>. Spinning these out of the
/// inline calls keeps CA1873 happy (the generator emits the
/// <c>IsEnabled</c>-gated dispatch the analyzer wants and avoids
/// boxing of the <c>{PluginId}</c> tag when the level isn't enabled).
/// </summary>
internal static partial class ProtocolRegistryLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "Skipping disabled protocol plugin '{PluginId}' (Bowire:DisabledPlugins).")]
    public static partial void SkippingDisabledPlugin(ILogger logger, string pluginId);
}
