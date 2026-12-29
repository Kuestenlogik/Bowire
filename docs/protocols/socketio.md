---
title: Socket.IO
summary: 'Bowire connects to Socket.IO 4.x servers and lists their events from configuration, from traffic it has seen and from an AsyncAPI document, with emit (unary, with acknowledgements) and listen (streaming) methods.'
---

# Socket.IO Protocol

Bowire connects to Socket.IO 4.x servers and gives every event it knows of a method of its own: an emit for an event the server handles, a listen for one it sends.

## Setup

```bash
dotnet add package Kuestenlogik.Bowire.Protocol.SocketIo
```

### Standalone

```bash
bowire --url socketio@http://localhost:3000/harbor
```

The URL's path is the namespace (`/harbor`); a call can also set it with the `X-Bowire-SocketIo-Namespace` header.

## Which events Bowire knows

Socket.IO has no reflection: nothing on the wire names the events a server handles or sends. Bowire takes them from three places and lists them together:

1. **Configuration.** In the plugin's settings, *Events the client sends* (`emitEvents`) and *Events the server sends* (`listenEvents`) take event names separated by commas, e.g. `join-dock, radio`. They apply to every Socket.IO server of the workspace.
2. **Traffic.** Every event a `listen` receives, and every event an `emit` sends, is learned for the URL. The next discovery lists it. Learned events are kept with the workspace, in `plugin-state.json` beside `plugin-settings.json`, so they are listed again after a restart. A learned method says so in its tooltip; to drop one the server no longer uses, right-click it in the sidebar and choose *Forget this learned method*, or run `bowire forget socketio <url> Socket.IO <event> --workspace <id>`; an agent calls the MCP tool `bowire.learned-methods.forget`. All three go through the same call (`POST /api/v1/learned-methods:forget`), and a running workbench stops listing the event at once. It comes back if the server sends or receives it again. Without a workspace (the CLI, an embedded host) learned events last as long as the process.
3. **An AsyncAPI document.** For the events in both directions with their messages, describe the server in AsyncAPI; see [below](#asyncapi).

Discovery connects to check that a Socket.IO server is there and lists what it knows. It does not listen for a while: what a short sniff catches is chance, and events the server only receives never show up on the wire.

## Connection

The plugin connects like Bowire's other HTTP clients: the HTTP-polling
transport uses the shared client (proxy, CA bundle, the localhost
certificate opt-in, HTTP auth from the environment), the WebSocket transport
uses the same proxy and certificate rules, and the call's headers go on the
handshake. On a host that restricts targets
([`AllowedServerUrls`](../embedding/options.md#allowedserverurls-liststring-default-empty)),
a Socket.IO URL outside the allowed set is refused before anything is dialled.

## Methods

| Method | Kind | What it does |
|---|---|---|
| `emit` | Unary | Emit the event named in `event`. |
| `listen` | ServerStreaming | Receive every event, or the one named in `event`. |
| `emit:<event>` | Unary | Emit that event. One per known event the client sends. |
| `<event>` | ServerStreaming | Receive that event. One per known event the server sends. |

### Emit input

```json
{
  "event": "join-dock",
  "data": 3,
  "ack": true
}
```

`data` is the event's argument. A JSON value is sent as that value. Text that reads as JSON (`3`, `{"dock": 3}`) is sent as the value it reads as, since the form's field is text; other text is sent as a string. Write `"3"` for the string 3. `emit:<event>` takes only `data` and `ack`.

With `ack` set, the call waits for the server's acknowledgement and returns it:

```json
{ "event": "join-dock", "status": "acknowledged", "ack": { "joined": true } }
```

Without it, the call returns once the event is sent: `{"event": "join-dock", "status": "emitted"}`.

### Listen output

Each received event is streamed as:

```json
{
  "event": "port-call-changed",
  "data": { "shipId": 140, "status": "Scheduled" },
  "timestamp": "2026-12-08T12:00:00Z"
}
```

A listen is in place once the client is connected; a flow step that waits for an event subscribes before the step that triggers it runs.

## AsyncAPI

An AsyncAPI document describes what Socket.IO cannot tell: the events in both directions. Bowire routes a document whose server protocol is `socketio` (HTTP) or `socketio-secure` (HTTPS) to this plugin:

- the server's `pathname` is the namespace;
- each channel is one event, named by its `address`;
- a `send` operation emits the event with the message as its argument, and `bindings.socketio.ack: true` waits for the acknowledgement;
- a `receive` operation listens for the event.

```yaml
asyncapi: 3.0.0
info:
  title: Harbor
  version: 1.0.0
servers:
  harbor:
    host: localhost:3000
    pathname: /harbor
    protocol: socketio
channels:
  joinDock:
    address: join-dock
  portCallChanged:
    address: port-call-changed
operations:
  joinDock:
    action: send
    channel:
      $ref: '#/channels/joinDock'
    bindings:
      socketio:
        ack: true
  portCallChanged:
    action: receive
    channel:
      $ref: '#/channels/portCallChanged'
```

AsyncAPI names no Socket.IO protocol or binding; `socketio`, `socketio-secure` and `bindings.socketio` are Bowire's own.
