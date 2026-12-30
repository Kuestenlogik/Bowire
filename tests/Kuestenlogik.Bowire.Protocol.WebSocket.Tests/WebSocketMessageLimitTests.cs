// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.WebSockets;
using Kuestenlogik.Bowire.Testing;

namespace Kuestenlogik.Bowire.Protocol.WebSocket.Tests;

/// <summary>
/// A message larger than <see cref="BowireLimits.MaxMessageBytes"/> ends the
/// channel with an error frame instead of being buffered without end.
/// </summary>
public sealed class WebSocketMessageLimitTests
{
    [Fact]
    public async Task A_Message_Over_The_Limit_Closes_The_Channel_With_An_Error()
    {
        var ct = TestContext.Current.CancellationToken;
        HttpListener? bound = null;
        var port = await LoopbackHost.OnAFreePortAsync(p =>
        {
            bound = new HttpListener();
            bound.Prefixes.Add($"http://127.0.0.1:{p}/");
            bound.Start();
            return Task.CompletedTask;
        });
        using var listener = bound!;
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            var ws = (await ctx.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            var chunk = new byte[1024 * 1024];
            try
            {
                // One message, never finished, past the limit.
                for (var sent = 0; sent <= BowireLimits.MaxMessageBytes / chunk.Length + 1 && ws.State == WebSocketState.Open; sent++)
                    await ws.SendAsync(chunk, WebSocketMessageType.Binary, endOfMessage: false, CancellationToken.None);
            }
            catch (WebSocketException) { /* the client closed, as it should */ }
            catch (HttpListenerException) { }
        }, ct);

        await using var channel = await new BowireWebSocketProtocol().OpenAsync($"ws://127.0.0.1:{port}/", null, null, ct);
        await using var frames = channel.ReadResponsesAsync(ct).GetAsyncEnumerator(ct);

        Assert.True(await frames.MoveNextAsync());
        Assert.Contains("exceeds the limit", frames.Current, StringComparison.Ordinal);
        Assert.False(await frames.MoveNextAsync());
        await server.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }
}
