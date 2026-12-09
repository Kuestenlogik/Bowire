// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// Integration coverage for the channel / auth / plugin endpoint
/// surfaces. The existing <see cref="BowireEndpointTests"/> walks the
/// happy invoke / streaming / recordings paths; this file targets the
/// validation / not-found / shape-of-response branches that round out
/// the same endpoint files. Driven through the shared
/// <see cref="BowireTestFixture"/> so we re-use the same in-process
/// host without a second WebApplication startup tax.
/// </summary>
public sealed class EndpointCoverageTests : IClassFixture<BowireTestFixture>, IDisposable
{
    private readonly HttpClient _client;

    // The upload cases below POST a .proto and an OpenAPI document through
    // the real endpoints, which since #654 puts them on disk. Without a root
    // of its own this suite would write into the developer's own workbench —
    // and leave them there for the next discovery to pick up.
    private readonly TempUserRoot _storage = new("endpoint-coverage");

    public EndpointCoverageTests(BowireTestFixture fixture) => _client = fixture.Client;

    public void Dispose()
    {
        _storage.Dispose();
        GC.SuppressFinalize(this);
    }

    // ---------- BowireAuthEndpoints ----------

    [Fact]
    public async Task CookieJar_Get_MissingEnv_Returns400()
    {
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/auth/cookie-jar", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task CookieJar_Get_WithEnv_ReturnsEnvelope()
    {
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/auth/cookie-jar?env=dev", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("dev", doc.RootElement.GetProperty("env").GetString());
        Assert.True(doc.RootElement.TryGetProperty("cookies", out _));
    }

    [Fact]
    public async Task CookieJar_Delete_MissingEnv_Returns400()
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete,
            new Uri("/bowire/api/auth/cookie-jar", UriKind.Relative));

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task CookieJar_Delete_WithEnv_ReportsClearedCount()
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete,
            new Uri("/bowire/api/auth/cookie-jar?env=dev", UriKind.Relative));

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("dev", doc.RootElement.GetProperty("env").GetString());
        Assert.True(doc.RootElement.TryGetProperty("cleared", out _));
    }

    [Theory]
    [InlineData("/bowire/api/auth/oauth-token")]
    [InlineData("/bowire/api/auth/oauth-code-exchange")]
    [InlineData("/bowire/api/auth/oauth-refresh")]
    [InlineData("/bowire/api/auth/custom-token")]
    public async Task OAuth_Endpoints_Empty_Object_Are_Rejected(string path)
    {
        // `{}` parses but the body's required fields are null —
        // validation lives at the front of every OAuth endpoint and
        // returns 400 before the upstream http-fetch.
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");

        var resp = await _client.PostAsync(new Uri(path, UriKind.Relative), content,
            TestContext.Current.CancellationToken);

        // 4xx is the contract — accept any 400-range so individual
        // endpoints can return BadRequest / UnsupportedMediaType etc.
        // depending on how the body flows through their validator.
        Assert.True((int)resp.StatusCode >= 400 && (int)resp.StatusCode < 500,
            $"Expected 4xx for empty body on {path}, got {(int)resp.StatusCode}");
    }

    [Fact]
    public async Task OauthCallback_GET_ReturnsHtmlShell()
    {
        var resp = await _client.GetAsync(
            new Uri("/bowire/oauth-callback", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.StartsWith("text/html", resp.Content.Headers.ContentType?.MediaType ?? "", StringComparison.Ordinal);
        var html = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- BowirePluginEndpoints ----------

    [Fact]
    public async Task Plugins_List_ReturnsEnvelopeWithPluginsArray()
    {
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/plugins", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("plugins").ValueKind);
    }

    [Fact]
    public async Task Plugins_Health_ReturnsEnvelopeWithPluginsArray()
    {
        // /api/plugins/health surfaces the PluginLoadResult set the
        // loader produced at startup. The integration fixture loads
        // its plugins via the project-reference chain (no plugin-dir
        // walk), so the latest-results store starts empty — confirm
        // the endpoint shape stays correct in that no-op state.
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/plugins/health", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("plugins").ValueKind);
    }

    [Fact]
    public async Task Plugins_Protocols_ReturnsLoadedAndCatalog()
    {
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/plugins/protocols", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        // 'loaded' is what BowireProtocolRegistry currently has registered;
        // 'catalog' is the static protocol-id → package-id map. Both are
        // documented contract — pin the keys so accidental rename surfaces.
        Assert.True(doc.RootElement.TryGetProperty("loaded", out var loaded));
        Assert.Equal(JsonValueKind.Array, loaded.ValueKind);
        Assert.True(doc.RootElement.TryGetProperty("catalog", out var catalog));
        Assert.Equal(JsonValueKind.Object, catalog.ValueKind);
        // The fixture loads grpc + signalr — they have to show up in 'loaded'.
        var loadedIds = loaded.EnumerateArray().Select(e => e.GetString()).ToHashSet();
        Assert.Contains("grpc", loadedIds);
        Assert.Contains("signalr", loadedIds);
    }

    [Fact]
    public async Task Plugins_Install_MissingPackageId_Returns400()
    {
        var body = "{}";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/plugins/install", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("packageId", json, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- BowireUploadEndpoints ----------

    [Fact]
    public async Task ProtoUpload_EmptyBody_Returns400()
    {
        using var content = new StringContent("", Encoding.UTF8, "text/plain");

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/proto/upload", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("proto", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ProtoUpload_ValidContent_ReturnsImportedCount()
    {
        // Tiny proto with one service so the parser returns >0 services.
        const string Proto = """
            syntax = "proto3";
            package demo;
            service Pinger { rpc Ping (Empty) returns (Empty); }
            message Empty {}
            """;
        using var content = new StringContent(Proto, Encoding.UTF8, "text/plain");

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/proto/upload", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("imported", out var imported));
        Assert.True(imported.GetInt32() >= 1);
    }

    [Fact]
    public async Task ProtoUpload_Delete_ClearsStore()
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete,
            new Uri("/bowire/api/proto/upload", UriKind.Relative));

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"cleared\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtoSetUpload_Stores_The_Set_And_Reports_Its_Services()
    {
        using var content = new ByteArrayContent(GrpcDescriptorSetIntegrationTests.GreeterDescriptorSet());

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/protoset/upload?name=greeter.protoset", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("imported").GetInt32() >= 1);
        Assert.Contains("test.Greeter", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtoSetUpload_Of_Proto_Source_Returns400_And_Says_What_To_Send()
    {
        // The mistake this endpoint will see most: the .proto itself, sent
        // where its compiled form belongs.
        using var content = new StringContent("syntax = \"proto3\"; service X {}", Encoding.UTF8, "text/plain");

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/protoset/upload?name=x.protoset", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("descriptor_set_out", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProtoSetUpload_EmptyBody_Returns400()
    {
        using var content = new ByteArrayContent([]);

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/protoset/upload", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task ProtoSetUpload_Delete_ClearsStore()
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete,
            new Uri("/bowire/api/protoset/upload", UriKind.Relative));

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // ---------- /api/schema/upload: one route, routed by kind (#994) ----------

    private async Task<(HttpStatusCode Status, string Json)> PostSchemaAsync(string name, string content)
    {
        using var body = new ByteArrayContent(Encoding.UTF8.GetBytes(content));
        var resp = await _client.PostAsync(
            new Uri("/bowire/api/schema/upload?name=" + Uri.EscapeDataString(name), UriKind.Relative),
            body, TestContext.Current.CancellationToken);
        return (resp.StatusCode, await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SchemaKinds_Lists_What_The_Loaded_Plugins_Import()
    {
        var json = await _client.GetStringAsync(
            new Uri("/bowire/api/schema/kinds", UriKind.Relative), TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(json);
        var kinds = doc.RootElement.GetProperty("kinds").EnumerateArray()
            .ToDictionary(k => k.GetProperty("kind").GetString()!, k => k);

        Assert.Equal("proto", kinds["proto"].GetProperty("plugin").GetString());
        Assert.Equal("grpc", kinds["protoset"].GetProperty("plugin").GetString());
        Assert.Equal("graphql", kinds["graphql-sdl"].GetProperty("plugin").GetString());
        Assert.Equal("rest", kinds["openapi"].GetProperty("plugin").GetString());
        Assert.Contains(".graphql",
            kinds["graphql-sdl"].GetProperty("extensions").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task SchemaUpload_Routes_Sdl_To_The_GraphQL_Plugin_And_Reports_Its_Services()
    {
        var (status, json) = await PostSchemaAsync(
            "harbor.graphql", "type Ship { id: ID! } type Query { ship(id: ID!): Ship }");

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("graphql-sdl", doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal("graphql", doc.RootElement.GetProperty("plugin").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("imported").GetInt32());
        Assert.Equal("Query", doc.RootElement.GetProperty("services")[0].GetString());
        Assert.True(SchemaUploadStore.Has("graphql-sdl"));
    }

    [Fact]
    public async Task SchemaUpload_Refuses_Broken_Sdl_With_The_Parsers_Reason_And_Stores_Nothing()
    {
        var (status, json) = await PostSchemaAsync("harbor.graphql", "type Query { ship(: Ship }");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Not GraphQL SDL", json, StringComparison.Ordinal);
        Assert.False(SchemaUploadStore.Has("graphql-sdl"));
    }

    [Fact]
    public async Task SchemaUpload_Routes_A_Descriptor_Set_By_Its_Extension()
    {
        using var content = new ByteArrayContent(GrpcDescriptorSetIntegrationTests.GreeterDescriptorSet());

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/schema/upload?name=greeter.binpb", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("protoset", doc.RootElement.GetProperty("kind").GetString());
        Assert.Contains("test.Greeter", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaUpload_Routes_A_Proto_To_Cores_Parser()
    {
        var (status, json) = await PostSchemaAsync(
            "beacon.proto", "syntax = \"proto3\"; service Beacon { rpc Ping (P) returns (P); } message P {}");

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("proto", doc.RootElement.GetProperty("kind").GetString());
        Assert.True(doc.RootElement.GetProperty("imported").GetInt32() >= 1);
    }

    [Fact]
    public async Task SchemaUpload_Stores_Json_Nobody_Claims_As_OpenApi()
    {
        var (status, json) = await PostSchemaAsync(
            "demo.json", """{"openapi":"3.0.0","info":{"title":"x","version":"1"}}""");

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("openapi", doc.RootElement.GetProperty("kind").GetString());
        Assert.True(doc.RootElement.GetProperty("uploaded").GetBoolean());
        Assert.True(OpenApiUploadStore.HasUploads);
    }

    private const string EmptyWsdl = "<definitions xmlns=\"http://schemas.xmlsoap.org/wsdl/\"/>";

    private const string EmptyEdmx =
        "<edmx:Edmx xmlns:edmx=\"http://docs.oasis-open.org/odata/ns/edmx\" Version=\"4.0\"><edmx:DataServices>"
        + "<Schema xmlns=\"http://docs.oasis-open.org/odata/ns/edm\" Namespace=\"D\"/></edmx:DataServices></edmx:Edmx>";

    [Theory]
    // Its own extension: the name settles it.
    [InlineData("calc.wsdl", EmptyWsdl, "wsdl", "soap")]
    [InlineData("model.edmx", EmptyEdmx, "edmx", "odata")]
    // A shared extension: the plugins look inside, and OpenAPI is what is left.
    [InlineData("api.json", "{\"openrpc\":\"1.3.2\",\"methods\":[]}", "openrpc", "jsonrpc")]
    [InlineData("api.json", "{\"asyncapi\":\"3.0.0\",\"info\":{\"title\":\"x\",\"version\":\"1\"},\"channels\":{}}", "asyncapi", "asyncapi")]
    [InlineData("api.yaml", "asyncapi: 3.0.0\ninfo:\n  title: x\n  version: '1'\nchannels: {}\n", "asyncapi", "asyncapi")]
    [InlineData("api.yaml", "openapi: 3.0.0\ninfo:\n  title: x\n  version: '1'\npaths: {}\n", "openapi", "rest")]
    // No extension of its own: found by what it is.
    [InlineData("service.xml", EmptyWsdl, "wsdl", "soap")]
    [InlineData("metadata.xml", EmptyEdmx, "edmx", "odata")]
    public async Task SchemaUpload_Routes_Each_Format_To_The_Plugin_That_Reads_It(
        string name, string content, string kind, string plugin)
    {
        var (status, json) = await PostSchemaAsync(name, content);

        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(kind, doc.RootElement.GetProperty("kind").GetString());
        Assert.Equal(plugin, doc.RootElement.GetProperty("plugin").GetString());
        Assert.True(SchemaUploadStore.Has(kind));
    }

    [Fact]
    public async Task SchemaUpload_Refuses_A_Wsdl_That_Is_Not_One_With_What_It_Found()
    {
        var (status, json) = await PostSchemaAsync("calc.wsdl", "<description xmlns=\"http://www.w3.org/ns/wsdl\"/>");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Not WSDL", json, StringComparison.Ordinal);
        Assert.Contains("WSDL 2.0 is not read", json, StringComparison.Ordinal);
        Assert.False(SchemaUploadStore.Has("wsdl"));
    }

    [Fact]
    public async Task SchemaUpload_Finds_The_Reader_For_Sdl_Saved_Under_Another_Extension()
    {
        var (status, json) = await PostSchemaAsync("schema.txt", "type Query { ping: String }");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("graphql-sdl", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaUpload_Refuses_A_File_Nobody_Reads_And_Names_What_Can_Be_Uploaded()
    {
        var (status, json) = await PostSchemaAsync("notes.txt", "nothing a plugin would read");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("notes.txt", json, StringComparison.Ordinal);
        Assert.Contains("GraphQL SDL", json, StringComparison.Ordinal);
        Assert.Contains(".protoset", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaUpload_EmptyBody_Returns400()
    {
        var (status, json) = await PostSchemaAsync("empty.graphql", "   ");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Empty schema file", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SchemaUpload_Delete_Clears_Every_Kind()
    {
        await PostSchemaAsync("harbor.graphql", "type Query { ping: String }");
        await PostSchemaAsync("demo.json", """{"openapi":"3.0.0","info":{"title":"x","version":"1"}}""");
        await PostSchemaAsync("beacon.proto", "syntax = \"proto3\"; service Beacon { rpc Ping (P) returns (P); } message P {}");

        using var req = new HttpRequestMessage(HttpMethod.Delete,
            new Uri("/bowire/api/schema/upload", UriKind.Relative));
        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.False(SchemaUploadStore.HasAny());
    }

    [Fact]
    public async Task OpenApiUpload_EmptyBody_Returns400()
    {
        using var content = new StringContent("", Encoding.UTF8, "application/json");

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/openapi/upload", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("OpenAPI", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenApiUpload_WithName_Query_ReturnsId()
    {
        // Minimal OpenAPI 3 doc — body content isn't validated by the
        // store, the REST plugin parses it lazily on first discovery.
        const string Spec = """{"openapi":"3.0.0","info":{"title":"x","version":"1"}}""";
        using var content = new StringContent(Spec, Encoding.UTF8, "application/json");

        var resp = await _client.PostAsync(
            new Uri("/bowire/api/openapi/upload?name=demo.json", UriKind.Relative),
            content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("uploaded").GetBoolean());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task OpenApiUpload_Delete_ClearsStore()
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete,
            new Uri("/bowire/api/openapi/upload", UriKind.Relative));

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // ---------- BowireWorkspaceEndpoints ----------

    [Fact]
    public async Task Workspace_Get_NoFile_ReturnsEmptyDefaults()
    {
        // The fixture's working directory typically has no .bww — Get
        // should respond with the empty WorkspaceFile shape rather than
        // 404'ing or throwing.
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/workspace", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        // Properties exist (camel-cased by JsonSerializer default for records)
        Assert.True(doc.RootElement.TryGetProperty("urls", out var urls)
            || doc.RootElement.TryGetProperty("Urls", out urls));
        Assert.Equal(JsonValueKind.Array, urls.ValueKind);
    }

    [Fact]
    public async Task Workspace_Put_InvalidJson_Returns400()
    {
        using var req = new HttpRequestMessage(HttpMethod.Put,
            new Uri("/bowire/api/workspace", UriKind.Relative))
        {
            Content = new StringContent("{ broken", Encoding.UTF8, "application/json")
        };

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // ---------- BowireEnvironmentEndpoints ----------

    [Fact]
    public async Task Environments_Get_ReturnsJsonShape()
    {
        var resp = await _client.GetAsync(
            new Uri("/bowire/api/environments", UriKind.Relative),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(json);
        // EnvironmentStore.Load contract: envelope with globals + environments.
        Assert.True(doc.RootElement.TryGetProperty("globals", out _));
        Assert.True(doc.RootElement.TryGetProperty("environments", out _));
    }

    [Fact]
    public async Task Environments_Put_InvalidJson_Returns400()
    {
        using var req = new HttpRequestMessage(HttpMethod.Put,
            new Uri("/bowire/api/environments", UriKind.Relative))
        {
            Content = new StringContent("{ broken", Encoding.UTF8, "application/json")
        };

        var resp = await _client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // Post-#88 ProblemDetails: title reads "Request body isn't
        // valid JSON". Match against "valid JSON" (case-insensitive)
        // which appears in both the title + the parser's own message.
        Assert.Contains("valid JSON", json, StringComparison.OrdinalIgnoreCase);
    }
}
