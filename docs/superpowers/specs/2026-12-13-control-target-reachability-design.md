# Control panel: refuse Take control when the target is unreachable, show the connection

Ticket #1215 (milestone v2.17). Builds on #1216 (the drive stream renamed to `Operate`); every name below uses the
new names.

## Intent

Testing #1213 with the onboardapi twin switched off, the owner could take control: the panel read *In control*
while nothing reached anything. Bowire buffers nothing, so the first input came back rejected and was dropped. The
owner expects the panel to know whether the target application is there before it lets anyone take control, to
warn when the connection goes while in control, and to show the connection all along.

## Goals

- **Two levels of reachability**, decided by the owner (2026-12-13):
  - **The target application** (the twin as a whole). Unreachable: **Take control** is disabled, with the reason
    as its hint, and a take that arrives anyway is refused with that reason. In Prepare the checklist's target
    line reads ✗ instead of ✓.
  - **Each interface** (HidJoystick, Camera, …), i.e. each service the cockpit's bindings name. Unavailable while
    the application is there: never refused; the elements bound to that service are greyed out with a hover hint
    "No connection (Camera)" and send nothing.
- **A connection status** in the state bar in Prepare, Watch and Operate: connected, unreachable, or unknown.
- **Connection lost while in control**: a clear warning in the bar ("Target unreachable: inputs do not arrive");
  it clears when the target is back. Control is kept; the dead man stays what it is (the panel's heartbeat, not
  the target's).
- **Without a configured interval** the plugin is asked once when the cockpit opens (Prepare/Watch) and once more
  when Take control is clicked; a "Check again" action next to an unreachable status asks again. **With an
  interval** (plugin setting) the status is live: Take control enables itself when the twin starts, the warning
  comes and goes, greying follows the interfaces.
- **A plugin that cannot tell** reports *unknown*: Take control stays allowed, the bar says "Reachability unknown".
- Nothing about reachability ever sends a control value or any message to the target (#1214's rule).

## Non-goals

- No lock at the target and no lease (that is #1211's note).
- No buffering of inputs while the target is away.
- No reachability for protocols other than onboardapi in this ticket: they report unknown until a plugin
  implements the capability.

## Anti-goals

- A status that says *connected* while nothing arrives. If the plugin cannot know, it says unknown.
- Refusing control because one interface is missing (the owner: greying is enough there).
- Release control or Esc ever being blocked by a reachability state.
- Probing by sending: no pings, no neutral values, no "harmless" commands.

## Approaches

- **A — an optional plugin capability** (chosen): the plugin reports the target's state and each service's
  availability, once on request and as a stream of changes; the host carries it over gRPC to Watch and Operate.
  The plugin knows how its counterpart lives (DDS discovery for onboardapi); every other plugin says unknown.
- **B — the host asks the plugin at an interval**: every plugin would get the same polling, and the host would
  guess timing the plugin knows better. Rejected.
- **C — infer it from the feeds** (no message for a while = unreachable): confuses a silent target with an absent
  one, and a cockpit without feeds would never know. Rejected.

## Findings the design rests on (spike against the twin, 2026-12-13)

- The onboardapi runtime (`onboardapidotnet` 9.10.0) offers `ddkit_actors_SessionFactory.instance().getSession(domain)`
  with `findServices(module)` and `findClients(module)`; `module` is `M_<Interface>` (`M_HidJoystick`,
  `M_Camera`). Each result is an `ActorInfo` with `clientName`, `procName`, `processId`, `hostName`,
  `openReaders`, `openWriters`.
- Twin off: both lists empty for every interface. Twin running: `M_HidJoystick` has one client in process `Game`
  reading `EventButton,ReportAxis`; `M_Camera` and `M_CoordinateFrame` have a service there. Twin killed: gone
  from discovery after about 10 s (the DDS lease).
- Nothing in the runtime changes; only our plugin (Bowire.Protocol.OnboardApi) calls this existing API.
- The runtime has no change callback, so live status means looking at discovery at the configured interval inside
  the plugin. Bowire itself waits on nothing: it gets changes as a stream.
- A fresh DDS session needs a moment before it sees the other side; the plugin keeps one session open per domain
  so that a single look is already right.

## Decided

### Core (Kuestenlogik.Bowire)

- New optional capability next to `IBowireProtocol`, implemented on the same class (like
  `IBowireControlPresets`), name `IBowireReachability`:
  - `Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)`
  - `IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)`:
    the current state first, then every change; a plugin with no live checking configured yields the current
    state once and ends.
  - `BowireReachability`: `Target` (`Reachable` | `Unreachable` | `Unknown`), `Reason` (text for the hint, e.g.
    "No onboardapi participant of 'twin' on DDS domain 2"), and per service `Available` (true/false/unknown)
    with a reason.
- A plugin without the capability is `Unknown` for target and services.
- `BowireInvocationPipeline` gets the two calls. They run through the pipeline's target policy (a locked-out URL
  is refused as an invoke would be), the protocol pick and tracing; nothing outside the pipeline calls the
  capability. *(Builder's call, confirmed in review: discovery itself does not go through the pipeline, so "as
  discovery" was not a usable rule.)*

### Control service (bowire.control.v1)

- `ControlReachability` message: `target` (enum or string reachable/unreachable/unknown), `reason`, repeated
  `ControlServiceReachability { service, available (reachable/unreachable/unknown), reason }`.
- `rpc GetReachability(GetReachabilityRequest) returns (ControlReachability)`, REST
  `POST /api/v1/control:reachability` (server, protocol, services). For the one look, the "Check again" action,
  CLI and MCP.
- **Watch** carries it live: `WatchRequest` gets `repeated string services` (the bindings' services);
  `WatchEvent` gets `ControlReachability reachability`. Watch then also runs for a cockpit without feeds when
  services are given. One stream for everything, because the browser holds only six HTTP/1.1 connections per host.
- **Operate**:
  - Take is checked by a fresh `GetReachabilityAsync` through the pipeline. The server now answers every take:
    `OperateTaken {}` when control is taken (target `Reachable` or `Unknown`), `OperateTakeRefused { reason }` when
    the target is `Unreachable` (nothing sent, the session not in control). The rail shows *Taking control…*
    (the existing `control.state.taking`) until one of them arrives; on a refusal it closes the operation, as
    Release does, and lands in Watch with the reason. *(Builder's call.)*
  - While in control the session follows `WatchReachabilityAsync` and sends `OperateReachability`
    (a `ControlReachability`) on every change, so a client without Watch (CLI, MCP) gets the warning too.
  - Inputs to a binding whose service is reported unavailable are not refused by the server (the client greys
    them out); a send that fails is rejected as today.

### onboardapi plugin (Bowire.Protocol.OnboardApi, separate repo)

- Implements `IBowireReachability` with the runtime's session: target reachable when discovery finds any actor of
  the counterpart role for any configured endpoint of the connection (for a `Service` endpoint of Bowire, clients
  of `M_<Interface>`; for a `Client` endpoint, services); each service available when its endpoint's counterpart
  is found.
- New setting `Connections:N:ReachabilityIntervalMs` (0 or absent: no live checking, one look per request). The
  default comes from configuration, never from code. The sample `appsettings.twin.json` sets it.
- Runtime not loaded or connection not configured: target `Unreachable` with that reason (it cannot work at all).

### Workbench (control rail)

- The rail asks `GetReachability` when a cockpit opens and follows Watch's reachability events. In Prepare, where
  no Watch runs today, the rail opens a Watch with the services and no feeds, so Take control there also
  enables itself live when the plugin checks at an interval; entering Watch replaces it with the full Watch, so
  there is never more than one. *(Builder's call.)*
- State bar: a status chip in all three stages (● connected, ✗ unreachable, ? unknown), text and symbol, not
  colour alone, announced through the bar's existing aria-live.
- Take control disabled while the target is unreachable; its title is the reason; "Check again" beside it.
- Prepare checklist: the target line ✓ / ✗ / ? with the reason.
- Operate: the warning line while unreachable; it clears when reachable again.
- Elements bound to an unavailable service: greyed (inert, `aria-disabled`), title "No connection (<service>)";
  they send nothing while greyed. Instruments and the map whose feed's service is unavailable are greyed with the
  same hint (the owner: everything per interface is greyed); Watch is given the feeds' services too.
  *(Builder's call, from the owner's "for everything else grey out".)*
- Never greyed: Release control, Esc, and the route bar's Fly, Pause, Resume and Abort, including the abort of an
  autonomous mission. A stop must never be blocked; a route the target cannot take comes back refused as today.
  *(Builder's call, from the anti-goals.)*
- Locale keys in en and de (German idiomatic: "Keine Verbindung", "Ziel nicht erreichbar", "Erneut prüfen").

### Docs and tests

- `docs/architecture/control-panel.md`: a section on reachability (the two levels, interval, unknown, the ~10 s
  lease on DDS); the plugin repo's `docs/protocol.md` the new setting.
- Core: pipeline and Operate session tests (take refused when unreachable, allowed when unknown, reachability
  messages on change, nothing sent by any of it), Watch with services and no feeds, REST transcoding of
  `GetReachability`, the streaming-HTTP-form rule test still green.
- JS: rail tests for the chip, disabled Take with hint, check again, greyed elements, warning in Operate.
- Plugin: tests against a fake discovery (found / not found / partly found / changes with an interval), and a
  TwinTests case against the real twin.
- Browser check against the twin: off → Take disabled ✗; started → enabled (with interval live, without after
  Check again); killed while in control → warning after the lease; Camera-only cockpit element greyed when its
  endpoint is absent.

## Delivery across the two repos

- The plugin builds against the published `Kuestenlogik.Bowire` package (2.16.0 today) from nuget.org. It can take
  `IBowireReachability` only once core 2.17 is published.
- Development and the browser check against the twin use a local pack of core (`scripts/ci/pack-local`) as a
  local feed for the plugin; nothing of that is committed in the plugin repo.
- Decided by the owner (2026-12-13): core 2.17 is released first, then the plugin takes it; #1215 closes only
  when the plugin part has shipped against the published packages. Open items of milestone v2.17 move to v2.18
  at that release. A 2.16.1 is not an option: main already carries breaking changes since 2.16.0 (#1213, #1216),
  and a patch would need a branch, which the work rules exclude.
- Order: core part of #1215 (proto, pipeline, Operate, Watch, rail; tested; twin check with a local pack) →
  release 2.17 → plugin implements `IBowireReachability` on 2.17 → twin check on published packages → close.

## Left to the builder

- Exact enum vs. string representation in the proto (follow what the control proto does elsewhere).
- Whether Watch and Operate share one host-side reachability subscription per server and service set.
- Wording of the hints within the meaning above.
- How the plugin's fake discovery is abstracted for tests.
