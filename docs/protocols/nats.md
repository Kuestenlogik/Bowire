---
title: NATS
summary: 'In-tree NATS plugin on the official NATS.Net 2.x client. Three discovery sources from one shared connection: subject sampling, JetStream streams, Services API.'
---

# NATS Protocol

Bowire's NATS plugin connects to any `nats://` server over the official **NATS.Net 2.x** client and discovers the surface from **three sources** running on the same connection: passive subject sampling on the `>` wildcard, JetStream stream enumeration (when `-js` is on), and the Services API (`$SRV.PING` broadcast).

## Setup

In-tree plugin — no separate install needed.

### Standalone

```bash
bowire --url nats://localhost:4222
```

### Embedded

```csharp
app.MapBowire(options =>
{
    options.ServerUrls.Add("nats://localhost:4222");
});
```

## URL shapes

```
nats://host:4222          # core
tls://host:4443           # TLS
ws://host:8080            # WebSocket transport
wss://host:8443           # WebSocket over TLS
host[:port]               # bare; scheme defaults to nats://
```

## Discovery

Three sources, each best-effort (a failure in one doesn't kill the others):

1. **Subject sampling** — subscribe to `>` for a short window (default 3 s, configurable via the `scanDuration` setting), group observed subjects by first-token prefix into services. Each subject becomes three methods:
   - **Publish** (Unary)
   - **Subscribe** (ServerStreaming) — accepts a `queue_group` metadata key for NATS-side load-balanced fan-out
   - **Request** (Unary) — req/reply with inbox replies
2. **JetStream streams** — `INatsJSContext.ListStreamsAsync` enumerates streams; each becomes a `JetStream:<name>` service with `info` (Unary), `consume` (ServerStreaming via ordered consumer), and one JS-acked `publish` per filtered subject.
3. **Services API** — `$SRV.PING` broadcast collects responding service names; a follow-up `$SRV.INFO.<name>` request parses the endpoint list and exposes each endpoint as a req/reply method.

## Payload Handling

Same JSON → UTF-8 → hex fallback chain Bowire uses for MQTT.

## Trace context

A publish, a request, a JetStream publish and a Services request carry the
call's W3C trace context (`traceparent`, `tracestate`) as message headers. A
received message's headers appear in its frame under `headers` (the last value
of a repeated header). A `traceparent` among them also appears as the frame's
top-level `traceparent`, which leads to the [trace](../features/tracing.md) it
belongs to. A message without headers keeps the frame it always had.

## Settings

- `autoInterpretJson` (bool, default `true`) — parse JSON payloads for structured display
- `scanDuration` (number, default `3`) — subject-scan window in seconds

## Sample

A combined sample lives at [`samples/Kuestenlogik.Bowire.Sample.Nats`](https://github.com/Kuestenlogik/Bowire/tree/main/samples/Kuestenlogik.Bowire.Sample.Nats) — it mounts the embedded workbench at `/bowire` and runs a resilient publisher on `bowire.sample`, pointed at an external NATS broker (its own `docker-compose.yml`, JetStream on `:4222`). `docker compose up`, then `dotnet run`, and open <http://localhost:5193/bowire> — or point a separate workbench at `nats://localhost:4222`. (The host starts even before the broker is up; the subject lights up once it appears.)
