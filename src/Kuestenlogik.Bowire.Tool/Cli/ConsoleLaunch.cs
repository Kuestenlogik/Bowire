// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// #1076 — whether <c>bowire.exe</c> was started from a terminal or from the
/// desktop (Explorer, the Start menu, the autostart), which decides whether it
/// shows a tray item. One executable for both: its manifest asks Windows 11
/// 24H2 and later not to allocate a console when it starts outside one
/// (<c>consoleAllocationPolicy</c> <c>detached</c>); an older Windows ignores
/// that and allocates one, which a desktop launch then releases.
/// </summary>
internal static partial class ConsoleLaunch
{
    /// <summary>What a launch does with its console.</summary>
    /// <param name="Tray">Show the tray item: there is no terminal to show or stop Bowire by.</param>
    /// <param name="ReleaseConsole">Free the console Windows created for this process alone.</param>
    internal readonly record struct Decision(bool Tray, bool ReleaseConsole);

    /// <summary>
    /// The decision for a process that has a console or not, shared with
    /// <paramref name="consoleProcessCount"/> processes (itself included),
    /// whose output goes to a file or pipe or not.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>Output to a file or pipe: a script runs Bowire and reads it. No tray, nothing released.</item>
    ///   <item>No console: a desktop launch on 24H2 and later. The tray.</item>
    ///   <item>A console only this process uses: one an older Windows made for a desktop launch.
    ///   Released, and the tray. Released only then: a console another process shares belongs
    ///   to a terminal.</item>
    ///   <item>A console shared with others: a terminal. As before, no tray.</item>
    /// </list>
    /// </remarks>
    internal static Decision Decide(bool hasConsole, int consoleProcessCount, bool outputRedirected)
    {
        if (outputRedirected) return new Decision(Tray: false, ReleaseConsole: false);
        if (!hasConsole) return new Decision(Tray: true, ReleaseConsole: false);
        return consoleProcessCount == 1
            ? new Decision(Tray: true, ReleaseConsole: true)
            : new Decision(Tray: false, ReleaseConsole: false);
    }

    private static Decision? s_applied;

    /// <summary>
    /// Decide for this process, once, and release a console of its own. False
    /// off Windows, where a desktop launch is told apart elsewhere.
    /// </summary>
    internal static bool IsDesktopLaunch()
    {
        if (!OperatingSystem.IsWindows()) return false;
        s_applied ??= Apply();
        return s_applied.Value.Tray;
    }

    [SupportedOSPlatform("windows")]
    private static Decision Apply()
    {
        // The processes attached to this process's console; none when it has
        // no console. A terminal counts as one of them (the shell, or the
        // pseudo-console host of Windows Terminal), so a console of our own
        // is one with exactly one process.
        var ids = new uint[4];
        var count = (int)GetConsoleProcessList(ids, (uint)ids.Length);
        var decision = Decide(count > 0, count, IsRedirected(StdOutputHandle));
        if (decision.ReleaseConsole && FreeConsole())
        {
            // The handles of the released console are gone; what would still
            // be written to them goes nowhere instead of failing.
            Console.SetOut(TextWriter.Null);
            Console.SetError(TextWriter.Null);
        }
        return decision;
    }

    private const int StdOutputHandle = -11;
    private const uint FileTypeDisk = 0x0001;
    private const uint FileTypePipe = 0x0003;

    [SupportedOSPlatform("windows")]
    private static bool IsRedirected(int stdHandle)
    {
        var handle = GetStdHandle(stdHandle);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;
        var type = GetFileType(handle);
        return type is FileTypeDisk or FileTypePipe;
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetConsoleProcessList([Out] uint[] processList, uint processCount);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetStdHandle(int stdHandle);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetFileType(IntPtr handle);
}
