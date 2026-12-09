// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Protocol.Soap;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// A SOAP call entered by hand, against a service that serves no WSDL
/// (#996). The workbench's freeform form now sends the call's metadata for
/// every protocol; this holds the other half — that the invoke rpc
/// hands it to the SOAP plugin, which addresses the call with it.
/// </summary>
public sealed class SoapByHandInvokeTests
{
    private static readonly string[] BodyParts = ["<a>1</a><b>2</b>"];
    private static readonly string[] JsonArguments = ["{\"a\":1,\"b\":2}"];

    [Fact]
    public async Task Action_And_Namespace_From_The_Metadata_Reach_A_Service_Without_Wsdl()
    {
        var ct = TestContext.Current.CancellationToken;

        // The SOAP service: answers every POST, has no ?wsdl, and records
        // what it was sent.
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var service = builder.Build();
        string? soapAction = null, envelope = null;
        service.Run(async ctx =>
        {
            soapAction = ctx.Request.Headers["SOAPAction"].ToString();
            using var reader = new StreamReader(ctx.Request.Body);
            envelope = await reader.ReadToEndAsync(ctx.RequestAborted);
            ctx.Response.ContentType = "text/xml";
            await ctx.Response.WriteAsync(
                "<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><AddResponse><r>3</r></AddResponse></soap:Body></soap:Envelope>",
                ctx.RequestAborted);
        });
        await service.StartAsync(ct);
        var endpoint = service.Urls.First() + "/calc";

        using var soap = new BowireSoapProtocol();
        await using var host = await InvokeServiceTests.StartAsync(soap);

        // What the freeform form posts for a hand-entered SOAP call: no
        // discovery happened, so service and method are typed names.
        var request = JsonSerializer.Serialize(new
        {
            serverUrl = endpoint,
            protocol = "soap",
            service = "Calculator",
            method = "Add",
            messages = BodyParts,
            metadata = new Dictionary<string, string>
            {
                ["soap_action"] = "urn:calc/Add",
                ["target_namespace"] = "urn:calc",
            },
        });
        using var resp = await host.Post("/api/v1/invoke", request);
        var body = await resp.Content.ReadAsStringAsync(ct);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("\"urn:calc/Add\"", soapAction);
        Assert.NotNull(envelope);
        Assert.Contains("urn:calc", envelope, StringComparison.Ordinal);
        Assert.Contains("Add", envelope, StringComparison.Ordinal);
        Assert.Contains("\"status\":\"OK\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Prepare_Returns_The_Envelope_The_Plugin_Would_Send_And_Refuses_A_Plugin_Without_One()
    {
        // #1064 — the request a code snippet shows, from the plugin that sends it.
        var ct = TestContext.Current.CancellationToken;
        using var soap = new BowireSoapProtocol();
        await using var host = await InvokeServiceTests.StartAsync(soap);
        const string endpoint = "http://127.0.0.1:9/calc";

        using var prepared = await host.Post("/api/v1/invoke:prepare", JsonSerializer.Serialize(new
        {
            serverUrl = endpoint,
            protocol = "soap",
            service = "Calculator",
            method = "Add",
            messages = JsonArguments,
            metadata = new Dictionary<string, string> { ["soap_action"] = "urn:calc/Add", ["target_namespace"] = "urn:calc" },
        }));
        Assert.Equal(HttpStatusCode.OK, prepared.StatusCode);
        var doc = JsonDocument.Parse(await prepared.Content.ReadAsStringAsync(ct)).RootElement;
        Assert.Equal("POST", doc.GetProperty("httpMethod").GetString());
        Assert.Equal(endpoint, doc.GetProperty("url").GetString());
        Assert.Equal("\"urn:calc/Add\"", doc.GetProperty("headers").GetProperty("SOAPAction").GetString());
        var envelope = doc.GetProperty("body").GetString()!;
        Assert.Contains("<Add xmlns=\"urn:calc\">", envelope, StringComparison.Ordinal);
        Assert.Contains("<a>1</a>", envelope, StringComparison.Ordinal);
        Assert.Contains("<b>2</b>", envelope, StringComparison.Ordinal);

        using var refused = await host.Post("/api/v1/invoke:prepare",
            """{ "serverUrl": "http://127.0.0.1:9/calc", "protocol": "rest", "service": "S", "method": "M" }""");
        // The REST plugin is not loaded on this host: the pipeline names the
        // missing plugin rather than calling it a plugin without a preview.
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("NO_PLUGIN", await refused.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
    }
}
