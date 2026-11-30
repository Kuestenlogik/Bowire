// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// #1071 — a Chromium-based browser (Chrome, Edge, Chromium) a test opens a
/// page in, headless or as a visible window. Bowire ships no browser: it uses
/// the one the machine has, or the one <c>Bowire:Browser:Path</c> /
/// <c>BOWIRE_BROWSER</c> names.
/// </summary>
internal sealed class ChromiumBrowser : IDisposable
{
    private readonly Process _process;
    private readonly string _profile;

    private ChromiumBrowser(Process process, string profile)
    {
        _process = process;
        _profile = profile;
    }

    /// <summary>The executable a run uses: the configured one, else the first known install found; null when there is none.</summary>
    public static string? Find(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return File.Exists(configured) ? configured : null;
        foreach (var candidate in Candidates())
        {
            if (Path.IsPathRooted(candidate))
            {
                if (File.Exists(candidate)) return candidate;
                continue;
            }
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var path = Path.Combine(dir, candidate);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("LOCALAPPDATA") })
            {
                if (string.IsNullOrEmpty(root)) continue;
                yield return Path.Combine(root, "Google", "Chrome", "Application", "chrome.exe");
                yield return Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
                yield return Path.Combine(root, "Chromium", "Application", "chrome.exe");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome";
            yield return "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge";
            yield return "/Applications/Chromium.app/Contents/MacOS/Chromium";
        }
        else
        {
            yield return "google-chrome";
            yield return "google-chrome-stable";
            yield return "chromium";
            yield return "chromium-browser";
            yield return "microsoft-edge";
        }
    }

    /// <summary>
    /// The arguments for opening <paramref name="url"/>: a profile of its own, no
    /// first-run prompts, and either no window at all or one app window.
    /// </summary>
    internal static IReadOnlyList<string> ArgumentsFor(string url, string profile, bool headed)
    {
        var args = new List<string>
        {
            "--user-data-dir=" + profile,
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-extensions",
            "--disable-sync",
        };
        if (headed)
        {
            args.Add("--app=" + url);
        }
        else
        {
            args.Add("--headless=new");
            args.Add("--disable-gpu");
            args.Add(url);
        }
        return args;
    }

    /// <summary>Open <paramref name="url"/> in <paramref name="executable"/>.</summary>
    public static ChromiumBrowser Open(string executable, string url, bool headed)
    {
        var profile = Directory.CreateTempSubdirectory("bowire-browser-").FullName;
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = !headed,
        };
        foreach (var arg in ArgumentsFor(url, profile, headed)) info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new InvalidOperationException($"{executable} did not start.");
        // The browser's own chatter is not the test's output; read and drop it
        // so a full pipe never stalls it.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new ChromiumBrowser(process, profile);
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            _process.WaitForExit();
        }
        catch (InvalidOperationException) { /* already gone */ }
        _process.Dispose();
        try { Directory.Delete(_profile, recursive: true); } catch (IOException) { /* a file still held; the temp folder is cleaned later */ } catch (UnauthorizedAccessException) { /* likewise */ }
    }
}
