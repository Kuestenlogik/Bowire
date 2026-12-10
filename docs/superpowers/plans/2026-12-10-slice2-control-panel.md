# Slice 2: control panel with an on-screen stick — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Bowire user opens the control panel, picks the onboardapi plugin's "drone" preset and flies the digital twin's drone with an on-screen stick. Letting go stops the drone, and so do a frozen tab, a lost connection and a Bowire shutdown.

**Architecture:**
- A new core module `Kuestenlogik.Bowire.Control` (like `Kuestenlogik.Bowire.Compose`) holds the gRPC service `bowire.control.v1.Control`, the binding store, the drive sessions and the rail.
- The browser never sends to the target itself. It opens one **drive** session, a bidirectional stream with a WebSocket form, and streams input values plus a heartbeat. The server fills the request templates and sends through the same invocation pipeline as any workbench channel, with the same rights, audit and errors. The dead man lives there.
- Plugins ship presets through a new contract interface in `Kuestenlogik.Bowire`. The onboardapi plugin implements it from configuration.

**Tech Stack:** .NET 10 (SDK `10.0.402`), Grpc.AspNetCore with JSON transcoding, xunit v3 on MTP, `Microsoft.Extensions.TimeProvider.Testing` (new test dependency), vanilla JS workbench, `node --test`.

**Spec:** `docs/superpowers/specs/2026-12-09-onboardapi-control-and-bridge-design.md`, "Core: control panel" and slice 2. Tickets: Bowire #1185 (core), Bowire.Protocol.OnboardApi #14 (presets). Release: Bowire 2.15 is cut right after Task 7 (owner, 2026-12-10).

## Rulings this plan makes (ledger them as R1–R6)

