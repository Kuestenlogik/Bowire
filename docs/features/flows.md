---
title: Flows
summary: 'Flows are a sequential multi-step editor for composing API interactions into repeatable pipelines. v2.1 ships the rail as `Kuestenlogik.Bowire.Flows` (renamed from `Rail.Flows`).'
---

# Flows

Flows are a sequential multi-step editor for composing API interactions into repeatable pipelines. Unlike recordings (which capture what you did) and collections (which group saved requests), a flow is a designed sequence of nodes that you build intentionally and execute as a single unit.

## Flows vs. recordings vs. collections

| Feature | Recording | Collection | Flow |
|---------|-----------|------------|------|
| Created by | Capturing live calls | Saving individual requests | Building a node graph |
| Execution | Replays exactly what happened | Runs items in order | Runs nodes with logic between steps |
| Has conditions | No | No | Yes |
| Has delays | No | No | Yes |
| Variable capture | No | Response chaining only | Explicit Variable nodes |
| Editing | Delete steps only | Reorder/remove items | Add/remove/reorder any node type |

## Node types

Every flow is a linear sequence of nodes. Each node has a type and a badge shown in the editor.

### Request (REQ)

Invokes a method on a server. Stores the protocol, service name, method name, server URL, and request body. Variable substitution runs on the body before execution, so `${baseUrl}`, `${response.id}`, and other placeholders work as expected.

