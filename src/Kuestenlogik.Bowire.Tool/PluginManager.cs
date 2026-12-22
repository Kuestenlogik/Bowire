// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Kuestenlogik.Bowire;
using Kuestenlogik.Bowire.App.Plugins;
using Kuestenlogik.Bowire.PluginLoading;
using Kuestenlogik.Bowire.Plugins.Sidecar;
using NuGetNull = NuGet.Common.NullLogger;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// The <c>bowire plugin</c> verbs: install, download, list, update,
/// uninstall, inspect. Plugins live in <c>~/.bowire/plugins/{packageId}/</c>.
/// </summary>
/// <remarks>
/// Static on purpose, and only these verbs. Each one is a function of a
/// package id, a resolved directory and a writer pair — no state, no
/// lifetime, nothing to own. Their nine callers are System.CommandLine
/// action lambdas that see a <c>ParseResult</c> and an
/// <c>InvocationConfiguration</c> and have no container in reach, and the
/// command tree is built even for <c>bowire --help</c>, so an injected
/// instance would be constructed for invocations that never touch it.
/// <para>
/// Loading plugins is the part that owns state, and it moved out to
/// <see cref="Plugins.IBowirePluginLoader"/> in #546.
/// </para>
/// </remarks>
internal static class PluginManager
{
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    /// <summary>
    /// IO sink for plugin-management output. Resolved at each public entry
    /// point: the CLI passes <c>pr.InvocationConfiguration.Output/.Error</c>
    /// (System.CommandLine v2), tests pass their own <see cref="StringWriter"/>
    /// pair, and direct programmatic callers fall back to <see cref="Console.Out"/>
    /// / <see cref="Console.Error"/>. Replaces ad-hoc <c>Console.WriteLine</c>
    /// calls so the unit-test suite no longer needs to serialise on
    /// <c>Console.SetOut(...)</c>.
    /// </summary>
    private readonly record struct PluginIo(TextWriter Out, TextWriter Err)
    {
        public static PluginIo Resolve(TextWriter? stdout, TextWriter? stderr)
            => new(stdout ?? Console.Out, stderr ?? Console.Error);

        // Sync write helpers — these wrap TextWriter.WriteLine but, because
        // they have no async overload of their own, CA1849 does not fire
        // when callers use them inside an async method. Equivalent to the
        // pre-refactor Console.WriteLine sites (which also dodged CA1849).
        public void OutLine(string s) => Out.WriteLine(s);
        public void OutLine() => Out.WriteLine();
        public void ErrLine(string s) => Err.WriteLine(s);
    }

    /// <summary>
    /// Install a NuGet package as a Bowire plugin.
    /// Downloads the package, extracts DLLs to ~/.bowire/plugins/{packageId}/
    /// </summary>
    public static async Task<int> InstallAsync(
        string packageId,
        string? version,
        string? pluginDir = null,
        IReadOnlyList<string>? sources = null,
        bool includePrerelease = false,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(packageId))
        {
            io.OutLine("  Usage: bowire plugin install <package-id> [--version <version>] [--source <url>] [--plugin-dir <path>]");
            return 2;
        }

        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!TryCreatePluginDirectory(dir, io)) return 1;
        if (!TryResolvePluginSubDir(dir, packageId, io, out var pluginSubDir)) return 2;

        if (Directory.Exists(pluginSubDir) && !ReplaceIfIncomplete(pluginSubDir, packageId, io))
        {
            io.OutLine($"  Plugin '{packageId}' is already installed. Use 'bowire plugin uninstall {packageId}' first.");
            return 1;
        }

        io.OutLine($"  Installing {packageId}" +
            (version is null ? "" : $" @ {version}") + "...");

        try
        {
            var result = await NuGetPackageInstaller.InstallAsync(
                packageId,
                version,
                dir,
                sources ?? [],
                NuGetNull.Instance,
                ct,
                includePrerelease);

            await File.WriteAllTextAsync(Path.Combine(result.TargetDir, "plugin.json"),
                JsonSerializer.Serialize(new
                {
                    packageId,
                    // `version` keeps what the user requested — either
                    // a concrete version or "latest" when they didn't
                    // pin. `resolvedVersion` is what the installer
                    // actually landed on; `plugin update` compares
                    // against it.
                    version = version ?? "latest",
                    resolvedVersion = result.ResolvedVersion,
                    installedAt = DateTimeOffset.UtcNow.ToString("o"),
                    // Record the effective source list — fall back to
                    // nuget.org when the caller didn't configure any,
                    // so `plugin list --verbose` shows something
                    // meaningful instead of a blank entry.
                    sources = sources is { Count: > 0 }
                        ? sources
                        : [NuGetPackageInstaller.DefaultSource],
                    files = Directory.GetFiles(result.TargetDir)
                        .Select(Path.GetFileName)
                        .ToArray()
                }, IndentedJson), ct);

            io.OutLine(
                $"  Installed {packageId} {result.ResolvedVersion} " +
                $"({result.FilesWritten} file(s), {result.PackagesResolved} package(s)) -> {result.TargetDir}");
            return 0;
        }
        // NuGet install pipeline: HTTP fetch, archive extract, manifest
        // probe, dependency resolution — any of which can throw any
        // type from NuGet.Client. CLI semantics: report + exit 1.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Failed halfway — drop the partially-written plugin dir
            // so the next attempt isn't blocked by the "already
            // installed" check.
#pragma warning disable CA1031 // Do not catch general exception types
            try { Directory.Delete(pluginSubDir, recursive: true); } catch (Exception cleanupEx) { _ = cleanupEx; }
