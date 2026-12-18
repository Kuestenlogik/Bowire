// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Grpc.Core;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The WebSocket form of <c>bowire.control.v1.Control/Operate</c>: one JSON text
/// frame per message, as the gRPC stream carries them. A failure ends with the
/// <c>google.rpc.Status</c> as the last text frame and close code 4000 + the
/// gRPC status code, as the call channel's socket does.
/// </summary>
internal static class OperateSocket
{
    internal const string RouteSuffix = "/api/v1/control/operate";
    private const int MaxCloseReasonBytes = 123;

    /// <summary>
    /// #1191 — the largest message the panel may send. Inputs are a few dozen
    /// bytes and a mission with hundreds of waypoints a few dozen kilobytes; a
    /// larger message is refused before it is buffered further.
    /// </summary>
    internal const int MaxMessageBytes = 1024 * 1024;

    private static readonly JsonParser s_parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));
    private static readonly JsonFormatter s_statusFormatter = new(
        JsonFormatter.Settings.Default.WithTypeRegistry(
            Google.Protobuf.Reflection.TypeRegistry.FromMessages(Google.Rpc.ErrorInfo.Descriptor)));

    public static void Map(IEndpointRouteBuilder endpoints, string basePath)
    {
        var group = string.IsNullOrEmpty(basePath) ? endpoints : endpoints.MapGroup(basePath);
        group.Map(RouteSuffix, RunAsync).ExcludeFromDescription();
    }

    private static async Task RunAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("This endpoint takes a WebSocket upgrade.", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        var options = context.RequestServices.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();
        // As for the call channel: a browser lets any page open a WebSocket to
        // this host, and an operation moves real hardware.
        if (!ChannelSocket.OriginAllowed(context.Request, options))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("This origin may not operation through this Bowire. Allow it with Bowire:AllowedChannelOrigins.", context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        var pipeline = BowireInvocationPipeline.ForRequest(options, context);
        var defaultServerUrl = BowireEndpointHelpers.ResolveServerUrl(options, context.Request);
        var services = context.RequestServices;
        var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
        var run = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var inbox = Channel.CreateUnbounded<OperateClientMessage>(new UnboundedChannelOptions { SingleWriter = true, SingleReader = true });
        var receive = ReceiveAsync(socket, inbox.Writer, run);
        try
        {
            async Task Write(OperateServerMessage message)
            {
                var bytes = Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message));
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, run.Token).ConfigureAwait(false);
            }

            var status = WebSocketCloseStatus.NormalClosure;
            var reason = "";
            try
            {
                await OperateRpc.RunAsync(inbox.Reader.ReadAllAsync(CancellationToken.None), Write, pipeline, defaultServerUrl,
                    services.GetRequiredService<OperateSessions>(), services.GetRequiredService<ControlOptions>(),
                    services.GetService<TimeProvider>() ?? TimeProvider.System,
                    OperateOwner.From(context), services.GetService<Kuestenlogik.Bowire.Auth.BowireAuditLog>(),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is BowireInvocationException or RpcException)
            {
                var rpcStatus = ex is BowireInvocationException typed
                    ? InvokeStatus.ToStatus(typed)
                    : ((RpcException)ex).GetRpcStatus() ?? new Google.Rpc.Status { Code = (int)((RpcException)ex).StatusCode, Message = ex.Message };
                status = (WebSocketCloseStatus)(4000 + rpcStatus.Code);
                reason = Truncate(rpcStatus.Message);
                if (socket.State == WebSocketState.Open && !run.IsCancellationRequested)
                {
                    try
                    {
                        await socket.SendAsync(Encoding.UTF8.GetBytes(s_statusFormatter.Format(rpcStatus)),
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

            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseOutputAsync(status, reason, context.RequestAborted).ConfigureAwait(false);
                }
                catch (WebSocketException)
                {
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
        finally
        {
            await receive.ConfigureAwait(false);
            // Disposed only after the receive loop and every write finished.
            run.Dispose();
            socket.Dispose();
        }
    }

    /// <summary>
    /// Reads frames into the inbox. The inbox ends when the client closes or
    /// the connection drops — the operation reads that end as a lost panel unless
    /// a close message came first.
    /// </summary>
    private static async Task ReceiveAsync(WebSocket socket, ChannelWriter<OperateClientMessage> inbox, CancellationTokenSource run)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (true)
            {
                // Never cancelled: cancelling a pending receive aborts the
                // socket, and the status or close frame still on its way to
                // the client would be lost. The loop ends with the client's
                // close frame or the connection.
                var result = await socket.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    inbox.TryComplete();
                    await run.CancelAsync().ConfigureAwait(false);
                    return;
                }

                if (message.Length + result.Count > MaxMessageBytes)
                {
                    inbox.TryComplete(new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                        $"An operation message is larger than {MaxMessageBytes} bytes."));
                    return;
                }
                await message.WriteAsync(buffer.AsMemory(0, result.Count), CancellationToken.None).ConfigureAwait(false);
                if (!result.EndOfMessage) continue;
                try
                {
                    inbox.TryWrite(s_parser.Parse<OperateClientMessage>(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length)));
                }
                catch (Exception ex) when (ex is InvalidProtocolBufferException or InvalidJsonException)
                {
                    inbox.TryComplete(new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                        "An operation message is not valid JSON for bowire.control.v1.OperateClientMessage: " + ex.Message, inner: ex));
                    return;
                }
                finally
                {
                    message.SetLength(0);
                }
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

/// <summary>Puts <c>UseWebSockets</c> in front of the operation route only, as core does for the call channel.</summary>
internal sealed class OperateWebSocketsStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.UseWhen(
                context => context.Request.Path.Value?.EndsWith(OperateSocket.RouteSuffix, StringComparison.Ordinal) == true,
                operation => operation.UseWebSockets());
            next(app);
        };
}
