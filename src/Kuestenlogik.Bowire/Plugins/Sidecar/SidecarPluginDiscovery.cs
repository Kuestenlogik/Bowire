// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Plugins.Sidecar;

/// <summary>
/// Scans the user plugin directory for sidecar plugins —
/// subdirectories that contain a <c>sidecar.json</c> manifest. Each
/// discovered manifest becomes one <see cref="SidecarBowireProtocol"/>
/// registered alongside the .NET plugins the assembly scanner picks up.
/// </summary>
internal static class SidecarPluginDiscovery
{
    /// <summary>The conventional filename that marks a directory as a sidecar plugin.</summary>
    public const string ManifestFileName = SidecarPluginManifest.FileName;

    /// <summary>
    /// The host's plugin root: <c>~/.bowire/plugins/</c> unless the host
    /// was pointed elsewhere (<c>--plugin-dir</c> and friends, #549).
    /// </summary>
    /// <remarks>
    /// Deliberately the same answer the .NET plugin loader uses, so a
    /// sidecar and a .NET plugin live side-by-side under one root in
    /// different subdirectories — and so a host that moved its plugin
    /// directory moves both, rather than leaving the sidecars behind.
    /// </remarks>
    public static string DefaultPluginRoot => BowirePluginRoot.Current;

    /// <summary>
    /// One caller-supplied root, in the shape
    /// <see cref="BowirePluginRoot.EnumeratePackages"/> returns, so
    /// <see cref="Discover"/> has a single loop for both cases.
    /// </summary>
    private static IEnumerable<(string Directory, string PackageId, BowirePluginTier Tier)>
        EnumerateOneRoot(string root)
    {
        if (!Directory.Exists(root)) yield break;
        foreach (var dir in Directory.EnumerateDirectories(root))
            yield return (dir, Path.GetFileName(dir), BowirePluginTier.User);
    }

    /// <summary>
    /// Find every <c>sidecar.json</c> directly under
    /// <paramref name="pluginRoot"/> and instantiate one
    /// <see cref="SidecarBowireProtocol"/> per valid manifest. Missing
    /// root directory returns an empty list (not an error — most hosts
    /// don't have sidecars installed).
    /// </summary>
    /// <param name="pluginRoot">Plugin root dir; <c>null</c> = default.</param>
    /// <param name="disabledPluginIds">Same disable list the .NET scanner uses; matched on the manifest's <c>protocol.id</c>.</param>
    /// <param name="logger">Optional logger for malformed-manifest warnings.</param>
    public static IReadOnlyList<SidecarBowireProtocol> Discover(
        string? pluginRoot = null,
        ISet<string>? disabledPluginIds = null,
        ILogger? logger = null)
    {
        var disabled = disabledPluginIds ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<SidecarBowireProtocol>();

        // An explicit root is scanned on its own; otherwise both tiers, user
        // first (#28 Phase D). A sidecar an administrator provisioned is a
        // protocol this host can speak, and skipping it here would make the
        // machine tier work for .NET plugins and silently not for sidecars.
        var packages = pluginRoot is null
            ? BowirePluginRoot.EnumeratePackages()
            : EnumerateOneRoot(pluginRoot);

        foreach (var (subDir, _, _) in packages)
        {
            var manifestPath = Path.Combine(subDir, ManifestFileName);
            if (!File.Exists(manifestPath)) continue;

            var manifest = SidecarPluginManifest.TryLoadFromFile(manifestPath);
            if (manifest is null)
            {
                if (logger is not null)
                    SidecarDiscoveryLog.ManifestMissingOrMalformed(logger, manifestPath);
                continue;
            }

            // Transport-aware validity: stdio needs an executable, http needs a
            // url. Using the manifest's own IsValid keeps this in lockstep with
            // the model (an http sidecar legitimately has no executable).
            if (!manifest.IsValid)
            {
                if (logger is not null)
                    SidecarDiscoveryLog.ManifestMissingRequiredFields(logger, manifestPath);
                continue;
            }

            if (disabled.Contains(manifest.Protocol.Id))
            {
                if (logger is not null)
                    SidecarDiscoveryLog.SkippingDisabledSidecar(logger, manifest.Protocol.Id);
                continue;
            }

            results.Add(new SidecarBowireProtocol(manifest, subDir, logger));
        }

        return results;
    }
}

/// <summary>
/// Source-generated logger wrappers for
/// <see cref="SidecarPluginDiscovery"/>. Folds three CA1873 sites into
/// one place; the generator emits <c>IsEnabled</c>-gated dispatch so
/// the runtime null-check the analyzer flagged is gone.
/// </summary>
internal static partial class SidecarDiscoveryLog
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "Sidecar manifest at {Path} is missing or malformed; skipping.")]
    public static partial void ManifestMissingOrMalformed(ILogger logger, string path);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Warning,
        Message = "Sidecar manifest at {Path} is missing protocol.id or its transport target (executable for stdio, url for http); skipping.")]
    public static partial void ManifestMissingRequiredFields(ILogger logger, string path);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Information,
        Message = "Skipping disabled sidecar plugin '{PluginId}' (Bowire:DisabledPlugins).")]
    public static partial void SkippingDisabledSidecar(ILogger logger, string pluginId);
}
