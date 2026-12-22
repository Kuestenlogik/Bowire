---
title: Build a protocol plugin
summary: 'Implement IBowireProtocol to teach Bowire a new wire protocol — discovery, unary invoke, server / client / duplex streaming, and an interactive channel for duplex traffic.'
---

# Build a protocol plugin

A **protocol plugin** is what Bowire calls a package that speaks a wire protocol — gRPC, REST, GraphQL, SignalR, MQTT, NATS, WebSocket, SSE, MCP, Pulsar, Socket.IO, SOAP, JSON-RPC, OData. Reach for this seam when you want Bowire to discover services + methods, send requests, and consume responses over a transport it doesn't already cover. Once registered, the protocol gets a tab in the Compose rail, its own discovery path, and its own slot in the recorder + mock host.

## The interface

`IBowireProtocol` lives in `src/Kuestenlogik.Bowire/IBowireProtocol.cs`. The public surface:

```csharp
public interface IBowireProtocol
{
    string Name { get; }
    string Id { get; }
    string IconSvg { get; }
    string Description => "";

    void Initialize(IServiceProvider? serviceProvider) { }
    IReadOnlyList<BowirePluginSetting> Settings => [];

    Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default);
    bool InvokeNeedsDiscovery => true;

    Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default);

    IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default);

    Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default);
}
```

What each member does:

