// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;
using Kuestenlogik.Bowire.Telemetry;
using Kuestenlogik.Bowire.Tracing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// The one path from a caller to a protocol plugin for a user-initiated call.
/// The gRPC service <c>bowire.invoke.v1.Invoke</c> and its HTTP forms, MCP and
/// the CLI all go through it, so a call gets the same target policy, URL
/// handling, protocol pick, tracing, telemetry and errors whichever interface
/// it arrives on.
/// </summary>
/// <remarks>
/// The steps, in order: the deadline (#1169: a token that ends at it, the
/// instant stamped for the plugin, <c>DEADLINE_EXCEEDED</c> when it expires);
/// target policy; <c>hint@url</c>; query-string auth; the
/// binary body (not for channels); the trace stamp (invoke and stream); the
/// transcoded branch (invoke only); the protocol pick (#751); the method name
/// (#664) and the proxy notice; dispatch, frame probing, interpretations and the
/// trace log; telemetry.
/// </remarks>
public sealed partial class BowireInvocationPipeline
{
    private const string GrpcProtocolId = "grpc";

    private readonly BowireProtocolRegistry _registry;
    private readonly BowireOptions _options;
    private readonly BowireTargetPolicy _policy;
    private readonly IServiceProvider _services;
    private readonly ILogger _logger;

    /// <summary>Creates a pipeline over <paramref name="registry"/>.</summary>
    /// <param name="registry">The loaded protocol plugins.</param>
    /// <param name="options">The host's Bowire options.</param>
    /// <param name="policy">The target policy for this caller (see <see cref="BowireTargetPolicy.For"/>).</param>
    /// <param name="services">Where the trace log, frame prober, annotation store and logging come from.</param>
    public BowireInvocationPipeline(
        BowireProtocolRegistry registry, BowireOptions options, BowireTargetPolicy policy, IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(services);
        _registry = registry;
        _options = options;
        _policy = policy;
        _services = services;
        _logger = services.GetService<ILoggerFactory>()?.CreateLogger("Kuestenlogik.Bowire") ?? NullLogger.Instance;
    }

    /// <summary>
    /// The pipeline for one HTTP request: the global protocol registry, the
    /// target policy with the embedded host's own origin, the request's services.
    /// </summary>
    internal static BowireInvocationPipeline ForRequest(BowireOptions options, HttpContext context)
        => new(context.RequestServices.GetService<BowireHostRegistry>()?.Registry ?? BowireEndpointHelpers.GetRegistry(), options,
            BowireTargetPolicy.For(options, context.Request), context.RequestServices);

    /// <summary>
    /// The pipeline for one HTTP request with a caller's own plugin registry
    /// (the AI chat's tools): the target policy of the host's Bowire options.
    /// </summary>
    internal static BowireInvocationPipeline ForRequest(BowireProtocolRegistry registry, HttpContext context)
    {
        var options = context.RequestServices.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();
        return new(registry, options, BowireTargetPolicy.For(options, context.Request), context.RequestServices);
    }

    /// <summary>
    /// The pipeline for a caller on the user's own machine with no HTTP request
    /// behind it — the CLI, the MCP server, a script's <c>ctx.sendRequest</c>.
    /// They carry no server target policy (the MCP server gates with its own
    /// allowlist before it calls in).
    /// </summary>
    public static BowireInvocationPipeline ForLocal(BowireProtocolRegistry registry, IServiceProvider? services = null)
        => new(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted, services ?? s_noServices);

    /// <summary>
    /// <see cref="ForLocal(BowireProtocolRegistry, IServiceProvider?)"/> for a
    /// caller that has only the configuration (the CLI): settings such as
    /// <c>Bowire:Traces:StampCalls</c> hold there as in the workbench.
    /// </summary>
    public static BowireInvocationPipeline ForLocal(BowireProtocolRegistry registry, IConfiguration? configuration)
        => ForLocal(registry, ServicesFor(configuration));

