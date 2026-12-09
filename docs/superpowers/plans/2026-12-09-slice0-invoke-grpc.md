# Slice 0: `bowire.invoke.v1`, the gRPC capsule around invoke and channels

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** every invoke, stream and channel in Bowire runs through the gRPC service `bowire.invoke.v1.Invoke`. Its HTTP forms (transcoded unary, transcoded line-delimited-JSON stream, WebSocket channel) replace the REST routes `/api/invoke*` and `/api/channel/*` in one cut. MCP and the CLI go through the same core pipeline.

**Architecture:** the steps the REST handlers do inline move into a transport-neutral core class, `BowireInvocationPipeline`. The gRPC service, its WebSocket hull, MCP and the CLI call that class. Nothing calls `IBowireProtocol.InvokeAsync`, `InvokeStreamAsync` or `OpenChannelAsync` for a user-initiated call except the pipeline. The service lives in the core package (`Kuestenlogik.Bowire`), because the workbench cannot work without it.

**Tech Stack:** .NET 10, Grpc.AspNetCore 2.85.0, Microsoft.AspNetCore.Grpc.JsonTranscoding 10.0.15, Google.Api.CommonProtos 2.17.0, Grpc.StatusProto 2.85.0 (new), xUnit v3 on MTP, the workbench's vanilla JS with `node --test`, Playwright e2e.

**Spec:** `docs/superpowers/specs/2026-12-09-onboardapi-control-and-bridge-design.md`, slice 0.

## Global Constraints

- English everywhere. No partner or vendor names. No AI attribution in commits.
- Work on `main`. Commit identity as configured. Push only after a clean-checkout build plus the affected suites plus a browser check. `git status --ignored` must be clean.
- No legacy compatibility: the old routes are deleted, not aliased. CHANGELOG gets a "Breaking" entry, and dependent products (SDK repos, Akka plugin, Terracle, Bootcamp) are updated in the same push window.
- Every rpc has an HTTP form. `RpcHttpFormRuleTests` enforces it. The bidi rpc `Channel` is listed as an exception whose reason names its WebSocket form.
- Async waits are handshakes, never sleeps. Tests stay parallel.
- Fix warnings, don't suppress them. The NuGet audit must stay green. Grpc.StatusProto goes into `Directory.Packages.props` and the lock files are updated.
- Before rebuilding, stop any Tool instance on port 5180 (silent stale DLL). Probes run under the en-US locale.

## Review Focus