- **`Name`** — display label shown on the protocol tab in the workbench.
- **`Id`** — short snake-lower identifier (e.g. `"grpc"`, `"rest"`, `"signalr"`). Used in URLs, recording manifests, and the `--disable-plugin` CLI flag.
- **`IconSvg`** — inline SVG used as the protocol tab glyph. Whatever you return is dropped into the DOM verbatim; keep it scoped to a 16×16 viewbox to match the built-ins.
- **`Description`** — optional one-line description shown next to the plugin in Settings → Plugins (≤ 100 characters).
- **`Initialize`** — called after registration, before any discovery / invoke call. The embedded-mode service provider rides through this so plugins can read `IConfiguration`, register their own services, and capture an `IHttpClientFactory` if needed. The default is a no-op so simple plugins can ignore it.
- **`Settings`** — schema for the per-plugin settings panel (toggles / inputs); empty by default.
- **`DiscoverAsync`** — given a server URL, return the catalogue of services + methods. The default implementation isn't optional: every protocol must produce something here, even if "discovery" just means "introspect a static config file" or "probe a well-known URL."
- **`InvokeNeedsDiscovery`** — whether `InvokeAsync` depends on `DiscoverAsync` having run for the server URL first. `bowire test` discovers only for a plugin that says `true` (the default), and then once per server URL for the run. Return `false` when your invoke needs no discovery or discovers on demand by itself, as REST does: the runner then sends no discovery traffic of its own ahead of a call.
- **`InvokeAsync`** — unary or client-streaming dispatch. `jsonMessages` carries the request envelope(s); the return value (`InvokeResult` in `Kuestenlogik.Bowire.Models`) lifts response status + body + headers.
- **`InvokeStreamAsync`** — server-streaming or duplex; returns an `IAsyncEnumerable<string>` of response payloads.
- **`OpenChannelAsync`** — returns an `IBowireChannel` for fully interactive duplex traffic (the workbench's "Open channel" affordance binds to this). Return `null` for protocols that don't support interactive channels.

For interactive channels the contract is on `IBowireChannel` in the same file:

```csharp
public interface IBowireChannel : IAsyncDisposable
{
    string Id { get; }
    bool IsClientStreaming { get; }
    bool IsServerStreaming { get; }
    int SentCount { get; }
    bool IsClosed { get; }
    long ElapsedMs { get; }
    string? NegotiatedSubProtocol => null;

    Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default);
    Task CloseAsync(CancellationToken ct = default);
    IAsyncEnumerable<string> ReadResponsesAsync(CancellationToken ct = default);
}
```

## Minimal working example

The REST plugin (`src/Kuestenlogik.Bowire.Protocol.Rest/BowireRestProtocol.cs`) is the most digestible in-repo template — it discovers via OpenAPI, dispatches over HTTP, and shows how `Initialize` plumbs the host's `IConfiguration` through:

```csharp
public sealed class BowireRestProtocol : IBowireProtocol, IInlineHttpInvoker, IDisposable
{
    private HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    // ... per-server schema cache + probe-path resolution cache ...
    private IServiceProvider? _serviceProvider;

    public string Name => "REST";
    public string Description =>
        "OpenAPI / Swagger — discover + invoke HTTP services described by an OpenAPI document.";
    public string Id => "rest";
    public string IconSvg => """<svg viewBox="0 0 24 24" ... </svg>""";

    public void Initialize(IServiceProvider? serviceProvider)
    {
        _serviceProvider = serviceProvider;
        var config = serviceProvider?.GetService<IConfiguration>();
        _http = BowireHttpClientFactory.Create(config, Id, TimeSpan.FromSeconds(30));
    }

    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default) { ... }

    // ...InvokeAsync, InvokeStreamAsync, OpenChannelAsync...
}
```

The full file is ~1500 lines because REST has to handle uploaded specs + embedded discovery + a probe sweep over eight well-known OpenAPI paths. For your first plugin, look at the discovery / invoke methods in isolation — the cache + probe logic is REST-specific.

The optional secondary interfaces (`IInlineHttpInvoker` here, `IInlineSseSubscriber`, `IInlineWebSocketChannel`) are how other plugins reach across the registry without taking a compile-time reference. If your protocol exposes a primitive other plugins might want to reuse (an HTTP invoker, a WS channel), declaring an inline-interface implementation lets them ask `BowireProtocolRegistry.FindHttpInvoker()` for it. `IInlineSseSubscriber` has no consumer at the moment: GraphQL's `graphql-sse` transport reads its own stream, and MCP uses the SDK's transport. Whether it gets one or goes away is tracked in #288.

### Reporting a fault without losing the results

`DiscoverAsync` is all-or-nothing: you return a list or you throw. If your probe can half-succeed — a server whose tools are malformed but whose resources are fine, a sweep that found nothing but knows exactly what it tried — implement `IBowireDiscoveryDiagnostics` next to `IBowireProtocol` and return both:

```csharp
public async Task<BowireDiscoveryReport> DiscoverWithDiagnosticsAsync(
    string serverUrl, bool showInternalServices, CancellationToken ct = default)
{
    var services = new List<BowireServiceInfo>();
    var failures = new List<string>();   // a local, allocated by THIS call
    // ...probe, appending to both...

    return failures.Count == 0
        ? new BowireDiscoveryReport(services, null)
        : new BowireDiscoveryReport(services, new BowireDiscoveryDiagnostic(
            BowireDiscoverySeverity.Fault, string.Join("; ", failures)) { Details = failures });
}
```

`BowireDiscoveryProbe` picks it up automatically — it does `protocol is IBowireDiscoveryDiagnostics` on the instance it was going to call anyway — and pairs your `Severity` with the number of services you returned to choose the wire outcome: `Fault` plus services becomes `partial`, `Fault` with nothing becomes `error`, `Note` only improves the message on the `ok` / `empty` the count alone would have produced. You do not pick the outcome; only the probe has both halves.

**Build the diagnostic from locals of the call that produced it.** The channel is a return value on purpose: it is bound to its invocation by the call stack, so two concurrent probes of two URLs through the same plugin instance cannot read each other's diagnosis. A plugin that instead stashes the diagnostic in an instance field, a static ring buffer or an `AsyncLocal` and lets core come back for it re-creates precisely the cross-call bleed this seam exists to remove.

Throwing still works and is still the stronger signal — an exception is classified `error` (or `timeout`) with its own message. A diagnostic is for the case where you have something to return.

### Describing how a call is entered by hand

A user can call your protocol without discovery: the freeform form and Compose let them type a call in. Only your plugin knows what such a call needs. A Kafka produce needs a topic and a key, a SOAP call needs an action and a namespace, and a NATS request needs a subject and the `request` operation. Implement `IBowireManualEntry` to describe it, and the workbench renders a form from your description. It also offers exactly your method types in the freeform form. You ship no workbench code.

```csharp
public sealed class MyBrokerProtocol : IBowireProtocol, IBowireManualEntry
{
    public BowireManualEntryForm DescribeManualEntry() => new(
    [
        new BowireManualCallKind("produce", "Produce", "Unary") { Service = "{topic}", Method = "produce" },
        new BowireManualCallKind("consume", "Consume", "ServerStreaming") { Service = "{topic}", Method = "consume" },
    ])
    {
        UrlPlaceholder = "mybroker://localhost:9000",
        Fields =
        [
            new BowireManualField("topic", "Topic", BowireManualFieldPlacement.Template) { Required = true },
            new BowireManualField("key", "Key", BowireManualFieldPlacement.Metadata) { CallKinds = ["produce"] },
        ],
    };
    // …
}
```

- **Call kinds** are what the user picks between. Each one names a method type: `Unary` runs through invoke, `ServerStreaming` through the stream endpoint, and `ClientStreaming` or `Duplex` opens a channel. It also gives the call's `service` and `method` as templates, where `{key}` stands for the value of the field with that key.
- **Fields** are what the user fills in. A `Template` field only feeds the templates. A `Metadata` field goes into the call's metadata under its key, which is where your invoke already reads it. `CallKinds` limits a field to the kinds it belongs to. `Type` is `string`, `number`, `bool` or `select` (with `Options`).
- **Forms that are wrong are not served.** Examples: a method type outside the four, a placeholder no field declares, a `select` without options, or a field naming an unknown call kind. The host logs why. The Compose form is the one place a broken description would surface, so check it in a test.
- **A plugin with a form of its own in the workbench** (REST, gRPC, MQTT, …) still describes its method types, with `BowireManualEntryForm.ForMethodTypes("Unary", "ServerStreaming")`. The workbench keeps its own form and offers those types in the freeform form.
- **Nothing to describe:** return `null`, and the plugin is not listed. A sidecar does this when its `initialize` reply carries no `manualEntry` (see [Sidecar plugins](../architecture/sidecar-plugins.md)).

The workbench reads the descriptions through the `bowire.manualentry.v1.ManualEntry` service (`GET /api/v1/manual-entry-forms`, paged), in the `Kuestenlogik.Bowire.ManualEntry` package.

### Methods learned from traffic

A protocol without reflection can list methods it saw on the wire, as the Socket.IO plugin does with events. Keep what you learn with the workspace and let the user forget it again:

- **Keep it.** Resolve `IBowirePluginState` in `Initialize`. It reads and writes string values per plugin and key in the workspace's `plugin-state.json`, for the workspace of the call in progress (`BowirePluginSettingsScope`). Outside a workspace it reads nothing and writes nothing. Work that outlives its request, such as a stream's callbacks, captures `BowirePluginSettingsScope.Current` when it starts and enters it again to record.
- **Mark it.** Set `Learned = true` on the `BowireMethodInfo` of a method that came from traffic, not on one from a schema or from configuration.
- **Forget it.** Implement `IBowireLearnedMethods.ForgetLearnedMethodAsync(serverUrl, service, method)` and return whether the method was learned there. The workbench offers *Forget this learned method* on a learned method's context menu and calls the `bowire.learnedmethods.v1.LearnedMethods` service (`POST /api/v1/learned-methods:forget`), in the `Kuestenlogik.Bowire.LearnedMethods` package, inside the request's workspace.

## Registration

By default Bowire finds protocols on its own. `BowireProtocolRegistry.Discover` (in `src/Kuestenlogik.Bowire/BowireProtocolRegistry.cs`) does the work:

1. Force-loads every `Kuestenlogik.Bowire*.dll` next to the entry assembly.
2. Walks `AppDomain.CurrentDomain.GetAssemblies()` filtered to names containing `Bowire`.
3. For each assembly, picks every concrete `IBowireProtocol` implementation, invokes the parameterless constructor through `Activator.CreateInstance`, and `Register()`s the instance.
4. Honours the `Bowire:DisabledPlugins` config / `--disable-plugin` CLI flag — disabled ids are recorded but skipped.
5. After the .NET sweep, also asks `SidecarPluginDiscovery.Discover` for any polyglot plugins in `~/.bowire/plugins/<id>/`.

Every plugin must therefore expose a **parameterless public constructor**. Any exception escaping it (or the assembly's static ctor) is caught and logged; one bad DLL never aborts the scan.

After registration, Core calls `protocol.Initialize(serviceProvider)` so plugins can grab the host's `IConfiguration` and any DI services they need.

### Registering protocols explicitly

A host can also name its protocols itself with `AddBowireProtocol<T>()` (#997). A registered protocol sits next to the scanned ones and takes the place of a scanned protocol with the same id. With `ScanForProtocols` turned off in `AddBowire`, the registered protocols are the only in-process ones, which keeps the reflection of the scan out of a trimmed or AOT host. Sidecar plugins are still found from their manifests, and the disabled list applies to registered protocols too.

```csharp
builder.Services.AddBowire(o => o.ScanForProtocols = false)
    .AddBowireProtocol<BowireGrpcProtocol>()
    .AddBowireProtocol<BowireRestProtocol>();
```

A protocol that implements `IBowireProtocolServices` gets its `ConfigureServices` call from `AddBowireProtocol<T>()`, once, even when the scan finds the same type. The `IBowireServiceContribution` sweep still runs; making it explicit too is a later step of #997.

There's a second seam for the DI registration side of the story: if your plugin needs to register its own services at `AddBowire()` time (DI singletons, hosted services, options binding), implement `IBowireProtocolServices` next to your protocol class. The `AddBowire()` sweep instantiates every implementation and calls `ConfigureServices(IServiceCollection)` on it. The Welle 2 packages use `IBowireServiceContribution` for the same purpose at a broader scope (no protocol identity attached).

## See also

- <xref:Kuestenlogik.Bowire.IBowireProtocol> — auto-generated interface reference.
- [Protocol Guides](../protocols/index.md) — behavioural conventions (how discovery should resolve, what metadata shapes Bowire expects).
- [Sidecar Plugins](../architecture/sidecar-plugins.md) — JSON-RPC bridge for non-.NET plugins.
- [Plugin architecture](../architecture/plugin-architecture.md) — registries, lifetimes, plugin install paths.
