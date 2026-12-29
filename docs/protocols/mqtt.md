---
title: MQTT
summary: 'Bowire discovers MQTT topics by connecting to a broker, subscribing to # for a short window (~3 seconds), and collecting every topic that publishes at least one message.'
---

# MQTT Protocol

Bowire discovers MQTT topics by connecting to a broker, subscribing to `#` for a short window (~3 seconds), and collecting every topic that publishes at least one message.

## Setup

```bash
dotnet add package Kuestenlogik.Bowire.Protocol.Mqtt
```

### Standalone

```bash
bowire --url mqtt://localhost:1883
```

### Embedded

```csharp
app.MapBowire(options =>
{
    options.ServerUrls.Add("mqtt://localhost:1883");
});
```

## Discovery

Topics are grouped by their first path segment:

- `sensors/temperature` and `sensors/humidity` become the `sensors` service
- `home/lights/kitchen` becomes the `home` service
- Single-segment topics go into `(root)`

Each topic surfaces as two methods:
- **Subscribe** (ServerStreaming) -- listen for messages on the topic
- **Publish** (Unary) -- send a message to the topic

## Payload Handling

MQTT payloads are binary. Bowire tries three strategies:

1. **JSON** -- parsed and pretty-printed
2. **UTF-8 text** -- displayed as plain text
3. **Binary** -- hex dump with byte count

## Trace context

Bowire connects with MQTT 5. A publish carries the call's W3C trace context
(`traceparent`, `tracestate`) as user properties. A received message's user
properties appear in its frame under `userProperties`. A `traceparent` among
them also appears as the frame's top-level `traceparent`, which leads to the
[trace](../features/tracing.md) it belongs to.

## Input Fields

- **payload** -- message content (JSON or text)
- **qos** -- Quality of Service (0 = AtMostOnce, 1 = AtLeastOnce, 2 = ExactlyOnce)
- **retain** -- whether the broker should retain the message

## Broker URL Formats

- `mqtt://host:1883` (standard)
- `mqtts://host:8883` (TLS)
- `ssl://host:8883`, `tls://host:8883` (TLS, same as `mqtts://`)
- `tcp://host:1883`
- `host:1883` (scheme optional, plain text)

A TLS address connects over TLS or not at all: the broker's certificate is
checked against the machine's trusted roots, and a broker that only speaks
plain text refuses the connection instead of receiving the messages in the
clear. Without a port, a TLS address uses 8883 and a plain one 1883.

## Settings

Set per workspace in **Settings → Plugins**; they reach the plugin at discovery
time (#640). A workspace that has never set one gets the default below.

- `autoInterpretJson` (bool, default `true`) — parse JSON payloads for structured display instead of raw text
- `scanDuration` (number, default `3`) — how long to subscribe to `#` during discovery, in seconds. Raise it on a quiet broker where topics are published infrequently; a topic that publishes nothing during the window is not discovered.

## Sample

[`samples/Kuestenlogik.Bowire.Sample.Mqtt`](https://github.com/Kuestenlogik/Bowire/tree/main/samples/Kuestenlogik.Bowire.Sample.Mqtt) is a **fully self-contained** demo — no docker. MQTTnet ships a pure-.NET embeddable broker, so one project runs the broker (`:1883`), a publisher emitting one retained reading per second on `bowire/sample/sensor`, **and** the embedded workbench at `/bowire`. Run it with `dotnet run`, then reach it either way:

- **Embedded** — open <http://localhost:5192/bowire>; the broker is already in the Sources rail.
- **Separate** — point a standalone workbench at the broker with `bowire --url mqtt://localhost:1883`.
