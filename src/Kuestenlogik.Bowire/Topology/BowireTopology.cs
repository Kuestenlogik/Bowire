// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kuestenlogik.Bowire.Topology;

/// <summary>
/// #1049 — what is connected to what: the members of a cluster, the brokers
/// of a messaging system, the sidecars a host talks to. A plugin answers a
/// call (or streams frames) carrying one in a top-level <c>topology</c>
/// field, <see cref="ToJson"/> writes that shape, and the workbench draws it
/// as a graph that follows each new frame. Every frame is the whole picture,
/// not a change to the last one.
/// </summary>
/// <param name="Nodes">The nodes; each <see cref="BowireTopologyNode.Id"/> is unique.</param>
/// <param name="Edges">The connections between them, if the plugin knows them.</param>
public sealed record BowireTopology(
    IReadOnlyList<BowireTopologyNode> Nodes,
    IReadOnlyList<BowireTopologyEdge>? Edges = null)
{
    /// <summary>The field of a frame that holds the topology.</summary>
    public const string FieldName = "topology";

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The topology as a frame: <c>{"topology":{"nodes":[…],"edges":[…]}}</c>.</summary>
    public string ToJson() => JsonSerializer.Serialize(new Dictionary<string, BowireTopology> { [FieldName] = this }, s_json);
}

/// <summary>A node of a <see cref="BowireTopology"/>.</summary>
/// <param name="Id">What names the node across frames: an address, a broker id.</param>
/// <param name="Label">What to show for it, when not the id.</param>
/// <param name="Status">
/// Its state, in the protocol's own words. The view knows the common ones
/// (<see cref="BowireTopologyStatus"/>, Akka's member states, Kafka's) and
/// shows any other as it is.
/// </param>
/// <param name="Roles">Roles or tags shown beside it: <c>leader</c>, <c>controller</c>, a cluster role.</param>
/// <param name="Detail">One line more, shown when the node is picked: a version, an uptime.</param>
/// <param name="Actions">The plugin's calls scoped to this node, offered when the node is picked.</param>
public sealed record BowireTopologyNode(
    string Id,
    string? Label = null,
    string? Status = BowireTopologyStatus.Up,
    IReadOnlyList<string>? Roles = null,
    string? Detail = null,
    IReadOnlyList<BowireTopologyAction>? Actions = null);

/// <summary>A connection between two nodes of a <see cref="BowireTopology"/>.</summary>
/// <param name="From">The <see cref="BowireTopologyNode.Id"/> it starts at.</param>
/// <param name="To">The <see cref="BowireTopologyNode.Id"/> it ends at.</param>
/// <param name="Status">Its state; <see cref="BowireTopologyStatus.Unreachable"/> when <paramref name="From"/> cannot reach <paramref name="To"/>.</param>
/// <param name="Label">What to show on it.</param>
public sealed record BowireTopologyEdge(
    string From,
    string To,
    string? Status = BowireTopologyStatus.Up,
    string? Label = null);

/// <summary>
/// A call the workbench offers for a node: it opens the method with the
/// request filled in, and the user runs it.
/// </summary>
/// <param name="Label">The button's text.</param>
/// <param name="Service">The service, as discovery lists it.</param>
/// <param name="Method">The method.</param>
/// <param name="Protocol">The plugin id, where two plugins list a service of that name.</param>
/// <param name="Body">The request, as JSON text.</param>
public sealed record BowireTopologyAction(
    string Label,
    string Service,
    string Method,
    string? Protocol = null,
    string? Body = null);

/// <summary>The states the topology view colours; a plugin may use others.</summary>
public static class BowireTopologyStatus
{
    /// <summary>Running and reachable.</summary>
    public const string Up = "up";

    /// <summary>Coming in: joining, starting, syncing.</summary>
    public const string Joining = "joining";

    /// <summary>Going out on purpose: leaving, exiting, draining.</summary>
    public const string Leaving = "leaving";

    /// <summary>Known, but cannot be reached from where it was observed.</summary>
    public const string Unreachable = "unreachable";

    /// <summary>Down, removed or failed.</summary>
    public const string Down = "down";

    /// <summary>The plugin cannot tell.</summary>
    public const string Unknown = "unknown";
}
