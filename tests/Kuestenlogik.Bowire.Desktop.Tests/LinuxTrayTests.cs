// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Tmds.DBus.Protocol;

namespace Kuestenlogik.Bowire.Desktop.Tests;

/// <summary>
/// #1073 — the Linux tray item over a real D-Bus: it registers with the
/// watcher, a panel reading its properties and menu finds the status, Open,
/// Start at login and Quit, and a click reaches the callbacks. Each test runs
/// its own <c>dbus-daemon</c>; without one (not Linux, or dbus not installed)
/// the tests are skipped.
/// </summary>
public sealed class LinuxTrayTests : IAsyncDisposable
{
    private readonly string _autostart = Path.Combine(Path.GetTempPath(), "bowire-tray-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _quit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<IAsyncDisposable> _owned = [];
    private LinuxTray? _tray;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        _tray?.Dispose();
        for (var i = _owned.Count - 1; i >= 0; i--) await _owned[i].DisposeAsync();
        try { Directory.Delete(_autostart, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    private BowireTrayOptions Options(bool withLogin = true) => new()
    {
        Status = "Bowire on port 5080",
        Open = () => _opened.TrySetResult(),
        Quit = () => _quit.TrySetResult(),
        LoginEntry = withLogin ? new XdgAutostart("bowire.desktop", "/opt/bowire/bowire --tray", _autostart) : null,
    };

    private async Task<PrivateBus> BusAsync()
    {
        var bus = await PrivateBus.StartAsync(Ct);
        Assert.SkipWhen(bus is null, "needs Linux with dbus-daemon on the PATH");
        _owned.Add(bus!);
        return bus!;
    }

    private async Task<FakeWatcher> WatcherAsync(PrivateBus bus)
    {
        var watcher = await FakeWatcher.StartAsync(bus.Address);
        _owned.Add(watcher);
        return watcher;
    }

    // Tmds.DBus continues an await on the connection's receive loop; a
    // blocking TryStart there would stall the watcher it waits for. The tool
    // calls it from the host's start, never from a D-Bus continuation.
    private static Task<LinuxTray?> StartTrayAsync(BowireTrayOptions options, PrivateBus bus)
        => Task.Run(() => LinuxTray.TryStart(options, bus.Address), Ct);

    private static async Task<DBusConnection> ClientAsync(PrivateBus bus)
    {
        var client = new DBusConnection(bus.Address);
        try
        {
            await client.ConnectAsync();
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---- registration ----

    [Fact]
    public async Task Without_A_Watcher_There_Is_No_Item()
    {
        var bus = await BusAsync();

        Assert.Null(await StartTrayAsync(Options(), bus));
    }

    [Fact]
    public async Task The_Item_Registers_With_The_Watcher_Under_Its_Own_Name()
    {
        var bus = await BusAsync();
        var watcher = await WatcherAsync(bus);

        _tray = await StartTrayAsync(Options(), bus);

        Assert.NotNull(_tray);
        Assert.Equal(_tray.ServiceName, await watcher.NextRegistrationAsync(Ct));
    }

    [Fact]
    public async Task A_Watcher_That_Comes_Back_Is_Told_Again()
    {
        var bus = await BusAsync();
        var first = await WatcherAsync(bus);
        _tray = await StartTrayAsync(Options(), bus);
        await first.NextRegistrationAsync(Ct);

        await first.DisposeAsync();
        var second = await WatcherAsync(bus);

        Assert.Equal(_tray!.ServiceName, await second.NextRegistrationAsync(Ct));
    }

    // ---- what a panel reads ----

    [Fact]
    public async Task A_Panel_Reads_The_Items_Properties()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        _tray = (await StartTrayAsync(Options(), bus))!;
        using var client = await ClientAsync(bus);

        var props = await DBusCalls.GetAllAsync(client, _tray.ServiceName, LinuxTray.ItemPath, LinuxTray.ItemInterface);

        Assert.Equal("bowire", props["Id"].GetString());
        Assert.Equal("ApplicationStatus", props["Category"].GetString());
        Assert.Equal("Active", props["Status"].GetString());
        Assert.Equal(LinuxTray.MenuPath, props["Menu"].GetObjectPathAsString());
        Assert.False(props["ItemIsMenu"].GetBool());
        var pixmaps = props["IconPixmap"];
        Assert.Equal(4, pixmaps.Count);
        for (var i = 0; i < pixmaps.Count; i++)
        {
            var pixmap = pixmaps.GetItem(i);
            var size = pixmap.GetItem(0).GetInt32();
            Assert.Equal(size, pixmap.GetItem(1).GetInt32());
            Assert.Equal(size * size * 4, pixmap.GetItem(2).GetArray<byte>().Length);
        }
        Assert.Equal("Bowire on port 5080", props["ToolTip"].GetItem(3).GetString());
    }

    [Fact]
    public async Task The_Menu_Holds_Status_Open_Start_At_Login_And_Quit()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        _tray = (await StartTrayAsync(Options(), bus))!;
        using var client = await ClientAsync(bus);

        var items = await DBusCalls.GetLayoutAsync(client, _tray.ServiceName);

        Assert.Equal(
            ["Bowire on port 5080", "", "Open Bowire", "Start at login", "Quit"],
            items.Select(item => item.Props.TryGetValue("label", out var label) ? label.GetString() : "").ToArray());
        var status = items.Single(item => item.Id == LinuxTray.IdStatus);
        Assert.False(status.Props["enabled"].GetBool());
        Assert.Equal("separator", items.Single(item => item.Id == LinuxTray.IdSeparator).Props["type"].GetString());
        var login = items.Single(item => item.Id == LinuxTray.IdStartAtLogin);
        Assert.Equal("checkmark", login.Props["toggle-type"].GetString());
        Assert.Equal(0, login.Props["toggle-state"].GetInt32());
    }

    [Fact]
    public async Task Without_A_Login_Entry_The_Menu_Has_No_Start_At_Login()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        _tray = (await StartTrayAsync(Options(withLogin: false), bus))!;
        using var client = await ClientAsync(bus);

        var items = await DBusCalls.GetLayoutAsync(client, _tray.ServiceName);

        Assert.DoesNotContain(items, item => item.Id == LinuxTray.IdStartAtLogin);
    }

    // ---- what a click does ----

    [Fact]
    public async Task Open_And_Quit_Reach_The_Callbacks()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        _tray = (await StartTrayAsync(Options(), bus))!;
        using var client = await ClientAsync(bus);

        await DBusCalls.ClickAsync(client, _tray.ServiceName, LinuxTray.IdOpen);
        await _opened.Task.WaitAsync(Ct);

        await DBusCalls.ClickAsync(client, _tray.ServiceName, LinuxTray.IdQuit);
        await _quit.Task.WaitAsync(Ct);
    }

    [Fact]
    public async Task A_Click_On_The_Icon_Opens_The_Workbench()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        _tray = (await StartTrayAsync(Options(), bus))!;
        using var client = await ClientAsync(bus);

        await DBusCalls.ActivateAsync(client, _tray.ServiceName);

        await _opened.Task.WaitAsync(Ct);
    }