#pragma warning restore CA1031
            io.OutLine($"  Failed to install {packageId}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Install a plugin from a local <c>.nupkg</c> file rather than
    /// from a NuGet feed. The package's id and version come from its
    /// embedded <c>.nuspec</c>, so the caller doesn't need to know
    /// either ahead of time. When <paramref name="sources"/> is set,
    /// transitive dependencies are pulled from those feeds (typically
    /// another local folder for fully-offline installs); otherwise
    /// any unmet deps are surfaced in the output for the user to
    /// install separately.
    /// </summary>
    public static async Task<int> InstallFromFileAsync(
        string nupkgPath,
        string? pluginDir = null,
        IReadOnlyList<string>? sources = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(nupkgPath))
        {
            io.OutLine("  Usage: bowire plugin install --file <path-to-package.nupkg> [--source <url>] [--plugin-dir <path>]");
            return 2;
        }

        if (!File.Exists(nupkgPath))
        {
            io.OutLine($"  File not found: {nupkgPath}");
            return 1;
        }

        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!TryCreatePluginDirectory(dir, io)) return 1;

        // We can't run the "already installed" guard before reading
        // the nuspec, since the caller might not know the package id
        // (that's part of the value of --file). So we peek at the
        // package, *then* check, *then* extract.
        string peekedId;
        try
        {
            await using var peekStream = File.OpenRead(nupkgPath);
            using var peekArchive = new NuGet.Packaging.PackageArchiveReader(peekStream);
            peekedId = peekArchive.GetIdentity().Id;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NuGet.Packaging.Core.PackagingException)
        {
            // Local nupkg probe: file read + zip archive parse +
            // NuGet manifest extraction.
            io.OutLine($"  Failed to read {nupkgPath}: {ex.Message}");
            return 1;
        }

        var pluginSubDir = Path.Combine(dir, peekedId);
        if (Directory.Exists(pluginSubDir) && !ReplaceIfIncomplete(pluginSubDir, peekedId, io))
        {
            io.OutLine($"  Plugin '{peekedId}' is already installed. Use 'bowire plugin uninstall {peekedId}' first.");
            return 1;
        }

        io.OutLine($"  Installing {peekedId} from {nupkgPath}...");

        try
        {
            var result = await NuGetPackageInstaller.InstallFromFileAsync(
                nupkgPath,
                dir,
                sources ?? [],
                NuGetNull.Instance,
                ct);

            await File.WriteAllTextAsync(Path.Combine(result.TargetDir, "plugin.json"),
                JsonSerializer.Serialize(new
                {
                    packageId = result.PackageId,
                    version = result.ResolvedVersion,
                    resolvedVersion = result.ResolvedVersion,
                    installedAt = DateTimeOffset.UtcNow.ToString("o"),
                    // Source list records the actual file path so
                    // `plugin list --verbose` shows where the plugin
                    // came from. Falls back to the configured feeds
                    // when the user mixed --file with --source for
                    // dep resolution.
                    sources = sources is { Count: > 0 }
                        ? new[] { Path.GetFullPath(nupkgPath) }.Concat(sources).ToArray()
                        : new[] { Path.GetFullPath(nupkgPath) },
                    files = Directory.GetFiles(result.TargetDir)
                        .Select(Path.GetFileName)
                        .ToArray(),
                    // #666 — recorded so `plugin list` can tell an install
                    // with missing dependencies from a complete one, and so
                    // the next install may replace it instead of refusing.
                    unmetDependencies = result.UnmetDependencies
                }, IndentedJson), ct);

            io.OutLine(
                $"  Installed {result.PackageId} {result.ResolvedVersion} " +
                $"({result.FilesWritten} file(s), {result.PackagesResolved} package(s)) -> {result.TargetDir}");
            WarnUnmetDependencies(result.UnmetDependencies, result.PackageId, io);
            return 0;
        }
        // NuGet local install: archive extract + manifest probe — any
        // NuGet.Client type can throw, plus IOException for the
        // half-written target.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            // Failed halfway — drop the partially-written plugin dir
            // so the next attempt isn't blocked by the "already
            // installed" check.
#pragma warning disable CA1031 // Do not catch general exception types
            try { Directory.Delete(pluginSubDir, recursive: true); } catch (Exception cleanupEx) { _ = cleanupEx; }
