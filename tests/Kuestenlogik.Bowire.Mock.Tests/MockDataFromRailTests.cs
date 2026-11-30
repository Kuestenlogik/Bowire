// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mock.Management;
using Kuestenlogik.Bowire.Mock.State;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Protocol.Rest;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #1097 — the data buckets and CRUD routes of a mock configuration reach a
/// mock the workbench runs: a start takes a configuration (alone, or with a
/// recording or schema), and applying one to the running mock takes its
/// buckets and routes live.
/// </summary>
[Collection("MockHostSerialised")]
public sealed class MockDataFromRailTests
{
    private const string Users = """
        {
          "buckets": [
            { "name": "users", "data": [ { "id": 1, "name": "Ada" } ] },
            { "name": "settings", "data": { "theme": "dark" } }
          ],
          "crudRoutes": [
            { "path": "/users", "bucket": "users" },
            { "path": "/settings", "bucket": "settings" }
          ]
        }
        """;

    private const string WeatherOpenApi = """
        openapi: 3.0.3
        info:
          title: Weather API
          version: 1.0.0
        paths:
          /weather:
            get:
              operationId: getCurrent
              tags: [Weather]
              responses:
                '200':
                  description: OK
                  content:
                    application/json:
                      schema:
                        type: object
                        properties:
                          condition:
                            type: string
                            enum: [sunny]
        """;