    [Fact]
    public async Task Start_At_Login_Writes_And_Removes_The_Autostart_File_And_Tells_The_Panel()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        _tray = (await StartTrayAsync(Options(), bus))!;
        using var client = await ClientAsync(bus);
        var file = Path.Combine(_autostart, "bowire.desktop");
        var updates = await DBusCalls.WatchLayoutUpdatesAsync(client, _tray.ServiceName);
        _owned.Add(updates);

        await DBusCalls.ClickAsync(client, _tray.ServiceName, LinuxTray.IdStartAtLogin);
        await updates.NextAsync(Ct);
        Assert.True(File.Exists(file));
        var login = (await DBusCalls.GetLayoutAsync(client, _tray.ServiceName)).Single(item => item.Id == LinuxTray.IdStartAtLogin);
        Assert.Equal(1, login.Props["toggle-state"].GetInt32());

        await DBusCalls.ClickAsync(client, _tray.ServiceName, LinuxTray.IdStartAtLogin);
        await updates.NextAsync(Ct);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Disposing_The_Tray_Leaves_The_Bus()
    {
        var bus = await BusAsync();
        await WatcherAsync(bus);
        var tray = (await StartTrayAsync(Options(), bus))!;
        using var client = await ClientAsync(bus);
        var name = tray.ServiceName;
        Assert.Contains(name, await client.ListServicesAsync());

        var gone = await DBusCalls.WatchNameGoneAsync(client, name);
        _owned.Add(gone);
        tray.Dispose();

        await gone.NextAsync(Ct);
    }
}
