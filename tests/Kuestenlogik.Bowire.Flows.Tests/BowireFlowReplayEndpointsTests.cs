// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Flows.Tests;

/// <summary>#1051 — the workbench's replay step over HTTP.</summary>
public sealed class BowireFlowReplayEndpointsTests
{
    private static async Task<IHost> BuildHost(IBowireProtocol protocol, Action<BowireOptions>? options = null)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        var host = new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer()
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => new BowireFlowReplayEndpoints().MapEndpoints(e, basePath: string.Empty));
                })
                .ConfigureServices(s =>
                {
                    s.AddRouting().AddSingleton(registry);
                    if (options is not null) s.Configure(options);
                }))
            .Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return host;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync(new Uri("/api/flows/replay", UriKind.Relative), body, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (response.StatusCode, doc.RootElement.Clone());
    }

    [Fact]
    public async Task Plays_The_Inline_Recording_And_Reports_Every_Send()
    {
        var protocol = new FlowReplayTests.SendProtocol();
        using var host = await BuildHost(protocol);
        using var client = host.GetTestClient();

        var (status, body) = await PostAsync(client, new { recording = FlowReplayTests.Recording(), pace = "fast" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("completed").GetBoolean());
        Assert.Equal(3, body.GetProperty("sent").GetInt32());
        Assert.Equal(2, body.GetProperty("skipped").GetInt32());
        Assert.Equal(3, protocol.Received.Count);
    }

    [Fact]
    public async Task A_Refused_Send_Comes_Back_As_The_Reason()
    {
        var protocol = new FlowReplayTests.SendProtocol { Refuse = "Start" };
        using var host = await BuildHost(protocol);
        using var client = host.GetTestClient();

        var (_, body) = await PostAsync(client, new { recording = FlowReplayTests.Recording(), pace = "fast" });

        Assert.False(body.GetProperty("completed").GetBoolean());
        Assert.Contains("was refused: PermissionDenied", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Server_A_Locked_Host_May_Not_Dial_Is_Refused_Before_Any_Send_1168()
    {
        var protocol = new FlowReplayTests.SendProtocol();
        using var host = await BuildHost(protocol, o => { o.LockServerUrl = true; o.ServerUrl = "http://allowed"; });
        using var client = host.GetTestClient();

        var (_, body) = await PostAsync(client, new { recording = FlowReplayTests.Recording(), pace = "fast", serverUrl = "http://169.254.169.254" });

        Assert.False(body.GetProperty("completed").GetBoolean());
        Assert.Equal(0, body.GetProperty("sent").GetInt32());
        Assert.Contains("TARGET_NOT_ALLOWED", body.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(protocol.Received);
    }

    [Fact]
    public async Task A_Replay_Without_A_Recording_Is_Refused()
    {
        using var host = await BuildHost(new FlowReplayTests.SendProtocol());
        using var client = host.GetTestClient();

        var (status, _) = await PostAsync(client, new { pace = "fast" });

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }
}
