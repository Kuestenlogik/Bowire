// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Protocol.Rest;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #1098 end to end — <c>bowire mock --schema … --derive-buckets</c>: the
/// schema's resources answer as a small backend, everything else as the
/// schema says.
/// </summary>
public sealed class MockDerivedBucketsTests : IDisposable
{
    internal const string PetStore = """
        openapi: 3.0.3
        info: { title: Pets, version: 1.0.0 }
        paths:
          /pets:
            get:
              operationId: listPets
              responses:
                '200':
                  description: OK
                  content:
                    application/json:
                      schema: { type: array, items: { $ref: '#/components/schemas/Pet' } }
            post:
              operationId: createPet
              requestBody:
                content:
                  application/json:
                    schema: { $ref: '#/components/schemas/Pet' }
              responses:
                '201': { description: Created }
          /pets/{petId}:
            get:
              operationId: getPet
              parameters: [ { name: petId, in: path, required: true, schema: { type: integer } } ]
              responses:
                '200':
                  description: OK
                  content:
                    application/json:
                      schema: { $ref: '#/components/schemas/Pet' }
          /health:
            get:
              operationId: health
              responses:
                '200':
                  description: OK
                  content:
                    application/json:
                      schema: { type: object, properties: { status: { type: string, enum: [up] } } }
        components:
          schemas:
            Pet:
              type: object
              required: [id, name]
              properties:
                id: { type: integer }
                name: { type: string }
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-derive-").FullName;

    static MockDerivedBucketsTests()
    {
        BowireOpenApiAdapterRegistry.Register(new Kuestenlogik.Bowire.Protocol.Rest.OpenApi3.OpenApi3Adapter());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<MockServer> StartAsync(bool derive, string? config = null)
    {
        var schema = Path.Combine(_dir, "pets.yaml");
        await File.WriteAllTextAsync(schema, PetStore, Ct);
        string? configPath = null;
        if (config is not null)
        {
            configPath = Path.Combine(_dir, "mock.json");
            await File.WriteAllTextAsync(configPath, config, Ct);
        }
        return await MockServer.StartAsync(new MockServerOptions
        {
            SchemaPath = schema,
            SchemaSources = [new OpenApiMockSchemaSource()],
            Host = "127.0.0.1",
            Port = 0,
            Watch = false,
            DeriveBuckets = derive,
            ControlToken = "t",
            MockConfig = config is null ? null : MockConfiguration.Parse(config),
            MockConfigPath = configPath,
        }, Ct);
    }

    [Fact]
    public async Task The_Schemas_Resource_Remembers_And_The_Rest_Answers_From_The_Schema()
    {
        await using var mock = await StartAsync(derive: true);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{mock.Port}") };

        var pets = JsonNode.Parse(await http.GetStringAsync(new Uri("/pets", UriKind.Relative), Ct))!.AsArray();
        Assert.Equal([1, 2, 3], pets.Select(p => p!["id"]!.GetValue<int>()));
        Assert.All(pets, p => Assert.Equal(System.Text.Json.JsonValueKind.String, p!["name"]!.GetValueKind()));

        using var body = new StringContent("""{ "name": "Rex" }""", Encoding.UTF8, "application/json");
        using var created = await http.PostAsync(new Uri("/pets", UriKind.Relative), body, Ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var rex = JsonNode.Parse(await http.GetStringAsync(new Uri("/pets/4", UriKind.Relative), Ct))!;
        Assert.Equal("Rex", rex["name"]!.GetValue<string>());

        Assert.Contains("up", await http.GetStringAsync(new Uri("/health", UriKind.Relative), Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_The_Flag_The_Schema_Mock_Stays_As_It_Was()
    {
        await using var mock = await StartAsync(derive: false);

        Assert.Null(mock.Handler!.CrudRoutes);
    }

    [Fact]
    public async Task A_Reload_Keeps_The_Derived_Buckets_Under_The_Files_Own()
    {
        await using var mock = await StartAsync(derive: true, config: """
            { "buckets": [ { "name": "notes", "data": [] } ], "crudRoutes": [ { "path": "/notes", "bucket": "notes" } ] }
            """);

        Assert.Equal(["/notes", "/pets"], mock.Handler!.CrudRoutes!.Describe().Select(r => r.Path));
        Assert.True(await mock.Handler.ReloadDataAsync(Ct));
        Assert.Equal(["/notes", "/pets"], mock.Handler.CrudRoutes!.Describe().Select(r => r.Path));
    }
}
