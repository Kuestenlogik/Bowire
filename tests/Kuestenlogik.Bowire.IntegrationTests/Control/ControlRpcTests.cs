// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.Instruments;
using Kuestenlogik.Bowire.Control.Video;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1185, #1186: presets, cockpits and the default through bowire.control.v1's
/// JSON transcoding, as the workbench reaches them.
/// </summary>
public sealed class ControlRpcTests : IAsyncLifetime
{
    private readonly PresetPlugin _plugin = new();
    private InvokeServiceTests.Host _host = null!;
    private string _root = null!;

    public async ValueTask InitializeAsync()
    {
        _ = typeof(BowireControlServiceContribution).Assembly;
        _ = typeof(FlightInstrumentsExtension).Assembly;
        _ = typeof(MapLibreExtension).Assembly;
        _ = typeof(VideoExtension).Assembly;
        _root = Path.Combine(Path.GetTempPath(), $"control-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _host = await InvokeServiceTests.StartAsync(_plugin);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    internal static BowireControlBinding Axis(string id, int index) => new(
        id, "stick.x", "HidJoystick", "ReportAxis",
        $$$"""{"Axis":{"KeyAxisIndex":{{{index}}},"Value":0}}""", "Axis.Value",
        -1, 1, 0, DeadMan: true, "Axis.KeyAxisIndex");

    internal sealed class PresetPlugin : IBowireProtocol, IBowireControlPresets, IBowireReachability
    {
        /// <summary>#1215: what the plugin says about the target; null: it cannot tell.</summary>
        public BowireReachability? Reachability { get; set; }

        public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => Task.FromResult(Reachability ?? BowireReachability.Unknown(services));

        public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => new[] { Reachability ?? BowireReachability.Unknown(services) }.ToAsyncEnumerable();

        public List<BowireControlPreset> Presets { get; } =
        [
            new("drone", "Drone", [Axis("roll", 0)], [new BowireControlElement("right", "stick_spring", "Right stick") { Group = "Flight", Row = 1, Column = 2, Waypoints = [new BowireControlWaypoint(47.05, 8.31), new BowireControlWaypoint(47.06, 8.32, 150)],
                Guidance = new BowireControlGuidance
                {
                    Forward = new BowireControlGuidanceAxis("right.y", Invert: true), Yaw = new BowireControlGuidanceAxis("right.x"),
                    FullSpeedMps = 32, FullYawDegPerS = 90, FullClimbMps = 16, SpeedLimitMps = 12, ArrivalToleranceM = 4, SlowdownM = 25, YawFullAtDeg = 45,
                },
                Mission = new BowireControlMission
                {
                    Store = new BowireControlMissionCall("Mission", "Store", """{"Points":[]}"""), WaypointsPath = "Points",
                    WaypointTemplate = """{"Lat":0,"Lon":0}""", LatitudePath = "Lat", LongitudePath = "Lon",
                    Perform = new BowireControlMissionCall("Mission", "Perform"), Abort = new BowireControlMissionCall("Mission", "Abort"),
                    Status = new BowireControlFeed("status", "right", "Mission", "Status", "{}", "Index", 0, 0, null), StatePath = "State",
                    DoneStates = ["Completed"], StoppedStates = ["Aborted"],
                } }],
                Gamepad: [new BowireControlGamepadMapping("right.x", "axis", 2), new BowireControlGamepadMapping("right.y", "axis", 3, Invert: true)]),
            new("gimbal", "Gimbal", [Axis("yaw", 4) with { Invert = true, DeadZone = 0.1 }], [new BowireControlElement("pan", "dial", "Pan")],
                [new BowireControlFeed("pan-feed", "pan", "MultiMount", "ReportAxisRotations", "{}", "AxisRotations.List[0].Angle", 0, 360, "°")
                    { TimePath = "Timestamp" }]),
        ];

        public string Id => "fake";
        public string Name => "fake";
        public string IconSvg => "<svg/>";
        public IReadOnlyList<BowireControlPreset> GetControlPresets() => [.. Presets];

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private async Task<JsonElement> GetJson(string path)
    {
        using var response = await _host.Http.GetAsync(new Uri("/bowire" + path, UriKind.Relative), TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    [Fact]
    public async Task GetReachability_OverRest_ReportsTheTargetAndEachService()
    {
        _plugin.Reachability = new BowireReachability(BowireReachabilityState.Reachable, "",
        [
            new BowireServiceReachability("HidJoystick", BowireReachabilityState.Reachable, ""),
            new BowireServiceReachability("Camera", BowireReachabilityState.Unreachable, "no service"),
        ]);

        using var response = await Send(HttpMethod.Post, "/api/v1/control:reachability",
            """{"serverUrl":"fake://twin","services":["HidJoystick","Camera"]}""");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");
        var json = JsonDocument.Parse(body).RootElement;

        Assert.Equal("reachable", json.GetProperty("target").GetString());
        var services = json.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(["HidJoystick", "Camera"], services.Select(s => s.GetProperty("service").GetString()));
        Assert.Equal("reachable", services[0].GetProperty("state").GetString());
        Assert.Equal("unreachable", services[1].GetProperty("state").GetString());
        Assert.Equal("no service", services[1].GetProperty("reason").GetString());
    }

    [Fact]
    public async Task GetReachability_WhenThePluginCannotTell_IsUnknown()
    {
        using var response = await Send(HttpMethod.Post, "/api/v1/control:reachability",
            """{"serverUrl":"fake://twin","services":["Camera"]}""");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body}");

        Assert.Equal("unknown", JsonDocument.Parse(body).RootElement.GetProperty("target").GetString());
    }

    private string Scope => $"workspaceId=ws-1&storageRoot={Uri.EscapeDataString(_root)}";

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(method, new Uri("/bowire" + path, UriKind.Relative));
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _host.Http.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private Task<HttpResponseMessage> Save(string json, string name = "Drone")
        => Send(HttpMethod.Put, "/api/v1/control/cockpits/" + Uri.EscapeDataString(name), json);

    private static readonly object[] RightStick = [new { id = "right", kind = "stick_spring", label = "Right stick" }];

    private string Document(long expected, string presetId = "fake/drone", object[]? elements = null, string name = "Drone", object[]? feeds = null,
        object[]? gamepad = null, object[]? bindings = null) => JsonSerializer.Serialize(new
    {
        workspaceId = "ws-1",
        storageRoot = _root,
        expectedRevision = expected.ToString(System.Globalization.CultureInfo.InvariantCulture),
        cockpit = new
        {
            name,
            presetId,
            elements = elements ?? RightStick,
            feeds = feeds ?? [],
            gamepad = gamepad ?? [],
            bindings = new object[]
            {
                new { id = "roll", input = "right.x", service = "HidJoystick", method = "ReportAxis",
                      template = """{"Axis":{"KeyAxisIndex":0,"Value":0}}""", valuePath = "Axis.Value",
                      min = -1.0, max = 1.0, neutral = 0.0, deadMan = true, targetKeyPath = "Axis.KeyAxisIndex" },
            }.Concat(bindings ?? []).ToArray(),
        },
    });

    private async Task SaveOk(string name, long expected = 0)
    {
        using var saved = await Save(Document(expected, name: name), name);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
    }

    private Task<JsonElement> Cockpit(string name) => GetJson($"/api/v1/control/cockpits/{Uri.EscapeDataString(name)}?{Scope}");

    private Task<HttpResponseMessage> SetDefault(object value)
        => Send(HttpMethod.Put, "/api/v1/control/default", JsonSerializer.Serialize(new { workspaceId = "ws-1", storageRoot = _root, @default = value }));

    // OnboardApi #31: a plugin's binding inverts its input and has a dead zone,
    // both kept from the plugin to the panel and back.
    [Fact]
    public void Binding_InvertAndDeadZone_SurviveTheMessage()
    {
        var binding = Axis("tilt", 5) with { Invert = true, DeadZone = 0.15 };

        var back = ControlRpc.FromMessage(ControlRpc.ToMessage(binding));

        Assert.Equal((true, 0.15), (back.Invert, back.DeadZone));
        var plain = ControlRpc.FromMessage(ControlRpc.ToMessage(Axis("roll", 0)));
        Assert.Equal((false, 0.0), (plain.Invert, plain.DeadZone));
    }

    [Fact]
    public async Task GetPresets_ReturnsAFakePluginsPresets()
    {
        var page = await GetJson("/api/v1/control/presets");

        var presets = page.GetProperty("presets").EnumerateArray().ToList();
        Assert.Equal(["drone", "gimbal"], presets.Select(p => p.GetProperty("id").GetString()));
        Assert.All(presets, p => Assert.Equal("fake", p.GetProperty("pluginId").GetString()));
        var roll = Assert.Single(presets[0].GetProperty("bindings").EnumerateArray());
        Assert.Equal("Axis.Value", roll.GetProperty("valuePath").GetString());
        Assert.True(roll.GetProperty("deadMan").GetBoolean());
        Assert.False(roll.TryGetProperty("invert", out var straight) && straight.GetBoolean(), "a binding that does not invert says so");
        var yaw = Assert.Single(presets[1].GetProperty("bindings").EnumerateArray());
        Assert.Equal((true, 0.1), (yaw.GetProperty("invert").GetBoolean(), yaw.GetProperty("deadZone").GetDouble()));
        var right = Assert.Single(presets[0].GetProperty("elements").EnumerateArray());
        Assert.Equal("stick_spring", right.GetProperty("kind").GetString());
        Assert.Equal(("Flight", 1, 2), (right.GetProperty("group").GetString(), right.GetProperty("row").GetInt32(), right.GetProperty("column").GetInt32()));
        var waypoints = right.GetProperty("waypoints").EnumerateArray().ToList();
        Assert.Equal([47.05, 47.06], waypoints.Select(w => w.GetProperty("latitude").GetDouble()));
        Assert.False(waypoints[0].TryGetProperty("altitude", out _), "a waypoint without an altitude has none");
        Assert.Equal(150, waypoints[1].GetProperty("altitude").GetDouble());
        var guidance = right.GetProperty("guidance");
        Assert.Equal(("right.y", true), (guidance.GetProperty("forward").GetProperty("input").GetString(), guidance.GetProperty("forward").GetProperty("invert").GetBoolean()));
        Assert.Equal("right.x", guidance.GetProperty("yaw").GetProperty("input").GetString());
        Assert.Equal(32, guidance.GetProperty("fullSpeedMps").GetDouble());
        Assert.Equal(12, guidance.GetProperty("speedLimitMps").GetDouble());
        var mission = right.GetProperty("mission");
        Assert.Equal(("Store", "Points"), (mission.GetProperty("store").GetProperty("method").GetString(), mission.GetProperty("waypointsPath").GetString()));
        Assert.Equal(["Completed"], mission.GetProperty("doneStates").EnumerateArray().Select(s => s.GetString()));
        var pan = Assert.Single(presets[1].GetProperty("feeds").EnumerateArray());
        Assert.Equal("pan", pan.GetProperty("element").GetString());
        Assert.Equal("AxisRotations.List[0].Angle", pan.GetProperty("valuePath").GetString());
        Assert.Equal(360, pan.GetProperty("max").GetDouble());
        Assert.Equal("°", pan.GetProperty("unit").GetString());
        Assert.Equal("Timestamp", pan.GetProperty("timePath").GetString());
        var pads = presets[0].GetProperty("gamepad").EnumerateArray().ToList();
        Assert.Equal(["right.x", "right.y"], pads.Select(m => m.GetProperty("input").GetString()));
        Assert.Equal(3, pads[1].GetProperty("index").GetInt32());
        Assert.True(pads[1].GetProperty("invert").GetBoolean());
    }

    [Fact]
    public async Task GetPresets_PagesWithAStableCursor_AndAPresetAddedMeanwhileIsNotSeenTwice()
    {
        var first = await GetJson("/api/v1/control/presets?pageSize=1");
        Assert.Equal("drone", Assert.Single(first.GetProperty("presets").EnumerateArray()).GetProperty("id").GetString());
        var token = first.GetProperty("nextPageToken").GetString();
        Assert.False(string.IsNullOrEmpty(token));

        // Added before the cursor: an offset would now show "drone" again.
        _plugin.Presets.Insert(0, new BowireControlPreset("arm", "Arm", [Axis("lift", 8)], []));

        var second = await GetJson("/api/v1/control/presets?pageSize=1&pageToken=" + Uri.EscapeDataString(token!));
        Assert.Equal("gimbal", Assert.Single(second.GetProperty("presets").EnumerateArray()).GetProperty("id").GetString());
        var last = second.TryGetProperty("nextPageToken", out var next) ? next.GetString() : "";
        if (!string.IsNullOrEmpty(last))
        {
            var third = await GetJson("/api/v1/control/presets?pageSize=1&pageToken=" + Uri.EscapeDataString(last));
            Assert.Empty(third.TryGetProperty("presets", out var rest) ? rest.EnumerateArray().ToList() : []);
        }
    }

    [Fact]
    public async Task SaveCockpit_ThenGet_RoundTrips()
    {
        await SaveOk("Drone");

        var doc = await Cockpit("Drone");
        Assert.Equal("fake/drone", doc.GetProperty("presetId").GetString());
        Assert.Equal(1, doc.GetProperty("revision").GetInt64());
        var roll = Assert.Single(doc.GetProperty("bindings").EnumerateArray());
        Assert.Equal("""{"Axis":{"KeyAxisIndex":0,"Value":0}}""", roll.GetProperty("template").GetString());
    }

    [Fact]
    public async Task SaveCockpit_KeepsTheElements()
    {
        using (var saved = await Save(Document(0, elements: [
            new { id = "left", kind = "stick_spring", label = "Lift and yaw" },
            new { id = "zoom", kind = "stepper", label = "Zoom", orientation = "vertical" },
            new { id = "lift", kind = "lever", label = "Lift", orientation = "vertical", centered = true, springs = true },
        ]))) Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var elements = (await Cockpit("Drone")).GetProperty("elements").EnumerateArray().ToList();
        Assert.Equal(["left", "zoom", "lift"], elements.Select(e => e.GetProperty("id").GetString()));
        Assert.Equal("vertical", elements[1].GetProperty("orientation").GetString());
        Assert.True(elements[2].GetProperty("centered").GetBoolean());
        Assert.True(elements[2].GetProperty("springs").GetBoolean());
    }

    [Theory]
    [InlineData("knob", "right")]
    [InlineData("stick_spring", "")]
    [InlineData("stick_spring", "two words")]
    public async Task SaveCockpit_WithAnElementThatIsNotValid_IsRefused(string kind, string id)
    {
        using var refused = await Save(Document(0, elements: [new { id, kind, label = "x" }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        using var missing = await Send(HttpMethod.Get, $"/api/v1/control/cockpits/Drone?{Scope}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task SaveCockpit_WithTwoElementsOfOneName_IsRefused()
    {
        using var refused = await Save(Document(0, elements: [
            new { id = "left", kind = "stick_spring", label = "a" },
            new { id = "left", kind = "lever", label = "b" },
        ]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("left", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    private static object Feed(string id, string element) => new
    {
        id, element, service = "CoordinateFrame", method = "ReportPositions", request = "{}",
        valuePath = "PositionList[0].Altitude", min = 0.0, max = 120.0, unit = "m", match = "KeyId=Drone_1",
    };

    [Fact]
    public async Task SaveCockpit_KeepsTheFeeds()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "alt", kind = "gauge", label = "Altitude" }],
            feeds: [Feed("alt-feed", "alt")]))) Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var feed = Assert.Single((await Cockpit("Drone")).GetProperty("feeds").EnumerateArray());
        Assert.Equal("alt", feed.GetProperty("element").GetString());
        Assert.Equal("ReportPositions", feed.GetProperty("method").GetString());
        Assert.Equal("PositionList[0].Altitude", feed.GetProperty("valuePath").GetString());
        Assert.Equal("m", feed.GetProperty("unit").GetString());
        Assert.Equal("KeyId=Drone_1", feed.GetProperty("match").GetString());
    }

    private static readonly object[] AttitudeInstrument = [.. RightStick, new { id = "att", kind = TestInstrumentExtension.Attitude, label = "Attitude" }];

    private static object ValueFeed(string id, string element, string value, string derive = "", string longitudePath = "", string timePath = "") => new
    {
        id, element, service = "CoordinateFrame", method = "ReportAttitudes", request = "{}",
        valuePath = "Attitudes[0].Roll", min = 0.0, max = 0.0, unit = "°", value, derive, longitudePath, timePath,
    };

    [Fact]
    public async Task SaveCockpit_KeepsWhereAFeedReadsWhenAMessageWasTaken()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "hdg", kind = "dial", label = "Heading" }],
            feeds: [ValueFeed("hdg-feed", "hdg", "", "rate", timePath: "Attitudes[0].Timestamp[0]")])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var feed = Assert.Single((await Cockpit("Drone")).GetProperty("feeds").EnumerateArray());
        Assert.Equal("Attitudes[0].Timestamp[0]", feed.GetProperty("timePath").GetString());
    }

    [Fact]
    public async Task SaveCockpit_KeepsAnElementOfAKindAnExtensionDeclares_AndFeedsForEachOfItsValues()
    {
        using (var saved = await Save(Document(0, elements: AttitudeInstrument,
            feeds: [ValueFeed("roll-feed", "att", "roll"), ValueFeed("pitch-feed", "att", "pitch")])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var cockpit = await Cockpit("Drone");
        Assert.Equal(TestInstrumentExtension.Attitude, cockpit.GetProperty("elements")[1].GetProperty("kind").GetString());
        Assert.Equal(["roll", "pitch"], cockpit.GetProperty("feeds").EnumerateArray().Select(f => f.GetProperty("value").GetString()));
    }

    // #1203: an element's group and place on the deck are kept.
    [Fact]
    public async Task SaveCockpit_KeepsAnElementsGroupAndPlace()
    {
        using (var saved = await Save(Document(0, elements: [new { id = "right", kind = "stick_spring", label = "Right stick", group = "Flight", row = 2, column = 1 }])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var right = Assert.Single((await Cockpit("Drone")).GetProperty("elements").EnumerateArray());
        Assert.Equal(("Flight", 2, 1), (right.GetProperty("group").GetString(), right.GetProperty("row").GetInt32(), right.GetProperty("column").GetInt32()));
    }

    // #1206: a route's waypoints are kept with the element.
    [Fact]
    public async Task SaveCockpit_KeepsAnElementsWaypoints()
    {
        using (var saved = await Save(Document(0, elements: [new { id = "map", kind = "button", label = "Map",
                   waypoints = new object[] { new { latitude = 47.05, longitude = 8.31 }, new { latitude = 47.06, longitude = 8.32, altitude = 150.0 } } }])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var map = Assert.Single((await Cockpit("Drone")).GetProperty("elements").EnumerateArray());
        var waypoints = map.GetProperty("waypoints").EnumerateArray().ToList();
        Assert.Equal([8.31, 8.32], waypoints.Select(w => w.GetProperty("longitude").GetDouble()));
        Assert.Equal(150, waypoints[1].GetProperty("altitude").GetDouble());
    }

    // #1207: how guidance flies an element's route is kept with it.
    private static object Guidance(string forward = "right.y", double speedLimit = 12) => new
    {
        forward = new { input = forward, invert = true }, yaw = new { input = "right.x" },
        fullSpeedMps = 32.0, fullYawDegPerS = 90.0, fullClimbMps = 16.0, speedLimitMps = speedLimit, arrivalToleranceM = 4.0, slowdownM = 25.0, yawFullAtDeg = 45.0,
    };

    [Fact]
    public async Task SaveCockpit_KeepsAnElementsGuidance()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "map", kind = "button", label = "Map", guidance = Guidance() }])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var map = (await Cockpit("Drone")).GetProperty("elements").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "map");
        var guidance = map.GetProperty("guidance");
        Assert.Equal("right.y", guidance.GetProperty("forward").GetProperty("input").GetString());
        Assert.Equal(45, guidance.GetProperty("yawFullAtDeg").GetDouble());
    }

    // #1208: a route the target flies itself is kept with the element; one that cannot be built is refused.
    private static object Mission(string waypointsPath = "Points") => new
    {
        store = new { service = "Mission", method = "Store", template = """{"Points":[]}""" }, waypointsPath,
        waypointTemplate = """{"Lat":0,"Lon":0}""", latitudePath = "Lat", longitudePath = "Lon",
        perform = new { service = "Mission", method = "Perform", template = "{}" }, abort = new { service = "Mission", method = "Abort", template = "{}" },
        status = new { service = "Mission", method = "Status", request = "{}", valuePath = "Index" }, statePath = "State",
        doneStates = new[] { "Completed" },
    };

    [Fact]
    public async Task SaveCockpit_KeepsAnElementsMission()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "map", kind = "button", label = "Map", mission = Mission() }])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var map = (await Cockpit("Drone")).GetProperty("elements").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "map");
        Assert.Equal("Perform", map.GetProperty("mission").GetProperty("perform").GetProperty("method").GetString());
    }

    [Fact]
    public async Task SaveCockpit_WithAMissionWhoseWaypointListIsNotInTheStoreTemplate_IsRefusedNamingTheElement()
    {
        using var refused = await Save(Document(0, elements: [.. RightStick, new { id = "map", kind = "button", label = "Map", mission = Mission("Legs") }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var body = await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("map", body, StringComparison.Ordinal);
        Assert.Contains("Legs", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("left.y", 12)]   // no such stick on the panel
    [InlineData("right", 12)]    // a stick moves .x or .y
    [InlineData("right.y", -1)]  // a speed is not negative
    [InlineData("right.y", 0)]   // nor nothing: guidance would never fly
    public async Task SaveCockpit_WithGuidanceThatCannotFly_IsRefusedNamingTheElement(string forward, double speedLimit)
    {
        using var refused = await Save(Document(0, elements: [.. RightStick, new { id = "map", kind = "button", label = "Map", guidance = Guidance(forward, speedLimit) }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("map", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(91, 8)]
    [InlineData(47, -181)]
    public async Task SaveCockpit_WithAWaypointOffTheGlobe_IsRefusedNamingTheElement(double latitude, double longitude)
    {
        using var refused = await Save(Document(0, elements: [new { id = "map", kind = "button", label = "Map",
            waypoints = new object[] { new { latitude, longitude } } }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("map", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    public async Task SaveCockpit_WithANegativeRowOrColumn_IsRefusedNamingTheElement(int row, int column)
    {
        using var refused = await Save(Document(0, elements: [new { id = "right", kind = "stick_spring", label = "Right stick", row, column }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("right", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveCockpit_WithAKindNoLoadedExtensionDeclares_IsRefused()
    {
        using var refused = await Save(Document(0, elements: [.. RightStick, new { id = "att", kind = "gone.attitude", label = "x" }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("gone.attitude", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("att", "yaw")]   // the attitude instrument shows roll and pitch
    [InlineData("att", "")]      // an instrument of several values needs the one the feed fills
    [InlineData("alt", "roll")]  // a gauge shows one value, unnamed
    public async Task SaveCockpit_WithAFeedForAValueTheElementDoesNotShow_IsRefused(string element, string value)
    {
        using var refused = await Save(Document(0, elements: [.. AttitudeInstrument, new { id = "alt", kind = "gauge", label = "Altitude" }],
            feeds: [ValueFeed("f", element, value)]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("'f'", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("rate", "")]
    [InlineData("ground_speed", "PositionList[0].Ellipsoidal[0].Longitude")]
    [InlineData("course", "PositionList[0].Ellipsoidal[0].Longitude")]
    public async Task SaveCockpit_KeepsWhatAFeedDerives(string derive, string longitudePath)
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "hdg", kind = "dial", label = "Heading" }],
            feeds: [ValueFeed("hdg-feed", "hdg", "", derive, longitudePath)])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var feed = Assert.Single((await Cockpit("Drone")).GetProperty("feeds").EnumerateArray());
        Assert.Equal(derive, feed.GetProperty("derive").GetString());
        Assert.Equal(longitudePath, feed.TryGetProperty("longitudePath", out var lon) ? lon.GetString() : "");
    }

    [Theory]
    [InlineData("speed", "")]          // no such derivation
    [InlineData("course", "")]         // a course needs the longitude as well
    [InlineData("rate", "Longitude")]  // a rate reads one value
    public async Task SaveCockpit_WithADerivationThatCannotBeTaken_IsRefused(string derive, string longitudePath)
    {
        using var refused = await Save(Document(0, elements: [.. RightStick, new { id = "hdg", kind = "dial", label = "Heading" }],
            feeds: [ValueFeed("hdg-feed", "hdg", "", derive, longitudePath)]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("hdg-feed", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACockpitWhoseExtensionIsGone_StillLoads_WithItsElement()
    {
        var dir = Path.Combine(_root, "control", "cockpits");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "cockpit-Drone.json"), """
            {"name":"Drone","revision":"1","elements":[{"id":"att","kind":"gone.attitude","label":"Attitude"}],
             "feeds":[{"id":"f","element":"att","service":"CoordinateFrame","method":"ReportAttitudes","request":"{}","valuePath":"Roll","value":"roll"}]}
            """, TestContext.Current.CancellationToken);

        var cockpit = await Cockpit("Drone");

        Assert.Equal("gone.attitude", cockpit.GetProperty("elements")[0].GetProperty("kind").GetString());
        Assert.Equal("roll", cockpit.GetProperty("feeds")[0].GetProperty("value").GetString());
    }

    [Fact]
    public async Task TheExtensionCatalogue_NamesTheControlElementsAnExtensionAdds()
    {
        var catalogue = await GetJson("/api/ui/extensions");

        var ext = catalogue.GetProperty("extensions").EnumerateArray().Single(e => e.GetProperty("id").GetString() == "test.instruments");
        var kind = Assert.Single(ext.GetProperty("controlElements").EnumerateArray());
        Assert.Equal(TestInstrumentExtension.Attitude, kind.GetProperty("kind").GetString());
        Assert.Equal("Attitude", kind.GetProperty("displayName").GetString());
        Assert.Equal(["roll", "pitch"], kind.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task TheFlightInstruments_AreAnExtension_WhoseBundleTheHostServes()
    {
        var catalogue = await GetJson("/api/ui/extensions");

        var ext = catalogue.GetProperty("extensions").EnumerateArray()
            .Single(e => e.GetProperty("id").GetString() == "kuestenlogik.flight-instruments");
        Assert.Equal(
            [FlightInstrumentsExtension.Attitude, FlightInstrumentsExtension.Altimeter, FlightInstrumentsExtension.Heading,
             FlightInstrumentsExtension.Speed, FlightInstrumentsExtension.VerticalSpeed,
             FlightInstrumentsExtension.SpeedTape, FlightInstrumentsExtension.AltitudeTape, FlightInstrumentsExtension.VerticalSpeedScale,
             FlightInstrumentsExtension.Horizon, FlightInstrumentsExtension.HeadingTape, FlightInstrumentsExtension.CameraAzimuth,
             FlightInstrumentsExtension.CameraElevation],
            ext.GetProperty("controlElements").EnumerateArray().Select(k => k.GetProperty("kind").GetString()));
        using var bundle = await Send(HttpMethod.Get, new Uri(ext.GetProperty("bundleUrl").GetString()!, UriKind.Relative).ToString()["/bowire".Length..]);
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        Assert.Contains("registerControlElement", await bundle.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheModernInstruments_DeclareTheValuesTheirFeedsFill()
    {
        // #1289: tapes, scales, a horizon and camera dials next to the round gauges.
        var catalogue = await GetJson("/api/ui/extensions");
        var kinds = catalogue.GetProperty("extensions").EnumerateArray()
            .Single(e => e.GetProperty("id").GetString() == "kuestenlogik.flight-instruments")
            .GetProperty("controlElements").EnumerateArray()
            .ToDictionary(k => k.GetProperty("kind").GetString()!, k => k.GetProperty("values").EnumerateArray().Select(v => v.GetString()).ToList());

        Assert.Equal(["speed"], kinds[FlightInstrumentsExtension.SpeedTape]);
        Assert.Equal(["altitude"], kinds[FlightInstrumentsExtension.AltitudeTape]);
        Assert.Equal(["climb"], kinds[FlightInstrumentsExtension.VerticalSpeedScale]);
        Assert.Equal(["roll", "pitch"], kinds[FlightInstrumentsExtension.Horizon]);
        Assert.Equal(["heading", "bearing"], kinds[FlightInstrumentsExtension.HeadingTape]);
        Assert.Equal(["azimuth"], kinds[FlightInstrumentsExtension.CameraAzimuth]);
        Assert.Equal(["elevation"], kinds[FlightInstrumentsExtension.CameraElevation]);
    }

    [Fact]
    public async Task SaveCockpit_KeepsModernInstrumentsWithTheirSettingsAndFeeds()
    {
        // #1289: a camera-view row (speed, horizon, altitude, vertical speed) with its scales set per element.
        using (var saved = await Save(Document(0, elements: [.. RightStick,
                new { id = "spd", kind = FlightInstrumentsExtension.SpeedTape, label = "Speed", group = "View", row = 1, column = 1,
                      settings = new Dictionary<string, string> { ["step"] = "10", ["scale"] = "3" } },
                new { id = "hzn", kind = FlightInstrumentsExtension.Horizon, label = "Horizon", group = "View", row = 1, column = 2,
                      settings = new Dictionary<string, string> { ["fov"] = "48.5" } },
                new { id = "alt", kind = FlightInstrumentsExtension.AltitudeTape, label = "Altitude", group = "View", row = 1, column = 3,
                      settings = new Dictionary<string, string> { ["compact"] = "true" } },
                new { id = "vsi", kind = FlightInstrumentsExtension.VerticalSpeedScale, label = "Climb", group = "View", row = 1, column = 4 }],
            feeds: [ValueFeed("spd-feed", "spd", "speed"), ValueFeed("alt-feed", "alt", "altitude"),
                    ValueFeed("vsi-feed", "vsi", "climb", "rate")])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var elements = (await Cockpit("Drone")).GetProperty("elements").EnumerateArray()
            .ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.Equal("10", elements["spd"].GetProperty("settings").GetProperty("step").GetString());
        Assert.Equal("3", elements["spd"].GetProperty("settings").GetProperty("scale").GetString());
        Assert.Equal("48.5", elements["hzn"].GetProperty("settings").GetProperty("fov").GetString());
        Assert.Equal("true", elements["alt"].GetProperty("settings").GetProperty("compact").GetString());
        Assert.False(elements["vsi"].TryGetProperty("settings", out var none) && none.EnumerateObject().Any(), "an element without settings has none");
    }

    [Theory]
    [InlineData("two words", "1")]
    [InlineData("9lives", "1")]
    [InlineData("step", null)]
    public async Task SaveCockpit_WithASettingThatIsNotValid_IsRefused_NamingTheElement(string name, string? value)
    {
        var settings = new Dictionary<string, string> { [name] = value ?? new string('x', 201) };
        using var refused = await Save(Document(0, elements: [.. RightStick,
            new { id = "alt", kind = FlightInstrumentsExtension.AltitudeTape, label = "Altitude", settings }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var body = await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("'alt'", body, StringComparison.Ordinal);
        Assert.Contains(name, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveCockpit_KeepsInstrumentsOverAVideo_Transparently()
    {
        // #1290: a camera view with its instruments drawn over the picture.
        using (var saved = await Save(Document(0, elements: [.. RightStick,
                new { id = "cam", kind = VideoExtension.Video, label = "Camera" },
                new { id = "spd", kind = FlightInstrumentsExtension.SpeedTape, label = "Speed", transparent = true, opacity = 0.8,
                      overlay = new { over = "cam", x = 0.0, y = 0.5, width = 0.15, height = 0.6, anchor = "left", order = 1 } },
                new { id = "alt", kind = FlightInstrumentsExtension.AltitudeTape, label = "Altitude", transparent = true,
                      overlay = new { over = "cam", x = 1.0, y = 0.5, width = 0.15, height = 0.6, anchor = "right", order = 2 } }])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var elements = (await Cockpit("Drone")).GetProperty("elements").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        var spd = elements["spd"];
        Assert.True(spd.GetProperty("transparent").GetBoolean());
        Assert.Equal(0.8, spd.GetProperty("opacity").GetDouble());
        var overlay = spd.GetProperty("overlay");
        Assert.Equal("cam", overlay.GetProperty("over").GetString());
        Assert.Equal(0.5, overlay.GetProperty("y").GetDouble());
        Assert.Equal("left", overlay.GetProperty("anchor").GetString());
        Assert.Equal(2, elements["alt"].GetProperty("overlay").GetProperty("order").GetInt32());
        Assert.False(elements["alt"].TryGetProperty("opacity", out _), "no opacity set is none, drawn at 1");
    }

    [Fact]
    public async Task TheVideo_TakesElementsOverIt()
    {
        var catalogue = await GetJson("/api/ui/extensions");
        var kind = catalogue.GetProperty("extensions").EnumerateArray()
            .SelectMany(e => e.GetProperty("controlElements").EnumerateArray())
            .Single(k => k.GetProperty("kind").GetString() == VideoExtension.Video);
        Assert.True(kind.GetProperty("hostsOverlays").GetBoolean());
    }

    [Theory]
    [InlineData("gone", 0.5, 0.2, "", 1.0, "'gone'")]
    [InlineData("right", 0.5, 0.2, "", 1.0, "only an element like a video")]
    [InlineData("cam", 1.5, 0.2, "", 1.0, "within 0..1")]
    [InlineData("cam", 0.5, 0.0, "", 1.0, "within 0..1")]
    [InlineData("cam", 0.5, 0.2, "middle", 1.0, "'middle'")]
    [InlineData("cam", 0.5, 0.2, "", 0.0, "opacity")]
    public async Task SaveCockpit_WithAnOverlayThatIsNotValid_IsRefused_NamingTheElement(
        string over, double x, double width, string anchor, double opacity, string says)
    {
        using var refused = await Save(Document(0, elements: [.. RightStick,
            new { id = "cam", kind = VideoExtension.Video, label = "Camera" },
            new { id = "alt", kind = FlightInstrumentsExtension.AltitudeTape, label = "Altitude", opacity,
                  overlay = new { over, x, y = 0.5, width, height = 0.5, anchor } }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var body = await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("'alt'", body, StringComparison.Ordinal);
        Assert.Contains(says, body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveCockpit_KeepsAnAltimeterAndAClimbRateFromOnePositionStream()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick,
                new { id = "alt", kind = FlightInstrumentsExtension.Altimeter, label = "Altitude" },
                new { id = "vsi", kind = FlightInstrumentsExtension.VerticalSpeed, label = "Climb" }],
            feeds: [ValueFeed("alt-feed", "alt", "altitude"), ValueFeed("vsi-feed", "vsi", "climb", "rate")])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var feeds = (await Cockpit("Drone")).GetProperty("feeds").EnumerateArray().ToList();
        Assert.Equal("rate", feeds[1].GetProperty("derive").GetString());
    }

    [Fact]
    public async Task TheMap_IsAControlElementOfTheMapExtension()
    {
        // #1195: the vehicle on a map, from the Map package's own extension.
        var catalogue = await GetJson("/api/ui/extensions");

        var ext = catalogue.GetProperty("extensions").EnumerateArray()
            .Single(e => e.GetProperty("id").GetString() == "kuestenlogik.maplibre");
        var kind = Assert.Single(ext.GetProperty("controlElements").EnumerateArray());
        Assert.Equal("kuestenlogik.map", kind.GetProperty("kind").GetString());
        Assert.Equal(["latitude", "longitude", "heading"], kind.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
    }

    [Fact]
    public async Task SaveCockpit_KeepsAMapFedByAPositionAndItsCourse()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "map", kind = "kuestenlogik.map", label = "Map" }],
            feeds: [ValueFeed("lat", "map", "latitude"), ValueFeed("lon", "map", "longitude"),
                    ValueFeed("hdg", "map", "heading", "course", "Attitudes[0].Pitch")])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var feeds = (await Cockpit("Drone")).GetProperty("feeds").EnumerateArray().ToList();
        Assert.Equal(["latitude", "longitude", "heading"], feeds.Select(f => f.GetProperty("value").GetString()));
        Assert.Equal("course", feeds[2].GetProperty("derive").GetString());
    }

    [Fact]
    public async Task TheVideo_IsAnExtension_WhoseBundleTheHostServes()
    {
        // #1245: a camera stream from the Video package's own extension.
        var catalogue = await GetJson("/api/ui/extensions");

        var ext = catalogue.GetProperty("extensions").EnumerateArray()
            .Single(e => e.GetProperty("id").GetString() == "kuestenlogik.video");
        var kind = Assert.Single(ext.GetProperty("controlElements").EnumerateArray());
        Assert.Equal(VideoExtension.Video, kind.GetProperty("kind").GetString());
        Assert.Equal(["whep", "hls", "channel", "channels"], kind.GetProperty("values").EnumerateArray().Select(v => v.GetString()));
        Assert.True(kind.GetProperty("takesInput").GetBoolean()); // #1246: it switches the channel
        using var bundle = await Send(HttpMethod.Get, new Uri(ext.GetProperty("bundleUrl").GetString()!, UriKind.Relative).ToString()["/bowire".Length..]);
        Assert.Equal(HttpStatusCode.OK, bundle.StatusCode);
        Assert.Contains("registerControlElement", await bundle.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SaveCockpit_KeepsAVideoWhoseAddressFollowsTheActiveChannel()
    {
        var address = new
        {
            id = "addr", element = "cam", service = "VideoManager", method = "ReportVideoSettings", request = "{}",
            valuePath = "Settings.AdditionalInfo[Name=WhepUri.{channel}].StrValue", min = 0.0, max = 0.0, value = "whep",
        };
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "cam", kind = VideoExtension.Video, label = "Camera" }],
            feeds: [address])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var feed = Assert.Single((await Cockpit("Drone")).GetProperty("feeds").EnumerateArray());
        Assert.Equal("Settings.AdditionalInfo[Name=WhepUri.{channel}].StrValue", feed.GetProperty("valuePath").GetString());
    }

    // #1246: the video switches its camera's channel, a binding whose
    // choices name the channels, and a controller button may switch it too.
    [Fact]
    public async Task SaveCockpit_KeepsAVideoThatSwitchesTheChannelByItsChoices()
    {
        var channel = new
        {
            id = "channel", input = "cam", service = "VideoManager", method = "ConfigVideoChannel",
            template = """{"VideoChannelName":""}""", valuePath = "VideoChannelName",
            min = 0.0, max = 1.0, neutral = 0.0, deadMan = false, choices = new[] { "Daylight", "Infrared" },
        };
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "cam", kind = VideoExtension.Video, label = "Camera" }],
            gamepad: [new { input = "cam", source = "button", index = 3, step = 1 }], bindings: [channel])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var binding = (await Cockpit("Drone")).GetProperty("bindings").EnumerateArray()
            .Single(b => b.GetProperty("id").GetString() == "channel");
        Assert.Equal(["Daylight", "Infrared"], binding.GetProperty("choices").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public async Task SaveCockpit_KeepsTheGamepadMappings()
    {
        using (var saved = await Save(Document(0, elements: [.. RightStick, new { id = "zoom", kind = "stepper", label = "Zoom" }],
            gamepad: [new { input = "right.y", source = "axis", index = 3, invert = true },
                      new { input = "zoom", source = "button", index = 12, step = 1 }])))
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var pads = (await Cockpit("Drone")).GetProperty("gamepad").EnumerateArray().ToList();
        Assert.Equal(2, pads.Count);
        Assert.Equal("axis", pads[0].GetProperty("source").GetString());
        Assert.True(pads[0].GetProperty("invert").GetBoolean());
        Assert.Equal(12, pads[1].GetProperty("index").GetInt32());
        Assert.Equal(1, pads[1].GetProperty("step").GetInt32());
    }

    [Theory]
    [InlineData("nothing.x", "axis", 0)] // no such element
    [InlineData("right.z", "axis", 0)]   // a stick has x and y
    [InlineData("alt", "axis", 0)]       // a gauge takes no input
    [InlineData("right.x", "pedal", 0)]  // no such source
    [InlineData("right.x", "axis", -1)]  // no such index
    [InlineData("right.x", "button", 64)]
    public async Task SaveCockpit_WithAMappingThePanelCannotTake_IsRefused(string input, string source, int index)
    {
        using var refused = await Save(Document(0, elements: [.. RightStick, new { id = "alt", kind = "gauge", label = "Altitude" }],
            gamepad: [new { input, source, index }]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains(input, await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("right")]   // a stick shows nothing
    [InlineData("nothing")] // no such element
    public async Task SaveCockpit_WithAFeedIntoAnElementThatShowsNothing_IsRefused(string element)
    {
        using var refused = await Save(Document(0, feeds: [Feed("f", element)]));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains(element, await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("a!b")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    public async Task SaveCockpit_WithANameThatIsNotOne_IsRefused(string name)
    {
        using var refused = await Save(Document(0, name: name), name);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task SaveCockpit_WithAStaleRevision_IsRefused()
    {
        await SaveOk("Drone");

        using var stale = await Save(Document(0, "fake/gimbal"));

        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Contains("REVISION_CONFLICT", await stale.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal("fake/drone", (await Cockpit("Drone")).GetProperty("presetId").GetString());
    }

    [Fact]
    public async Task SaveCockpit_ANewOneNamedLikeAnotherButForCase_IsRefused()
    {
        await SaveOk("Drone");

        using var taken = await Save(Document(0, name: "drone"), "drone");

        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        Assert.Contains("exists already", await taken.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cockpits_AreStoredInTheTestsOwnRoot()
    {
        await SaveOk("Drone");

        Assert.True(File.Exists(Path.Combine(_root, "control", "cockpits", "cockpit-Drone.json")));
    }

    [Fact]
    public async Task GetCockpit_ThatDoesNotExist_IsNotFound()
    {
        using var missing = await Send(HttpMethod.Get, $"/api/v1/control/cockpits/Nothing?{Scope}");

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task ListCockpits_PagesByName_AndOneAddedMeanwhileIsNotSeenTwice()
    {
        await SaveOk("Bravo");
        await SaveOk("charlie");

        var first = await GetJson($"/api/v1/control/cockpits?{Scope}&pageSize=1");
        Assert.Equal("Bravo", Assert.Single(first.GetProperty("cockpits").EnumerateArray()).GetProperty("name").GetString());
        var token = first.GetProperty("nextPageToken").GetString();

        // Added before the cursor: an offset would now show "Bravo" again.
        await SaveOk("alpha");

        var second = await GetJson($"/api/v1/control/cockpits?{Scope}&pageSize=1&pageToken={Uri.EscapeDataString(token!)}");
        Assert.Equal("charlie", Assert.Single(second.GetProperty("cockpits").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal("", second.TryGetProperty("nextPageToken", out var next) ? next.GetString() : "");
    }

    [Fact]
    public async Task DeleteCockpit_ThatIsTheDefault_LeavesNoDefault()
    {
        await SaveOk("Drone");
        using (var set = await SetDefault(new { cockpit = "Drone" })) Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal("Drone", (await GetJson($"/api/v1/control/default?{Scope}")).GetProperty("cockpit").GetString());

        using var deleted = await Send(HttpMethod.Delete, $"/api/v1/control/cockpits/Drone?{Scope}&expectedRevision=1");

        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        var after = await GetJson($"/api/v1/control/default?{Scope}");
        Assert.False(after.TryGetProperty("cockpit", out var cockpit) && cockpit.GetString() is { Length: > 0 });
        using var gone = await Send(HttpMethod.Get, $"/api/v1/control/cockpits/Drone?{Scope}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task DeleteCockpit_WithAStaleRevision_IsRefused()
    {
        await SaveOk("Drone");

        using var stale = await Send(HttpMethod.Delete, $"/api/v1/control/cockpits/Drone?{Scope}&expectedRevision=7");

        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(1, (await Cockpit("Drone")).GetProperty("revision").GetInt64());
    }

    [Fact]
    public async Task SetDefault_APreset_IsKept()
    {
        using (var set = await SetDefault(new { preset = "fake/drone" })) Assert.Equal(HttpStatusCode.OK, set.StatusCode);

        Assert.Equal("fake/drone", (await GetJson($"/api/v1/control/default?{Scope}")).GetProperty("preset").GetString());
    }

    [Fact]
    public async Task SetDefault_ACockpitThatDoesNotExist_IsNotFound()
    {
        using var missing = await SetDefault(new { cockpit = "Nothing" });

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task SetDefault_BothACockpitAndAPreset_IsRefused()
    {
        await SaveOk("Drone");

        using var both = await SetDefault(new { cockpit = "Drone", preset = "fake/drone" });

        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
    }
}
