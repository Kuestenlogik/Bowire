// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire;
using Kuestenlogik.Bowire.Contracts;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Linting;
using Kuestenlogik.Bowire.Reporting;
using Kuestenlogik.Bowire.Mock;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Recording;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;

using Kuestenlogik.Bowire.Scripting;

namespace Kuestenlogik.Bowire.Mcp;

/// <summary>
/// MCP tool surface for Bowire. Each method is one tool the agent sees;
/// parameter descriptions surface as JSON-Schema descriptions in
/// <c>tools/list</c>. The class is registered with the SDK via
/// <c>WithTools&lt;BowireMcpTools&gt;()</c> in
/// <see cref="BowireMcpServiceCollectionExtensions"/>.
///
/// <para>
/// Three families of tool live here:
/// </para>
/// <list type="bullet">
///   <item>Live calls (<c>discover</c>, <c>invoke</c>, <c>subscribe</c>)
///         hit the loaded protocol plugins directly via
///         <see cref="BowireProtocolRegistry"/>.</item>
///   <item>State queries (<c>env.list</c>, <c>record.list</c>) read the
///         on-disk Bowire files under <c>~/.bowire/</c>.</item>
///   <item>Diagnostic (<c>allowlist.show</c>) — surfaces the current
///         security configuration so an agent can self-debug "why is my
///         invoke failing?".</item>
/// </list>
/// </summary>
[McpServerToolType]
public sealed class BowireMcpTools
{
    /// <remarks>
    /// The naming policy is load-bearing. Every payload here is an anonymous
    /// type with lower-case members, so it read as camelCase by accident —
    /// except <c>probe.Attempts</c>, which is a record and came out as
    /// <c>PluginId</c> / <c>Outcome</c> / <c>Details</c>. The tool's own
    /// description tells the agent to read <c>outcome</c> and <c>details</c>,
    /// and <c>/api/services</c> serves the same array camelCased, so the one
    /// shape that came from a declared type was the one that disagreed with
    /// both its documentation and its sibling surface. Naming it explicitly
    /// makes the anonymous types keep what they had and fixes the record.
    /// </remarks>
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private readonly BowireProtocolRegistry _registry;
    private readonly BowireMockHandleRegistry _mockHandles;
    private readonly BowireMcpConfirmationStore _confirmations;
    private readonly BowireRecordingSession _recordingSession;
    private readonly BowireMcpOptions _options;
    private readonly ILogger<BowireMcpTools> _logger;
    private readonly IServiceProvider? _services;
    private readonly Kuestenlogik.Bowire.Mocking.IAuthFlowCapturer? _flowCapturer;
    private readonly BowireMcpMockSources? _mockSources;

    /// <summary>
    /// The tools without the plugins' mock contributions: <c>bowire.mock.start</c>
    /// then has no plugin schema sources, live schema handlers, hosting
    /// extensions or auth recordings to draw on.
    /// </summary>
    public BowireMcpTools(
        BowireProtocolRegistry registry,
        BowireMockHandleRegistry mockHandles,
        BowireMcpConfirmationStore confirmations,
        BowireRecordingSession recordingSession,
        IOptions<BowireMcpOptions> options,
        ILogger<BowireMcpTools> logger,
        Kuestenlogik.Bowire.Mocking.IAuthFlowCapturer? flowCapturer = null,
        IServiceProvider? services = null)
        : this(registry, mockHandles, confirmations, recordingSession, options, logger, flowCapturer, mockSources: null, services)
    {
    }

    /// <summary>
    /// The tools with the plugins' mock contributions (#1105), so
    /// <c>bowire.mock.start</c> can start a schema mock as
    /// <c>bowire mock --schema</c> does.
    /// </summary>
    public BowireMcpTools(
        BowireProtocolRegistry registry,
        BowireMockHandleRegistry mockHandles,
        BowireMcpConfirmationStore confirmations,
        BowireRecordingSession recordingSession,
        IOptions<BowireMcpOptions> options,
        ILogger<BowireMcpTools> logger,
        Kuestenlogik.Bowire.Mocking.IAuthFlowCapturer? flowCapturer,
        BowireMcpMockSources? mockSources,
        IServiceProvider? services = null)
    {
        _mockSources = mockSources;
        // The host's services: its configuration (Bowire:Traces:StampCalls)
        // holds for the tools' calls as for the workbench's.
        _services = services;
        _registry = registry;
        _mockHandles = mockHandles;
        _confirmations = confirmations;
        _recordingSession = recordingSession;
        _options = options.Value;
        _logger = logger;
        _flowCapturer = flowCapturer;

        // Seeding is idempotent on repeated DI activations because the
        // helper checks `seen` before adding. Tool-class lifetime is
        // singleton via the SDK's registration, so this runs once.
        if (_options.LoadAllowlistFromEnvironments)
        {
            try { SeedAllowlistFromEnvironments(_options); }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Couldn't seed allowlist from environments.json; continuing with the explicit list only.");
            }
        }

