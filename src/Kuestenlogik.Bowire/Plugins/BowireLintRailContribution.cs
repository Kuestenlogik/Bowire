// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Plugins;

/// <summary>
/// Rail contribution for the design-time Lint surface (#189). Adds a "Lint"
/// icon to the rail strip in the <c>quality</c> group; the main pane
/// (registered JS-side as <c>lintMain</c>) runs the discovered services through
/// the shared <see cref="Linting.BowireSchemaLinter"/> via <c>POST /api/lint</c>
/// and lists the findings — the browser twin of <c>bowire lint</c>. No sidebar
/// (the findings live in the main pane), and it works without an active
/// workspace, so it stays reachable at all times.
/// </summary>
internal sealed class BowireLintRailContribution : IBowireRailContribution
{
    /// <inheritdoc />
    public string Id => "lint";

    /// <inheritdoc />
    public string DisplayName => "Lint";

    // Text lines with the wavy underline every IDE paints beneath a lint
    // finding — the one glyph developers already associate with a linter.
    // The magnifier-over-text it wore before read as 'search', and the
    // plain checkmark before that was shared with the Contracts rail.
    /// <inheritdoc />
    public string IconKey => "squiggle";

    /// <inheritdoc />
    public int SortIndex => 900;

    /// <inheritdoc />
    public string Group => "quality";

    /// <inheritdoc />
    public string SidebarKind => "none";

    /// <inheritdoc />
    public string? MainPaneRendererKey => "lintMain";
}
