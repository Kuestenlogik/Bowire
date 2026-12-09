# onboardapi slice 1: plugin base, observe mode, send by hand — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A Bowire user points the onboardapi plugin at their own onboardapi .NET runtime and a domain, sees the onboardapi interfaces as services, sends messages by hand from the typed form (the twin's drone flies, its camera zooms) and watches incoming messages as streams.

**Architecture:** A new plugin repo `Kuestenlogik/Bowire.Protocol.OnboardApi` (empty today). The plugin loads the user's runtime (`onboardapidotnet`, a NuGet package) into its own `AssemblyLoadContext`. It reads the runtime's generated public types by the pattern the official .NET documentation shows (`M_<If>_Service` / `M_<If>_Client` with `create(int domainId, string name, callbacks)`, `send().<Message>(…)`, callbacks as overrides of `M_<If>_IService` / `M_<If>_IClient`). It turns them into Bowire services and methods. Sends and streams reach the plugin through `bowire.invoke.v1` (slice 0), so REST, MCP and the CLI get them with the same rights, audit and errors.

**Tech Stack:** .NET 10 (SDK pin `10.0.402`), Kuestenlogik.Bowire ≥ 2.14 (contract package), xunit v3 on MTP, System.Reflection.Emit for callback subclasses, System.Text.Json.

**Spec:** `docs/superpowers/specs/2026-12-09-onboardapi-control-and-bridge-design.md` (slice 1). Tickets: Bowire.Protocol.OnboardApi #2, #3, #4.

## What the documentation settles, and what it does not

Source: the official documentation, 9.9.0, pages `wrappers/dotnet`, `concepts`, `configuration`, `interfaces`.

- Namespace `onboardapidotnet`. Per interface `M_<If>`:
  - `M_<If>_Service.create(int domainId, string name, M_<If>_IService callbacks)`
  - `M_<If>_Client.create(int domainId, string name, M_<If>_IClient callbacks)`
  - `send()` returns the outgoing messages as methods with typed parameters, for example `client.send().CmdSetDeviceMode(mode)` and `service.send().ReportDeviceStatus(status, false)`.
  - Incoming messages are `override` methods of `M_<If>_IClient` / `M_<If>_IService`, for example `public override void ReportDeviceStatus(M_Device_DeviceStatusType Status, bool IsRemoved)`.
- Direction by prefix:
  - Client → service: `Cmd`, `Config`, `Notify`, `Request`.
  - Service → client: `Report`, `Event`, `Response`, `Stream`.
  - `Stream` is best-effort. Everything else is guaranteed.
  - Late join applies to `Report` and `Config`.
- Network setup goes through `CYCLONEDDS_URI` (a CycloneDDS XML file). Logging goes through `DDKIT_CFG`.

**Not documented:**
- a discovery API (which services and clients are live);
- partitions;
- dynamic, untyped messages;
- the threading of callbacks;
- disposal and shutdown;
- the 9.9 → 9.10 differences.

Slice 1 decides as follows (Rulings R1–R4, to be recorded in the ledger):

