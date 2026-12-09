// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invoke.V1;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// The HTTP form of <c>bowire.invoke.v1.Invoke/Channel</c>, which JSON
/// transcoding cannot carry: a WebSocket at <c>{basePath}/api/v1/channel</c>.
/// Each text frame is one <c>ChannelClientMessage</c> or
/// <c>ChannelServerMessage</c> in proto JSON; the call's outcome is the close
/// code — 1000 on OK, otherwise 4000 + the gRPC status code. A failure first
/// sends the <c>google.rpc.Status</c> as a last text frame (the close reason
/// holds only a truncated message). The open travels as the first message, never
/// in the URL, because its metadata carries credentials.
/// </summary>
internal static class ChannelSocket
{
    // A close reason is at most 123 bytes of UTF-8.
    private const int MaxCloseReasonBytes = 123;

    private static readonly JsonParser s_parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    public static RouteGroupBuilder MapBowireChannelSocket(this RouteGroupBuilder group, BowireOptions options, string basePath)
    {
        group.Map($"{basePath}/api/v1/channel", (HttpContext context) => RunAsync(context, options))
            .ExcludeFromDescription();
        return group;
    }

    private static async Task RunAsync(HttpContext context, BowireOptions options)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("This endpoint takes a WebSocket upgrade.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        // A browser lets a page read a WebSocket of another site, which it
        // never does for a cross-origin POST: without this check any page the
        // operator visits could open a channel through this Bowire.
        if (!OriginAllowed(context.Request, options))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("This origin may not open a Bowire channel. Allow it with Bowire:AllowedChannelOrigins.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        var pipeline = BowireInvocationPipeline.ForRequest(options, context);
        var defaultServerUrl = BowireEndpointHelpers.ResolveServerUrl(options, context.Request);
        var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var run = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        try
        {
            await ServeAsync(socket, run, pipeline, defaultServerUrl, context.RequestAborted).ConfigureAwait(false);
        }
        finally
        {
            // Disposed only after the receive loop and every write finished.
            run.Dispose();
            socket.Dispose();
        }
    }

    /// <summary>
    /// No <c>Origin</c> (not a browser), the request's own origin, or one of
    /// <see cref="BowireOptions.AllowedChannelOrigins"/>.
    /// </summary>
    internal static bool OriginAllowed(HttpRequest request, BowireOptions options)
    {
        var origin = request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed)) return false;

        var own = request.IsHttps ? "https" : "http";
        if (string.Equals(parsed.Scheme, own, StringComparison.OrdinalIgnoreCase)
            && string.Equals(parsed.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var allowed in options.AllowedChannelOrigins)
        {
            if (Uri.TryCreate(allowed, UriKind.Absolute, out var entry)
                && string.Equals(entry.Scheme, parsed.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Authority, parsed.Authority, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task ServeAsync(
        WebSocket socket, CancellationTokenSource run, BowireInvocationPipeline pipeline,
        string defaultServerUrl, CancellationToken aborted)
    {
        var inbox = Channel.CreateUnbounded<ChannelClientMessage>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        var receive = ReceiveAsync(socket, inbox.Writer, run);

        try
        {
            async Task Write(ChannelServerMessage message)
            {
                var bytes = Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message));
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, run.Token).ConfigureAwait(false);
            }

            var status = WebSocketCloseStatus.NormalClosure;
            var reason = "";
            try
            {
                await ChannelRpc.RunAsync(inbox.Reader.ReadAllAsync(run.Token), Write, pipeline, defaultServerUrl, run.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BowireInvocationException || !(ex is OperationCanceledException && run.IsCancellationRequested))
            {
                // A failure the rpc did not classify is still the call's
                // failure: the client gets a status instead of waiting for done.
                var failed = ex as BowireInvocationException
                    ?? new BowireInvocationException(BowireInvocationFailure.UpstreamError, ex.Message, inner: ex);
                // The close reason holds 123 bytes; the whole status — message,
                // reason, metadata — goes out first as the last text frame, the
                // shape a transcoded stream ends with.
                var rpcStatus = InvokeStatus.ToStatus(failed);
                status = (WebSocketCloseStatus)(4000 + rpcStatus.Code);
                reason = Truncate(failed.Message);
                if (socket.State == WebSocketState.Open && !run.IsCancellationRequested)
                {
                    try
                    {
                        await socket.SendAsync(Encoding.UTF8.GetBytes(InvokeStatus.ToJson(rpcStatus)),
                            WebSocketMessageType.Text, endOfMessage: true, run.Token).ConfigureAwait(false);
                    }
                    catch (WebSocketException)
                    {
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (run.IsCancellationRequested)
            {
                // The client went away or closed its side: nobody to tell.
            }

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseOutputAsync(status, reason, aborted).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                    // The client dropped while we closed.
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            // The receive loop ends with the client's close frame or the connection.
            await receive.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads client frames into <paramref name="inbox"/> until the client
    /// closes. A malformed frame completes the inbox with INVALID_INPUT; a close
    /// or a dropped connection cancels the run — a browser closing its tab ends
    /// the plugin channel, not just its input.
    /// </summary>
    private static async Task ReceiveAsync(WebSocket socket, ChannelWriter<ChannelClientMessage> inbox, CancellationTokenSource run)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    inbox.TryComplete();
                    await run.CancelAsync().ConfigureAwait(false);
                    return;
                }

                await message.WriteAsync(buffer.AsMemory(0, result.Count), CancellationToken.None).ConfigureAwait(false);
                if (!result.EndOfMessage) continue;

                ChannelClientMessage parsed;
                try
                {
                    parsed = s_parser.Parse<ChannelClientMessage>(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                }
                catch (InvalidProtocolBufferException ex)
                {
                    inbox.TryComplete(new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                        "A channel message is not valid JSON for bowire.invoke.v1.ChannelClientMessage: " + ex.Message, inner: ex));
                    return;
                }
                catch (InvalidJsonException ex)
                {
                    inbox.TryComplete(new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                        "A channel message is not valid JSON: " + ex.Message, inner: ex));
                    return;
                }
                finally
                {
                    message.SetLength(0);
                }

                inbox.TryWrite(parsed);
            }
        }
        catch (WebSocketException)
        {
            inbox.TryComplete();
            await run.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            inbox.TryComplete();
            await run.CancelAsync().ConfigureAwait(false);
        }
    }

    private static string Truncate(string reason)
    {
        if (Encoding.UTF8.GetByteCount(reason) <= MaxCloseReasonBytes) return reason;
        var cut = reason.Length;
        while (Encoding.UTF8.GetByteCount(reason.AsSpan(0, cut)) > MaxCloseReasonBytes - 3) cut--;
        if (cut > 0 && char.IsHighSurrogate(reason[cut - 1])) cut--;
        return string.Concat(reason.AsSpan(0, cut), "...");
    }
}
