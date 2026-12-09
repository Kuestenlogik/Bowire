---
title: Following a request by its trace id
summary: 'Every call Bowire makes carries a W3C trace context. The calls, the stream frames and the spans that share its trace id appear on one timeline, across protocols.'
---

# Following a request by its trace id

A request enters a system over HTTP or gRPC and goes on as MQTT messages,
Kafka records or actor messages. Bowire sees each protocol on its own. The
W3C trace context (`traceparent`) is what ties them together, and Bowire
follows it ([#1052](https://github.com/Kuestenlogik/Bowire/issues/1052)).

## Every call starts a trace

A call that brings no `traceparent` of its own gets one: a new trace id and
span id, sampled (`00-<trace id>-<span id>-01`). It goes out as a header (HTTP,
gRPC) or as whatever the protocol carries it in (an MQTT 5 user property, a
NATS header, an AMQP header or application property). A
system that propagates the trace context hands it on to whatever the request
causes. A `traceparent` you set yourself, in the Metadata tab or an
environment, is kept as it is.

Turn stamping off with `Bowire:Traces:StampCalls = false`. Calls then carry a
trace context only when you give them one.

## Frames carry it too

A plugin puts the trace context its protocol carries into the frame, as a
top-level `traceparent` field:

| Protocol | Where the protocol carries it | In the frame |
|---|---|---|
| HTTP, gRPC | `traceparent` header | the call's response metadata |
| MQTT 5 | `traceparent` user property | `traceparent`, and every user property under `userProperties` |
| NATS | `traceparent` header | `traceparent`, and every header under `headers` |
| AMQP 0-9-1 | `traceparent` header | `traceparent`, and every header under `headers` |
| AMQP 1.0 | `traceparent` application property | `traceparent`, and every application property under `applicationProperties` |

A built-in detector tags a field named `traceparent` that holds a valid value
with the frame semantic `trace.parent`. A trace context somewhere else in a
frame can be tagged by hand (right-click the field, **trace.parent**), and
Bowire then reads it from there.

## Following it

A call or a frame with a trace id shows a **Trace** button: in the status bar
under the response, and in the header of a selected stream frame. It opens the
trace on the [correlated timeline](correlated-timeline.md): one lane per
protocol, one bar per call, one tick per frame, on one time axis. Click a bar
for its offset, duration and status.

What the timeline shows is what this Bowire saw of the trace: the calls it
made, the frames it received with that trace id, and the OTLP spans the
services exported to it. It keeps them in memory, the newest
`Bowire:Traces:Capacity` entries (default 5000).

## The services' own spans

With the OTLP plugin (`Kuestenlogik.Bowire.Protocol.Otlp`) loaded, Bowire
receives OpenTelemetry exports at `/otlp/v1/traces` (and `/metrics`, `/logs`)
on the workbench's own address. Point the systems under test at it:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:5080/otlp
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
```

OTLP/protobuf (gzipped or not) and OTLP/JSON both work. Every span of a
trace export joins its trace. It appears on the timeline's `otlp` lane with
the emitting service (`service.name`), its name, start, duration and
status; a span with status `ERROR` is marked failed. So a call Bowire made shows
next to what each service did with it, as long as the services propagate
the trace context Bowire sent.

The receiver sits behind the workbench's authentication (`--token`), like
every other workbench endpoint. A host that mounts the receiver itself with
`MapBowireOtlpReceiver` keeps that path as well.

## API

| Endpoint | Returns |
|---|---|
| `GET /api/traces/{traceId}?pageSize=&pageToken=` | The trace's entries (calls, frames and spans), in the order they were seen. Paged by sequence number, so entries added while you page are neither repeated nor skipped. |
| `GET /api/traces/{traceId}/timeline` | The trace as a recording, and its timeline model, as `POST /api/recordings/correlate` returns it. |

`POST /api/v1/invoke` names the trace a call went out in as `traceId`. A
stream (`POST /api/v1/invoke:stream`) names it in a `{"traceId":"…"}` line
before the first frame, and each frame that carries a trace context names its
own as `traceId`.
