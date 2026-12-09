# onboardapi: observe, bridge, and fly with a control panel

Date: 2026-12-09 · Status: design, awaiting approval (builder check done)

## Intent

Bowire gets an onboardapi protocol plugin (`Kuestenlogik/Bowire.Protocol.OnboardApi`, tickets #1–#8). A user can:

1. **Send by hand.** Trigger any onboardapi message, for example in a test.
2. **Sit in between, without embedding.** Bowire runs standalone and joins the traffic in one of two ways:
   - **Observe:** it joins the DDS domain as one more participant, sees everything and can send.
   - **Bridge:** clients talk to Bowire on one domain, and Bowire forwards to the service on another. On the way it records, holds, changes, drops and injects messages.
3. **Fly the drone of the onboardapi digital twin from Bowire,** with raw messages and also with a simplified control: an on-screen joystick first, a physical gamepad second.

Why: today, the vendor's onboardapi-inspector covers inspection and debugging. The owner wants this inside Bowire, next to its other protocols, mocks, replay and MCP access, and as a way to drive the twin in tests.

## Goals

- Observe and bridge as two ways to attach Bowire to an onboardapi domain, chosen per connection.
- Manual send from the typed form. Notifications run as workbench streams.
- A **protocol-neutral interceptor**. Today's HTTP interceptor, reverse proxy and `bowire proxy` become contributors to one flow model, and the DDS bridge is the first non-HTTP contributor.
- A **control panel** in the core: an on-screen stick (later a gamepad) whose axes are bound to method calls. The plugin ships the bindings for drone and gimbal.
- Record and replay (#5) and the twin integration test (#6) stay in scope as planned.

## Non-goals

- A plain domain-to-domain router without inspection. DDS routers exist for that.
- A camera video view. The twin shows its camera in its own window.
- Decoys (#7) and the MCP pilot (#8). They stay in v0.2 and build on this.
- Raw DDS without the vendor runtime (see Constraints).

## Anti-goals

- **A stick that keeps the drone moving after the user lets go.** Releasing the stick, closing the panel, losing the channel or shutting Bowire down must send neutral values (0) on every bound axis.
- **Sending by default.** The onboardapi drives real devices, so sending, injecting and bridging stay off unless the host configuration allows them, and every sent message is audited (#4).
- **A second implementation path.** The joystick, the bridge rules and manual sends go through the same plugin calls and contracts as everything else, with the same rights, audit and errors.

## Constraints

- **The wire is only reachable through the vendor runtime.** The onboardapi README says the `.rmodel` files "are for documentation purposes only and do not reflect the actual interface used on the communication layer. Network communication is only possible through the provided libraries." The plugin therefore loads the user's own onboardapi .NET runtime from a configured path. Bowire does not ship it, because it is under EULA-RME-SDK-1.0. Discovery and message types come from that runtime, not from `.rmodel` files. Update #2 and #3 to say so.
- **The runtime is a NuGet package** (`onboardapidotnet`, from the upstream GitHub releases; 9.10.0 at the time of writing). It targets `netstandard2.1` (and `net461`) with native libraries for win-x64, linux-x64, linux-arm64 and android-arm64. It therefore loads in-process in Bowire's plugin load context, with no sidecar. The user downloads the package and accepts its licence, and the plugin configuration points at the `.nupkg` or its extracted folder. Only the twin is Windows-only (DX11). The twin and inspector are built on 9.9.0. The runtime version is part of the configuration, and slice 1 verifies that 9.10.0 talks to the 9.9.0 twin.
- **The EULA forbids reverse engineering** of the runtime and the twin. The plugin uses only the runtime's public API.
- **Domains, partitions, runtime path and bindings come from configuration**, never from code. The twin's domain 2 is an example value.
- **Vendor-neutral prose.** Repos and issues name the product (onboardapi), not the vendor. Upstream links and licence attribution stay, as for the TacticalAPI.
- **gRPC is the capsule.** New surfaces (interceptor, control panel sends) are gRPC services with REST transcoding. Finite lists are paged with stable cursors, and the flow stream has an SSE form that resumes via `Last-Event-ID` (owner's interface rules).
- No legacy compatibility. The interceptor's REST endpoints and flow shape are replaced in one cut and listed under CHANGELOG "Breaking".

## Approaches considered

**Control panel**
- **Chosen: 1A, a general control panel in the core**, built on the frame-semantics framework (`docs/architecture/frame-semantics-framework.md`). A binding maps a control axis or button to a method plus a request template. Other protocols (DIS, TacticalAPI, MQTT robots) can use it, and the gamepad becomes a second input source for the same bindings. It costs more core work.
- Rejected: 1B, a plugin-only UI. It is faster, but every protocol would have to build it again.

**Bridge**
- **Chosen by the owner: 2B, make the interceptor protocol-neutral now** and attach the DDS bridge as its first non-HTTP contributor. The result is one surface for HTTP and DDS flows, rules and injection, at the price of a large refactor up front.
- Rejected: 2A, a bridge with its own rules inside the plugin, deferring generalisation until a second non-HTTP bridge exists. The owner prefers one surface from the start.

## Design

### Plugin: attachment modes

Each onboardapi connection has a mode in its configuration:

| Mode | What Bowire does | Needs permission |
|---|---|---|
| `observe` | Joins domain *D* as a participant. Discovery, notifications as streams, recording. Can send when allowed. | Sending: `AllowSend` |
| `bridge` | Joins a client-side domain/partition *C* and a service-side domain/partition *S*. Forwards both directions: commands C→S, notifications S→C. Each forwarded message becomes an interceptor flow. | `AllowBridge`; injection also needs `AllowSend` |

The plugin's security check reports a host that allows sending or bridging on an untrusted transport, as the Akka plugin does for `Cluster/Down`.

### Core: protocol-neutral interceptor

The flow model drops its HTTP-only shape. Every flow is an envelope:

- `id`: monotonic sequence number, used as cursor and SSE event id
- `captured_at`, `protocol` (`http`, `onboardapi`, …), `source` (contributor instance, e.g. a bridge name)
- `direction`: request/response for HTTP, client→service or service→client for a bridge
- `address`: method + URL for HTTP, service/message/topic for DDS
- `payload`: JSON when decodable, otherwise bytes, with a truncation flag
- `metadata`: headers, DDS sample info and the like, as key/value pairs
- `correlation`: links a response to its request where the protocol has one
- `disposition`: forwarded, held, modified, dropped, injected or mocked

HTTP-specific fields (status, headers) move into `metadata` plus a typed HTTP detail renderer. The DDS bridge gets its own renderer. Both register by `protocol`.

**Contributors.** An `IBowireInterceptContributor` (core contract) feeds flows and accepts dispositions. The HTTP interceptor middleware, reverse proxy and `bowire proxy` are migrated onto it in the same cut. The onboardapi bridge implements it in the plugin.

**Rules** become protocol-neutral, with a match on `protocol`, `address` pattern and `direction`, and one action:
- **mock** (exists today for HTTP),
- **drop**,
- **modify** (JSON patch on the payload),
- **hold**: a breakpoint where the user releases, edits or drops the message in the workbench.

**Inject:** send a message into a contributor's stream as if it came from one side.

**Held messages** [call]:
- A held message holds its address (same topic/message type and key) in order. Later messages on that address queue behind it, so a release never reorders.
- Each hold has a timeout (configured, default 30 s). On timeout, on bridge stop or when the holding workbench session ends, the message and its queue are **dropped**, never released.
- For axis-like controls this means that holding stops the axis until released. The dead man's neutral bypasses the queue (see Control panel).

**HTTP scope** [call]: slice 3 delivers the new model, contract, gRPC service and the migration with parity (capture and mock). Slice 3b adds drop, modify, inject and hold for the three HTTP contributors. Hold in the embedded middleware blocks the host's request until release or timeout, and the 30 s default is shorter than typical request timeouts.

**Permissions** [call]:
- `AllowSend` and `AllowBridge` are per connection in the host configuration.
- Bridges are defined in configuration only in v0.1, not created at runtime from the workbench.
- Inject, modify and hold need the same right as a workbench send. Rule edits need the same right as editing mock rules today.

**Surface:** a gRPC service `bowire.intercept.v1.Intercept` with transcoding: list and get flows (paged, cursor = sequence number), list, create and delete rules, set dispositions on held flows, inject, and a server-streamed flow feed with an SSE form that resumes via `Last-Event-ID`. The rail UI (`intercepted-view.js`, `proxy-view.js`) moves onto it.

### Core: control panel

- A **control panel** is a workbench view with input sources: an on-screen stick (two axes) plus optional extra axes and buttons in slice 2, and a gamepad via the browser Gamepad API in slice 5.
- A **binding** says: when input *X* changes, call method *M* with request template *T*, filling the input value (scaled and with a dead zone) into a field path. Example: stick X → `HidJoystick/ReportAxis` `{ "KeyAxisIndex": 0, "Value": $x }`.
- Bindings are frame-semantics annotations (semantic `control.axis`, range −1..1) plus a binding document saved in the workspace. Plugins ship presets: the onboardapi plugin ships "drone" (axes 0–3) and "gimbal" (axes 4–6), and a zoom slider for `Camera/ConfigZoomLevel` (0–7).
- **Sending:** the panel opens one channel per bound method (`IBowireChannel`) and sends at a configured rate while the input deviates from the last sent value. It goes through the same capsule call as any workbench send, with the same rights and audit.
- **Dead man** *(builder's calls marked [call])*:
  - The browser sends neutral values on release and on panel close.
  - [call] The panel sends a heartbeat on its channel. The server side sends neutral on every bound axis when no heartbeat arrives within a configured window (default 250 ms), and also on channel loss and on shutdown. This covers a frozen or background tab and a lost browser connection.
  - [call] Neutral values from the dead man **bypass all interceptor rules** (no hold, drop or modify) and are recorded as flows with disposition `forwarded (safety)`.
  - Slice 1 records whether the twin holds the last axis value or falls back to zero by itself. The watchdog stays either way.
- In bridge mode, panel sends are **injections** into the bridge, so they appear as `injected` flows.
- **Precedence per axis (owner's decision):** while the panel is active in bridge mode, it overrides the client on exactly the axes it binds. The bridge drops the client's messages for those addresses (recorded as `dropped (overridden)`), and the client's other axes pass through. When the panel deactivates, the client gets those axes back after the neutral value has been sent. This needs an address-level override in the interceptor contract, not only rule matching.

## Slices (each shippable and demonstrable on its own)

0. **`bowire.invoke.v1` gRPC service (owner's decision: build the capsule first).** Today, workbench sends go over REST (`/api/invoke`, `/api/channel/open`). This slice adds a gRPC service for unary invoke, server-streamed invoke (transcoding carries it as line-delimited JSON; it has no numbered, resumable events, so it needs no SSE form) and channels (client and bidirectional streaming, with a WebSocket form for external clients), all with transcoding where it applies. The workbench, MCP and CLI move onto it, and the old endpoints go in one cut (CHANGELOG "Breaking"). *Done when:* every existing workbench send, stream and channel runs through the service, and the repo's transcoding and streaming-form tests cover it.
1. **Plugin base, observe mode, send by hand** (#2, #3, #4): runtime loading from configuration, discovery, typed form, notifications as streams, send guard. *Done when:* the twin's drone flies and zooms from the form, and gimbal rotations stream in.
2. **Control panel, on-screen stick** (core + plugin presets). *Done when:* the drone flies with the on-screen stick, and letting go stops it.
3. **Protocol-neutral interceptor** (core): new flow model, one flow store (replacing `CapturedFlowStore` and `InterceptedFlowStore`), contributor contract in the core package, rules, gRPC service with SSE, and the HTTP interceptor, reverse proxy and `bowire proxy` migrated. *Done when:* every existing HTTP interceptor and proxy feature works on the new model, and the old endpoints are gone.
3b. **New actions for HTTP:** drop, modify, inject and hold on the three HTTP contributors. *Done when:* each action works in embedded, reverse-proxy and MITM mode, and hold times out cleanly.
4. **DDS bridge** (plugin as contributor). *Done when:* the twin's sample controller, pointed at the client-side domain, flies the twin through Bowire, a drop rule blocks one axis, a hold rule pauses a message, and stick input is injected alongside.
5. **Gamepad source** for the control panel. *Done when:* a physical gamepad flies the drone through the same bindings.
6. **Record and replay** (#5) and the twin integration test (#6), as planned.

The order is 0 → 1 → 2 → 3 → 3b → 4 → 5 → 6. Slices 1 and 2 build on 0 and can ship before 3, so the drone flies before the interceptor refactor.

## Tests

- Plugin unit tests run against recorded sessions. Twin integration tests run on a Windows machine with DX11 and the user's runtime, and are skipped with a clear message when the runtime is absent, never shown as green.
- Interceptor: contract tests per contributor (HTTP and DDS) on the same envelope, and the repo's transcoding and streaming-HTTP-form tests cover the new service.
- Control panel: JS tests for scaling, dead zone, rate limiting and the dead-man paths, plus a browser check flying the twin.

## Left to the builder

- Exact proto field names and numbers, and the JSON-patch dialect for `modify`.
- How the runtime exposes discovery and dynamic types. The builder reads the runtime's public API and documents the mapping in #3.
- The layout of the control panel view, within existing workbench patterns.
