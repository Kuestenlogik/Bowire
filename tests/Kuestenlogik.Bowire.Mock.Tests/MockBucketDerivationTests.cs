// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Mock.State;
using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>#1098 — the resources a schema mock's recording makes obvious become buckets with CRUD routes.</summary>
public sealed class MockBucketDerivationTests
{
    private static BowireRecordingStep Get(string path, string? response, string verb = "GET") => new()
    {
        Id = verb + path, Protocol = "rest", Service = "S", Method = verb + " " + path, MethodType = "Unary",
        HttpPath = path, HttpVerb = verb, Status = "OK", Response = response,
    };

    [Fact]
    public void A_List_Path_With_An_Item_Path_Of_The_Same_Shape_Is_A_Bucket_With_A_Route()
    {
        var derived = MockBucketDerivation.Derive([
            Get("/pets", """[ { "id": 0, "name": "string", "tag": "string" } ]"""),
            Get("/pets/{petId}", """{ "id": 0, "name": "string", "tag": "string" }"""),
            Get("/pets", null, "POST"),
        ]);

        var bucket = Assert.Single(derived.Buckets);
        Assert.Equal("pets", bucket.Name);
        Assert.Equal("id", bucket.IdProperty);   // the record names its id; the parameter's name does not
        Assert.Equal("""[{"id":1,"name":"string","tag":"string"},{"id":2,"name":"string","tag":"string"},{"id":3,"name":"string","tag":"string"}]""",
            JsonSerializer.Serialize(bucket.Data));
        var route = Assert.Single(derived.CrudRoutes);
        Assert.Equal(("/pets", "pets"), (route.Path, route.Bucket));
    }

    [Fact]
    public void The_Parameter_Names_The_Id_When_The_Record_Carries_It_And_Text_Ids_Stay_Text()
    {
        var derived = MockBucketDerivation.Derive([
            Get("/api/v1/ships", "[]"),
            Get("/api/v1/ships/{imo}", """{ "imo": "IMO-1", "name": "Aurora" }"""),
        ]);

        var bucket = Assert.Single(derived.Buckets);
        Assert.Equal(("ships", "imo"), (bucket.Name, bucket.IdProperty));
        Assert.Equal(["1", "2", "3"], bucket.Data!.Value.EnumerateArray().Select(r => r.GetProperty("imo").GetString()));
        Assert.Equal("/api/v1/ships", Assert.Single(derived.CrudRoutes).Path);
    }

    [Theory]
    [InlineData("/pets", """[ { "id": 0, "name": "x" } ]""", "/pets/{petId}", """{ "id": 0, "species": "x" }""")]   // another shape
    [InlineData("/pets", """{ "total": 1 }""", "/pets/{petId}", """{ "id": 0 }""")]                                 // no list
    [InlineData("/pets", "[]", "/pets/{petId}", "[]")]                                                             // no record
    [InlineData("/owners/{ownerId}/pets", "[]", "/owners/{ownerId}/pets/{petId}", """{ "id": 0 }""")]             // not one literal path
    [InlineData("/pets", "[]", "/pets/{petId}/tags", """{ "id": 0 }""")]                                          // not an item path
    public void A_Pair_That_Is_Not_Obviously_One_Resource_Derives_Nothing(string list, string listed, string item, string record)
    {
        var derived = MockBucketDerivation.Derive([Get(list, listed), Get(item, record)]);

        Assert.Empty(derived.Buckets);
        Assert.Empty(derived.CrudRoutes);
    }

    [Fact]
    public void Two_Collections_Ending_In_The_Same_Word_Get_Their_Own_Buckets()
    {
        var derived = MockBucketDerivation.Derive([
            Get("/a/items", "[]"), Get("/a/items/{id}", """{ "id": 1 }"""),
            Get("/b/items", "[]"), Get("/b/items/{id}", """{ "id": 1 }"""),
        ]);

        Assert.Equal(["items", "items-2"], derived.Buckets.Select(b => b.Name));
        Assert.Equal([("/a/items", "items"), ("/b/items", "items-2")], derived.CrudRoutes.Select(r => (r.Path, r.Bucket)));
    }

    [Fact]
    public void The_Operators_Own_Buckets_And_Routes_Win()
    {
        var derived = MockBucketDerivation.Derive([
            Get("/pets", "[]"), Get("/pets/{id}", """{ "id": 1 }"""),
            Get("/ships", "[]"), Get("/ships/{id}", """{ "id": 1 }"""),
            Get("/crates", "[]"), Get("/crates/{id}", """{ "id": 1 }"""),
        ]);
        var own = MockConfiguration.Parse("""
            {
              "fieldOverrides": [ { "service": "*", "method": "*", "jsonPath": "$.x", "value": 1 } ],
              "buckets": [ { "name": "pets", "data": [] }, { "name": "boats", "data": [] } ],
              "crudRoutes": [ { "path": "/pets", "bucket": "pets" }, { "path": "/ships/", "bucket": "boats" } ]
            }
            """);

        var merged = MockBucketDerivation.Merge(own, derived);

        Assert.Equal(["pets", "boats", "crates"], merged.Buckets.Select(b => b.Name));
        Assert.Equal(["/pets", "/ships/", "/crates"], merged.CrudRoutes.Select(r => r.Path));
        Assert.Single(merged.FieldOverrides);
        Assert.Equal(2, own.Buckets.Count);   // the operator's configuration itself is left as it was
    }
}
