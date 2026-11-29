// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// Data buckets and CRUD routes (#1096): the mock as a small backend that
/// remembers what it was told, until it restarts.
/// </summary>
public sealed class MockCrudRoutesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Config = """
        {
          "buckets": [
            { "name": "users", "data": [
                { "id": 1, "name": "Ada", "age": 36, "address": { "city": "London" } },
                { "id": 2, "name": "Grace", "age": 85, "address": { "city": "Arlington" } },
                { "id": 3, "name": "Linus", "age": 28, "address": { "city": "Helsinki" } }
            ] },
            { "name": "ships", "idProperty": "imo", "data": [ { "imo": "IMO-9", "name": "Nordstern" } ] },
            { "name": "settings", "data": { "theme": "dark", "limits": { "upload": 10 } } }
          ],
          "crudRoutes": [
            { "path": "/api/users", "bucket": "users" },
            { "path": "/api/ships/", "bucket": "ships" },
            { "path": "/api/settings", "bucket": "settings" }
          ]
        }
        """;

    /// <summary>A host with the configuration's routes, a recorded step on /api/users, and a fallback behind the mock.</summary>
    private static async Task<(IHost Host, HttpClient Client)> StartAsync(string config = Config)
    {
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
                    opts.PassThroughOnMiss = true;
                    opts.MockConfig = MockConfiguration.Parse(config);
                });
                app.Run(ctx => ctx.Response.WriteAsync("behind the mock", ctx.RequestAborted));
            }))
            .StartAsync(Ct);
        return (host, host.GetTestClient());
    }

    private static async Task<JsonNode> Json(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string json)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative)) { Content = Body(json) };
        return await client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task What_A_Post_Created_The_Next_Get_Returns_With_The_Next_Id()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var created = await Send(client, HttpMethod.Post, "/api/users", """{ "name": "Margaret", "age": 89 }""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("/api/users/4", created.Headers.Location?.OriginalString);
        Assert.Equal(4, (await Json(created))["id"]!.GetValue<int>());

        using var one = await client.GetAsync(new Uri("/api/users/4", UriKind.Relative), Ct);
        Assert.Equal("Margaret", (await Json(one))["name"]!.GetValue<string>());
        using var all = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.Equal(4, (await Json(all)).AsArray().Count);
    }

    [Fact]
    public async Task A_Restart_Starts_From_The_Seed_Again()
    {
        var (first, client) = await StartAsync();
        using (first)
        {
            using var created = await Send(client, HttpMethod.Post, "/api/users", """{ "name": "Margaret" }""");
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var (second, again) = await StartAsync();
        using var owned = second;
        using var all = await again.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.Equal(3, (await Json(all)).AsArray().Count);
    }

    [Fact]
    public async Task A_Collection_Read_Filters_Sorts_And_Pages_With_Its_Counts()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var page = await client.GetAsync(new Uri("/api/users?age_gte=30&_sort=age&_order=desc&_limit=1&_page=2", UriKind.Relative), Ct);

        Assert.Equal("3", page.Headers.GetValues("X-Total-Count").Single());
        Assert.Equal("2", page.Headers.GetValues("X-Filtered-Count").Single());
        Assert.Equal(["Ada"], (await Json(page)).AsArray().Select(u => u!["name"]!.GetValue<string>()));

        using var nested = await client.GetAsync(new Uri("/api/users?address.city_like=SINK&name_ne=Grace", UriKind.Relative), Ct);
        Assert.Equal(["Linus"], (await Json(nested)).AsArray().Select(u => u!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_Record_Is_Replaced_Patched_And_Deleted_Keeping_Its_Id()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var put = await Send(client, HttpMethod.Put, "/api/users/2", """{ "id": 99, "name": "Grace Hopper" }""");
        Assert.Equal(2, (await Json(put))["id"]!.GetValue<int>());
        Assert.Null((await Json(put))["age"]);

        using var patch = await Send(client, HttpMethod.Patch, "/api/users/1", """{ "age": null, "address": { "zip": "N1" } }""");
        var patched = await Json(patch);
        Assert.Null(patched["age"]);
        Assert.Equal("London", patched["address"]!["city"]!.GetValue<string>());
        Assert.Equal("N1", patched["address"]!["zip"]!.GetValue<string>());

        using var deleted = await client.DeleteAsync(new Uri("/api/users/3", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var gone = await client.GetAsync(new Uri("/api/users/3", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Text_Ids_Get_A_Uuid_And_A_Taken_Id_Is_Refused()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var created = await Send(client, HttpMethod.Post, "/api/ships", """{ "name": "Aurora" }""");
        Assert.True(Guid.TryParse((await Json(created))["imo"]!.GetValue<string>(), out _));

        using var taken = await Send(client, HttpMethod.Post, "/api/ships/", """{ "imo": "IMO-9" }""");
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        using var byId = await client.GetAsync(new Uri("/api/ships/IMO-9", UriKind.Relative), Ct);
        Assert.Equal("Nordstern", (await Json(byId))["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_Collection_Is_Replaced_And_Emptied_Whole()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var put = await Send(client, HttpMethod.Put, "/api/users", """[ { "id": 7, "name": "Only" } ]""");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var all = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.Equal(["Only"], (await Json(all)).AsArray().Select(u => u!["name"]!.GetValue<string>()));

        using var cleared = await client.DeleteAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NoContent, cleared.StatusCode);
        using var none = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.Empty((await Json(none)).AsArray());
    }

    [Fact]
    public async Task An_Object_Bucket_Is_Read_Patched_And_Replaced_Whole()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var patch = await Send(client, HttpMethod.Patch, "/api/settings", """{ "limits": { "upload": 50 } }""");
        var patched = await Json(patch);
        Assert.Equal("dark", patched["theme"]!.GetValue<string>());
        Assert.Equal(50, patched["limits"]!["upload"]!.GetValue<int>());

        using var post = await Send(client, HttpMethod.Post, "/api/settings", "{}");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.Contains("PATCH", post.Content.Headers.Allow);
    }

    [Theory]
    [InlineData("POST", "/api/users", "[1]", HttpStatusCode.BadRequest)]
    [InlineData("POST", "/api/users", "not json", HttpStatusCode.BadRequest)]
    [InlineData("PUT", "/api/users", "{}", HttpStatusCode.BadRequest)]
    [InlineData("PATCH", "/api/users/42", "{}", HttpStatusCode.NotFound)]
    [InlineData("PATCH", "/api/users", "{}", HttpStatusCode.MethodNotAllowed)]
    public async Task A_Request_That_Does_Not_Fit_Is_Refused_Plainly(string method, string path, string body, HttpStatusCode expected)
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var response = await Send(client, new HttpMethod(method), path, body);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task The_Route_Answers_Ahead_Of_The_Recording_And_The_Rest_Passes_Through()
    {
        var (host, client) = await StartAsync();
        using var owned = host;

        using var users = await client.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.DoesNotContain("recorded", await users.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

        using var other = await client.GetAsync(new Uri("/elsewhere", UriKind.Relative), Ct);
        Assert.Equal("behind the mock", await other.Content.ReadAsStringAsync(Ct));
        using var deeper = await client.GetAsync(new Uri("/api/users/1/roles", UriKind.Relative), Ct);
        Assert.Equal("behind the mock", await deeper.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task The_Standalone_Mock_Runs_On_A_Configuration_Of_Crud_Routes_Alone()
    {
        // No recording, no schema: the configuration is the mock.
        await using var server = await MockServer.StartAsync(
            new MockServerOptions { Port = 0, Watch = false, MockConfig = MockConfiguration.Parse(Config) }, Ct);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        using var created = await Send(http, HttpMethod.Post, "/api/users", """{ "name": "Margaret" }""");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var all = await http.GetAsync(new Uri("/api/users", UriKind.Relative), Ct);
        Assert.Equal(4, (await Json(all)).AsArray().Count);
        using var miss = await http.GetAsync(new Uri("/elsewhere", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.NotFound, miss.StatusCode);
    }

    [Fact]
    public async Task Without_Crud_Routes_A_Configuration_Is_No_Source()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var server = await MockServer.StartAsync(
                new MockServerOptions { Port = 0, Watch = false, MockConfig = new MockConfiguration() }, Ct);
        });
    }

    [Theory]
    [InlineData("""{ "crudRoutes": [ { "path": "/x", "bucket": "missing" } ] }""")]
    [InlineData("""{ "buckets": [ { "name": "a" }, { "name": "a" } ], "crudRoutes": [ { "path": "/x", "bucket": "a" } ] }""")]
    [InlineData("""{ "buckets": [ { "name": "a" } ], "crudRoutes": [ { "path": "/", "bucket": "a" } ] }""")]
    public void A_Configuration_That_Does_Not_Add_Up_Is_Refused_At_Start(string config)
    {
        var parsed = MockConfiguration.Parse(config);

        Assert.ThrowsAny<ArgumentException>(() =>
            new State.MockCrudRoutes(new State.MockBucketStore(parsed.Buckets), parsed.CrudRoutes));
    }
}
