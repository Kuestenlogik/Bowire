// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using NATS.Client.Core;

namespace Kuestenlogik.Bowire.IntegrationTests.Nats;

/// <summary>
/// Boots a real <c>nats-server -js</c> by downloading the official
/// release binary from the nats-io GitHub releases and running it as a
/// subprocess — no Docker daemon required.
/// </summary>
/// <remarks>
/// <para>
/// This is the Docker-free alternative to a Testcontainers fixture.
/// Testcontainers needs a Docker daemon and pulls <c>nats:2-alpine</c>
/// from Docker Hub, whose hosted-runner pulls are rate-limited and flake
/// the CI. The nats-server release artifacts on GitHub aren't subject to
/// that limit, so the live JetStream + Services round-trip suite can run
/// on every CI pass instead of opting out via <c>Category=Docker</c>.
/// </para>
/// <para>
/// The binary is cached under the temp dir keyed by version + RID, so
/// repeated local runs download once. JetStream storage + the server log
/// live in a per-instance temp dir that's removed on dispose.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Maintainability", "CA1515:Consider making public types internal", Justification = "xUnit injects this fixture into a public test class constructor, so it must be as accessible as that constructor (CS0051 otherwise).")]
public sealed class NatsServerFixture : IAsyncLifetime
{
    // Pin a specific nats-server release so CI is reproducible. Bump
    // deliberately. v2.10.x is the current stable line.
    private const string Version = "2.10.22";

    private Process? _process;
    private string? _workDir;

