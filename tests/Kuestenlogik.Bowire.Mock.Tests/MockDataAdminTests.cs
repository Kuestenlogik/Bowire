// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #1100 — the admin surface over a running mock's data, through its own
/// token-gated control surface: buckets read, set and reset, routes switched
/// off and on, the configuration's buckets and routes reloaded.
/// </summary>
public sealed class MockDataAdminTests : IDisposable
{
    private const string Token = "s3cret";

    private const string Config = """
        {
          "buckets": [
            { "name": "users", "data": [ { "id": 1, "name": "Ada" } ] },
            { "name": "settings", "data": { "theme": "dark" } }
          ],
          "crudRoutes": [
            { "path": "/api/users", "bucket": "users" },
            { "path": "/api/settings", "bucket": "settings" }
          ]
        }
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-mock-admin-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A mock with the configuration, read from a file it can reload, and a recorded step on /api/users.</summary>
    private async Task<(IHost Host, HttpClient Client, string ConfigPath)> StartAsync(bool withConfigFile = true)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(path, Config, Ct);
        var recording = new BowireRecording
        {
            Id = "rec",
            Name = "rec",
            Steps =
            {
                new BowireRecordingStep
                {
                    Id = "recorded-users", Protocol = "rest", Service = "S", Method = "M", MethodType = "Unary",
                    HttpPath = "/api/users", HttpVerb = "GET", Status = "OK", Response = """[{"recorded":true}]""",
                },
            },
        };
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web.UseTestServer().Configure(app =>
            {
                app.UseBowireMock(recording, opts =>
                {
                    opts.Watch = false;
                    opts.ControlToken = Token;
                    opts.MockConfig = MockConfiguration.Parse(Config);
                    opts.MockConfigPath = withConfigFile ? path : null;
                });
            }))
            .StartAsync(Ct);
        return (host, host.GetTestClient(), path);
    }

    private static async Task<HttpResponseMessage> Admin(HttpClient client, HttpMethod method, string sub, string? json = null, string? token = Token)
    {
        using var request = new HttpRequestMessage(method, new Uri("/__bowire/mock/" + sub, UriKind.Relative));
        if (token is not null) request.Headers.Add("X-Bowire-Mock-Token", token);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.SendAsync(request, Ct);
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;

    [Fact]
    public async Task The_Buckets_Are_Listed_With_Their_Shape_And_What_They_Hold_Now()
    {
        var (host, client, _) = await StartAsync();
        using (host)
        {
            using (var _ = await client.PostAsync(new Uri("/api/users", UriKind.Relative),
                new StringContent("""{ "name": "Grace" }""", Encoding.UTF8, "application/json"), Ct)) { }

            using var list = await Admin(client, HttpMethod.Get, "buckets");

            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal("""{"buckets":[{"name":"users","idProperty":"id","kind":"array","count":2},{"name":"settings","idProperty":"id","kind":"object","count":1}]}""",
                (await Json(list)).ToJsonString());
        }
    }

    [Fact]
    public async Task A_Test_Sets_A_Bucket_And_Resets_It_To_Its_Seed()
    {
        var (host, client, _) = await StartAsync();
        using (host)
        {
            using var set = await Admin(client, HttpMethod.Put, "buckets/users", """[ { "id": 7, "name": "Known" } ]""");
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
            var users = JsonNode.Parse(await client.GetStringAsync(new Uri("/api/users", UriKind.Relative), Ct))!;
            Assert.Equal("""[{"id":7,"name":"Known"}]""", users.ToJsonString());

            using var reset = await Admin(client, HttpMethod.Post, "buckets/users/reset");
            Assert.Equal("""[{"id":1,"name":"Ada"}]""", (await Json(reset)).ToJsonString());

            using var _ = await Admin(client, HttpMethod.Put, "buckets/settings", """{ "theme": "blue" }""");
            using var resetAll = await Admin(client, HttpMethod.Post, "buckets/reset");
            Assert.Equal(HttpStatusCode.OK, resetAll.StatusCode);
            using var settings = await Admin(client, HttpMethod.Get, "buckets/settings");
            Assert.Equal("""{"theme":"dark"}""", (await Json(settings)).ToJsonString());
        }
    }

    [Theory]
    [InlineData("buckets/users", """{ "id": 1 }""", "send a JSON array")]
    [InlineData("buckets/users", """[ 1, 2 ]""", "every element must be a JSON object")]
    [InlineData("buckets/settings", """[ ]""", "send a JSON object")]
    [InlineData("buckets/users", """[ { "id": """, "not JSON")]
    public async Task Content_Of_The_Wrong_Shape_Is_Refused_And_Changes_Nothing(string sub, string body, string reason)
    {
        var (host, client, _) = await StartAsync();
        using (host)
        {
            using var refused = await Admin(client, HttpMethod.Put, sub, body);

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains(reason, (await Json(refused))["error"]!.GetValue<string>(), StringComparison.Ordinal);
            using var users = await Admin(client, HttpMethod.Get, "buckets/users");
            Assert.Equal("""[{"id":1,"name":"Ada"}]""", (await Json(users)).ToJsonString());
        }
    }

    [Fact]
    public async Task A_Route_Switched_Off_Leaves_Its_Requests_To_The_Recording()
    {
        var (host, client, _) = await StartAsync();
        using (host)
        {
            using var off = await Admin(client, HttpMethod.Post, "routes/enabled", """{ "path": "/api/users", "enabled": false }""");
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
            Assert.False((await Json(off))["routes"]![0]!["enabled"]!.GetValue<bool>());
            Assert.Equal("""[{"recorded":true}]""", await client.GetStringAsync(new Uri("/api/users", UriKind.Relative), Ct));

            using var on = await Admin(client, HttpMethod.Post, "routes/enabled", """{ "path": "api/users/", "enabled": true }""");
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
            Assert.Contains("Ada", await client.GetStringAsync(new Uri("/api/users", UriKind.Relative), Ct), StringComparison.Ordinal);

            using var unknown = await Admin(client, HttpMethod.Post, "routes/enabled", """{ "path": "/api/ships", "enabled": false }""");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
    }

    [Fact]
    public async Task Reload_Takes_The_Files_Buckets_And_Routes_And_Keeps_What_Did_Not_Change()
    {
        var (host, client, path) = await StartAsync();
        using (host)
        {
            using (var _ = await client.PostAsync(new Uri("/api/users", UriKind.Relative),
                new StringContent("""{ "name": "Grace" }""", Encoding.UTF8, "application/json"), Ct)) { }
            using (var _ = await Admin(client, HttpMethod.Post, "routes/enabled", """{ "path": "/api/settings", "enabled": false }""")) { }

            await File.WriteAllTextAsync(path, """
                {
                  "buckets": [
                    { "name": "users", "data": [ { "id": 1, "name": "Ada" } ] },
                    { "name": "settings", "data": { "theme": "dark" } },
                    { "name": "ships", "data": [] }
                  ],
                  "crudRoutes": [
                    { "path": "/api/users", "bucket": "users" },
                    { "path": "/api/settings", "bucket": "settings" },
                    { "path": "/api/ships", "bucket": "ships" }
                  ]
                }
                """, Ct);
            using var reloaded = await Admin(client, HttpMethod.Post, "reload");

            Assert.Equal(HttpStatusCode.OK, reloaded.StatusCode);
            var body = await Json(reloaded);
            Assert.Equal(2, body["buckets"]![0]!["count"]!.GetValue<int>());          // users kept Grace
            Assert.Equal("ships", body["buckets"]![2]!["name"]!.GetValue<string>());
            Assert.False(body["routes"]![1]!["enabled"]!.GetValue<bool>());           // settings stays off
            Assert.Equal("[]", await client.GetStringAsync(new Uri("/api/ships", UriKind.Relative), Ct));
        }
    }

    [Fact]
    public async Task Reload_Of_A_Broken_File_Is_Refused_And_Changes_Nothing()
    {
        var (host, client, path) = await StartAsync();
        using (host)
        {
            await File.WriteAllTextAsync(path, """{ "crudRoutes": [ { "path": "/api/users", "bucket": "people" } ] }""", Ct);

            using var refused = await Admin(client, HttpMethod.Post, "reload");

            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("people", (await Json(refused))["error"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Contains("Ada", await client.GetStringAsync(new Uri("/api/users", UriKind.Relative), Ct), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Reload_Without_A_Configuration_File_Says_There_Is_Nothing_To_Read()
    {
        var (host, client, _) = await StartAsync(withConfigFile: false);
        using (host)
        {
            using var conflict = await Admin(client, HttpMethod.Post, "reload");

            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("wrong", HttpStatusCode.Unauthorized)]
    public async Task The_Data_Surface_Sits_Behind_The_Control_Token(string? token, HttpStatusCode expected)
    {
        var (host, client, _) = await StartAsync();
        using (host)
        {
            using var response = await Admin(client, HttpMethod.Put, "buckets/users", "[]", token);

            Assert.Equal(expected, response.StatusCode);
            using var users = await Admin(client, HttpMethod.Get, "buckets/users");
            Assert.Contains("Ada", (await Json(users)).ToJsonString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_Unknown_Bucket_And_A_Wrong_Method_Are_Named()
    {
        var (host, client, _) = await StartAsync();
        using (host)
        {
            using var missing = await Admin(client, HttpMethod.Get, "buckets/ships");
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains("ships", (await Json(missing))["error"]!.GetValue<string>(), StringComparison.Ordinal);

            using var wrong = await Admin(client, HttpMethod.Delete, "buckets/users");
            Assert.Equal(HttpStatusCode.MethodNotAllowed, wrong.StatusCode);
            Assert.Equal(["GET", "PUT"], wrong.Content.Headers.Allow);
        }
    }
}
