---
title: Recording
summary: 'Capture a sequence of API calls and replay them as a regression test or a live mock. v2.1 ships the rail as `Kuestenlogik.Bowire.Recordings` (renamed from `Rail.Recordings`).'
---

# Recording

Capture a sequence of API calls and replay them as a regression test or a live mock. Click the red record button in the action bar, make a few calls, click stop &mdash; the captured sequence becomes a named, replayable recording you can re-run with one click, convert into test assertions, or export as a HAR file.

## Recording a scenario

1. Click the red **● Record** button in the bottom action bar. The
   button switches to **Stop**, the icon pulses, and a small step
   counter appears next to the label.
2. Make any number of API calls — gRPC, REST, GraphQL, MCP, SSE,
   SignalR, WebSocket. Every successful invocation is captured into
   the active recording, including the request body, metadata,
   server URL, status, duration and response payload.
   A stream that never ends on its own, such as an MQTT subscription or
   an actor tap, is captured when you stop it, with the frames it
   delivered up to then ([#1051](https://github.com/Kuestenlogik/Bowire/issues/1051)).
3. Click **Stop** when you're done. The recording is automatically
   named `Recording <timestamp>` and saved to disk at
   `~/.bowire/recordings.json`.

## Managing recordings

Shift-click the record button (or right-click) to open the recordings
manager. The left panel lists every recording you've ever made; the
right panel shows the selected recording's details:

- **Editable name** — click the title to rename
- **Step list** — every captured call with protocol badge, service /
  method, status, duration, and a per-step delete button
- **Action toolbar** — Replay, Convert to Tests, Export HAR, Export
  JSON, Import HAR, Import .bwr, Delete

## Correlated timeline

The detail pane has two tabs. **Steps** is the list above; **Correlated
timeline** reads the same recording as one transaction — a lane per
protocol on a shared time axis, one bar per step, per-frame ticks for
streaming steps.

Because the `.bwr` format carries no trace id, the view resolves a
signal in three tiers and tells you which one it used:

1. a correlation header on `step.metadata` (`traceparent`,
   `x-correlation-id`, `x-request-id`, …),
2. otherwise an id-shaped JSON leaf shared by two or more steps
   (`shipId`, `orderId`, …), auto-picked and overridable from a ranked
   candidate list,
3. otherwise nothing — the lanes and the axis still render, with no
   per-step verdict and a banner saying so.

Each step is then marked **strong** (the key's own name *and* value are
in its payload), **weak** (the value turned up on some other id-shaped
field) or **unmatched**. The same analysis is available as
`bowire recording correlate <path>`.

See [Correlated timeline](correlated-timeline.md) for the matching
rules, the timebase handling, and what is deliberately deferred.

## Replay

Click **Replay** to re-run every step of the recording in order. The
modal highlights the running step and flips completed steps to a
green PASS or red FAIL badge with the live duration.

Variable substitution happens at **replay time** using the **current
environment** — not the environment that was active when the
recording was made. This makes recordings deliberately portable
across Dev / Staging / Prod: switch your env selector, hit replay,
the same scenario runs against the new target.

Streaming and channel methods are flagged with their `methodType`
and skipped during replay (the SSE / channel endpoints aren't routed
through `/api/invoke` so the replay path doesn't dispatch them).

### Play a recorded stream back into a system

A flow's **Replay** step plays a recording back as sends: each recorded
call once, and each frame of a recorded stream as the send that
produces it, for example an MQTT message published again to the topic
it arrived on ([#1051](https://github.com/Kuestenlogik/Bowire/issues/1051)).
See [Replaying a recording](flows.md#replaying-a-recording).

### Show a recorded stream

A step that recorded a stream carries a **play** button in its row
([#1095](https://github.com/Kuestenlogik/Bowire/issues/1095)). It opens
the method in a new tab and shows the recorded frames in the response
pane, as if they had just arrived, without calling anything: the frame
list, and every viewer the frames call for, such as the
[sequence view](sequence-view.md) or the map. The status reads
**Recorded**.

- **Times** are the recording's: each frame keeps its offset from the
  step's start, and a view that reads a timestamp field in the frame
  (`timeseries.timestamp`) shows that one.
- **Viewers**: the frames go through the same detectors as a live
  stream's (`POST /api/semantics/observe`), so a view the live run would
  have shown appears here too. Plugin hints and your own annotations
  apply as usual.
- **Not discovered**: the method need not be reachable now. A recording
  of an actor system that is not running opens under a stand-in for its
  service and method, with an empty schema.

## Convert to Tests

Click **Convert to Tests** to turn every captured response into a
regression suite. For each step, two assertions are appended onto
the recorded `(service, method)` pair:

1. `path=status, op=eq, expected=<captured-status>`
2. `path=response, op=eq, expected=<captured-response-body>`

Existing manual assertions on those methods are **left in place** —
the convert is append-only, never overwrites. After conversion, every
matching method auto-runs the new assertions on its next invocation
and you see PASS / FAIL right in the response pane.

## Export HAR

Click **Export HAR** to download the recording as an HTTP Archive
1.2 document. Each step becomes one HAR entry with a synthetic HTTP
request + response, the captured `durationMs` lands in
`timings.wait`, and the original protocol name is preserved on the
request `comment` field.

The HAR format is recognised by Chrome DevTools, Firefox DevTools,
Postman, Insomnia, Charles Proxy, Fiddler — the standard interchange
format for HTTP traces. Drop the file into any of these tools to
inspect, replay, or share with teammates who don't have Bowire
installed.

## Export JSON

Click **Export JSON** to download the raw Bowire recording document
(`{id, name, description, createdAt, steps[]}`). The JSON is
human-readable, ideal for committing to a repo as a regression
fixture, or sharing with other Bowire users (who can drop it
into their `~/.bowire/recordings.json`).

## Frame-semantics preservation

Captures made under Bowire v1.3 and later pick up the frame-semantics
framework's per-frame `interpretations` and a top-level `schemaSnapshot`
sidecar — the resolved coordinate / image / audio / ... payloads the
workbench mounted widgets against at record-time, plus the effective
annotation set that produced them. Replay reads both off disk and skips
detection entirely, so a recording made against one user's annotations
mounts identical widgets for another user with different local
annotations, and identically again under v1.4+ even if detector
heuristics drift between releases. Pre-v1.3 recordings (no
`interpretations`, no `schemaSnapshot`) load and replay unchanged —
the workbench falls back to the live annotation store. See the
[frame-semantics framework ADR](../architecture/frame-semantics-framework.md)
for the full design.

## How it persists

Recordings live at `~/.bowire/recordings.json` (next to the existing
`environments.json`). The on-disk file is the source of truth; the
browser keeps a localStorage cache for instant updates without server
round-trips, and writes back to disk via a debounced PUT to
`/bowire/api/recordings` after every step.

The `RecordingStore` C# helper validates JSON on save (refuses to
overwrite the file with garbage) and falls back to the empty default
shape when the file is missing or corrupt — the UI keeps working in
both cases.

## Implementation references

- C# store: `Kuestenlogik.Bowire.RecordingStore`
- C# endpoints: `Kuestenlogik.Bowire.Endpoints.BowireRecordingEndpoints`
  (`GET / PUT / DELETE /bowire/api/recordings`)
- JS state machine + UI: `wwwroot/js/recording.js`
- Capture hook: every `addHistory` call site in
  `wwwroot/js/api.js` (`invokeUnary`, `invokeStreaming`) and
  `wwwroot/js/protocols.js` (channel handlers) also calls
  `captureRecordingStep` when a recording is active