- **R1 — Catalogue, not live discovery.**
  - The services are the interfaces the runtime defines. Which ones the user works with, and in which role and under which instance name, comes from configuration.
  - Listing the live services and listening clients (#3) waits for a documented discovery API. The plugin's README says so, and #3 gets a comment.
  - Cost if wrong: the sidebar shows configured interfaces whether or not anyone is on the domain.
- **R2 — Role per interface.** Bowire is a **client** of an interface to send `Cmd/Config/Notify/Request` and to receive `Report/Event/Response/Stream`. It is a **service** for the opposite directions.
  - The role comes from configuration, one role per configured endpoint. An interface may be configured twice, once per role.
  - The twin's drone needs Bowire as the `HidJoystick` *service*, because `ReportAxis` is a report. Zoom needs Bowire as a `Camera` *client*.
- **R3 — Public types and members only.** The plugin reads public types and members through `System.Reflection` and subclasses the documented callback classes. It never reads IL, native libraries, resources or non-public members (EULA). A test holds the rule (Task 4).
- **R4 — One endpoint per configured entry, created on first use, disposed with the plugin.**
  - It is disposed through `IDisposable` / `IAsyncDisposable` when the runtime type implements one. Otherwise the plugin drops the reference.
  - Task 9 records what the twin shows.

## Global Constraints

- Everything in the repo is English. Prose says "onboardapi", never the vendor. Upstream links and licence attribution stay.
- The runtime is never shipped, vendored, downloaded by the build or committed (EULA-RME-SDK-1.0). Tests use a **fake runtime** written in this repo from the documented pattern. Nothing in it is copied from the real package.
- Domain ids, instance names, the runtime path and roles come from configuration. The twin's domain 2 appears only in docs and samples.
- Sending is off unless `AllowSend` is true for the connection. Every send is logged (event id 4100, connection, interface, message, and payload size, never the payload).
- Async waits are handshakes (TaskCompletionSource, channels), never sleeps. Tests stay parallel.
- Warnings are errors. Lock files are on. `global.json` is `10.0.402` with `latestFeature`.
- Work on `main`, push after a clean-checkout build. Commit as thomas.stegemann@kuestenlogik.com, without AI attribution.

## Review Focus

1. **The runtime is missing or wrong** (no path, a path to a non-onboardapi package, the wrong architecture's natives). The plugin loads, `DiscoverAsync` returns no services, and a status message names the setting and what is missing. No exception reaches the host.
2. **A send while `AllowSend` is off, or a message that is not sendable in the configured role.** The call is refused with a reason that names the setting or the role, and the runtime is never called.
3. **JSON that does not fit the message's parameter types.** The refusal names the field. With slice 0 this is an `ArgumentException` or `JsonException`, so a channel answers `sendRejected` and stays open.
4. **Callbacks arrive on runtime threads while a stream subscriber goes away.** There is no deadlock and no unobserved exception. The next subscriber still gets messages.
5. **Two connections to different domains in one Bowire.** Each endpoint uses its own domain id, and a send to connection A never goes out on B.

---

## File structure (new repo `C:\Projekte\Kuestenlogik\Bowire.Protocol.OnboardApi`)

```
global.json, Directory.Build.props, Directory.Packages.props, nuget.config, .editorconfig,
Bowire.Protocol.OnboardApi.slnx, LICENSE (Apache-2.0), README.md, docs/protocol.md,
.github/workflows/ci.yml                      — copied/adapted from Bowire.Protocol.TacticalApi
src/Kuestenlogik.Bowire.Protocol.OnboardApi/
  BowireOnboardApiProtocol.cs                  — IBowireProtocol + IBowireSecurityChecks; thin
  Configuration/OnboardApiOptions.cs           — options model + binding
  Runtime/OnboardApiRuntimeLoader.cs           — package/folder → AssemblyLoadContext, natives
  Runtime/OnboardApiCatalogue.cs               — public types → interfaces, messages, fields
  Runtime/OnboardApiMessageCodec.cs            — JSON ⇄ typed parameters
  Runtime/OnboardApiCallbackFactory.cs         — emitted subclass of M_<If>_IClient/IService
  Runtime/OnboardApiEndpoint.cs                — one created client/service, fan-out of callbacks
  Runtime/OnboardApiEndpoints.cs               — endpoints by (connection, interface, role)
  OnboardApiSecurityChecks.cs                  — send allowed on an untrusted network
tests/Kuestenlogik.Bowire.Protocol.OnboardApi.FakeRuntime/   — assembly "onboardapidotnet", netstandard2.1
tests/Kuestenlogik.Bowire.Protocol.OnboardApi.Tests/
tests/Kuestenlogik.Bowire.Protocol.OnboardApi.TwinTests/      — opt-in, skipped with reason
```

---

### Task 1: Repo skeleton and the plugin without a runtime

**Files:** the repo files above (from TacticalApi: Directory.*.props, global.json, nuget.config, .editorconfig, ci.yml without the upstream-proto workflows), `BowireOnboardApiProtocol.cs`, `Configuration/OnboardApiOptions.cs`, tests project.

**Interfaces — Produces:**
- `public sealed class BowireOnboardApiProtocol : IBowireProtocol, IBowireSecurityChecks, IAsyncDisposable`, with `Id => "onboardapi"` and `Name => "onboardapi"`.
- `internal sealed record OnboardApiOptions(string? RuntimePath, IReadOnlyList<OnboardApiConnection> Connections)`.
- `internal sealed record OnboardApiConnection(string Name, int DomainId, bool AllowSend, bool TrustedNetwork, IReadOnlyList<OnboardApiEndpointConfig> Endpoints)`.
- `internal sealed record OnboardApiEndpointConfig(string Interface, string InstanceName, OnboardApiRole Role)`, with `enum OnboardApiRole { Client, Service }`.
- `internal static OnboardApiOptions OnboardApiOptions.Bind(IConfiguration section)` reads section `Bowire:Plugins:OnboardApi`.
- Server URL of a connection: `onboardapi://<connection name>`. `DiscoverAsync` for another scheme returns `[]`.

- [ ] **Step 1: Failing tests** in `OptionsAndNoRuntimeTests.cs`:
  - `Bind_ReadsConnectionsEndpointsAndRoles`: in-memory config with one connection (`Name "twin"`, `DomainId 2`, `AllowSend true`, endpoints `HidJoystick/Bowire/Service` and `Camera/Bowire/Client`) → the record equals the expected one.
  - `Discover_WithoutARuntimePath_ReturnsNoServicesAndSaysWhatIsMissing`: plugin initialised with config that has no `RuntimePath` → `DiscoverAsync("onboardapi://twin", …)` is empty, and `plugin.Status` contains `"Bowire:Plugins:OnboardApi:RuntimePath"`.
  - `Discover_ForAnotherScheme_ReturnsNothing`.
- [ ] **Step 2:** Run `dotnet test --project tests/Kuestenlogik.Bowire.Protocol.OnboardApi.Tests`. Expected: FAIL (types missing).
- [ ] **Step 3: Implement.**
  - `Initialize` resolves `IConfiguration` from the provider; the standalone tool registers it.
  - `Status` is a `string?` property, shown in the plugin's settings description.
  - The other `IBowireProtocol` members return empty or refuse until later tasks fill them.
- [ ] **Step 4:** Run the tests. Expected: PASS. Run `dotnet build` with 0 warnings.
- [ ] **Step 5:** Commit `feat: plugin skeleton, configuration, runtime-missing state (#2)`.

### Task 2: Fake runtime from the documented pattern

**Files:** `tests/…FakeRuntime/` (assembly name `onboardapidotnet`, `netstandard2.1`, namespace `onboardapidotnet`).

**Interfaces — Produces** (only the documented shape, invented content). Two interfaces:
- `M_FakeStick`:
  - The service sends `ReportAxis(M_FakeStick_AxisType Axis)`, with `AxisType { int KeyAxisIndex; double Value; }`.
  - The service receives `CmdCalibrate(M_FakeStick_CalibrationType C)`.
- `M_FakeCamera`:
  - The client sends `ConfigZoomLevel(M_FakeCamera_ZoomLevelType Level)`.
  - The client receives `ReportZoomLevel(M_FakeCamera_ZoomLevelType Level, bool IsRemoved)`.
- Each interface has `_Service`/`_Client` with `public static … create(int domainId, string name, … callbacks)`, `public … send()`, and abstract `_IService`/`_IClient` classes with `public virtual void <Message>(…)`.
- An in-process **loopback bus** (static, keyed by domain id + instance name) delivers a send to the opposite role's callbacks on a **thread-pool thread**, as a real runtime would deliver on its own threads. Tests see the wire through it.
- The build lays the output out as a package folder: `lib/netstandard2.1/onboardapidotnet.dll`. A target in the tests project copies that folder to `$(OutDir)fake-runtime/`.

- [ ] **Step 1: Failing test** `FakeRuntimeTests.Loopback_DeliversAServiceReportToAClientCallback`. It uses the fake directly (project reference), with a TaskCompletionSource-based handshake. Expected FAIL.
- [ ] **Step 2:** Implement the fake. **Step 3:** PASS. **Step 4:** Commit `test: fake onboardapi runtime from the documented .NET pattern`.

### Task 3: Runtime loader

**Files:** `Runtime/OnboardApiRuntimeLoader.cs`, test `RuntimeLoaderTests.cs`.

**Interfaces — Produces:**
- `internal sealed class OnboardApiRuntime : IDisposable`, with `Assembly Assembly` and `string Version`.
- `internal static OnboardApiRuntime? OnboardApiRuntimeLoader.TryLoad(string path, out string? problem)`.
  - `path` is a `.nupkg` (extracted once to `%LOCALAPPDATA%/Bowire/onboardapi/<sha256>/`) or an extracted folder.
  - It loads `lib/netstandard2.1/onboardapidotnet.dll` into a collectible-false `AssemblyLoadContext` named `onboardapi`.
  - Natives come from `runtimes/<RuntimeInformation.RuntimeIdentifier family>/native/` via `ResolvingUnmanagedDll`.
  - `problem` names what is missing: the path, the lib, the natives for this RID.

- [ ] **Step 1: Failing tests:**
  - `TryLoad_TheFakeFolder_LoadsTheAssembly`;
  - `TryLoad_AZipNupkgOfTheFake_ExtractsAndLoads`: the test zips the fake folder to `x.nupkg` in a temp dir;
  - `TryLoad_AFolderWithoutTheLib_ExplainsWhatIsMissing`;
  - `TryLoad_TwiceTheSamePath_LoadsOnce`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat: load the user's onboardapi runtime from a package or folder (#2)`.

### Task 4: Catalogue: interfaces, messages, fields

**Files:** `Runtime/OnboardApiCatalogue.cs`, `CatalogueTests.cs`.

**Interfaces — Produces:**
- `internal sealed record OnboardApiInterface(string Name, IReadOnlyList<OnboardApiMessage> Messages)`.
- `internal sealed record OnboardApiMessage(string Name, OnboardApiDirection Direction, IReadOnlyList<ParameterInfo> Parameters, bool BestEffort)`, with `enum OnboardApiDirection { ToService, ToClient }`, both decided by the prefix table above.
- `internal static IReadOnlyList<OnboardApiInterface> OnboardApiCatalogue.Read(Assembly runtime)`.
  - It matches types `M_<If>_Service`, `_Client`, `_IService` and `_IClient` by name.
  - Messages are the public methods of `send()`'s return type plus the public virtual methods of the callback classes.
  - Fields are the parameters, with nested public settable properties of their types.
- `internal static List<BowireServiceInfo> OnboardApiCatalogue.ToServices(IReadOnlyList<OnboardApiInterface>, OnboardApiConnection)` maps each configured endpoint's interface to one service.
  - The service is named `<If>`, plus ` (service)` when the same interface is configured in both roles.
  - What the role sends becomes a Unary method with an input form from the parameters.
  - What the role receives becomes a ServerStreaming method named like the message, with an empty input.

- [ ] **Step 1: Failing tests** against the fake runtime:
  - `Read_FindsBothInterfacesAndTheirMessagesWithDirections`;
  - `ToServices_StickAsService_OffersReportAxisAsUnaryAndCmdCalibrateAsStream`;
  - `ToServices_CameraAsClient_OffersConfigZoomLevelAsUnaryAndReportZoomLevelAsStream`;
  - `ReportAxis_FormHasKeyAxisIndexAndValue`;
  - `Read_TouchesOnlyPublicMembers` (R3). It uses a fake type with a private method named like a message, and the catalogue must not list it. A source test also fails on `BindingFlags.NonPublic` and `GetMethodBody` anywhere in `src/`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat: onboardapi interfaces as services, messages as methods (#3)`.

### Task 5: JSON ⇄ typed messages

**Files:** `Runtime/OnboardApiMessageCodec.cs`, `CodecTests.cs`.

**Interfaces — Produces:**
- `internal static object?[] OnboardApiMessageCodec.ToArguments(OnboardApiMessage message, string json)`.
  - The JSON object's properties are the message's parameter names. A parameter of a generated type is deserialized from its object.
  - Errors are an `ArgumentException` whose message names the parameter or field path.
- `internal static string OnboardApiMessageCodec.ToJson(OnboardApiMessage message, object?[] arguments)` produces the same shape.

- [ ] **Step 1: Failing tests:**
  - `ToArguments_ReportAxis_BuildsTheAxisType`;
  - `ToArguments_AStringWhereANumberBelongs_NamesTheField` (message contains `Axis.Value`);
  - `ToArguments_AnUnknownProperty_IsRefusedByName`;
  - `RoundTrip_ReportZoomLevel_KeepsIsRemoved`.
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS. **Step 5:** Commit `feat: JSON to and from onboardapi messages (#4)`.

### Task 6: Endpoints and callback subclasses

**Files:** `Runtime/OnboardApiCallbackFactory.cs`, `Runtime/OnboardApiEndpoint.cs`, `Runtime/OnboardApiEndpoints.cs`, `EndpointTests.cs`.

**Interfaces — Produces:**
- `internal static object OnboardApiCallbackFactory.Create(Type callbackBase, Action<string, object?[]> onMessage)` emits (Reflection.Emit, one cached type per base) a subclass that overrides every public virtual message method and calls `onMessage(name, args)`.
- `internal sealed class OnboardApiEndpoint : IAsyncDisposable`:
  - `Task SendAsync(string message, object?[] args)` invokes `send().<message>(args)`;
  - `IAsyncEnumerable<string> Subscribe(string message, CancellationToken ct)` fans out through one bounded `Channel<string>` per subscriber (capacity 256, `DropOldest`, plus a dropped counter in the frame metadata);
  - `DisposeAsync` follows R4.
- `internal sealed class OnboardApiEndpoints : IAsyncDisposable`, with `OnboardApiEndpoint Get(OnboardApiConnection c, OnboardApiEndpointConfig e)` (lazy, thread-safe, keyed by connection name + interface + role).

- [ ] **Step 1: Failing tests** (fake runtime, handshakes only):
  - `Subscribe_ReceivesWhatTheOtherRoleSends`: a stick service endpoint sends `ReportAxis`, and a stick client endpoint's subscriber gets the JSON;
  - `Subscribe_TwoSubscribers_BothReceive`;
  - `Subscribe_ASubscriberThatLeaves_DoesNotStopTheOthers`;
  - `Callbacks_OnRuntimeThreads_WhileSubscribersComeAndGo_NoUnobservedException` (Review Focus 4: 1000 sends, subscribers added and cancelled concurrently, `TaskScheduler.UnobservedTaskException` stays silent);
  - `TwoConnections_DifferentDomains_StaySeparate` (Review Focus 5).
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS. **Step 5:** Commit `feat: onboardapi endpoints with callback fan-out (#4)`.

### Task 7: Invoke, streams and the send guard in the plugin

**Files:** `BowireOnboardApiProtocol.cs`, `ProtocolTests.cs`.

**Interfaces — Consumes:** Tasks 3–6.

**Produces:**
- `DiscoverAsync("onboardapi://<conn>")` maps to `ToServices`.
- `InvokeAsync` sends a ToService/ToClient message as its role allows. It returns `InvokeResult("{}", ms, "OK", {})` once the runtime call returns.
- `InvokeStreamAsync` subscribes.
- `OpenChannelAsync` gives a channel whose `SendAsync` sends repeatedly on one endpoint, ready for the control panel of slice 2.
- Refusals throw `InvalidOperationException`, which surfaces as UPSTREAM_ERROR, or `ArgumentException` for INVALID_INPUT:
  - `AllowSend` off: "Sending is off for connection 'twin'. Set Bowire:Plugins:OnboardApi:Connections:<n>:AllowSend to true to allow it.";
  - not sendable in the role: "'ReportAxis' is sent by a HidJoystick service; configure HidJoystick with Role Service to send it.".
- Every send logs event 4100 (`OnboardApiSent`) with connection, interface, message and byte count.

- [ ] **Step 1: Failing tests:**
  - `Invoke_ReportAxisAsStickService_ReachesAClient`;
  - `Invoke_WithAllowSendOff_IsRefusedAndNothingIsSent` (Review Focus 2);
  - `Invoke_AMessageTheRoleCannotSend_NamesTheRole`;
  - `Invoke_BadJson_IsAnArgumentExceptionNamingTheField` (Review Focus 3);
  - `InvokeStream_ReportZoomLevel_StreamsWhatTheServiceReports`;
  - `Channel_SendsTwice_BothArrive`;
  - `Send_IsLoggedWithoutThePayload` (a fake `ILogger` records event 4100, and the logged state has no JSON);
  - `Discover_RuntimeMissingOrBroken_NoExceptionReachesTheCaller` (Review Focus 1).
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat: send onboardapi messages by hand, guarded and logged; incoming messages as streams (#4)`.

### Task 8: Security check

**Files:** `OnboardApiSecurityChecks.cs`, `SecurityCheckTests.cs`.

**Produces:**
- `RunSecurityChecksAsync` answers for an `onboardapi://` target, or none.
- Check `ONBOARDAPI-SEND-UNTRUSTED`, titled "Sending to onboardapi devices on an untrusted network", OWASP API8 (security misconfiguration):
  - Vulnerable, severity `critical`, when a connection has `AllowSend` and not `TrustedNetwork`. The detail names the connection and domain, and states that DDS carries no authentication here, so anyone on the segment can send.
  - Remediation: keep `AllowSend` off, or mark the connection `TrustedNetwork` only on an isolated segment.
  - Safe otherwise.

- [ ] **Step 1: Failing tests:** `SendOnUntrusted_IsCritical`, `SendOff_IsSafe`, `SendOnTrusted_IsSafe`, `OtherTarget_AnswersNothing`. **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS.
- [ ] **Step 5:** Commit `feat: security check for sending on an untrusted network (#4)`.

### Task 9: Against the twin, docs, tickets

**Files:** `tests/…TwinTests/TwinFlightTests.cs`, `README.md` (with a "Licensing — please read" section like TacticalApi's: bring your own runtime, EULA, never shipped), `docs/protocol.md` (configuration, roles, the twin example with domain 2, what discovery does not do yet), `samples/appsettings.twin.json`.

The twin tests are opt-in. Env `BOWIRE_ONBOARDAPI_RUNTIME` (path) and `BOWIRE_ONBOARDAPI_TWIN=1` must both be set. Otherwise `Assert.Skip("…")` states which is missing, and the test is never green without having run.

- [ ] **Step 1: Write the twin tests.** Handshakes only:
  - `Stick_ReportAxis_MovesTheDrone`: send axis 0 = 0.5, then await `CoordinateFrame → ReportPositions` changing, with a deadline from config and no sleeps;
  - `Camera_ConfigZoomLevel_IsReported`;
  - `MultiMount_NotifyAxisRotations_StreamsWhenTheGimbalAxisMoves`.
  If any of these messages turns out to sit in another interface, role or direction than the documentation's prefix table suggests, record it in `docs/protocol.md` and in the ledger as a ruling, and adjust the test.
- [ ] **Step 2: Run on the owner's Windows machine** with the runtime 9.10.0 and the twin (9.9.0). This answers three open points, which go into `docs/protocol.md` and the ledger:
  - (a) Does 9.10 talk to the 9.9 twin?
  - (b) Does the twin hold the last axis value, or fall back to zero, when no reports come? The spec needs this for slice 2's dead man.
  - (c) How do endpoints shut down (R4)?
- [ ] **Step 3: Browser check.**
  - Run the standalone tool with `--plugin-dir` pointing at the built plugin and with `appsettings.twin.json`.
  - Fly the drone from the `HidJoystick (service) → ReportAxis` form.
  - Zoom from `Camera → ConfigZoomLevel`.
  - Watch a ReportPositions stream.
  - Take a screenshot.
- [ ] **Step 4:** Commit `docs: licensing, configuration and the twin; opt-in twin tests (#2, #4, #6)`.
- [ ] **Step 5: Tickets.**
  - Close #2 and #4 with "what shipped" comments.
  - Comment #3 with R1: the catalogue shipped, live listing awaits a documented discovery API. Keep #3 open for that.
  - Comment #6 that the twin tests exist and are opt-in.

---

## Gate before push

Run, in order:
1. A clean-checkout build of the plugin repo (`C:\Projekte\_tmp\onboardapi-slice1`), 0 warnings.
2. `dotnet test` for the unit tests.
3. The twin tests on the owner's machine (or stated as not run).
4. The browser check from Task 9.

Bowire itself does not change in this slice. If a contract gap turns up (for example, the plugin needs the workspace's `IConfiguration` and does not get it), it becomes its own small Bowire commit with a test, and is listed in the report.