    /// <summary>The <c>nats://...</c> URL the plugin can use as serverUrl.</summary>
    public string ServerUrl { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var exe = await EnsureBinaryAsync().ConfigureAwait(false);

        _workDir = SafePath.Combine(Path.GetTempPath(), "bowire-nats-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workDir);
        var jsDir = SafePath.Combine(_workDir, "js");

        // #1066 — the server's log is read as it writes it (stderr, its
        // default), and its listening line completes the wait: a handshake,
        // where the log file used to be polled every 100 ms.
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = _workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // -js JetStream, bind loopback only, our chosen port, isolated
        // storage; the log goes to stderr.
        psi.ArgumentList.Add("-js");
        psi.ArgumentList.Add("-a"); psi.ArgumentList.Add("127.0.0.1");
        // -1: nats-server picks a free port itself and never lets go of it.
        // Naming a port we found a moment earlier left a gap in which another
        // process could take it — and because readiness was a successful
        // connect to that number, the fixture would then have happily talked
        // to whatever had taken it.
        psi.ArgumentList.Add("-p"); psi.ArgumentList.Add("-1");
        psi.ArgumentList.Add("-sd"); psi.ArgumentList.Add(jsDir);
        // #1170 — log timestamps in UTC. With local ones, the first log line
        // makes Go load the local time zone, and on a Windows whose zone names
        // are not English (a German one, for instance) Go finds the zone's
        // English name by reading the display names of all ~140 zones in the
        // registry (time.toEnglishName). Under a full-suite load that walk
        // outlasted the fixture's limit: the server sat in it before its first
        // line, with an empty log and not yet listening. In UTC the log never
        // touches the local zone.
        psi.ArgumentList.Add("--logtime_utc");

        var port = await StartAndAwaitListeningAsync(psi, NatsTestConnection.DeadAfter).ConfigureAwait(false);
        ServerUrl = $"nats://127.0.0.1:{port}";

        await WarmUpJetStreamApiAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// #1178 — answer one JetStream API request before any test makes one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The server's first JetStream API request marshals the client's info,
    /// start time included, in local time (<c>processServiceImport</c> →
    /// <c>json.Marshal</c> → <c>time.initLocal</c>). That is the other place,
    /// after the log (#1170), where Go loads the local time zone, and on a
    /// Windows whose zone names are not English it walks the registry to find
    /// the English one: 75 ms to 1.6 s per server measured on a German
    /// Windows, against under 10 ms for every later request. Under a
    /// full-suite load the test's own client gave up first
    /// (<c>NatsJSApiNoResponseException</c>).
    /// </para>
    /// <para>
    /// There is no switch for it: Go reads <c>TZ</c> on Unix only, and on
    /// Windows takes the zone from the system — measured, <c>TZ=UTC</c> left
    /// the first request as slow. So the fixture pays the cost once, as part
    /// of its handshake: the server is handed over when it has answered a
    /// JetStream API request, and the zone is loaded for the rest of its life.
    /// <see cref="NatsTestConnection.DeadAfter"/> is only the point at which
    /// a server that never answers counts as failed, as for its start.
    /// </para>
    /// </remarks>
    private async Task WarmUpJetStreamApiAsync()
    {
        await using var connection = await NatsTestConnection.ConnectAsync(ServerUrl).ConfigureAwait(false);
        await connection.RequestAsync<byte[]>(
            "$JS.API.INFO",
            replyOpts: new NatsSubOpts { Timeout = NatsTestConnection.DeadAfter }).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
            _process?.Dispose();
        }
        catch { /* best-effort */ }

        try
        {
            if (_workDir is not null && Directory.Exists(_workDir))
                Directory.Delete(_workDir, recursive: true);
        }
        catch { /* best-effort temp cleanup */ }

        return ValueTask.CompletedTask;
    }

    // ---- binary acquisition --------------------------------------------

    private static async Task<string> EnsureBinaryAsync()
    {
        var (osToken, archToken) = ResolvePlatform();
        var isWindows = OperatingSystem.IsWindows();
        var ext = isWindows ? "zip" : "tar.gz";
        var assetStem = $"nats-server-v{Version}-{osToken}-{archToken}";
        var exeName = isWindows ? "nats-server.exe" : "nats-server";

        var cacheRoot = SafePath.Combine(Path.GetTempPath(), Path.Combine("bowire-nats-server", Version, $"{osToken}-{archToken}"));
        var cachedExe = SafePath.Combine(cacheRoot, exeName);
        if (File.Exists(cachedExe)) return cachedExe;

        Directory.CreateDirectory(cacheRoot);
        var url = $"https://github.com/nats-io/nats-server/releases/download/v{Version}/{assetStem}.{ext}";
        // #1120: the cache is shared by every test process on the machine.
        // Each one downloads and extracts under its own name and moves the
        // finished exe into place, so no process overwrites an exe another
        // one is running or starts one that is still being written.
        var unique = $"{Environment.ProcessId}-{Guid.NewGuid():N}";
        var archivePath = SafePath.Combine(cacheRoot, $"{assetStem}.{unique}.{ext}");
        var stagedExe = SafePath.Combine(cacheRoot, $"{exeName}.{unique}.part");

        try
        {
            await DownloadWithRetryAsync(url, archivePath).ConfigureAwait(false);

            if (isWindows)
                ExtractExeFromZip(archivePath, exeName, stagedExe);
            else
                await ExtractExeFromTarGzAsync(archivePath, exeName, stagedExe).ConfigureAwait(false);

            if (!File.Exists(stagedExe))
                throw new InvalidOperationException(
                    $"nats-server binary '{exeName}' not found in {assetStem}.{ext}");

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(stagedExe);
                File.SetUnixFileMode(stagedExe,
                    mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }

            try
            {
                File.Move(stagedExe, cachedExe, overwrite: false);
            }
            catch (IOException) when (File.Exists(cachedExe))
            {
                // Another process put its copy in place first: use that one.
            }
        }
        finally
        {
            try { File.Delete(archivePath); } catch (IOException) { /* keep cache lean, non-fatal */ }
            try { File.Delete(stagedExe); } catch (IOException) { /* only left when the move lost */ }
        }
        return cachedExe;
    }

    private static (string os, string arch) ResolvePlatform()
    {
        var os = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "darwin"
            : "linux";
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "386",
            _ => throw new PlatformNotSupportedException(
                $"No nats-server asset for {RuntimeInformation.OSArchitecture}"),
        };
        return (os, arch);
    }

