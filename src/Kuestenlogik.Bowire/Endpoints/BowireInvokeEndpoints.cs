// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Text.Json;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Semantics;
using Kuestenlogik.Bowire.Semantics.Detectors;
using Kuestenlogik.Bowire.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// Maps the unary + server-streaming invoke endpoints. The unary path
/// also handles the gRPC-HTTP-transcoding bridge: when the JS sends an
/// inline <see cref="TranscodedMethodInfo"/>, the request is dispatched
/// through <see cref="IInlineHttpInvoker"/> instead of the normal
/// protocol plugin.
/// </summary>
internal static class BowireInvokeEndpoints
{
    public static IEndpointRouteBuilder MapBowireInvokeEndpoints(
        this IEndpointRouteBuilder endpoints, BowireOptions options, string basePath)
    {
        // Invoke a unary or client-streaming call
        endpoints.MapPost($"{basePath}/api/invoke", async (HttpContext ctx) =>
        {
            InvokeRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<InvokeRequest>(
                    ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body isn't valid JSON",
                    status: 400,
                    detail: ex.Message,
                    instance: "/api/invoke");
            }

            if (body is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body is missing or malformed",
                    status: 400,
                    detail: "The /api/invoke endpoint requires a JSON body with { protocol, service, method, messages, ... }.",
                    instance: "/api/invoke");

            var rawServerUrl = ctx.Request.Query["serverUrl"].FirstOrDefault()
                ?? BowireEndpointHelpers.ResolveServerUrl(options, ctx.Request);
            if (BowireTargetPolicy.For(options, ctx.Request).Refuse(ctx, rawServerUrl) is { } refused)
                return refused;

            // Strip an optional 'hint@url' basePath before any URL
            // manipulation runs — query-auth append, plugin selection,
            // recording capture all want the bare URL. The hint
            // overrides body.Protocol when present.
            var (urlHint, urlAfterHint) = BowireServerUrl.Parse(rawServerUrl);
            var serverUrl = urlAfterHint;
            if (urlHint is not null)
            {
                // Transport-variant hints (e.g. `grpcweb@`) resolve to an
                // existing plugin id plus a side-channel metadata entry. The
                // plugin id pins dispatch; the metadata entry is added to
                // body.Metadata so the plugin sees both knobs at once.
                var (mappedId, transportMeta) = BowireEndpointHelpers.ResolveHint(urlHint);
                body = body with { Protocol = mappedId };
                if (transportMeta is { } tm)
                {
                    var meta = body.Metadata is null
                        ? new Dictionary<string, string>(StringComparer.Ordinal)
                        : new Dictionary<string, string>(body.Metadata, StringComparer.Ordinal);
                    meta[tm.Key] = tm.Value;
                    body = body with { Metadata = meta };
                }
            }

            // ---- Auth: query-string API key ----
            // The JS apikey helper with location='query' marks its entries
            // with a magic basePath so the metadata dict can carry both real
            // headers and "this needs to go on the URL" hints. Strip the
            // basePath here, append the values to the server URL, and pass
            // only the actual headers down to the plugin.
            (serverUrl, var sanitizedMeta) = BowireEndpointHelpers.ApplyQueryAuthHints(serverUrl, body.Metadata);
            body = body with { Metadata = sanitizedMeta };

            // ---- #290 — Binary upload smuggled via metadata ----
            // The Hopp-bar's binary body picker reads the chosen File as
            // base64 and ships it on body.BodyBinary. To avoid plumbing a
            // new field through every protocol plugin's InvokeAsync
            // signature (50+ implementations), we stash the base64 + the
            // content-type + the filename onto the metadata dict under
            // reserved X-Bowire-* keys. The REST plugin's HttpInvoker
            // sniffs these out and writes raw bytes to the wire; other
            // plugins ignore them — so the same path that handles a Hopp
            // JSON body keeps working unchanged for non-binary cases.
            if (!string.IsNullOrEmpty(body.BodyBinary))
            {
                var binMeta = body.Metadata is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(body.Metadata, StringComparer.Ordinal);
                binMeta["X-Bowire-Body-Binary"] = body.BodyBinary;
                binMeta["X-Bowire-Body-Binary-Content-Type"] =
                    body.BodyBinaryContentType ?? "application/octet-stream";
                if (!string.IsNullOrEmpty(body.BodyBinaryName))
                {
                    binMeta["X-Bowire-Body-Binary-Name"] = body.BodyBinaryName;
                }
                body = body with { Metadata = binMeta };
            }

            // #1052 — the call goes out with a trace context, so it can be
            // followed into the systems it reaches.
            var (tracedMeta, traceParent) = Tracing.BowireTraceRecorder.Stamp(ctx, body.Metadata);
            body = body with { Metadata = tracedMeta };
            var traceStartedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            // ---- Transcoded HTTP path ----
            // When the JS sends an inline TranscodedMethod (because the user
            // toggled "via HTTP" on a transcoded gRPC method), look up an
            // IInlineHttpInvoker in the protocol registry and dispatch via it.
            // The REST plugin implements that interface — when REST isn't loaded
            // we return a clear error so users know which package to install.
            if (body.TranscodedMethod is not null
                && !string.IsNullOrEmpty(body.TranscodedMethod.HttpMethod)
                && !string.IsNullOrEmpty(body.TranscodedMethod.HttpPath))
            {
                var httpInvoker = BowireEndpointHelpers.GetRegistry().FindHttpInvoker();
                if (httpInvoker is null)
                {
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:invoke:rest-plugin-required",
                        title: "HTTP transcoding needs the REST plugin",
                        status: 501,
                        detail: "Transcoded gRPC invocation goes through the REST plugin's IInlineHttpInvoker. Install Kuestenlogik.Bowire.Protocol.Rest (`bowire plugin install Kuestenlogik.Bowire.Protocol.Rest`) and re-discover.",
                        instance: "/api/invoke");
                }

                try
                {
                    var transcodedInfo = body.TranscodedMethod.ToBowireMethodInfo(body.Service, body.Method);
                    var httpResult = await httpInvoker.InvokeHttpAsync(
                        serverUrl, transcodedInfo,
                        body.Messages ?? ["{}"], body.Metadata, ctx.RequestAborted);

                    var httpTraceId = Tracing.BowireTraceRecorder.Call(ctx, traceParent, httpResult.Metadata,
                        "rest", body.Service, body.Method, serverUrl, traceStartedAtMs, httpResult.DurationMs,
                        httpResult.Status, httpResult.Response);
                    return Results.Json(new
                    {
                        response = httpResult.Response,
                        duration_ms = httpResult.DurationMs,
                        status = httpResult.Status,
                        metadata = httpResult.Metadata,
                        trace_id = httpTraceId,
                    }, BowireEndpointHelpers.JsonOptions);
                }
                // REST plugin's InvokeHttpAsync surface: HTTP transport
                // errors, malformed transcoded path, JSON marshaling
                // failures — plugin-author-defined types possible.
#pragma warning disable CA1031 // Do not catch general exception types
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                        "Transcoded HTTP invoke failed for {Service}/{Method} at {ServerUrl}",
                        BowireEndpointHelpers.SafeLog(body.Service), BowireEndpointHelpers.SafeLog(body.Method), BowireEndpointHelpers.SafeLog(serverUrl));
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:invoke:upstream-error",
                        title: $"Transcoded HTTP invoke failed: {body.Service}.{body.Method}",
                        status: 502,
                        detail: ex.Message + (ex.InnerException is { } inner ? "\n\nInner: " + inner.Message : string.Empty),
                        instance: "/api/invoke",
                        extensions: new Dictionary<string, object?> {
                            ["service"] = body.Service,
                            ["method"] = body.Method,
                            ["serverUrl"] = serverUrl,
                            ["exceptionType"] = ex.GetType().Name,
                        });
                }
            }

            // ---- Protocol-plugin dispatch (the normal path) ----
            var registry = BowireEndpointHelpers.GetRegistry();
            // #751 — the two readings, kept apart. A caller who NAMED a
            // protocol gets that one or an error: substituting another
            // transport for the one they asked for is how a gRPC call went
            // out over MQTT and came back looking like an answer. A caller
            // who named NOTHING gets gRPC where it is loaded (what this
            // endpoint has always meant) and the registry's default
            // otherwise — which is also what keeps a single-protocol
            // embedded host answering.
            var protocol = string.IsNullOrEmpty(body.Protocol)
                ? (registry.GetById("grpc") ?? registry.DefaultProtocol())
                : registry.GetById(body.Protocol);

            if (protocol is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invoke:no-plugin",
                    title: "No protocol plugin available to dispatch this call",
                    status: 502,
                    detail: $"The requested protocol '{body.Protocol ?? "(default)"}' isn't loaded. "
                        + BowireEndpointHelpers.LoadedProtocolsHint(registry)
                        + " Install the matching plugin or pin a loaded one via the protocol@ URL hint.",
                    instance: "/api/invoke",
                    extensions: new Dictionary<string, object?> {
                        ["protocol"] = body.Protocol,
                    });

            // #29 self-telemetry. Bracket the invoke with the
            // bowire.invoke.* instruments. Cheap when no OTel listener
            // is attached (the SDK's no-op fast path keeps the cost
            // negligible). Tags carry protocol + service + method so
            // dashboards can break down by any of them -- the operator
            // can drop the high-cardinality dims via the privacy
            // switch (--telemetry-strip-method-labels).
            // #664 — `method` is the discovery name; a fullName is accepted
            // and reduced to what this plugin reads before it sees it.
            body = body with { Method = protocol.ResolveMethodName(body.Service, body.Method) };

            using var activity = BowireTelemetry.ActivitySource.StartActivity(
                "bowire.invoke", ActivityKind.Client);
            activity?.SetTag("protocol", body.Protocol);
            activity?.SetTag("service", body.Service);
            activity?.SetTag("method", body.Method);
            var invokeStart = Stopwatch.GetTimestamp();
            string outcome = "ok";
            Net.BowireProxyNotice.Report(protocol, serverUrl, ctx);
            try
            {
                var result = await protocol.InvokeAsync(
                    serverUrl, body.Service, body.Method,
                    body.Messages ?? ["{}"], options.ShowInternalServices,
                    body.Metadata, ctx.RequestAborted);

                // Frame-semantics auto-detector hook on the unary path —
                // streaming already feeds every frame to ObserveFrame, but
                // unary calls used to bypass the prober entirely, so a
                // method that only ever runs as unary (e.g. TacticalAPI's
                // GetSituationObjects, REST GETs, gRPC unary CRUD) never
                // accumulated annotations and the WGS84 / future Phase-3
                // viewers never auto-mounted. ObserveFrame is a dictionary
                // lookup on the repeat path, so the cost stays negligible.
                var prober = ctx.RequestServices.GetService<IFrameProber>();
                FrameProbingMiddleware.Observe(prober, body.Service, body.Method, result.Response);

                // Phase-5 unary interpretations channel — same shape as the
                // SSE envelope. The workbench JS picks the field off the
                // /api/invoke response and stores it on the recording step
                // so replay re-emits the same widget state.
                var annotationStore = ctx.RequestServices.GetService<IAnnotationStore>();
                var interpretations = ResolveLiveInterpretations(
                    annotationStore, body.Service, body.Method, result.Response);
                var traceId = Tracing.BowireTraceRecorder.Call(ctx, traceParent, result.Metadata,
                    protocol.Id, body.Service, body.Method, serverUrl, traceStartedAtMs, result.DurationMs,
                    result.Status, result.Response);

                return Results.Json(new
                {
                    response = result.Response,
                    duration_ms = result.DurationMs,
                    status = result.Status,
                    metadata = result.Metadata,
                    trace_id = traceId,
                    // Base64 of the raw response wire bytes when the protocol
                    // has a binary form distinct from its JSON representation
                    // (gRPC protobuf). Recorded on the step so mock-server
                    // replay can emit the bytes 1:1.
                    response_binary = result.ResponseBinary is { } rb
                        ? Convert.ToBase64String(rb)
                        : null,
                    discriminator = AnnotationKey.Wildcard,
                    interpretations,
                }, BowireEndpointHelpers.JsonOptions);
            }
            // Plugin InvokeAsync surface: 3rd-party transport, plugin-author
            // defined types possible. See transcoded path above.
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                outcome = ex is OperationCanceledException ? "canceled" : "error";
                activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "Invoke failed for {Protocol} {Service}/{Method} at {ServerUrl}",
                    protocol.Id, BowireEndpointHelpers.SafeLog(body.Service), BowireEndpointHelpers.SafeLog(body.Method), BowireEndpointHelpers.SafeLog(serverUrl));
                var detailBuilder = new System.Text.StringBuilder(ex.Message);
                if (ex.InnerException is { } inner) detailBuilder.Append("\n\nInner: ").Append(inner.Message);
                return BowireEndpointHelpers.Problem(
                    type: outcome == "canceled" ? "urn:bowire:canceled" : "urn:bowire:invoke:upstream-error",
                    title: outcome == "canceled"
                        ? $"Call canceled: {body.Service}.{body.Method}"
                        : $"Upstream error invoking {body.Service}.{body.Method}",
                    status: 502,
                    detail: detailBuilder.ToString(),
                    instance: "/api/invoke",
                    extensions: new Dictionary<string, object?> {
                        ["protocol"] = protocol.Id,
                        ["service"] = body.Service,
                        ["method"] = body.Method,
                        ["serverUrl"] = serverUrl,
                        ["exceptionType"] = ex.GetType().Name,
                    });
            }
            finally
            {
                var elapsedMs = (Stopwatch.GetTimestamp() - invokeStart)
                    / (double)Stopwatch.Frequency * 1000.0;
                var tags = new TagList
                {
                    { "protocol", body.Protocol },
                    { "service", body.Service },
                    { "method", body.Method },
                    { "outcome", outcome },
                };
                BowireTelemetry.InvokeCount.Add(1, tags);
                BowireTelemetry.InvokeDuration.Record(elapsedMs, tags);
            }
        }).ExcludeFromDescription();

        // #1064 — the request a plugin would send for an invoke, without
        // sending it: the same body, target policy and URL handling as
        // /api/invoke, then IBowireRequestPreview on the plugin. A code
        // snippet for a protocol whose request only the plugin can build
        // (SOAP's envelope) sends what an invoke sends.
        endpoints.MapPost($"{basePath}/api/invoke/prepare", async (HttpContext ctx) =>
        {
            InvokeRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<InvokeRequest>(
                    ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input", title: "Request body isn't valid JSON",
                    status: 400, detail: ex.Message, instance: "/api/invoke/prepare");
            }
            if (body is null || string.IsNullOrEmpty(body.Protocol))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input", title: "Request body is missing or names no protocol",
                    status: 400, detail: "The /api/invoke/prepare endpoint takes the /api/invoke body, with its protocol.",
                    instance: "/api/invoke/prepare");

            var rawServerUrl = ctx.Request.Query["serverUrl"].FirstOrDefault()
                ?? BowireEndpointHelpers.ResolveServerUrl(options, ctx.Request);
            if (BowireTargetPolicy.For(options, ctx.Request).Refuse(ctx, rawServerUrl) is { } refused)
                return refused;
            var (_, serverUrl) = BowireServerUrl.Parse(rawServerUrl);
            (serverUrl, var metadata) = BowireEndpointHelpers.ApplyQueryAuthHints(serverUrl, body.Metadata);

            var protocol = BowireEndpointHelpers.GetRegistry().GetById(body.Protocol);
            if (protocol is not IBowireRequestPreview preview)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invoke:no-preview", title: "This protocol does not prepare requests",
                    status: 404, detail: $"The '{body.Protocol}' plugin builds no request for a snippet; the workbench builds those itself.",
                    instance: "/api/invoke/prepare");

            var method = protocol.ResolveMethodName(body.Service, body.Method);
            var prepared = await preview.PrepareRequestAsync(
                serverUrl, body.Service, method, body.Messages ?? ["{}"], metadata, ctx.RequestAborted).ConfigureAwait(false);
            if (prepared is null)
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invoke:no-preview", title: "The request could not be prepared",
                    status: 422, detail: $"The '{body.Protocol}' plugin could not build the request for {body.Service}/{method} at {serverUrl}.",
                    instance: "/api/invoke/prepare");

            return Results.Json(new
            {
                httpMethod = prepared.HttpMethod,
                url = prepared.Url,
                headers = prepared.Headers,
                body = prepared.Body,
            }, BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();

        // SSE endpoint for server-streaming and duplex calls
        endpoints.MapGet($"{basePath}/api/invoke/stream", async (HttpContext ctx) =>
        {
            var service = ctx.Request.Query["service"].ToString();
            var method = ctx.Request.Query["method"].ToString();
            var messagesJson = ctx.Request.Query["messages"].ToString();
            var metadataJson = ctx.Request.Query["metadata"].ToString();
            var protocolId = ctx.Request.Query["protocol"].FirstOrDefault();

            if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(method))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("Missing 'service' or 'method' query parameter.");
                return;
            }

            List<string> messages;
            try
            {
                messages = string.IsNullOrEmpty(messagesJson)
                    ? ["{}"]
                    : JsonSerializer.Deserialize<List<string>>(messagesJson, BowireEndpointHelpers.JsonOptions) ?? ["{}"];
            }
            catch (JsonException)
            {
                // Treat malformed messages query param as "no messages"
                messages = ["{}"];
            }

            Dictionary<string, string>? metadata = null;
            if (!string.IsNullOrEmpty(metadataJson))
            {
                try
                {
                    metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(metadataJson, BowireEndpointHelpers.JsonOptions);
                }
                catch (JsonException)
                {
                    // Invalid metadata JSON — ignore and proceed without
                }
            }

            var rawServerUrl = ctx.Request.Query["serverUrl"].FirstOrDefault()
                ?? BowireEndpointHelpers.ResolveServerUrl(options, ctx.Request);
            // Before the SSE headers go out, so the refusal is a plain
            // problem+json 403 rather than an event stream.
            if (BowireTargetPolicy.For(options, ctx.Request).Refuse(ctx, rawServerUrl) is { } refused)
            {
                await refused.ExecuteAsync(ctx);
                return;
            }

            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            // Strip 'hint@url' basePath; hint overrides protocolId.
            var (urlHint, urlAfterHint) = BowireServerUrl.Parse(rawServerUrl);
            var serverUrl = urlAfterHint;
            if (urlHint is not null)
            {
                // Transport-variant hints (e.g. `grpcweb@`) resolve to an
                // existing plugin id plus a side-channel metadata entry.
                var (mappedId, transportMeta) = BowireEndpointHelpers.ResolveHint(urlHint);
                protocolId = mappedId;
                if (transportMeta is { } tm)
                {
                    metadata ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    metadata[tm.Key] = tm.Value;
                }
            }
            (serverUrl, metadata) = BowireEndpointHelpers.ApplyQueryAuthHints(serverUrl, metadata);

            var registry = BowireEndpointHelpers.GetRegistry();
            // #751 — see the unary path above: named means named.
            var protocol = string.IsNullOrEmpty(protocolId)
                ? (registry.GetById("grpc") ?? registry.DefaultProtocol())
                : registry.GetById(protocolId);

            if (protocol is null)
            {
                var errorData = JsonSerializer.Serialize(
                    new
                    {
                        error = $"The requested protocol '{protocolId ?? "(default)"}' isn't loaded. "
                            + BowireEndpointHelpers.LoadedProtocolsHint(registry),
                    },
                    BowireEndpointHelpers.JsonOptions);
                await ctx.Response.WriteAsync($"event: error\ndata: {errorData}\n\n", ctx.RequestAborted);
                return;
            }

            // #664 — same contract as the unary path: the name, or a
            // fullName reduced to what this plugin reads.
            method = protocol.ResolveMethodName(service, method);

            // #1052 — the stream's request carries a trace context too; the
            // workbench learns it from a `trace` event, which a client that
            // does not listen for it never sees.
            (metadata, var streamTraceParent) = Tracing.BowireTraceRecorder.Stamp(ctx, metadata);
            var streamTraceId = Tracing.BowireTraceRecorder.Call(ctx, streamTraceParent, null,
                protocol.Id, service, method, serverUrl, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), null, "Streaming", null);
            if (streamTraceId is not null)
            {
                var traceData = JsonSerializer.Serialize(new { traceId = streamTraceId }, BowireEndpointHelpers.JsonOptions);
                await ctx.Response.WriteAsync($"event: trace\ndata: {traceData}\n\n", ctx.RequestAborted);
            }

            try
            {
                // Start of the stream on the server clock — each frame's
                // timestampMs is the offset from this anchor. Recordings
                // persist this so Phase-2 mock replay can pace frames at the
                // original cadence regardless of the system clock on the
                // replay host.
                var streamStartMs = Environment.TickCount64;
                var index = 0;

                // Frame-semantics auto-detector hook. The prober's
                // ObserveFrame call is a single dictionary lookup on
                // the repeat path (already-probed triples), so it
                // doesn't slow high-frequency streams. Null when no
                // detectors are registered (DisableBuiltInDetectors
                // opt-out path).
                var prober = ctx.RequestServices.GetService<IFrameProber>();

                // Phase-5 interpretations channel: the annotation store
                // resolves each frame's effective tags + their typed
                // payloads, which the recorder persists alongside the
                // raw frame so replay can re-emit widgets without
                // re-running detection. Null when AddBowire wasn't
                // called — degrades gracefully (no `interpretations`
                // field in the envelope).
                var annotationStore = ctx.RequestServices.GetService<IAnnotationStore>();

                // Plugins that expose wire bytes (gRPC today) route through
                // InvokeStreamWithFramesAsync so the recorder can persist
                // `responseBinary` per frame — needed for Phase-2d gRPC
                // streaming replay. Everyone else stays on the JSON-only
                // path, responseBinary left null.
                if (protocol is IBowireStreamingWithWireBytes binStream)
                {
                    await foreach (var frame in binStream.InvokeStreamWithFramesAsync(
                        serverUrl, service, method, messages, options.ShowInternalServices, metadata, ctx.RequestAborted))
                    {
                        FrameProbingMiddleware.Observe(prober, service, method, frame.Json);
                        var interpretations = ResolveLiveInterpretations(
                            annotationStore, service, method, frame.Json);
                        var frameTraceId = Tracing.BowireTraceRecorder.Frame(ctx, annotationStore, protocol.Id, service, method, serverUrl, frame.Json);
                        // #712 - a sibling of `data`, never inside it. The
                        // envelope is the level the consumer already parses,
                        // and a reason buried in the payload is exactly what
                        // made an aborted stream look like a message.
                        var streamError = frame.Error
                            ?? BowireStreamErrorEnvelope.TryRead(frame.Json);
                        var eventData = JsonSerializer.Serialize(new
                        {
                            index,
                            data = frame.Json,
                            timestampMs = Environment.TickCount64 - streamStartMs,
                            responseBinary = frame.Binary is null
                                ? null
                                : Convert.ToBase64String(frame.Binary),
                            discriminator = AnnotationKey.Wildcard,
                            interpretations,
                            error = streamError,
                            traceId = frameTraceId,
                        }, BowireEndpointHelpers.JsonOptions);

                        await ctx.Response.WriteAsync($"data: {eventData}\n\n", ctx.RequestAborted);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        index++;
                    }
                }
                else
                {
                    Net.BowireProxyNotice.Report(protocol, serverUrl, ctx);
                    await foreach (var response in protocol.InvokeStreamAsync(
                        serverUrl, service, method, messages, options.ShowInternalServices, metadata, ctx.RequestAborted))
                    {
                        FrameProbingMiddleware.Observe(prober, service, method, response);
                        var interpretations = ResolveLiveInterpretations(
                            annotationStore, service, method, response);
                        var frameTraceId = Tracing.BowireTraceRecorder.Frame(ctx, annotationStore, protocol.Id, service, method, serverUrl, response);
                        // #712 - see the binary path above. A JSON-only
                        // plugin has no typed slot, so it yields the
                        // reserved envelope as its last frame.
                        var streamError = BowireStreamErrorEnvelope.TryRead(response);
                        var eventData = JsonSerializer.Serialize(new
                        {
                            index,
                            data = response,
                            timestampMs = Environment.TickCount64 - streamStartMs,
                            discriminator = AnnotationKey.Wildcard,
                            interpretations,
                            error = streamError,
                            traceId = frameTraceId,
                        }, BowireEndpointHelpers.JsonOptions);

                        await ctx.Response.WriteAsync($"data: {eventData}\n\n", ctx.RequestAborted);
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                        index++;
                    }
                }

                await ctx.Response.WriteAsync("event: done\ndata: {}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Client disconnected — normal for streaming
            }
            // Plugin streaming surface + SSE write surface: 3rd-party
            // transport plus IOException for client disconnect.
#pragma warning disable CA1031 // Do not catch general exception types
            catch (Exception ex)
#pragma warning restore CA1031
            {
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "Streaming invoke failed for {Protocol} {Service}/{Method} at {ServerUrl}",
                    protocol.Id, BowireEndpointHelpers.SafeLog(service), BowireEndpointHelpers.SafeLog(method), BowireEndpointHelpers.SafeLog(serverUrl));
                var errorData = JsonSerializer.Serialize(new { error = ex.Message }, BowireEndpointHelpers.JsonOptions);
                await ctx.Response.WriteAsync($"event: error\ndata: {errorData}\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }).ExcludeFromDescription();

        return endpoints;
    }

    private sealed record InvokeRequest(
        string Service,
        string Method,
        List<string>? Messages,
        Dictionary<string, string>? Metadata,
        string? Protocol)
    {
        /// <summary>
        /// Optional inline transcoding hint. When present, BowireInvokeEndpoints
        /// dispatches directly to <see cref="IInlineHttpInvoker"/> using this method
        /// info instead of looking up the protocol plugin's cache. Set by the
        /// JS layer when the user toggles a transcoded gRPC method to "via HTTP".
        /// </summary>
        public TranscodedMethodInfo? TranscodedMethod { get; init; }

        /// <summary>
        /// #290 — base64-encoded binary request body for Hopp-bar binary
        /// uploads. When present + non-empty the binary payload is materialised
        /// onto a synthetic <c>X-Bowire-Body-Binary</c> metadata triple
        /// (<c>X-Bowire-Body-Binary-Content-Type</c> + filename) and shipped
        /// downstream to the protocol plugin alongside <see cref="Messages"/>.
        /// REST plugin sniffs these out and writes raw bytes to the wire;
        /// other plugins ignore them. base64-in-JSON was chosen over multipart
        /// because it preserves the existing single JSON-body shape — no new
        /// endpoint, no Content-Type-sniffing branch in the POST handler, and
        /// the proxy / recording / telemetry pipeline keeps working unchanged.
        /// Trade-off: ~33% wire overhead. Acceptable for typical Hopp-bar
        /// uploads (a config file, an image, a serialised proto message).
        /// Streaming / multi-MB uploads should switch to a dedicated endpoint.
        /// </summary>
        public string? BodyBinary { get; init; }

        /// <summary>
        /// Content-Type to use for the binary body when <see cref="BodyBinary"/>
        /// is present. Falls back to <c>application/octet-stream</c> when the
        /// caller didn't pin one.
        /// </summary>
        public string? BodyBinaryContentType { get; init; }

        /// <summary>
        /// Original filename of the binary upload. Surfaced to the protocol
        /// plugin via metadata so any downstream Content-Disposition header
        /// the plugin emits carries the original name. Optional.
        /// </summary>
        public string? BodyBinaryName { get; init; }
    }

    /// <summary>
    /// Minimal subset of <see cref="BowireMethodInfo"/> shipped over
    /// the wire when the JS sends a transcoding-mode invoke. Contains only
    /// the fields HttpInvoker actually needs (verb, path, input field names
    /// and their HTTP source bucket). Lets us avoid serializing the entire
    /// gRPC message tree on every call.
    /// </summary>
    private sealed record TranscodedMethodInfo(
        string HttpMethod,
        string HttpPath,
        List<TranscodedFieldInfo>? Fields)
    {
        /// <summary>
        /// Builds a synthetic <see cref="BowireMethodInfo"/> that's
        /// just shaped enough for <see cref="IInlineHttpInvoker"/> to dispatch.
        /// </summary>
        public BowireMethodInfo ToBowireMethodInfo(string service, string method)
        {
            var bowireFields = new List<BowireFieldInfo>();
            if (Fields is not null)
            {
                var i = 1;
                foreach (var f in Fields)
                {
                    bowireFields.Add(new BowireFieldInfo(
                        Name: f.Name,
                        Number: i++,
                        Type: f.Type ?? "string",
                        Label: "optional",
                        IsMap: false,
                        IsRepeated: false,
                        MessageType: null,
                        EnumValues: null)
                    {
                        Source = f.Source
                    });
                }
            }

            var inputType = new BowireMessageInfo(
                Name: method + "Request",
                FullName: service + "." + method + "Request",
                Fields: bowireFields);
            var outputType = new BowireMessageInfo(
                Name: method + "Response",
                FullName: service + "." + method + "Response",
                Fields: []);

            return new BowireMethodInfo(
                Name: method,
                FullName: service + "/" + method,
                ClientStreaming: false,
                ServerStreaming: false,
                InputType: inputType,
                OutputType: outputType,
                MethodType: "Unary")
            {
                HttpMethod = HttpMethod,
                HttpPath = HttpPath
            };
        }
    }

    private sealed record TranscodedFieldInfo(string Name, string? Type, string? Source);

    /// <summary>
    /// Phase-5 helper — resolve the per-frame interpretations against the
    /// effective annotation store. Returns <c>null</c> when the input is
    /// missing or non-JSON so the SSE envelope omits the field (rather than
    /// shipping an empty array on every frame, which would inflate the
    /// recording file). The recorder treats the absence of the field the
    /// same as the absence of annotations.
    /// </summary>
    /// <remarks>
    /// Plugin-side discriminator wiring isn't in place yet — Phase 5 plumbs
    /// <see cref="AnnotationKey.Wildcard"/> as the discriminator value for
    /// every frame, matching the live-detection path's behaviour. Concrete
    /// discriminator resolution is a Phase 6+ concern; the field is on the
    /// SSE envelope (and on the recording-step model) so it round-trips
    /// when a future phase fills it.
    /// </remarks>
    private static IReadOnlyList<RecordedInterpretation>? ResolveLiveInterpretations(
        IAnnotationStore? store, string service, string method, string? frameJson)
    {
        if (store is null) return null;
        if (string.IsNullOrEmpty(frameJson)) return null;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frameJson);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            return RecordingInterpretationBuilder.Build(
                store, service, method, AnnotationKey.Wildcard, doc.RootElement);
        }
    }
}
