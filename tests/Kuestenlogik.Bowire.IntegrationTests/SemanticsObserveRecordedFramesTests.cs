// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// #1095 — frames played from a recording reach the detectors a live stream
/// feeds, so the method gets the viewers a live run would: here, the parties
/// of a message for the sequence view.
/// </summary>
public sealed class SemanticsObserveRecordedFramesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddBowire(opts => opts.SchemaHintsPath = string.Empty);
        var app = builder.Build();
        app.MapBowire("/bowire");
        await app.StartAsync(Ct);
        return app;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Recorded_Frames_Give_The_Method_The_Semantics_A_Live_Stream_Would()
    {
        await using var app = await StartAsync();
        var client = app.GetTestClient();

        using var body = Json("""
            { "service": "Tap", "method": "MonitorMessages", "frames": [
                { "sender": "/user/client", "recipient": "/user/orders", "type": "PlaceOrder", "correlationId": "c1", "role": "request" },
                { "sender": "/user/orders", "recipient": "/user/client", "type": "OrderPlaced", "correlationId": "c1", "role": "reply" }
            ] }
            """);
        using var observed = await client.PostAsync(new Uri("/bowire/api/semantics/observe", UriKind.Relative), body, Ct);
        Assert.Equal(HttpStatusCode.OK, observed.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await observed.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("observed").GetInt32());

        var effective = JsonDocument.Parse(await client.GetStringAsync(
            new Uri("/bowire/api/semantics/effective?service=Tap&method=MonitorMessages", UriKind.Relative), Ct));
        var kinds = effective.RootElement.GetProperty("annotations").EnumerateArray()
            .Select(a => a.GetProperty("semantic").GetString()).ToList();
        Assert.Contains("message.sender", kinds);
        Assert.Contains("message.recipient", kinds);
    }

    [Theory]
    [InlineData("""{ "method": "M", "frames": [] }""")]
    [InlineData("""{ "service": "S", "frames": [] }""")]
    [InlineData("not json")]
    public async Task A_Request_Without_Service_And_Method_Is_Refused(string json)
    {
        await using var app = await StartAsync();
        using var body = Json(json);

        using var response = await app.GetTestClient().PostAsync(new Uri("/bowire/api/semantics/observe", UriKind.Relative), body, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Frames_That_Are_Not_Objects_Are_Read_Without_Harm()
    {
        await using var app = await StartAsync();
        using var body = Json("""{ "service": "S", "method": "M", "frames": [ null, "text", 42, { "a": 1 } ] }""");

        using var response = await app.GetTestClient().PostAsync(new Uri("/bowire/api/semantics/observe", UriKind.Relative), body, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("observed").GetInt32());
    }
}