    static MockDataFromRailTests()
    {
        BowireOpenApiAdapterRegistry.Register(
            new Kuestenlogik.Bowire.Protocol.Rest.OpenApi3.OpenApi3Adapter());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_Configuration_Alone_Starts_A_Mock_That_Remembers()
    {
        using var host = await BuildHost();
        var api = host.GetTestClient();

        using var started = await Post(api, "/api/mocks", $$"""{ "config": {{Users}}, "label": "backend" }""");
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var (mockId, url) = await SummaryOf(started);

        try
        {
            using var mock = new HttpClient { BaseAddress = new Uri(url) };
            using var created = await Post(mock, "/users", """{ "name": "Grace" }""");
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Equal("/users/2", created.Headers.Location?.OriginalString);

            var grace = JsonNode.Parse(await mock.GetStringAsync(new Uri("/users/2", UriKind.Relative), Ct))!;
            Assert.Equal("Grace", grace["name"]!.GetValue<string>());
        }
        finally
        {
            using var _ = await api.DeleteAsync(new Uri("/api/mocks/" + mockId, UriKind.Relative), Ct);
        }
    }

    [Fact]
    public async Task A_Configuration_That_Does_Not_Add_Up_Starts_Nothing()
    {
        using var host = await BuildHost();
        var api = host.GetTestClient();

        using var refused = await Post(api, "/api/mocks",
            """{ "config": { "crudRoutes": [ { "path": "/users", "bucket": "people" } ] } }""");

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("people", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Empty(host.Services.GetRequiredService<BowireMockHostManager>().List());
    }

    [Fact]
    public async Task A_Schema_Mock_Started_With_A_Configuration_Answers_Both()
    {
        using var host = await BuildHost();
        var api = host.GetTestClient();

        var body = $$"""{ "schemaKind": "openapi", "schemaInline": {{JsonSerializer.Serialize(WeatherOpenApi)}}, "config": {{Users}} }""";
        using var started = await Post(api, "/api/mocks", body);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var (mockId, url) = await SummaryOf(started);

        try
        {
            using var mock = new HttpClient { BaseAddress = new Uri(url) };
            var users = JsonNode.Parse(await mock.GetStringAsync(new Uri("/users", UriKind.Relative), Ct))!.AsArray();
            Assert.Equal("Ada", users[0]!["name"]!.GetValue<string>());

            using var weather = await mock.GetAsync(new Uri("/weather", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, weather.StatusCode);
            Assert.Contains("sunny", await weather.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        }
        finally
        {
            using var _ = await api.DeleteAsync(new Uri("/api/mocks/" + mockId, UriKind.Relative), Ct);
        }
    }

    [Fact]
    public async Task Applying_Keeps_An_Unchanged_Bucket_And_Starts_A_Changed_One_From_Its_Seed()
    {
        using var host = await BuildHost();
        var api = host.GetTestClient();
        using var started = await Post(api, "/api/mocks", $$"""{ "config": {{Users}} }""");
        var (mockId, url) = await SummaryOf(started);

        try
        {
            using var mock = new HttpClient { BaseAddress = new Uri(url) };
            using (var _ = await Post(mock, "/users", """{ "name": "Grace" }""")) { }
            using (var patch = new HttpRequestMessage(HttpMethod.Patch, new Uri("/settings", UriKind.Relative))
                   { Content = new StringContent("""{ "theme": "light" }""", Encoding.UTF8, "application/json") })
            using (var _ = await mock.SendAsync(patch, Ct)) { }

            // Same users bucket, a new seed for settings, and a route moved.
            var next = """
                {
                  "buckets": [
                    { "name": "users", "data": [ { "id": 1, "name": "Ada" } ] },
                    { "name": "settings", "data": { "theme": "blue" } }
                  ],
                  "crudRoutes": [
                    { "path": "/people", "bucket": "users" },
                    { "path": "/settings", "bucket": "settings" }
                  ]
                }
                """;
            using var applied = await Post(api, $"/api/mocks/{mockId}/config/apply", next);
            Assert.Equal(HttpStatusCode.OK, applied.StatusCode);

            var people = JsonNode.Parse(await mock.GetStringAsync(new Uri("/people", UriKind.Relative), Ct))!.AsArray();
            Assert.Equal(["Ada", "Grace"], people.Select(p => p!["name"]!.GetValue<string>()));
            var settings = JsonNode.Parse(await mock.GetStringAsync(new Uri("/settings", UriKind.Relative), Ct))!;
            Assert.Equal("blue", settings["theme"]!.GetValue<string>());
            using var gone = await mock.GetAsync(new Uri("/users", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        }
        finally
        {
            using var _ = await api.DeleteAsync(new Uri("/api/mocks/" + mockId, UriKind.Relative), Ct);
        }
    }

    [Fact]
    public async Task The_Workbench_Reaches_A_Running_Mocks_Data_Without_A_Control_Token()
    {
        // #1100 — the same admin surface as /__bowire/mock/*, under the mock's
        // management API; a manager mock has no control token and needs none.
        using var host = await BuildHost();
        var api = host.GetTestClient();
        using var started = await Post(api, "/api/mocks", $$"""{ "config": {{Users}} }""");
        var (mockId, url) = await SummaryOf(started);

        try
        {
            using (var set = new HttpRequestMessage(HttpMethod.Put, new Uri($"/api/mocks/{mockId}/data/buckets/users", UriKind.Relative))
                   { Content = new StringContent("""[ { "id": 9, "name": "Set" } ]""", Encoding.UTF8, "application/json") })
            using (var response = await api.SendAsync(set, Ct))
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            using var mock = new HttpClient { BaseAddress = new Uri(url) };
            Assert.Contains("\"Set\"", await mock.GetStringAsync(new Uri("/users", UriKind.Relative), Ct), StringComparison.Ordinal);

            using var off = await Post(api, $"/api/mocks/{mockId}/data/routes/enabled", """{ "path": "/users", "enabled": false }""");
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
            using (var gone = await mock.GetAsync(new Uri("/users", UriKind.Relative), Ct))
            {
                Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            }

            using var list = await api.GetAsync(new Uri($"/api/mocks/{mockId}/data/buckets", UriKind.Relative), Ct);
            Assert.Contains("\"count\":1", await list.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
            using var reload = await Post(api, $"/api/mocks/{mockId}/data/reload", "{}");
            Assert.Equal(HttpStatusCode.Conflict, reload.StatusCode);   // the workbench re-applies its stored configuration instead
            using var unknown = await api.GetAsync(new Uri("/api/mocks/no-such-mock/data/buckets", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        finally
        {
            using var _ = await api.DeleteAsync(new Uri("/api/mocks/" + mockId, UriKind.Relative), Ct);
        }
    }

    [Fact]
    public async Task A_Schema_Mock_Started_With_DeriveBuckets_Answers_With_The_Configuration_It_Runs()
    {
        // #1098 — the workbench start derives the schema's resources and hands
        // the configuration back, so the rail keeps it as the mock's own.
        using var host = await BuildHost();
        var api = host.GetTestClient();
        var body = $$"""{ "schemaKind": "openapi", "schemaInline": {{JsonSerializer.Serialize(MockDerivedBucketsTests.PetStore)}}, "deriveBuckets": true }""";
        using var started = await Post(api, "/api/mocks", body);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var answer = JsonNode.Parse(await started.Content.ReadAsStringAsync(Ct))!;
        var mockId = answer["mockId"]!.GetValue<string>();

        try
        {
            Assert.Equal("/pets", answer["derivedRoutes"]![0]!.GetValue<string>());
            Assert.Equal("pets", answer["config"]!["buckets"]![0]!["name"]!.GetValue<string>());
            using var mock = new HttpClient { BaseAddress = new Uri(answer["url"]!.GetValue<string>()) };
            Assert.Equal(3, JsonNode.Parse(await mock.GetStringAsync(new Uri("/pets", UriKind.Relative), Ct))!.AsArray().Count);
        }
        finally
        {
            using var _ = await api.DeleteAsync(new Uri("/api/mocks/" + mockId, UriKind.Relative), Ct);
        }
    }

    [Fact]
    public async Task A_Configuration_That_Does_Not_Add_Up_Changes_Nothing_On_A_Running_Mock()
    {
        using var host = await BuildHost();
        var api = host.GetTestClient();
        using var started = await Post(api, "/api/mocks", $$"""{ "config": {{Users}} }""");
        var (mockId, url) = await SummaryOf(started);

        try
        {
            using var refused = await Post(api, $"/api/mocks/{mockId}/config/apply",
                """{ "auth": { "required": true, "credential": "s3cret" }, "crudRoutes": [ { "path": "/users", "bucket": "people" } ] }""");
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("people", await refused.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);

            // Neither the routes nor the auth requirement changed.
            using var mock = new HttpClient { BaseAddress = new Uri(url) };
            using var users = await mock.GetAsync(new Uri("/users", UriKind.Relative), Ct);
            Assert.Equal(HttpStatusCode.OK, users.StatusCode);
        }
        finally
        {
            using var _ = await api.DeleteAsync(new Uri("/api/mocks/" + mockId, UriKind.Relative), Ct);
        }
    }

    [Fact]
    public async Task A_Configuration_With_An_Auth_Requirement_Guards_Its_Routes_From_The_Start()
    {
        await using var manager = new BowireMockHostManager();
        var config = MockConfiguration.Parse("""
            {
              "auth": { "required": true, "scheme": "bearer", "credential": "s3cret" },
              "buckets": [ { "name": "users", "data": [] } ],
              "crudRoutes": [ { "path": "/users", "bucket": "users" } ]
            }
            """);
        var handle = await manager.StartFromConfigAsync(config, "guarded", port: 0, Ct);

        using var mock = new HttpClient { BaseAddress = new Uri(handle.Url) };
        using var anonymous = await mock.GetAsync(new Uri("/users", UriKind.Relative), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/users", UriKind.Relative));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "s3cret");
        using var authorised = await mock.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, authorised.StatusCode);
    }

    [Fact]
    public async Task A_Mock_From_A_Configuration_Alone_Needs_A_Crud_Route()
    {
        await using var manager = new BowireMockHostManager();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            manager.StartFromConfigAsync(new MockConfiguration(), "empty", port: 0, Ct));
        Assert.Empty(manager.List());
    }

    private static async Task<(string MockId, string Url)> SummaryOf(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        return (doc.RootElement.GetProperty("mockId").GetString()!, doc.RootElement.GetProperty("url").GetString()!);
    }

    private static async Task<HttpResponseMessage> Post(HttpClient client, string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await client.PostAsync(new Uri(path, UriKind.Relative), content, Ct);
    }

    private static async Task<IHost> BuildHost()
    {
        var host = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer()
                   .Configure(app =>
                   {
                       app.UseRouting();
                       app.UseEndpoints(e => e.MapBowireMockManagement(basePath: string.Empty));
                   })
                   .ConfigureServices(s =>
                   {
                       s.AddRouting();
                       s.AddBowireMockManagement(
                           new IBowireMockSchemaSource[] { new OpenApiMockSchemaSource() },
                           Array.Empty<IBowireMockLiveSchemaHandler>(),
                           Array.Empty<IBowireMockHostingExtension>());
                   });
            })
            .Build();
        await host.StartAsync(Ct);
        return host;
    }
}

/// <summary>#1097 — what a bucket keeps when a configuration is applied to a running mock.</summary>
public sealed class MockBucketStoreCarryTests
{
    private static MockDataBucket Bucket(string name, string data, string? idProperty = null) =>
        new() { Name = name, Data = JsonDocument.Parse(data).RootElement.Clone(), IdProperty = idProperty ?? "id" };

    private static string Content(MockBucketStore store, string name) =>
        store.With(name, b => b.Content.ToJsonString());

    [Fact]
    public void A_Bucket_Keeps_Its_Data_Only_While_Its_Definition_Stays_The_Same()
    {
        var before = new MockBucketStore([Bucket("a", "[]"), Bucket("b", "[]"), Bucket("c", "[]")]);
        foreach (var name in new[] { "a", "b", "c" })
            before.With(name, b => { ((JsonArray)b.Content).Add(new JsonObject { ["id"] = 7 }); return 0; });

        var after = new MockBucketStore(
            [Bucket("a", "[]"), Bucket("b", """[ { "id": 1 } ]"""), Bucket("c", "[]", idProperty: "key"), Bucket("d", "[]")],
            carryFrom: before);

        Assert.Equal("""[{"id":7}]""", Content(after, "a"));     // unchanged: keeps what requests put in
        Assert.Equal("""[{"id":1}]""", Content(after, "b"));     // new seed
        Assert.Equal("[]", Content(after, "c"));                 // new id property
        Assert.Equal("[]", Content(after, "d"));                 // new bucket
        after.ResetAll();
        Assert.Equal("[]", Content(after, "a"));                 // the seed is still the configuration's
    }

    [Fact]
    public void A_Carried_Bucket_Is_A_Copy_Not_Shared_With_The_Old_Store()
    {
        var before = new MockBucketStore([Bucket("a", "[]")]);
        var after = new MockBucketStore([Bucket("a", "[]")], carryFrom: before);

        before.With("a", b => { ((JsonArray)b.Content).Add(1); return 0; });

        Assert.Equal("[]", Content(after, "a"));
    }
}
