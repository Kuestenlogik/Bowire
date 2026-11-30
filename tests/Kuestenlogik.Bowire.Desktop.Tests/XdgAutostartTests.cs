// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Desktop.Tests;

/// <summary>
/// #1073 — "Start at login" on Linux is one desktop entry in the autostart
/// directory: written when ticked, deleted when ticked again. Plain files, so
/// these run everywhere.
/// </summary>
public sealed class XdgAutostartTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bowire-autostart-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (DirectoryNotFoundException) { }
    }

    [Fact]
    public void Off_Until_Ticked_And_Ticking_Again_Removes_The_File()
    {
        var entry = new XdgAutostart("bowire.desktop", "/opt/bowire/bowire --tray", _dir);
        Assert.False(entry.IsEnabled);

        entry.SetEnabled(true);
        Assert.True(entry.IsEnabled);
        var text = File.ReadAllText(Path.Combine(_dir, "bowire.desktop"));
        Assert.StartsWith("[Desktop Entry]\n", text, StringComparison.Ordinal);
        Assert.Contains("\nExec=/opt/bowire/bowire --tray\n", text, StringComparison.Ordinal);
        Assert.Contains("\nType=Application\n", text, StringComparison.Ordinal);

        entry.SetEnabled(false);
        Assert.False(entry.IsEnabled);
        Assert.False(File.Exists(Path.Combine(_dir, "bowire.desktop")));
    }

    [Fact]
    public void An_Entry_For_Another_Command_Does_Not_Count_As_This_One()
    {
        new XdgAutostart("bowire.desktop", "/old/bowire --tray", _dir).SetEnabled(true);

        Assert.False(new XdgAutostart("bowire.desktop", "/opt/bowire/bowire --tray", _dir).IsEnabled);
    }

    [Fact]
    public void Without_A_Directory_It_Is_The_Users_Autostart()
        => Assert.EndsWith(Path.Combine("autostart", "bowire.desktop"), new XdgAutostart("bowire.desktop", "bowire").Path, StringComparison.Ordinal);
}
