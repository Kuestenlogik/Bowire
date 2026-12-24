// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using Google.Rpc;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The Operate rpc (#1185), shared by the gRPC stream and its WebSocket form.
/// The first message opens the session; the bindings' channels are opened
/// through the invocation pipeline, so an operation has the rights, target policy
/// and audit of any channel. However the stream ends — close, the client
/// going away, the host stopping — dead-man bindings get their neutral value
/// before the channels close.
/// </summary>
internal static class OperateRpc
{
    public static async Task RunAsync(
        IAsyncEnumerable<OperateClientMessage> input,
        Func<OperateServerMessage, Task> write,
        BowireInvocationPipeline pipeline,
        string defaultServerUrl,
        OperateSessions sessions,
        ControlOptions options,
        TimeProvider time,
        OperateOwner owner,
        Kuestenlogik.Bowire.Auth.BowireAuditLog? auditLog,
        CancellationToken ct)
    {
        var messages = input.GetAsyncEnumerator(ct);
        try
        {
            if (!await messages.MoveNextAsync().ConfigureAwait(false)
                || messages.Current.KindCase != OperateClientMessage.KindOneofCase.Open)
            {
                throw new BowireInvocationException(BowireInvocationFailure.InvalidInput, "The first operation message must be 'open'.");
            }

            var open = messages.Current.Open;
            var serverUrl = string.IsNullOrEmpty(open.ServerUrl) ? defaultServerUrl : open.ServerUrl;
            var protocol = string.IsNullOrEmpty(open.Protocol) ? SchemeProtocol(serverUrl) : open.Protocol;

            // Session messages leave through one writer, in order.
            var outbox = Channel.CreateUnbounded<OperateServerMessage>(new UnboundedChannelOptions { SingleReader = true });
            var writer = Pump(outbox.Reader, write);

            // #1211: whose session, and its lines in the host's audit log.
            string[] bound = [.. open.Bindings.Select(b => b.Service).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];
            var audit = new OperateAudit(auditLog, owner, serverUrl, bound, open.Cockpit);
            var session = new OperateSession(
                [.. open.Bindings.Select(ControlRpc.FromMessage)], serverUrl,
                async (service, method, token) => new OpenedChannel(await pipeline.OpenChannelAsync(
                    new BowireInvocation(serverUrl, protocol, service, method, [], null), token).ConfigureAwait(false)),
                options, time, m => outbox.Writer.TryWrite(m), sessions, owner, audit.Record)
            {
                // #1338: the feeds its bindings' choices come from.
                Feeds = [.. open.Feeds],
            };
            // #1208/#1214: a mission's calls, through the pipeline as an invoke goes.
            Task Invoke(string service, string method, string json, CancellationToken token) => pipeline.InvokeAsync(
                new BowireInvocation(serverUrl, protocol, service, method, [string.IsNullOrWhiteSpace(json) ? "{}" : json], null), token);
            IAsyncEnumerable<string> Watch(ControlFeed feed, CancellationToken token) => Messages(pipeline,
                new BowireInvocation(serverUrl, protocol, feed.Service, feed.Method,
                    [string.IsNullOrWhiteSpace(feed.Request) ? "{}" : feed.Request], null), token);
            // #1241: a route the person takes over from their assistant flies on here.
            session.Calls = new RouteCalls(Watch, Invoke);
            // #1215: whether the target and the bound services are there, for take and the panel's warning.
            var services = bound;
            using var following = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var joined = false;
            var finished = false;
            try
            {
                session.Validate();
                if (sessions.Stopping)
                    throw ControlStatus.Error(Code.Unavailable, "CONTROL_SHUTTING_DOWN", "Bowire is stopping; no operation starts now.");
                // #1211: opening claims nothing; the targets are claimed with control, at take.
                sessions.Join(session);
                joined = true;
                await session.OpenAsync(ct).ConfigureAwait(false);
                outbox.Writer.TryWrite(new OperateServerMessage
                {
                    Opened = new OperateOpened
                    {
                        DeadManMs = options.DeadManMs, HeartbeatMs = options.HeartbeatMs, SendIntervalMs = options.SendIntervalMs,
                        SessionId = session.Id,
                    },
                });
                _ = session.FollowReachabilityAsync(
                    pipeline.WatchReachabilityAsync(serverUrl, protocol, services, following.Token), following.Token);

                var closed = false;
                try
                {
                    while (!closed && await messages.MoveNextAsync().ConfigureAwait(false))
                    {
                        var message = messages.Current;
                        switch (message.KindCase)
                        {
                            // Neither waits for the target: the loop must go on reading heartbeats.
                            case OperateClientMessage.KindOneofCase.Input:
                                _ = session.InputAsync(message.Input.BindingId, message.Input.Value);
                                break;
                            case OperateClientMessage.KindOneofCase.Heartbeat:
                                session.Heartbeat();
                                break;
                            case OperateClientMessage.KindOneofCase.Take:
                                _ = session.TakeAsync(() => pipeline.GetReachabilityAsync(serverUrl, protocol, services, following.Token),
                                    message.Take.TakeOver);
                                break;
                            case OperateClientMessage.KindOneofCase.Release:
                                _ = session.ReleaseAsync();
                                break;
                            case OperateClientMessage.KindOneofCase.Close:
                                closed = true;
                                break;
                            // #1207: a route, following its position feed through the pipeline as a watch does.
                            case OperateClientMessage.KindOneofCase.Fly:
                                session.Fly(message.Fly, Watch, Invoke);
                                break;
                            case OperateClientMessage.KindOneofCase.Pause:
                                _ = session.PauseAsync();
                                break;
                            case OperateClientMessage.KindOneofCase.Resume:
                                session.Resume();
                                break;
                            case OperateClientMessage.KindOneofCase.Abort:
                                _ = session.AbortAsync(message.Abort, Invoke);
                                break;
                            default:
                                throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                                    "An operation message after 'open' must be input, heartbeat, take, release, fly, pause, resume, abort or close.");
                        }
                    }
                }
                finally
                {
                    // An input that ends without close is a lost panel.
                    if (!closed) await session.NeutraliseAsync("stream_lost").ConfigureAwait(false);
                }
                finished = true;
            }
            finally
            {
                await following.CancelAsync().ConfigureAwait(false);
                try
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    // Whatever closing did, the targets are free and the writer ends.
                    if (joined) sessions.Leave(session);
                    // Done only for a session that ended as asked; a failure ends with its status instead.
                    if (finished) outbox.Writer.TryWrite(new OperateServerMessage { Done = new OperateDone() });
                    outbox.Writer.TryComplete();
                    await writer.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            await messages.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The protocol an address names by its scheme, as <c>onboardapi://twin</c> names
    /// onboardapi. Null for http, https, ws and wss, which several protocols share: the
    /// pipeline picks its default for those.
    /// </summary>
    internal static string? SchemeProtocol(string? serverUrl)
    {
        var end = serverUrl?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (end <= 0) return null;
        var scheme = serverUrl![..end];
        string[] shared = ["http", "https", "ws", "wss"];
        return shared.Any(s => s.Equals(scheme, StringComparison.OrdinalIgnoreCase)) ? null : scheme;
    }

    /// <summary>The messages a streaming call reports; a frame that carries an error instead is skipped.</summary>
    internal static async IAsyncEnumerable<string> Messages(BowireInvocationPipeline pipeline, BowireInvocation call,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in pipeline.StreamAsync(call, null, ct).ConfigureAwait(false))
        {
            if (frame.Data is { } data) yield return data;
        }
    }

    private static async Task Pump(ChannelReader<OperateServerMessage> outbox, Func<OperateServerMessage, Task> write)
    {
        await foreach (var message in outbox.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await write(message).ConfigureAwait(false);
            }
            // Broad catch — the client is gone; the rest of the outbox has nobody to reach. See docs/architecture/control-panel.md#operating.
            catch (Exception)
            {
                return;
            }
        }
    }

    /// <summary>A pipeline-opened channel; disposing it releases the pipeline's deadline too.</summary>
    internal sealed class OpenedChannel(BowireOpenedChannel opened) : IBowireChannel
    {
        public string Id => opened.Channel.Id;
        public bool IsClientStreaming => opened.Channel.IsClientStreaming;
        public bool IsServerStreaming => opened.Channel.IsServerStreaming;
        public int SentCount => opened.Channel.SentCount;
        public bool IsClosed => opened.Channel.IsClosed;
        public long ElapsedMs => opened.Channel.ElapsedMs;
        public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default) => opened.Channel.SendAsync(jsonMessage, ct);
        public Task CloseAsync(CancellationToken ct = default) => opened.Channel.CloseAsync(ct);
        public IAsyncEnumerable<string> ReadResponsesAsync(CancellationToken ct = default) => opened.Channel.ReadResponsesAsync(ct);
        public ValueTask DisposeAsync() => opened.DisposeAsync();
    }
}