- **R1 — The drive runs server-side.** The spec has the panel open one channel per bound method. Instead, the panel opens one `Drive` session, and the server opens those channels through `BowireInvocationPipeline`. That is the same capsule call with the same rights, audit and errors, and it is the only place a watchdog can reach a frozen or closed tab. *Cost if wrong:* one more rpc than the spec names.
- **R2 — Split of work.** The client does dead zone, scaling and rate limiting (the spec's JS tests). The server does clamping, template filling and neutral values.
- **R3 — `dead_man` per binding.** Spring-back axes (stick, gimbal rates) are neutralised. An absolute control such as the zoom slider is not, so a lost tab does not reset the zoom. *Cost if wrong:* a binding marked wrongly keeps its last value; presets set the flag, and the user can change it.
- **R4 — After the dead man has fired, the session ignores input until the client sends `arm` again.** A tab that comes back from the background does not resume flying on its own.
- **R5 — One drive per target.** A target is server URL plus service plus method plus the value of the template's key field (here `KeyAxisIndex`). While one session drives a target, a second session that binds the same target is refused with `FAILED_PRECONDITION`, reason `CONTROL_TARGET_BUSY`. Two tabs never fight over one axis.
- **R6 — Presets are configuration.** The onboardapi plugin reads them from `Bowire:Plugins:OnboardApi:ControlPresets`. `samples/appsettings.twin.json` carries drone, gimbal and zoom. Nothing is fixed in code.

## Global Constraints

- English in both repos. German UI strings are idiomatic translations, not literal ones. No vendor names in prose.
- **gRPC is the capsule.**
  - Every unary rpc carries `google.api.http`.
  - `Drive` is bidirectional. Its HTTP form is the WebSocket at `{base}/api/v1/control/drive`, listed in `RpcHttpFormRuleTests.s_exceptions`.
  - `ListPresets` pages with AIP-158 `page_size` / `page_token`. The token is a stable cursor `(plugin id, preset id)`, never an offset.
- Configured defaults, never fixed in code: `Bowire:Control:DeadManMs` (default 250), `Bowire:Control:SendIntervalMs` (default 50), `Bowire:Control:HeartbeatMs` (default 80, must be below `DeadManMs`).
- Neutral values are sent on release, panel close, missed heartbeat, stream loss and host shutdown (`IHostApplicationLifetime.ApplicationStopping`).
- Sending stays behind the plugin's own guard. onboardapi refuses without `AllowSend`, and every send is audited (EventId 4100).
- Waits are handshakes. Time-based behaviour is tested with `FakeTimeProvider`, never with delays. Tests stay parallel.
- Warnings are errors. Work on `main`. Commit as thomas.stegemann@kuestenlogik.com with no AI attribution. Before every push: build a clean checkout, run the affected suites and the JS suite, and do a browser check for UI work.
- The plugin builds against the released `Kuestenlogik.Bowire` package. Task 8 is developed against a locally packed `2.15.0-dev` (local folder feed, not committed). Bowire 2.15 is cut right after Task 7; Task 8 is pushed once 2.15 is on nuget.org.

## Review Focus

1. **A tab sent to the background.** Timers are throttled, so heartbeats arrive late. Expected: the dead man fires, and the drone does not move again until the user arms the panel again (R4). The test is in Task 3.
2. **A second tab on the same axes.** Expected: refused with `CONTROL_TARGET_BUSY`, and the first session keeps driving (R5). The test is in Task 4.
3. **The plugin refuses mid-flight** (for example `AllowSend` is off, or a value does not fit the form). Expected: the panel shows the refusal on that binding, the other bindings keep working, and the session stays open. The test is in Task 3.
4. **A bad binding:**
   - a value path that is not in the template,
   - `min >= max`,
   - an input that is `NaN`.

   Expected: refused at `Open` with `INVALID_ARGUMENT`, naming the binding, and never a crash while flying. The test is in Task 3.
5. **Host shutdown while flying.** Expected: neutral is sent on every dead-man binding before the channels close. The test is in Task 4.

---

### Task 1: Contract — presets, bindings, semantic kinds, proto

**Files:**
- Create: `src/Kuestenlogik.Bowire/Control/IBowireControlPresets.cs`, `src/Kuestenlogik.Bowire/Control/BowireControlPreset.cs`
- Modify: `src/Kuestenlogik.Bowire/Semantics/BuiltInSemanticTags.cs` (add `control.axis`, `control.button`), `src/Kuestenlogik.Bowire/wwwroot/js/widgets/semantics-menu.js:39-54` (the same two kinds)
- Create: `src/Kuestenlogik.Bowire.Control/Kuestenlogik.Bowire.Control.csproj`, `src/Kuestenlogik.Bowire.Control/Protos/bowire/control/v1/control.proto`. Add the project to `Kuestenlogik.Bowire.slnx`, `Bundle.Workbench` and the Tool.
- Test: `tests/Kuestenlogik.Bowire.Tests/Control/ControlContractTests.cs`, `tests/Kuestenlogik.Bowire.Tests/Grpc/RpcHttpFormRuleTests.cs` (one exception entry)

**Interfaces — produces:**
- `public interface IBowireControlPresets { IReadOnlyList<BowireControlPreset> GetControlPresets(); }`. A protocol plugin implements it next to `IBowireProtocol`.
- `public sealed record BowireControlPreset(string Id, string DisplayName, IReadOnlyList<BowireControlBinding> Bindings);`
- `public sealed record BowireControlBinding(string Id, string Input, string Service, string Method, string Template, string ValuePath, double Min, double Max, double Neutral, bool DeadMan, string? TargetKeyPath);`
  - `Input` is one of `stick.x`, `stick.y`, `axis.1`..`axis.4`, `slider.1`..`slider.4`, `button.1`..`button.4`.
  - `Template` is a JSON object as text.
  - `ValuePath` is a dotted path into it, for example `Axis.Value`.
  - `TargetKeyPath` names the template field that tells targets apart (R5), for example `Axis.KeyAxisIndex`.
- `control.proto`, package `bowire.control.v1`, service `Control`:
  - `ListPresets(ListPresetsRequest{page_size, page_token}) → ListPresetsResponse{presets, next_page_token}` with `GET /api/v1/control/presets`. A preset carries `plugin_id` besides the record fields.
  - `GetBindings(GetBindingsRequest{workspace_id, storage_root}) → BindingDocument{bindings, preset_id, revision}` with `GET /api/v1/control/bindings`.
  - `SaveBindings(SaveBindingsRequest{workspace_id, storage_root, document, expected_revision}) → BindingDocument` with `PUT /api/v1/control/bindings`, body `document`.
  - `Drive(stream DriveClientMessage) returns (stream DriveServerMessage)`.
    - Client messages are a oneof: `open{server_url, bindings}`, `input{binding_id, value}`, `heartbeat{}`, `arm{}`, `release{}`, `close{}`.
    - Server messages are a oneof: `opened{dead_man_ms, heartbeat_ms, send_interval_ms}`, `sent{binding_id, sequence}`, `rejected{binding_id, code, reason, message}`, `neutralised{cause}` with cause one of `release`, `dead_man`, `close`, `stream_lost`, `shutdown`, then `done{}`.

- [ ] **Step 1: Write the failing tests.**
  - `BuiltInSemanticTags_KnowControlAxisAndButton`
  - `ControlProto_EveryUnaryRpcIsTranscoded` (the existing `Every_Bowire_Rpc_Has_An_Http_Form` picks the new package up as soon as the module's DLL is in the test output)
  - `BowireControlBinding_RoundTripsThroughJson`
- [ ] **Step 2: Run them.** `dotnet test --project tests/Kuestenlogik.Bowire.Tests -- --filter-class "*ControlContractTests" --filter-class "*RpcHttpFormRuleTests"`. Expected: FAIL, because the types and the proto are missing.
- [ ] **Step 3: Implement** the records, the interface, the two kinds and the proto. Add `["bowire.control.v1.Control/Drive"] = "WebSocket form at {basePath}/api/v1/control/drive (DriveSocket)"` to `s_exceptions`.
- [ ] **Step 4: Run them.** Expected: PASS. The build has 0 warnings.
- [ ] **Step 5: Commit** `feat(control): contract for control presets and bindings, bowire.control.v1 proto (#1185)`.

### Task 2: Presets and binding document over gRPC and REST

**Files:**
- Create: `src/Kuestenlogik.Bowire.Control/ControlBindingStore.cs`, `src/Kuestenlogik.Bowire.Control/ControlRpc.cs`, `src/Kuestenlogik.Bowire.Control/BowireControlServiceContribution.cs`
- Test: `tests/Kuestenlogik.Bowire.IntegrationTests/Control/ControlRpcTests.cs`

**Interfaces:**
- Consumes the Task 1 types, `BowireUserContext.GetWorkspacePath(wsId, storageRoot, "control/bindings.json")` and the protocol registry.
- Produces `ControlBindingStore.Load(string? wsId, string? storageRoot) → (BindingDocument Doc, long Revision)` and `Save(…, long expectedRevision)`.
  - `Save` throws `BowireInvocationException(Refused)` with reason `REVISION_CONFLICT` on a stale revision.
  - `ListPresets` orders by `(plugin_id, id)`, ordinal. `page_token` encodes the last key.

- [ ] **Step 1: Write the failing tests**, through REST transcoding on `WebApplicationFactory`.
  - `GetPresets_ReturnsAFakePluginsPresets`
  - `GetPresets_PagesWithAStableCursor_AndAPresetAddedMeanwhileIsNotSeenTwice`
  - `SaveBindings_ThenGet_RoundTrips`
  - `SaveBindings_WithAStaleRevision_IsRefused`
  - `Bindings_AreStoredInTheTestsOwnRoot` (inside `TempUserRoot`)
- [ ] **Step 2: Run them.** Expected: FAIL with 404 / missing service.
- [ ] **Step 3: Implement** the store on the `PresetStore` pattern and the rpc class. Map it through `IBowireServiceContribution` / `IBowireEndpointContribution` (auto-scanned).
- [ ] **Step 4: Run them.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(control): presets from plugins and a binding document per workspace, over bowire.control.v1 (#1185)`.

### Task 3: Drive session — templates, neutral values, the dead man

**Files:**
- Create: `src/Kuestenlogik.Bowire.Control/DriveSession.cs`, `src/Kuestenlogik.Bowire.Control/ControlTemplate.cs`, `src/Kuestenlogik.Bowire.Control/ControlOptions.cs`
- Test: `tests/Kuestenlogik.Bowire.Tests/Control/DriveSessionTests.cs`, `tests/Kuestenlogik.Bowire.Tests/Control/ControlTemplateTests.cs`

**Interfaces:**
- `ControlOptions(int DeadManMs, int HeartbeatMs, int SendIntervalMs)`, bound from `Bowire:Control`. `HeartbeatMs >= DeadManMs` is rejected at start-up.
- `ControlTemplate.Fill(string template, string valuePath, double value) → string`. It throws `BowireInvocationException(InvalidInput)` naming the path when the path is not in the template.
- `DriveSession(IReadOnlyList<BowireControlBinding> bindings, string serverUrl, Func<string service, string method, CancellationToken, Task<IBowireChannel>> openChannel, ControlOptions options, TimeProvider time, Action<DriveServerMessage> emit)`
  - `Task OpenAsync(CancellationToken)` checks every binding first (the path exists, `Min < Max`, `Neutral` within range). Then it opens one channel per distinct (service, method).
  - `Task InputAsync(string bindingId, double value)` clamps to `[Min, Max]`, rejects `NaN` / `Infinity` as `rejected{INVALID_INPUT}`, ignores input while disarmed (R4), and sends.
  - `void Heartbeat()`, `void Arm()`.
  - `Task NeutraliseAsync(string cause)` sends `Neutral` on every `DeadMan` binding, at most once per cause, and disarms.
  - `ValueTask DisposeAsync()` runs `NeutraliseAsync("close")` if armed, then closes the channels.
- The watchdog is a `time.CreateTimer` re-armed by `Heartbeat()`. When it fires, it runs `NeutraliseAsync("dead_man")`.
- A send that the plugin refuses (`sendRejected`, or a typed `BowireInvocationException` from the channel) becomes `rejected{binding_id, …}`. The session stays open.

- [ ] **Step 1: Write the failing tests** with a recording fake `IBowireChannel` and `FakeTimeProvider`.
  - `Fill_PutsTheValueAtThePath_AndKeepsTheRest`, `Fill_APathNotInTheTemplate_IsInvalidInputNamingIt`
  - `Input_IsClampedToTheBindingsRange`, `Input_NaN_IsRejectedForThatBindingOnly`
  - `Open_ABindingWithMinNotBelowMax_IsInvalidInputNamingTheBinding`
  - `NoHeartbeatForDeadManMs_SendsNeutralOnEveryDeadManBinding_AndNotOnTheSlider` (advance the fake time by 251 ms)
  - `AfterTheDeadMan_InputIsIgnoredUntilArm` (Review Focus 1)
  - `Heartbeats_KeepTheSessionArmed` (advance 10 × 80 ms with heartbeats; nothing neutralised)
  - `APluginRefusal_IsReportedOnThatBinding_AndTheOthersStillSend` (Review Focus 3)
  - `Dispose_SendsNeutralBeforeClosingTheChannels` (assert the order on the fake)
- [ ] **Step 2: Run them.** `dotnet test --project tests/Kuestenlogik.Bowire.Tests -- --filter-class "*DriveSessionTests" --filter-class "*ControlTemplateTests"`. Expected: FAIL.
- [ ] **Step 3: Implement.** `ControlTemplate` works on `System.Text.Json.Nodes`. Session state is guarded by one lock, and sends to one channel are serialised.
- [ ] **Step 4: Run them.** Expected: PASS. Then run the whole `Kuestenlogik.Bowire.Tests` project.
- [ ] **Step 5: Commit** `feat(control): drive sessions fill templates and send neutral values on release, close and a missed heartbeat (#1185)`.

### Task 4: `Drive` rpc, WebSocket form, one drive per target, shutdown

**Files:**
- Create: `src/Kuestenlogik.Bowire.Control/DriveRpc.cs`, `src/Kuestenlogik.Bowire.Control/DriveSocket.cs` (pattern: `Invocation/ChannelSocket.cs`, same origin check), `src/Kuestenlogik.Bowire.Control/DriveSessions.cs`
- Test: `tests/Kuestenlogik.Bowire.IntegrationTests/Control/DriveSocketTests.cs`

**Interfaces:**
- `DriveSessions` is a singleton registry. `TryClaim(string targetKey, DriveSession owner) → bool`, `Release(owner)`.
- On `ApplicationStopping` it runs `NeutraliseAsync("shutdown")` on every live session, then lets the host stop. Each send is bounded by `ControlOptions.DeadManMs`.
- Channels are opened through `BowireInvocationPipeline` exactly as `ChannelRpc` does. A refusal at open is a typed failure, and the socket closes with `4000 + code`.
- A stream end, or a socket close or error, leads to `NeutraliseAsync("stream_lost")`, then `done`.

- [ ] **Step 1: Write the failing tests** against a fake protocol whose channel records what it receives.
  - `Drive_OverTheWebSocket_SendsTheFilledTemplate`
  - `Drive_ClientDisconnects_SendsNeutralThenClosesThePluginChannel`
  - `Drive_NoHeartbeat_SendsNeutral` (a test host with `FakeTimeProvider` registered)
  - `Drive_ASecondSessionOnTheSameTarget_IsRefusedAsBusy_AndTheFirstKeepsDriving` (Review Focus 2)
  - `Drive_HostShutdown_SendsNeutralOnEveryDeadManBinding` (Review Focus 5; `StopAsync` on the host)
  - `Drive_APluginThatRefusesSending_ClosesWithFailedPrecondition`
  - `Drive_FromAForeignOrigin_IsRefused`
- [ ] **Step 2: Run them.** `dotnet test --project tests/Kuestenlogik.Bowire.IntegrationTests -- --filter-class "*DriveSocketTests"`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run them.** Expected: PASS. Then run the `RpcHttpFormRuleTests` and `NoLegacyInvokeRoutesTests` classes.
- [ ] **Step 5: Commit** `feat(control): the Drive stream with its WebSocket form; one drive per target, neutral on loss and shutdown (#1185)`.

### Task 5: Client input math and the drive client

**Files:**
- Create: `src/Kuestenlogik.Bowire.Control/wwwroot/js/control-input.js`, `src/Kuestenlogik.Bowire.Control/wwwroot/js/control-client.js`
- Test: `tests/Kuestenlogik.Bowire.Tests/wwwroot-js/control-input.test.mjs`, `control-client.test.mjs` (loaded with `compileFragment`)

**Interfaces:**
- `bowireControlDeadZone(value, zone) → number`. It returns 0 inside `|value| <= zone` and rescales the rest to keep the full range.
- `bowireControlScale(value, min, max) → number` maps −1..1 onto the binding's range. A slider uses 0..1.
- `bowireControlLimiter(intervalMs, now) → { offer(value) → value|null, flush() → value|null }`. It lets a change through at most once per interval, and the last value always gets out on `flush`.
- `bowireOpenDrive(serverUrl, bindings, handlers) → { input(bindingId, value), arm(), release(), close() }`.
  - The heartbeat interval comes from `opened.heartbeat_ms`.
  - It closes itself on `visibilitychange` to hidden.
  - A dropped socket is reported through `handlers.onLost`.

- [ ] **Step 1: Write the failing tests.**
  - The dead-zone edges: 0.05 with zone 0.1 gives 0; 0.55 gives 0.5.
  - Scaling −1, 0 and 1 onto `[0, 7]`.
  - The limiter at 50 ms with an injected clock, so no timers.
  - The drive client against a fake WebSocket: it sends heartbeats at `heartbeat_ms`, `release` sends `release`, a hidden page sends `close`, and a lost socket reports `onLost`.
- [ ] **Step 2: Run them.** `node --test tests/Kuestenlogik.Bowire.Tests/wwwroot-js/control-*.test.mjs`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run them.** Expected: PASS. Then run the whole JS suite.
- [ ] **Step 5: Commit** `feat(control): dead zone, scaling, rate limit and the drive client in the workbench (#1185)`.

### Task 6: The control rail and panel

**Files:**
- Create: `src/Kuestenlogik.Bowire.Control/BowireControlRailContribution.cs` (pattern: `BowireComposeRailContribution`, id `control`), `src/Kuestenlogik.Bowire.Control/wwwroot/js/control-rail.js`, `control-panel.css`, i18n keys in the core's en and de string tables
- Test: `tests/Kuestenlogik.Bowire.Tests/wwwroot-js/control-rail.test.mjs`

**What the panel does:**
- It picks a connection (the workbench's current server URL by default) and a preset, or the workspace's saved bindings. The bindings are listed with an editable dead zone, scale, invert and dead-man flag, and are saved through `SaveBindings`.
- **Arm / Disarm:** nothing is sent while disarmed.
- **Stick:** a 2-axis pad that springs back to the centre on `pointerup`, `pointercancel` and `lostpointercapture`, and sends `release`.
- **Controls:** extra axes as spring sliders, absolute sliders, and buttons.
- **Per-binding status:** sent count and the last refusal.
- Keyboard: arrow keys move the stick in steps, and Space releases.

- [ ] **Step 1: Write the failing tests.**
  - The pad maps a pointer position to −1..1, and so does the inverted Y.
  - Release on `pointercancel` calls `drive.release()`.
  - Disarmed input calls nothing.
  - A binding edit is saved with the revision it was loaded with.
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement.** Mark CSS and JSONPath literals `i18n-exempt` where the sweep flags them.
- [ ] **Step 4: Run them.** Expected: PASS, with the whole JS suite and a clean build.
- [ ] **Step 5: Browser check** against a fake-protocol host. Open the rail, arm, drag, release, and watch the per-binding counters and the neutral line. Take a screenshot.
- [ ] **Step 6: Commit** `feat(control): the control rail: presets, bindings, an on-screen stick that springs back (#1185)`.

### Task 7: Docs and release notes (Bowire)

- [ ] `docs/architecture/control-panel.md`: sessions, the dead-man paths, R1–R6, the configuration keys and their defaults.
- [ ] `docs/release-notes/upcoming.md`: a highlight section.
- [ ] Run the full gate on a clean clone: build, `Kuestenlogik.Bowire.Tests`, `IntegrationTests` and the JS suite. Push, then close the core ticket with a comment.

### Task 8: onboardapi presets (plugin repo)

**Files:**
- Modify: `src/Kuestenlogik.Bowire.Protocol.OnboardApi/BowireOnboardApiProtocol.cs` (implement `IBowireControlPresets` and `IBowireSchemaHints`), `Configuration/OnboardApiOptions.cs` (bind `ControlPresets`), `samples/appsettings.twin.json`, `docs/protocol.md`
- Test: `tests/Kuestenlogik.Bowire.Protocol.OnboardApi.Tests/ControlPresetTests.cs`

**Values in the sample** (from the spec):
- "drone": `HidJoystick/ReportAxis` `{"Axis":{"KeyAxisIndex":N,"Value":0}}`, `ValuePath` `Axis.Value`, `TargetKeyPath` `Axis.KeyAxisIndex`, range −1..1, neutral 0, dead man on.
  - `stick.x` → axis 0, `stick.y` → 1, `axis.1` → 2, `axis.2` → 3.
- "gimbal": the same message for axes 4–6 on `axis.1`..`axis.3`.
- "zoom": `Camera/ConfigZoomLevel` `{"Level":{"Level":0}}` on `slider.1`, range 0..7, dead man off.
- Schema hints: `ReportAxis` `$.Axis.Value` and `ConfigZoomLevel` `$.Level.Level` are `control.axis`.

- [ ] **Step 1: Write the failing tests.**
  - `ControlPresets_AreReadFromConfiguration`
  - `ControlPresets_ABindingToAnUnknownServiceOrMethod_IsReportedAsAConfigurationProblem` (the existing `Problems` list, with the full key path)
  - `SchemaHints_MarkTheAxisValueAsControlAxis`
- [ ] **Step 2: Run them** against a locally packed `Kuestenlogik.Bowire 2.15.0-dev`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run them.** Expected: PASS.
- [ ] **Step 5: Twin check in the browser** with the sample presets:
  - arm, fly up, let go: the drone stops;
  - fly up, close the tab: the drone stops within the dead-man window;
  - fly up, stop Bowire: the drone stops;
  - the zoom slider zooms, and closing the tab keeps the zoom.
- [ ] **Step 6: Commit.** Push only after the Bowire release with Tasks 1–7 is on nuget.org. Then bump to it, refresh the lock files, gate on a clean clone, push, and close the plugin ticket.
