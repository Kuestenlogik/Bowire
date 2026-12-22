// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Kuestenlogik.Bowire.Control.Cli;
using Kuestenlogik.Bowire.Control.V1;
using Microsoft.Extensions.AI;

namespace Kuestenlogik.Bowire.Control.Tools;

/// <summary>
/// #1226: the control rpcs as tools for an agent, once for MCP
/// (<c>bowire.control.check</c>) and once for the assistant
/// (<c>bowire_control_check</c>). Each tool is one rpc, with its rights, audit
/// and errors; a failure comes back as <c>{"error": "…"}</c> for the agent to read.
/// </summary>
/// <param name="connect">The rpcs, as this caller reaches them.</param>
/// <param name="refuseUrl">Why a server URL may not be operated, or null when it may; null: every URL the host's policy lets through.</param>
internal sealed class ControlTools(Func<CancellationToken, Task<IControlCalls>> connect, Func<string, string?>? refuseUrl = null)
{
    private static readonly string[] s_tools =
        ["check", "open", "take", "set", "fly", "pause", "resume", "abort", "release", "state", "close"];

    /// <summary>How many tools <see cref="Functions"/> gives.</summary>
    public static int Count => s_tools.Length;

    /// <summary>The tools, named <paramref name="prefix"/> + their name: <c>bowire.control.</c> or <c>bowire_control_</c>.</summary>
    public IReadOnlyList<AIFunction> Functions(string prefix)
        => [.. s_tools.Select(name => AIFunctionFactory.Create(
            typeof(ControlTools).GetMethod(char.ToUpperInvariant(name[0]) + name[1..], BindingFlags.Public | BindingFlags.Instance)!,
            this, new AIFunctionFactoryOptions
            {
                Name = prefix + name,
                // The tools answer JSON text: handed on as it is, an MCP client
                // reads it as the tool's text, not as a JSON string holding it.
                MarshalResult = (result, _, _) => new ValueTask<object?>(result),
                JsonSchemaCreateOptions = s_schema,
            }))];

    /// <summary>The schemas, with a waypoint's coordinates marked as required: the class keeps them nullable to tell one left out from 0.</summary>
    private static readonly AIJsonSchemaCreateOptions s_schema = new()
    {
        TransformSchemaNode = (context, node) =>
        {
            if (context.TypeInfo.Type == typeof(ControlToolWaypoint) && node is JsonObject waypoint && waypoint["properties"] is JsonObject properties)
            {
                waypoint["required"] = new JsonArray("latitude", "longitude");
                properties["latitude"]!["type"] = "number";
                properties["longitude"]!["type"] = "number";
            }
            return node;
        },
    };

    [Description("Dry run of taking control of a cockpit, without sending anything to the target: one row per binding, method, service, feed and claim, each ok, problem or unknown with a reason. Name the cockpit or the preset, or neither for the workspace's default.")]
    public Task<string> Check(
        [Description("Target server URL, e.g. onboardapi://twin; omit for the host's server URL.")] string? url = null,
        [Description("Protocol id; omit to take it from the URL's scheme.")] string? protocol = null,
        [Description("Name of a saved cockpit.")] string? cockpit = null,
        [Description("A plugin's preset: \"plugin/id\" or \"id\", e.g. \"onboardapi/drone\".")] string? preset = null,
        [Description("Workspace id whose cockpits and default to use; omit for the default workspace.")] string? workspaceId = null,
        CancellationToken ct = default)
        => Run(url, async calls =>
        {
            var source = await ControlSources.ResolveAsync(calls, cockpit, preset, workspaceId, ct).ConfigureAwait(false);
            return JsonFormatter.Default.Format(await ControlSources.CheckAllAsync(calls, source, url, protocol, ct).ConfigureAwait(false));
        }, ct);

    [Description("Open a session the host holds on a cockpit or preset for the target at url, and get its sessionId for the other control tools. Nothing is sent until take and set or fly. The session closes after a minute without a call, sending neutral. To fly to a coordinate: open, take, then fly with one waypoint.")]
    public Task<string> Open(
        [Description("Target server URL, e.g. onboardapi://twin; omit for the host's server URL.")] string? url = null,
        [Description("Protocol id; omit to take it from the URL's scheme.")] string? protocol = null,
        [Description("Name of a saved cockpit.")] string? cockpit = null,
        [Description("A plugin's preset: \"plugin/id\" or \"id\", e.g. \"onboardapi/drone\".")] string? preset = null,
        [Description("Workspace id whose cockpits and default to use; omit for the default workspace.")] string? workspaceId = null,
        CancellationToken ct = default)
        => Run(url, async calls =>
        {
            var request = await ControlSources.OpenRequestAsync(calls, url, protocol, cockpit, preset, workspaceId, ct).ConfigureAwait(false);
            return JsonFormatter.Default.Format(await calls.OpenSessionAsync(request, ct).ConfigureAwait(false));
        }, ct);

