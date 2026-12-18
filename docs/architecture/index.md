---
summary: 'Bowire is a modular API browser built on ASP.NET.'
---

# Architecture

Bowire is a modular API browser built on ASP.NET. The core library provides the UI shell and a protocol-agnostic dispatch layer. Every protocol plugin &mdash; gRPC, REST, GraphQL, SignalR, WebSocket, SSE, MQTT, Socket.IO, OData, MCP, plus your own &mdash; handles the specifics behind a common `IBowireProtocol` contract.

## High-level shape

```mermaid
graph TB
    subgraph "Browser"
        UI["Bowire UI<br/>HTML/CSS/JS"]
    end
    subgraph "ASP.NET host"
        API["Bowire API endpoints"]
        REG["Protocol registry"]
        API --> REG
        REG --> GRPC["gRPC"]
        REG --> REST["REST"]
        REG --> GQL["GraphQL"]
        REG --> SIG["SignalR"]
        REG --> WS["WebSocket"]
        REG --> SSE["SSE"]
        REG --> MQTT["MQTT"]
        REG --> SIO["Socket.IO"]
        REG --> OD["OData"]
        REG --> MCP["MCP"]
    end
    subgraph "Target services"
        TGT["Any protocol<br/>the plugins speak"]
    end
    UI -->|HTTP / SSE| API
    GRPC --> TGT
    REST --> TGT
    GQL --> TGT
    SIG --> TGT
    WS --> TGT
    SSE --> TGT
    MQTT --> TGT
    SIO --> TGT
    OD --> TGT
    MCP -.->|wraps| REG
```

## Request flow

When the user invokes a method, the request crosses three layers:

```mermaid
sequenceDiagram
    Browser->>API: POST /bowire/api/v1/invoke
    API->>Registry: GetProtocol(id)
    Registry->>Plugin: InvokeAsync()
    Plugin->>Target: protocol-native call
    Target->>Plugin: response
    Plugin->>API: InvokeResult
    API->>Browser: JSON response
```

`/api/v1/invoke` is the REST form of the gRPC service `bowire.invoke.v1.Invoke`, produced by gRPC JSON transcoding. The workbench, MCP and the CLI reach the plugins only through this service (in process, through the pipeline behind it); a host that maps Bowire calls `services.AddBowire()` so the service is registered.

Server-streaming calls post to `<base>/api/v1/invoke:stream`, where `<base>` is the configured mount path (empty in standalone mode, `/bowire` in the embedded default). The answer is line-delimited JSON: the trace id first, then one frame per line as the plugin yields it. Client-streaming and duplex calls open a WebSocket at `<base>/api/v1/channel`, the HTTP form of the service's `Channel` rpc. Native gRPC clients call the same service over HTTP/2.

## No CORS proxy needed

The request flow above is the reason Bowire talks to any API without a CORS shim:

- The **browser** only ever calls `localhost:5080/api/*` (standalone) or `localhost:{host-port}/bowire/api/*` (embedded) &mdash; same origin as the UI, so same-origin policy is satisfied trivially and no preflight is issued.
- The **target service** is reached by the Bowire host process, not by the browser. Server-to-server traffic isn't subject to the same-origin policy, so endpoints without permissive `Access-Control-Allow-Origin` headers still work.

In other words, Bowire's architecture *is* the CORS proxy. There's no separate proxy layer to configure, no `*`-origin hole to poke in the target service, and no dev-tunnel / nginx rewrite to maintain. The one scenario that would invalidate this &mdash; upgrading a streaming channel directly from the browser to a non-Bowire endpoint &mdash; isn't how any current protocol plugin works.

## API endpoints

All endpoints are prefixed with the configured `RoutePrefix`. The standalone CLI mounts at the site root (empty prefix, `/api/...`); the embedded helper `MapBowire()` defaults to `/bowire`, callers can override (`MapBowire("/tools/api", …)`).

| Endpoint | Purpose |
|----------|---------|
| `GET /{prefix}` | Serves the browser UI |
| `GET /{prefix}/api/protocols` | Lists registered protocol plugins |
| `GET /{prefix}/api/services` | Lists all services across protocols |
| `POST /{prefix}/api/v1/invoke` | Invokes a unary call (`Invoke`) |
| `POST /{prefix}/api/v1/invoke:prepare` | Returns the request a plugin would send, without sending it (`PrepareInvoke`) |
| `POST /{prefix}/api/v1/invoke:stream` | Server-streaming call, answered as line-delimited JSON (`InvokeStream`) |
| `GET /{prefix}/api/v1/channel` | WebSocket for client-streaming and duplex calls (`Channel`) |
| `GET /{prefix}/mcp/sse` | MCP SSE transport |
| `POST /{prefix}/mcp/message` | MCP JSON-RPC message endpoint |

