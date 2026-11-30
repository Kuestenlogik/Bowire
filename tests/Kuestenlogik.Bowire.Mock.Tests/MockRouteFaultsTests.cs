// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Mock.Chaos;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #1101 — a route of the mock, a recorded step or a CRUD route, carries its
/// own latency and fault from the configuration.
/// </summary>
public sealed class MockRouteFaultsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Config(string routeFaults) => $$"""
        {
          "buckets": [ { "name": "users", "data": [ { "id": 1, "name": "Ada" } ] } ],
          "crudRoutes": [ { "path": "/api/users", "bucket": "users" } ],
          "routeFaults": {{routeFaults}}
        }
        """;

    private static async Task<(IHost Host, HttpClient Client, MockHandler Handler)> StartAsync(string config, FaultRuleSet? faults = null)
    {
        var recording = new BowireRecording
        {
            Id = "rec",
            Name = "rec",
            Steps =
            {
                new BowireRecordingStep
                {
                    Id = "orders", Protocol = "rest", Service = "Shop", Method = "ListOrders", MethodType = "Unary",
                    HttpPath = "/api/orders", HttpVerb = "GET", Status = "OK", Response = """[{"order":1}]""",
                },
                new BowireRecordingStep
                {
                    Id = "health", Protocol = "rest", Service = "Shop", Method = "Health", MethodType = "Unary",
                    HttpPath = "/health", HttpVerb = "GET", Status = "OK", Response = """{"status":"up"}""",
                },
            },
        };
        MockHandler? handler = null;
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer().Configure(app =>
            {
                app.UseBowireMock(recording, opts =>
                {
                    opts.Watch = false;
                    opts.MockConfig = MockConfiguration.Parse(config);
                    if (faults is not null) opts.Faults = faults;
                    opts.OnHandlerCreated = h => handler = h;
                });
            }))
            .StartAsync(Ct);
        return (host, host.GetTestClient(), handler!);
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task A_Step_Fails_As_Its_Entry_Says_And_The_Others_Answer()
    {
        var (host, client, _) = await StartAsync(Config("""
            [ { "service": "Shop", "method": "ListOrders", "kind": "error", "errorStatusCode": 502 } ]
            """));
        using (host)
        {
            using var failed = await client.GetAsync(new Uri("/api/orders", UriKind.Relative), Ct);
            using var healthy = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);

            Assert.Equal(HttpStatusCode.BadGateway, failed.StatusCode);
            Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
        }
    }

    [Fact]
    public async Task A_Steps_Own_Entry_Wins_Over_The_Mock_Wide_Rules()
    {
        var everywhere = FaultRuleSet.LoadJson("""{ "rules": [ { "kind": "error", "errorStatusCode": 500 } ] }""");
        var (host, client, _) = await StartAsync(Config("""
            [ { "service": "Shop", "method": "Health", "kind": "latency-only" } ]
            """), everywhere);
        using (host)
        {
            using var own = await client.GetAsync(new Uri("/health", UriKind.Relative), Ct);
            using var global = await client.GetAsync(new Uri("/api/orders", UriKind.Relative), Ct);

            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.Equal(HttpStatusCode.InternalServerError, global.StatusCode);
        }
    }

    [Fact]
    public async Task A_Crud_Route_Fails_Only_For_The_Verb_Its_Entry_Names()
    {
        var (host, client, _) = await StartAsync(Config("""
            [ { "crudRoute": "/api/users", "httpMethod": "POST", "kind": "error" } ]
            """));
        using (host)
        {
            using var grace = Body("""{ "name": "Grace" }""");
            using var created = await client.PostAsync(new Uri("/api/users", UriKind.Relative), grace, Ct);
            using var listed = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
            using var record = await client.GetAsync(new Uri("/api/users/1", UriKind.Relative), Ct);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, created.StatusCode);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            Assert.DoesNotContain("Grace", await listed.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, record.StatusCode);
        }
    }

    [Fact]
    public async Task A_Crud_Route_Can_Answer_With_Its_Body_Cut_Short()
    {
        var (host, client, _) = await StartAsync(Config("""
            [ { "crudRoute": "/api/users/", "kind": "partial-response", "partialBytes": 5 } ]
            """));
        using (host)
        {
            using var response = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);

            Assert.Equal(5, (await response.Content.ReadAsByteArrayAsync(Ct)).Length);
        }
    }

    [Fact]
    public async Task A_Crud_Routes_Latency_Delays_Its_Answer()
    {
        var (host, client, _) = await StartAsync(Config("""
            [ { "crudRoute": "/api/users", "latency": { "distribution": "fixed", "valueMs": 80 } } ]
            """));
        using (host)
        {
            var watch = Stopwatch.StartNew();
            using var response = await client.GetAsync(new Uri("/api/users/1", UriKind.Relative), Ct);
            watch.Stop();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(watch.ElapsedMilliseconds >= 75, $"answered after {watch.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public async Task A_Configuration_Applied_To_The_Running_Mock_Brings_Its_Route_Faults()
    {
        var (host, client, handler) = await StartAsync(Config("""
            [ { "crudRoute": "/api/users", "kind": "error" } ]
            """));
        using (host)
        {
            using (var before = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
            }

            handler.ReplaceData(MockConfiguration.Parse(Config("[]")));

            using var after = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        }
    }

    [Theory]
    [InlineData("""[ { "crudRoute": "/api/ships" } ]""", "names no CRUD route '/api/ships'")]
    [InlineData("""[ { "crudRoute": "/api/users", "service": "Shop" } ]""", "keep one")]
    [InlineData("""[ { "kind": "error" } ]""", "names no route")]
    [InlineData("""[ { "method": "Health", "kind": "explode" } ]""", "kind 'explode' unknown")]
    [InlineData("""[ { "method": "Health", "rate": 2 } ]""", "routeFaults[0].rate must be between 0 and 1")]
    [InlineData("""[ { "method": "Health", "latency": { "distribution": "uniform", "minMs": 9, "maxMs": 1 } } ]""", "uniform needs")]
    public void An_Entry_That_Does_Not_Add_Up_Is_Refused_Before_Anything_Changes(string routeFaults, string reason)
    {
        var ex = Assert.Throws<ArgumentException>(() => MockHandler.ValidateData(MockConfiguration.Parse(Config(routeFaults))));

        Assert.Contains(reason, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Configuration_Writes_Back_Only_What_An_Entry_Sets()
    {
        var config = MockConfiguration.Parse("""
            { "routeFaults": [ { "crudRoute": "/api/users", "latency": { "distribution": "Normal", "meanMs": 200, "stdDevMs": 50 } } ] }
            """);

        var entry = JsonDocument.Parse(config.ToJson()).RootElement.GetProperty("routeFaults")[0];

        Assert.Equal(["crudRoute", "latency"], entry.EnumerateObject().Select(p => p.Name));
        Assert.Equal("normal μ200ms σ50ms",
            MockRouteFaults.Compile(config.RouteFaults, ["/api/users"]).ForCrudRoute("/api/users", "GET")!.Latency!.Describe());
        Assert.Throws<JsonException>(() => MockConfiguration.Parse("""{ "routeFaults": null }"""));
    }
}
