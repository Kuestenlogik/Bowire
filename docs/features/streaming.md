---
title: Streaming
summary: 'Bowire supports all streaming patterns for gRPC and SignalR, with real-time response display powered by Server-Sent Events (SSE).'
---

# Streaming

Bowire supports all streaming patterns for gRPC and SignalR, with real-time response display powered by Server-Sent Events (SSE).

## Call Types

| Type | Client Sends | Server Sends | Use Case |
|------|-------------|-------------|----------|
| **Unary** | 1 message | 1 message | Request/response (most common) |
| **Server Streaming** | 1 message | N messages | Live feeds, progress updates |
| **Client Streaming** | N messages | 1 message | File uploads, batch operations |
| **Duplex (Bidi)** | N messages | N messages | Chat, real-time collaboration |

## Server Streaming

1. Select a server streaming method (marked with a streaming badge)
2. Fill in the request JSON
3. Click **Send**
4. Responses appear in real-time as they arrive
5. Click **Stop** to cancel the stream early

Each incoming message is appended to the response viewer with a timestamp. A streaming indicator shows the connection is active.

## Client Streaming

1. Select a client streaming method
2. Type a JSON message and click **Add** to queue it
3. Repeat to add more messages
4. Click **Send All** to transmit all messages and receive the response

The queued messages are shown in a list above the editor. You can remove individual messages before sending.

## Duplex (Bidirectional)

See [Duplex Channels](duplex-channels.md) for the interactive duplex experience.

## Technical Implementation

A server stream is the `InvokeStream` rpc of the gRPC service `bowire.invoke.v1.Invoke`. The browser posts the call to `/bowire/api/v1/invoke:stream` (its JSON transcoding) and reads the answer as line-delimited JSON, one object per line as the frames arrive from the target service:

| Line | Description |
|------|-------------|
| `{"traceId":"…"}` | The trace the stream went out in; the first line, sent once |
| `{"frame":{…}}` | A response message: `index`, `data` (the JSON-encoded message), `timestampMs`, and where present `responseBinary`, `discriminator`, `interpretations`, `traceId` |
| `{"code":…,"message":…,"details":[…]}` | A `google.rpc.Status`, the last line, when the stream fails after frames arrived |

A stream that ends cleanly simply ends; there is no closing event. A call that fails before the first frame answers with an HTTP error status and the `google.rpc.Status` as the body. A plain HTTP response is all this needs, so it passes every reverse proxy.

Client-streaming calls use the duplex path: a WebSocket at `/bowire/api/v1/channel`, the HTTP form of the service's `Channel` rpc (see [Duplex Channels](duplex-channels.md)). Native gRPC clients reach both rpcs over HTTP/2.

## Metadata (Headers)

All streaming calls support metadata. Click the **Headers** button in the request panel to add key-value pairs sent as gRPC metadata or SignalR headers with the call.

See also: [Duplex Channels](duplex-channels.md), [Protocols](../protocols/index.md)
