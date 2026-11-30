// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Threading.Channels;
using Tmds.DBus.Protocol;

namespace Kuestenlogik.Bowire.Desktop.Tests;

/// <summary>
/// A session bus of the test's own: a <c>dbus-daemon</c> started for one
/// test, so tests never share a bus and stay parallel. Ready when the daemon
/// prints its address. Null where there is no daemon (not Linux, or dbus not
/// installed).
/// </summary>
internal sealed class PrivateBus : IAsyncDisposable
{
    private readonly Process _daemon;

    private PrivateBus(Process daemon, string address)
    {
        _daemon = daemon;
        Address = address;
    }

    public string Address { get; }

    public static async Task<PrivateBus?> StartAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return null;
        var exe = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "dbus-daemon"))
            .FirstOrDefault(File.Exists);
        if (exe is null) return null;

        var daemon = Process.Start(new ProcessStartInfo(exe, "--session --nofork --print-address=1")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        // The address line is the daemon's "listening" handshake.
        var address = await daemon.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(address))
        {
            daemon.Kill();
            daemon.Dispose();
            return null;
        }
        return new PrivateBus(daemon, address.Trim());
    }

    public async ValueTask DisposeAsync()
    {
        try { _daemon.Kill(); } catch (InvalidOperationException) { }
        await _daemon.WaitForExitAsync().ConfigureAwait(false);
        _daemon.Dispose();
    }
}

/// <summary>
/// The panel's side: an <c>org.kde.StatusNotifierWatcher</c> that records
/// every item that registers with it.
/// </summary>
internal sealed class FakeWatcher : IPathMethodHandler, IAsyncDisposable
{
    private readonly Channel<string> _registered = Channel.CreateUnbounded<string>();
    private DBusConnection? _connection;

    public string Path => LinuxTray.WatcherPath;

    public bool HandlesChildPaths => false;

    public static async Task<FakeWatcher> StartAsync(string address)
    {
        var watcher = new FakeWatcher { _connection = new DBusConnection(address) };
        await watcher._connection.ConnectAsync();
        watcher._connection.AddMethodHandler(watcher);
        await watcher._connection.RequestNameAsync(LinuxTray.WatcherName);
        return watcher;
    }

    /// <summary>The next item that registered.</summary>
    public async Task<string> NextRegistrationAsync(CancellationToken ct) => await _registered.Reader.ReadAsync(ct);

    public ValueTask HandleMethodAsync(MethodContext context)
    {
        if (context.Request.MemberAsString == "RegisterStatusNotifierItem")
        {
            var service = context.Request.GetBodyReader().ReadString();
            var writer = context.CreateReplyWriter(null);
            try { context.Reply(writer.CreateMessage()); }
            finally { writer.Dispose(); }
            _registered.Writer.TryWrite(service);
        }
        else
        {
            context.ReplyUnknownMethodError();
        }
        return default;
    }

    public ValueTask DisposeAsync()
    {
        _connection?.Dispose();
        return default;
    }
}
