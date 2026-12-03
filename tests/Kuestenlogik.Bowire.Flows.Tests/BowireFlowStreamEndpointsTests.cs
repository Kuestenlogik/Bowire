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

/// <summary>
/// #1050 — the workbench's stream expectation over HTTP: open a watch before
/// the step, ask after it whether the frames arrived; a watch that is deleted
/// or awaited is gone.
/// </summary>
public sealed class BowireFlowStreamEndpointsTests
{
    private static async Task<IHost> BuildHost(IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        var host = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer()
                   .Configure(app =>
                   {
                       app.UseRouting();
                       app.UseEndpoints(e => new BowireFlowStreamEndpoints().MapEndpoints(e, basePath: string.Empty));
                   })
                   .ConfigureServices(s => s.AddRouting().AddSingleton(registry));
            })
            .Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return host;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string path, string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var response = await client.PostAsync(new Uri(path, UriKind.Relative), content, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(text);
        return (response.StatusCode, doc.RootElement.Clone());
    }

    [Fact]
    public async Task A_Watch_Opened_Before_The_Step_Sees_The_Frame_And_Ends_With_Its_Await()
    {
        var protocol = new ConfirmingProtocol();
        using var host = await BuildHost(protocol);
        using var client = host.GetTestClient();

        var (status, opened) = await PostAsync(client, "/api/flows/stream-watch",
            """{"protocol":"fake","serverUrl":"fake://x","method":"topic"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(opened.GetProperty("confirmed").GetBoolean());
        var id = opened.GetProperty("id").GetString();

        protocol.Send("""{"payload":"{\"temp\":21.5}"}""");
        var (awaitStatus, result) = await PostAsync(client, $"/api/flows/stream-watch/{id}/await",
            """{"method":"topic","match":[{"kind":"body-path","operator":"equals","target":"payload.temp","expected":"21.5"}],"timeoutMs":30000}""");
        Assert.Equal(HttpStatusCode.OK, awaitStatus);
        Assert.True(result.GetProperty("passed").GetBoolean(), result.GetProperty("message").GetString());

        var (again, _) = await PostAsync(client, $"/api/flows/stream-watch/{id}/await", """{"method":"topic"}""");
        Assert.Equal(HttpStatusCode.NotFound, again);
    }

    [Fact]
    public async Task A_Deleted_Watch_Is_Gone()
    {
        using var host = await BuildHost(new ConfirmingProtocol());
        using var client = host.GetTestClient();
        var (_, opened) = await PostAsync(client, "/api/flows/stream-watch", """{"protocol":"fake","method":"topic"}""");
        var id = opened.GetProperty("id").GetString();

        var deleted = await client.DeleteAsync(new Uri($"/api/flows/stream-watch/{id}", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var (status, _) = await PostAsync(client, $"/api/flows/stream-watch/{id}/await", """{"method":"topic"}""");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task A_Subscribe_That_Fails_Says_Why()
    {
        using var host = await BuildHost(new ConfirmingProtocol { RefuseSubscribe = true });
        using var client = host.GetTestClient();
        var (status, body) = await PostAsync(client, "/api/flows/stream-watch", """{"protocol":"fake","method":"topic"}""");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Contains("refused", body.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Unknown_Protocol_Or_A_Missing_Method_Is_Refused()
    {
        using var host = await BuildHost(new ConfirmingProtocol());
        using var client = host.GetTestClient();

        var (unknown, body) = await PostAsync(client, "/api/flows/stream-watch", """{"protocol":"nope","method":"topic"}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknown);
        Assert.Contains("nope", body.GetProperty("error").GetString(), StringComparison.Ordinal);

        var (missing, _) = await PostAsync(client, "/api/flows/stream-watch", """{"protocol":"fake"}""");
        Assert.Equal(HttpStatusCode.BadRequest, missing);
    }
}
