// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Serialization;
using Kuestenlogik.Bowire.Flows.Expectations;

namespace Kuestenlogik.Bowire.Flows;

/// <summary>
/// Server-side projection of the workbench's Flow document — the v2.1
/// in-browser editor persists the canonical shape into
/// <c>localStorage[bowire_flows]</c>; this record mirrors only the fields
/// the v2.2 CLI runner (T2) and the C# expectation evaluator need.
/// Streaming / Foreach / Variable / Condition / Loop nodes are
/// represented but their bodies stay opaque (raw <see cref="System.Text.Json.Nodes.JsonNode"/>)
/// because T2 only EVALUATES — replaying them is the CLI runner's job.
/// </summary>
public sealed class FlowDefinition
{
    /// <summary>Stable flow id ("flow_…").</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Human-readable flow name shown in the workbench sidebar.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    /// <summary>Top-level step list in declaration order.</summary>
    [JsonPropertyName("nodes")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json populates the collection via the setter at deserialisation time.")]
    public List<FlowStep> Nodes { get; set; } = new();

    /// <summary>
    /// #1111 — the flow's <c>ctx.vars.collection</c>, as the workbench stores
    /// it with the flow. <c>bowire test</c> starts a run from it and does not
    /// write it back.
    /// </summary>
    [JsonPropertyName("vars")]
    public System.Text.Json.Nodes.JsonObject? Vars { get; init; }
}

/// <summary>
/// One step inside a Flow. Each step type uses different fields; common
/// ones are first, type-specific ones tail off into <see cref="Body"/> /
/// <see cref="Service"/> / etc. Lives separately from <c>CapturedFlow</c>
/// (Proxy capture record) — the names collide intentionally, the domains
/// don't.
/// </summary>
public sealed class FlowStep
{
    /// <summary>Stable step id ("node_…") assigned when the workbench created it.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>request / condition / delay / variable / loop.</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = "request";

    /// <summary>Protocol id ("rest" / "grpc" / …) — request steps only.</summary>
    [JsonPropertyName("protocol")]
    public string? Protocol { get; set; }

    /// <summary>Service name (request steps).</summary>
    [JsonPropertyName("service")]
    public string? Service { get; set; }

    /// <summary>Method name (request steps).</summary>
    [JsonPropertyName("method")]
    public string? Method { get; set; }

    /// <summary>Target server URL override (request steps).</summary>
    [JsonPropertyName("serverUrl")]
    public string? ServerUrl { get; set; }

    /// <summary>Request body (request steps); usually JSON text.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; set; }

    /// <summary>
    /// The pre-request script of a request step (#1058): the <c>ctx</c>
    /// surface of the Scripts tab, run before the call; it may change the
    /// body and headers. Null or empty for none.
    /// </summary>
    [JsonPropertyName("preScript")]
    public string? PreScript { get; set; }

    /// <summary>
    /// The post-response script of a request step (#1058), run against the
    /// response; a failed <c>ctx.assert</c> fails the step. Null or empty for none.
    /// </summary>
    [JsonPropertyName("postScript")]
    public string? PostScript { get; set; }

    /// <summary>
    /// #1071: on a step that calls an MCP tool with an app, run the app with
    /// the call's input and result and expect a message from it. Null for none.
    /// </summary>
    [JsonPropertyName("app")]
    public FlowAppExpectation? App { get; set; }

    /// <summary>
    /// #1050: after this step, expect frames on a stream within a time. The
    /// stream is subscribed before the step's call, so a frame the call
    /// causes is not missed. Null for none.
    /// </summary>
    [JsonPropertyName("stream")]
    public FlowStreamExpectation? Stream { get; set; }

    /// <summary>
    /// #1051: on a step of type <c>replay</c>, the recording it plays back
    /// into a system, and how. Null on every other step.
    /// </summary>
    [JsonPropertyName("replay")]
    public FlowReplaySpec? Replay { get; set; }