1. **Embedded host without `UseWebSockets`:** the channel route must still work. `AddBowire` registers an `IStartupFilter` that adds the WebSockets middleware, and a plain `WebApplication` host without its own `UseWebSockets` gets a working channel. Test in Task 4.
2. **Auth gate and workspace scope on the gRPC endpoints:** group endpoint filters do not run for gRPC endpoints. An authenticated host must refuse an unauthenticated `POST /api/v1/invoke`, and `?workspaceId=` must reach plugin settings. Tests in Task 3.
3. **Mid-stream failure on the transcoded stream:** a plugin that throws after two frames yields two frame lines and then one error line (`{"code":…,"message":…}`), and the JS reader surfaces it as a stream error, not as a silent end. Tests in Task 3 (C#) and Task 5 (JS).
4. **Browser tab closes mid-channel:** closing the WebSocket disposes the plugin channel. No entry is leaked; the old `ChannelStore` leak is gone because the store is gone. Test in Task 4.
5. **Target policy on every path:** a refused `serverUrl` is refused identically by invoke, stream, prepare, channel, MCP and CLI, with reason `TARGET_NOT_ALLOWED`. Today `/api/channel/{id}/send` never checked it, and MCP used a different allowlist. Test in Task 2.

---

## The contract

`src/Kuestenlogik.Bowire/Protos/bowire/invoke/v1/invoke.proto` (exact; field comments in the file follow the style of `manual_entry.proto`):

```proto
syntax = "proto3";
package bowire.invoke.v1;
option csharp_namespace = "Kuestenlogik.Bowire.Invoke.V1";
import "google/api/annotations.proto";
import "google/protobuf/struct.proto";

service Invoke {
  rpc Invoke(InvokeRequest) returns (InvokeResponse) {
    option (google.api.http) = { post: "/api/v1/invoke" body: "*" };
  }
  rpc PrepareInvoke(InvokeRequest) returns (PreparedRequest) {
    option (google.api.http) = { post: "/api/v1/invoke:prepare" body: "*" };
  }
  rpc InvokeStream(InvokeRequest) returns (stream InvokeStreamEvent) {
    option (google.api.http) = { post: "/api/v1/invoke:stream" body: "*" };
  }
  // Bidirectional. HTTP form: WebSocket at /api/v1/channel (see RpcHttpFormRuleTests).
  rpc Channel(stream ChannelClientMessage) returns (stream ChannelServerMessage);
}

message InvokeRequest {
  string server_url = 1;            // empty: the host's own URL (embedded)
  string protocol = 2;              // may be overridden by a 'hint@url' prefix
  string service = 3;
  string method = 4;
  repeated string messages = 5;     // JSON per message
  map<string, string> metadata = 6;
  TranscodedMethod transcoded_method = 7;
  bytes body_binary = 8;
  string body_binary_content_type = 9;
  string body_binary_name = 10;
}
message TranscodedMethod { string http_method = 1; string http_path = 2; repeated TranscodedField fields = 3; }
message TranscodedField { string name = 1; string type = 2; string source = 3; }

message InvokeResponse {
  string response = 1;
  int64 duration_ms = 2;
  string status = 3;                // the upstream's status; the rpc itself succeeded
  map<string, string> metadata = 4;
  string trace_id = 5;
  bytes response_binary = 6;
  string discriminator = 7;
  repeated Interpretation interpretations = 8;
}
message Interpretation { string kind = 1; string path = 2; google.protobuf.Value payload = 3; }

message PreparedRequest { string http_method = 1; string url = 2; map<string, string> headers = 3; string body = 4; }

message InvokeStreamEvent {
  oneof event {
    string trace_id = 1;            // first event, once
    InvokeFrame frame = 2;
  }
}
message InvokeFrame {
  int32 index = 1;
  string data = 2;
  int64 timestamp_ms = 3;
  bytes response_binary = 4;
  string discriminator = 5;
  repeated Interpretation interpretations = 6;
  StreamError error = 7;
  string trace_id = 8;
}
message StreamError { string kind = 1; string message = 2; string code = 3; }

message ChannelClientMessage {
  oneof message {
    ChannelOpen open = 1;           // must be first, exactly once
    string send = 2;                // one JSON message
    bool close = 3;                 // half-close: no more sends
  }
}
message ChannelOpen { InvokeRequest call = 1; string method_type = 2; }
message ChannelServerMessage {
  oneof message {
    ChannelOpened opened = 1;
    InvokeFrame frame = 2;
    ChannelSent sent = 3;
    ChannelDone done = 4;
  }
}
message ChannelOpened { bool client_streaming = 1; bool server_streaming = 2; string sub_protocol = 3; }
message ChannelSent { int32 sequence = 1; }
message ChannelDone { int32 sent_count = 1; int64 duration_ms = 2; }
```

**Errors** are gRPC statuses with a `google.rpc.ErrorInfo` detail (domain `bowire.dev`), so the transcoded JSON carries `details[0].reason`:

| Reason | gRPC code | Replaces |
|---|---|---|
| `INVALID_INPUT` | InvalidArgument | `urn:bowire:invalid-input` |
| `TARGET_NOT_ALLOWED` | PermissionDenied | `urn:bowire:target-not-allowed` (message = `Remedy(url)`) |
| `NO_PLUGIN` | FailedPrecondition | `urn:bowire:invoke:no-plugin` (metadata `loadedProtocols`) |
| `REST_PLUGIN_REQUIRED` | Unimplemented | `urn:bowire:invoke:rest-plugin-required` |
| `NO_PREVIEW` | Unimplemented | `urn:bowire:invoke:no-preview` |
| `CHANNEL_UNSUPPORTED` | Unimplemented | `urn:bowire:channel:unsupported` |
| `UPSTREAM_ERROR` | Unavailable | `urn:bowire:invoke:upstream-error` (metadata `protocol, service, method, serverUrl, exceptionType`) |
| `CANCELED` | Cancelled | `urn:bowire:canceled` |

On the WebSocket, a non-OK status closes the socket with code `4000 + grpcCode` and the message as reason, truncated to 123 UTF-8 bytes (Terracle's `StreamHull` convention).

---

### Task 1: The transport-neutral invocation pipeline

**Files:**
- Create: `src/Kuestenlogik.Bowire/Invocation/BowireInvocation.cs` (request record)
- Create: `src/Kuestenlogik.Bowire/Invocation/BowireInvocationPipeline.cs`
- Create: `src/Kuestenlogik.Bowire/Invocation/BowireInvocationException.cs`
- Modify: `src/Kuestenlogik.Bowire/Tracing/BowireTraceRecorder.cs` (overloads on `IServiceProvider`; the `HttpContext` ones delegate, then go in Task 6)
- Modify: `src/Kuestenlogik.Bowire/Net/BowireProxyNotice.cs` (`Report(IBowireProtocol, string?, IServiceProvider?)`)
- Move: `ResolveLiveInterpretations` from `Endpoints/BowireInvokeEndpoints.cs:746` into the pipeline (internal)
- Test: `tests/Kuestenlogik.Bowire.Tests/Invocation/BowireInvocationPipelineTests.cs`

**Interfaces (produces):**
```csharp
namespace Kuestenlogik.Bowire.Invocation;
public sealed record BowireInvocation(string ServerUrl, string? Protocol, string Service, string Method,
    IReadOnlyList<string> Messages, IReadOnlyDictionary<string, string>? Metadata)
{
    public TranscodedMethodInfo? TranscodedMethod { get; init; }   // moved from BowireInvokeEndpoints, made public
    public byte[]? BodyBinary { get; init; }
    public string? BodyBinaryContentType { get; init; }
    public string? BodyBinaryName { get; init; }
    public string? MethodType { get; init; }                       // channels only
}
public enum BowireInvocationFailure { InvalidInput, TargetNotAllowed, NoPlugin, RestPluginRequired, NoPreview, ChannelUnsupported, UpstreamError, Canceled }
public sealed class BowireInvocationException(BowireInvocationFailure failure, string message,
    IReadOnlyDictionary<string, string>? details = null, Exception? inner = null) : Exception(message, inner)
{ public BowireInvocationFailure Failure { get; } public IReadOnlyDictionary<string, string> Details { get; } }
public sealed record BowireInvocationResult(InvokeResult Result, string? TraceId, IReadOnlyList<RecordedInterpretation>? Interpretations, string Discriminator);
public sealed record BowireInvocationFrame(int Index, string Data, long TimestampMs, byte[]? Binary,
    string Discriminator, IReadOnlyList<RecordedInterpretation>? Interpretations, StreamError? Error, string? TraceId);
public sealed class BowireInvocationPipeline(IServiceProvider services, BowireOptions options, BowireTargetPolicy policy)
{
    public Task<BowireInvocationResult> InvokeAsync(BowireInvocation call, CancellationToken ct);
    public Task<BowirePreparedRequest> PrepareAsync(BowireInvocation call, CancellationToken ct);
    public IAsyncEnumerable<BowireInvocationFrame> StreamAsync(BowireInvocation call, Action<string?> onTraceId, CancellationToken ct);
    public Task<(IBowireChannel Channel, IBowireProtocol Protocol, string Service, string Method)> OpenChannelAsync(BowireInvocation call, CancellationToken ct);
    public BowireInvocationFrame ObserveChannelFrame(IBowireProtocol protocol, string service, string method, int index, string data, long timestampMs);
}
```

**Step order inside the pipeline** (one private method each, in this order, the same for all four entry points unless noted). Line references are to today's `BowireInvokeEndpoints.cs` and `BowireChannelEndpoints.cs`:
1. Target policy: `policy.Allows(url)`, else `TargetNotAllowed` with `policy.Remedy(url)`.
2. URL hint: `BowireServerUrl.Parse` and `BowireUrlHints.Resolve`; the hint overrides `Protocol` and may add transport metadata. Prepare now honours the hint too (today it discards it, :360).
3. `ApplyQueryAuthHints`.
4. Binary body into the `X-Bowire-Body-Binary*` metadata keys (:107-120). Not for channels.
5. Trace stamp. Invoke and stream only, as today.
6. Transcoded branch: invoke only, when `TranscodedMethod` is set (:134-191).
7. Protocol pick: none named → `grpc`, else `DefaultProtocol()`; a named protocol that is absent → `NoPlugin` with `loadedProtocols` (#751). One private method replaces the three inline copies.
8. `ResolveMethodName`, then `BowireProxyNotice.Report`, now on every path including the wire-bytes stream branch.
9. Dispatch, then `FrameProbingMiddleware.Observe`, live interpretations and the trace call/frame.
10. Exceptions: `OperationCanceledException` → `Canceled`; any other exception from the plugin → `UpstreamError` with the five metadata keys.
11. Telemetry: `BowireTelemetry.InvokeCount` / `InvokeDuration` with the existing tags, now on all four paths.

- [ ] **Step 1: Write the failing tests** in `BowireInvocationPipelineTests.cs`, using the fake registry the endpoint tests use today (`StaticEndpointStateCollection`, `SetRegistry`):
  - `Invoke_RefusedTarget_ThrowsTargetNotAllowed`: an enforced policy and `http://blocked.example` give `Failure == TargetNotAllowed`.
  - `Invoke_NoProtocolNamed_PicksGrpc`: a fake `grpc` plugin and a fake `rest` plugin; the call reaches `grpc`.
  - `Invoke_UnknownProtocol_ThrowsNoPlugin_WithLoadedProtocols`: `Details["loadedProtocols"]` contains `grpc`.
  - `Invoke_UrlHint_OverridesProtocol`: `grpcweb@http://x` gives the `grpc` plugin plus the transport metadata entry.
  - `Invoke_BinaryBody_ReachesPluginAsMetadata`: bytes `[1,2,3]` arrive as `X-Bowire-Body-Binary` = `AQID`.
  - `Invoke_PluginThrows_ThrowsUpstreamError_WithFiveDetails`.
  - `Stream_ReportsTraceIdFirst_ThenFrames_InOrder`: `onTraceId` fires before the first frame, and indexes are 0, 1, 2.
  - `Stream_PluginThrowsAfterTwoFrames_YieldsTwoThenThrowsUpstreamError`.
  - `Prepare_HonoursUrlHint`.
  - `OpenChannel_RefusedTarget_ThrowsTargetNotAllowed`.
  - `OpenChannel_PluginReturnsNull_ThrowsChannelUnsupported`.
- [ ] **Step 2: Run them and see them fail.**
  `dotnet test --project tests/Kuestenlogik.Bowire.Tests -- --filter-class "*BowireInvocationPipelineTests"` (MTP: no VSTest flags). Expected: compile failure, the types do not exist yet.
- [ ] **Step 3: Implement the pipeline**, moving logic out of the endpoint files rather than copying it. The old endpoints call the pipeline until Task 6 deletes them, so there is one implementation at every commit.
- [ ] **Step 4: Run the new tests plus the existing endpoint tests** (`BowireInvokeEndpointsTests`, `BowireInvokeStreamTests`, `BowireChannelEndpointsTests`, `BowireTargetLockEndpointTests`). Expected: all pass.
- [ ] **Step 5: Commit:** `refactor(invoke): one transport-neutral pipeline behind invoke, stream, prepare and channels`

### Task 2: MCP and CLI go through the pipeline

**Files:**
- Modify: `src/Kuestenlogik.Bowire.Mcp/BowireMcpTools.cs` (`bowire.invoke` :335/:385 and `bowire.subscribe` :425/:455)
- Modify: `src/Kuestenlogik.Bowire.Tool/CliHandler.cs` (`InvokeViaRegistryAsync` :505/:600, `StreamViaProtocolAsync` :662/:671)
- Modify: `src/Kuestenlogik.Bowire/Scripting/BowireScriptSender.cs:30`
- Test: `tests/Kuestenlogik.Bowire.Mcp.Tests/McpInvokeThroughPipelineTests.cs`, and a CLI case in the existing CLI handler tests

**Interfaces:** consumes `BowireInvocationPipeline` from Task 1. MCP keeps its own allowlist (`IsUrlAllowed`) as an extra gate *before* the pipeline, and keeps running workspace scripts. The pipeline's `BowireTargetPolicy` applies in addition. The protocol pick becomes the pipeline's (#751, `grpc` first), which replaces MCP's `ResolveProtocol` fallback.

Out of scope, with a comment at each call site: benchmarking, flows replay, the test runners, monitoring probes and the security scanner call plugins directly for machine-driven runs. A follow-up ticket moves them.

- [ ] **Step 1: Failing tests:**
  - `McpInvoke_RefusedByTargetPolicy_ReturnsToolErrorWithTargetNotAllowed`
  - `McpInvoke_NoProtocol_PicksGrpc`
  - `Cli_Invoke_RefusedTarget_ExitsNonZeroAndNamesRemedy`
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Route `bowire.invoke`, `bowire.subscribe`, the CLI invoke and stream paths, and `BowireScriptSender` through the pipeline.** Map `BowireInvocationException` to the tool's existing error shape, and to a non-zero exit for the CLI.
- [ ] **Step 4: Run** `dotnet test --project tests/Kuestenlogik.Bowire.Mcp.Tests`, then the CLI tests. Expected: pass.
- [ ] **Step 5: Commit:** `refactor(mcp,cli): invoke and subscribe through the invocation pipeline`

### Task 3: The gRPC service with transcoded unary and stream

**Files:**
- Create: `src/Kuestenlogik.Bowire/Protos/bowire/invoke/v1/invoke.proto` (the contract above)
- Create: `src/Kuestenlogik.Bowire/Invocation/InvokeGrpcService.cs` (`Invoke`, `PrepareInvoke`, `InvokeStream`; `Channel` comes in Task 4)
- Create: `src/Kuestenlogik.Bowire/Invocation/InvokeStatus.cs` (`BowireInvocationException` → `RpcException` with `ErrorInfo`, via `Grpc.StatusProto`)
- Create: `src/Kuestenlogik.Bowire/Invocation/BowireGrpcScopeInterceptor.cs`
- Modify: `src/Kuestenlogik.Bowire/Kuestenlogik.Bowire.csproj` (packages Grpc.AspNetCore, Microsoft.AspNetCore.Grpc.JsonTranscoding, Google.Api.CommonProtos, Grpc.StatusProto; `IncludeGoogleApiCommonProtos`; the `Protobuf` item), `Directory.Packages.props`, lock files
- Modify: `src/Kuestenlogik.Bowire/BowireServiceCollectionExtensions.cs` (`AddGrpc().AddJsonTranscoding()`, `AddServiceOptions<InvokeGrpcService>(o => o.Interceptors.Add<BowireGrpcScopeInterceptor>())`)
- Modify: `src/Kuestenlogik.Bowire/BowireApiEndpoints.cs` (`bowireGroup.MapGrpcService<InvokeGrpcService>()`)
- Test: `tests/Kuestenlogik.Bowire.IntegrationTests/InvokeServiceTests.cs`, host set up like `ManualEntryServiceTests.cs:27-43`

**Interfaces:**
- `BowireGrpcScopeInterceptor : Grpc.Core.Interceptors.Interceptor` overrides the unary, server-streaming and duplex handlers. Each override applies `BowireResponseHeaders.ApplyBaseline` and opens `BowirePluginSettingsScope.Enter(WorkspaceScopeQuery.From(httpContext))` around the continuation. It is registered **only** for Bowire's own services, so an embedded host's gRPC services are untouched.
- An empty `server_url` falls back to `BowireEndpointHelpers.ResolveServerUrl(options, httpContext.Request)`.
- `BowireTargetPolicy.For(options, httpContext.Request)` is built per call and passed into the pipeline.

- [ ] **Step 1: Failing tests** (HTTP against the transcoded routes, `HttpClient` on a loopback Kestrel host):
  - `PostInvoke_ReturnsCamelCaseResponse`: the body has `response`, `durationMs`, `status`, `traceId`.
  - `PostInvoke_UnknownProtocol_Returns_FailedPrecondition_WithReasonNoPlugin`: HTTP 400, and `details[0].reason == "NO_PLUGIN"`.
  - `PostInvoke_RefusedTarget_Returns403_TargetNotAllowed`.
  - `PostInvokeStream_WritesTraceIdLineThenFrameLines`: line 1 is `{"traceId":…}`, lines 2–4 are `{"frame":{"index":0…}}` … index 2.
  - `PostInvokeStream_PluginThrowsAfterTwoFrames_EndsWithErrorLine` (Review Focus 3).
  - `PostPrepare_ReturnsPreparedRequest`.
  - `Invoke_OnAuthGatedHost_WithoutCredentials_Returns401` (Review Focus 2).
  - `Invoke_WithWorkspaceId_PluginSeesWorkspaceSetting` (Review Focus 2).
  - `Invoke_ResponseCarriesBaselineSecurityHeaders`: `X-Content-Type-Options: nosniff`.
  - `RpcHttpFormRuleTests` passes, with the `Channel` exception entry added in Task 4. Until then the rpc is absent from the proto, so it is added in Task 4 with the exception in the same commit.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement the proto, the service, status mapping, the interceptor and the registration.**
- [ ] **Step 4: Run** `dotnet test --project tests/Kuestenlogik.Bowire.IntegrationTests -- --filter-class "*InvokeServiceTests"` and the rule test. Expected: pass.
- [ ] **Step 5: Commit:** `feat(invoke): bowire.invoke.v1 with transcoded invoke, prepare and stream`

### Task 4: The `Channel` rpc and its WebSocket form

**Files:**
- Modify: `invoke.proto` (add `Channel`), `InvokeGrpcService.cs` (`Channel` override)
- Create: `src/Kuestenlogik.Bowire/Invocation/ChannelSocket.cs` (`GET /api/v1/channel`, WebSocket upgrade, inside `bowireGroup`)
- Create: `src/Kuestenlogik.Bowire/Invocation/BowireWebSocketsStartupFilter.cs` (`IStartupFilter` that adds `UseWebSockets()` once; registered in `AddBowire`)
- Modify: `tests/Kuestenlogik.Bowire.Tests/Grpc/RpcHttpFormRuleTests.cs`: `s_exceptions["bowire.invoke.v1.Invoke/Channel"] = "WebSocket form at {basePath}/api/v1/channel (ChannelSocket)"`
- Test: `tests/Kuestenlogik.Bowire.IntegrationTests/ChannelSocketTests.cs`, using `System.Net.WebSockets.ClientWebSocket` against the loopback host

**Interfaces:**
- One handler, `ChannelRpc.RunAsync(IAsyncEnumerable<ChannelClientMessage> input, Func<ChannelServerMessage, Task> write, BowireInvocationPipeline pipeline, CancellationToken ct)`, is used by both the gRPC override and `ChannelSocket`.
- The first message must be `open`, otherwise the call fails with `INVALID_INPUT`. Each `send` answers `sent{sequence}`. `close` half-closes the plugin side. Plugin responses go through `pipeline.ObserveChannelFrame` as `frame`. When the plugin's response stream ends, the handler sends `done` and completes OK.
- The channel is disposed in `finally`. Cancellation (socket closed) disposes it too. There is no store and no ids.
- WebSocket frames are text, one proto-JSON message each (`JsonFormatter` / `JsonParser` with the transcoder's settings). Close codes: `1000` on OK, otherwise `4000 + code`.
- The upgrade happens only after `OpenChannelAsync` succeeded. A refusal before the upgrade is answered as HTTP with the transcoder's error JSON (as Terracle's hull does).

- [ ] **Step 1: Failing tests:**
  - `Channel_OpenSendClose_EchoesAndEndsWithDone`: with the fake duplex echo plugin, the sequence is opened → sent(1) → frame(index 0) → done(sentCount 1).
  - `Channel_FirstMessageNotOpen_ClosesWith4003`: InvalidArgument = 3.
  - `Channel_RefusedTarget_AnsweredAsHttp403BeforeUpgrade`.
  - `Channel_ClientDisconnects_DisposesPluginChannel` (Review Focus 4): the fake channel's `DisposeAsync` completes. The test awaits a `TaskCompletionSource` that the fake sets, never a sleep.
  - `Channel_WorksOnHostWithoutOwnUseWebSockets` (Review Focus 1): a plain `WebApplication` with only `AddBowire` + `MapBowire`.
  - `RpcHttpFormRuleTests` passes with the exception entry.
- [ ] **Step 2: Run them and see them fail.**
- [ ] **Step 3: Implement `ChannelRpc`, the gRPC override, `ChannelSocket` and the startup filter.**
- [ ] **Step 4: Run** `ChannelSocketTests` and `RpcHttpFormRuleTests`. Expected: pass.
- [ ] **Step 5: Commit:** `feat(invoke): Channel rpc with its WebSocket form`

### Task 5: Workbench client module

**Files:**
- Create: `src/Kuestenlogik.Bowire/wwwroot/js/invoke-client.js` (fragment, bundled like the others)
- Test: `tests/Kuestenlogik.Bowire.Tests/wwwroot-js/invoke-client.test.mjs`

**Interfaces (produces):**
```js
bowireInvoke(call, { serverUrl, workspaceQuery, signal }) → Promise<InvokeResponse>       // throws BowireCallError
bowireInvokeStream(call, { onTraceId, onFrame, signal }) → Promise<void>                   // resolves on clean end, rejects BowireCallError
bowirePrepareInvoke(call, opts) → Promise<PreparedRequest>
bowireOpenChannel(call, methodType, { onOpened, onFrame, onSent, onDone, onError }) → { send(json), close(), abort() }
class BowireCallError extends Error { code /* gRPC code */, reason /* ErrorInfo reason */, details /* metadata */, httpStatus }
```
- `call` uses the proto JSON field names (`serverUrl`, `protocol`, `service`, `method`, `messages`, `metadata`, `transcodedMethod`, `bodyBinary` as base64).
- The stream reader is a `fetch` + `ReadableStream` line splitter. A line with `code`/`message` (the transcoder's error object) rejects with `BowireCallError`.
- The channel URL is `ws(s)://` + `location.host` + basePath + `/api/v1/channel` + workspace query. A close code ≥ 4000 → `onError(new BowireCallError(code - 4000, reason))`.

- [ ] **Step 1: Failing tests** (`node --test`, with a fake `fetch` and a fake `WebSocket`):
  - `invoke parses camelCase response`
  - `invoke maps error JSON to BowireCallError with reason`
  - `stream delivers traceId then frames across chunk boundaries` (a line split over two chunks)
  - `stream rejects on trailing error line` (Review Focus 3)
  - `stream abort via signal resolves without error`
  - `channel close code 4003 reports InvalidArgument`
- [ ] **Step 2: Run** `node --test tests/Kuestenlogik.Bowire.Tests/wwwroot-js/invoke-client.test.mjs`. Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run it again.** Expected: PASS. Then run the whole JS suite (the gate runs it).
- [ ] **Step 5: Commit:** `feat(workbench): invoke client for bowire.invoke.v1`

### Task 6: Cut over and delete the REST routes

**Files:**
- Modify every call site the recon listed, so each uses `invoke-client.js`:
  - `api.js:869, :1171`, `collections.js:1508`, `manual-entry.js:314`, `mcp-apps.js:83`, `mcp-tasks.js:74`, `prologue.js:7554, :5177`, `render-main.js:779, :6251`, `request-builder.js:2535`, `request-builder-protocols.js:214, :400, :572, :626, :1619, :1672`, `script-sandbox.js:111`, `service-compare.js:169`, `mcp-app-harness/harness.js:43`, `freeform-calls.js:39, :134-193`, `protocols.js:432-767`, `code-export.js:178`, `helpers.js:2246` (error detection now by `BowireCallError`)
  - other packages: `Benchmarking/wwwroot/js/benchmarks.js:428, :547` and the exported k6 script text `:3268, :3450, :3494`; `Flows/wwwroot/js/flows.js:823`; `Recordings/wwwroot/js/recording.js:839`
- Delete: `Endpoints/BowireInvokeEndpoints.cs`, `Endpoints/BowireChannelEndpoints.cs`, `ChannelStore.cs`, their `Map…` calls in `BowireApiEndpoints.cs:164-165`, the `HttpContext` overloads in `BowireTraceRecorder`
- Modify: `src/Kuestenlogik.Bowire.Tool/McpAppTestHost.cs:54` (map the gRPC service instead)
- Tests: rewrite or delete `BowireInvokeEndpointsTests`, `BowireInvokeStreamTests`, `BowireChannelEndpointsTests`, `ChannelStoreTests`, `ChannelMethodTypeTests` (the method-type case moves to `ChannelSocketTests`), `BowireTargetLockEndpointTests`, the integration tests `EndpointCoverageTests`, `BowireInvokeDispatchTests`, `BowireEndpointTests`, `SoapByHandInvokeTests`, `TraceAcrossProtocolsTests`, `AsyncApiHostInvokeTests`, the JS tests `freeform-calls`, `mcp-apps`, `collection-run-item`, `code-export-targets`, `collection-run-scripts`, `freeform-invoke`, the e2e specs `descriptor-set-upload:145`, `script-sandbox:60/122/179`, `soap-invoke:98/123`, `workspace-reaches-plugins:33/111`, and `scripts/ci/smoke-samples.mjs:150, :174`

- [ ] **Step 1: Add the guard test** `tests/Kuestenlogik.Bowire.Tests/NoLegacyInvokeRoutesTests.cs`. It scans every `*.js` under `src/**/wwwroot/js` and every `*.cs` under `src`, and fails on the literal `/api/invoke` or `/api/channel/` (outside comments that name the CHANGELOG). Run it and see it fail.
- [ ] **Step 2: Migrate the call sites file by file**, running `node --test` after each package.
- [ ] **Step 3: Delete the endpoints and the store, then rewrite the listed tests against the new routes.**
- [ ] **Step 4: Full local gate:**
  - `dotnet build` (solution, zero warnings)
  - `dotnet test` for `Kuestenlogik.Bowire.Tests`, `IntegrationTests`, `Mcp.Tests` and the Tool/CLI tests
  - `node --test` (the whole wwwroot-js suite)
  - e2e: `npx playwright test` for the four specs above plus `streaming-layout`, `mcp-tasks`, `panes`, `tab-state`
  - Expected: all green, and the guard test passes.
- [ ] **Step 5: Browser check.** Start the Tool (with nothing else on 5180) and check in the workbench: a unary gRPC call, a server stream, a duplex channel (WebSocket echo sample), a SOAP by-hand call, a REST transcoded call, and copy-as-code (prepare). Record what ran.
- [ ] **Step 6: Commit:** `feat(invoke)!: workbench on bowire.invoke.v1; /api/invoke and /api/channel removed`

### Task 7: Docs, CHANGELOG and dependent products

**Files (Bowire):**
- `CHANGELOG.md`: a "Breaking" entry listing old route → new route, the new error shape (`details[0].reason`) and camelCase fields.
- The docs pages the recon listed: `architecture/index.md:53-96` (this also fixes the wrong `/api/channels/...` paths), `embedding/options.md`, `setup/standalone.md`, `features/streaming.md`, `tracing.md`, `scripts.md:71` (also correct the claim that the server records and redacts; the workbench does), `flows.md`, `compose.md`, `freeform-requests.md`, `performance.md`, `recording.md`, `export-import.md`, `protocols/grpc.md`, `protocols/mcp.md`, `architecture/rail-pipelines.md`, `frame-semantics-framework.md:475`.
- The design spec: slice 0 says "server-streamed invoke (with its SSE form)". Correct it: transcoding carries server streaming as line-delimited JSON, so no SSE form is needed (there are no numbered, resumable events).

**Dependent repos** (one commit each, pushed after Bowire, each with its own gate):
- `Bowire.Sdk.Go/e2e/main.go`, `Bowire.Sdk.Node/e2e/host.ts`, `Bowire.Sdk.Python/scripts/e2e.py`, `Bowire.Sdk.Rust/scripts/e2e.sh`: new routes; the channel goes over WebSocket.
- `Bowire.Protocol.Akka`: `actor-tree.js:72, :248`, `Akka.Cluster/wwwroot/cluster-members.js:62, :135`, via the workbench's `bowireInvoke` / `bowireInvokeStream` globals.
- `Terracle`: `tests/Terracle.Hosting.Node.Tests/Rights/BowireRightsTests.cs:23-24`, `docs/architecture/endpoint-inventory.md:110-125`, `docs/architecture/rights-snapshot.md:876-891`.
- `Bowire.Bootcamp/capstones/administrator/solution/RUNBOOK.md:175`.

- [ ] **Step 1: Update the docs and CHANGELOG.** Build the docs site if the repo has a docs build; expected: no broken links.
- [ ] **Step 2: Push Bowire** after the clean-checkout gate from Task 6.
- [ ] **Step 3: Update each dependent repo and run its e2e or tests against the new Bowire build.** Push each.
- [ ] **Step 4: Tickets:**
  - Open the slice 0 ticket in Bowire (if not already open) and close it with a short "what shipped" comment.
  - Open the follow-up "machine-driven runners call plugins directly" ticket (Task 2's out-of-scope list).
  - Update onboardapi plugin tickets #2/#3 with the runtime findings from the spec.
- [ ] **Step 5: Commit messages:** `docs(invoke): routes and errors of bowire.invoke.v1`, and per repo `chore: follow Bowire's bowire.invoke.v1 routes`.
