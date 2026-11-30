// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Desktop;

/// <summary>
/// #1073 — "Start at login" on Linux: one desktop entry in the user's XDG
/// autostart directory (<c>$XDG_CONFIG_HOME/autostart</c>, else
/// <c>~/.config/autostart</c>), which KDE, GNOME, Xfce and the other desktops
/// that follow the XDG Autostart specification run at login. Off unless the
/// user ticks it; ticking it again deletes the file.
/// </summary>
/// <param name="fileName">The file's name, e.g. <c>bowire.desktop</c>.</param>
/// <param name="exec">The entry's <c>Exec</c> line: the executable and its arguments.</param>
/// <param name="directory">The autostart directory; null for the user's own. Tests pass a scratch directory.</param>
public sealed class XdgAutostart(string fileName, string exec, string? directory = null) : ILoginEntry
{
    /// <summary>The file the entry is.</summary>
    public string Path { get; } = System.IO.Path.Combine(directory ?? UserDirectory(), fileName);

    /// <summary>The user's autostart directory, as the XDG Base Directory specification names it.</summary>
    public static string UserDirectory()
    {
        var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(config) || !System.IO.Path.IsPathRooted(config))
            config = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return System.IO.Path.Combine(config, "autostart");
    }

    /// <inheritdoc/>
    public bool IsEnabled
    {
        get
        {
            try
            {
                return File.Exists(Path) && File.ReadLines(Path).Any(line => string.Equals(line, "Exec=" + exec, StringComparison.Ordinal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <inheritdoc/>
    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            File.Delete(Path);
            return;
        }
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(Path, Content(exec));
    }

    /// <summary>The entry the file holds.</summary>
    internal static string Content(string exec) =>
        "[Desktop Entry]\n" +
        "Type=Application\n" +
        "Name=Bowire\n" +
        "Comment=The API workbench, in the notification area\n" +
        "Exec=" + exec + "\n" +
        "Icon=bowire\n" +
        "Terminal=false\n" +
        "X-GNOME-Autostart-enabled=true\n";
}