    /// <summary>
    /// Snapshot baseline config (#171). Null → no snapshotting for this
    /// step; presence opts the step into capture-once / diff-on-change.
    /// </summary>
    [JsonPropertyName("snapshot")]
    public FlowSnapshotConfig? Snapshot { get; set; }

    /// <summary>
    /// Data-driven parameterisation (#174). Null → the step runs once;
    /// otherwise once per row, with the row's columns joining the
    /// variable-resolver scope.
    /// </summary>
    [JsonPropertyName("data")]
    public FlowDataSource? Data { get; set; }

    /// <summary>
    /// Expectations to evaluate after the request returns. v2.2 schema.
    /// Optional + defaults to empty so v2.1 flows load unchanged.
    /// </summary>
    [JsonPropertyName("expectations")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json populates the collection via the setter at deserialisation time.")]
    public List<FlowExpectation> Expectations { get; set; } = new();

    /// <summary>
    /// Legacy v2.1 assertion tuples ({path, op, value}). Round-tripped
    /// through <see cref="FlowExpectation.FromLegacyTuple"/> when the
    /// runner builds the live expectation list — covered by
    /// <see cref="EffectiveExpectations"/>.
    /// </summary>
    [JsonPropertyName("assertions")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json populates the collection via the setter at deserialisation time.")]
    public List<LegacyAssertionTuple>? Assertions { get; set; }

    /// <summary>
    /// Resolved expectation list: v2.2 <see cref="Expectations"/> verbatim
    /// plus any v2.1 <see cref="Assertions"/> projected through the legacy
    /// adapter. The CLI runner consumes this, not the raw lists.
    /// </summary>
    public IReadOnlyList<FlowExpectation> EffectiveExpectations()
    {
        if ((Assertions is null || Assertions.Count == 0) && Expectations.Count == 0)
        {
            return Array.Empty<FlowExpectation>();
        }
        var merged = new List<FlowExpectation>(Expectations);
        if (Assertions is not null)
        {
            foreach (var legacy in Assertions)
            {
                merged.Add(FlowExpectation.FromLegacyTuple(legacy.Path, legacy.Op, legacy.Value));
            }
        }
        return merged;
    }
}

/// <summary>
/// Legacy v2.1 assertion tuple — the in-browser editor wrote
/// <c>{path, op, value}</c> before the v2.2 schema landed. Kept on the
/// step so a saved flow round-trips cleanly through the new pipeline
/// without forcing a one-shot migration.
/// </summary>
public sealed class LegacyAssertionTuple
{
    /// <summary>Path expression — "status", "$.x.y", "durationMs", …</summary>
    [JsonPropertyName("path")]
    public string? Path { get; set; }

    /// <summary>v2.1 operator string ("eq", "neq", "contains", …).</summary>
    [JsonPropertyName("op")]
    public string? Op { get; set; }

    /// <summary>Right-hand-side, stringly typed as in the legacy schema.</summary>
    [JsonPropertyName("value")]
    public string? Value { get; set; }
}

/// <summary>
/// #1051 — what a <c>replay</c> step plays back: a recording (inline, or a
/// file beside the flow), which of its steps and frames, at what pace and
/// into which server. Each recorded call becomes one send; a recorded stream
/// becomes one send per frame, through the plugin's
/// <see cref="IBowireFrameSend"/>.
/// </summary>
public sealed class FlowReplaySpec
{
    /// <summary>The recording itself, as the workbench stores it in the flow.</summary>
    [JsonPropertyName("recording")]
    public Kuestenlogik.Bowire.Mocking.BowireRecording? Recording { get; set; }

    /// <summary>A recording file, relative to the flow file (for <c>bowire test</c>).</summary>
    [JsonPropertyName("file")]
    public string? File { get; set; }

    /// <summary>In a file holding several recordings, the id or name of the one to play.</summary>
    [JsonPropertyName("select")]
    public string? Select { get; set; }

    /// <summary>The recording steps to play, by id; empty for all of them.</summary>
    [JsonPropertyName("steps")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json populates the collection via the setter at deserialisation time.")]
    public List<string>? Steps { get; set; }

    /// <summary>The first frame of a recorded stream to play (its index); null for the first.</summary>
    [JsonPropertyName("from")]
    public int? From { get; set; }

    /// <summary>The last frame of a recorded stream to play (its index, inclusive); null for the last.</summary>
    [JsonPropertyName("to")]
    public int? To { get; set; }

    /// <summary><c>original</c> keeps the recorded spacing between sends; <c>fast</c> sends them back to back.</summary>
    [JsonPropertyName("pace")]
    public string? Pace { get; set; }

    /// <summary>The server the sends go to; null for the one each was recorded against.</summary>
    [JsonPropertyName("serverUrl")]
    public string? ServerUrl { get; set; }
}

/// <summary>
/// #1050 — frames a step expects on a stream: any server-streaming method
/// (an MQTT topic, a Kafka consume, an actor-system tap), subscribed before
/// the step's call and watched after it until the frames arrived or
/// <see cref="TimeoutMs"/> passed.
/// <para>
/// Either <see cref="Match"/> with <see cref="Count"/> (that many frames
/// meeting every condition) or <see cref="Sequence"/> (frames meeting each
/// entry's conditions, in that order). Conditions are flow expectations read
/// against the frame as a body; a field holding JSON text is read as JSON, so
/// <c>payload.temp</c> reaches into an MQTT payload.
/// </para>
/// </summary>
public sealed class FlowStreamExpectation
{
    /// <summary>Protocol id of the stream; null for the step's.</summary>
    [JsonPropertyName("protocol")]
    public string? Protocol { get; set; }

    /// <summary>Server URL of the stream; null for the step's.</summary>
    [JsonPropertyName("serverUrl")]
    public string? ServerUrl { get; set; }

    /// <summary>Service of the stream method.</summary>
    [JsonPropertyName("service")]
    public string? Service { get; set; }

    /// <summary>The stream method: the topic, the tap, the consume method.</summary>
    [JsonPropertyName("method")]
    public string? Method { get; set; }

    /// <summary>The stream's request body, if it takes one.</summary>
    [JsonPropertyName("body")]
    public string? Body { get; set; }

    /// <summary>Conditions a counted frame meets; empty for any frame.</summary>
    [JsonPropertyName("match")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json populates the collection via the setter at deserialisation time.")]
    public List<FlowExpectation> Match { get; set; } = new();

    /// <summary>How many frames meeting <see cref="Match"/> must arrive (default 1).</summary>
    [JsonPropertyName("count")]
    public int Count { get; set; } = 1;

    /// <summary>Frames that must arrive in this order, each meeting its entry's conditions; replaces <see cref="Match"/> and <see cref="Count"/>.</summary>
    [JsonPropertyName("sequence")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "System.Text.Json populates the collection via the setter at deserialisation time.")]
    public List<List<FlowExpectation>>? Sequence { get; set; }

    /// <summary>How long to wait after the step; null for the configured default (<c>Bowire:Flows:StreamTimeoutMs</c>, 10 s).</summary>
    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }
}

/// <summary>
/// #1071 — what a step expects of the MCP App its tool shows: the app is run
/// with the call's input and result, and the step passes when the app sends a
/// message with <see cref="Method"/> whose params contain <see cref="Params"/>
/// within <see cref="TimeoutMs"/>. A step that fails lists what the app sent.
/// </summary>
public sealed class FlowAppExpectation
{
    /// <summary>The JSON-RPC method the app must send, e.g. <c>tools/call</c> or <c>ui/message</c>.</summary>
    [JsonPropertyName("method")]
    public string Method { get; set; } = "tools/call";

    /// <summary>Values the message's params must contain (objects by key, arrays by element, recursively); null for any.</summary>
    [JsonPropertyName("params")]
    public System.Text.Json.Nodes.JsonNode? Params { get; set; }

    /// <summary>How long to wait for it; null for the configured default (<c>Bowire:McpApps:TimeoutMs</c>, 10 s).</summary>
    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }
}
