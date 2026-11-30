// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kuestenlogik.Bowire.Mock.Replay;
using Kuestenlogik.Bowire.Mocking;
using Kuestenlogik.Bowire.Protocol.Rest;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>
/// #1099 — request-aware tokens in field overrides and rule responses, fake
/// names, addresses, dates and ids, and a seed that makes every generated
/// value reproducible.
/// </summary>
public sealed partial class MockTemplatingSeedTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-seed-").FullName;

    static MockTemplatingSeedTests()
    {
        BowireOpenApiAdapterRegistry.Register(new Kuestenlogik.Bowire.Protocol.Rest.OpenApi3.OpenApi3Adapter());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
        GC.SuppressFinalize(this);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Config = """
        {
          "fieldOverrides": [
            { "method": "getPet", "jsonPath": "$.name", "value": "{{faker.name}} at {{request.path}}" },
            { "method": "getPet", "jsonPath": "$.tag", "value": "{{uuid}}" },
            { "method": "getPet", "jsonPath": "$.address", "value": "{{faker.address}}" },
            { "method": "getPet", "jsonPath": "$.born", "value": "{{faker.date}}" }
          ],
          "conditionalRules": [
            { "method": "createPet", "when": { "jsonPath": "$.name", "equals": "Rex" },
              "response": { "greeting": "Hello {{request.body.name}}", "id": "{{faker.id}}" } }
          ]
          SEED
        }
        """;

    private async Task<MockServer> StartAsync(long? configSeed, long? optionSeed = null)
    {
        var schema = Path.Combine(_dir, $"pets-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(schema, MockDerivedBucketsTests.PetStore, Ct);
        var config = Config.Replace("SEED", configSeed is { } s ? $", \"seed\": {s}" : "", StringComparison.Ordinal);
        return await MockServer.StartAsync(new MockServerOptions
        {
            SchemaPath = schema,
            SchemaSources = [new OpenApiMockSchemaSource()],
            Host = "127.0.0.1",
            Port = 0,
            Watch = false,
            MockConfig = MockConfiguration.Parse(config),
            Seed = optionSeed,
        }, Ct);
    }

    private static async Task<string> GetPetAsync(MockServer mock, int id = 7)
    {
        using var http = new HttpClient();
        return await http.GetStringAsync(new Uri($"http://127.0.0.1:{mock.Port}/pets/{id}"), Ct);
    }

    [Fact]
    public async Task Overrides_And_Rule_Responses_Resolve_Request_And_Faker_Tokens()
    {
        await using var mock = await StartAsync(configSeed: null);

        var pet = JsonNode.Parse(await GetPetAsync(mock))!;
        Assert.Matches(@"^\w+ \w+ at /pets/7$", pet["name"]!.GetValue<string>());
        Assert.True(Guid.TryParse(pet["tag"]!.GetValue<string>(), out _));
        Assert.Matches(@"^[A-Za-z ]+ \d+, \d{5} \w+$", pet["address"]!.GetValue<string>());

        using var http = new HttpClient();
        using var body = new StringContent("""{ "name": "Rex" }""", Encoding.UTF8, "application/json");
        using var created = await http.PostAsync(new Uri($"http://127.0.0.1:{mock.Port}/pets"), body, Ct);
        var answer = JsonNode.Parse(await created.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal("Hello Rex", answer["greeting"]!.GetValue<string>());
        Assert.Matches(@"^\d+$", answer["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Under_A_Seed_The_Same_Request_Answers_Byte_Identically_Across_Runs()
    {
        string first, again, other;
        await using (var mock = await StartAsync(configSeed: 42))
        {
            first = await GetPetAsync(mock);
            again = await GetPetAsync(mock);
            other = await GetPetAsync(mock, id: 8);
        }
        await using (var restarted = await StartAsync(configSeed: 42))
        {
            Assert.Equal(first, await GetPetAsync(restarted));
        }

        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        // A seeded date counts from a fixed day, not today: it does not move between runs.
        Assert.InRange(DateOnly.Parse(JsonNode.Parse(first)!["born"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture),
            new DateOnly(2025, 1, 1), new DateOnly(2027, 1, 1));
    }

    [Fact]
    public async Task Another_Seed_Or_None_Gives_Other_Values_And_The_Option_Wins_Over_The_Configuration()
    {
        string seeded, reseeded, unseeded1, unseeded2, overridden;
        await using (var mock = await StartAsync(configSeed: 42)) seeded = await GetPetAsync(mock);
        await using (var mock = await StartAsync(configSeed: 43)) reseeded = await GetPetAsync(mock);
        await using (var mock = await StartAsync(configSeed: null))
        {
            unseeded1 = await GetPetAsync(mock);
            unseeded2 = await GetPetAsync(mock);
        }
        await using (var mock = await StartAsync(configSeed: 43, optionSeed: 42)) overridden = await GetPetAsync(mock);

        Assert.NotEqual(seeded, reseeded);
        Assert.NotEqual(unseeded1, unseeded2);
        Assert.Equal(seeded, overridden);
    }

    [Theory]
    [InlineData("phone", @"^\+49 \d{2,3} \d{7}$")]
    [InlineData("company", @"^[A-Za-z ]+ (Ltd|GmbH|Inc|AG|Group|Systems)$")]
    [InlineData("streetAddress", @"^[A-Za-z ]+ \d+$")]
    [InlineData("zip", @"^\d{5}$")]
    [InlineData("id", @"^\d+$")]
    [InlineData("id(5,5)", @"^5$")]
    [InlineData("dateTime", @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")]
    public void Faker_Knows_Addresses_Ids_And_Dates(string spec, string shape)
    {
        Assert.Matches(shape, MockFaker.Generate(spec)!);
    }

    [Fact]
    public void A_Seeded_Sequence_Is_The_Same_Everywhere()
    {
        // The same seed and request give the same values; another request, others.
        var rng = MockRandom.ForRequest(42, "step", "GET", "/pets/7", null);

        Assert.Equal(rng.NextGuid(), MockRandom.ForRequest(42, "step", "GET", "/pets/7", null).NextGuid());
        Assert.Matches(GuidV4(), MockRandom.ForRequest(1, "x").NextGuid().ToString());
        Assert.NotEqual(MockRandom.ForRequest(42, "a").NextUInt32(), MockRandom.ForRequest(42, "b").NextUInt32());
    }

    [GeneratedRegex("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$")]
    private static partial Regex GuidV4();
}
