// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The control rail (#1185): an on-screen stick, axes, sliders and buttons
/// bound to method calls. The main pane is <c>control-rail.js</c>'s
/// <c>controlMain</c>; there is no sidebar.
/// </summary>
public sealed class BowireControlRailContribution : IBowireRailContribution
{
    /// <inheritdoc />
    public string Id => "control";

    /// <inheritdoc />
    public string DisplayName => "Control";

    /// <inheritdoc />
    public string IconKey => "joystick";

    /// <inheritdoc />
    public int SortIndex => 350;

    /// <inheritdoc />
    public string Group => "work";

    /// <inheritdoc />
    public string SidebarKind => "none";

    /// <inheritdoc />
    public string? MainPaneRendererKey => "controlMain";
}
