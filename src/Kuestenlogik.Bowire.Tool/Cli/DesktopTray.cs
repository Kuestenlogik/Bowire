// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Desktop;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// #687 — the tray item of a desktop launch. Started from Explorer, the
/// Start menu or the autostart, <c>bowire.exe</c> has no console (#1076,
/// <see cref="ConsoleLaunch"/>), so the tray is how the user sees that Bowire
/// runs and how they stop it. In a terminal it shows none: the console is its
/// handle, as before.
/// </summary>
internal static class DesktopTray
{
    /// <summary>The executable 2.11's desktop launches went through; gone since #1076.</summary>
    private const string FormerWindowedLauncher = "bowirew.exe";

    /// <summary>Whether this process was started from the desktop rather than a terminal or a script.</summary>
    public static bool IsWindowedLaunch => ConsoleLaunch.IsDesktopLaunch();

    /// <summary>
    /// Show the tray item for the workbench at <paramref name="url"/>; Quit
    /// stops the host the way Ctrl+C does. Null when there is no tray: not a
    /// windowed launch, a platform without one, or the desktop package not
    /// deployed, in which case the tool runs exactly as it did without it.
    /// </summary>
    public static IDisposable? TryStart(string url, IHostApplicationLifetime lifetime, Func<string, CancellationToken, Task> openBrowser, Action<string>? report = null)
    {
        if (!IsWindowedLaunch) return null;
        try
        {
            var tray = Start(url, lifetime, openBrowser);
            if (tray is null) report?.Invoke("this platform or desktop session offers no notification area");
            return tray;
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            report?.Invoke("Kuestenlogik.Bowire.Desktop is not deployed (" + ex.GetType().Name + ")");
            return null;
        }
    }

    // Its own method, not inlined: a missing Kuestenlogik.Bowire.Desktop
    // assembly fails when this is compiled, inside the catch above.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IDisposable? Start(string url, IHostApplicationLifetime lifetime, Func<string, CancellationToken, Task> openBrowser)
        => BowireTray.Start(Options(url, lifetime, openBrowser));

    /// <summary>What the item shows and does for the workbench at <paramref name="url"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static BowireTrayOptions Options(string url, IHostApplicationLifetime lifetime, Func<string, CancellationToken, Task> openBrowser)
    {
        var port = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Port : 0;
        return new BowireTrayOptions
        {
            Status = port > 0 ? $"Bowire on port {port}" : "Bowire",
            Open = () => _ = Task.Run(() => openBrowser(url, CancellationToken.None)),
            Quit = lifetime.StopApplication,
            StartAtLogin = OperatingSystem.IsWindows() && Environment.ProcessPath is { } path
                ? StartAtLoginFor(path)
                : null,
        };
    }

    // #1076: a start-at-login entry 2.11 wrote names bowirew.exe beside this
    // executable, which is gone; it is moved to this executable, so the user's
    // choice survives the update.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static StartAtLogin StartAtLoginFor(string path, string keyPath = StartAtLogin.RunKey)
    {
        var entry = new StartAtLogin("Bowire", "\"" + path + "\"", keyPath);
        var dir = Path.GetDirectoryName(path);
        if (dir is not null)
        {
            var former = new StartAtLogin("Bowire", "\"" + Path.Combine(dir, FormerWindowedLauncher) + "\"", keyPath);
            if (former.IsEnabled) entry.Set(true);
        }
        return entry;
    }
}
