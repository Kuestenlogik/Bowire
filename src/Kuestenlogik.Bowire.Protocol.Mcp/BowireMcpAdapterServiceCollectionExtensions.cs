// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Kuestenlogik.Bowire.Protocol.Mcp;

/// <summary>
/// DI registration for the Bowire MCP adapter — the server side that
/// exposes Bowire's discovered API services as MCP tools, resources,
/// and prompts so AI agents (Claude, Copilot, Cursor) can call them.
/// </summary>
/// <remarks>
/// <para>
/// Built on the official <c>ModelContextProtocol.AspNetCore</c> SDK:
/// the previous hand-rolled JSON-RPC pipeline
/// (<c>McpAdapterServer.HandleMessageAsync</c>) is replaced by the
/// SDK's <c>AddMcpServer().WithHttpTransport()</c> chain, and tools /
/// resources / prompts are injected as dynamic handlers because
/// Bowire's surface depends on what was discovered at runtime, not
/// what's known at compile time.
/// </para>
/// <para>
/// Dual-mount coexistence (#287): when paired with
/// <c>Kuestenlogik.Bowire.Mcp.AddBowireMcp</c>, the adapter installs
/// its handlers on the shared
/// <see cref="BowireMcpDualHandlerDispatcher"/> rather than calling
/// <c>WithListToolsHandler</c> directly. The dispatcher routes
/// per-request to either the full server's static tools or the
/// adapter's dynamic ones based on which prefix the inbound request
/// hit, so an embedded host can mount both endpoints on the same app
/// without conflict.
/// </para>
/// <para>
/// Usage:
/// </para>
/// <code>
/// // Independent options block — separate from BowireMcpOptions.
/// builder.Services.AddBowireMcpAdapter(opts =&gt;
/// {
///     opts.UpstreamServerUrl = "http://localhost:5005";
///     opts.RequestTimeout = TimeSpan.FromSeconds(15);
/// });
/// var app = builder.Build();
/// app.MapBowire(opts =&gt; opts.Title = "My API");
/// app.MapBowireMcpAdapter();   // default: /bowire/mcp/adapter
/// </code>
/// </remarks>
public static class BowireMcpAdapterServiceCollectionExtensions
{
    /// <summary>
    /// DI key that <see cref="AddBowireMcpAdapter(IServiceCollection, string?)"/>
    /// stashes the target server URL under so the runtime handlers
    /// (which only see <c>IServiceProvider</c> at request time) can
    /// read it back. Retained for backwards compatibility with code
    /// (and tests) that resolves the URL via this exact key; new code
    /// should read <c>IOptions&lt;BowireMcpAdapterOptions&gt;</c>
    /// instead.
    /// </summary>
    internal const string ServerUrlServiceKey = "Kuestenlogik.Bowire.Mcp.AdapterServerUrl";

    /// <summary>
    /// Register the Bowire MCP adapter with the legacy positional
    /// argument shape. Equivalent to
    /// <see cref="AddBowireMcpAdapter(IServiceCollection, Action{BowireMcpAdapterOptions}?)"/>
    /// with a single
    /// <see cref="BowireMcpAdapterOptions.UpstreamServerUrl"/> setter.
    /// Kept so existing callers (and the standalone CLI in
    /// <c>BrowserUiHost</c>) don't have to migrate.
    /// </summary>
    /// <param name="services">The application's service collection.</param>
    /// <param name="serverUrl">
    /// The target server URL the adapter should run discovery and
    /// invoke against. Optional; defaults to <c>http://localhost</c>
    /// when omitted, matching the previous behaviour of
    /// <c>WithMcpAdapter()</c> without an argument.
    /// </param>
    public static IServiceCollection AddBowireMcpAdapter(
        this IServiceCollection services,
        string? serverUrl = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        return AddBowireMcpAdapter(services, configure: opts =>
        {
            if (!string.IsNullOrWhiteSpace(serverUrl))
                opts.UpstreamServerUrl = serverUrl;
        });
    }