    private static async Task DownloadWithRetryAsync(string url, string destPath)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        var uri = new Uri(url);
        Exception? last = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await using var src = await http.GetStreamAsync(uri).ConfigureAwait(false);
                await using var dst = File.Create(destPath);
                await src.CopyToAsync(dst).ConfigureAwait(false);
                return;
            }
            catch (Exception ex)
            {
                last = ex;
                await Task.Delay(TimeSpan.FromSeconds(attempt)).ConfigureAwait(false);
            }
        }
        throw new InvalidOperationException($"Failed to download nats-server from {url} after 3 attempts", last);
    }

    private static void ExtractExeFromZip(string archivePath, string exeName, string destExe)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        var entry = zip.Entries.FirstOrDefault(e =>
            string.Equals(e.Name, exeName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"{exeName} not in {archivePath}");
        entry.ExtractToFile(destExe, overwrite: true);
    }

    private static async Task ExtractExeFromTarGzAsync(string archivePath, string exeName, string destExe)
    {
        await using var fs = File.OpenRead(archivePath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        await using var tar = new TarReader(gz);
        TarEntry? entry;
        while ((entry = await tar.GetNextEntryAsync().ConfigureAwait(false)) is not null)
        {
            // Entries look like nats-server-v2.10.22-linux-amd64/nats-server
            if (entry.EntryType is TarEntryType.RegularFile
                && Path.GetFileName(entry.Name).Equals(exeName, StringComparison.Ordinal))
            {
                await entry.ExtractToFileAsync(destExe, overwrite: true).ConfigureAwait(false);
                return;
            }
        }
        throw new InvalidOperationException($"{exeName} not in {archivePath}");
    }

    // ---- process readiness ---------------------------------------------

    /// <summary>
    /// Start nats-server and wait for the port it announces in its log. The
    /// announcement is also the readiness signal: it is written after the
    /// listener is up.
    /// </summary>
    /// <remarks>
    /// The log is read from stderr as it is written, so the wait ends the
    /// moment the line arrives, and a server that exits first fails it with
    /// its log attached. The limit is only the point at which a server that
    /// never announces anything counts as failed; its log goes with it.
    /// <para>
    /// #1165 — the output is read on threads of the fixture's own, not with
    /// <see cref="Process.BeginErrorReadLine"/>: its callbacks run on the
    /// thread pool, and in a test process busy with other tests they waited
    /// past the limit while the server had long announced its port.
    /// </para>
    /// </remarks>
    private async Task<int> StartAndAwaitListeningAsync(ProcessStartInfo psi, TimeSpan limit)
    {
        // "[1234] ... Listening for client connections on 127.0.0.1:54321"
        var listening = new Regex(
            @"Listening for client connections on [^:\s]+:(\d+)",
            RegexOptions.CultureInvariant);
        var log = new System.Text.StringBuilder();
        var announced = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnLine(string line)
        {
            lock (log) log.AppendLine(line);
            var match = listening.Match(line);
            if (match.Success) announced.TrySetResult(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        }

        var process = new Process { StartInfo = psi };
        _process = process;
        if (!process.Start()) throw new InvalidOperationException("nats-server did not start.");

        // The server's log (stderr): its end is the server's end, so a server
        // that exits before it listens fails the wait with its log.
        StartReader("nats-server stderr", process.StandardError, OnLine, atEnd: () =>
        {
            if (announced.Task.IsCompleted) return; // ended by the fixture's dispose
            int code;
            try
            {
                process.WaitForExit();
                code = process.ExitCode;
            }
            catch (InvalidOperationException) { return; } // disposed meanwhile
            string text;
            lock (log) text = log.ToString();
            announced.TrySetException(new InvalidOperationException(
                $"nats-server exited before it listened (code {code}). Log: {text}"));
        });
        StartReader("nats-server stdout", process.StandardOutput, OnLine, atEnd: null);

        try
        {
            return await announced.Task.WaitAsync(limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            string text;
            lock (log) text = log.ToString();
            // #1160 — whether the server was starved or stuck: a starved one
            // has had next to no CPU in all that time.
            var state = process.HasExited
                ? $"exited with {process.ExitCode}"
                : $"still running, {process.TotalProcessorTime.TotalMilliseconds:F0} ms CPU so far";
            throw new TimeoutException(
                $"nats-server did not report a listening port within {limit} ({state}). Log: {text}");
        }
    }

    // Read every line on a thread of its own, until the stream ends.
    private static void StartReader(string name, StreamReader reader, Action<string> onLine, Action? atEnd)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (reader.ReadLine() is { } line) onLine(line);
            }
            catch (IOException) { /* the pipe broke with the process */ }
            catch (ObjectDisposedException) { /* disposed with the fixture */ }
            atEnd?.Invoke();
        })
        {
            IsBackground = true,
            Name = name,
        };
        thread.Start();
    }
}