The `/api/v1/invoke*` routes and the channel WebSocket belong to the gRPC service `bowire.invoke.v1.Invoke` (`src/Kuestenlogik.Bowire/Protos/bowire/invoke/v1/invoke.proto`). A failed call answers with a `google.rpc.Status` (`code`, `message`, `details`) whose `google.rpc.ErrorInfo` detail in the domain `bowire.dev` names the reason: `INVALID_INPUT`, `NO_PLUGIN`, `NO_PREVIEW`, `REFUSED`, `REST_PLUGIN_REQUIRED`, `TARGET_NOT_ALLOWED`, `UPSTREAM_ERROR`, `CANCELED`, `DEADLINE_EXCEEDED` and others. A plugin names its own failure by throwing `BowireInvocationException`, for example `Refused` (`FAILED_PRECONDITION`, reason `REFUSED`) when its configuration does not allow the call; the pipeline passes it on unchanged on every path, invoke, stream and channel. Over HTTP the gRPC code maps to the status code: `INVALID_ARGUMENT` and `FAILED_PRECONDITION` to 400, `PERMISSION_DENIED` to 403, `UNIMPLEMENTED` to 501, `UNAVAILABLE` to 503, `DEADLINE_EXCEEDED` to 504.

A call may carry a `deadline` (a `google.protobuf.Duration`, in JSON `"1.5s"`). When it expires the plugin's call is cancelled and the call ends with `DEADLINE_EXCEEDED` (reason `DEADLINE_EXCEEDED`, the deadline in the ErrorInfo metadata), distinct from `CANCELED` (the caller went away) and `UPSTREAM_ERROR` (the target failed). A plugin whose transport carries a deadline is given it too: gRPC sets it on the call and sends `grpc-timeout`, its Connect transport sends `Connect-Timeout-Ms`. On a channel's `open` call it covers the channel's whole life; the WebSocket then closes with 4004. A non-OK status from the target itself is not an error of the call: it comes back in the response's `status` field.

### Naming the method on `/api/v1/invoke`

The invoke, stream and channel calls take `service` and `method`, and the contract is the same for every plugin: **`method` is the method's `name` from the discovery response**, with `service` the service's `name`. The other identifier discovery carries, `fullName`, is accepted as well — a caller that reads that field instead reaches the same method — because each plugin reduces it to the form its invoke path reads before the call is dispatched (`IBowireProtocol.ResolveMethodName`). `service/name` shapes (gRPC, MCP, JSON-RPC, GraphQL) drop the service prefix; route shapes (Pulsar's `pulsar/topic/<topic>/produce`, MQTT's `mqtt/<topic>/publish`) map onto the topic-and-op the plugin reads. Where a plugin cannot make sense of what it was sent, its error names the form it accepts.

```json
POST /api/v1/invoke
{ "serverUrl": "https://localhost:5001", "protocol": "grpc", "service": "demo.Greeter", "method": "SayHello", "messages": ["{}"] }
```

## Embedded vs. standalone

- **Embedded** &mdash; `MapBowire()` adds Bowire to an existing ASP.NET app. Plugins receive the host's `IServiceProvider`, so endpoint-metadata-based discovery (SignalR, REST via `IApiDescriptionGroupCollectionProvider`, SSE attributes) works out of the box.
- **Standalone** &mdash; the global .NET tool runs Bowire in its own ASP.NET process and connects to remote URLs. Every protocol plugin is available; discovery uses network protocols (gRPC reflection, OpenAPI fetch, GraphQL introspection, SDL upload, MCP listing) rather than the host's metadata.

## UI

The browser UI is a single-page application packaged as static assets. Pure HTML, CSS, and JavaScript &mdash; no framework dependency. It talks to the API via standard HTTP, line-delimited JSON streams, SSE and WebSockets.

See also: [Plugin architecture](plugin-architecture.md) · [Packages](packages.md) · [File formats](file-formats.md)
