// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Tests.Control;

/// <summary>
/// #1207 — the server reads where the vehicle is out of the map's feeds as the
/// panel reads them: dotted paths with [n] or [Field=value], the feed's filter,
/// and its time path.
/// </summary>
public sealed class RoutePositionTests
{
    private static readonly DateTimeOffset Received = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private static ControlFeed Feed(string path, string match = "", string timePath = "") => new()
    {
        Service = "CoordinateFrame", Method = "ReportPositions", Request = "{}", ValuePath = path, Match = match, TimePath = timePath,
    };

    private const string Twin = """
        {"PositionList":[{"KeyId":"Drone_1","Ellipsoidal":[{"Latitude":47.05,"Longitude":8.31,"Altitude":[512.5]}],
          "Time":{"seconds":"1765540800","nanos":500000000}}]}
        """;

    [Fact]
    public void ReadsLatitudeLongitudeAndAltitude_ByTheirPaths()
    {
        var position = new RoutePosition(Feed("PositionList[0].Ellipsoidal[0].Latitude"), Feed("PositionList[0].Ellipsoidal[0].Longitude"),
            Feed("PositionList[0].Ellipsoidal[0].Altitude[0]"));

        var fix = position.Read(Twin, Received);

        Assert.Equal(new RouteFix(47.05, 8.31, 512.5, Received), fix);
    }

    [Fact]
    public void PicksAListEntryByAFieldOfIt()
    {
        var position = new RoutePosition(Feed("PositionList[KeyId=Drone_1].Ellipsoidal[0].Latitude"),
            Feed("PositionList[KeyId=Drone_1].Ellipsoidal[0].Longitude"), null);

        Assert.Equal(8.31, position.Read(Twin, Received)?.Longitude);
        Assert.Null(position.Read(Twin.Replace("Drone_1", "Drone_2", StringComparison.Ordinal), Received));
    }

    [Fact]
    public void AMessageTheFilterSkips_GivesNoFix()
    {
        var position = new RoutePosition(Feed("PositionList[0].Ellipsoidal[0].Latitude", match: "PositionList[0].KeyId=Drone_2"),
            Feed("PositionList[0].Ellipsoidal[0].Longitude"), null);

        Assert.Null(position.Read(Twin, Received));
    }

    [Fact]
    public void TakesTheTimeTheMessageSays_WhereTheFeedNamesATimePath()
    {
        var position = new RoutePosition(Feed("PositionList[0].Ellipsoidal[0].Latitude", timePath: "PositionList[0].Time"),
            Feed("PositionList[0].Ellipsoidal[0].Longitude"), null);

        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1_765_540_800_500), position.Read(Twin, Received)?.At);
        Assert.Equal(Received, position.Read(Twin.Replace("\"Time\"", "\"Other\"", StringComparison.Ordinal), Received)?.At);
    }

    [Fact]
    public void WithoutAnAltitudeFeed_TheFixHasNone()
    {
        var position = new RoutePosition(Feed("PositionList[0].Ellipsoidal[0].Latitude"), Feed("PositionList[0].Ellipsoidal[0].Longitude"), null);

        Assert.Null(position.Read(Twin, Received)?.Altitude);
    }

    [Theory]
    [InlineData("""{"PositionList":[]}""")]
    [InlineData("""{"PositionList":[{"Ellipsoidal":[{"Latitude":"north","Longitude":8.31}]}]}""")]
    [InlineData("not json")]
    public void AMessageWithoutAPosition_GivesNoFix(string message)
    {
        var position = new RoutePosition(Feed("PositionList[0].Ellipsoidal[0].Latitude"), Feed("PositionList[0].Ellipsoidal[0].Longitude"), null);

        Assert.Null(position.Read(message, Received));
    }
}
