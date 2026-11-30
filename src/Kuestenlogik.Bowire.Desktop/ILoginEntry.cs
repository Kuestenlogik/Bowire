// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Desktop;

/// <summary>
/// The entry the tray's <b>Start at login</b> item toggles: a value under the
/// Run key on Windows (<see cref="StartAtLogin"/>), an XDG autostart file on
/// Linux (<see cref="XdgAutostart"/>, #1073).
/// </summary>
public interface ILoginEntry
{
    /// <summary>Whether the entry is there and starts this command.</summary>
    bool IsEnabled { get; }

    /// <summary>Add or remove the entry.</summary>
    void SetEnabled(bool enabled);
}
