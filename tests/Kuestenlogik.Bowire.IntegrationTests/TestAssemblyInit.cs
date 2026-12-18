// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Runtime.CompilerServices;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// Force-loads every <c>Kuestenlogik.Bowire*.dll</c> sitting in the test
/// output directory into the AppDomain before any test runs.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Kuestenlogik.Bowire.BowireProtocolRegistry"/> discovers
/// plugins by scanning the <em>already-loaded</em> assemblies, and the
/// endpoint layer caches the first registry it builds in a process-wide
/// static (<c>BowireEndpointHelpers._registry</c>). In production that's
/// fine — one app, one registry. In the test process many
/// <c>MapBowire</c> hosts run in parallel, so whichever one builds the
/// registry first wins the cache; if its app happened to run before the
/// gRPC / SignalR plugin assemblies were loaded, the cached registry is
/// missing them and <c>ProtocolsEndpoint_ReturnsGrpcAndSignalR</c> (and
/// friends) flake.
/// </para>
/// <para>
/// Loading every plugin assembly here, at module-init time (before the
/// first test and before any host starts), makes the discovery result
/// order-independent: no matter which app caches the registry first, the
/// full plugin set is already in the AppDomain.
/// </para>
/// </remarks>
internal static class TestAssemblyInit
{
    /// <summary>
    /// #1181 — keep the suite out of the developer's real plugin directory,
    /// as the unit suite does (<c>TestPluginIsolation</c>, #543): anything
    /// that reaches the plugin loader or the plugin manager without an
    /// explicit directory resolves <c>BOWIRE_PLUGIN_DIR</c> and then
    /// <c>~/.bowire/plugins</c>. A full run in the 2.14 release gate created
    /// and removed an entry there. An explicitly set variable is left alone.
    /// </summary>
    [ModuleInitializer]
    public static void RedirectPluginDirectory()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BOWIRE_PLUGIN_DIR"))) return;

        // Process-scoped, so parallel test processes and a leftover directory
        // from a killed run cannot see each other's plugins.
        var isolated = Path.Combine(Path.GetTempPath(), $"bowire-integration-plugins-{Environment.ProcessId}");
        Directory.CreateDirectory(isolated);
        Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR", isolated);
    }

    [ModuleInitializer]
    public static void LoadAllBowirePluginAssemblies()
    {
        string? baseDir;
        try { baseDir = AppContext.BaseDirectory; }
        catch { return; }
        if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir)) return;

        var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetName().Name)
            .Where(n => n is not null))
        {
            loaded.Add(n!);
        }

        foreach (var dll in Directory.EnumerateFiles(baseDir, "Kuestenlogik.Bowire*.dll"))
        {
            var simpleName = Path.GetFileNameWithoutExtension(dll);
            if (loaded.Contains(simpleName)) continue;
            try { Assembly.LoadFrom(dll); }
            catch { /* a non-loadable sibling dll shouldn't abort the sweep */ }
        }
    }
}
