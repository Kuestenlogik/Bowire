# Control target reachability Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Take control is refused while the target application is unreachable, interfaces that are absent grey out their elements, and the rail shows the connection in Prepare, Watch and Operate (#1215).

**Architecture:** An optional plugin capability `IBowireReachability` reports the target's state and each service's availability, once or as a change stream. The invocation pipeline is the only caller (target policy, protocol pick, tracing). The control service carries it as a unary `GetReachability` (REST), as events on `Watch`, and inside `Operate` (take answered with taken/refused, changes while operating). The rail renders the status, disables Take, greys elements.

**Tech Stack:** .NET 10, gRPC with JSON transcoding, xunit v3 (MTP), plain browser JS with `node --test`.

**Spec:** `docs/superpowers/specs/2026-12-13-control-target-reachability-design.md`

## Global Constraints

- English everywhere in the repo; German only in `locales/de.json`, idiomatic ("Keine Verbindung", "Ziel nicht erreichbar", "Erneut prüfen", "Erreichbarkeit unbekannt").
- gRPC is the capsule: the rail, REST, CLI and MCP reach reachability only through the control service's rpcs; the plugin capability is called only through `BowireInvocationPipeline`.
- Every new unary rpc has `google.api.http`; `RpcHttpFormRuleTests` stays green.
- Nothing about reachability sends a message to the target (#1214).
- Release control and Esc are never blocked; route bar buttons (Fly, Pause, Resume, Abort, autonomous abort) are never greyed.
- Async waits are handshakes, no sleeps or polling in Bowire; tests stay parallel.
- No legacy aliases (pre-1.0 style one cut); proto field numbers of existing fields unchanged.
- Fix warnings, do not suppress them.
- Reachability strings on the wire: `"reachable"`, `"unreachable"`, `"unknown"` (the control proto uses strings for states, as `OperateRoute.state` does).

## Review Focus

- A plugin without the capability (every plugin but onboardapi today): target and services read *unknown*, Take control stays enabled, the bar says "Reachability unknown". → Task 1 and Task 6 tests.
- A locked-out server URL (`AllowedServerUrls`): `GetReachability` is refused like an invoke (TARGET_NOT_ALLOWED), never reaches the plugin. → Task 1 test.
- The plugin's reachability call throws: the pipeline reports *unknown* with the error as reason; take is not refused because of a failing check. → Task 1 test.
- The reachability stream ends or fails while operating: no warning is invented, the last known state stays, and the session keeps working. → Task 4 test.
- A cockpit without feeds in Watch or Prepare still gets reachability events (Watch runs for services alone). → Task 3 test.

---

### Task 1: Core capability and pipeline calls

**Files:**
- Create: `src/Kuestenlogik.Bowire/IBowireReachability.cs`
- Create: `src/Kuestenlogik.Bowire/Models/BowireReachability.cs`
- Create: `src/Kuestenlogik.Bowire/Invocation/BowireInvocationPipeline.Reachability.cs` (partial of the existing class)
- Modify: `src/Kuestenlogik.Bowire/Invocation/BowireInvocationPipeline.cs` (extract the target-policy check of `Resolve` into `private void Allow(string serverUrl)` so both use it)
- Test: `tests/Kuestenlogik.Bowire.Tests/Invocation/BowireReachabilityPipelineTests.cs`

**Interfaces:**
- Produces:
  - `namespace Kuestenlogik.Bowire; public interface IBowireReachability { Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct); IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct); }` — doc: implemented next to `IBowireProtocol` on the same class; the watch yields the current state first, then each change, and ends after the first when the plugin does no live checking; nothing is sent to the target.
  - `namespace Kuestenlogik.Bowire.Models; public enum BowireReachabilityState { Unknown, Reachable, Unreachable }`
  - `public sealed record BowireServiceReachability(string Service, BowireReachabilityState State, string Reason);`
  - `public sealed record BowireReachability(BowireReachabilityState Target, string Reason, IReadOnlyList<BowireServiceReachability> Services) { public static BowireReachability Unknown(IReadOnlyList<string> services, string reason = ""); }`
  - On the pipeline: `public Task<BowireReachability> GetReachabilityAsync(string serverUrl, string? protocol, IReadOnlyList<string> services, CancellationToken ct)` and `public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, string? protocol, IReadOnlyList<string> services, CancellationToken ct)`.

- [ ] **Step 1: Write the failing tests** in `BowireReachabilityPipelineTests` with a fake plugin implementing both `IBowireProtocol` and `IBowireReachability` (and a second fake with only `IBowireProtocol`), using `BowireInvocationPipeline.ForLocal(registry)` and, for the policy case, the public constructor with `BowireTargetPolicy.For(options with AllowedServerUrls = ["onboardapi://twin"], …)` (follow how `BowireInvocationPipelineTests` builds a restricted policy):
  - `GetReachability_APluginWithTheCapability_ReportsWhatItSays` — fake returns target `Unreachable`, reason `"no participant"`, service `HidJoystick` `Unreachable`; assert the same record comes back.
  - `GetReachability_APluginWithoutIt_IsUnknown_ForTheTargetAndEveryService` — services `["HidJoystick","Camera"]`; assert `Target == Unknown`, two services both `Unknown`.
  - `GetReachability_ALockedOutUrl_IsRefused_AndNeverAsksThePlugin` — assert `BowireInvocationException` with `Failure == TargetNotAllowed`, fake's call count 0.
  - `GetReachability_APluginThatThrows_IsUnknown_WithTheErrorAsReason` — fake throws `InvalidOperationException("runtime gone")`; assert `Target == Unknown`, `Reason` contains `"runtime gone"`.
  - `WatchReachability_PassesThePluginsChanges_InOrder` — fake yields Unreachable then Reachable; assert both, in order.
  - `WatchReachability_APluginWithoutIt_YieldsUnknownOnce_AndEnds`.
- [ ] **Step 2: Run them and see them fail**
  Run: `dotnet build tests/Kuestenlogik.Bowire.Tests && artifacts/bin/Kuestenlogik.Bowire.Tests/debug/Kuestenlogik.Bowire.Tests.exe -class "Kuestenlogik.Bowire.Tests.Invocation.BowireReachabilityPipelineTests"`
  Expected: build errors (types missing).
- [ ] **Step 3: Implement** the interface, the records and the two pipeline methods. Protocol pick as `PickProtocol(protocol ?? hint)`; `hint@url` parsing as in `Resolve`; an activity `bowire.reachability` with tags `protocol`, `server`. A plugin exception (not `BowireInvocationException`) maps to `Unknown` with its message; a `BowireInvocationException` from policy or protocol pick propagates.
- [ ] **Step 4: Run them and see them pass** (same command). Expected: 6 passed.
- [ ] **Step 5: Commit** `feat(core): plugins can say whether a target is reachable, asked through the pipeline (#1215)`.

### Task 2: `GetReachability` on the control service

**Files:**
- Modify: `src/Kuestenlogik.Bowire.Control/Protos/bowire/control/v1/control.proto`
- Create: `src/Kuestenlogik.Bowire.Control/ReachabilityRpc.cs` (mapping between `BowireReachability` and the proto message, and the rpc body)
- Modify: `src/Kuestenlogik.Bowire.Control/ControlRpc.cs` (the `ControlGrpcService` override delegates to `ReachabilityRpc`)
- Test: `tests/Kuestenlogik.Bowire.IntegrationTests/Control/ControlRpcTests.cs`

**Interfaces:**
- Consumes: Task 1's pipeline methods.
- Produces (proto):
  ```proto
  rpc GetReachability(GetReachabilityRequest) returns (ControlReachability) {
    option (google.api.http) = { post: "/api/v1/control:reachability" body: "*" };
  }
  message GetReachabilityRequest { string server_url = 1; string protocol = 2; repeated string services = 3; }
  message ControlReachability { string target = 1; string reason = 2; repeated ControlServiceReachability services = 3; }
  message ControlServiceReachability { string service = 1; string state = 2; string reason = 3; }
  ```
  `internal static class ReachabilityRpc { public static ControlReachability ToMessage(BowireReachability r); public static string Text(BowireReachabilityState s); }`
- [ ] **Step 1: Write the failing tests** in `ControlRpcTests` (extend its fake plugin with `IBowireReachability`, settable result):
  - `GetReachability_OverRest_ReportsTheTargetAndEachService` — POST `/bowire/api/v1/control:reachability` `{"serverUrl":"…","services":["HidJoystick","Camera"]}`; fake says target reachable, Camera unreachable `"no service"`; assert JSON `target == "reachable"`, services `[{service:"HidJoystick",state:"reachable"},{service:"Camera",state:"unreachable",reason:"no service"}]`.
  - `GetReachability_ForAPluginWithoutTheCapability_IsUnknown` — assert `target == "unknown"`.
- [ ] **Step 2: Run and see them fail**: `artifacts/bin/Kuestenlogik.Bowire.IntegrationTests/debug/Kuestenlogik.Bowire.IntegrationTests.exe -class "Kuestenlogik.Bowire.IntegrationTests.Control.ControlRpcTests"` → 404 / build error.
- [ ] **Step 3: Implement** proto, mapping and rpc (server URL and protocol defaults as `Watch` does: empty server → host default, empty protocol → scheme). Errors via `InvokeStatus.ToRpcException`.
- [ ] **Step 4: Run them, and `RpcHttpFormRuleTests`, and see them pass.**
- [ ] **Step 5: Commit** `feat(control): GetReachability asks whether the target and its services are there (#1215)`.

### Task 3: Watch carries reachability

**Files:**
- Modify: `control.proto` (`WatchRequest.services = 4`, `WatchEvent.reachability = 3`)
- Modify: `src/Kuestenlogik.Bowire.Control/WatchRpc.cs`
- Test: `tests/Kuestenlogik.Bowire.IntegrationTests/Control/WatchTests.cs`

**Interfaces:**
- Consumes: Task 1 `WatchReachabilityAsync`, Task 2 `ReachabilityRpc.ToMessage`.
- Produces: `WatchEvent { oneof kind { FeedMessage message = 1; FeedEnded ended = 2; ControlReachability reachability = 3; } }`; a watch with services and no feeds runs (today it returns at once).
- [ ] **Step 1: Write the failing tests** (extend `StreamingPlugin` with `IBowireReachability` whose watch the test writes through a `Channel<BowireReachability>`):
  - `Watch_WithServices_SendsTheReachability_AndEachChange` — write Unreachable, then Reachable; assert two `reachability` events in order, feeds unaffected.
  - `Watch_ServicesWithoutFeeds_StillRuns_ForTheReachability` — no feeds; assert one reachability event arrives.
  - `Watch_TheReachabilityStreamEnds_TheFeedsGoOn` — complete the channel; a later feed message still arrives.
- [ ] **Step 2: Run and see them fail** (`-class "…Control.WatchTests"`).
- [ ] **Step 3: Implement**: one more producer in the outbox when `request.Services` is non-empty; the watch's lifetime is all producers; a failed reachability stream ends only itself (no event).
- [ ] **Step 4: Run and see them pass**, the existing Watch tests included.
- [ ] **Step 5: Commit** `feat(control): Watch says whether the target is reachable, also without feeds (#1215)`.

### Task 4: Operate answers take and follows reachability

**Files:**
- Modify: `control.proto` (server messages)
- Modify: `src/Kuestenlogik.Bowire.Control/OperateSession.cs`, `OperateRpc.cs`
- Test: `tests/Kuestenlogik.Bowire.Tests/Control/OperateSessionTests.cs`, `tests/Kuestenlogik.Bowire.IntegrationTests/Control/OperateSocketTests.cs`

**Interfaces:**
- Consumes: Task 1 pipeline calls; Task 2 `ReachabilityRpc.ToMessage`.
- Produces (proto, next free numbers in `OperateServerMessage.kind`):
  `OperateTaken taken = 7; OperateTakeRefused take_refused = 8; ControlReachability reachability = 9;` with `message OperateTaken {}` and `message OperateTakeRefused { string reason = 1; }`.
  On the session: `public Task TakeAsync(Func<CancellationToken, Task<BowireReachability>> check)` replaces `TakeControl()` (refused after shutdown as today, emitting `Neutralised{shutdown}`); `public Task FollowReachabilityAsync(IAsyncEnumerable<BowireReachability> changes, CancellationToken ct)` emits `reachability` per item. `OperateRpc` calls `_ = session.TakeAsync(...)` for `take` (the loop keeps reading heartbeats) and starts `FollowReachabilityAsync` with the bindings' distinct services after `opened`.
- [ ] **Step 1: Write the failing tests**:
  - Session: `Take_TheTargetUnreachable_IsRefusedWithTheReason_AndSendsNothing` (check returns Unreachable "twin not on DDS domain 2"; emitted `take_refused.reason` equals it; an input after it sends nothing; no `taken`).
  - Session: `Take_TheTargetReachable_IsTaken` and `Take_TheTargetUnknown_IsTaken` (emitted `taken`; a following input is sent).
  - Session: `FollowReachability_EmitsEachChange_AndAnEndedStreamChangesNothing` (two items → two `reachability`; stream completes → session still takes inputs).
  - Existing tests calling `TakeControl()` switch to `await TakeAsync(_ => Task.FromResult(BowireReachability.Unknown([])))` through one helper in each test class.
  - Socket: `Operate_Take_AgainstAnUnreachableTarget_IsRefused` and `Operate_Take_AgainstAReachableTarget_SaysTaken` (the recording plugin gains `IBowireReachability`).
- [ ] **Step 2: Run and see them fail** (`-namespace "Kuestenlogik.Bowire.Tests.Control"` and the socket class).
- [ ] **Step 3: Implement.** Release/close/dead man unchanged; refusal leaves the session not in control and open.
- [ ] **Step 4: Run all control tests in both suites and see them pass.**
- [ ] **Step 5: Commit** `feat(control): taking control is refused while the target is unreachable (#1215)`.

### Task 5: The operate client waits for the answer

**Files:**
- Modify: `src/Kuestenlogik.Bowire.Control/wwwroot/js/control-client.js`, `control-rail.js` (take flow only)
- Test: `tests/Kuestenlogik.Bowire.Tests/wwwroot-js/control-client.test.mjs`, `control-rail.test.mjs`

**Interfaces:**
- Produces: handlers `onTaken()`, `onTakeRefused({reason})`, `onReachability(reachability)` in `bowireOpenOperate`; in the rail, `bowireControlTaken()` runs on `onTaken`, not right after `take()`; `s.opening` (shown as `control.state.taking`) stays true until taken or refused; on `onTakeRefused` the rail closes the operation, `s.mode = 'watch'`, `s.error = reason`.
- [ ] **Step 1: Write the failing tests**: client dispatches `{"taken":{}}`, `{"takeRefused":{"reason":"x"}}`, `{"reachability":{…}}` to the handlers; rail: after `onOpened` the bar reads Taking control and `inControl` is false; `onTaken` → In control; `onTakeRefused` → Watching with the reason and the operation closed. Update the rail rig (`operations()`) so existing tests call `handlers.onTaken()` after `onOpened`.
- [ ] **Step 2: Run and see them fail**: `cd tests/Kuestenlogik.Bowire.Tests/wwwroot-js && node --test control-client.test.mjs control-rail.test.mjs`.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the whole JS suite** (`node --test`) and see it pass.
- [ ] **Step 5: Commit** `feat(control): the rail is in control only once the server says so (#1215)`.

### Task 6: The rail shows the connection and greys what is absent

**Files:**
- Create: `src/Kuestenlogik.Bowire.Control/wwwroot/js/control-reach.js` (state, chip, greying predicates, the one look, check again); register it where the other `control-*.js` are bundled (the csproj's resource glob already takes `wwwroot/js/*.js`; confirm the bundle order list if one exists)
- Modify: `control-rail.js` (state bar chip, Take disabled + title + Check again, checklist line, Operate warning), `control-feeds.js` (Watch request gets `services`: bindings' and feeds' services; reachability events; a Prepare watch with services only), `control-deck.js` (greyed elements and instruments: class `bowire-control-unavailable`, `aria-disabled="true"`, title, no input sent)
- Modify: `src/Kuestenlogik.Bowire/wwwroot/locales/en.json`, `de.json`; `src/Kuestenlogik.Bowire/wwwroot/bowire.css` (greyed style, chip)
- Test: `tests/Kuestenlogik.Bowire.Tests/wwwroot-js/control-reach.test.mjs`, `control-rail.test.mjs`

**Interfaces:**
- Consumes: Task 2 REST `POST {prefix}/api/v1/control:reachability`, Task 3 watch event `reachability`, Task 5 `onReachability`.
- Produces: `bowireControl.reach = { target: 'reachable'|'unreachable'|'unknown', reason: '', services: { [name]: { state, reason } } }`; `bowireControlReachCheck()` (POST, sets `reach`, renders); `bowireControlServiceAvailable(service) -> boolean` (false only when `services[service].state === 'unreachable'`); `bowireControlTakeBlocked() -> string` (reason or '').
- Locale keys (en / de): `control.reach.connected` "Connected" / "Verbunden"; `control.reach.unreachable` "Target unreachable" / "Ziel nicht erreichbar"; `control.reach.unknown` "Reachability unknown" / "Erreichbarkeit unbekannt"; `control.reach.checkAgain` "Check again" / "Erneut prüfen"; `control.reach.lost` "Target unreachable: inputs do not arrive" / "Ziel nicht erreichbar – Eingaben kommen nicht an"; `control.reach.noConnection` "No connection ({service})" / "Keine Verbindung ({service})"; `control.check.target` "Target: {reason}" / "Ziel: {reason}".
- [ ] **Step 1: Write the failing tests**:
  - `control-reach.test.mjs`: the one look posts server, protocol and the bindings' plus feeds' services; `unreachable` → `bowireControlTakeBlocked()` returns the reason; `unknown` → ''.
  - rail: Prepare with `reach.target = 'unreachable'` renders Take disabled with the reason as title and a Check again button; `unknown` renders Take enabled and the text `control.reach.unknown`; checklist target line ✗ / ✓ / ?.
  - rail: Operate with a reachability event `unreachable` shows `control.reach.lost`; `reachable` clears it; Release stays enabled throughout.
  - deck: an element whose binding's service is unreachable has `aria-disabled="true"`, the title `No connection (Camera)`, and moving it sends no input; an instrument whose feed's service is unreachable is greyed with the same title; the route bar's buttons are not greyed.
  - feeds: the Watch request contains `services`; a cockpit with bindings but no feeds still opens a watch in Prepare.
- [ ] **Step 2: Run and see them fail** (`node --test control-reach.test.mjs control-rail.test.mjs`).
- [ ] **Step 3: Implement.** Mark CSS fragments and API paths `// i18n-exempt: <reason>` as the sweep requires.
- [ ] **Step 4: Run the whole JS suite** and see it pass, `locales.test.mjs` included.
- [ ] **Step 5: Commit** `feat(control): the rail shows the connection and greys what has none (#1215)`.

### Task 7: Docs, gate, browser check of the core part

**Files:**
- Modify: `docs/architecture/control-panel.md` (section "Reachability": the two levels, the interval lives in the plugin, unknown, the ~10 s DDS lease, the new rpc and messages), `docs/release-notes/upcoming.md` (highlight under #1215; Operate's take now answered — note for WebSocket clients: wait for `taken`).
- [ ] **Step 1:** Write the docs.
- [ ] **Step 2:** Gate from a clean clone (`C:\Projekte\_tmp\gate-1213`): Release build with no warnings beyond SourceLink on a local remote; `Kuestenlogik.Bowire.Tests`, `Map.Tests`, `IntegrationTests` (Docker up) and `node --test` all green.
- [ ] **Step 3:** Browser check against the twin with today's plugin (no capability): status reads *Reachability unknown*, Take enabled, take answered (*Taking control…* → *In control*), release. Then with a local pack of core and the plugin branch from Task 8 in a scratch clone: twin off → Take disabled ✗; twin started → enabled (interval set) or after Check again; twin killed in control → warning after the lease; a Camera-bound element greyed when the Camera endpoint is absent.
- [ ] **Step 4:** Commit docs; push after the gate; #1215 stays open (plugin part pending).

### Task 8 (after core 2.17 is published): onboardapi implements the capability

Tracked in the plugin repo as its own ticket (milestone `v0.1 — See a domain, send to it, record and replay`, Release 0.1); planned in detail there once 2.17 is on nuget.org.

- Bump `Kuestenlogik.Bowire` to 2.17.0 in `Directory.Packages.props`, update lock files.
- `OnboardApiReachability` (one long-lived `ddkit_actors_Session` per domain, from `SessionFactory.instance().getSession(domain)`): target reachable when `findClients("M_<If>")` (for Bowire `Service` endpoints) or `findServices("M_<If>")` (for Bowire `Client` endpoints) finds an actor for any configured endpoint; each service available when its endpoint's counterpart is found. Discovery is wrapped behind an internal interface so tests use a fake.
- Setting `Connections:N:ReachabilityIntervalMs`, absent/0 = one look per request; with it the watch yields on change only. Sample `appsettings.twin.json` sets it; `docs/protocol.md` documents it and the ~10 s lease.
- Runtime not loaded / connection unknown → target unreachable with that reason.
- Tests: fake discovery (found, not found, partly found, changes over an interval with a fake `TimeProvider`), TwinTests case against the real twin. Browser check on published packages; then close Bowire#1215.
