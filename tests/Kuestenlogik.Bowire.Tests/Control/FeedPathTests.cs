// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1223: a feed's value path and filter, read on the server as the panel reads
/// them in the browser (control-feeds.js), so the check finds what the
/// instrument will show.
/// </summary>
public sealed class FeedPathTests
{
    private static readonly JsonNode s_message = JsonNode.Parse("""
        {"KeyId":"Drone_1","PositionList":[{"KeyId":"a","Altitude":10},{"KeyId":"b","Altitude":20}],"Speed":null,"Flag":false}
        """)!;

    [Theory]
    [InlineData("KeyId", "\"Drone_1\"")]
    [InlineData("PositionList[1].Altitude", "20")]
    [InlineData("PositionList[KeyId=a].Altitude", "10")]
    [InlineData("Flag", "false")]
    [InlineData("Speed", "null")]
    public void Read_FindsTheValue_ByNameIndexAndPick(string path, string json)
    {
        Assert.True(FeedPath.TryRead(s_message, path, out var value));
        Assert.Equal(json, value?.ToJsonString() ?? "null");
    }

    [Fact]
    public void Read_AnEmptyPath_IsTheWholeMessage_AsThePanelReadsIt()
    {
        Assert.True(FeedPath.TryRead(s_message, "", out var value));
        Assert.Same(s_message, value);
    }

    [Theory]
    [InlineData("Altitude")]
    [InlineData("PositionList[2].Altitude")]
    [InlineData("PositionList[KeyId=z].Altitude")]
    [InlineData("KeyId[0]")]
    [InlineData("Speed.Value")]
    public void Read_ANameOrEntryThatIsNotThere_FindsNothing(string path)
        => Assert.False(FeedPath.TryRead(s_message, path, out _));

    [Theory]
    [InlineData("", true)]
    [InlineData("KeyId=Drone_1", true)]
    [InlineData("KeyId = Drone_1", true)]
    [InlineData("KeyId=Drone_2", false)]
    [InlineData("no-equals-sign", true)]
    public void Matches_AsThePanelFilters(string match, bool expected)
        => Assert.Equal(expected, FeedPath.Matches(s_message, match));
}
