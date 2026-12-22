// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Kuestenlogik.Bowire.Invoke.V1;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// One duplex channel from open to done, for both forms of
/// <c>bowire.invoke.v1.Invoke/Channel</c>: the gRPC rpc and its WebSocket
/// (<see cref="ChannelSocket"/>). The first message opens the plugin channel
/// through the pipeline; sends are acknowledged, close half-closes, and the
/// plugin's responses go out as frames until the plugin ends its stream. The
/// plugin channel lives exactly as long as this call — no store, no ids — and
/// is disposed however the call ends.
/// </summary>
internal static class ChannelRpc
{
    /// <summary>
    /// Runs the channel. Returns after <c>done</c> was written; throws a
    /// <see cref="BowireInvocationException"/> for a refused or failed call and
    /// an <see cref="OperationCanceledException"/> when <paramref name="ct"/>
    /// fires (the client went away).
    /// </summary>
    public static async Task RunAsync(
        IAsyncEnumerable<ChannelClientMessage> input,
        Func<ChannelServerMessage, Task> write,
        BowireInvocationPipeline pipeline,
        string defaultServerUrl,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(pipeline);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var messages = input.GetAsyncEnumerator(cts.Token);
        try
        {
            if (!await messages.MoveNextAsync().ConfigureAwait(false)
                || messages.Current.MessageCase != ChannelClientMessage.MessageOneofCase.Open)
            {
                throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                    "The first channel message must be 'open'.");
            }

            var open = messages.Current.Open;
            var request = open.Call ?? new InvokeRequest();
            var call = InvokeGrpcService.ToInvocation(request,
                string.IsNullOrEmpty(request.ServerUrl) ? defaultServerUrl : request.ServerUrl) with
            {
                MethodType = string.IsNullOrEmpty(open.MethodType) ? null : open.MethodType,
            };

            await using var opened = await pipeline.OpenChannelAsync(call, cts.Token).ConfigureAwait(false);
            var channel = opened.Channel;

            // The gRPC writer and the WebSocket both take one write at a time;
            // acks and frames come from two loops.
            using var gate = new SemaphoreSlim(1, 1);
            async Task Write(ChannelServerMessage message)
            {
                await gate.WaitAsync(cts.Token).ConfigureAwait(false);
                try { await write(message).ConfigureAwait(false); }
                finally { gate.Release(); }
            }

            await Write(new ChannelServerMessage
            {
                Opened = new ChannelOpened
                {
                    ClientStreaming = channel.IsClientStreaming,
                    ServerStreaming = channel.IsServerStreaming,
                    SubProtocol = channel.NegotiatedSubProtocol ?? "",
                },
            }).ConfigureAwait(false);

            // #1169 — the pumps run under the channel's deadline, when it has one.
            var token = opened.Token(cts.Token);
            // A message the plugin has taken is acknowledged before done, even
            // when the plugin closed the channel because of it and its
            // responses ended first: done waits for the message in hand and
            // ends the input turns, so no sent can follow done.
            var inputTurns = new InputTurns();
            var responses = PumpResponses(opened, pipeline, Write, token);
            var sends = PumpInput(messages, channel, Write, inputTurns, token);
            try
            {
                try
                {
                    // Input that fails first ends the call; input that ends is a
                    // close, after which the responses run out.
                    if (await Task.WhenAny(responses, sends).ConfigureAwait(false) == sends)
                        await sends.ConfigureAwait(false);
                    await responses.ConfigureAwait(false);
                }
                // Past the deadline, however the pumps stopped, the deadline ended them.
                catch (Exception ex) when (BowireInvocationPipeline.DeadlineExceeded(opened, ex) is { } exceeded)
                {
                    throw exceeded;
                }
                // A plugin channel that ends its responses quietly when its
                // token fires has not finished either.
                if (BowireInvocationPipeline.DeadlineExceeded(opened) is { } expired) throw expired;

                await Settle(inputTurns.End()).ConfigureAwait(false);
                await Write(new ChannelServerMessage
                {
                    Done = new ChannelDone { SentCount = channel.SentCount, DurationMs = channel.ElapsedMs },
                }).ConfigureAwait(false);
            }
            finally
            {
                // Both pumps stop before the plugin channel is disposed. After
                // done the input pump ends by this cancellation, which is not a
                // failure; on a failure the first exception has already left.
                await cts.CancelAsync().ConfigureAwait(false);
                await Settle(responses).ConfigureAwait(false);
                await Settle(sends).ConfigureAwait(false);
            }
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            await messages.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task Settle(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { }
    }

    private static async Task PumpResponses(
        BowireOpenedChannel opened, BowireInvocationPipeline pipeline,
        Func<ChannelServerMessage, Task> write, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var index = 0;
        await using var responses = opened.Channel.ReadResponsesAsync(ct).GetAsyncEnumerator(ct);
        while (true)
        {
            string data;
            try
            {
                if (!await responses.MoveNextAsync().ConfigureAwait(false)) return;
                data = responses.Current;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            // The plugin's transport: an unbounded failure surface, reported
            // to the client as the call's status.
            catch (Exception ex)
            {
                throw new BowireInvocationException(BowireInvocationFailure.UpstreamError, ex.Message, inner: ex);
            }

            var frame = pipeline.ObserveChannelFrame(opened, index++, data, clock.ElapsedMilliseconds);
            await write(new ChannelServerMessage { Frame = InvokeGrpcService.ToMessage(frame) }).ConfigureAwait(false);
        }
    }

    private static async Task PumpInput(
        IAsyncEnumerator<ChannelClientMessage> messages, IBowireChannel channel,
        Func<ChannelServerMessage, Task> write, InputTurns turns, CancellationToken ct)
    {
        while (await messages.MoveNextAsync().ConfigureAwait(false))
        {
            var message = messages.Current;
            // Done has been written: nothing more is taken or acknowledged.
            if (turns.Begin(() => HandleAsync(message)) is not { } handled) return;
            await handled.ConfigureAwait(false);
        }

        // The client ended its input: no more sends.
        if (!channel.IsClosed) await CloseAsync(channel, ct).ConfigureAwait(false);

        async Task HandleAsync(ChannelClientMessage message)
        {
            switch (message.MessageCase)
            {
                case ChannelClientMessage.MessageOneofCase.Send:
                    bool accepted;
                    try
                    {
                        accepted = await channel.SendAsync(message.Send, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsUnreadableMessage(ex) || IsRefusedMessage(ex))
                    {
                        // The user's input, not a broken upstream: this one
                        // message is refused and the session goes on. A
                        // plugin that names why (InvalidInput, Refused) keeps
                        // its own reason.
                        var (code, reason) = InvokeStatus.For(
                            ex is BowireInvocationException typed ? typed.Failure : BowireInvocationFailure.InvalidInput);
                        await write(new ChannelServerMessage
                        {
                            SendRejected = new ChannelSendRejected { Code = (int)code, Message = ex.Message, Reason = reason },
                        }).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception ex)
                    {
                        throw Upstream(ex);
                    }
                    if (!accepted)
                    {
                        throw new BowireInvocationException(BowireInvocationFailure.UpstreamError,
                            "The channel did not accept the message; it may be closed.");
                    }
                    await write(new ChannelServerMessage { Sent = new ChannelSent { Sequence = channel.SentCount } })
                        .ConfigureAwait(false);
                    break;
                case ChannelClientMessage.MessageOneofCase.Close:
                    await CloseAsync(channel, ct).ConfigureAwait(false);
                    break;
                case ChannelClientMessage.MessageOneofCase.Open:
                    throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                        "A channel is opened once; 'open' may only be the first message.");
                default:
                    throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                        "A channel message must be 'open', 'send' or 'close'.");
            }
        }
    }

    /// <summary>
    /// The input pump's turns: one client message at a time, until
    /// <see cref="End"/> — called before done — takes the last turn away.
    /// </summary>
    private sealed class InputTurns
    {
        private readonly Lock _gate = new();
        private Task _current = Task.CompletedTask;
        private bool _ended;

        /// <summary>Starts handling one message; null once the turns have ended.</summary>
        public Task? Begin(Func<Task> handle)
        {
            lock (_gate)
            {
                if (_ended) return null;
                return _current = handle();
            }
        }

        /// <summary>Ends the turns; the returned task is the message still in hand, if any.</summary>
        public Task End()
        {
            lock (_gate)
            {
                _ended = true;
                return _current;
            }
        }
    }

    /// <summary>The plugin's close; a transport that fails there ends the call with its status.</summary>
    private static async Task CloseAsync(IBowireChannel channel, CancellationToken ct)
    {
        try
        {
            await channel.CloseAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Upstream(ex);
        }
    }

    private static BowireInvocationException Upstream(Exception ex)
        => ex as BowireInvocationException
            ?? new BowireInvocationException(BowireInvocationFailure.UpstreamError, ex.Message, inner: ex);

    /// <summary>A message the plugin itself refused or could not read, and said so with a typed failure.</summary>
    private static bool IsRefusedMessage(Exception ex)
        => ex is BowireInvocationException { Failure: BowireInvocationFailure.InvalidInput or BowireInvocationFailure.Refused };

    /// <summary>
    /// A message the plugin could not read — JSON that does not parse or does
    /// not fit the method's input — as opposed to a transport that failed.
    /// </summary>
    private static bool IsUnreadableMessage(Exception ex)
        => ex is System.Text.Json.JsonException or FormatException or ArgumentException
            or Google.Protobuf.InvalidJsonException or Google.Protobuf.InvalidProtocolBufferException;
}
