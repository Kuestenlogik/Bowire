---
title: Duplex channels
summary: 'Bowire provides interactive bidirectional channels for duplex and client-streaming methods.'
---

# Duplex Channels

Bowire provides interactive bidirectional channels for duplex and client-streaming methods. A channel keeps the connection open so you can send and receive messages in real time.

## How It Works

When you select a duplex or client-streaming method and click **Open Channel**, Bowire creates an `IBowireChannel` that maintains a persistent connection to the target service:

1. The UI shows a split view: **Send** panel and **Receive** panel
2. Type messages in the Send panel and click **Send** to transmit each one
3. Received messages appear in the Receive panel in real-time
4. A counter shows messages sent and elapsed time
5. Click **Close** to end the channel from the client side

## Channel Status

The channel displays live status information:

- **Sent count** -- number of messages transmitted so far
- **Elapsed time** -- how long the channel has been open
- **Connection state** -- whether the channel is open or closed

## gRPC Duplex Example

For a gRPC chat service:

```protobuf
service ChatService {
  rpc Chat (stream ChatMessage) returns (stream ChatMessage);
}
```

Open a channel, type a message, and send it. Responses from the server appear instantly in the receive panel. Both directions operate independently -- you can send while receiving.

## SignalR Duplex

SignalR hub methods that accept `ChannelReader<T>` and return `IAsyncEnumerable<T>` or `ChannelReader<T>` are treated as duplex. The channel behavior is the same as for gRPC.

## Client Streaming Channels

For client-streaming methods, the channel allows sending multiple messages before closing. The response appears after you click **Close** to signal completion.

## Protocol Support

| Protocol | Duplex | Client Streaming |
|----------|--------|-----------------|
| gRPC | Yes | Yes |
| SignalR | Yes | Yes |
| SSE | No (server-to-client only) | No |

## Technical Implementation

A channel is the `Channel` rpc of the gRPC service `bowire.invoke.v1.Invoke`. Native gRPC clients call it as a bidirectional stream; the workbench uses its HTTP form, a WebSocket at `/bowire/api/v1/channel` that carries one proto-JSON message per text frame.

The client sends:

| Message | Description |
|---------|-------------|
| `{"open":{"call":{…},"methodType":"Duplex"}}` | The call to open (`serverUrl`, `protocol`, `service`, `method`, `metadata`, as for `/api/v1/invoke`), with `methodType` `Duplex` or `ClientStreaming`; the first message, sent once |
| `{"send":"<json>"}` | One request message, as a JSON string |
| `{"close":true}` | No more sends; responses keep coming until the channel is done |

The server answers with `{"opened":{…}}` (`clientStreaming`, `serverStreaming`, and a negotiated `subProtocol` where the protocol has one), `{"frame":{…}}` per response, `{"sent":{"sequence":n}}` per message sent, and `{"done":{"sentCount":…,"durationMs":…}}` when the response stream ends. `done` is the last message: every message the plugin took is acknowledged with `sent` before it, also when the plugin closed the channel because of that message. A message the plugin cannot read (JSON that does not parse or fit the method's input) is answered with `{"sendRejected":{"code":3,"message":…,"reason":"INVALID_INPUT"}}`: it was not sent, and the channel stays open. The socket closes with 1000 on success; otherwise with 4000 plus the gRPC status code (4003 for `INVALID_ARGUMENT`, 4007 for a target the server refuses), after a last text frame with the `google.rpc.Status`.

A browser may open the socket only from Bowire's own origin. An upgrade whose `Origin` is another site's is refused with 403 before anything is dialled; allow further origins with `Bowire:AllowedChannelOrigins` (`BowireOptions.AllowedChannelOrigins`). A client that sends no `Origin`, such as a script or an SDK, is not affected.

See also: [Streaming](streaming.md), [gRPC Protocol](../protocols/grpc.md)