    [Description("Take control in the session. Answers taken, or refused with the reason: another operator holds the target (held: true means an administrator may take over with takeOver).")]
    public Task<string> Take(
        [Description("The session's id, from open.")] string sessionId,
        [Description("Take over from another operator; only an administrator may.")] bool takeOver = false,
        CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.TakeSessionAsync(sessionId, takeOver, ct).ConfigureAwait(false)), ct);

    [Description("Send a value on one of the session's bindings; take control first. With holdMs the value is kept that long (capped by the host, 5000 ms by default), then a dead-man binding goes back to neutral; without, a dead-man binding goes neutral at once.")]
    public Task<string> Set(
        [Description("The session's id, from open.")] string sessionId,
        [Description("The binding's id, e.g. lift; state and open list the bindings.")] string binding,
        [Description("The value, within the binding's range (e.g. -1 to 1).")] double value,
        [Description("How long to keep the value, in milliseconds.")] int holdMs = 0,
        CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.SetSessionAsync(sessionId, binding, value, holdMs, ct).ConfigureAwait(false)), ct);

    [Description("Fly a route through the waypoints with the session's route element (a map with guidance or a mission); take control first. Returns the session; follow the route's progress with state. A cockpit without a route element or position feeds answers that it cannot fly a route.")]
    public Task<string> Fly(
        [Description("The session's id, from open.")] string sessionId,
        [Description("The waypoints in order; one waypoint flies to that coordinate.")] ControlToolWaypoint[] waypoints,
        [Description("The element to fly with; omit for the session's one route element.")] string? element = null,
        CancellationToken ct = default)
        => Run(null, async calls =>
        {
            var request = new FlySessionRequest { Element = element ?? "" };
            foreach (var w in waypoints ?? [])
            {
                // What is left out stays unset, so that the rpc refuses it.
                var waypoint = new ControlWaypoint();
                if (w.Latitude is { } latitude) waypoint.Latitude = latitude;
                if (w.Longitude is { } longitude) waypoint.Longitude = longitude;
                if (w.Altitude is { } altitude) waypoint.Altitude = altitude;
                request.Waypoints.Add(waypoint);
            }
            return JsonFormatter.Default.Format(await calls.FlySessionAsync(sessionId, request, ct).ConfigureAwait(false));
        }, ct);

    [Description("Pause the session's route: neutral on the controls, the active waypoint stays.")]
    public Task<string> Pause([Description("The session's id, from open.")] string sessionId, CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.PauseSessionAsync(sessionId, ct).ConfigureAwait(false)), ct);

    [Description("Resume the session's paused route from its active waypoint.")]
    public Task<string> Resume([Description("The session's id, from open.")] string sessionId, CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.ResumeSessionAsync(sessionId, ct).ConfigureAwait(false)), ct);

    [Description("Abort the session's route, sending neutral. With element and no route flown here, abort the mission the device of that element flies on its own.")]
    public Task<string> Abort(
        [Description("The session's id, from open.")] string sessionId,
        [Description("The element whose device's own mission to abort.")] string? element = null,
        CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.AbortSessionAsync(sessionId, element, ct).ConfigureAwait(false)), ct);

    [Description("Send neutral on the session's dead-man bindings; control stays with the session.")]
    public Task<string> Release([Description("The session's id, from open.")] string sessionId, CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.ReleaseSessionAsync(sessionId, ct).ConfigureAwait(false)), ct);

    [Description("The session's state: whether it is in control, the target's reachability, the other operators, the values it holds, the latest reading of each instrument (position, altitude, …) and the route.")]
    public Task<string> State([Description("The session's id, from open.")] string sessionId, CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.GetSessionAsync(sessionId, ct).ConfigureAwait(false)), ct);

    [Description("Close the session: neutral when it is in control, then its channels close. Close a session when done with it.")]
    public Task<string> Close([Description("The session's id, from open.")] string sessionId, CancellationToken ct = default)
        => Run(null, async calls => JsonFormatter.Default.Format(await calls.CloseSessionAsync(sessionId, ct).ConfigureAwait(false)), ct);

    private async Task<string> Run(string? url, Func<IControlCalls, Task<string>> call, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(url) && refuseUrl?.Invoke(url) is { } refusal) return Error(refusal);
        try
        {
            return await call(await connect(ct).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (RpcException ex)
        {
            return Error(ex.Status.Detail);
        }
        catch (Exception ex) when (ex is ControlCliException or ControlSourceException or HttpRequestException)
        {
            return Error(ex.Message);
        }
    }

    private static string Error(string message) => JsonSerializer.Serialize(new { error = message });
}

/// <summary>#1226: a waypoint as a tool takes it.</summary>
internal sealed class ControlToolWaypoint
{
    /// <summary>Latitude in degrees, WGS 84; null: left out, and the route is refused.</summary>
    [Description("Latitude in degrees (WGS 84).")]
    public double? Latitude { get; set; }

    /// <summary>Longitude in degrees, WGS 84; null: left out, and the route is refused.</summary>
    [Description("Longitude in degrees (WGS 84).")]
    public double? Longitude { get; set; }

    /// <summary>Altitude in metres; null: the element keeps its altitude.</summary>
    [Description("Altitude in metres; omit to keep the current altitude.")]
    public double? Altitude { get; set; }
}
