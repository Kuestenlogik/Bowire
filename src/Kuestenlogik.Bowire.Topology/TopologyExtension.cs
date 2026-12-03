// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Topology;

/// <summary>
/// The topology view (#1049): the nodes of a cluster, a broker or a set of
/// sidecars and the connections between them, coloured by status and
/// redrawn with each frame. Mounts on a field of the
/// <c>topology.graph</c> kind, which
/// <see cref="BowireTopology.ToJson"/> writes and the built-in detector
/// recognises. Picking a node offers the calls the plugin scoped to it.
/// </summary>
[BowireExtension]
public sealed class TopologyExtension : IBowireUiExtension
{
    /// <summary>The kind the view registers for.</summary>
    public const string Kind = "topology.graph";

    /// <inheritdoc />
    public string Id => "kuestenlogik.topology";

    /// <inheritdoc />
    public string BowireApiRange => "1.x";

    /// <inheritdoc />
    public IReadOnlyList<string> Kinds { get; } = [Kind];

    /// <inheritdoc />
    public ExtensionCapabilities Capabilities => ExtensionCapabilities.Viewer;

    /// <inheritdoc />
    public string BundleResourceName => "wwwroot/js/topology.js";

    /// <inheritdoc />
    public string? StylesResourceName => "wwwroot/css/topology.css";
}
