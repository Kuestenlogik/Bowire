---
# The release's `#` heading. A sentence about this delivery, not the version.
title: Benchmarks that show how a run went, flows that watch streams, and one request followed across protocols
version: 2.13.0
---

2.13 is the release for systems that talk in streams. A benchmark reports how its run went over time: the first chunk of a stream, values the response reports, several targets side by side, and connections held open until they end. A flow expects frames on a stream after a call, and plays a recorded message sequence back into a system. Every call carries a trace id, so one request can be followed across REST, MQTT and the services' own OpenTelemetry spans on one timeline. A topology view draws what is connected to what, and plugins can bring security checks for their own protocol.

## Highlights

<!-- Add a section per landed feature as the work merges. Pattern —
note the example heading is indented so the placeholder detector in
release.yml (which counts lines matching `^### `) does not mistake this
template for a filled-in body:

  ### <headline> (#issue)
  <2-4 sentences>
-->

### A plugin brings security checks for its protocol (#1119)
A protocol plugin can contribute checks to the OWASP scan by implementing `IBowireSecurityChecks`.
`bowire scan` and the workbench's scan run them next to the built-in probes, and each result lands under the OWASP entry it names, in the coverage table, the report and SARIF.
In the workbench an embedded plugin checks its own host, for example how an Akka.NET actor system is exposed.

### Benchmarks measure the time to first chunk (#620)
A benchmark of a server-streaming method reads every stream to its end and also records when its first chunk arrived.
`bowire bench run` prints both distributions and gates on `ttfc-p95` and its siblings; the k6-summary export carries the first chunk as `bowire_time_to_first_chunk`.
The workbench's Benchmarks rail streams such methods too and shows the first-chunk percentiles beside the latency.

### Benchmarks gate on what the response reports (#621)
`bowire bench run --metric name=expression` reads a value from every response (token counts, a retry header, a cost computed from both) and aggregates it like a latency, so a budget such as `cost-sum < 0.05` or `tokens-out-p95 < 2000` gates CI.
Rates come from price profiles in configuration, or from a provider that serves its own, and the rates a run used are recorded in its report.
The Benchmarks rail declares the same metrics and shows them beside the latency.

### Several targets in one benchmark run (#622)
`bowire bench run --target name=protocol@url` (repeatable) measures the same method on several backends in one run, for example several models behind one gateway, or a primary and a fallback.
Each target can have its own body (`--target-data`) and price profile (`--target-price-profile`). Thresholds apply per target, any failing target fails the run, and a comparison table ends the summary. The k6 export tags each target's metrics.
In the Benchmarks rail a method target takes a name and a server URL of its own, and the result compares the targets in a per-target table.

### The shape of a benchmark run (#623)
A benchmark run now reports how it went over time, not only its totals, so a target that degrades during the run no longer reads like one that is evenly flaky.
`bowire bench run` buckets its calls over the run's wall clock and prints error rate and p95 per bucket. The bucket count follows the run's size.
Thresholds take a window: `error-rate-last-quarter < 0.02` fails a run that ended badly even when its total passes. `-first-half`, `-last-half` and `-first-quarter` work on every built-in metric.
The k6 export carries the buckets under `bowire.timeline`, and the Benchmarks rail draws them as sparklines.

### Hold connections open and see what became of them (#624)
`bowire bench hold` opens N connections (SSE, WebSocket, gRPC server streams) and holds them for a set duration.
It reports per connection: lifetime, time to first chunk, chunk count, the gaps between chunks, and how it ended (closed by us, by the peer, an error, or a timeout).
An open but silent connection is reported as *quiet*, not as dropped.
`--reconnect` keeps the count up and counts the reconnects.
Thresholds such as `survival > 0.95`, `lifetime-p50 > 300` and `gap-p95 < 5000` gate CI, and the k6 export lists every connection.

### Flows expect frames on a stream (#1050)
A flow step can expect frames on a stream after its call: an MQTT topic, a Kafka consume, any server-streaming method.
The stream is subscribed before the call, so the frame the call causes is not missed.
Frames are matched on fields with the existing operators, counted or taken in order, and waited for until a time limit.
The result appears in the workbench and in `bowire test`'s HTML, JUnit and SARIF reports, naming the stream.
Plugins confirm their subscription through the new `IBowireStreamSubscriber`; MQTT does.

### Play a recorded message sequence back into a system (#1051)
A flow's new Replay step plays a recording back through each plugin's send path: recorded calls as they were, recorded streams frame by frame (an MQTT message is published again to its topic).
It keeps the recorded pace or sends as fast as possible, substitutes variables, and can aim at another server.
The first refused send stops the playback and says which send and why.
A stream you stop while recording, such as an MQTT subscription, is now captured with the frames it delivered.
Plugins map frames back to sends through the new `IBowireFrameSend`; MQTT does.

### Follow a request across protocols by its trace id (#1052)
Every call Bowire makes now carries a W3C `traceparent`. Bowire stamps one when the call brings none; `Bowire:Traces:StampCalls = false` turns that off.
MQTT carries the trace context in MQTT 5 user properties. Received messages show their user properties in the frame, and a `traceparent` among them as the frame's top-level `traceparent`.
The new frame semantic `trace.parent` tags it.
A **Trace** button on a call or a frame opens everything this Bowire saw of that trace on the correlated timeline, one lane per protocol.
New endpoints: `GET /api/traces/{traceId}` (paged) and `GET /api/traces/{traceId}/timeline`.
With the OTLP plugin loaded, Bowire receives OpenTelemetry exports at `/otlp/v1/traces` on the workbench address, as OTLP/protobuf or OTLP/JSON. The services' spans join their traces on an `otlp` lane.
The plugin no longer needs `AddBowireOtlpReceiver` in the host: it maps its own receiver and shares the buffer with it.

### A topology view for clusters, brokers and sidecars (#1049)
The new topology view draws the nodes a frame describes and the connections between them, and redraws with each new frame.
Unreachable and down nodes and broken connections stand out in light and dark. Picking a node shows its roles and the calls the plugin scoped to it; each opens the method with the request filled in.
Plugins write the shape with the new `BowireTopology` contract; the frame semantic `topology.graph` and a built-in detector recognise it.

## Fixes along the way

- The Benchmarks rail runs again. Since 2.12 every rail benchmark stopped at its first iteration on an undefined function (#1121).
- Select fields in the flow editor keep their value when the editor renders again, instead of going blank (#1124).
- In `bowire test`, an MCP App step's time limit starts with the app's first message, not with the browser launch, so a slow browser start no longer uses up the step's time (#1112).

## Breaking changes

None.
