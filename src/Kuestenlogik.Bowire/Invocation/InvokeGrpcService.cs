// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Protobuf;
using Grpc.Core;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invoke.V1;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Duration = Google.Protobuf.WellKnownTypes.Duration;
using ProtoValue = Google.Protobuf.WellKnownTypes.Value;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// <c>bowire.invoke.v1.Invoke</c>: the gRPC capsule around every user-initiated
/// call. Each rpc builds the request's <see cref="BowireInvocationPipeline"/>
/// and maps between the proto messages and the pipeline's types; errors become
/// statuses through <see cref="InvokeStatus"/>.
/// </summary>
internal sealed class InvokeGrpcService : Kuestenlogik.Bowire.Invoke.V1.Invoke.InvokeBase
{
    public override async Task<InvokeResponse> Invoke(InvokeRequest request, ServerCallContext context)
    {
        try
        {
            var (pipeline, call) = Prepare(request, context);
            var outcome = await pipeline.InvokeAsync(call, context.CancellationToken).ConfigureAwait(false);
            var result = outcome.Result;
            var response = new InvokeResponse
            {
                Response = result.Response ?? "",
                DurationMs = result.DurationMs,
                Status = result.Status ?? "",
                TraceId = outcome.TraceId ?? "",
                Discriminator = outcome.Discriminator,
            };
            response.Metadata.Add(result.Metadata);
            if (result.ResponseBinary is { } binary) response.ResponseBinary = ByteString.CopyFrom(binary);
            AddInterpretations(response.Interpretations, outcome.Interpretations);
            return response;
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    public override async Task<PreparedRequest> PrepareInvoke(InvokeRequest request, ServerCallContext context)
    {
        try
        {
            var (pipeline, call) = Prepare(request, context);
            var prepared =await pipeline.PrepareAsync(call, context.CancellationToken).ConfigureAwait(false);
            var message = new PreparedRequest
            {
                HttpMethod = prepared.HttpMethod,
                Url = prepared.Url,
                Body = prepared.Body ?? "",
            };
            foreach (var (key, value) in prepared.Headers) message.Headers[key] = value;
            return message;
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    public override async Task InvokeStream(
        InvokeRequest request, IServerStreamWriter<InvokeStreamEvent> responseStream, ServerCallContext context)
    {
        string? traceId = null;
        var traceSent = false;
        try
        {
            var (pipeline, call) = Prepare(request, context);
            await foreach (var frame in pipeline.StreamAsync(call, id => traceId = id, context.CancellationToken)
                .ConfigureAwait(false))
            {
                if (!traceSent)
                {
                    traceSent = true;
                    await responseStream.WriteAsync(new InvokeStreamEvent { TraceId = traceId ?? "" }).ConfigureAwait(false);
                }
                await responseStream.WriteAsync(new InvokeStreamEvent { Frame = ToMessage(frame) }).ConfigureAwait(false);
            }
            if (!traceSent)
                await responseStream.WriteAsync(new InvokeStreamEvent { TraceId = traceId ?? "" }).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    public override async Task Channel(
        IAsyncStreamReader<ChannelClientMessage> requestStream, IServerStreamWriter<ChannelServerMessage> responseStream,
        ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var options = Options(http);
        try
        {
            await ChannelRpc.RunAsync(
                requestStream.ReadAllAsync(context.CancellationToken),
                message => responseStream.WriteAsync(message),
                BowireInvocationPipeline.ForRequest(options, http),
                BowireEndpointHelpers.ResolveServerUrl(options, http.Request),
                context.CancellationToken).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    // ---- mapping ----

    private static BowireOptions Options(HttpContext http)
        => http.RequestServices.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();

    /// <summary>The pipeline for this call's HTTP request, and the call in the pipeline's terms.</summary>
    private static (BowireInvocationPipeline Pipeline, BowireInvocation Call) Prepare(InvokeRequest request, ServerCallContext context)
    {
        var http = context.GetHttpContext();
        var options = Options(http);
        var serverUrl = string.IsNullOrEmpty(request.ServerUrl)
            ? BowireEndpointHelpers.ResolveServerUrl(options, http.Request)
            : request.ServerUrl;
        return (BowireInvocationPipeline.ForRequest(options, http), ToInvocation(request, serverUrl));
    }

    internal static BowireInvocation ToInvocation(InvokeRequest request, string serverUrl)
        => new(serverUrl, string.IsNullOrEmpty(request.Protocol) ? null : request.Protocol, request.Service,
            request.Method, [.. request.Messages], request.Metadata.Count == 0 ? null : new Dictionary<string, string>(request.Metadata))
        {
            TranscodedMethod = request.TranscodedMethod is { } t && !string.IsNullOrEmpty(t.HttpMethod)
                ? new TranscodedMethodInfo(t.HttpMethod, t.HttpPath,
                    [.. t.Fields.Select(f => new TranscodedFieldInfo(f.Name, NullIfEmpty(f.Type), NullIfEmpty(f.Source)))])
                : null,
            BodyBinary = request.BodyBinary.Memory,
            BodyBinaryContentType = NullIfEmpty(request.BodyBinaryContentType),
            BodyBinaryName = NullIfEmpty(request.BodyBinaryName),
            Deadline = Deadline(request.Deadline),
        };

    /// <summary>#1169 — the request's deadline; a Duration outside what a TimeSpan holds is the caller's error.</summary>
    private static TimeSpan? Deadline(Duration? deadline)
    {
        if (deadline is null) return null;
        try
        {
            return deadline.ToTimeSpan();
        }
        catch (InvalidOperationException ex)
        {
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                "The deadline is not a valid duration: " + ex.Message, inner: ex);
        }
    }

    internal static InvokeFrame ToMessage(BowireInvocationFrame frame)
    {
        var message = new InvokeFrame
        {
            Index = frame.Index,
            Data = frame.Data,
            TimestampMs = frame.TimestampMs,
            Discriminator = frame.Discriminator,
            TraceId = frame.TraceId ?? "",
        };
        if (frame.Binary is { } binary) message.ResponseBinary = ByteString.CopyFrom(binary.Span);
        if (frame.Error is { } error)
            message.Error = new Kuestenlogik.Bowire.Invoke.V1.StreamError { Kind = error.Kind, Message = error.Message, Code = error.Code ?? "" };
        AddInterpretations(message.Interpretations, frame.Interpretations);
        return message;
    }

    private static void AddInterpretations(
        Google.Protobuf.Collections.RepeatedField<Interpretation> target, IReadOnlyList<RecordedInterpretation>? source)
    {
        foreach (var i in source ?? [])
        {
            target.Add(new Interpretation
            {
                Kind = i.Kind,
                Path = i.Path,
                Payload = JsonParser.Default.Parse<ProtoValue>(i.Payload.GetRawText()),
            });
        }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
}
