// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using Google.Protobuf.WellKnownTypes;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1188 — bowire.control.v1 Watch: every feed's streaming method through the
/// invocation pipeline, feeds on the same call sharing one stream, all of
/// their messages written to the one response in the order they arrive.
/// </summary>
internal static class WatchRpc
{
    public static async Task RunAsync(WatchRequest request, Func<WatchEvent, Task> write,
        BowireInvocationPipeline pipeline, string? defaultServerUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(pipeline);
        var serverUrl = string.IsNullOrEmpty(request.ServerUrl) ? defaultServerUrl ?? "" : request.ServerUrl;
        var protocol = string.IsNullOrEmpty(request.Protocol) ? OperateRpc.SchemeProtocol(serverUrl) : request.Protocol;

        // Feeds on the same call share it: one stream, its messages naming them all.
        var calls = request.Feeds
            .Where(f => f.Service.Length > 0 && f.Method.Length > 0)
            .GroupBy(f => (f.Service, f.Method, Request: string.IsNullOrWhiteSpace(f.Request) ? "{}" : f.Request))
            .ToList();
        if (calls.Count == 0) return;

        var outbox = Channel.CreateUnbounded<WatchEvent>(new UnboundedChannelOptions { SingleReader = true });
        var streams = calls.Select(group => RunOneAsync(pipeline,
            new BowireInvocation(serverUrl, protocol, group.Key.Service, group.Key.Method, [group.Key.Request], null),
            [.. group.Select(f => f.Id)], outbox.Writer, ct)).ToList();
        _ = Task.WhenAll(streams).ContinueWith(_ => outbox.Writer.TryComplete(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            await foreach (var e in outbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                await write(e).ConfigureAwait(false);
        }
        // The client left: an ordinary end of a watch, not a failure. Depending on the
        // moment, the read is cancelled or the transport refuses the write ("request is complete").
        catch (Exception ex) when (ct.IsCancellationRequested && ex is OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private static async Task RunOneAsync(BowireInvocationPipeline pipeline, BowireInvocation call, string[] feedIds,
        ChannelWriter<WatchEvent> outbox, CancellationToken ct)
    {
        var ended = new FeedEnded();
        ended.FeedIds.AddRange(feedIds);
        try
        {
            await foreach (var frame in pipeline.StreamAsync(call, null, ct).ConfigureAwait(false))
            {
                var message = new FeedMessage { Data = frame.Data ?? "", Error = frame.Error?.Message ?? "", ReceivedAt = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow) };
                message.FeedIds.AddRange(feedIds);
                outbox.TryWrite(new WatchEvent { Message = message });
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (BowireInvocationException ex)
        {
            ended.Message = ex.Message;
        }
        outbox.TryWrite(new WatchEvent { Ended = ended });
    }
}
