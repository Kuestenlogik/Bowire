// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Mock.State;

namespace Kuestenlogik.Bowire.Mock.Tests;

/// <summary>The collection read of a CRUD route (#1096): filters, sort, page.</summary>
public sealed class MockCollectionQueryTests
{
    private static readonly JsonArray Ships = (JsonArray)JsonNode.Parse("""
        [
          { "id": 1, "name": "Nordstern", "tons": 900,  "port": { "name": "Kiel" } },
          { "id": 2, "name": "Aurora",    "tons": 1200, "port": { "name": "Hamburg" } },
          { "id": 3, "name": "Isabella",  "tons": 80,   "port": { "name": "Kiel" } },
          { "id": 4, "name": "aurora II", "tons": null }
        ]
        """)!;

    private static string[] Names(params (string Key, string[] Values)[] query) =>
        MockCollectionQuery.Apply(Ships, query.Select(q => new KeyValuePair<string, IReadOnlyList<string>>(q.Key, q.Values)))
            .Page.Select(n => n!["name"]!.GetValue<string>()).ToArray();

    [Theory]
    [InlineData("tons_gt", "800", new[] { "Nordstern", "Aurora" })]          // 900 > 800 as numbers, not as text
    [InlineData("tons_lte", "900", new[] { "Nordstern", "Isabella" })]
    [InlineData("tons_ne", "900", new[] { "Aurora", "Isabella", "aurora II" })]   // a missing value is not equal
    [InlineData("name_like", "AURORA", new[] { "Aurora", "aurora II" })]
    [InlineData("name_start", "isa", new[] { "Isabella" })]
    [InlineData("name_end", "II", new[] { "aurora II" })]
    [InlineData("port.name", "Kiel", new[] { "Nordstern", "Isabella" })]
    [InlineData("id_eq", "2", new[] { "Aurora" })]
    public void Each_Operator_Filters_As_Its_Name_Says(string key, string value, string[] expected)
    {
        Assert.Equal(expected, Names((key, [value])));
    }

    [Fact]
    public void Several_Values_Of_One_Field_Match_Any_And_Different_Fields_Must_All_Match()
    {
        Assert.Equal(["Nordstern", "Aurora"], Names(("id", ["1", "2"])));
        Assert.Equal(["Nordstern"], Names(("id", ["1", "2"]), ("port.name", ["Kiel"])));
    }

    [Fact]
    public void Sorting_Takes_Several_Fields_Each_With_Its_Order()
    {
        // Port descending (Kiel before Hamburg), then tons ascending within a port.
        Assert.Equal(["Isabella", "Nordstern", "Aurora"],
            Names(("port.name", ["Kiel", "Hamburg"]), ("_sort", ["port.name,tons"]), ("_order", ["desc,asc"])));
        Assert.Equal(["aurora II", "Isabella", "Nordstern", "Aurora"], Names(("_sort", ["tons"])));   // no value first
    }

    [Fact]
    public void A_Page_Counts_Everything_And_What_Matched()
    {
        var result = MockCollectionQuery.Apply(Ships, [
            new("port.name", ["Kiel"]), new("_limit", ["1"]), new("_page", ["2"])]);

        Assert.Equal(4, result.Total);
        Assert.Equal(2, result.Filtered);
        Assert.Equal("Isabella", Assert.Single(result.Page)!["name"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("first_name", "first_name", "eq")]      // an underscore in the name is not an operator
    [InlineData("first_name_like", "first_name", "like")]
    [InlineData("tons_gte", "tons", "gte")]
    [InlineData("_gt", "_gt", "eq")]
    public void The_Operator_Is_Read_Off_The_End_Of_The_Key(string key, string path, string op)
    {
        Assert.Equal((path, op), MockCollectionQuery.SplitOperator(key));
    }
}