    /// <summary>
    /// Register the Bowire MCP adapter with a configuration callback
    /// against the independent
    /// <see cref="BowireMcpAdapterOptions"/> block. Pair with
    /// <see cref="McpAdapterEndpoints.MapBowireMcpAdapter"/> at
    /// map-time to actually mount the endpoint.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The options block is registered through the standard
    /// <c>IOptions&lt;T&gt;</c> pipeline; multiple <c>AddBowireMcpAdapter</c>
    /// calls compose (last writer wins per property). Independent of
    /// <c>BowireMcpOptions</c> (the full-server config) so the two
    /// endpoints can be tuned without cross-contamination.
    /// </para>
    /// </remarks>
    public static IServiceCollection AddBowireMcpAdapter(
        this IServiceCollection services,
        Action<BowireMcpAdapterOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<BowireMcpAdapterOptions>();
        if (configure is not null) services.Configure(configure);

        // Materialise the URL early so the legacy keyed-singleton seam
        // still resolves the same value the new IOptions path returns.
        // The keyed singleton is reused by older callers and by
        // McpAdapterAndProtocolE2ETests; reflecting the chosen options
        // value here keeps both surfaces consistent.
        var bootstrap = new BowireMcpAdapterOptions();
        configure?.Invoke(bootstrap);
        services.AddKeyedSingleton(ServerUrlServiceKey, bootstrap.UpstreamServerUrl);

        // Dual-mount coordination (#287). Both registry + dispatcher
        // get TryAdd'd here too so an adapter-only host (no
        // AddBowireMcp call) still has the registry to push its mount
        // into and the dispatcher present (with no adapter handlers
        // installed — the SDK's default behaviour applies).
        services.TryAddSingleton<BowireMcpEndpointRegistry>();
        services.TryAddSingleton<BowireMcpDualHandlerDispatcher>();
        services.AddHttpContextAccessor();

        var builder = services
            .AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation
                {
                    Name = "bowire",
                    Version = typeof(BowireMcpAdapterServiceCollectionExtensions).Assembly
                        .GetName().Version?.ToString() ?? "0.0.0",
                    Title = "Bowire workbench (adapter)",
                };
            })
            // Pinned, not inherited: SDK 2.0.0 flipped
            // HttpServerTransportOptions.Stateless from false to true, so
            // this mount changed topology without a line of source moving.
            // Stating it keeps the adapter's contract in the source that
            // owns it. Do not set false to "restore" 1.4.1 behaviour — a
            // stateful server refuses a 2026-07-28 request outright with
            // UnsupportedProtocolVersion to force the client back onto the
            // legacy initialize handshake. Note also that MapBowireMcp and
            // MapBowireMcpAdapter share one IOptions<HttpServerTransportOptions>
            // singleton: a dual-mount host cannot run one endpoint stateful
            // and the other stateless.
            .WithHttpTransport(o => o.Stateless = true);

        // When AddBowireMcp also ran on this DI container, the
        // dispatcher already owns the SDK's With*Handler slots — the
        // server's TryAddSingleton path put a single dispatcher into DI
        // and the AddBowireMcp call installed dispatcher.* shims on the
        // SDK builder. We push the adapter's delegates into the
        // dispatcher so server-mode requests still see the static tools
        // (path-routed) while adapter-mode requests reach the dynamic
        // handlers here. Standalone-adapter hosts (no AddBowireMcp)
        // also go through this path: AddBowireMcp's installation step
        // didn't run, so we install the dispatcher's shims here
        // ourselves before the dispatcher returns the dynamic results.
        var dispatcher = ResolveDispatcherFromCollection(services);
        dispatcher.RegisterAdapterHandlers(
            listTools: HandleListToolsAsync,
            callTool: HandleCallToolAsync,
            listResources: HandleListResourcesAsync,
            readResource: HandleReadResourceAsync,
            listPrompts: HandleListPromptsAsync,
            getPrompt: HandleGetPromptAsync);

        // If AddBowireMcp wasn't called we still need the SDK
        // With*Handler slots wired so MapBowireMcpAdapter can serve
        // dynamic tools. Detect that by checking whether the dispatcher
        // is empty (no static-side handler shim was installed yet);
        // a marker bool on the registry tracks whether the SDK builder
        // shims are already in place.
        if (!dispatcher.HasInstalledSdkShims)
        {
            builder
                .WithListToolsHandler(dispatcher.ListToolsAsync)
                .WithCallToolHandler(dispatcher.CallToolAsync)
                .WithListResourcesHandler(dispatcher.ListResourcesAsync)
                .WithReadResourceHandler(dispatcher.ReadResourceAsync)
                .WithListPromptsHandler(dispatcher.ListPromptsAsync)
                .WithGetPromptHandler(dispatcher.GetPromptAsync);
            dispatcher.HasInstalledSdkShims = true;
        }

        return services;
    }

    private static BowireMcpDualHandlerDispatcher ResolveDispatcherFromCollection(
        IServiceCollection services)
    {
        BowireMcpEndpointRegistry? registry = null;
        BowireMcpDualHandlerDispatcher? dispatcher = null;
        for (var i = 0; i < services.Count; i++)
        {
            var d = services[i];
            if (d.ServiceType == typeof(BowireMcpEndpointRegistry)
                && d.ImplementationInstance is BowireMcpEndpointRegistry r)
            {
                registry = r;
            }
            if (d.ServiceType == typeof(BowireMcpDualHandlerDispatcher)
                && d.ImplementationInstance is BowireMcpDualHandlerDispatcher dp)
            {
                dispatcher = dp;
            }
        }

        registry ??= ReplaceWithInstance(services, new BowireMcpEndpointRegistry());
        dispatcher ??= ReplaceWithInstance(services,
            new BowireMcpDualHandlerDispatcher(registry));
        return dispatcher;
    }

    private static T ReplaceWithInstance<T>(IServiceCollection services, T instance)
        where T : class
    {
        for (var i = 0; i < services.Count; i++)
        {
            if (services[i].ServiceType == typeof(T))
            {
                services[i] = ServiceDescriptor.Singleton<T>(instance);
                return instance;
            }
        }
        services.AddSingleton(instance);
        return instance;
    }

    // ----- handler implementations -------------------------------------

    private static async ValueTask<ListToolsResult> HandleListToolsAsync(
        RequestContext<ListToolsRequestParams> ctx, CancellationToken ct)
    {
        var (registry, upstream) = ResolveRegistryAndUpstream(ctx);
        return new ListToolsResult { Tools = await ListAdapterToolsAsync(registry, upstream, ct).ConfigureAwait(false) };
    }

    private static async ValueTask<CallToolResult> HandleCallToolAsync(
        RequestContext<CallToolRequestParams> ctx, CancellationToken ct)
    {
        var (registry, upstream) = ResolveRegistryAndUpstream(ctx);
        return await CallAdapterToolAsync(
            registry, upstream, ctx.Params?.Name ?? string.Empty, ctx.Params?.Arguments, ct).ConfigureAwait(false);
    }

    /// <summary>The tools the adapter offers for the <paramref name="upstream"/>.</summary>
    internal static async Task<List<Tool>> ListAdapterToolsAsync(
        BowireProtocolRegistry registry, BowireMcpAdapterOptions upstream, CancellationToken ct)
    {
        var tools = new List<Tool>();

        foreach (var protocol in registry.Protocols)
        {
            if (string.Equals(protocol.Id, "mcp", StringComparison.OrdinalIgnoreCase)) continue;

            List<Models.BowireServiceInfo> services;
            try { services = await DiscoverUpstreamAsync(protocol, upstream, ct).ConfigureAwait(false); }
            catch { continue; }

            foreach (var service in services)
            {
                foreach (var method in service.Methods)
                {
                    if (!IsAdapterTool(method)) continue;

                    var toolName = $"{service.Name.Replace('.', '_')}_{method.Name}";
                    var description = $"{method.MethodType} {protocol.Name} method: {service.Name}/{method.Name}";
                    if (!string.IsNullOrWhiteSpace(method.Summary)) description += $". {method.Summary}";
                    var schema = BuildInputSchema(method);
                    if (IsSampled(method))
                    {
                        description += $". Returns a sample of the stream: the frames that arrive until _maxFrames (at most {upstream.MaxSampleFrames}) "
                            + $"or _durationMs (default {(long)upstream.DefaultSampleWindow.TotalMilliseconds}, at most {(long)upstream.MaxSampleWindow.TotalMilliseconds}) is reached, or the stream ends.";
                        AddSampleArguments(schema, upstream);
                    }

                    tools.Add(new Tool
                    {
                        Name = toolName,
                        Description = description,
                        // Tool.InputSchema is a JsonElement; the SDK
                        // serialises the JsonObject we build below and
                        // hands the resulting JsonElement back here.
                        InputSchema = JsonSerializer.SerializeToElement(schema),
                    });
                }
            }
        }

        return tools;
    }

    /// <summary>
    /// Run the adapter tool <paramref name="toolName"/> against the
    /// <paramref name="upstream"/>.
    /// </summary>
    internal static async Task<CallToolResult> CallAdapterToolAsync(
        BowireProtocolRegistry registry, BowireMcpAdapterOptions upstream, string toolName,
        IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        var serverUrl = upstream.UpstreamServerUrl;
        foreach (var protocol in registry.Protocols)
        {
            if (string.Equals(protocol.Id, "mcp", StringComparison.OrdinalIgnoreCase)) continue;

            List<Models.BowireServiceInfo> services;
            try { services = await DiscoverUpstreamAsync(protocol, upstream, ct).ConfigureAwait(false); }
            catch { continue; }

            foreach (var service in services)
            {
                foreach (var method in service.Methods)
                {
                    // #892 — the same filter tools/list applies: a streaming
                    // method was never offered, and calling it by its would-be
                    // name ran it as a unary invoke.
                    if (!IsAdapterTool(method)) continue;
                    var candidateName = $"{service.Name.Replace('.', '_')}_{method.Name}";
                    if (!string.Equals(candidateName, toolName, StringComparison.Ordinal)) continue;

                    if (IsSampled(method))
                        return await SampleAsync(protocol, upstream, service.Name, method.Name, arguments, ct).ConfigureAwait(false);

                    try
                    {
                        var jsonBody = arguments is null
                            ? "{}"
                            : JsonSerializer.Serialize(arguments);
                        using var timeout = UpstreamTimeout(upstream, ct);
                        var result = await protocol.InvokeAsync(
                            serverUrl, service.Name, method.Name,
                            [jsonBody], showInternalServices: false,
                            metadata: UpstreamMetadata(upstream), ct: timeout.Token).ConfigureAwait(false);

                        return new CallToolResult
                        {
                            Content =
                            [
                                new TextContentBlock { Text = result.Response ?? "null" },
                            ],
                        };
                    }
                    catch (Exception ex)
                    {
                        return new CallToolResult
                        {
                            Content =
                            [
                                new TextContentBlock { Text = $"Error: {ex.Message}" },
                            ],
                            IsError = true,
                        };
                    }
                }
            }
        }

        // SDK converts McpException to a JSON-RPC error envelope
        // automatically. We surface the cause in the message; the
        // SDK assigns the appropriate error code (-32603 internal).
        throw new McpException($"Tool not found: {toolName}");
    }

    /// <summary>
    /// Whether <paramref name="method"/> is offered as a tool: unary
    /// methods, and server-streaming ones as a bounded sample (#1088).
    /// Methods the client streams into need the channel surface, which
    /// doesn't translate to a single MCP tool-call.
    /// </summary>
    private static bool IsAdapterTool(Models.BowireMethodInfo method)
        => string.Equals(method.MethodType, "Unary", StringComparison.Ordinal) || IsSampled(method);

    /// <summary>Whether <paramref name="method"/> only streams back, so a tool answers with a sample of it.</summary>
    private static bool IsSampled(Models.BowireMethodInfo method)
        => string.Equals(method.MethodType, "ServerStreaming", StringComparison.Ordinal);

    /// <summary>The argument that bounds a sample by frames.</summary>
    internal const string MaxFramesArgument = "_maxFrames";

    /// <summary>The argument that bounds a sample by time.</summary>
    internal const string DurationArgument = "_durationMs";

    private static void AddSampleArguments(JsonObject schema, BowireMcpAdapterOptions upstream)
    {
        var properties = (JsonObject)schema["properties"]!;
        properties[MaxFramesArgument] = new JsonObject
        {
            ["type"] = "integer",
            ["minimum"] = 1,
            ["maximum"] = upstream.MaxSampleFrames,
            ["description"] = $"Stop after this many frames (default and cap {upstream.MaxSampleFrames}).",
        };
        properties[DurationArgument] = new JsonObject
        {
            ["type"] = "integer",
            ["minimum"] = 0,
            ["maximum"] = (long)upstream.MaxSampleWindow.TotalMilliseconds,
            ["description"] = $"Stop after this many milliseconds (default {(long)upstream.DefaultSampleWindow.TotalMilliseconds}, cap {(long)upstream.MaxSampleWindow.TotalMilliseconds}).",
        };
    }

    /// <summary>
    /// A sample of a server-streaming method (#1088): the frames that
    /// arrive until the frame cap, the window or the end of the stream,
    /// whichever comes first. The window bounds the whole call, discovery
    /// excluded, so an agent never waits longer than it asked to.
    /// </summary>
    internal static async Task<CallToolResult> SampleAsync(
        IBowireProtocol protocol, BowireMcpAdapterOptions upstream, string service, string method,
        IDictionary<string, JsonElement>? arguments, CancellationToken ct)
    {
        var body = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        int? maxFrames = null;
        long? durationMs = null;
        foreach (var (name, value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            if (string.Equals(name, MaxFramesArgument, StringComparison.Ordinal))
                maxFrames = value.TryGetInt32(out var n) ? n : null;
            else if (string.Equals(name, DurationArgument, StringComparison.Ordinal))
                durationMs = value.TryGetInt64(out var d) ? d : null;
            else
                body[name] = value;
        }

        if (maxFrames is < 1) return Refusal($"{MaxFramesArgument} must be at least 1.");
        if (durationMs is < 0) return Refusal($"{DurationArgument} must not be negative.");

        var cap = Math.Max(1, upstream.MaxSampleFrames);
        var frameLimit = Math.Min(maxFrames ?? cap, cap);
        var window = durationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : upstream.DefaultSampleWindow;
        if (window > upstream.MaxSampleWindow) window = upstream.MaxSampleWindow;

        var frames = new JsonArray();
        var ended = false;
        using var sample = CancellationTokenSource.CreateLinkedTokenSource(ct);
        sample.CancelAfter(window);
        try
        {
            await foreach (var frame in protocol.InvokeStreamAsync(
                upstream.UpstreamServerUrl, service, method,
                [JsonSerializer.Serialize(body)], showInternalServices: false,
                metadata: UpstreamMetadata(upstream), ct: sample.Token).ConfigureAwait(false))
            {
                frames.Add(Frame(frame));
                if (frames.Count >= frameLimit) break;
            }
            // A plugin may end its stream quietly when the window closes
            // rather than throw; that is the window, not the stream's end.
            ended = frames.Count < frameLimit && !sample.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The window closed: what arrived so far is the sample.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Refusal($"Error: {ex.Message}");
        }

        var answer = new JsonObject
        {
            ["frameCount"] = frames.Count,
            ["frames"] = frames,
            // Cut by the frame cap: more may have followed.
            ["truncated"] = frames.Count >= frameLimit,
            ["streamEnded"] = ended,
            ["maxFrames"] = frameLimit,
            ["durationMs"] = (long)window.TotalMilliseconds,
        };
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = answer.ToJsonString() }],
        };
    }

    /// <summary>A frame as JSON where it is JSON, else as the string it is.</summary>
    private static JsonNode? Frame(string frame)
    {
        try
        {
            return JsonNode.Parse(frame);
        }
        catch (JsonException)
        {
            return JsonValue.Create(frame);
        }
    }

    private static CallToolResult Refusal(string text) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        IsError = true,
    };

    // #908 — RequestTimeout and BearerToken were documented and never read:
    // a hung upstream held the MCP request open, and an upstream behind
    // authentication refused every adapter call. Every upstream discovery
    // and invoke goes through these two.

    private static async Task<List<Models.BowireServiceInfo>> DiscoverUpstreamAsync(
        IBowireProtocol protocol, BowireMcpAdapterOptions upstream, CancellationToken ct)
    {
        using var timeout = UpstreamTimeout(upstream, ct);
        return await protocol.DiscoverAsync(
            upstream.UpstreamServerUrl, showInternalServices: false,
            UpstreamMetadata(upstream), timeout.Token).ConfigureAwait(false);
    }

    /// <summary>The request's token, cancelled after <see cref="BowireMcpAdapterOptions.RequestTimeout"/> at the latest.</summary>
    private static CancellationTokenSource UpstreamTimeout(BowireMcpAdapterOptions upstream, CancellationToken ct)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(upstream.RequestTimeout);
        return timeout;
    }

    /// <summary>The call metadata that carries <see cref="BowireMcpAdapterOptions.BearerToken"/>, if one is set.</summary>
    private static Dictionary<string, string>? UpstreamMetadata(BowireMcpAdapterOptions upstream)
        => string.IsNullOrEmpty(upstream.BearerToken)
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Authorization"] = "Bearer " + upstream.BearerToken,
            };

    private static async ValueTask<ListResourcesResult> HandleListResourcesAsync(
        RequestContext<ListResourcesRequestParams> ctx, CancellationToken ct)
    {
        var (registry, upstream) = ResolveRegistryAndUpstream(ctx);
        var resources = new List<Resource>();

        foreach (var protocol in registry.Protocols)
        {
            if (string.Equals(protocol.Id, "mcp", StringComparison.OrdinalIgnoreCase)) continue;
            List<Models.BowireServiceInfo> services;
            try { services = await DiscoverUpstreamAsync(protocol, upstream, ct).ConfigureAwait(false); }
            catch { continue; }

            foreach (var service in services)
            {
                var uri = $"bowire-service://{protocol.Id}/{service.Name}";
                resources.Add(new Resource
                {
                    Uri = uri,
                    Name = service.Name,
                    Description = $"{protocol.Name} service schema — {service.Methods.Count} method(s).",
                    MimeType = "application/json",
                });
            }
        }

        return new ListResourcesResult { Resources = resources };
    }

    private static async ValueTask<ReadResourceResult> HandleReadResourceAsync(
        RequestContext<ReadResourceRequestParams> ctx, CancellationToken ct)
    {
        var (registry, upstream) = ResolveRegistryAndUpstream(ctx);
        var uri = ctx.Params?.Uri ?? string.Empty;

        const string scheme = "bowire-service://";
        if (!uri.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            throw new McpException($"Unsupported resource URI: {uri}");

        var rest = uri[scheme.Length..];
        var slash = rest.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0)
            throw new McpException(
                $"Malformed resource URI (expected bowire-service://<plugin>/<service>): {uri}");

        var pluginId = rest[..slash];
        var serviceName = rest[(slash + 1)..];

        var protocol = registry.Protocols.FirstOrDefault(
            p => string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (protocol is null)
            throw new McpException($"Unknown plugin id: {pluginId}");

        List<Models.BowireServiceInfo> services;
        try { services = await DiscoverUpstreamAsync(protocol, upstream, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            throw new McpException($"Discovery failed for {pluginId}: {ex.Message}", ex);
        }

        var service = services.FirstOrDefault(
            s => string.Equals(s.Name, serviceName, StringComparison.Ordinal));
        if (service is null)
            throw new McpException($"Unknown service: {serviceName}");

        var payload = JsonSerializer.Serialize(new
        {
            plugin = pluginId,
            service = service.Name,
            description = service.Description,
            methods = service.Methods.Select(m => new
            {
                name = m.Name,
                methodType = m.MethodType,
                inputType = m.InputType?.Name,
                inputFields = m.InputType?.Fields?.Select(f => new
                {
                    f.Name, f.Type, f.Number, f.Label, f.IsRepeated, f.IsMap,
                }),
                outputType = m.OutputType?.Name,
                outputFields = m.OutputType?.Fields?.Select(f => new
                {
                    f.Name, f.Type, f.Number, f.Label, f.IsRepeated, f.IsMap,
                }),
            }),
        }, s_jsonOpts);

        return new ReadResourceResult
        {
            Contents =
            [
                new TextResourceContents
                {
                    Uri = uri,
                    MimeType = "application/json",
                    Text = payload,
                },
            ],
        };
    }

    private static ValueTask<ListPromptsResult> HandleListPromptsAsync(
        RequestContext<ListPromptsRequestParams> ctx, CancellationToken ct)
    {
        var prompts = new List<Prompt>
        {
            new()
            {
                Name = "describe-service",
                Description = "Summarise what a discovered service does — method list, request/response shape, likely intent. Reads the service schema via the bowire-service:// resource.",
                Arguments =
                [
                    new PromptArgument
                    {
                        Name = "service",
                        Description = "Fully-qualified service name (e.g. weather.WeatherService).",
                        Required = true,
                    },
                ],
            },
            new()
            {
                Name = "generate-sample-request",
                Description = "Generate a valid JSON request body for a service method, ready to feed into a tools/call. Uses the field types from the service schema and picks plausible sample values.",
                Arguments =
                [
                    new PromptArgument
                    {
                        Name = "service",
                        Description = "Fully-qualified service name.",
                        Required = true,
                    },
                    new PromptArgument
                    {
                        Name = "method",
                        Description = "Method name on that service.",
                        Required = true,
                    },
                ],
            },
        };

        return ValueTask.FromResult(new ListPromptsResult { Prompts = prompts });
    }

    private static ValueTask<GetPromptResult> HandleGetPromptAsync(
        RequestContext<GetPromptRequestParams> ctx, CancellationToken ct)
    {
        var name = ctx.Params?.Name ?? string.Empty;
        var args = ctx.Params?.Arguments;

        string Arg(string key)
        {
            if (args is null || !args.TryGetValue(key, out var v))
                return "";
            return v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : v.GetRawText();
        }

        string text = name switch
        {
            "describe-service" => string.Join("\n", new[]
            {
                $"Summarise the service `{Arg("service")}` in three short paragraphs.",
                "",
                $"1. Read the resource `bowire-service://<plugin>/{Arg("service")}` to get the method list and field types. If you don't know the plugin id, list resources first.",
                "2. Identify the dominant pattern: CRUD? Query/Command? Streaming? Mention the top three methods by name.",
                "3. Suggest one likely use case the operator might want to test next, and the matching tools/call you would issue.",
            }),
            "generate-sample-request" => string.Join("\n", new[]
            {
                $"Generate a valid JSON request body for `{Arg("service")}/{Arg("method")}`, ready to feed into `tools/call`.",
                "",
                $"1. Read `bowire-service://<plugin>/{Arg("service")}` for the field schema (types, repeated/map flags, required fields).",
                "2. Produce values that are realistic, not just defaults — a `userId` should look like an id, a `timestamp` should be ISO-8601, a `lat`/`lon` pair should be a real place.",
                "3. Return exactly one JSON object — no prose, no markdown fences. Ready to paste into the tool's arguments field.",
            }),
            _ => $"Unknown prompt: {name}",
        };

        var description = name switch
        {
            "describe-service" => "Three-paragraph summary of a discovered service.",
            "generate-sample-request" => "JSON request body ready for tools/call.",
            _ => "Unknown prompt",
        };

        return ValueTask.FromResult(new GetPromptResult
        {
            Description = description,
            Messages =
            [
                new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock { Text = text },
                },
            ],
        });
    }

    // ----- helpers -----------------------------------------------------

    private static readonly JsonSerializerOptions s_jsonOpts = new() { WriteIndented = false };

    private static (BowireProtocolRegistry Registry, BowireMcpAdapterOptions Upstream) ResolveRegistryAndUpstream<T>(
        RequestContext<T> ctx)
    {
        // The registry is cached on BowireApiEndpoints' static seam so we
        // don't pay the assembly-scan cost twice. If MapBowire ran before
        // us (the normal flow), GetRegistry returns the same instance the
        // workbench is using. If not, GetRegistry falls back to a fresh
        // Discover() — defensive only.
        // #1089 — this host's own registry first: the process-wide one is
        // whichever host mapped last.
        var registry = ctx.Services?.GetService<BowireHostRegistry>()?.Registry
            ?? Endpoints.BowireEndpointHelpers.GetRegistry();

        // Prefer the new IOptions<BowireMcpAdapterOptions> path; fall
        // back to the legacy keyed-singleton seam so historical call
        // sites + integration tests resolve unchanged.
        var options = ctx.Services?.GetService<IOptions<BowireMcpAdapterOptions>>()?.Value;
        var url = options?.UpstreamServerUrl;
        if (string.IsNullOrEmpty(url))
            url = ctx.Services?.GetKeyedService<string>(ServerUrlServiceKey);
        return (registry, new BowireMcpAdapterOptions
        {
            UpstreamServerUrl = url ?? "http://localhost",
            RequestTimeout = options?.RequestTimeout ?? new BowireMcpAdapterOptions().RequestTimeout,
            BearerToken = options?.BearerToken,
        });
    }

    private static JsonObject BuildInputSchema(Models.BowireMethodInfo method)
    {
        // MCP Tool.InputSchema is a JsonNode (a JSON Schema document).
        // Build it the same shape the previous hand-rolled adapter
        // produced so existing MCP clients see a stable surface.
        return ObjectSchema(method.InputType, depth: 0, path: []);
    }

    /// <summary>
    /// How deep nested messages are spelled out in a tool's input schema;
    /// below that a message is a plain object. Producers already cut
    /// cycles (#694); this bounds what is left.
    /// </summary>
    internal const int MaxSchemaDepth = 8;

    /// <summary>
    /// The JSON schema of a message: an object with a property per field.
    /// Nested messages are spelled out with their own fields (#1090), so an
    /// agent sees the shape it has to send rather than a bare object.
    /// </summary>
    private static JsonObject ObjectSchema(Models.BowireMessageInfo? message, int depth, HashSet<string> path)
    {
        var properties = new JsonObject();
        var required = new JsonArray();

        if (message?.Fields is not null && depth <= MaxSchemaDepth && path.Add(message.FullName))
        {
            foreach (var field in message.Fields)
            {
                // #665 — a repeated field is a JSON array of its element
                // type, not the element type: a caller that builds its
                // payload from this schema (which is what the schema is
                // for) used to send `"args": "hello"` to a plugin that
                // rejects anything but `["hello"]`. Maps are objects. The
                // field's own description travels when it has one; the
                // generated "<type> field #n" is the fallback, not the
                // default.
                var element = ElementSchema(field, depth, path);
                JsonObject prop;
                if (field.IsRepeated)
                {
                    prop = new JsonObject { ["type"] = "array", ["items"] = element };
                }
                else if (field.IsMap)
                {
                    prop = new JsonObject { ["type"] = "object" };
                }
                else
                {
                    prop = element;
                }
                prop["description"] = string.IsNullOrEmpty(field.Description)
                    ? $"{(field.IsRepeated ? "repeated " : field.IsMap ? "map " : "")}{field.Type} field #{field.Number}"
                    : field.Description;
                properties[field.Name] = prop;
                if (!string.Equals(field.Label, "optional", StringComparison.Ordinal)
                    && !string.Equals(field.Label, "LABEL_OPTIONAL", StringComparison.Ordinal)
                    && !field.IsRepeated && !field.IsMap)
                {
                    required.Add(field.Name);
                }
            }
            path.Remove(message.FullName);
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };
        if (required.Count > 0)
        {
            schema["required"] = required;
        }
        return schema;
    }

    /// <summary>
    /// The schema of one value of <paramref name="field"/>: a nested message
    /// as an object with its fields, an enum with its value names, anything
    /// else as its JSON type.
    /// </summary>
    private static JsonObject ElementSchema(Models.BowireFieldInfo field, int depth, HashSet<string> path)
    {
        if (field.MessageType is { } nested && !field.IsMap)
            return ObjectSchema(nested, depth + 1, path);

        var element = new JsonObject { ["type"] = MapToJsonSchemaType(field.Type) };
        if (field.EnumValues is { Count: > 0 } values)
        {
            var names = new JsonArray();
            foreach (var value in values) names.Add(value.Name);
            element["enum"] = names;
        }
        return element;
    }

    private static string MapToJsonSchemaType(string protoType) => protoType switch
    {
        "string" => "string",
        "bool" => "boolean",
        "int32" or "int64" or "uint32" or "uint64" or "sint32" or "sint64"
            or "fixed32" or "fixed64" or "sfixed32" or "sfixed64" => "integer",
        "double" or "float" => "number",
        "bytes" => "string",
        "enum" => "string",
        "message" => "object",
        _ => "string",
    };
}
