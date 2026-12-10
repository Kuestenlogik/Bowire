// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Threading.Channels;
using Google.Rpc;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The Drive rpc (#1185), shared by the gRPC stream and its WebSocket form.
/// The first message opens the session; the bindings' channels are opened
/// through the invocation pipeline, so a drive has the rights, target policy
/// and audit of any channel. However the stream ends — close, the client
/// going away, the host stopping — dead-man bindings get their neutral value
/// before the channels close.
/// </summary>
internal static class DriveRpc
{
    public static async Task RunAsync(
        IAsyncEnumerable<DriveClientMessage> input,
        Func<DriveServerMessage, Task> write,
        BowireInvocationPipeline pipeline,
        string defaultServerUrl,
        DriveSessions sessions,
        ControlOptions options,
        TimeProvider time,
        CancellationToken ct)
    {
        var messages = input.GetAsyncEnumerator(ct);
        try
        {
            if (!await messages.MoveNextAsync().ConfigureAwait(false)
                || messages.Current.KindCase != DriveClientMessage.KindOneofCase.Open)
            {
                throw new BowireInvocationException(BowireInvocationFailure.InvalidInput, "The first drive message must be 'open'.");
            }

            var open = messages.Current.Open;
            var serverUrl = string.IsNullOrEmpty(open.ServerUrl) ? defaultServerUrl : open.ServerUrl;
            var protocol = string.IsNullOrEmpty(open.Protocol) ? null : open.Protocol;

            // Session messages leave through one writer, in order.
            var outbox = Channel.CreateUnbounded<DriveServerMessage>(new UnboundedChannelOptions { SingleReader = true });
            var writer = Pump(outbox.Reader, write);

            var session = new DriveSession(
                [.. open.Bindings.Select(ControlRpc.FromMessage)], serverUrl,
                async (service, method, token) => new OpenedChannel(await pipeline.OpenChannelAsync(
                    new BowireInvocation(serverUrl, protocol, service, method, [], null), token).ConfigureAwait(false)),
                options, time, m => outbox.Writer.TryWrite(m));
            var claimed = false;
            var finished = false;
            try
            {
                session.Validate();
                if (sessions.TryClaim(session) is { } busy)
                {
                    throw ControlStatus.Error(Code.FailedPrecondition, "CONTROL_TARGET_BUSY",
                        "Another control panel is driving this target. Close it first.",
                        ("target", busy.Replace('\u001f', ' ')));
                }
                claimed = true;
                await session.OpenAsync(ct).ConfigureAwait(false);
                outbox.Writer.TryWrite(new DriveServerMessage
                {
                    Opened = new DriveOpened { DeadManMs = options.DeadManMs, HeartbeatMs = options.HeartbeatMs, SendIntervalMs = options.SendIntervalMs },
                });

                var closed = false;
                try
                {
                    while (!closed && await messages.MoveNextAsync().ConfigureAwait(false))
                    {
                        var message = messages.Current;
                        switch (message.KindCase)
                        {
                            case DriveClientMessage.KindOneofCase.Input:
                                await session.InputAsync(message.Input.BindingId, message.Input.Value).ConfigureAwait(false);
                                break;
                            case DriveClientMessage.KindOneofCase.Heartbeat:
                                session.Heartbeat();
                                break;
                            case DriveClientMessage.KindOneofCase.Arm:
                                session.Arm();
                                break;
                            case DriveClientMessage.KindOneofCase.Release:
                                await session.NeutraliseAsync("release").ConfigureAwait(false);
                                break;
                            case DriveClientMessage.KindOneofCase.Close:
                                closed = true;
                                break;
                            default:
                                throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                                    "A drive message after 'open' must be input, heartbeat, arm, release or close.");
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
                await session.DisposeAsync().ConfigureAwait(false);
                if (claimed) sessions.Release(session);
                // Done only for a session that ended as asked; a failure ends with its status instead.
                if (finished) outbox.Writer.TryWrite(new DriveServerMessage { Done = new DriveDone() });
                outbox.Writer.TryComplete();
                await writer.ConfigureAwait(false);
            }
        }
        finally
        {
            await messages.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task Pump(ChannelReader<DriveServerMessage> outbox, Func<DriveServerMessage, Task> write)
    {
        await foreach (var message in outbox.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await write(message).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // Do not catch general exception types — the client is gone; the rest of the outbox has nobody to reach.
            catch (Exception)
#pragma warning restore CA1031
            {
                return;
            }
        }
    }

    /// <summary>A pipeline-opened channel; disposing it releases the pipeline's deadline too.</summary>
    private sealed class OpenedChannel(BowireOpenedChannel opened) : IBowireChannel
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