On a step that calls an MCP tool with an app, **Run the MCP App** runs the app with the call's input and result and expects a message from it, in the workbench's browser and, headless, in `bowire test` ([#1071](https://github.com/Kuestenlogik/Bowire/issues/1071), see [Running an MCP App in a test](../protocols/mcp.md#running-an-mcp-app-in-a-test)).

**Expect frames on a stream** makes a step wait, after its call, for frames on a stream: an MQTT topic, a Kafka consume, any server-streaming method ([#1050](https://github.com/Kuestenlogik/Bowire/issues/1050)). See [Expecting frames on a stream](#expecting-frames-on-a-stream).

A request step can carry a **pre-request** and a **post-response script** ([#1058](https://github.com/Kuestenlogik/Bowire/issues/1058)), edited in the step panel with the [`ctx` surface of the Scripts tab](scripts.md). The pre-request script may change the body and add headers; the post-response script reads the response, and a failed `ctx.assert` in it fails the step. `ctx.env` is the flow's environment, the active one with the run's variables on top, and what a script sets there the later steps see; `ctx.vars.captured` is shared by every step of the run. The workbench's runner and `bowire test` run them the same way, through the same runtime.

### Replay (PLAY)

Plays a recording back into a system: the exact sequence of messages that led to a bug, played again before the expectations that test the fix ([#1051](https://github.com/Kuestenlogik/Bowire/issues/1051)). See [Replaying a recording](#replaying-a-recording).

### Delay (WAIT)

Pauses execution for a configurable number of milliseconds. Useful for rate-limited APIs or when a service needs time to process a previous request before the next one fires.

### Condition (IF)

Evaluates a condition against the last captured response. If the condition fails, the flow stops immediately. Condition nodes have three fields:

| Field | Description |
|-------|-------------|
| Path | A dot-separated path into the response JSON (e.g. `status`, `user.role`) |
| Operator | One of `eq`, `neq`, `gt`, `lt` |
| Value | The expected value to compare against |

Example: path `status` with operator `eq` and value `OK` checks that the previous response's `status` field equals `"OK"`.

### Variable (VAR)

Captures a value from the last response and stores it under a name for later use. The path follows the same dot-notation as condition nodes and request chaining (`response.items.0.id`).

## Creating a flow

1. Open the Flow editor from the sidebar or the **+** menu.
2. Click the **+** button in the editor to create a new flow. It is named "New Flow" by default -- click the title to rename.
3. Use the node buttons at the bottom of the flow to add steps:
   - **+ Request** -- adds a Request node pre-filled with the currently selected service, method, and body
   - **+ Delay** -- adds a 1000 ms delay (editable)
   - **+ Condition** -- adds a condition that checks `status eq OK`
   - **+ Variable** -- adds a variable capture node

Nodes are rendered vertically with connector lines between them. Click the trash icon on any node to remove it.

## Running a flow

Click **Run** to execute the flow from top to bottom. The editor highlights the currently executing node and appends a PASS or FAIL badge to each completed node.

Execution follows these rules:

- **Request nodes** invoke the method via `/api/v1/invoke`. The response is captured for chaining and condition evaluation.
- **Delay nodes** wait the specified duration, then move on.
- **Condition nodes** evaluate against the last captured response. If the condition is **not met**, the flow stops with status `stopped` and the condition shows FAIL.
- **Variable nodes** walk the response JSON at the given path. If the path resolves, the variable is stored and shows PASS. If the path does not exist, the node shows FAIL (but execution continues).

Variable substitution runs on every Request node body using the current environment, global variables, and any `${response.X}` placeholders from the most recent captured response.

## Expecting frames on a stream

Many systems answer somewhere other than in the response. An HTTP call makes a message appear on an MQTT topic. A Tell to one actor makes another actor receive a message. A request step tests that with **Expect frames on a stream**:

- **Stream**: the topic or stream method. Protocol and server URL default to the step's; set them to watch another system, for example an HTTP step whose effect lands on a broker.
- **Conditions**, one per line: `payload.temp > 20`, `state = done`, `id exists`. The operators are `=`, `!=`, `<`, `<=`, `>`, `>=`, `contains`, `matches` and `exists`. A frame field that holds JSON (an MQTT payload, a Kafka value) is read as that JSON, so `payload.temp` reaches into it.
- **How many frames** must meet the conditions, or **one frame per line, in this order**. In order, each line is the condition for the next matching frame.
- **Wait (ms)**: how long after the call. Without one, `Bowire:Flows:StreamTimeoutMs` applies, else 10 s.

The stream is subscribed **before** the call, so a frame the call causes is not missed. The wait ends at the frame that completes the expectation, at the end of the stream, or at the time limit. It never waits on a fixed sleep. A failure names the stream and says what arrived:

```
✗ stream mqtt sensors/+: 0 of 1 matching frame(s) within 0.5 s; 1 frame(s) arrived
```

The result is an expectation like the others: in the workbench's step result, and in `bowire test`'s console output, HTML report, JUnit XML and SARIF. In a flow file it is the step's `stream` block:

```json
"stream": {
  "method": "sensors/+",
  "match": [ { "kind": "body-path", "operator": "greater-than", "target": "payload.temp", "expected": "20" } ],
  "count": 1,
  "timeoutMs": 5000
}
```

`sequence` (a list of condition lists) replaces `match` and `count` for frames in order.

A plugin that implements `IBowireStreamSubscriber` confirms its subscription before the step runs. MQTT does: it waits for the broker's SUBACK. A plugin without it is watched through its ordinary stream, which cannot say when the subscription took hold. A failing result then says so, because a frame sent before that point is missed.

## Replaying a recording

A **Replay** step plays a [recording](recording.md) back through each plugin's own send path, called the same way as `bowire call` and the workbench:

- A recorded **call** is sent again as recorded.
- A recorded **stream** becomes one send per frame, through the plugin: an MQTT frame is published again to the topic it arrived on, with its payload, QoS and retain flag. A plugin offers this by implementing `IBowireFrameSend`. Frames it cannot map, and channels, are skipped and counted.
- **From frame / To frame** narrow a stream to a selection by frame index.
- **Pace**: *as recorded* keeps the recorded spacing between sends. *As fast as possible* sends them back to back.
- **Server URL** sends everything to another server, for example the recording of production played into a test system. Empty keeps the server each step was recorded against.
- Flow variables are substituted in every method, body and server URL.

The first send that fails or is refused, for example by a host's Tell policy or a broker's ACL, stops the playback. The step fails and names the send and the reason:

```
✗ replay: send 2 of 5 (mqtt sensors/hall) was refused: PermissionDenied: …; the playback stopped there
```

A send that fails in the plugin is named with the reason the other surfaces give it (`failed: UPSTREAM_ERROR: connection reset`). In the workbench, a host locked to its server URLs (`LockServerUrl`) refuses a send to any other server before it goes out (`TARGET_NOT_ALLOWED`), and so does a stream expectation's subscription.

The step keeps a copy of the recording, so the flow runs the same in `bowire test`. In a flow file the step is:

```json
{ "id": "play", "type": "replay",
  "replay": { "file": "burst.json", "pace": "original", "serverUrl": "mqtt://test-broker:1883" } }
```

`file` names a recording file beside the flow (a single recording, or a store from which `select` picks one by id or name). `recording` holds one inline, as the workbench writes it. `steps` lists recording step ids to play, and `from` / `to` give the frame range.

## Condition operators

| Operator | Meaning | Comparison |
|----------|---------|------------|
| `eq` | Equals | String comparison after `String()` conversion |
| `neq` | Not equals | Inverse of `eq` |
| `gt` | Greater than | Numeric comparison via `Number()` |
| `lt` | Less than | Numeric comparison via `Number()` |

If no operator is specified, the condition checks for truthiness -- any non-null, non-empty value at the given path passes.

## Variable capture example

```
Flow: "Create and verify user"

1. [REQ]  UserService/CreateUser    body: { "name": "Alice" }
2. [VAR]  userId = ${response.id}
3. [WAIT] 500ms
4. [REQ]  UserService/GetUser       body: { "id": ${response.id} }
5. [IF]   response.name eq Alice
```

Step 1 creates a user and captures the response. Step 2 stores the `id` field. Step 3 waits half a second. Step 4 fetches the user using the captured ID. Step 5 verifies the returned name matches.

## Persistence

Flows are stored in `localStorage` under the key `bowire_flows`. They survive browser reloads but are scoped to the current browser and Bowire instance URL.

## Tips

- Use flows for **integration test sequences** -- create a resource, verify it, update it, delete it, confirm deletion.
- Combine condition nodes with delays to **poll** an async endpoint until a status changes.
- A flow's Request nodes use the **current environment** at run time, so you can switch environments and rerun the same flow against a different server.
- To test an **MCP App**, use one Request node on `Apps/<tool>`. It checks that the tool still names its app and that the app loads as an MCP App document. Expectations read `isMcpApp`, `isHtml`, `csp` and `permissions`. A missing resource fails the node and names the app ([Testing an MCP App](../protocols/mcp.md#testing-an-mcp-app)).
- To test an **MCP server's long-running tasks**, use one Request node on `Tasks/run`. It starts the task, answers its input requests, waits for the end, and reports the statuses and the result for the node's expectations ([Testing a task lifecycle](../protocols/mcp.md#testing-a-task-lifecycle)).
- The flow editor reuses the same modal layout as the recordings and collections managers -- the left panel lists flows, the right panel shows the selected flow's detail.

See also: [Recorder](recording.md), [Collections](collections.md), [Request Chaining](response-chaining.md), [Workspaces](workspaces.md)