    /// <summary>
    /// #1168 — the pipeline for work the host does on its own, with no request
    /// behind it: a scheduled benchmark, a monitor's probe. It runs under the
    /// target policy of the host's Bowire options (without the embedded host's
    /// own origin, which only a request supplies) and the host's services, so a
    /// URL the workbench may not dial is not dialled unattended either.
    /// </summary>
    /// <param name="services">The host's services; its <see cref="BowireHostRegistry"/> supplies registry and options.</param>
    /// <param name="registry">A registry to use instead of the host's, or null.</param>
    public static BowireInvocationPipeline ForHost(IServiceProvider services, BowireProtocolRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var host = services.GetService<BowireHostRegistry>();
        var options = host?.Options ?? new BowireOptions();
        return new(registry ?? host?.Registry ?? BowireEndpointHelpers.GetRegistry(), options,
            BowireTargetPolicy.For(options), services);
    }

    /// <summary>
    /// #1168 — refuses <paramref name="serverUrl"/> with
    /// <see cref="BowireInvocationFailure.TargetNotAllowed"/> when this
    /// pipeline's target policy does not allow it, as a call to it would be.
    /// For a runner that contacts the target outside a call (discovery) first.
    /// </summary>
    public void EnsureAllowed(string serverUrl)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        Allow(serverUrl);
    }

    /// <summary>Whether this pipeline's calls show the plugins' internal services (the host's <c>ShowInternalServices</c>).</summary>
    internal bool ShowsInternalServices => _options.ShowInternalServices;

    /// <summary>
    /// #1168 — <paramref name="protocol"/> as an <see cref="IBowireProtocol"/>
    /// whose calls go through this pipeline, for a runner written against the
    /// plugin interface (the security scanner's probes). The pipeline's
    /// registry must resolve the plugin's id to it.
    /// </summary>
    internal IBowireProtocol AsProtocol(IBowireProtocol protocol) => new BowirePipelineProtocol(this, protocol);

    /// <summary>A service provider that offers <paramref name="configuration"/> and nothing else.</summary>
    public static IServiceProvider ServicesFor(IConfiguration? configuration)
        => configuration is null
            ? s_noServices
            : new ServiceCollection().AddSingleton(configuration).BuildServiceProvider();

    private static readonly IServiceProvider s_noServices = new ServiceCollection().BuildServiceProvider();

    /// <summary>A unary (or client-streaming, single-shot) call.</summary>
    public async Task<BowireInvocationResult> InvokeAsync(BowireInvocation call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        using var deadline = BowireCallDeadline.Start(call.Deadline, Clock, ct);
        var target = Resolve(call, withBinaryBody: true);
        var (metadata, traceParent) = BowireTraceRecorder.Stamp(_services, deadline.Stamp(target.Metadata));
        target = target with { Metadata = metadata };
        var startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (call.TranscodedMethod is { } transcoded
            && !string.IsNullOrEmpty(transcoded.HttpMethod) && !string.IsNullOrEmpty(transcoded.HttpPath))
        {
            return await InvokeTranscodedAsync(call, target, transcoded, traceParent, startedAtMs, deadline).ConfigureAwait(false);
        }

        var protocol = PickProtocol(target.ProtocolId);
        var method = protocol.ResolveMethodName(call.Service, call.Method);
        BowireProxyNotice.Report(protocol, target.ServerUrl, _services);

        using var activity = BowireTelemetry.ActivitySource.StartActivity("bowire.invoke", ActivityKind.Client);
        activity?.SetTag("protocol", protocol.Id);
        activity?.SetTag("service", call.Service);
        activity?.SetTag("method", method);
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";
        try
        {
            InvokeResult result;
            // The policy that allowed this target also governs where the
            // target may redirect the call (BowireRedirectGuardHandler). A
            // caller with no HTTP request behind it - the CLI, a schedule,
            // MCP over stdio - has no other way to say so.
            using (BowireTargetPolicyScope.Enter(_policy))
            {
                result = await protocol.InvokeAsync(
                    target.ServerUrl, call.Service, method, Messages(call), _options.ShowInternalServices,
                    target.Metadata, deadline.Token).ConfigureAwait(false);
            }
            // Past the deadline the call has ended, whatever the plugin made of
            // it (gRPC answers its client's DEADLINE_EXCEEDED as a status).
            if (deadline.Expired)
            {
                outcome = "deadline";
                activity?.SetStatus(ActivityStatusCode.Error, "deadline exceeded");
                throw deadline.Exceeded(call.Service, method, Details(protocol.Id, call.Service, method, target.ServerUrl));
            }

            FrameProbingMiddleware.Observe(_services.GetService<IFrameProber>(), call.Service, method, result.Response);
            var interpretations = Interpret(call.Service, method, result.Response);
            var traceId = BowireTraceRecorder.Call(_services, traceParent, result.Metadata,
                protocol.Id, call.Service, method, target.Shown, startedAtMs, result.DurationMs,
                result.Status, result.Response);
            return new BowireInvocationResult(result, protocol.Id, traceId, interpretations, AnnotationKey.Wildcard);
        }
        // Plugin InvokeAsync: third-party transports, failure surface unbounded.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex) when (ex is not BowireInvocationException)
#pragma warning restore CA1031
        {
            outcome = Outcome(ex, deadline);
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw Failure(ex, deadline, protocol.Id, call.Service, method, target.Shown, "Invoke");
        }
        finally
        {
            Record(protocol.Id, call.Service, method, outcome, started);
        }
    }

    /// <summary>The request the plugin would send, without sending it.</summary>
    public async Task<BowirePreparedRequest> PrepareAsync(BowireInvocation call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        var target = Resolve(call, withBinaryBody: false);
        if (string.IsNullOrEmpty(target.ProtocolId))
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                "A prepared request needs the protocol to prepare it with.");

        var protocol = PickProtocol(target.ProtocolId);
        if (protocol is not IBowireRequestPreview preview)
            throw new BowireInvocationException(BowireInvocationFailure.NoPreview,
                $"The '{protocol.Id}' plugin builds no request for a snippet; the workbench builds those itself.",
                Details(protocol.Id, call.Service, call.Method, target.Shown));

        var method = protocol.ResolveMethodName(call.Service, call.Method);
        var prepared = await preview.PrepareRequestAsync(
            target.ServerUrl, call.Service, method, Messages(call), target.Metadata, ct).ConfigureAwait(false);
        return prepared ?? throw new BowireInvocationException(BowireInvocationFailure.NoPreview,
            $"The '{protocol.Id}' plugin could not build the request for {call.Service}/{method} at {target.Shown}.",
            Details(protocol.Id, call.Service, method, target.Shown));
    }

    /// <summary>
    /// A server stream. <paramref name="onTraceId"/> is told the trace id once,
    /// before the first frame. A plugin failure ends the enumeration with a
    /// <see cref="BowireInvocationException"/> after the frames already yielded.
    /// </summary>
    public async IAsyncEnumerable<BowireInvocationFrame> StreamAsync(
        BowireInvocation call, Action<string?>? onTraceId, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        using var deadline = BowireCallDeadline.Start(call.Deadline, Clock, ct);
        var target = Resolve(call, withBinaryBody: true);
        var protocol = PickProtocol(target.ProtocolId);
        var method = protocol.ResolveMethodName(call.Service, call.Method);

        var (metadata, traceParent) = BowireTraceRecorder.Stamp(_services, deadline.Stamp(target.Metadata));
        var streamTraceId = BowireTraceRecorder.Call(_services, traceParent, null,
            protocol.Id, call.Service, method, target.Shown, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            null, "Streaming", null);
        onTraceId?.Invoke(streamTraceId);
        BowireProxyNotice.Report(protocol, target.ServerUrl, _services);

        var prober = _services.GetService<IFrameProber>();
        var annotations = _services.GetService<IAnnotationStore>();
        var streamStartMs = Environment.TickCount64;
        var index = 0;
        var started = Stopwatch.GetTimestamp();
        var outcome = "ok";

        var frames = protocol is IBowireStreamingWithWireBytes wire
            ? wire.InvokeStreamWithFramesAsync(target.ServerUrl, call.Service, method, Messages(call),
                _options.ShowInternalServices, metadata, deadline.Token)
            : JsonOnly(protocol.InvokeStreamAsync(target.ServerUrl, call.Service, method, Messages(call),
                _options.ShowInternalServices, metadata, deadline.Token));

        var enumerator = frames.GetAsyncEnumerator(deadline.Token);
        try
        {
            while (true)
            {
                StreamFrame frame;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false)) break;
                    frame = enumerator.Current;
                }
                // Plugin streaming surface: third-party transports.