        // --allow-invoke: also seed from the typed-URL history. Strictly
        // additive; never narrows the env-seeded allowlist. Failures here
        // are silent so a missing or corrupt file doesn't break MCP startup.
        if (_options.LoadAllowlistFromTypedUrls)
        {
            try { SeedAllowlistFromTypedUrls(_options); }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Couldn't seed allowlist from typed-urls.json; continuing with the explicit list only.");
            }
        }
    }

    /// <summary>
    /// A descriptor-set path as the metadata bag the gRPC plugin reads.
    /// </summary>
    /// <remarks>
    /// The agent-facing half of #653: without it an agent could be told a
    /// server hosts nothing, when in truth the server simply declines to
    /// enumerate itself — the same blind spot the CLI and the HTTP API had.
    /// </remarks>
    private static Dictionary<string, string>? DescriptorSetMetadata(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? null
            : new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [BowireMetadataKeys.GrpcDescriptorSet] = path,
            };

    /// <summary>The <c>bowire.discover</c> tool: runs discovery against a URL with one protocol plugin or every plugin that handles it.</summary>
    /// <returns>JSON with the discovered services and, per plugin, an attempt record (ok, empty, partial, error, timeout) that explains an empty result.</returns>
    [McpServerTool(Name = "bowire.discover")]
    [ModelContextProtocol.Extensions.Apps.McpAppUi(ResourceUri = Apps.BowireMcpApps.DiscoverUri)]
    [Description("Run discovery against a server URL and return the discovered services and methods. Optional `protocol` filters to one plugin (grpc, rest, graphql, signalr, mqtt, ws, sse, mcp, odata, socketio); without it every registered protocol that handles the URL gets a turn. The `attempts` array reports what each plugin did — outcome is ok / empty / partial / error / timeout — so an empty `services` list always comes with an explanation instead of leaving you to guess. `partial` means that plugin returned services AND hit a fault while producing them, so its contribution is incomplete; the optional `details` array breaks the message down step by step.")]
    public async Task<string> Discover(
        [Description("Server URL to discover (must be on the allowlist unless arbitrary URLs are allowed).")] string url,
        [Description("Optional protocol id (grpc, rest, graphql, signalr, mqtt, ws, sse, mcp, odata, socketio), or a transport variant of one (grpcweb, connect).")] string? protocol = null,
        [Description("Optional path to a compiled gRPC descriptor set (protoc --descriptor_set_out=api.protoset --include_imports), for a gRPC server that does not answer Server Reflection. Ignored by every other protocol.")] string? grpcDescriptorSet = null,
        CancellationToken ct = default)
    {
        if (!IsUrlAllowed(url)) return AllowlistDeniedMessage(url);

        var protocols = SelectProtocols(protocol);
        if (protocols.Count == 0)
            return $"No matching protocol plugin{(protocol is null ? "" : $" for id \"{protocol}\"")}.";

        // #534 — the old hand-rolled loop swallowed every per-plugin
        // exception into a LogDebug the agent never sees, so a failed
        // probe and a URL that genuinely hosts nothing both came back as
        // `services: []`. Route through the shared probe instead: same
        // fanout the /api/services endpoint and `bowire discover` use, and
        // it hands back one structured attempt per plugin.
        var probe = await BowireDiscoveryProbe.RunAsync(
            _registry,
            url,
            pluginHint: string.IsNullOrWhiteSpace(protocol) ? null : protocol,
            showInternalServices: false,
            perProbeCeiling: TimeSpan.FromSeconds(20),
            metadata: DescriptorSetMetadata(grpcDescriptorSet),
            logger: _logger,
            ct: ct).ConfigureAwait(false);

        var collected = probe.Services.Select(svc => new
        {
            protocol = svc.Source,
            service = svc.Name,
            methods = svc.Methods.Select(mi => new
            {
                name = mi.Name,
                type = mi.MethodType.ToString(),
                input = mi.InputType,
                output = mi.OutputType
            }).ToArray()
        }).ToArray();

        return JsonSerializer.Serialize(
            new { url, services = collected, attempts = probe.Attempts }, JsonOpts);
    }

    /// <summary>The <c>bowire.lint</c> tool: discovers a URL and runs the design-time linter over its API surface, honouring the workspace's <c>.bowire/rules.json</c>.</summary>
    /// <returns>JSON with the findings and a count per severity.</returns>
    [McpServerTool(Name = "bowire.lint")]
    [Description("Discover a server URL and run Bowire's design-time linter over the API surface — the same rules `bowire lint` and the workbench Lint rail use. Flags design smells (secrets or PII in responses, unbounded list responses, missing versioning, string-typed timestamps, ...) each with a severity, honouring the workspace's .bowire/rules.json. Returns { findings: [{ ruleId, severity, service, method, field, message }], summary: { total, high, medium, low, info } }.")]
    public async Task<string> Lint(
        [Description("Server URL to discover + lint (must be on the allowlist unless arbitrary URLs are allowed).")] string url,
        [Description("Optional protocol id (grpc, rest, graphql, signalr, mqtt, ws, sse, mcp, odata, socketio), or a transport variant of one (grpcweb, connect), to pin one plugin.")] string? protocol = null,
        [Description("Optional path to a compiled gRPC descriptor set (protoc --descriptor_set_out=api.protoset --include_imports), for a gRPC server that does not answer Server Reflection. Ignored by every other protocol.")] string? grpcDescriptorSet = null,
        CancellationToken ct = default)
    {
        if (!IsUrlAllowed(url)) return AllowlistDeniedMessage(url);

        var probe = await BowireDiscoveryProbe.RunAsync(
            _registry,
            url,
            pluginHint: string.IsNullOrWhiteSpace(protocol) ? null : protocol,
            showInternalServices: false,
            perProbeCeiling: TimeSpan.FromSeconds(20),
            metadata: DescriptorSetMetadata(grpcDescriptorSet),
            logger: _logger,
            ct: ct).ConfigureAwait(false);

        var config = TryLoadLintConfig();
        var findings = BowireSchemaLinter.CreateWithDiscoveredRules(_logger).Lint(probe.Services, config);

        var payload = new
        {
            findings = findings.Select(f => new
            {
                ruleId = f.RuleId,
                severity = f.Severity.ToString(),
                service = f.Service,
                method = f.Method,
                field = f.Field,
                message = f.Message,
            }).ToArray(),
            summary = new
            {
                total = findings.Count,
                high = findings.Count(f => f.Severity == BowireLintSeverity.High),
                medium = findings.Count(f => f.Severity == BowireLintSeverity.Medium),
                low = findings.Count(f => f.Severity == BowireLintSeverity.Low),
                info = findings.Count(f => f.Severity == BowireLintSeverity.Info),
            },
        };
        return JsonSerializer.Serialize(payload, JsonOpts);
    }

    /// <summary>The <c>bowire.contract.matrix</c> tool: rolls the stored contract-verification results up into a consumer-by-provider matrix. Calls no provider.</summary>
    /// <returns>JSON with consumers, providers, one cell per pair and a pass/fail summary.</returns>
    [McpServerTool(Name = "bowire.contract.matrix")]
    [Description("Read the contract-verification results stored under .bowire/contract-results (written by `bowire contract verify`) and roll them up into the same consumer x provider matrix the workbench Contracts rail and `bowire contract matrix` render. Purely local: it reports stored verdicts and never calls a provider itself. Returns { consumers: [...], providers: [...], cells: [{ consumer, provider, status: pass|fail|notRun, lastRun, passedInteractions, totalInteractions, failures: [{ description, method, error }] }], summary: { passed, failed } }.")]
    // Static: the matrix is assembled purely from the on-disk store, with
    // no discovery probe, allowlist check or logger to reach for — unlike
    // the tools that touch a live URL.
    public static async Task<string> ContractMatrix(CancellationToken ct = default)
    {
        var reports = await ContractResultStore.LoadAllAsync(rootPath: null, ct).ConfigureAwait(false);
        var matrix = BowireContractMatrix.Build(reports);

        var payload = new
        {
            consumers = matrix.Consumers,
            providers = matrix.Providers,
            cells = matrix.Cells.Select(c => new
            {
                consumer = c.Consumer,
                provider = c.Provider,
                status = BowireContractMatrix.StatusText(c.Status),
                lastRun = c.LastRun,
                passedInteractions = c.PassedInteractions,
                totalInteractions = c.TotalInteractions,
                // Only the failures: an agent asking "what broke?" gets the
                // answer without the full passing transcript.
                failures = c.Report is null
                    ? []
                    : c.Report.Interactions.Where(i => !i.Passed).Select(i => new
                    {
                        description = i.Description,
                        method = i.Method,
                        error = i.Error ?? string.Join("; ",
                            i.Assertions.Where(a => !a.Passed)
                                .Select(a => $"{a.Path} {a.Op}: {a.Error ?? $"expected {a.Expected}, got {a.ActualText}"}")),
                    }).ToArray(),
            }).ToArray(),
            summary = new
            {
                passed = matrix.PassedCells,
                failed = matrix.FailedCells,
            },
        };
        return JsonSerializer.Serialize(payload, JsonOpts);
    }

    /// <summary>The <c>bowire.report.rollup</c> tool: reads the reports Bowire wrote (lint, contracts, benchmarks, k6, scans, tests) and rolls them up per service. Calls no service.</summary>
    /// <returns>JSON with one row per service, its worst severity and sources, and a summary.</returns>
    [McpServerTool(Name = "bowire.report.rollup")]
    [Description("Roll the reports Bowire writes up into one view across services — the portfolio question. Reads lint findings, contract-verification results, benchmark run histories, k6 summaries, scan SARIF and test JUnit from the given paths (directories are walked recursively) and returns one row per service. Purely local: it reads files that already exist and never calls a service. Returns { services: [{ service, worst: high|medium|low|info|null, lint, contracts, tests, benchmark, scanErrors, lastReportAt, sources }], summary: { services, atHigh, clean, skipped } }.")]
    public static async Task<string> ReportRollup(
        [Description("Files or directories holding Bowire reports. Defaults to the workspace's .bowire folder.")] string[]? from = null,
        [Description("Attribute every report to this service instead of inferring it from the report and its path.")] string? service = null,
        CancellationToken ct = default)
    {
        var roots = from is { Length: > 0 } ? from : [".bowire"];
        var rollup = await BowireReportReader.ReadAsync(roots, service, ct).ConfigureAwait(false);
        return JsonSerializer.Serialize(BowireRollupPayload.ToWirePayload(rollup), JsonOpts);
    }

    private static BowireLintConfig? TryLoadLintConfig()
    {
        var path = BowireLintConfigLoader.DiscoverPath();
        if (path is null) return null;
        try
        {
            return BowireLintConfigLoader.Load(path);
        }
        catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            _ = ex;
            return null;
        }
    }

    /// <summary>The <c>bowire.invoke</c> tool: invokes one unary method on an allowlisted URL, optionally with the scripts the workbench saved for it in a workspace.</summary>
    /// <returns>JSON with the call's status, response and timing; a plain error text when the URL is not allowed, no plugin matches or the workspace is unknown.</returns>
    [McpServerTool(Name = "bowire.invoke")]
    [Description("Invoke a unary method discovered via bowire.discover. body is a JSON string; metadata is a flat object of header / gRPC metadata key-value pairs. With workspaceId the method runs with the pre-request and post-response scripts the workbench saved for it in that workspace (bowire://workspaces lists the ids); scripts: false runs it without them.")]
    public async Task<string> Invoke(
        [Description("Server URL.")] string url,
        [Description("Service name.")] string service,
        [Description("Method name.")] string method,
        [Description("Optional protocol id; defaults to gRPC where loaded, otherwise the first registered plugin.")] string? protocol = null,
        [Description("JSON request body (default: \"{}\").")] string body = "{}",
        [Description("Optional headers / gRPC metadata as a flat string-to-string map.")] Dictionary<string, string>? metadata = null,
        [Description("Workspace id whose method scripts to run; omit to run none.")] string? workspaceId = null,
        [Description("Run the workspace's scripts (default true).")] bool scripts = true,
        [Description("Optional deadline in milliseconds; when it expires the call ends with DEADLINE_EXCEEDED. Omit for none.")] int? deadlineMs = null,
        CancellationToken ct = default)
    {
        if (!IsUrlAllowed(url)) return AllowlistDeniedMessage(url);

        // #751 — the pipeline's pick: the named plugin, or gRPC where loaded.
        var (plugin, refusal) = PickThroughPipeline(protocol);
        if (plugin is null) return refusal!;
        // A transport variant (`grpcweb`) also switches the plugin's transport (#1017).
        if (!string.IsNullOrWhiteSpace(protocol))
            metadata = BowireUrlHints.Resolve(protocol.Trim()).WithTransport(metadata);

        // #1059 — the method's scripts from the workspace's scripts.json, the
        // file the workbench writes them to.
        var (pre, post) = ("", "");
        if (scripts && !string.IsNullOrWhiteSpace(workspaceId))
        {
            var path = McpPaths.WorkspaceConfig(workspaceId.Trim(), "scripts.json");
            if (path is null) return $"No workspace with id '{workspaceId}'. Read bowire://workspaces for the ids that exist.";
            (pre, post) = MethodScriptStore.FindInFile(path, service, method);
        }
        var session = string.IsNullOrWhiteSpace(pre) && string.IsNullOrWhiteSpace(post)
            ? null
            : new BowireScriptSession(_options.ScriptLimits ?? new BowireScriptLimits(), BowireScriptRunners.Find())
            {
                // #1111 — a script's ctx.sendRequest goes through the same
                // plugins, and past the same allowlist as this call.
                SendRequest = AllowlistedSender(BowireScriptSender.Through(_registry, _services)),
            };
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        var log = new List<string>();
        var request = new BowireScriptRequest { Url = url, Method = method, Body = body }
            .WithDeadline(deadlineMs is { } given and > 0 ? TimeSpan.FromMilliseconds(given) : null);
        if (metadata is not null) foreach (var (k, v) in metadata) request.Headers[k] = v;

        if (session is not null && !string.IsNullOrWhiteSpace(pre))
        {
            var failure = await session.RunPreAsync(pre, plugin.Id, service, method, request, environment, log, ct).ConfigureAwait(false);
            if (failure is not null)
                return JsonSerializer.Serialize(new { protocol = plugin.Id, service, method, scriptError = failure, scriptLog = log }, JsonOpts);
            body = request.Body;
            metadata = request.Headers.Count == 0 ? null : new Dictionary<string, string>(request.Headers, StringComparer.Ordinal);
        }

        InvokeResult result;
        try
        {
            result = (await BowireInvocationPipeline.ForLocal(_registry, _services).InvokeAsync(
                new BowireInvocation(url, plugin.Id, service, method, [body], metadata)
                {
                    // #1169 — the pipeline refuses one that is not positive.
                    // #1176 — a pre-request script's ctx.deadline.setSeconds wins.
                    Deadline = request.DeadlineSeconds > 0 ? request.Deadline
                        : deadlineMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
                }, ct).ConfigureAwait(false)).Result;
        }
        catch (BowireInvocationException ex) when (ex.Failure != BowireInvocationFailure.Canceled)
        {
            return JsonSerializer.Serialize(new { protocol = plugin.Id, service, method, error = ex.Message, reason = InvokeStatus.For(ex.Failure).Reason }, JsonOpts);
        }

        string? postFailure = null;
        if (session is not null && !string.IsNullOrWhiteSpace(post))
        {
            postFailure = await session.RunPostAsync(post, plugin.Id, service, method, request, new BowireScriptResponse
            {
                Body = result.Response,
                Status = result.Status,
                DurationMs = result.DurationMs,
                Headers = result.Metadata,
            }, environment, log, ct).ConfigureAwait(false);
        }

        return JsonSerializer.Serialize(new
        {
            protocol = plugin.Id,
            service,
            method,
            status = result.Status,
            durationMs = result.DurationMs,
            response = result.Response,
            scriptError = postFailure,
            scriptLog = session is null ? null : log,
        }, JsonOpts);
    }

    // #1111 — a script's own request is held to the allowlist the tool
    // call is: a script cannot reach a URL the agent could not.
    private Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>> AllowlistedSender(
        Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>> inner)
        => (request, ct) => IsUrlAllowed(request.ServerUrl)
            ? inner(request, ct)
            : Task.FromResult(new BowireScriptSendResponse { Error = AllowlistDeniedMessage(request.ServerUrl) });

    /// <summary>The <c>bowire.subscribe</c> tool: subscribes to a streaming method on an allowlisted URL and collects frames for a sample window.</summary>
    /// <returns>JSON with the frames received in the window, as raw strings.</returns>
    [McpServerTool(Name = "bowire.subscribe")]
    [Description("Subscribe to a streaming method (server-streaming, SSE, MQTT topic, websocket) and return collected frames after the sample window elapses. Frames are returned as raw strings; the agent decodes them in follow-up reasoning. With follow: true it returns at once with a subscriptionId and cursor 0 instead: the subscription stays open on the server, numbers its frames, and bowire.subscription.read pages through them up to the head and then waits for the next, so no frame is missed between calls. End it with bowire.subscription.close; one nobody reads ends by itself.")]
    public async Task<string> Subscribe(
        [Description("Server URL.")] string url,
        [Description("Service name.")] string service,
        [Description("Method name (or topic / channel name in pub-sub protocols).")] string method,
        [Description("Optional protocol id.")] string? protocol = null,
        [Description("Optional JSON subscribe payload.")] string body = "{}",
        [Description("Optional headers / metadata.")] Dictionary<string, string>? metadata = null,
        [Description("Sample window in ms; clamped to MaxSubscribeMs (default 30000).")] int? durationMs = null,
        [Description("Keep the subscription open and return its id and a cursor instead of sampling a window; read it with bowire.subscription.read.")] bool follow = false,
        CancellationToken ct = default)
    {
        if (!IsUrlAllowed(url)) return AllowlistDeniedMessage(url);

        // #883 — the window is only clamped from above, and CancelAfter
        // throws for anything below -1 and reads -1 as "never", which
        // would lift the MaxSubscribeMs cap altogether.
        if (durationMs < 0) return "durationMs must not be negative.";

        var (plugin, refusal) = PickThroughPipeline(protocol);
        if (plugin is null) return refusal!;
        // A transport variant (`grpcweb`) also switches the plugin's transport (#1017).
        if (!string.IsNullOrWhiteSpace(protocol))
            metadata = BowireUrlHints.Resolve(protocol.Trim()).WithTransport(metadata);

        if (follow) return Follow(url, plugin.Id, service, method, body, metadata);

        var window = Math.Min(durationMs ?? _options.DefaultSubscribeMs, _options.MaxSubscribeMs);
        var frames = new List<string>();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(window);
        try
        {
            await foreach (var frame in BowireInvocationPipeline.ForLocal(_registry, _services).StreamAsync(
                new BowireInvocation(url, plugin.Id, service, method, [body], metadata), null, cts.Token).ConfigureAwait(false))
            {
                frames.Add(frame.Data);
                if (frames.Count >= _options.MaxSubscribeFrames) break;
            }
        }
        catch (OperationCanceledException) { /* sample window elapsed */ }
        catch (BowireInvocationException ex) when (ex.Failure == BowireInvocationFailure.Canceled) { /* sample window elapsed */ }

        return JsonSerializer.Serialize(new
        {
            protocol = plugin.Id,
            service,
            method,
            frameCount = frames.Count,
            frames,
            durationMs = window,
            truncated = frames.Count >= _options.MaxSubscribeFrames
        }, JsonOpts);
    }

    // #1232 — the subscriptions agents follow; the host's singleton, so one
    // outlives the call that opened it. Tools built without a host keep their own.
    private BowireMcpSubscriptions Subscriptions => _subscriptions ??=
        _services?.GetService(typeof(BowireMcpSubscriptions)) as BowireMcpSubscriptions ?? new BowireMcpSubscriptions();
    private BowireMcpSubscriptions? _subscriptions;

    private string Follow(string url, string protocol, string service, string method, string body, Dictionary<string, string>? metadata)
    {
        var target = new SubscriptionTarget(url, protocol, service, method);
        var id = Subscriptions.Open(
            ct => Frames(BowireInvocationPipeline.ForLocal(_registry, _services).StreamAsync(
                new BowireInvocation(url, protocol, service, method, [body], metadata), null, ct)),
            new SubscriptionLimits(
                Math.Max(1, _options.SubscriptionMaxFrames),
                TimeSpan.FromMilliseconds(Math.Max(1, _options.SubscriptionMaxAgeMs)),
                TimeSpan.FromMilliseconds(Math.Max(1, _options.SubscriptionIdleTimeoutMs)),
                Math.Max(1, _options.MaxSubscriptions)),
            target);
        if (id is null)
            return JsonSerializer.Serialize(new
            {
                error = $"{_options.MaxSubscriptions} subscriptions are open already; close one with bowire.subscription.close, or let an unread one end.",
            }, JsonOpts);
        return JsonSerializer.Serialize(new { subscriptionId = id, cursor = 0, protocol, service, method }, JsonOpts);

        static async IAsyncEnumerable<string> Frames(IAsyncEnumerable<BowireInvocationFrame> stream)
        {
            await foreach (var frame in stream.ConfigureAwait(false)) yield return frame.Data;
        }
    }

    /// <summary>The <c>bowire.subscription.read</c> tool: the frames of a followed subscription after a cursor, optionally waiting for the next one.</summary>
    /// <returns>JSON with the frames, the new cursor and whether the stream is at its head or ended; a clear error for an unknown or ended subscription.</returns>
    [McpServerTool(Name = "bowire.subscription.read")]
    [Description("Read a subscription opened with bowire.subscribe follow: true. Returns the frames after cursor (oldest first, each with its seq number), at most pageSize, and the cursor to pass next. Page with the returned cursor until atHead is true, then pass waitMs to wait for the next frame as it arrives. missed counts frames the server let go of (buffer full or too old) before you read them. ended is true once the stream has stopped; after the last frames the subscription is gone.")]
    public async Task<string> SubscriptionRead(
        [Description("The subscriptionId bowire.subscribe returned.")] string subscriptionId,
        [Description("The cursor from the last read; 0 for the first frame the subscription still holds.")] long cursor = 0,
        [Description("Most frames to return (default 100, at most MaxSubscribeFrames).")] int pageSize = 100,
        [Description("When no frame is after the cursor yet, wait this long in ms for the next one (at most MaxSubscribeMs). 0 returns at once.")] int waitMs = 0,
        CancellationToken ct = default)
    {
        if (cursor < 0) return JsonSerializer.Serialize(new { subscriptionId, error = "cursor must not be negative." }, JsonOpts);
        if (pageSize < 1) return JsonSerializer.Serialize(new { subscriptionId, error = "pageSize must be at least 1." }, JsonOpts);
        if (waitMs < 0) return JsonSerializer.Serialize(new { subscriptionId, error = "waitMs must not be negative." }, JsonOpts);

        var page = await Subscriptions.ReadAsync(subscriptionId ?? "", cursor,
            Math.Min(pageSize, _options.MaxSubscribeFrames),
            TimeSpan.FromMilliseconds(Math.Min(waitMs, _options.MaxSubscribeMs)), ct).ConfigureAwait(false);
        if (page is null) return Gone(subscriptionId);

        return JsonSerializer.Serialize(new
        {
            subscriptionId = page.Id,
            protocol = page.Target.Protocol,
            service = page.Target.Service,
            method = page.Target.Method,
            frames = page.Frames.Select(f => new { seq = f.Seq, receivedAt = f.ReceivedAt, data = f.Data }),
            cursor = page.Cursor,
            atHead = page.AtHead,
            missed = page.Missed,
            ended = page.Ended,
            endReason = page.EndReason,
        }, JsonOpts);
    }

    /// <summary>The <c>bowire.subscription.close</c> tool: ends a followed subscription and stops its stream.</summary>
    /// <returns>JSON saying whether it was open.</returns>
    [McpServerTool(Name = "bowire.subscription.close")]
    [Description("End a subscription opened with bowire.subscribe follow: true and stop its stream.")]
    public async Task<string> SubscriptionClose(
        [Description("The subscriptionId bowire.subscribe returned.")] string subscriptionId)
    {
        return await Subscriptions.CloseAsync(subscriptionId ?? "").ConfigureAwait(false)
            ? JsonSerializer.Serialize(new { subscriptionId, closed = true }, JsonOpts)
            : Gone(subscriptionId);
    }

    private string Gone(string? subscriptionId)
    {
        var why = Subscriptions.WhyGone(subscriptionId ?? "");
        return JsonSerializer.Serialize(new
        {
            subscriptionId,
            error = why is null
                ? $"No subscription '{subscriptionId}' is open. Open one with bowire.subscribe follow: true."
                : $"Subscription '{subscriptionId}' is gone: {why}. Open a new one with bowire.subscribe follow: true.",
        }, JsonOpts);
    }

    /// <summary>The <c>bowire.env.list</c> tool: the environments stored in <c>environments.json</c>.</summary>
    /// <returns>JSON with the file path and the environments (an empty list when the file does not exist), or an error text when it cannot be read.</returns>
    [McpServerTool(Name = "bowire.env.list")]
    [Description("List Bowire environments stored under ~/.bowire/environments.json — names, server URLs, variables.")]
    public static string EnvList()
    {
        var path = BowireConfigPath("environments.json");
        if (!File.Exists(path))
            return JsonSerializer.Serialize(new { path, environments = Array.Empty<object>() }, JsonOpts);
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            return JsonSerializer.Serialize(new { path, environments = doc.RootElement.Clone() }, JsonOpts);
        }
        catch (Exception ex)
        {
            return $"Failed to read environments.json: {ex.Message}";
        }
    }

    /// <summary>The <c>bowire.network.get</c> tool: the effective outbound network settings (proxy, bypass list, CA bundle), where each value came from and what is misconfigured.</summary>
    /// <returns>JSON describing the settings; passwords appear only as their reference.</returns>
    [McpServerTool(Name = "bowire.network.get")]
    [Description("Show how Bowire's outbound connections leave the machine (#680): proxy mode and URL, bypass list, CA bundle, which layer set each value, what is misconfigured, and which protocol plugins can use the proxy. Passwords are shown only as their reference, never the value.")]
    public static string NetworkGet(
        [Description("Workspace id whose override to include; omit for the global settings.")] string? workspaceId = null)
    {
        return JsonSerializer.Serialize(
            Kuestenlogik.Bowire.Endpoints.BowireNetworkEndpoints.Describe(
                string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim()),
            JsonOpts);
    }

    /// <summary>The <c>bowire.cookies.list</c> tool: the cookie jar of each environment, with values masked.</summary>
    /// <returns>JSON with the cookies per environment.</returns>
    [McpServerTool(Name = "bowire.cookies.list")]
    [Description("List the cookie jars (#681): per environment, the cookies Bowire's calls send and keep — domain, path, name, expiry, Secure / HttpOnly / SameSite. Values are credentials and are masked.")]
    public static string CookiesList(
        [Description("Workspace id whose jars to read; omit for the jars kept outside any workspace.")] string? workspaceId = null,
        [Description("Only this environment's jar.")] string? env = null)
    {
        using var scope = string.IsNullOrWhiteSpace(workspaceId) ? null : Kuestenlogik.Bowire.Plugins.BowirePluginSettingsScope.Enter(workspaceId.Trim());
        var envs = string.IsNullOrWhiteSpace(env) ? Kuestenlogik.Bowire.Auth.CookieJar.StoredEnvironments() : [env.Trim()];
        return JsonSerializer.Serialize(envs.Select(e => new
        {
            env = e,
            cookies = Kuestenlogik.Bowire.Auth.CookieJar.Snapshot(e).Select(c => new
            {
                domain = c.Domain, path = c.Path, name = c.Name, value = "***",
                expires = c.Session ? (DateTime?)null : c.Expires.ToUniversalTime(),
                secure = c.Secure, httpOnly = c.HttpOnly, sameSite = c.SameSite, session = c.Session,
            }),
        }), JsonOpts);
    }

    /// <summary>The <c>bowire.cookies.clear</c> tool: clears an environment's cookie jar or one domain in it, after confirmation.</summary>
    /// <returns>JSON: a pending plan with a confirmation token on the first call, the outcome once confirmed.</returns>
    [McpServerTool(Name = "bowire.cookies.clear")]
    [Description("Clear a cookie jar (#681): an environment's whole jar, or one domain in it. Two-step by default: the first call returns { pending, confirmationToken, plan }; re-invoke with confirm=true or pass the token back.")]
    public string CookiesClear(
        [Description("The environment whose jar to clear.")] string env,
        [Description("Only this domain's cookies.")] string? domain = null,
        [Description("Workspace id the jar belongs to; omit for the jars kept outside any workspace.")] string? workspaceId = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null)
    {
        if (string.IsNullOrWhiteSpace(env))
            return JsonSerializer.Serialize(new { cleared = false, error = "env is required." }, JsonOpts);
        var plan = $"Clear {(string.IsNullOrWhiteSpace(domain) ? "every cookie" : $"the cookies of {domain}")} in environment \"{env}\"'s jar"
            + (string.IsNullOrWhiteSpace(workspaceId) ? "." : $" in workspace \"{workspaceId}\".");
        if (TryConfirmOrPark("bowire.cookies.clear", plan, confirm, confirmationToken, out var pendingResponse))
            return pendingResponse!;

        using var scope = string.IsNullOrWhiteSpace(workspaceId) ? null : Kuestenlogik.Bowire.Plugins.BowirePluginSettingsScope.Enter(workspaceId.Trim());
        var jar = Kuestenlogik.Bowire.Auth.CookieJar.For(env.Trim());
        var removed = string.IsNullOrWhiteSpace(domain) ? jar.Clear() : jar.ClearDomain(domain.Trim());
        return JsonSerializer.Serialize(new { cleared = true, removed }, JsonOpts);
    }

    /// <summary>The <c>bowire.record.list</c> tool: id, name, step count and capture time of every recording in <c>recordings.json</c>, without step bodies.</summary>
    /// <returns>JSON with the recording summaries; an empty list when the file does not exist.</returns>
    [McpServerTool(Name = "bowire.record.list")]
    [Description("List Bowire recordings stored under ~/.bowire/recordings.json — id, name, step count, captured at. Step bodies omitted; ask for details via the (planned) record.replay tool.")]
    public static string RecordList()
    {
        var path = BowireConfigPath("recordings.json");
        if (!File.Exists(path))
            return JsonSerializer.Serialize(new { path, recordings = Array.Empty<object>() }, JsonOpts);
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            // On-disk shape is the store's wrapper { "recordings": [ ... ] }
            // and only that (#887): no store writes a bare array, so this
            // reads exactly what bowire://recordings and the workbench read.
            JsonElement array;
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("recordings", out var wrapped)
                && wrapped.ValueKind == JsonValueKind.Array)
            {
                array = wrapped;
            }
            else
            {
                return JsonSerializer.Serialize(new { path, recordings = Array.Empty<object>() }, JsonOpts);
            }

            var summary = new List<object>();
            foreach (var rec in array.EnumerateArray())
            {
                summary.Add(new
                {
                    id = rec.TryGetProperty("id", out var i) ? i.GetString() : null,
                    name = rec.TryGetProperty("name", out var n) ? n.GetString() : null,
                    createdAt = rec.TryGetProperty("createdAt", out var c)
                        ? (c.ValueKind == JsonValueKind.Number ? c.GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture) : c.GetString())
                        : null,
                    stepCount = rec.TryGetProperty("steps", out var s) && s.ValueKind == JsonValueKind.Array ? s.GetArrayLength() : 0
                });
            }
            return JsonSerializer.Serialize(new { path, recordings = summary }, JsonOpts);
        }
        catch (Exception ex)
        {
            return $"Failed to read recordings.json: {ex.Message}";
        }
    }

    // #563 — auth-recording management. Parity with `bowire auth-recording …`
    // and the workbench auth-card picker: the same AuthRecordingStore backs all
    // three surfaces, so a recording captured via MCP is immediately selectable
    // in the UI and resolvable by a running mock.

    /// <summary>The <c>bowire.auth-recording.list</c> tool: the captured auth recordings a mock's auth requirement can name. Credential values are never returned.</summary>
    /// <returns>JSON with the workspace and id, name, scheme and capture time per recording.</returns>
    [McpServerTool(Name = "bowire.auth-recording.list")]
    [Description("List captured auth recordings (credential-free) that a mock's auth requirement can resolve by id. Returns { workspace, recordings: [{ id, name, scheme, capturedAt }] }. The credential value is never returned.")]
    public static string AuthRecordingList(
        [Description("Workspace to list from. Empty = the shared, unscoped store.")] string? workspace = null)
    {
        var recordings = AuthRecordingStore.List(workspace ?? string.Empty, storageRoot: null)
            .Select(r => new { id = r.Id, name = r.Name, scheme = r.Scheme, capturedAt = r.CapturedAt });
        return JsonSerializer.Serialize(new { workspace = workspace ?? string.Empty, recordings }, JsonOpts);
    }

    /// <summary>The <c>bowire.auth-recording.capture</c> tool: stores a credential as a named auth recording, after confirmation. The credential is not echoed back.</summary>
    /// <returns>JSON: a pending plan with a confirmation token on the first call, the stored recording's id once confirmed.</returns>
    [McpServerTool(Name = "bowire.auth-recording.capture")]
    [Description("Store a credential as a named auth recording so a mock's auth requirement can resolve it by id — parity with `bowire auth-recording capture` and the workbench picker. Two-step by default: the first call returns { pending, confirmationToken, plan }; re-invoke with confirm=true or the token to store it. The credential is written to the local store only and is never echoed back.")]
    public string AuthRecordingCapture(
        [Description("Recording id, referenced by a mock's auth.authRecordingId.")] string id,
        [Description("The credential value to store (bearer/basic token or api-key). Written to the local store, never returned.")] string credential,
        [Description("Human label for the picker (default: the id).")] string? name = null,
        [Description("Credential scheme: bearer / basic / apikey. Default bearer.")] string? scheme = null,
        [Description("Header the credential is presented in (default: Authorization).")] string? header = null,
        [Description("Workspace to store under. Empty = the shared, unscoped store.")] string? workspace = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return "bowire.auth-recording.capture: id is required.";
        if (string.IsNullOrEmpty(credential)) return "bowire.auth-recording.capture: credential is required.";

        var effectiveScheme = string.IsNullOrWhiteSpace(scheme) ? "bearer" : scheme;
        var plan = $"Store auth recording '{id}' ({effectiveScheme}) in workspace '{workspace ?? string.Empty}'.";
        if (TryConfirmOrPark("bowire.auth-recording.capture", plan, confirm, confirmationToken, out var pending))
            return pending!;

        var recording = new AuthRecording
        {
            Id = id,
            Name = name,
            Scheme = effectiveScheme,
            Header = header,
            Credential = credential,
            CapturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        try
        {
            AuthRecordingStore.Save(workspace ?? string.Empty, storageRoot: null, recording);
            return JsonSerializer.Serialize(
                new { captured = true, id, scheme = effectiveScheme, workspace = workspace ?? string.Empty }, JsonOpts);
        }
        catch (ArgumentException ex)
        {
            return $"bowire.auth-recording.capture failed: {ex.Message}";
        }
    }

    /// <summary>The <c>bowire.auth-recording.remove</c> tool: deletes a captured auth recording, after confirmation.</summary>
    /// <returns>JSON: a pending plan on the first call, then whether a file was removed.</returns>
    [McpServerTool(Name = "bowire.auth-recording.remove")]
    [Description("Delete a captured auth recording. Idempotent — reports whether a file was removed. Two-step by default (confirm=true or confirmationToken).")]
    public string AuthRecordingRemove(
        [Description("Recording id to remove.")] string id,
        [Description("Workspace the recording is in. Empty = the shared, unscoped store.")] string? workspace = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return "bowire.auth-recording.remove: id is required.";
        var plan = $"Delete auth recording '{id}' from workspace '{workspace ?? string.Empty}'.";
        if (TryConfirmOrPark("bowire.auth-recording.remove", plan, confirm, confirmationToken, out var pending))
            return pending!;
        var removed = AuthRecordingStore.Delete(workspace ?? string.Empty, storageRoot: null, id);
        return JsonSerializer.Serialize(new { removed, id }, JsonOpts);
    }

    /// <summary>
    /// The <c>bowire.learned-methods.forget</c> tool (#1154): forgets a method a
    /// protocol plugin learned from traffic, over the same handler as the
    /// LearnedMethods gRPC service, after confirmation.
    /// </summary>
    /// <returns>JSON: a pending plan on the first call, then the forgotten method; an error text naming what was refused.</returns>
    [McpServerTool(Name = "bowire.learned-methods.forget")]
    [Description("Forget a method a protocol plugin learned from traffic (a Socket.IO event a listen received or an emit sent), for a name the server no longer uses. bowire.discover marks such methods learned. Same checks and errors as POST /api/v1/learned-methods:forget and `bowire forget`. A listen or an emit that sees the name again learns it again. Two-step by default (confirm=true or confirmationToken).")]
    public async Task<string> LearnedMethodsForget(
        [Description("The plugin's protocol id, e.g. socketio.")] string protocol,
        [Description("The server URL the method was learned on, as bowire.discover reported it.")] string serverUrl,
        [Description("The method's service, as bowire.discover listed it.")] string service,
        [Description("The method's name, as bowire.discover listed it.")] string method,
        [Description("The workspace whose learned methods change (bowire://workspaces lists the ids).")] string workspaceId,
        [Description("Optional: a git-backed workspace's checkout (an absolute path).")] string? storageRoot = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null,
        CancellationToken ct = default)
    {
        var plan = $"Forget the learned method {service}/{method} of {protocol} on {serverUrl} in workspace '{workspaceId}'.";
        if (TryConfirmOrPark("bowire.learned-methods.forget", plan, confirm, confirmationToken, out var pending))
            return pending!;

        var request = new Kuestenlogik.Bowire.LearnedMethods.V1.ForgetLearnedMethodRequest
        {
            Protocol = protocol ?? "",
            ServerUrl = serverUrl ?? "",
            Service = service ?? "",
            Method = method ?? "",
            WorkspaceId = workspaceId ?? "",
            StorageRoot = storageRoot ?? "",
        };
        try
        {
            await Kuestenlogik.Bowire.LearnedMethods.LearnedMethodsRpc.ForgetAsync(_registry.Protocols, request, _logger, ct).ConfigureAwait(false);
        }
        catch (Grpc.Core.RpcException ex)
        {
            return "bowire.learned-methods.forget: " + ex.Status.Detail;
        }
        return JsonSerializer.Serialize(new { forgotten = true, protocol, serverUrl, service, method, workspaceId }, JsonOpts);
    }

    /// <summary>The <c>bowire.auth-recording.capture-flow</c> tool: runs an auth flow (outbound HTTP calls) and stores the token it yields as a named auth recording, after confirmation.</summary>
    /// <returns>JSON: a pending plan on the first call, the stored recording once confirmed, or an error when the host cannot run flows.</returns>
    [McpServerTool(Name = "bowire.auth-recording.capture-flow")]
    [Description("Run an auth flow (a scriptable login → token chain) and store the captured token as a named auth recording. Bowire EXECUTES the flow — an outbound HTTP call — so this is two-step by default (confirm=true / confirmationToken). Secrets in the flow are read from {{env.NAME}}, never inlined. Requires a host with flow-capture enabled; returns an error otherwise. Parity with `bowire auth-recording capture --flow` and the workbench's flow-capture.")]
    public async Task<string> AuthRecordingCaptureFlow(
        [Description("Recording id, referenced by a mock's auth.authRecordingId.")] string id,
        [Description("The auth-flow definition as JSON (ordered request steps + a token capture). Same shape as `bowire scan --auth-flow`.")] string flow,
        [Description("Human label for the picker (default: the id).")] string? name = null,
        [Description("Workspace to store under. Empty = the shared, unscoped store.")] string? workspace = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return "bowire.auth-recording.capture-flow: id is required.";
        if (string.IsNullOrWhiteSpace(flow)) return "bowire.auth-recording.capture-flow: flow is required.";
        if (_flowCapturer is null)
            return "bowire.auth-recording.capture-flow: flow-capture is not available on this host — use bowire.auth-recording.capture with a static credential.";

        // Surface WHERE the outbound calls go and that {{env.NAME}} expands from
        // THIS host's environment, so the human confirming an agent-supplied flow
        // can vet it (an unvetted flow could exfiltrate host env secrets to an
        // arbitrary URL).
        var plan = $"Run the auth flow — outbound HTTP to {SummarizeFlowTargets(flow)}, expanding any {{{{env.NAME}}}} from THIS host's environment — and store the captured token as recording '{id}' in workspace '{workspace ?? string.Empty}'.";
        if (TryConfirmOrPark("bowire.auth-recording.capture-flow", plan, confirm, confirmationToken, out var pending))
            return pending!;

        AuthFlowCaptureResult captured;
        try
        {
            captured = await _flowCapturer.CaptureAsync(flow, ct).ConfigureAwait(false);
        }
        catch (AuthFlowCaptureException ex)
        {
            return $"bowire.auth-recording.capture-flow failed: {ex.Message}";
        }

        var recording = new AuthRecording
        {
            Id = id,
            Name = name,
            Scheme = captured.Scheme,
            Header = captured.Header,
            Credential = captured.Credential,
            CapturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        try
        {
            AuthRecordingStore.Save(workspace ?? string.Empty, storageRoot: null, recording);
            return JsonSerializer.Serialize(
                new { captured = true, id, scheme = captured.Scheme, workspace = workspace ?? string.Empty }, JsonOpts);
        }
        catch (ArgumentException ex)
        {
            return $"bowire.auth-recording.capture-flow failed: {ex.Message}";
        }
    }

    // The step URLs an auth flow will hit — surfaced in the confirm plan so the
    // human can see where the outbound calls go before approving.
    private static string SummarizeFlowTargets(string flowJson)
    {
        var hosts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var doc = JsonDocument.Parse(flowJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("steps", out var steps)
                && steps.ValueKind == JsonValueKind.Array)
            {
                foreach (var step in steps.EnumerateArray())
                {
                    if (step.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String)
                    {
                        var url = u.GetString();
                        if (!string.IsNullOrWhiteSpace(url))
                        {
                            hosts.Add(Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                                ? parsed.GetLeftPart(UriPartial.Authority)
                                : url);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Malformed flow — the capture itself will fail cleanly; the plan just
            // can't enumerate targets.
        }
        return hosts.Count == 0 ? "(no step URLs found)" : string.Join(", ", hosts);
    }

    /// <summary>The <c>bowire.har.import</c> tool: converts a HAR 1.2 file into a Bowire recording, optionally stripping credential headers.</summary>
    /// <returns>JSON summary with recording id and step count, plus the recording itself unless it was written to a file.</returns>
    [McpServerTool(Name = "bowire.har.import")]
    [Description("Convert a HAR 1.2 trace into a Bowire recording. Reads the HAR file at `harPath`, optionally writes the recording JSON to `outPath` (use \"-\" or omit to return the JSON inline), and returns a summary { recordingId, stepCount, authHeaders, redacted, outPath?, recording? }. Set `redactSecrets` to strip credential headers (Authorization, Cookie, X-Api-Key, …) before import. Pair with bowire.mock.start { recording: <outPath> } to serve the trace back.")]
    public static async Task<string> HarImport(
        [Description("Path to a HAR 1.2 document on disk.")] string harPath,
        [Description("Optional output path for the resulting recording JSON. Use \"-\" or omit to return the recording inline in the response.")] string? outPath = null,
        [Description("Optional recording name. Defaults to the HAR's creator name or \"Imported HAR\".")] string? name = null,
        [Description("When true, strip credential-bearing header values (Authorization, Cookie, X-Api-Key, …) before import so live tokens/cookies aren't persisted. Default false.")] bool redactSecrets = false)
    {
        if (string.IsNullOrWhiteSpace(harPath))
            return "bowire.har.import: harPath is required.";
        if (!File.Exists(harPath))
            return $"bowire.har.import: HAR file not found at {harPath}.";

        BowireRecording recording;
        IReadOnlyList<string> authHeaders;
        try
        {
            var content = await File.ReadAllTextAsync(harPath).ConfigureAwait(false);
            authHeaders = BowireHarConverter.DetectAuthHeaders(content);
            recording = BowireHarConverter.Convert(content, name, redactSecrets);
        }
        catch (BowireHarImportException ex)
        {
            return $"bowire.har.import: HAR import failed — {ex.Message}";
        }
        catch (Exception ex)
        {
            return $"bowire.har.import: unexpected failure — {ex.Message}";
        }

        var recordingJson = JsonSerializer.Serialize(recording, JsonOpts);
        if (string.IsNullOrEmpty(outPath) || outPath == "-")
        {
            return JsonSerializer.Serialize(new
            {
                recordingId = recording.Id,
                stepCount = recording.Steps.Count,
                authHeaders,
                redacted = redactSecrets,
                recording = JsonDocument.Parse(recordingJson).RootElement
            }, JsonOpts);
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(outPath, recordingJson).ConfigureAwait(false);

        return JsonSerializer.Serialize(new
        {
            recordingId = recording.Id,
            stepCount = recording.Steps.Count,
            authHeaders,
            redacted = redactSecrets,
            outPath = Path.GetFullPath(outPath)
        }, JsonOpts);
    }

    /// <summary>The <c>bowire.import</c> tool: imports an Insomnia, Yaak or Bruno export or <c>.http</c> files into Bowire collections and environments.</summary>
    /// <returns>JSON with the detected format, collections, environments and a report of what was approximated, skipped or holds clear-text credentials.</returns>
    [McpServerTool(Name = "bowire.import")]
    [Description("Import an Insomnia export (v4 JSON/YAML or v5 YAML), a Yaak export (JSON), a Bruno collection (a directory of .bru files or OpenCollection YAML, or a bundled OpenCollection file) or .http files (one file, or a directory of them with http-client.env.json) into Bowire collections and environments (#674). Returns { format, collections, environments, report } where report lists what was approximated or skipped and which credentials sit in clear text. With `outPath`, also writes a .bww workspace file the workbench or `bowire workspace import` reads.")]
    public static async Task<string> Import(
        [Description("Path to an export file, or to a collection directory (Bruno, or .http files).")] string path,
        [Description("Optional: skip sniffing — insomnia, bruno, opencollection or http.")] string? format = null,
        [Description("Optional collection name when the source has none.")] string? name = null,
        [Description("Optional path for a .bww workspace file.")] string? outPath = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "bowire.import: path is required.";
        var request = new Kuestenlogik.Bowire.Interop.V1.ImportCollectionRequest { Format = format ?? "", Name = name ?? "" };
        Kuestenlogik.Bowire.Interop.V1.ImportCollectionResponse result;
        try
        {
            request.Files.Add(await Kuestenlogik.Bowire.Interop.InteropSources.ReadAsync(path).ConfigureAwait(false));
            result = Kuestenlogik.Bowire.Interop.InteropRpc.ImportCollection(request);
        }
        catch (FileNotFoundException)
        {
            return $"bowire.import: {path} does not exist.";
        }
        catch (Grpc.Core.RpcException ex)
        {
            return "bowire.import: " + ex.Status.Detail;
        }

        string? written = null;
        if (!string.IsNullOrWhiteSpace(outPath))
        {
            var workspaceName = name ?? result.Collections.FirstOrDefault()?.Name ?? "Imported";
            written = Path.GetFullPath(outPath);
            await File.WriteAllTextAsync(written, Kuestenlogik.Bowire.Interop.BowireWorkspaceJson.ToWorkspaceFile(result, workspaceName)).ConfigureAwait(false);
        }
        var json = Google.Protobuf.JsonFormatter.Default.Format(result);
        return written is null ? json : JsonSerializer.Serialize(new { outPath = written, result = JsonDocument.Parse(json).RootElement }, JsonOpts);
    }

    /// <summary>The <c>bowire.export.http</c> tool: writes Bowire collections as a <c>.http</c> file plus <c>http-client.env.json</c>. Secrets are never written.</summary>
    /// <returns>JSON with the <c>.http</c> text, the environment JSON and a report.</returns>
    [McpServerTool(Name = "bowire.export.http")]
    [Description("Write Bowire collections as a .http file the IDEs run (Rider, IntelliJ, Visual Studio 2022, VS Code REST Client) plus http-client.env.json (#673). Reads a .bww workspace file, a workspace's collections.json or an array of collections. Secrets are never written: {{secret.x}} references become names to fill into http-client.private.env.json. Returns { http, envJson, report }.")]
    public static async Task<string> ExportHttp(
        [Description("Path to a .bww workspace file, a collections.json, or an array of collections.")] string path,
        [Description("Optional: jetbrains (default) or vscode.")] string? dialect = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "bowire.export.http: path is required.";
        if (!File.Exists(path)) return $"bowire.export.http: {path} does not exist.";
        try
        {
            var (collections, environments) = Kuestenlogik.Bowire.Interop.BowireWorkspaceJson.Read(await File.ReadAllTextAsync(path).ConfigureAwait(false));
            var request = new Kuestenlogik.Bowire.Interop.V1.ExportHttpRequest { Dialect = dialect ?? "" };
            request.Collections.Add(collections);
            request.Environments.Add(environments);
            return Google.Protobuf.JsonFormatter.Default.Format(Kuestenlogik.Bowire.Interop.InteropRpc.ExportHttp(request));
        }
        catch (Kuestenlogik.Bowire.Interop.InteropFormatException ex)
        {
            return "bowire.export.http: " + ex.Message;
        }
        catch (Grpc.Core.RpcException ex)
        {
            return "bowire.export.http: " + ex.Status.Detail;
        }
    }

    /// <summary>The <c>bowire.assert</c> tool: appends an assertion (<c>path</c>, <c>op</c>, <c>expected</c>) to one step of a recording on disk.</summary>
    /// <returns>JSON with the new assertion's id and the step it was attached to, or an error text naming what was wrong.</returns>
    [McpServerTool(Name = "bowire.assert")]
    [Description("Append a test assertion onto a step inside an on-disk recording. Targets either ~/.bowire/recordings.json (when recordingId is set) or the supplied recordingPath. The assertion shape matches the Newman-style probe Bowire runs after replay: { path, op, expected }. Supported ops: eq, ne, gt, gte, lt, lte, contains, matches, exists, notexists, type. Use path=\"status\" to assert on the HTTP/gRPC status name; otherwise path is a JSONPath rooted at the response body. Returns the assertion id + the step it was attached to.")]
    public static async Task<string> Assert(
        [Description("0-based index of the step inside the recording.")] int stepIndex,
        [Description("Assertion path. Use \"status\" for the status-name slot, or a JSONPath like \"$.users[0].id\" for a response field.")] string path,
        [Description("Operator: eq, ne, gt, gte, lt, lte, contains, matches, exists, notexists, type.")] string op,
        [Description("Expected value. For exists / notexists / type the value semantics are op-specific (type takes a string like \"number\").")] JsonElement expected,
        [Description("Recording id to target — looked up inside ~/.bowire/recordings.json. Mutually exclusive with recordingPath.")] string? recordingId = null,
        [Description("Path to a stand-alone recording JSON file to mutate. Mutually exclusive with recordingId.")] string? recordingPath = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "bowire.assert: path is required (use \"status\" or a JSONPath).";
        if (string.IsNullOrWhiteSpace(op))
            return "bowire.assert: op is required.";

        if (!IsKnownAssertOp(op))
            return $"bowire.assert: unknown op \"{op}\". Supported: {string.Join(", ", KnownAssertOps)}.";

        var hasId = !string.IsNullOrWhiteSpace(recordingId);
        var hasPath = !string.IsNullOrWhiteSpace(recordingPath);
        if (hasId == hasPath)
            return "bowire.assert: provide exactly one of recordingId or recordingPath.";

        // Resolve the target file + recording — defaults to the
        // ~/.bowire/recordings.json wrapper, but a stand-alone recording
        // path is also legal (HAR imports + the CLI all write to that
        // shape).
        var targetFile = hasPath ? Path.GetFullPath(recordingPath!) : BowireConfigPath("recordings.json");
        if (!File.Exists(targetFile))
            return $"bowire.assert: file not found at {targetFile}.";

        JsonNode? root;
        try
        {
            var content = await File.ReadAllTextAsync(targetFile).ConfigureAwait(false);
            root = JsonNode.Parse(content);
        }
        catch (Exception ex)
        {
            return $"bowire.assert: failed to parse {targetFile} — {ex.Message}";
        }

        // Locate the recording node we'll mutate. Either the bare
        // recording (when the file is one recording) or the wrapper's
        // entry under "recordings".
        JsonNode? recording = null;
        if (hasPath)
        {
            recording = root;
        }
        else if (root?["recordings"] is JsonArray arr)
        {
            foreach (var r in arr)
            {
                if (r?["id"]?.GetValue<string>() == recordingId)
                {
                    recording = r;
                    break;
                }
            }
        }

        if (recording is null)
            return hasId
                ? $"bowire.assert: no recording with id \"{recordingId}\" in {targetFile}."
                : $"bowire.assert: {targetFile} is not a recording document.";

        if (recording["steps"] is not JsonArray steps)
            return "bowire.assert: target recording has no \"steps\" array.";
        if (stepIndex < 0 || stepIndex >= steps.Count)
            return $"bowire.assert: stepIndex {stepIndex} is out of range (recording has {steps.Count} step{(steps.Count == 1 ? "" : "s")}).";

        // The step's assertions array gets created on first call. The id
        // format mirrors the workbench's nextTestId() in test-assertions.js
        // so a recording exported from the workbench and one mutated via
        // MCP look indistinguishable downstream.
        var step = steps[stepIndex]!;
        if (step["assertions"] is not JsonArray assertions)
        {
            assertions = new JsonArray();
            step["assertions"] = assertions;
        }

        var assertionId = $"t_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}_{Guid.NewGuid().ToString("N")[..4]}";
        var assertion = new JsonObject
        {
            ["id"] = assertionId,
            ["path"] = path,
            ["op"] = op,
            // Clone via re-parse so the JsonElement we received from MCP
            // is detached from its owning document and safely embeddable
            // inside the JsonNode tree.
            ["expected"] = JsonNode.Parse(expected.GetRawText())
        };
        assertions.Add(assertion);

        try
        {
            await File.WriteAllTextAsync(targetFile,
                root!.ToJsonString(new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            return $"bowire.assert: failed to write {targetFile} — {ex.Message}";
        }

        return JsonSerializer.Serialize(new
        {
            assertionId,
            stepIndex,
            stepId = step["id"]?.GetValue<string>(),
            recordingId = hasId ? recordingId : recording["id"]?.GetValue<string>(),
            file = targetFile,
            assertionCount = assertions.Count
        }, JsonOpts);
    }

    /// <summary>The <c>bowire.allowlist.permit</c> tool: adds a URL to the session's allowlist and to <c>typed-urls.json</c>.</summary>
    /// <returns>JSON saying whether the URL was new and how long the allowlist now is.</returns>
    [McpServerTool(Name = "bowire.allowlist.permit")]
    [Description("Record that a URL is now allowed for bowire.invoke / bowire.subscribe — appends to ~/.bowire/typed-urls.json (the same file --allow-invoke seeds from) and adds the URL to the in-memory allowlist for the rest of this session. Use to surface \"the user just typed this URL into the workbench\" without re-reading the file. Returns whether the URL was new + the resulting list size.")]
    public string AllowlistPermit(
        [Description("Server URL to allow.")] string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return "bowire.allowlist.permit: url is required.";

        bool addedToFile = false;
        try { addedToFile = BowireMcpTypedUrlStore.Add(url); }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Couldn't persist typed-url addition; in-memory allowlist still updated.");
        }

        bool addedToMemory = false;
        if (!_options.AllowedServerUrls.Any(u => string.Equals(u, url, StringComparison.OrdinalIgnoreCase)))
        {
            _options.AllowedServerUrls.Add(url);
            addedToMemory = true;
        }

        return JsonSerializer.Serialize(new
        {
            url,
            addedToFile,
            addedToMemory,
            allowlistSize = _options.AllowedServerUrls.Count
        }, JsonOpts);
    }

    /// <summary>The <c>bowire.mock.start</c> tool as it was before <c>mockConfig</c> (#1097); kept for compiled callers.</summary>
    public Task<string> MockStart(
        string? recording, string? schema, string? grpcSchema, string? graphqlSchema,
        int port, string host, bool confirm, string? confirmationToken, McpServer? server, CancellationToken ct) =>
        MockStart(recording, schema, grpcSchema, graphqlSchema, mockConfig: null, deriveBuckets: false,
            port, host, confirm, confirmationToken, server, ct);

    /// <summary>The <c>bowire.mock.start</c> tool: starts a local mock server from a recording, a schema or a mock configuration, after confirmation.</summary>
    /// <returns>JSON: a pending plan on the first call, then the mock's handle, port and URL for <c>bowire.mock.stop</c>.</returns>
    [McpServerTool(Name = "bowire.mock.start")]
    [Description("Spin up a local Bowire mock server that replays a recording (or synthesises responses from a schema). `mockConfig` refines it with a mock configuration (field overrides, rules, data buckets and CRUD routes); a configuration with CRUD routes is a mock on its own, with no recording or schema. Returns a handle the agent uses with bowire.mock.stop. Multiple mocks can run concurrently on different ports. Two-step by default (controlled by RequireConfirmationForMutations): the first call returns { pending: true, confirmationToken, plan }; re-invoke with confirm=true or pass the token back as confirmationToken to actually start the mock.")]
    public async Task<string> MockStart(
        [Description("Path to a Bowire recording JSON.")] string? recording = null,
        [Description("Path to an OpenAPI 3 document for schema-only mocks.")] string? schema = null,
        [Description("Path to a protobuf FileDescriptorSet (.pb).")] string? grpcSchema = null,
        [Description("Path to a GraphQL SDL file.")] string? graphqlSchema = null,
        [Description("Path to a mock-configuration JSON (the file `bowire mock --mock-config` takes): field overrides, rules, data buckets and CRUD routes.")] string? mockConfig = null,
        [Description("With `schema` (OpenAPI): derive a bucket and a CRUD route for every resource the schema makes obvious — a collection path and an item path under it with an id parameter, over the same shape — seeded with records of that shape. Buckets and routes in mockConfig win on a name or path.")] bool deriveBuckets = false,
        [Description("Listen port. 0 picks an OS-assigned port.")] int port = 0,
        [Description("Listen host. Default 'localhost'.")] string host = "localhost",
        [Description("Skip the pending-confirmation step. Equivalent to passing the confirmationToken from a prior call.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call. Either this or confirm=true is required when RequireConfirmationForMutations is enabled.")] string? confirmationToken = null,
        McpServer? server = null,
        CancellationToken ct = default)
    {
        // #1097 — read and check the configuration before anything is parked or started.
        MockConfiguration? config = null;
        if (!string.IsNullOrEmpty(mockConfig))
        {
            try
            {
                config = MockConfiguration.Parse(await File.ReadAllTextAsync(mockConfig, ct).ConfigureAwait(false));
                MockHandler.ValidateData(config);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return $"bowire.mock.start: mockConfig: {ex.Message}";
            }
        }

        // #1103 — the configuration's auth block guards the mock as in the workbench.
        MockAuthGate authGate;
        try
        {
            authGate = MockAuthGate.FromConfiguration(config, _mockSources?.AuthRecordings, workspaceId: null);
        }
        catch (InvalidOperationException ex)
        {
            return $"bowire.mock.start: mockConfig: {ex.Message}";
        }

        var sources = new[] { recording, schema, grpcSchema, graphqlSchema }.Count(s => !string.IsNullOrEmpty(s));
        var crudOnly = sources == 0 && config is { CrudRoutes.Count: > 0 };
        if (sources != 1 && !crudOnly)
            return sources == 0
                ? "bowire.mock.start: provide exactly one of recording / schema / grpcSchema / graphqlSchema, or a mockConfig with CRUD routes."
                : "bowire.mock.start: recording / schema / grpcSchema / graphqlSchema are mutually exclusive — pick one.";
        var source = recording ?? schema ?? grpcSchema ?? graphqlSchema ?? mockConfig;
        if (deriveBuckets && string.IsNullOrEmpty(schema))
            return "bowire.mock.start: deriveBuckets reads the resources of an OpenAPI schema; pass it with `schema`.";

        // Confirmation gate. When the option is off the call falls
        // through unchanged (parity with the pre-#37 behaviour); when
        // on, the first call parks a plan and asks for a second-step
        // confirmation.
        var plan = sources == 1 && config is not null
            ? $"Start a mock server on {host}:{port} backed by {source}, refined by {mockConfig}."
            : $"Start a mock server on {host}:{port} backed by {source}.";
        if (await ConfirmOrParkAsync(server, "bowire.mock.start", plan, confirm, confirmationToken, ct).ConfigureAwait(false) is { } pendingResponse)
            return pendingResponse;

        var options = new MockServerOptions
        {
            RecordingPath = recording,
            SchemaPath = schema,
            GrpcSchemaPath = grpcSchema,
            GraphQlSchemaPath = graphqlSchema,
            SchemaSources = _mockSources?.SchemaSources ?? [],
            LiveSchemaHandlers = _mockSources?.LiveSchemaHandlers ?? [],
            HostingExtensions = _mockSources?.HostingExtensions ?? [],
            MockConfig = config,
            AuthGate = authGate,
            MockConfigPath = config is null ? null : Path.GetFullPath(mockConfig!),
            DeriveBuckets = deriveBuckets,
            Port = port,
            Host = host
        };

        try
        {
            var mock = await MockServer.StartAsync(options, ct).ConfigureAwait(false);
            var handle = _mockHandles.Register(mock);
            return JsonSerializer.Serialize(new
            {
                handle,
                port = mock.Port,
                host,
                url = $"http://{host}:{mock.Port}",
                source,
                crudRoutes = mock.Handler?.CrudRoutes?.Describe().Select(r => r.Path).ToArray()
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Mock server start failed");
            return $"bowire.mock.start failed: {ex.Message}";
        }
    }

    /// <summary>The <c>bowire.mock.data</c> tool: reads and changes the data buckets and CRUD routes of a running mock that was started with a mock configuration.</summary>
    /// <returns>The action's result as JSON, or an error text when the handle, bucket or content is not valid.</returns>
    [McpServerTool(Name = "bowire.mock.data")]
    [Description("Read and change the data of a mock started by bowire.mock.start with a mockConfig, so a test starts from a known state. action: `buckets` (list with id property, kind and count), `get` (a bucket's content), `set` (replace a bucket's content with `content`, a JSON array of records or one object, as the bucket holds), `reset` (one bucket back to its seed), `reset-all`, `routes` (CRUD routes and whether each is on), `enable-route` / `disable-route` (by `path`; a route that is off lets its requests go on to the recording or schema), `reload` (read the configuration file's buckets and routes again; unchanged buckets keep their data).")]
    public async Task<string> MockData(
        [Description("Handle returned by bowire.mock.start.")] string handle,
        [Description("buckets, get, set, reset, reset-all, routes, enable-route, disable-route or reload.")] string action,
        [Description("The bucket, for get, set and reset.")] string? bucket = null,
        [Description("The new content for set: a JSON array of records, or one JSON object for an object bucket.")] string? content = null,
        [Description("The route's path, for enable-route and disable-route.")] string? path = null,
        CancellationToken ct = default)
    {
        if (!_mockHandles.TryGet(handle, out var mock) || mock?.Handler is not { } handler)
            return $"bowire.mock.data: no running mock with handle '{handle}'.";
        var store = handler.Buckets;
        object Buckets() => new { buckets = store?.Describe() ?? [] };
        object Routes() => new { routes = handler.CrudRoutes?.Describe() ?? [] };
        string NoBucket() => $"bowire.mock.data: no bucket named '{bucket}'.";

        switch (action)
        {
            case "buckets":
                return JsonSerializer.Serialize(Buckets(), JsonOpts);
            case "routes":
                return JsonSerializer.Serialize(Routes(), JsonOpts);
            case "get":
                return store?.Read(bucket ?? "") is { } current ? current.ToJsonString() : NoBucket();
            case "set":
            {
                if (store is null || !store.Contains(bucket ?? "")) return NoBucket();
                JsonNode? node;
                try { node = JsonNode.Parse(content ?? ""); }
                catch (JsonException ex) { return "bowire.mock.data: content is not JSON: " + ex.Message; }
                if (node is null) return "bowire.mock.data: set needs content.";
                try { store.Write(bucket!, node); }
                catch (ArgumentException ex) { return "bowire.mock.data: " + ex.Message; }
                return store.Read(bucket!)!.ToJsonString();
            }
            case "reset":
                return store is not null && store.Reset(bucket ?? "") ? store.Read(bucket!)!.ToJsonString() : NoBucket();
            case "reset-all":
                store?.ResetAll();
                return JsonSerializer.Serialize(Buckets(), JsonOpts);
            case "enable-route":
            case "disable-route":
                if (handler.CrudRoutes is not { } routes || !routes.SetEnabled(path ?? "", action == "enable-route"))
                    return $"bowire.mock.data: no CRUD route on '{path}'.";
                return JsonSerializer.Serialize(Routes(), JsonOpts);
            case "reload":
                try
                {
                    if (!await handler.ReloadDataAsync(ct).ConfigureAwait(false))
                        return "bowire.mock.data: this mock was not started with a mockConfig, so there is nothing to reload.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
                {
                    return "bowire.mock.data: the configuration was not reloaded: " + ex.Message;
                }
                store = handler.Buckets;
                return JsonSerializer.Serialize(new { buckets = store?.Describe() ?? [], routes = handler.CrudRoutes?.Describe() ?? [] }, JsonOpts);
            default:
                return $"bowire.mock.data: unknown action '{action}'. Use buckets, get, set, reset, reset-all, routes, enable-route, disable-route or reload.";
        }
    }

    /// <summary>The <c>bowire.mock.stop</c> tool: stops a mock server by handle.</summary>
    /// <returns>JSON saying whether a running mock was stopped; <c>false</c> for an unknown or already stopped handle.</returns>
    [McpServerTool(Name = "bowire.mock.stop")]
    [Description("Stop a mock server previously started by bowire.mock.start. Idempotent — returns false if the handle is unknown or already stopped.")]
    public async Task<string> MockStop(
        [Description("Handle returned by bowire.mock.start.")] string handle)
    {
        var stopped = await _mockHandles.RemoveAndDisposeAsync(handle).ConfigureAwait(false);
        return JsonSerializer.Serialize(new { handle, stopped }, JsonOpts);
    }

    /// <summary>The <c>bowire.mock.list</c> tool: the running mock servers started through <c>bowire.mock.start</c>.</summary>
    /// <returns>JSON with handle, port and connect URL per mock.</returns>
    [McpServerTool(Name = "bowire.mock.list")]
    [Description("List currently running mock servers spawned via bowire.mock.start. Includes handle, port, and a connect URL per mock.")]
    public string MockList()
    {
        var snapshot = _mockHandles.Snapshot();
        var entries = snapshot.Select(kvp => new
        {
            handle = kvp.Key,
            port = kvp.Value.Port,
            transportPorts = kvp.Value.TransportPorts.Count > 0 ? kvp.Value.TransportPorts : null,
            url = $"http://localhost:{kvp.Value.Port}"
        }).ToArray();
        return JsonSerializer.Serialize(new { count = entries.Length, mocks = entries }, JsonOpts);
    }

    /// <summary>The <c>bowire.record.start</c> tool: opens the process's server-side recording session in capture, proxy or replay mode, after confirmation.</summary>
    /// <returns>JSON: a pending plan on the first call, then the session state, or an error when a session is already open.</returns>
    [McpServerTool(Name = "bowire.record.start")]
    [Description("Begin a new server-side recording (#285). Subsequent capture-mode invocations on the same workspace land in the buffer until bowire.record.stop. Two-step by default: the first call returns { pending, confirmationToken, plan }; re-invoke with confirm=true or pass the token back. Mode: capture (default, record live invokes), proxy (record proxied flows), replay (drive replay from a pre-existing recording). One active session per process — start fails with a 409-equivalent message when a session is already open.")]
    public async Task<string> RecordStart(
        [Description("Workspace id the recording is scoped under. Empty string accepted for legacy unscoped workspaces.")] string? workspaceId = null,
        [Description("Mode: capture, proxy, or replay. Default capture.")] string? mode = null,
        [Description("Optional human-readable recording name. Defaults to \"Untitled recording\".")] string? name = null,
        [Description("Optional pre-existing recording id (replay scenarios). When null, a fresh rec_* id is generated.")] string? recordingId = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null,
        McpServer? server = null,
        CancellationToken ct = default)
    {
        var resolvedMode = ParseMode(mode);
        var plan = $"Start a {ModeWireName(resolvedMode)} recording named \"{name ?? "Untitled recording"}\" on workspace \"{workspaceId ?? "(unscoped)"}\".";
        if (await ConfirmOrParkAsync(server, "bowire.record.start", plan, confirm, confirmationToken, ct).ConfigureAwait(false) is { } pendingResponse)
            return pendingResponse;

        try
        {
            var state = _recordingSession.Start(
                workspaceId: workspaceId ?? string.Empty,
                mode: resolvedMode,
                name: name,
                recordingId: recordingId);
            return JsonSerializer.Serialize(new
            {
                started = true,
                recordingId = state.RecordingId,
                workspaceId = state.WorkspaceId,
                mode = ModeWireName(state.Mode),
                name = state.Name,
                startedAt = state.StartedAt,
            }, JsonOpts);
        }
        catch (InvalidOperationException ex)
        {
            return JsonSerializer.Serialize(new
            {
                started = false,
                error = ex.Message,
            }, JsonOpts);
        }
    }

    /// <summary>The <c>bowire.record.stop</c> tool: closes the active recording session and writes its steps to <c>recordings.json</c>, after confirmation.</summary>
    /// <returns>JSON with the recording id and step count, or <c>stopped: false</c> with a reason when no session is open or the store file is unusable; in that case the session stays open.</returns>
    [McpServerTool(Name = "bowire.record.stop")]
    [Description("Stop the active server-side recording (#285) and flush the buffer into ~/.bowire/recordings.json. Returns { stopped, recordingId, stepCount }. When that file is not a {\"recordings\":[…]} store the call is refused and the session stays open. Idempotent — returns { stopped: false, reason: \"no-active-session\" } when no session is open. Two-step by default; pass confirm=true to skip the confirmation gate.")]
    public string RecordStop(
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null)
    {
        var plan = "Stop the active server-side recording and persist it to ~/.bowire/recordings.json.";
        if (TryConfirmOrPark("bowire.record.stop", plan, confirm, confirmationToken, out var pendingResponse))
            return pendingResponse!;

        // #882 — Stop closes the session before the flush runs, so a store
        // the flush cannot append to would cost the captured steps. Check it
        // first and leave the session open until the file is fixed.
        if (_recordingSession.Active is not null)
        {
            try { _ = LoadRecordingsStore(BowireConfigPath("recordings.json")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return JsonSerializer.Serialize(new
                {
                    stopped = false,
                    error = $"{ex.Message} The session stays open; fix or move the file and stop again.",
                }, JsonOpts);
            }
        }

        try
        {
            var recording = _recordingSession.Stop(flush: PersistRecording);
            if (recording is null)
            {
                return JsonSerializer.Serialize(new
                {
                    stopped = false,
                    reason = "no-active-session",
                }, JsonOpts);
            }
            return JsonSerializer.Serialize(new
            {
                stopped = true,
                recordingId = recording.Id,
                stepCount = recording.Steps.Count,
                name = recording.Name,
            }, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "bowire.record.stop failed");
            return JsonSerializer.Serialize(new
            {
                stopped = false,
                error = ex.Message,
            }, JsonOpts);
        }
    }

    /// <summary>The <c>bowire.record.replay</c> tool: switches the recording session to replay a recording, opening a session when none is open, after confirmation.</summary>
    /// <returns>JSON with the resulting session state, or a refusal when the open session belongs to another recording.</returns>
    [McpServerTool(Name = "bowire.record.replay")]
    [Description("Switch the active server-side recording session into replay mode for the given recording id (#285); a session that belongs to another recording is left alone and the call is refused. When no session is open, opens a fresh one bound to the supplied recording id so the workbench can drive replay. Returns the resulting session state. Two-step by default; pass confirm=true to skip the confirmation gate.")]
    public string RecordReplay(
        [Description("Workspace id the replay is scoped under.")] string? workspaceId = null,
        [Description("Recording id to replay (from bowire.record.list).")] string? recordingId = null,
        [Description("Skip the pending-confirmation step.")] bool confirm = false,
        [Description("Confirmation token returned by a prior pending call.")] string? confirmationToken = null)
    {
        if (string.IsNullOrWhiteSpace(recordingId))
        {
            return JsonSerializer.Serialize(new
            {
                replaying = false,
                error = "recordingId is required.",
            }, JsonOpts);
        }

        var plan = $"Replay recording \"{recordingId}\" on workspace \"{workspaceId ?? "(unscoped)"}\".";
        if (TryConfirmOrPark("bowire.record.replay", plan, confirm, confirmationToken, out var pendingResponse))
            return pendingResponse!;

        try
        {
            BowireRecordingSessionState state;
            var active = _recordingSession.Active;
            if (active is null)
            {
                state = _recordingSession.Start(
                    workspaceId: workspaceId ?? string.Empty,
                    mode: BowireRecordingMode.Replay,
                    name: $"Replay of {recordingId}",
                    recordingId: recordingId);
            }
            else if (string.Equals(active.RecordingId, recordingId, StringComparison.Ordinal))
            {
                state = _recordingSession.SwitchToReplay();
            }
            else
            {
                // #879 — switching the active session would replay its
                // recording, not the one asked for, while answering
                // "replaying" as if it were.
                return JsonSerializer.Serialize(new
                {
                    replaying = false,
                    error = $"A session for recording \"{active.RecordingId}\" is active; stop it with bowire.record.stop before replaying \"{recordingId}\".",
                }, JsonOpts);
            }
            return JsonSerializer.Serialize(new
            {
                replaying = true,
                recordingId = state.RecordingId,
                workspaceId = state.WorkspaceId,
                mode = ModeWireName(state.Mode),
            }, JsonOpts);
        }
        catch (InvalidOperationException ex)
        {
            return JsonSerializer.Serialize(new
            {
                replaying = false,
                error = ex.Message,
            }, JsonOpts);
        }
    }

    /// <summary>
    /// Parse the <c>mode</c> argument from the MCP tool surface. Accepts
    /// the three documented strings + any casing; falls back to Capture
    /// for null/empty/unknown so a typo doesn't park a session in a
    /// surprising mode.
    /// </summary>
    internal static BowireRecordingMode ParseMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode)) return BowireRecordingMode.Capture;
        var trimmed = mode.Trim();
        if (string.Equals(trimmed, "proxy", StringComparison.OrdinalIgnoreCase)) return BowireRecordingMode.Proxy;
        if (string.Equals(trimmed, "replay", StringComparison.OrdinalIgnoreCase)) return BowireRecordingMode.Replay;
        return BowireRecordingMode.Capture;
    }

    /// <summary>
    /// Wire-form name for a mode enum value. Used in tool responses + the
    /// plan strings the confirmation gate echoes back. Kept as a tiny
    /// table instead of <c>ToString().ToLowerInvariant()</c> so the
    /// names are stable (a future rename of the enum case doesn't break
    /// the tool wire contract) and so CA1308 (which discourages
    /// ToLowerInvariant) is satisfied.
    /// </summary>
    internal static string ModeWireName(BowireRecordingMode mode) => mode switch
    {
        BowireRecordingMode.Capture => "capture",
        BowireRecordingMode.Proxy => "proxy",
        BowireRecordingMode.Replay => "replay",
        _ => "capture",
    };

    /// <summary>
    /// Flush sink for <see cref="RecordStop"/>: append the stopped
    /// recording into the <c>~/.bowire/recordings.json</c> wrapper file
    /// so it shows up alongside the workbench-captured recordings.
    /// Failures are swallowed — the session has already closed; a disk
    /// hiccup can't unwind that, and the recording is still returned to
    /// the agent in the tool response.
    /// </summary>
    private BowireRecording PersistRecording(BowireRecording recording)
    {
        try
        {
            var path = BowireConfigPath("recordings.json");
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            var root = LoadRecordingsStore(path);
            var serialized = JsonSerializer.Serialize(recording, JsonOpts);
            ((JsonArray)root["recordings"]!).Add(JsonNode.Parse(serialized));

            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Recording flush to {Path} failed", BowireConfigPath("recordings.json"));
            }
        }
        return recording;
    }

    /// <summary>
    /// The <c>recordings.json</c> store at <paramref name="path"/>, or an
    /// empty <c>{ "recordings": [] }</c> when there is none yet.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// The file is not a <c>{ "recordings": [ … ] }</c> document — a bare
    /// array, another shape, or not JSON at all (#882). Writing to it would
    /// either fail or replace what it holds, so it is left alone.
    /// </exception>
    private static JsonObject LoadRecordingsStore(string path)
    {
        if (!File.Exists(path)) return new JsonObject { ["recordings"] = new JsonArray() };

        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(path)); }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path} is not valid JSON.", ex);
        }
        if (root is not JsonObject store)
            throw new InvalidDataException($"{path} is not a {{\"recordings\":[…]}} document.");
        store["recordings"] ??= new JsonArray();
        if (store["recordings"] is not JsonArray)
            throw new InvalidDataException($"{path} has a \"recordings\" member that is not an array.");
        return store;
    }

    /// <summary>The <c>bowire.allowlist.show</c> tool: the URLs <c>bowire.invoke</c> and <c>bowire.subscribe</c> may call, and the settings that filled the list.</summary>
    /// <returns>JSON with the allowed URLs and the seeding toggles.</returns>
    [McpServerTool(Name = "bowire.allowlist.show")]
    [Description("Diagnostic: show the URLs the agent is currently allowed to call via bowire.invoke / bowire.subscribe, plus the toggles that fed the list (environments seed, typed-URLs seed, --allow-arbitrary-urls).")]
    public string AllowlistShow() =>
        JsonSerializer.Serialize(new
        {
            allowArbitraryUrls = _options.AllowArbitraryUrls,
            loadFromEnvironments = _options.LoadAllowlistFromEnvironments,
            loadFromTypedUrls = _options.LoadAllowlistFromTypedUrls,
            requireConfirmationForMutations = _options.RequireConfirmationForMutations,
            urls = _options.AllowedServerUrls
        }, JsonOpts);

    // -------------------- Helpers --------------------

    /// <summary>
    /// Known assertion operators — kept in lock-step with the workbench's
    /// ASSERT_OPERATORS array in <c>test-assertions.js</c>. Passing an
    /// op outside this set produces a user-visible error before the
    /// assertion is appended so a typo doesn't park a permanently-broken
    /// test on the step.
    /// </summary>
    internal static readonly string[] KnownAssertOps =
        ["eq", "ne", "gt", "gte", "lt", "lte", "contains", "matches", "exists", "notexists", "type"];

    private static bool IsKnownAssertOp(string op) =>
        Array.IndexOf(KnownAssertOps, op) >= 0;

    /// <summary>
    /// #802 — the confirm gate for a mutator tool that may run as an MCP
    /// task. Inside a task, without <c>confirm</c> or a token, it asks the
    /// agent's user through an elicitation: the task turns
    /// <c>input_required</c>, the client answers with <c>tasks/update</c>,
    /// and the run goes on or ends declined. Outside a task, or when the
    /// client cannot answer an elicitation, it is the two-step token gate of
    /// <see cref="TryConfirmOrPark"/>. Returns the response to send instead
    /// of executing, or null when the call may execute.
    /// </summary>
    private async Task<string?> ConfirmOrParkAsync(
        McpServer? server, string kind, string plan, bool confirm, string? confirmationToken, CancellationToken ct)
    {
        var asTask = server is not null && Tasks.BowireMcpTaskStore.CurrentTaskId is not null;
        if (asTask && _options.RequireConfirmationForMutations && !confirm && string.IsNullOrWhiteSpace(confirmationToken))
        {
            try
            {
                var answer = await server!.ElicitAsync(new ElicitRequestParams
                {
                    Message = $"{kind}: {plan} Go ahead?",
                    RequestedSchema = new()
                    {
                        Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                        {
                            ["confirm"] = new ElicitRequestParams.BooleanSchema { Description = "true to go ahead." },
                        },
                        Required = ["confirm"],
                    },
                }, ct).ConfigureAwait(false);

                if (answer.IsAccepted
                    && answer.Content?.TryGetValue("confirm", out var value) == true
                    && value.ValueKind == JsonValueKind.True)
                {
                    return null;
                }
                return JsonSerializer.Serialize(new { confirmed = false, kind, plan, action = answer.Action }, JsonOpts);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // No elicitation on this path; the token gate still holds.
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug(ex, "Elicitation for {Kind} failed; falling back to the confirmation token", kind);
            }
        }
        return TryConfirmOrPark(kind, plan, confirm, confirmationToken, out var pending) ? pending : null;
    }

    /// <summary>
    /// Two-step confirm gate for mutator tools. Returns <see langword="true"/>
    /// when the caller still needs to confirm (pending response is in
    /// <paramref name="pendingResponse"/>); returns <see langword="false"/>
    /// when the call may execute. Bypasses entirely when
    /// <see cref="BowireMcpOptions.RequireConfirmationForMutations"/> is off.
    /// </summary>
    private bool TryConfirmOrPark(string kind, string plan, bool confirm, string? confirmationToken,
        out string? pendingResponse)
    {
        pendingResponse = null;

        // Opt-out: no gate, every call executes immediately. Matches
        // the pre-#37 behaviour for hosts that want fully-autonomous
        // agent runs.
        if (!_options.RequireConfirmationForMutations) return false;

        // Token shortcut — agents that already hold a token from a
        // prior pending response can redeem it instead of re-stating
        // every input.
        if (!string.IsNullOrWhiteSpace(confirmationToken))
        {
            var entry = _confirmations.Consume(confirmationToken);
            if (entry is null)
            {
                pendingResponse = JsonSerializer.Serialize(new
                {
                    error = $"No pending confirmation matches token \"{confirmationToken}\" (or it expired).",
                    kind
                }, JsonOpts);
                return true;
            }
            // #878 — a token confirms the one action its plan described.
            // Without this a token parked for one tool (or one recording,
            // one environment) executed whatever call presented it, so the
            // human approved one plan and the agent ran another. The token
            // is consumed either way: a mismatch is not a retry.
            if (!string.Equals(entry.Kind, kind, StringComparison.Ordinal)
                || !string.Equals(entry.Plan, plan, StringComparison.Ordinal))
            {
                pendingResponse = JsonSerializer.Serialize(new
                {
                    error = $"Confirmation token \"{confirmationToken}\" was issued for another action ({entry.Kind}: {entry.Plan}) and does not confirm this one.",
                    kind,
                    plan
                }, JsonOpts);
                return true;
            }
            return false;
        }

        if (confirm) return false;

        var token = _confirmations.Issue(kind, plan);
        pendingResponse = JsonSerializer.Serialize(new
        {
            pending = true,
            confirmationToken = token,
            kind,
            plan,
            note = "Re-invoke with confirm=true (or confirmationToken from this response) to execute. Token expires in 5 minutes."
        }, JsonOpts);
        return true;
    }

    private bool IsUrlAllowed(string? url) => BowireMcpAllowlist.Allows(_options, url);

    private static string AllowlistDeniedMessage(string url) => BowireMcpAllowlist.Denied(url);

    /// <summary>
    /// Widen the allowlist to every server URL the user has configured.
    /// </summary>
    /// <remarks>
    /// Internal because this is the boundary that decides where an agent may
    /// send a request at all — worth holding directly rather than through a
    /// tool invocation.
    /// </remarks>
    internal static void SeedAllowlistFromEnvironments(BowireMcpOptions options)
    {
        var path = BowireConfigPath("environments.json");
        if (!File.Exists(path)) return;
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        var seen = new HashSet<string>(options.AllowedServerUrls, StringComparer.OrdinalIgnoreCase);
        WalkForServerUrls(doc.RootElement, options, seen);
    }

    /// <summary>
    /// Seed the allowlist from the user's typed-URL history
    /// (<c>~/.bowire/typed-urls.json</c>). Backs the <c>--allow-invoke</c>
    /// CLI flag — widens the allowlist to "anywhere the user has actually
    /// pointed Bowire" without dropping the gate entirely.
    /// </summary>
    internal static void SeedAllowlistFromTypedUrls(BowireMcpOptions options)
    {
        var seen = new HashSet<string>(options.AllowedServerUrls, StringComparer.OrdinalIgnoreCase);
        foreach (var url in BowireMcpTypedUrlStore.LoadAll())
        {
            if (seen.Add(url)) options.AllowedServerUrls.Add(url);
        }
    }

    internal static void WalkForServerUrls(JsonElement el, BowireMcpOptions options, HashSet<string> seen)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "serverUrl", StringComparison.OrdinalIgnoreCase)
                        && prop.Value.ValueKind == JsonValueKind.String)
                    {
                        var url = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(url) && seen.Add(url))
                            options.AllowedServerUrls.Add(url);
                    }
                    else
                    {
                        WalkForServerUrls(prop.Value, options, seen);
                    }
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray()) WalkForServerUrls(item, options, seen);
                break;
        }
    }

    /// <summary>
    /// Test-only override for the home directory the MCP tools read
    /// <c>environments.json</c> / <c>recordings.json</c> from. Lets the
    /// coverage tests point at a temp folder instead of the real
    /// <c>~/.bowire/</c> — `Environment.GetFolderPath(UserProfile)` ignores
    /// <c>USERPROFILE</c> on Windows, so without this hook a test that
    /// crashed mid-run would leave the developer's actual config files
    /// in a half-written state. Production callers leave it null and the
    /// regular user-profile lookup wins.
    /// </summary>
    /// <summary>Forwards to <see cref="McpPaths.HomeDirOverride"/>, which is
    /// where the MCP surface's path resolution now lives (#616).</summary>
    internal static string? HomeDirOverride
    {
        get => McpPaths.HomeDirOverride;
        set => McpPaths.HomeDirOverride = value;
    }

    private static string BowireConfigPath(string filename) => McpPaths.Config(filename);

    private IReadOnlyList<IBowireProtocol> SelectProtocols(string? protocolId)
    {
        if (string.IsNullOrWhiteSpace(protocolId)) return _registry.Protocols;
        // A transport variant (`grpcweb`) names its plugin (#1017).
        var p = _registry.GetById(BowireUrlHints.Resolve(protocolId.Trim()).PluginId);
        return p is null ? Array.Empty<IBowireProtocol>() : [p];
    }

    // #751 — an MCP client names a tool, not a transport, so when no
    // protocol comes in the choice is ours alone. It used to be whichever
    // assembly loaded first, which made the same tool call reach a different
    // server on a different machine.
    /// <summary>
    /// The plugin a tool call goes to, picked as the invocation pipeline picks
    /// (#751): the named one (a transport variant such as <c>grpcweb</c> names
    /// its plugin), or gRPC where loaded. Otherwise the pipeline's refusal text,
    /// which lists the loaded plugins.
    /// </summary>
    private (IBowireProtocol? Plugin, string? Refusal) PickThroughPipeline(string? protocolId)
    {
        var id = string.IsNullOrWhiteSpace(protocolId) ? null : BowireUrlHints.Resolve(protocolId.Trim()).PluginId;
        var plugin = id is null
            ? _registry.GetById("grpc") ?? _registry.DefaultProtocol()
            : _registry.GetById(id);
        if (plugin is not null) return (plugin, null);
        return (null, $"The requested protocol '{id ?? "(default)"}' isn't loaded. " + BowireEndpointHelpers.LoadedProtocolsHint(_registry));
    }

}
