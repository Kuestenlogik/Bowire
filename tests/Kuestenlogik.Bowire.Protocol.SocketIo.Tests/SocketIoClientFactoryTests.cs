// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Protocol.SocketIo;
using Kuestenlogik.Bowire.Testing;

namespace Kuestenlogik.Bowire.Protocol.SocketIo.Tests;

/// <summary>
/// Every Socket.IO client goes through the host's target policy and carries
/// the call's headers on the handshake, like Bowire's other HTTP clients.
/// </summary>
public sealed class SocketIoClientFactoryTests : IAsyncLifetime
{
    private HttpListener? _listener;
    private int _port;
    private readonly ConcurrentQueue<Dictionary<string, string>> _requests = new();

    private string Url => $"http://127.0.0.1:{_port}";

    public async ValueTask InitializeAsync()
    {
        HttpListener? bound = null;
        _port = await LoopbackHost.OnAFreePortAsync(port =>
        {
            bound = new HttpListener();
            bound.Prefixes.Add($"http://127.0.0.1:{port}/");
            bound.Start();
            return Task.CompletedTask;
        });
        _listener = bound!;
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string h in ctx.Request.Headers) headers[h] = ctx.Request.Headers[h] ?? "";
                _requests.Enqueue(headers);
                ctx.Response.StatusCode = 404; // no Socket.IO here: the client gives up
                ctx.Response.Close();
            }
        });
    }

    public ValueTask DisposeAsync()
    {
        _listener?.Close();
        return ValueTask.CompletedTask;
    }

    private static IDisposable OnlyAllowed(string url) =>
        BowireTargetPolicyScope.Enter(BowireTargetPolicy.For(new BowireOptions { LockServerUrl = true, ServerUrl = url }));

    [Fact]
    public async Task An_Emit_To_A_Target_Outside_The_Policy_Is_Refused_Before_Dialling()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireSocketIoProtocol();

        using (OnlyAllowed("http://allowed.example"))
        {
            await Assert.ThrowsAsync<BowireTargetRefusedException>(() =>
                protocol.InvokeAsync(Url, "Socket.IO", "emit", ["""{"event":"ping"}"""], false, null, ct));
            await Assert.ThrowsAsync<BowireTargetRefusedException>(() =>
                protocol.SubscribeAsync(Url, "Socket.IO", "listen", [], null, ct));
            Assert.Empty(await protocol.DiscoverAsync(Url, false, ct));
        }

        Assert.Empty(_requests);
    }

    [Fact]
    public async Task The_Calls_Headers_Ride_On_The_Handshake_Without_Bowires_Own_Keys()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireSocketIoProtocol();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));

        var metadata = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer t0ken",
            [BowireSocketIoProtocol.NamespaceMetadataKey] = "/harbor",
        };
        try
        {
            await protocol.InvokeAsync(Url, "Socket.IO", "emit", ["""{"event":"ping"}"""], false, metadata, cts.Token);
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            // The stub is no Socket.IO server; only the handshake matters.
        }

        Assert.True(_requests.TryPeek(out var handshake), "the client never reached the server");
        Assert.Equal("Bearer t0ken", handshake["Authorization"]);
        Assert.False(handshake.ContainsKey(BowireSocketIoProtocol.NamespaceMetadataKey));
    }
}
