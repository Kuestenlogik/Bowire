// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.AsyncApi.Tests;

/// <summary>
/// The server a call dials comes from the AsyncAPI document, not from the URL
/// the endpoints checked. Under a target policy it has to be allowed itself.
/// </summary>
public sealed class TargetPolicyTests : IAsyncLifetime
{
    private HttpListener? _listener;
    private int _port;
    private int _hits;
    private string _docPath = "";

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
                Interlocked.Increment(ref _hits);
                ctx.Response.StatusCode = 200;
                ctx.Response.Close();
            }
        });

        _docPath = Path.Combine(Path.GetTempPath(), $"bowire-asyncapi-policy-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(_docPath, $$"""
            asyncapi: 3.0.0
            info:
              title: Policy
              version: 1.0.0
            servers:
              local:
                host: '127.0.0.1:{{_port}}'
                protocol: http
            channels:
              orders:
                address: '/orders'
            operations:
              sendOrder:
                action: send
                channel:
                  $ref: '#/channels/orders'
            """);
    }

    public ValueTask DisposeAsync()
    {
        _listener?.Close();
        if (File.Exists(_docPath)) File.Delete(_docPath);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_Server_From_The_Document_Outside_The_Policy_Is_Not_Dialled()
    {
        var ct = TestContext.Current.CancellationToken;
        var plugin = new BowireAsyncApiProtocol();
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(new BowireProtocolRegistry())
            .BuildServiceProvider();
        plugin.Initialize(services);
        var service = Assert.Single(await plugin.DiscoverAsync(_docPath, false, ct));
        var method = Assert.Single(service.Methods).Name;

        var policy = BowireTargetPolicy.For(new BowireOptions { LockServerUrl = true, ServerUrl = "http://allowed.example" });
        InvokeResult refused;
        using (BowireTargetPolicyScope.Enter(policy))
        {
            refused = await plugin.InvokeAsync(_docPath, service.Name, method, ["{}"], false, null, ct);
        }

        Assert.Equal("Error", refused.Status);
        Assert.Contains("Target not allowed", refused.Metadata["error"], StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref _hits));

        // Without a policy the same call goes out, so the refusal above is the policy's.
        var sent = await plugin.InvokeAsync(_docPath, service.Name, method, ["{}"], false, null, ct);
        Assert.Equal("OK", sent.Status);
        Assert.Equal(1, Volatile.Read(ref _hits));
    }
}