#pragma warning disable CA1031 // Do not catch general exception types
                catch (Exception ex) when (ex is not BowireInvocationException)
#pragma warning restore CA1031
                {
                    outcome = Outcome(ex, deadline);
                    throw Failure(ex, deadline, protocol.Id, call.Service, method, target.Shown, "Streaming invoke");
                }

                FrameProbingMiddleware.Observe(prober, call.Service, method, frame.Json);
                yield return new BowireInvocationFrame(
                    index++,
                    frame.Json,
                    Environment.TickCount64 - streamStartMs,
                    frame.Binary is null ? null : (ReadOnlyMemory<byte>?)frame.Binary,
                    AnnotationKey.Wildcard,
                    Interpret(call.Service, method, frame.Json),
                    // #712 - a sibling of the data, never inside it.
                    frame.Error ?? BowireStreamErrorEnvelope.TryRead(frame.Json),
                    BowireTraceRecorder.Frame(_services, annotations, protocol.Id, call.Service, method,
                        target.Shown, frame.Json));
            }

            // A plugin that ends its stream quietly when its token fires has
            // not finished: the deadline ended it.
            if (deadline.Expired)
            {
                outcome = "deadline";
                throw deadline.Exceeded(call.Service, method, Details(protocol.Id, call.Service, method, target.ServerUrl));
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            Record(protocol.Id, call.Service, method, outcome, started);
        }
    }

    /// <summary>A channel for a client-streaming or bidirectional method. The caller owns and disposes it.</summary>
    public async Task<BowireOpenedChannel> OpenChannelAsync(BowireInvocation call, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (string.IsNullOrEmpty(call.Service) || string.IsNullOrEmpty(call.Method))
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                "A channel needs a service and a method.");

        // The deadline covers the channel's whole life, so it outlives this
        // method: the opened channel owns it from here, and with no deadline
        // the channel lives as long as ct.
        var deadline = BowireCallDeadline.Start(call.Deadline, Clock, ct);
        try
        {
            var target = Resolve(call, withBinaryBody: false);
            var protocol = PickProtocol(target.ProtocolId);
            var method = protocol.ResolveMethodName(call.Service, call.Method);
            BowireProxyNotice.Report(protocol, target.ServerUrl, _services);

            IBowireChannel? channel;
            try
            {
                channel = await protocol.OpenChannelAsync(
                    target.ServerUrl, call.Service, method, _options.ShowInternalServices,
                    WithMethodType(deadline.Stamp(target.Metadata), call.MethodType), deadline.Token).ConfigureAwait(false);
            }
            // Plugin OpenChannelAsync: third-party transports.
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex) when (ex is not BowireInvocationException)
#pragma warning restore CA1031
            {
                throw Failure(ex, deadline, protocol.Id, call.Service, method, target.Shown, "Channel open");
            }

            if (channel is null)
            {
                throw new BowireInvocationException(BowireInvocationFailure.ChannelUnsupported,
                    $"Protocol '{protocol.Id}' doesn't open a channel for {call.Service}/{method}. Invoke it as a unary call, "
                    + "or pick a streaming method on a streaming-capable protocol.",
                    Details(protocol.Id, call.Service, method, target.Shown));
            }

            var opened = new BowireOpenedChannel(channel, protocol.Id, call.Service, method)
            {
                ServerUrl = target.Shown,
                Deadline = deadline,
            };
            deadline = null;
            return opened;
        }
        finally
        {
            deadline?.Dispose();
        }
    }

    /// <summary>
    /// #1169 — the failure a channel whose deadline has expired ends with,
    /// or null while it has not expired (or the channel has none).
    /// </summary>
    internal static BowireInvocationException? DeadlineExceeded(BowireOpenedChannel channel, Exception? inner = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return channel.Deadline is { Expired: true } deadline
            ? deadline.Exceeded(channel.Service, channel.Method,
                Details(channel.ProtocolId, channel.Service, channel.Method, channel.ServerUrl), inner)
            : null;
    }

    /// <summary>A frame a channel answered, probed and interpreted like a stream frame.</summary>
    public BowireInvocationFrame ObserveChannelFrame(BowireOpenedChannel channel, int index, string data, long timestampMs)
    {
        ArgumentNullException.ThrowIfNull(channel);
        FrameProbingMiddleware.Observe(_services.GetService<IFrameProber>(), channel.Service, channel.Method, data);
        return new BowireInvocationFrame(index, data, timestampMs, null, AnnotationKey.Wildcard,
            Interpret(channel.Service, channel.Method, data), BowireStreamErrorEnvelope.TryRead(data), null);
    }

    // ---- the steps ----

    /// <param name="ServerUrl">The URL the plugin dials, query-string auth included.</param>
    /// <param name="Shown">
    /// The URL as errors, logs and traces show it: without the query-string
    /// auth the pipeline put in (#1172). The key goes to the target only.
    /// </param>
    /// <param name="ProtocolId">The plugin named by the call or its URL hint.</param>
    /// <param name="Metadata">The call's metadata, transport hints included.</param>
    private sealed record Target(string ServerUrl, string Shown, string? ProtocolId, Dictionary<string, string>? Metadata);

    /// <summary>Target policy, <c>hint@url</c>, query-string auth and (when asked) the binary body.</summary>
    private Target Resolve(BowireInvocation call, bool withBinaryBody)
    {
        // The service may be empty: a REST request with an inline URL names
        // only its HTTP method, the URL is the whole address.
        if (string.IsNullOrEmpty(call.Method))
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput, "A call needs a method (and, except for an inline URL, a service).");

        Allow(call.ServerUrl);

        var metadata = call.Metadata is null
            ? null
            : new Dictionary<string, string>(call.Metadata, StringComparer.Ordinal);
        var protocolId = call.Protocol;
        var (hint, serverUrl) = BowireServerUrl.Parse(call.ServerUrl);
        if (hint is not null)
        {
            var resolved = BowireUrlHints.Resolve(hint);
            protocolId = resolved.PluginId;
            metadata = resolved.WithTransport(metadata);
        }

        var shown = serverUrl;
        (serverUrl, metadata) = BowireEndpointHelpers.ApplyQueryAuthHints(serverUrl, metadata);

        if (withBinaryBody && !call.BodyBinary.IsEmpty)
        {
            metadata ??= new Dictionary<string, string>(StringComparer.Ordinal);
            metadata["X-Bowire-Body-Binary"] = Convert.ToBase64String(call.BodyBinary.Span);
            metadata["X-Bowire-Body-Binary-Content-Type"] = call.BodyBinaryContentType ?? "application/octet-stream";
            if (!string.IsNullOrEmpty(call.BodyBinaryName)) metadata["X-Bowire-Body-Binary-Name"] = call.BodyBinaryName;
        }

        return new Target(serverUrl, shown, protocolId, metadata);
    }

    /// <summary>The target policy: a URL this host was not configured to dial is refused.</summary>
    private void Allow(string serverUrl)
    {
        if (!_policy.Allows(serverUrl))
        {
            LogRefused(_logger, BowireEndpointHelpers.SafeLog(serverUrl));
            var remedy = _policy.Remedy(serverUrl);
            throw new BowireInvocationException(BowireInvocationFailure.TargetNotAllowed,
                "This Bowire host only dials the URLs it was configured with. Refused: "
                + BowireEndpointHelpers.SafeLog(serverUrl) + ". " + remedy,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["target"] = serverUrl,
                    ["allowWith"] = "AllowedServerUrls",
                    ["remedy"] = remedy,
                });
        }
    }

    /// <summary>
    /// #751 — a caller who named a protocol gets that one or an error; a caller
    /// who named none gets gRPC where it is loaded, else the registry's default.
    /// </summary>
    private IBowireProtocol PickProtocol(string? protocolId)
    {
        var protocol = string.IsNullOrEmpty(protocolId)
            ? _registry.GetById(GrpcProtocolId) ?? _registry.DefaultProtocol()
            : _registry.GetById(protocolId);
        if (protocol is not null) return protocol;

        throw new BowireInvocationException(BowireInvocationFailure.NoPlugin,
            $"The requested protocol '{(string.IsNullOrEmpty(protocolId) ? "(default)" : protocolId)}' isn't loaded. "
            + BowireEndpointHelpers.LoadedProtocolsHint(_registry)
            + " Install the matching plugin or pin a loaded one via the protocol@ URL hint.",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["protocol"] = protocolId ?? "",
                ["loadedProtocols"] = string.Join(",", _registry.Protocols.Select(p => p.Id)),
            });
    }

    private async Task<BowireInvocationResult> InvokeTranscodedAsync(
        BowireInvocation call, Target target, TranscodedMethodInfo transcoded, string? traceParent, long startedAtMs,
        BowireCallDeadline deadline)
    {
        var invoker = _registry.FindHttpInvoker()
            ?? throw new BowireInvocationException(BowireInvocationFailure.RestPluginRequired,
                "Transcoded gRPC invocation goes through the REST plugin's IInlineHttpInvoker. Install "
                + "Kuestenlogik.Bowire.Protocol.Rest (`bowire plugin install Kuestenlogik.Bowire.Protocol.Rest`) and re-discover.");
        try
        {
            var result = await invoker.InvokeHttpAsync(
                target.ServerUrl, transcoded.ToBowireMethodInfo(call.Service, call.Method),
                Messages(call), target.Metadata, deadline.Token).ConfigureAwait(false);
            if (deadline.Expired)
                throw deadline.Exceeded(call.Service, call.Method, Details("rest", call.Service, call.Method, target.ServerUrl));
            var traceId = BowireTraceRecorder.Call(_services, traceParent, result.Metadata, "rest",
                call.Service, call.Method, target.Shown, startedAtMs, result.DurationMs, result.Status, result.Response);
            return new BowireInvocationResult(result, "rest", traceId, null, AnnotationKey.Wildcard);
        }
        // REST plugin surface: HTTP transport, path and JSON failures.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex) when (ex is not BowireInvocationException)
#pragma warning restore CA1031
        {
            throw Failure(ex, deadline, "rest", call.Service, call.Method, target.Shown, "Transcoded HTTP invoke");
        }
    }

    /// <summary>The clock deadlines run on: the host's <see cref="TimeProvider"/>, else the system's.</summary>
    private TimeProvider Clock => _services.GetService<TimeProvider>() ?? TimeProvider.System;

    /// <summary>The telemetry outcome of a call the plugin ended with <paramref name="ex"/>.</summary>
    private static string Outcome(Exception ex, BowireCallDeadline deadline)
        => deadline.Expired ? "deadline" : ex is OperationCanceledException ? "canceled" : "error";

    /// <summary>
    /// #1169 — a plugin failure past the deadline is the deadline's (the
    /// plugin saw its token fire, or its transport's own deadline); otherwise
    /// the caller's cancellation or an upstream error.
    /// </summary>
    private BowireInvocationException Failure(
        Exception ex, BowireCallDeadline deadline, string protocolId, string service, string method, string serverUrl, string what)
        => deadline.Expired
            ? deadline.Exceeded(service, method, Details(protocolId, service, method, serverUrl), ex)
            : Upstream(ex, protocolId, service, method, serverUrl, what);

    private BowireInvocationException Upstream(
        Exception ex, string protocolId, string service, string method, string serverUrl, string what)
    {
        var canceled = ex is OperationCanceledException;
        if (!canceled)
        {
            LogUpstreamFailure(_logger, ex, what, protocolId, BowireEndpointHelpers.SafeLog(service),
                BowireEndpointHelpers.SafeLog(method), BowireEndpointHelpers.SafeLog(serverUrl));
        }
        var message = ex.Message + (ex.InnerException is { } inner ? "\n\nInner: " + inner.Message : string.Empty);
        var details = Details(protocolId, service, method, serverUrl);
        details["exceptionType"] = ex.GetType().Name;
        return new BowireInvocationException(
            canceled ? BowireInvocationFailure.Canceled : BowireInvocationFailure.UpstreamError,
            canceled ? $"Call canceled: {service}.{method}" : message, details, ex);
    }

    private static Dictionary<string, string> Details(string protocolId, string service, string method, string serverUrl)
        => new(StringComparer.Ordinal)
        {
            ["protocol"] = protocolId,
            ["service"] = service,
            ["method"] = method,
            ["serverUrl"] = serverUrl,
        };

    private static List<string> Messages(BowireInvocation call)
        => call.Messages.Count == 0 ? ["{}"] : [.. call.Messages];

    private static Dictionary<string, string>? WithMethodType(Dictionary<string, string>? metadata, string? methodType)
    {
        if (string.IsNullOrWhiteSpace(methodType)) return metadata;
        var result = metadata ?? new Dictionary<string, string>(StringComparer.Ordinal);
        result[BowireMetadataKeys.MethodType] = methodType;
        return result;
    }

    private static async IAsyncEnumerable<StreamFrame> JsonOnly(IAsyncEnumerable<string> frames)
    {
        await foreach (var json in frames.ConfigureAwait(false)) yield return new StreamFrame(json, null);
    }

    /// <summary>
    /// The frame-semantics interpretations of a response or frame, or null when
    /// there is no annotation store or the payload is not JSON — so an envelope
    /// omits the field rather than carrying an empty list on every frame.
    /// </summary>
    private IReadOnlyList<RecordedInterpretation>? Interpret(string service, string method, string? json)
    {
        var store = _services.GetService<IAnnotationStore>();
        if (store is null || string.IsNullOrEmpty(json)) return null;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
        using (doc)
        {
            return RecordingInterpretationBuilder.Build(store, service, method, AnnotationKey.Wildcard, doc.RootElement);
        }
    }

    private static void Record(string protocolId, string service, string method, string outcome, long started)
    {
        var elapsedMs = (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency * 1000.0;
        var tags = new TagList
        {
            { "protocol", protocolId },
            { "service", service },
            { "method", method },
            { "outcome", outcome },
        };
        BowireTelemetry.InvokeCount.Add(1, tags);
        BowireTelemetry.InvokeDuration.Record(elapsedMs, tags);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused target {Target}: not in the server's allowed targets")]
    private static partial void LogRefused(ILogger logger, string target);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{What} failed for {Protocol} {Service}/{Method} at {ServerUrl}")]
    private static partial void LogUpstreamFailure(ILogger logger, Exception ex, string what, string protocol,
        string service, string method, string serverUrl);
}
