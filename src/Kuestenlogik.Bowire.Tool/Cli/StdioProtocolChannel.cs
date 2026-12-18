// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Kuestenlogik.Bowire.App.Cli;

/// <summary>
/// #1231 — <c>bowire mcp serve</c> on stdio keeps the protocol on a handle of
/// its own and points the process's standard output at stderr, so nothing
/// but JSON-RPC reaches the client.
/// </summary>
/// <remarks>
/// <para>
/// Sending the console logger to stderr was not enough: a plugin's native
/// library writes to the process's standard output directly, past
/// <see cref="Console.Out"/>. The onboardapi plugin's CycloneDDS runtime
/// prints a warning there when the first call opens a DDS participant, and
/// the client then reads a line that is not JSON-RPC and gives up.
/// </para>
/// <para>
/// <see cref="Claim"/> therefore moves the operating system's standard output,
/// not just <see cref="Console.Out"/>: on Unix file descriptor 1, on Windows
/// the process's standard output handle and the C runtime's descriptor 1. The
/// original output stays open on a duplicate that only the MCP transport
/// writes to. Program.cs claims it before any plugin loads, so whatever a
/// plugin prints, managed or native, lands in the log on stderr.
/// </para>
/// </remarks>
internal static partial class StdioProtocolChannel
{
    private static readonly Lock Gate = new();
    private static Stream? s_output;

    /// <summary>
    /// The stream the protocol is written to once <see cref="Claim"/> ran;
    /// null before, and when the platform refused the move.
    /// </summary>
    internal static Stream? Output
    {
        get { lock (Gate) return s_output; }
    }

    /// <summary>
    /// True when <paramref name="args"/> start the MCP server on stdio:
    /// <c>mcp serve</c> without <c>--bind http</c> (stdio is the default).
    /// </summary>
    internal static bool AppliesTo(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var serveAt = -1;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "mcp" && args[i + 1] == "serve") { serveAt = i + 1; break; }
        }
        if (serveAt < 0) return false;

        for (var i = serveAt + 1; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--") break;
            if (arg == "--bind")
            {
                return i + 1 >= args.Count || args[i + 1] == "stdio";
            }
            if (arg.StartsWith("--bind=", StringComparison.Ordinal) || arg.StartsWith("--bind:", StringComparison.Ordinal))
            {
                return arg["--bind=".Length..] == "stdio";
            }
        }
        return true;
    }

    /// <summary>
    /// Move the process's standard output to stderr and keep the original
    /// for the protocol. Runs once; later calls return the same stream.
    /// </summary>
    /// <returns>The protocol stream, or null where the move failed (the
    /// server then falls back to the plain stdio transport).</returns>
    internal static Stream? Claim()
    {
        lock (Gate)
        {
            if (s_output is not null) return s_output;
            s_output = Divert();
            if (s_output is not null)
            {
                // Managed writes follow the operating system's output, but
                // Console.Out may already exist and hold the old one.
                Console.SetOut(Console.Error);
            }
            return s_output;
        }
    }

    /// <summary>
    /// Forget the claim and close the protocol stream. Only for tests that
    /// claimed with pipes in place of the standard handles and put them back.
    /// </summary>
    internal static void Release()
    {
        lock (Gate)
        {
            s_output?.Dispose();
            s_output = null;
        }
    }

    /// <summary>
    /// The move itself, without the process-wide bookkeeping, so tests can
    /// run it against pipes they put in place of the standard handles.
    /// </summary>
    internal static Stream? Divert()
    {
        if (OperatingSystem.IsWindows()) return DivertWindows();
        return DivertUnix();
    }

    /// <summary>The duplicate as a write-only, unbuffered stream that owns it.</summary>
#pragma warning disable CA2000 // the stream owns the handle from here on; the catch disposes it when the stream could not be made
    private static FileStream Wrap(nint handle)
    {
        var owned = new SafeFileHandle(handle, ownsHandle: true);
        try
        {
            return new FileStream(owned, FileAccess.Write, bufferSize: 0);
        }
        catch
        {
            owned.Dispose();
            throw;
        }
    }
#pragma warning restore CA2000

    // -------------------- Unix --------------------

    private const int StdOutFd = 1;
    private const int StdErrFd = 2;
    private const int LinuxFDupFdCloexec = 1030;

    private static FileStream? DivertUnix()
    {
        // Linux: a duplicate that a child process does not inherit, so a
        // sidecar plugin never holds the client's pipe open. fcntl is
        // variadic, which is safe to call this way on Linux only.
        var saved = OperatingSystem.IsLinux()
            ? Fcntl(StdOutFd, LinuxFDupFdCloexec, 3)
            : Dup(StdOutFd);
        if (saved < 0) return null;

        if (Dup2(StdErrFd, StdOutFd) < 0)
        {
            Close(saved);
            return null;
        }

        return Wrap(saved);
    }

    [LibraryImport("libc", EntryPoint = "dup", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Dup(int fd);

    [LibraryImport("libc", EntryPoint = "dup2", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Dup2(int oldFd, int newFd);

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Fcntl(int fd, int cmd, int arg);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static partial int Close(int fd);

    // -------------------- Windows --------------------

    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint DuplicateSameAccess = 0x2;

    // Excluded from coverage: these calls can only execute on Windows, and the
    // coverage run is on Linux, so the lines are unreachable there. The Unix
    // move beside it is tested against pipes (StdioProtocolChannelDivertTests).
    [ExcludeFromCodeCoverage]
    [SupportedOSPlatform("windows")]
    private static FileStream? DivertWindows()
    {
        var output = GetStdHandle(StdOutputHandle);
        var error = GetStdHandle(StdErrorHandle);
        if (output == IntPtr.Zero || output == new IntPtr(-1)) return null;
        if (error == IntPtr.Zero || error == new IntPtr(-1)) return null;

        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, output, process, out var saved, 0, inheritHandle: false, DuplicateSameAccess))
            return null;

        if (!SetStdHandle(StdOutputHandle, error))
        {
            CloseHandle(saved);
            return null;
        }

        // A native library on the shared C runtime writes to its descriptor 1,
        // which the runtime opened from the handle above at process start.
        // One that links the runtime statically reads the standard handle when
        // it loads, which now is stderr.
        try { _ = UcrtDup2(StdErrFd, StdOutFd); }
        catch (DllNotFoundException) { /* no shared C runtime in this process */ }
        catch (EntryPointNotFoundException) { /* ditto */ }

        return Wrap(saved);
    }

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetStdHandle(int stdHandle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetStdHandle(int stdHandle, IntPtr handle);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(
        IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess, out IntPtr targetHandle,
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint options);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("ucrtbase.dll", EntryPoint = "_dup2")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int UcrtDup2(int oldFd, int newFd);
}