#pragma warning restore CA1031
            io.OutLine($"  Failed to install from {nupkgPath}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// #666 — an install that left runtime dependencies unresolved is
    /// recorded as such in its <c>plugin.json</c>. A second install of
    /// the same package replaces it rather than being refused: the
    /// remedy the warning names ("run the install again with --source")
    /// must not be blocked by the guard that protects complete installs.
    /// Returns <c>true</c> when the existing directory was incomplete and
    /// has been removed to make room.
    /// </summary>
    private static bool ReplaceIfIncomplete(string pluginSubDir, string packageId, PluginIo io)
    {
        var missing = ReadPluginMetadata(pluginSubDir).UnmetDependencies;
        if (missing.Count == 0) return false;
        io.OutLine($"  Replacing the incomplete install of {packageId} (missing: {string.Join(", ", missing)}).");
        try
        {
            Directory.Delete(pluginSubDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            io.OutLine($"  Could not remove the incomplete install: {ex.Message}");
            return false;
        }
        return true;
    }

    private static void WarnUnmetDependencies(IReadOnlyList<string> unmet, string packageId, PluginIo io)
    {
        if (unmet.Count == 0) return;
        io.OutLine();
        io.OutLine("  warning: the package has runtime dependencies that weren't installed:");
        foreach (var dep in unmet)
        {
            io.OutLine($"    - {dep}");
        }
        io.OutLine();
        io.OutLine("  Until they are, the plugin will not load. Run the same install again with");
        io.OutLine("  --source pointing at a feed that has them — an install with missing");
        io.OutLine("  dependencies is replaced, not refused — or install each dependency");
        io.OutLine("  separately via 'bowire plugin install --file <dep.nupkg>'.");
        io.OutLine($"  'bowire plugin list' shows {packageId} as incomplete until then.");
    }

    /// <summary>
    /// Install a sidecar plugin from a <c>.zip</c> archive. The zip must
    /// contain a <c>sidecar.json</c> manifest at its root plus the
    /// executable + any runtime files the sidecar needs. Everything is
    /// unpacked into <c>~/.bowire/plugins/{packageId}/</c> where the
    /// startup scan picks it up like any other plugin.
    /// </summary>
    /// <param name="zipSource">Local path or <c>http(s)://</c> URL of the zip.</param>
    /// <param name="pluginDir">Plugin root override; <c>null</c> = default.</param>
    /// <param name="stdout">Optional stdout sink; defaults to <see cref="Console.Out"/>.</param>
    /// <param name="stderr">Optional stderr sink; defaults to <see cref="Console.Error"/>.</param>
    /// <param name="ct">Cancellation.</param>
    public static async Task<int> InstallSidecarFromZipAsync(
        string zipSource,
        string? pluginDir = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(zipSource))
        {
            io.OutLine("  Usage: bowire plugin install --file <path-or-url-to-sidecar.zip> [--plugin-dir <path>]");
            return 2;
        }

        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!TryCreatePluginDirectory(dir, io)) return 1;

        // Resolve the zip to a local path. Three source shapes:
        //   oci://registry/repo:tag  → pull the artifact layer from an OCI registry
        //   http(s)://…/sidecar.zip   → plain download
        //   /local/path/sidecar.zip   → use in place
        string localZip;
        string? tempDownload = null;
        var isOci = zipSource.StartsWith("oci://", StringComparison.OrdinalIgnoreCase);
        var isUrl = Uri.TryCreate(zipSource, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";
        if (isOci)
        {
            tempDownload = Path.Combine(Path.GetTempPath(), "bowire-sidecar-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                io.OutLine($"  Pulling {zipSource} from OCI registry...");
                await OciArtifactFetcher.FetchToFileAsync(zipSource, tempDownload, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException or UriFormatException)
            {
                // OCI fetch surface: HTTP transport, manifest JSON parse,
                // disk write, malformed registry URL.
                TryDelete(tempDownload);
                io.OutLine($"  Failed to pull {zipSource}: {ex.Message}");
                return 1;
            }
            localZip = tempDownload;
        }
        else if (isUrl)
        {
            tempDownload = Path.Combine(Path.GetTempPath(), "bowire-sidecar-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                io.OutLine($"  Downloading {zipSource}...");
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                await using var src = await http.GetStreamAsync(uri!, ct).ConfigureAwait(false);
                await using var dst = File.Create(tempDownload);
                await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
            {
                // HTTP download surface: transport, timeout, local file
                // write, ACL on tempDownload.
                TryDelete(tempDownload);
                io.OutLine($"  Failed to download {zipSource}: {ex.Message}");
                return 1;
            }
            localZip = tempDownload;
        }
        else
        {
            if (!File.Exists(zipSource))
            {
                io.OutLine($"  File not found: {zipSource}");
                return 1;
            }
            localZip = zipSource;
        }

        try
        {
            // Peek the manifest before extracting so we can run the
            // already-installed guard + reject malformed archives early.
            SidecarPluginManifest? manifest;
            try
            {
                var peek = await ZipFile.OpenReadAsync(localZip, ct).ConfigureAwait(false);
                await using (peek.ConfigureAwait(false))
                {
                    var entry = peek.GetEntry(SidecarPluginManifest.FileName)
                        ?? peek.Entries.FirstOrDefault(e =>
                            string.Equals(e.Name, SidecarPluginManifest.FileName, StringComparison.Ordinal));
                    if (entry is null)
                    {
                        io.OutLine(
                            $"  Archive has no {SidecarPluginManifest.FileName} at its root — not a sidecar plugin zip.");
                        return 1;
                    }
                    var entryStream = await entry.OpenAsync(ct).ConfigureAwait(false);
                    await using (entryStream.ConfigureAwait(false))
                    {
                        using var reader = new StreamReader(entryStream);
                        manifest = SidecarPluginManifest.TryParse(
                            await reader.ReadToEndAsync(ct).ConfigureAwait(false));
                    }
                }
            }
            catch (InvalidDataException)
            {
                io.OutLine($"  {localZip} is not a valid zip archive.");
                return 1;
            }

            if (manifest is null || !manifest.IsValid || string.IsNullOrEmpty(manifest.PackageId))
            {
                io.OutLine(
                    $"  {SidecarPluginManifest.FileName} is missing packageId / protocol.id / executable.");
                return 1;
            }

            if (!TryResolvePluginSubDir(dir, manifest.PackageId, io, out var pluginSubDir)) return 1;
            if (Directory.Exists(pluginSubDir))
            {
                io.OutLine(
                    $"  Plugin '{manifest.PackageId}' is already installed. Use 'bowire plugin uninstall {manifest.PackageId}' first.");
                return 1;
            }

            io.OutLine($"  Installing sidecar {manifest.PackageId} from {zipSource}...");
            Directory.CreateDirectory(pluginSubDir);
            await ZipFile.ExtractToDirectoryAsync(localZip, pluginSubDir, overwriteFiles: true, ct)
                .ConfigureAwait(false);

            // On Unix the executable bit doesn't survive the zip; set it
            // so the host can spawn the sidecar without a chmod dance.
            if (!OperatingSystem.IsWindows())
            {
                var exePath = Path.Combine(pluginSubDir, manifest.Executable);
                if (File.Exists(exePath))
                {
                    try
                    {
                        var mode = File.GetUnixFileMode(exePath);
                        File.SetUnixFileMode(exePath,
                            mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                    {
                        // Unix mode set: filesystem can refuse on Windows
                        // (PlatformNotSupportedException) or ACL on Unix
                        // (UnauthorizedAccessException).
                        io.OutLine($"  warning: couldn't set +x on {manifest.Executable}: {ex.Message}");
                    }
                }
            }

            var fileCount = Directory.GetFiles(pluginSubDir, "*", SearchOption.AllDirectories).Length;
            io.OutLine(
                $"  Installed sidecar {manifest.PackageId}" +
                (manifest.Version is { Length: > 0 } v ? $" {v}" : "") +
                $" (protocol '{manifest.Protocol.Id}', {fileCount} file(s)) -> {pluginSubDir}");
            return 0;
        }
        // Sidecar install: archive extract, manifest parse, file copy,
        // optional Unix mode change — broad failure surface, report + exit.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            io.OutLine($"  Failed to install sidecar from {zipSource}: {ex.Message}");
            return 1;
        }
        finally
        {
            TryDelete(tempDownload);
        }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort temp cleanup */ }
    }

    /// <summary>
    /// Download a plugin and every transitive dependency as <c>.nupkg</c>
    /// files into <paramref name="outputDir"/>. The resulting folder is
    /// a complete offline bundle: transfer it to an air-gapped host
    /// and install via <c>bowire plugin install --file &lt;root&gt;.nupkg
    /// --source &lt;outputDir&gt;</c>.
    /// </summary>
    public static async Task<int> DownloadAsync(
        string packageId,
        string? version,
        string? outputDir,
        IReadOnlyList<string>? sources = null,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(packageId))
        {
            io.OutLine("  Usage: bowire plugin download <package-id> [--version <version>] [--source <url>] --output <dir>");
            return 2;
        }
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            io.OutLine("  Missing --output. Pass a directory where the .nupkg files should land.");
            io.OutLine("  Example: bowire plugin download MyCompany.Plugin --output ./offline-bundle/");
            return 2;
        }

        var fullOut = Path.GetFullPath(outputDir);
        io.OutLine($"  Downloading {packageId}" +
            (version is null ? "" : $" @ {version}") +
            $" + dependencies into {fullOut}...");

        try
        {
            var result = await NuGetPackageInstaller.DownloadAsync(
                packageId,
                version,
                fullOut,
                sources ?? [],
                NuGetNull.Instance,
                ct);

            io.OutLine();
            io.OutLine($"  Bundled {result.Packages.Count} package(s) ({result.RootPackageId} {result.RootVersion} + transitive deps):");
            foreach (var pkg in result.Packages)
            {
                var sizeKb = pkg.Bytes / 1024.0;
                io.OutLine($"    {pkg.PackageId} {pkg.Version}  ({sizeKb:N1} KB)");
            }
            io.OutLine();
            io.OutLine($"  Output: {result.OutputDir}");
            io.OutLine();
            io.OutLine("  To install on the offline host:");
            io.OutLine($"    bowire plugin install --file <root>.nupkg --source <outputDir>");
            return 0;
        }
        // NuGet bundle download for offline install: same wide surface
        // as install — HTTP, archive, dependency resolution.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            io.OutLine($"  Failed to download {packageId}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>List installed plugins.</summary>
    public static int List(string? pluginDir = null, bool verbose = false, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!Directory.Exists(dir))
        {
            io.OutLine("  No plugins installed.");
            io.OutLine($"  Plugin directory: {dir}");
            return 0;
        }

        var dirs = Directory.GetDirectories(dir);
        if (dirs.Length == 0)
        {
            io.OutLine("  No plugins installed.");
            io.OutLine($"  Plugin directory: {dir}");
            return 0;
        }

        io.OutLine($"  Installed plugins ({dirs.Length}):");
        io.OutLine();
        foreach (var pluginPath in dirs)
        {
            var name = Path.GetFileName(pluginPath);
            var sidecar = ReadSidecarManifest(pluginPath);

            if (sidecar is not null)
            {
                // Sidecar plugin — version (if any) comes from the
                // manifest; there's no NuGet metadata to read.
                var sver = string.IsNullOrEmpty(sidecar.Version) ? "—" : "v" + sidecar.Version;
                if (!verbose)
                {
                    io.OutLine($"    {name}  {sver}  [sidecar: {sidecar.Protocol.Id}]");
                    continue;
                }
                io.OutLine($"    {name}  {sver}  [sidecar]");
                io.OutLine($"      protocol:   {sidecar.Protocol.Id} ({sidecar.Protocol.Name})");
                io.OutLine($"      executable: {sidecar.Executable}");
                var sfiles = Directory.GetFiles(pluginPath, "*", SearchOption.AllDirectories)
                    .Select(f => Path.GetRelativePath(pluginPath, f))
                    .OrderBy(n => n, StringComparer.Ordinal)
                    .ToList();
                if (sfiles.Count > 0)
                    io.OutLine($"      files:      {string.Join(", ", sfiles)}");
                continue;
            }

            var meta = ReadPluginMetadata(pluginPath);
            var dllCount = Directory.GetFiles(pluginPath, "*.dll").Length;
            // #666 — an install whose dependencies never arrived is not a
            // normal install; say so on the one line everyone reads.
            var incomplete = meta.UnmetDependencies.Count > 0
                ? $"  INCOMPLETE — missing: {string.Join(", ", meta.UnmetDependencies)}"
                : "";

            if (!verbose)
            {
                io.OutLine($"    {name}  v{meta.DisplayVersion}  [nuget: {dllCount} files]{incomplete}");
                continue;
            }

            io.OutLine($"    {name}  v{meta.DisplayVersion}  [nuget]{incomplete}");
            if (!string.IsNullOrEmpty(meta.ResolvedVersion) &&
                !string.Equals(meta.ResolvedVersion, meta.RequestedVersion, StringComparison.Ordinal))
            {
                io.OutLine($"      requested:  {meta.RequestedVersion ?? "<unset>"}");
                io.OutLine($"      resolved:   {meta.ResolvedVersion}");
            }
            if (!string.IsNullOrEmpty(meta.InstalledAt))
                io.OutLine($"      installed:  {meta.InstalledAt}");
            if (meta.Sources.Count > 0)
                io.OutLine($"      sources:    {string.Join(", ", meta.Sources)}");
            var files = Directory.GetFiles(pluginPath, "*.dll")
                .Select(Path.GetFileName)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            if (files.Count > 0)
            {
                io.OutLine($"      files:      {string.Join(", ", files)}");
            }
        }
        io.OutLine();
        io.OutLine($"  Plugin directory: {dir}");
        return 0;
    }

    /// <summary>
    /// Read a directory's <c>sidecar.json</c> manifest, or <c>null</c>
    /// when it isn't a sidecar plugin (no manifest, or one that doesn't
    /// have the minimum protocol.id + executable). Lets <c>list</c> tell
    /// sidecar dirs apart from NuGet dirs (which carry a <c>plugin.json</c>
    /// install-metadata file, not a sidecar manifest).
    /// </summary>
    private static SidecarPluginManifest? ReadSidecarManifest(string pluginPath)
    {
        var manifest = SidecarPluginManifest.TryLoadFromFile(
            Path.Combine(pluginPath, SidecarPluginManifest.FileName));
        return manifest is { IsValid: true } ? manifest : null;
    }

    // Canonical view of the plugin.json fields that List --verbose needs.
    // Pulled out so we can tolerate partial / older manifests (pre-update
    // installs didn't record resolvedVersion or sources).
    private sealed record PluginMetadata(
        string? RequestedVersion,
        string? ResolvedVersion,
        string? InstalledAt,
        IReadOnlyList<string> Sources,
        IReadOnlyList<string> UnmetDependencies)
    {
        public string DisplayVersion =>
            !string.IsNullOrEmpty(ResolvedVersion) ? ResolvedVersion
            : !string.IsNullOrEmpty(RequestedVersion) ? RequestedVersion
            : "unknown";
    }

    private static PluginMetadata ReadPluginMetadata(string pluginPath)
    {
        var metadataFile = Path.Combine(pluginPath, "plugin.json");
        if (!File.Exists(metadataFile))
            return new PluginMetadata(null, null, null, Array.Empty<string>(), Array.Empty<string>());

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metadataFile));
            var root = doc.RootElement;
            var requested = root.TryGetProperty("version", out var v)
                ? v.GetString() : null;
            var resolved = root.TryGetProperty("resolvedVersion", out var rv)
                ? rv.GetString() : null;
            var installedAt = root.TryGetProperty("installedAt", out var ia)
                ? ia.GetString() : null;

            var sources = new List<string>();
            if (root.TryGetProperty("sources", out var src) && src.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in src.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String &&
                        el.GetString() is { Length: > 0 } s)
                    {
                        sources.Add(s);
                    }
                }
            }

            var unmet = new List<string>();
            if (root.TryGetProperty("unmetDependencies", out var ud) && ud.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in ud.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String &&
                        el.GetString() is { Length: > 0 } u)
                    {
                        unmet.Add(u);
                    }
                }
            }

            return new PluginMetadata(requested, resolved, installedAt, sources, unmet);
        }
        catch
        {
            return new PluginMetadata(null, null, null, Array.Empty<string>(), Array.Empty<string>());
        }
    }

    /// <summary>
    /// Update an installed plugin to either the latest version on the
    /// configured sources or a caller-specified target version. No-op
    /// when the installed resolved-version already matches.
    /// </summary>
    public static async Task<int> UpdateAsync(
        string packageId,
        string? targetVersion,
        string? pluginDir = null,
        IReadOnlyList<string>? sources = null,
        bool includePrerelease = false,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(packageId))
        {
            io.OutLine(
                "  Usage: bowire plugin update <package-id> [--version <version>] [--source <url>] [--plugin-dir <path>]");
            return 2;
        }

        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!TryResolvePluginSubDir(dir, packageId, io, out var pluginSubDir)) return 2;
        if (!Directory.Exists(pluginSubDir))
        {
            io.OutLine(
                $"  Plugin '{packageId}' is not installed. Run 'bowire plugin install {packageId}' first.");
            return 1;
        }

        var installedVersion = ReadResolvedVersion(pluginSubDir);

        var resolved = await NuGetPackageInstaller.ResolveAsync(
            packageId, targetVersion, sources ?? [], NuGetNull.Instance, ct,
            includePrerelease);
        if (resolved is null)
        {
            io.OutLine(
                $"  Failed to resolve {packageId}" +
                (targetVersion is null ? "" : $" @ {targetVersion}") +
                " on the configured source(s).");
            return 1;
        }

        if (!string.IsNullOrEmpty(installedVersion) &&
            string.Equals(installedVersion, resolved.Version, StringComparison.Ordinal))
        {
            io.OutLine($"  {packageId} is already at {resolved.Version}.");
            return 0;
        }

        io.OutLine(
            $"  Updating {packageId} {installedVersion ?? "<unknown>"} -> {resolved.Version}...");

        // Drop the old install so the regular install path can land
        // the new copy. Fine to reuse InstallAsync here — the "already
        // installed" guard sees a clean slate.
        try { Directory.Delete(pluginSubDir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            io.OutLine($"  Failed to remove {pluginSubDir}: {ex.Message}");
            return 1;
        }

        return await InstallAsync(packageId, resolved.Version, pluginDir, sources, includePrerelease, io.Out, io.Err, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Update every installed plugin. Skips plugins that are already at
    /// the latest resolvable version. Returns the first non-zero exit
    /// code encountered (so CI notices partial failures) but keeps
    /// processing the rest.
    /// </summary>
    public static async Task<int> UpdateAllAsync(
        string? pluginDir = null,
        IReadOnlyList<string>? sources = null,
        bool includePrerelease = false,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
        => await UpdateAllAsyncInternal(pluginDir, sources, includePrerelease, PluginIo.Resolve(stdout, stderr), ct).ConfigureAwait(false);

    private static async Task<int> UpdateAllAsyncInternal(
        string? pluginDir,
        IReadOnlyList<string>? sources,
        bool includePrerelease,
        PluginIo io,
        CancellationToken ct)
    {
        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!Directory.Exists(dir))
        {
            io.OutLine("  No plugins installed.");
            io.OutLine($"  Plugin directory: {dir}");
            return 0;
        }

        var packages = Directory.GetDirectories(dir)
            .Select(Path.GetFileName)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();
        if (packages.Count == 0)
        {
            io.OutLine("  No plugins installed.");
            io.OutLine($"  Plugin directory: {dir}");
            return 0;
        }

        io.OutLine($"  Updating {packages.Count} plugin(s)...");
        io.OutLine();

        var worstExit = 0;
        foreach (var pkg in packages)
        {
            var exit = await UpdateAsync(pkg!, targetVersion: null, pluginDir, sources, includePrerelease, io.Out, io.Err, ct).ConfigureAwait(false);
            if (exit != 0 && worstExit == 0) worstExit = exit;
        }
        return worstExit;
    }

    // Plugin.json shape: newer installs write `resolvedVersion`, older
    // ones only wrote `version`. Fall back to `version` so pre-update
    // installs still answer.
    private static string? ReadResolvedVersion(string pluginSubDir)
    {
        var metaPath = Path.Combine(pluginSubDir, "plugin.json");
        if (!File.Exists(metaPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(metaPath));
            if (doc.RootElement.TryGetProperty("resolvedVersion", out var rv) &&
                rv.ValueKind == JsonValueKind.String)
            {
                var s = rv.GetString();
                if (!string.IsNullOrEmpty(s) &&
                    !string.Equals(s, "unknown", StringComparison.Ordinal))
                {
                    return s;
                }
            }
            if (doc.RootElement.TryGetProperty("version", out var v) &&
                v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (!string.IsNullOrEmpty(s) &&
                    !string.Equals(s, "latest", StringComparison.Ordinal))
                {
                    return s;
                }
            }
        }
        catch { /* ignore malformed plugin.json */ }
        return null;
    }

    /// <summary>
    /// Live-inspect an installed plugin: loads it into a dedicated
    /// <see cref="BowirePluginLoadContext"/> via
    /// <see cref="BowirePluginHost"/> and reports the ALC name, the
    /// resolved shared-prefix list, every loaded assembly, and every
    /// <see cref="IBowireProtocol"/> / <see cref="IBowireProtocolServices"/>
    /// type it found. Has side effects — runs the plugin's module
    /// initializers — so it's separate from the pure-metadata
    /// <see cref="List"/> command.
    /// </summary>
    public static int Inspect(string packageId, string? pluginDir = null, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(packageId))
        {
            io.OutLine("  Usage: bowire plugin inspect <package-id> [--plugin-dir <path>]");
            return 2;
        }

        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!TryResolvePluginSubDir(dir, packageId, io, out var pluginSubDir)) return 2;
        if (!Directory.Exists(pluginSubDir))
        {
            io.OutLine(
                $"  Plugin '{packageId}' is not installed. Run 'bowire plugin install {packageId}' first.");
            return 1;
        }

        var meta = ReadPluginMetadata(pluginSubDir);

        // One-shot host for this inspect call. No Unload — the process
        // exits right after printing, so keeping the context loaded is
        // cheaper than asking the GC to collect it.
        var host = new BowirePluginHost();
        BowirePluginLoadContext ctx;
        // Plugin load surface: ALC creation, assembly load — any
        // FileLoadException, BadImageFormatException, or plugin-author
        // static-ctor failure.
#pragma warning disable CA1031 // Do not catch general exception types
        try
        {
            ctx = host.Load(pluginSubDir);
        }
        catch (Exception ex)
#pragma warning restore CA1031
        {
            io.OutLine($"  Failed to load plugin '{packageId}': {ex.Message}");
            return 1;
        }

        io.OutLine();
        io.OutLine($"  {packageId}  v{meta.DisplayVersion}");
        // Plain ASCII rule — Unicode dashes render as garbage on
        // Windows consoles that aren't in UTF-8 output-encoding mode.
        io.OutLine($"  {new string('-', packageId.Length + meta.DisplayVersion.Length + 4)}");
        io.OutLine();

        io.OutLine($"  Directory:       {pluginSubDir}");
        if (!string.IsNullOrEmpty(meta.InstalledAt))
            io.OutLine($"  Installed:       {meta.InstalledAt}");
        if (meta.Sources.Count > 0)
            io.OutLine($"  Sources:         {string.Join(", ", meta.Sources)}");

        io.OutLine();
        io.OutLine("  Load context");
        io.OutLine($"    name:          {ctx.Name}");
        io.OutLine($"    collectible:   {ctx.IsCollectible}");

        var loadedAssemblies = ctx.Assemblies.ToList();
        io.OutLine($"    assemblies:    {loadedAssemblies.Count}");
        foreach (var asm in loadedAssemblies.OrderBy(a => a.GetName().Name, StringComparer.Ordinal))
        {
            var name = asm.GetName();
            io.OutLine($"      {name.Name} {name.Version}");
        }

        io.OutLine();
        io.OutLine("  Bowire contract implementations");
        var protocols = FindImplementationsOf<IBowireProtocol>(loadedAssemblies);
        var configs = FindImplementationsOf<IBowireProtocolServices>(loadedAssemblies);
        // Mock-emitter contribution is what bowire mock picks up via
        // EnumeratePluginServices; list it here so `plugin inspect` is
        // the single source of truth for "what does this plugin give
        // the host." Plugins that only ship a protocol don't print
        // this line.
        var emitters = FindImplementationsOf<Kuestenlogik.Bowire.Mocking.IBowireMockEmitter>(loadedAssemblies);

        if (protocols.Count == 0 && configs.Count == 0 && emitters.Count == 0)
        {
            io.OutLine("    (none found — is this actually a Bowire protocol plugin?)");
        }
        else
        {
            foreach (var t in protocols)
                io.OutLine($"    IBowireProtocol          {t.FullName}");
            foreach (var t in configs)
                io.OutLine($"    IBowireProtocolServices  {t.FullName}");
            foreach (var t in emitters)
                io.OutLine($"    IBowireMockEmitter       {t.FullName}");
        }
        io.OutLine();
        return 0;
    }

    // Reflect over the context's loaded assemblies for concrete
    // implementations of the given contract interface. Swallows per-
    // assembly ReflectionTypeLoadException so one broken DLL doesn't
    // hide every other result.
    private static List<Type> FindImplementationsOf<T>(IReadOnlyList<Assembly> assemblies)
    {
        var contract = typeof(T);
        var hits = new List<Type>();
        foreach (var asm in assemblies)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null).ToArray()!;
            }
            foreach (var type in types)
            {
                if (type is null) continue;
                if (type.IsAbstract || type.IsInterface) continue;
                if (!contract.IsAssignableFrom(type)) continue;
                hits.Add(type);
            }
        }
        return hits;
    }

    /// <summary>
    /// Resolves the folder a plugin id maps to, and refuses any id that is
    /// not a plain package id. The id becomes a path segment that install
    /// creates and that update and uninstall delete recursively, so
    /// <c>..</c>, a separator or a rooted path would aim that delete at the
    /// plugin directory's parent - the whole Bowire data directory - or
    /// anywhere else on disk.
    /// </summary>
    /// <summary>
    /// Create the plugin directory, or say why it can't be and return
    /// <c>false</c> (#44). A container whose <c>~/.bowire</c> is a bind mount
    /// owned by another user used to end in an unhandled
    /// <see cref="UnauthorizedAccessException"/> and a stack trace.
    /// </summary>
    private static bool TryCreatePluginDirectory(string dir, PluginIo io)
    {
        try
        {
            Directory.CreateDirectory(dir);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            io.OutLine($"  Cannot create the plugin directory {dir}: {ex.Message}");
            io.OutLine("  Check that the user Bowire runs as may write there (in the container image that is uid 1654).");
            return false;
        }
    }

    private static bool TryResolvePluginSubDir(string pluginDirectory, string packageId, PluginIo io, out string pluginSubDir)
    {
        pluginSubDir = string.Empty;
        if (!IsValidPackageId(packageId))
        {
            io.ErrLine($"  '{packageId}' is not a valid package id.");
            io.ErrLine("  A package id uses letters, digits, '.', '-' and '_' only, e.g. Kuestenlogik.Bowire.Protocol.Mqtt.");
            return false;
        }

        var root = Path.GetFullPath(pluginDirectory);
        var candidate = Path.GetFullPath(Path.Combine(root, packageId));
        if (!string.Equals(Path.GetDirectoryName(candidate), root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.Ordinal))
        {
            io.ErrLine($"  '{packageId}' does not name a folder inside the plugin directory.");
            return false;
        }

        pluginSubDir = Path.Combine(pluginDirectory, packageId);
        return true;
    }

    /// <summary>
    /// The NuGet package-id alphabet: letters, digits, dot, dash and
    /// underscore, starting and ending on a letter, digit or underscore and
    /// never holding two dots in a row.
    /// </summary>
    internal static bool IsValidPackageId(string? packageId)
    {
        if (string.IsNullOrEmpty(packageId) || packageId.Length > 100) return false;
        if (packageId.Contains("..", StringComparison.Ordinal)) return false;
        if (!IsIdEdge(packageId[0]) || !IsIdEdge(packageId[^1])) return false;
        foreach (var c in packageId)
        {
            if (!IsIdEdge(c) && c != '.' && c != '-') return false;
        }
        return true;

        static bool IsIdEdge(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
    }

    /// <summary>Uninstall a plugin.</summary>
    public static int Uninstall(string packageId, string? pluginDir = null, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        if (string.IsNullOrWhiteSpace(packageId))
        {
            io.OutLine("  Usage: bowire plugin uninstall <package-id> [--plugin-dir <path>]");
            return 2;
        }

        var dir = BowirePluginOptions.Resolve(pluginDir).PluginDirectory;
        if (!TryResolvePluginSubDir(dir, packageId, io, out var pluginSubDir)) return 2;
        if (!Directory.Exists(pluginSubDir))
        {
            // Absent from the user tier does not mean absent (#28 Phase D).
            // A machine-wide plugin is loaded, listed, and visibly in use, so
            // "not installed" is the one thing it certainly is not — and it
            // sends the reader looking for a typo in a package id that is
            // spelled correctly.
            var machineCopy = Path.Combine(
                Kuestenlogik.Bowire.Plugins.BowirePluginRoot.MachineRoot, packageId);
            if (Directory.Exists(machineCopy))
            {
                io.ErrLine($"  '{packageId}' is installed machine-wide, not for you.");
                io.ErrLine($"  It lives in {machineCopy} and serves every account on this host,");
                io.ErrLine("  so removing it is an administrator's call. Run the uninstall elevated");
                io.ErrLine($"  with --plugin-dir \"{Kuestenlogik.Bowire.Plugins.BowirePluginRoot.MachineRoot}\" if that is you.");
                return 1;
            }

            io.OutLine($"  Plugin '{packageId}' is not installed.");
            return 1;
        }

        try { Directory.Delete(pluginSubDir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // A running Bowire process (workbench / mock) that loaded this
            // plugin holds its DLL open — Windows then refuses the delete.
            // Report it cleanly instead of crashing with an unhandled
            // UnauthorizedAccessException + stack trace.
            io.ErrLine($"  Failed to remove {packageId}: {ex.Message}");
            io.ErrLine("  A running Bowire instance may still have the plugin loaded — stop the workbench / mock and retry.");
            return 1;
        }
        io.OutLine($"  Uninstalled {packageId}.");
        return 0;
    }

    /// <summary>Show plugin subcommand help.</summary>
    public static int ShowHelp(TextWriter? stdout = null, TextWriter? stderr = null)
    {
        var io = PluginIo.Resolve(stdout, stderr);
        io.OutLine($"""
            bowire plugin -- Manage protocol plugins

            Usage: bowire plugin <command> [options]

            Commands:
              install <package-id>   Install a protocol plugin from NuGet.
              install --file <path>  Install a protocol plugin from a local .nupkg.
                                     Useful for air-gapped hosts or enterprise approval
                                     flows: download the package once, then transfer the
                                     file. Package id + version are read from the .nuspec.
              download <package-id>  Download a plugin + every transitive dependency as
                                     .nupkg files into --output. Pair with
                                     `install --file <root>.nupkg --source <outputDir>`
                                     on the offline host to complete the air-gapped flow.
              list                   List installed plugins.
              uninstall <package-id> Remove a plugin.
              update [<package-id>]  Update one installed plugin (or all installed
                                     plugins when no id is given) to the latest
                                     version on the configured source(s).
              inspect <package-id>   Load the plugin into a dedicated ALC and print
                                     its load-context name, loaded assemblies, and
                                     discovered IBowireProtocol implementations.
                                     Side-effecting (runs module initializers).

            Options:
              --verbose, -v          Expand `plugin list` output with the resolved
                                     version, install timestamp, sources, and DLL
                                     list per plugin. No effect on other commands.
              --file <path|ref>      Install without resolving from a NuGet feed:
                                     a local .nupkg (.NET plugin), or a sidecar zip
                                     given as a local path, an http(s):// URL, or an
                                     oci://registry/repo:tag registry reference.
              --output, -o <dir>     Output directory for `plugin download`. Holds
                                     the root .nupkg + every transitive dep so the
                                     folder can be transferred and used as a local
                                     NuGet source on the install host.
              --version <version>    Specific NuGet package version. On install,
                                     pins the initial version. On update, moves
                                     the plugin to exactly that version. On download,
                                     pins which version is bundled. Ignored when
                                     --file is supplied (version comes from the .nuspec).
              --source,  -s <url>    NuGet feed URL to resolve from (install / update,
                                     repeatable). Defaults to nuget.org when unset.
                                     Local folders work too — point at a directory
                                     of .nupkg files for fully-offline installs.
                                     Also bindable as the "Bowire:Plugin:Sources"
                                     array in appsettings.json.
              --plugin-dir <path>    Override the plugin directory for this command.
                                     Also accepted at the top level (applies to plugin
                                     loading in every bowire subcommand).

            Environment:
              {BowirePluginOptions.EnvVarName}      Default plugin directory (used when --plugin-dir is
                                     not passed). Falls back to ~/.bowire/plugins/.

            Examples:
              bowire plugin install MyCompany.Bowire.Protocol.Mqtt
              bowire plugin install MyCompany.Bowire.Protocol.Mqtt --version 1.2.0
              bowire plugin install MyCompany.Internal.Plugin --source https://nuget.mycorp.internal/v3/index.json
              bowire plugin install --file ./MyCompany.Bowire.Protocol.Mqtt.1.2.0.nupkg
              bowire plugin install --file ./Plugin.nupkg --source ./offline-feed/
              bowire plugin install --file ./my-sidecar.zip
              bowire plugin install --file oci://ghcr.io/acme/zenoh-sidecar:1.0.0
              bowire plugin install MyCompany.Internal.Plugin --source ./local-feed/

              # Air-gapped flow — download on a connected machine, transfer the
              # folder, then install offline.
              bowire plugin download MyCompany.Bowire.Protocol.Mqtt --output ./bundle/
              bowire plugin install --file ./bundle/mycompany.bowire.protocol.mqtt.1.2.0.nupkg \\
                                     --source ./bundle/

              bowire plugin list
              bowire plugin uninstall MyCompany.Bowire.Protocol.Mqtt
              bowire plugin list --plugin-dir ./my-plugins
              bowire plugin update MyCompany.Bowire.Protocol.Mqtt
              bowire plugin update              (updates every installed plugin)
              bowire plugin inspect MyCompany.Bowire.Protocol.Mqtt
            """);
        return 0;
    }

}
