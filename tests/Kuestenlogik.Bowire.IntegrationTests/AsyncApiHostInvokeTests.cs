// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.AsyncApi;
using Kuestenlogik.Bowire.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// #1152: an AsyncAPI operation called through a host that maps Bowire as
/// the workbench does. The host keeps its protocol registry in
/// <see cref="BowireHostRegistry"/> and sets it after the plugins'
/// <c>Initialize</c>, so the plugin found no registry and had no binding
/// resolver; every call failed. #1150 rides along: the form wraps a payload
/// that is not an object in <c>value</c>, and the call sends it bare.
/// </summary>
[Collection("BowireProtocolRegistry")]
public sealed class AsyncApiHostInvokeTests : IDisposable
{
    private static readonly string[] WrappedDock = ["""{"value":3}"""];

    public void Dispose() => BowireEndpointHelpers.ResetRegistry();

    [Fact]
    public async Task A_Send_Through_The_Workbench_Host_Reaches_The_Server()
    {
        var ct = TestContext.Current.CancellationToken;

        // The server the document describes: records what it is sent.
        var serverBuilder = WebApplication.CreateSlimBuilder();
        serverBuilder.Logging.ClearProviders();
        serverBuilder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var server = serverBuilder.Build();
        var received = new TaskCompletionSource<(string Path, string Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            received.TrySetResult((ctx.Request.Path, await reader.ReadToEndAsync(ctx.RequestAborted)));
            ctx.Response.StatusCode = StatusCodes.Status202Accepted;
        });
        await server.StartAsync(ct);
        var serverUri = new Uri(server.Urls.First());

        var docPath = Path.Combine(Path.GetTempPath(), $"asyncapi-host-invoke-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(docPath, $"""
            asyncapi: 3.0.0
            info:
              title: Harbor
              version: 1.0.0
            servers:
              harbor:
                host: '{serverUri.Authority}'
                protocol: http
            channels:
              docks:
                address: /docks
                messages:
                  dock:
                    payload:
                      type: integer
            operations:
              joinDock:
                action: send
                channel:
                  $ref: '#/channels/docks'
            """, ct);

        try
        {
            EnsureAsyncApiLoaded();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddBowire();
            await using var app = builder.Build();
            app.MapBowire("/bowire", o => o.ServerUrls.Add(docPath));
            await app.StartAsync(ct);
            using var client = app.GetTestClient();

            // Discover through the plugin instance the host initialised, not
            // /api/services: that runs every plugin's discovery against the
            // document path, which is not what this test is about.
            var asyncApi = BowireEndpointHelpers.GetRegistry().Protocols.OfType<BowireAsyncApiProtocol>().Single();
            Assert.NotEmpty(await asyncApi.DiscoverAsync(docPath, showInternalServices: false, ct));

            var request = JsonSerializer.Serialize(new
            {
                protocol = "asyncapi",
                service = "docks",
                method = "joinDock",
                messages = WrappedDock,
            });
            using var content = new StringContent(request, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(
                new Uri("/bowire/api/invoke?serverUrl=" + Uri.EscapeDataString(docPath), UriKind.Relative), content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            Assert.True(response.IsSuccessStatusCode, body);
            using var result = JsonDocument.Parse(body);
            Assert.True(result.RootElement.GetProperty("status").GetString() == "OK", body);

            // The binding waits for the server's answer, so the request has
            // arrived by the time the call returns OK.
            Assert.True(received.Task.IsCompletedSuccessfully, "The server received nothing.");
            var (path, sent) = await received.Task;
            Assert.Equal("/docks", path);
            Assert.Equal("3", sent);
        }
        finally
        {
            File.Delete(docPath);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnsureAsyncApiLoaded() => _ = typeof(BowireAsyncApiProtocol);
}
