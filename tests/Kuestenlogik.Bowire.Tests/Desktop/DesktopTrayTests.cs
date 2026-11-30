// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App.Cli;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Tests.Desktop;

/// <summary>
/// #687 — how the tool wires the tray: the status names the port, Quit stops
/// the host the way Ctrl+C does, Open opens the browser at the workbench, and
/// only a desktop launch shows a tray at all (#1076).
/// </summary>
public sealed class DesktopTrayTests
{
    [Fact]
    public async Task Quit_Stops_The_Host_And_Open_Opens_The_Workbench()
    {
        var lifetime = new RecordingLifetime();
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var options = DesktopTray.Options("http://localhost:5080/", lifetime, (url, _) =>
        {
            opened.TrySetResult(url);
            return Task.CompletedTask;
        });

        Assert.Equal("Bowire on port 5080", options.Status);
        options.Quit();
        Assert.True(lifetime.Stopped);
        options.Open();
        Assert.Equal("http://localhost:5080/", await opened.Task.WaitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Start_At_Login_Runs_The_Launcher_That_Is_Running()
    {
        var options = DesktopTray.Options("http://localhost:5080/", new RecordingLifetime(), (_, _) => Task.CompletedTask);

        if (OperatingSystem.IsWindows()) Assert.NotNull(options.StartAtLogin);
        else Assert.Null(options.StartAtLogin);
    }

    [Fact]
    public void A_Process_Whose_Output_A_Runner_Reads_Shows_No_Tray()
    {
        // The test host's output goes to the test runner: not a desktop launch,
        // no tray, nothing reported.
        var reported = false;
        Assert.False(DesktopTray.IsWindowedLaunch);
        Assert.Null(DesktopTray.TryStart("http://localhost:5080/", new RecordingLifetime(), (_, _) => Task.CompletedTask, _ => reported = true));
        Assert.False(reported);
    }

    // #1076 — one executable: the console it was started with tells a desktop
    // launch from a terminal, and only a console of its own is released.
    [Theory]
    [InlineData(false, 0, false, true, false)]  // 24H2+, started from Explorer: no console, the tray
    [InlineData(true, 1, false, true, true)]    // older Windows, started from Explorer: its own console, released
    [InlineData(true, 2, false, false, false)]  // a terminal: the shell shares the console, kept, no tray
    [InlineData(true, 3, false, false, false)]  // a terminal with more on it
    [InlineData(false, 0, true, false, false)]  // a script reads the output: no tray
    [InlineData(true, 1, true, false, false)]   // a console of its own, but the output goes to a file: kept
    public void The_Console_It_Started_With_Decides_Tray_And_Release(
        bool hasConsole, int consoleProcesses, bool redirected, bool tray, bool release)
    {
        var decision = ConsoleLaunch.Decide(hasConsole, consoleProcesses, redirected);

        Assert.Equal(tray, decision.Tray);
        Assert.Equal(release, decision.ReleaseConsole);
    }

    [Fact]
    public void A_Start_At_Login_Entry_For_The_Former_Launcher_Moves_To_This_Executable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var key = @"Software\Kuestenlogik\BowireTests\Run-" + Guid.NewGuid().ToString("N");
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "bowire-1076");
            new Kuestenlogik.Bowire.Desktop.StartAtLogin("Bowire", "\"" + Path.Combine(dir, "bowirew.exe") + "\"", key).Set(true);

            var entry = DesktopTray.StartAtLoginFor(Path.Combine(dir, "bowire.exe"), key);

            Assert.True(entry.IsEnabled);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void Without_A_Former_Entry_Start_At_Login_Stays_Off()
    {
        if (!OperatingSystem.IsWindows()) return;
        var key = @"Software\Kuestenlogik\BowireTests\Run-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.False(DesktopTray.StartAtLoginFor(Path.Combine(Path.GetTempPath(), "bowire.exe"), key).IsEnabled);
        }
        finally
        {
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
        }
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }
}
