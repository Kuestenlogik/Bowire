// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Host = Kuestenlogik.Bowire.IntegrationTests.Control.TwinHost;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1224: sessions the server holds, for a client that cannot keep the Operate
/// stream alive: opened, taken, set and released over unary calls (here their
/// REST form), each value held for a bounded time, the session closed when idle.
/// </summary>
public sealed class HeldSessionTests
{
    private readonly TwinTarget _target = new();
    private readonly TwinPlugin _plugin;

    public HeldSessionTests() => _plugin = new TwinPlugin(_target);

    private Task<Host> StartAsync(Kuestenlogik.Bowire.Auth.BowireAuditLog? audit = null, Dictionary<string, string?>? settings = null)
        => TwinHost.StartAsync(_plugin, audit, settings);

    private static object Lift(bool deadMan = true) => new
    {
        id = "lift", input = "left.y", service = "HidJoystick", method = "ReportAxis",
        template = """{"Axis":{"KeyAxisIndex":3,"Value":0}}""", valuePath = "Axis.Value", min = -1, max = 1, neutral = 0,
        deadMan, targetKeyPath = "Axis.KeyAxisIndex",
    };

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Call(Host host, HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, new Uri("/bowire/api/v1/control/" + path, UriKind.Relative));
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await host.Http.SendAsync(request, TestContext.Current.CancellationToken);
        var text = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<string> Open(Host host, params object[] bindings)
    {
        var (status, body) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", bindings });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body.GetProperty("sessionId").GetString()!;
    }

    private static async Task Take(Host host, string id)
    {
        var (status, body) = await Call(host, HttpMethod.Post, $"sessions/{id}:take", new { });
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.True(body.GetProperty("taken").GetBoolean(), body.ToString());
    }

    [Fact]
    public async Task Set_HoldsTheValue_ThenSendsNeutral()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);

        var (status, set) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.6, holdMs = 2000 });
        Assert.True(status == HttpStatusCode.OK, set.ToString());
        Assert.True(set.GetProperty("sent").GetBoolean());
        Assert.Equal(2000, set.GetProperty("holdMs").GetInt32());
        Assert.Equal([0.6], _target.Values());

        var (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.True(state.GetProperty("inControl").GetBoolean());
        var lift = state.GetProperty("bindings")[0];
        Assert.Equal(0.6, lift.GetProperty("value").GetDouble());
        Assert.True(lift.TryGetProperty("heldUntil", out _));

        host.Time.Advance(TimeSpan.FromMilliseconds(1999));
        Assert.Equal([0.6], _target.Values());
        host.Time.Advance(TimeSpan.FromMilliseconds(1));
        await _target.Reached(2);
        Assert.Equal([0.6, 0.0], _target.Values());

        (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.True(state.GetProperty("inControl").GetBoolean(), "the hold ending keeps control");
        Assert.False(state.GetProperty("bindings")[0].TryGetProperty("value", out _));
    }

    [Fact]
    public async Task Set_ASecondSet_RestartsTheHold()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.5, holdMs = 1000 });
        host.Time.Advance(TimeSpan.FromMilliseconds(800));
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.7, holdMs = 1000 });

        host.Time.Advance(TimeSpan.FromMilliseconds(800));
        Assert.Equal([0.5, 0.7], _target.Values());
        host.Time.Advance(TimeSpan.FromMilliseconds(200));
        await _target.Reached(3);
        Assert.Equal([0.5, 0.7, 0.0], _target.Values());
    }

    [Fact]
    public async Task Set_TheHoldIsCappedAtMaxHoldMs_AndNoneIsTheMaximum_AndABindingWithoutDeadManKeepsItsValue()
    {
        await using var host = await StartAsync(settings: new() { ["Bowire:Control:MaxHoldMs"] = "3000" });
        var id = await Open(host, Lift(), new
        {
            id = "zoom", input = "zoom", service = "Camera", method = "Zoom", template = """{"Level":0}""", valuePath = "Level",
            min = 0, max = 10, neutral = 0, deadMan = false,
        });
        await Take(host, id);

        var (_, capped) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.4, holdMs = 60000 });
        Assert.Equal(3000, capped.GetProperty("holdMs").GetInt32());
        var (_, none) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.4 });
        Assert.Equal(3000, none.GetProperty("holdMs").GetInt32());
        var (_, zoom) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "zoom", value = 25, holdMs = 1000 });
        Assert.Equal(0, zoom.GetProperty("holdMs").GetInt32());
        Assert.Equal(10, zoom.GetProperty("value").GetDouble());

        host.Time.Advance(TimeSpan.FromMilliseconds(3000));
        await _target.Reached(4);
        Assert.Equal("""{"Level":10}""", _target.Log.Last(l => l.Contains("Level", StringComparison.Ordinal)));
        var (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(10, state.GetProperty("bindings")[1].GetProperty("value").GetDouble());
    }

    [Fact]
    public async Task Set_WithoutControl_OrOnAnUnknownBinding_IsRefused()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());

        var (status, body) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.3 });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("Take control first", body.ToString(), StringComparison.Ordinal);
        await Take(host, id);
        (status, body) = await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "yaw", value = 0.3 });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("No binding 'yaw'", body.ToString(), StringComparison.Ordinal);
        Assert.Empty(_target.Values());
    }

    [Fact]
    public async Task Release_SendsNeutral_AndKeepsControl()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.8 });

        var (_, state) = await Call(host, HttpMethod.Post, $"sessions/{id}:release", new { });

        Assert.Equal([0.8, 0.0], _target.Values());
        Assert.True(state.GetProperty("inControl").GetBoolean());
        Assert.Equal("release", state.GetProperty("neutralised").GetProperty("cause").GetString());
        Assert.False(state.GetProperty("bindings")[0].TryGetProperty("value", out _));
    }

    [Fact]
    public async Task Idle_ClosesTheSession_SendingNeutral_AndACallWaitsAnotherWindow()
    {
        await using var host = await StartAsync(settings: new() { ["Bowire:Control:SessionIdleMs"] = "10000", ["Bowire:Control:MaxHoldMs"] = "60000" });
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.5, holdMs = 60000 });

        host.Time.Advance(TimeSpan.FromMilliseconds(9000));
        var (status, _) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.OK, status);
        host.Time.Advance(TimeSpan.FromMilliseconds(9000));
        Assert.Equal([0.5], _target.Values());

        host.Time.Advance(TimeSpan.FromMilliseconds(1000));
        await _target.Reached(3);
        Assert.Equal([0.5, 0.0], _target.Values());
        Assert.Equal("close", _target.Log.Last());
        (status, _) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Close_SendsNeutral_AndTheSessionIsGone()
    {
        await using var host = await StartAsync();
        var id = await Open(host, Lift());
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.5 });

        var (status, _) = await Call(host, HttpMethod.Delete, $"sessions/{id}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal([0.5, 0.0], _target.Values());
        Assert.Equal("close", _target.Log.Last());
        (status, _) = await Call(host, HttpMethod.Post, $"sessions/{id}:take", new { });
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    // #1211: a server-held session claims its targets like the panel's: a second one is refused as held.
    [Fact]
    public async Task Take_ATargetAnotherSessionHolds_IsRefusedAsHeld()
    {
        await using var host = await StartAsync();
        var first = await Open(host, Lift());
        await Take(host, first);
        var second = await Open(host, Lift());

        var (_, take) = await Call(host, HttpMethod.Post, $"sessions/{second}:take", new { });

        Assert.False(take.GetProperty("taken").GetBoolean());
        Assert.True(take.GetProperty("held").GetBoolean());
        Assert.Contains("Another session on this host operates", take.GetProperty("reason").GetString(), StringComparison.Ordinal);
        var operators = take.GetProperty("session").GetProperty("operators").GetProperty("operators");
        Assert.Equal(first, Assert.Single(operators.EnumerateArray()).GetProperty("sessionId").GetString());
    }

    // #1215: an unreachable target refuses the take, as in the panel.
    [Fact]
    public async Task Take_AnUnreachableTarget_IsRefusedWithWhy()
    {
        await using var host = await StartAsync();
        var plugin = _plugin;
        plugin.Reachability = new BowireReachability(BowireReachabilityState.Unreachable, "Nothing answers on the domain.", []);
        var id = await Open(host, Lift());

        var (_, take) = await Call(host, HttpMethod.Post, $"sessions/{id}:take", new { });

        Assert.False(take.GetProperty("taken").GetBoolean());
        Assert.Equal("Nothing answers on the domain.", take.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Get_HasTheLatestReadingOfEveryFeed()
    {
        await using var host = await StartAsync();
        var plugin = _plugin;
        var (status, opened) = await Call(host, HttpMethod.Post, "sessions", new
        {
            serverUrl = "fake://twin",
            bindings = new[] { Lift() },
            feeds = new object[]
            {
                new { id = "alt", element = "altimeter", value = "altitude", service = "Frame", method = "Positions", request = "{}",
                    valuePath = "Altitude[0]", match = "KeyId=Drone_1" },
                new { id = "name", element = "label", service = "Frame", method = "Positions", request = "{}", valuePath = "KeyId" },
                new { id = "speed", element = "speedometer", service = "Frame", method = "Positions", request = "{}", valuePath = "Lat",
                    longitudePath = "Lon", derive = "ground_speed" },
            },
        });
        Assert.True(status == HttpStatusCode.OK, opened.ToString());
        var id = opened.GetProperty("sessionId").GetString();

        // The stream is opened in the background: report once the session reads it.
        await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken);
        plugin.Report("""{"KeyId":"Drone_2","Altitude":[100]}""");
        plugin.Report("""{"KeyId":"Drone_1","Altitude":[42.5]}""");
        // Once the session asks for a third message, it has read the second.
        while (await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken) < 2) { }
        var (_, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        var readings = state.GetProperty("readings");

        Assert.Equal(42.5, readings[0].GetProperty("value").GetDouble());
        Assert.Equal("altitude", readings[0].GetProperty("valueName").GetString());
        Assert.Equal("\"Drone_1\"", readings[1].GetProperty("json").GetString());
        // A derived feed never shows the raw value under its name; these messages carry no position.
        Assert.False(readings[2].TryGetProperty("value", out _));
        Assert.Equal("", readings[2].TryGetProperty("json", out var json) ? json.GetString() : "");
        Assert.Contains("'Lat' finds no value", readings[2].GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    // #1228: a held session derives rate, ground speed and course as the panel does,
    // over the time the message says it was taken.
    [Fact(Timeout = 60_000)]  // before #1228 a derived feed's stream was never opened, so this waited forever
    public async Task Get_ReportsDerivedFeeds_AsThePanelComputesThem()
    {
        await using var host = await StartAsync();
        var plugin = _plugin;
        var (status, opened) = await Call(host, HttpMethod.Post, "sessions", new
        {
            serverUrl = "fake://twin",
            bindings = new[] { Lift() },
            feeds = new object[]
            {
                new { id = "climb", element = "vario", service = "Frame", method = "Positions", request = "{}",
                    valuePath = "Altitude[0]", derive = "rate", timePath = "At" },
                new { id = "speed", element = "speedometer", service = "Frame", method = "Positions", request = "{}",
                    valuePath = "Lat", longitudePath = "Lon", derive = "ground_speed", timePath = "At" },
                new { id = "course", element = "compass", service = "Frame", method = "Positions", request = "{}",
                    valuePath = "Lat", longitudePath = "Lon", derive = "course", timePath = "At" },
            },
        });
        Assert.True(status == HttpStatusCode.OK, opened.ToString());
        var id = opened.GetProperty("sessionId").GetString();
        // 10 m east on the equator, in half a second.
        var east = 10 / (6371008.8 * Math.PI / 180);
        await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken);

        plugin.Report("""{"At":"2026-12-18T10:00:00.000Z","Altitude":[100],"Lat":0,"Lon":0}""");
        while (await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken) < 1) { }
        var (_, first) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        plugin.Report($$"""{"At":"2026-12-18T10:00:00.500Z","Altitude":[102],"Lat":0,"Lon":{{east.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}""");
        while (await plugin.Asked.Reader.ReadAsync(TestContext.Current.CancellationToken) < 2) { }
        var (_, second) = await Call(host, HttpMethod.Get, $"sessions/{id}");

        // One message is no rate yet: no value, and no error either.
        foreach (var reading in first.GetProperty("readings").EnumerateArray())
        {
            Assert.False(reading.TryGetProperty("value", out _), reading.ToString());
            Assert.Equal("", reading.TryGetProperty("error", out var e) ? e.GetString() : "");
        }
        var readings = second.GetProperty("readings");
        Assert.Equal(4, readings[0].GetProperty("value").GetDouble(), 9);      // 2 m up in 0.5 s
        Assert.Equal(20, readings[1].GetProperty("value").GetDouble(), 6);     // 10 m in 0.5 s
        Assert.Equal(90, readings[2].GetProperty("value").GetDouble(), 6);     // east
    }

    [Fact]
    public async Task Open_FromAPreset_UsesItsBindings_AndNamingNoneOrTwoSourcesIsRefused()
    {
        await using var host = await StartAsync();

        var (status, opened) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetPluginId = "fake", presetId = "drone" });
        Assert.True(status == HttpStatusCode.OK, opened.ToString());
        Assert.Equal("drone", opened.GetProperty("cockpit").GetString());
        Assert.Equal("lift", opened.GetProperty("bindings")[0].GetProperty("id").GetString());

        (status, _) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetId = "drone", bindings = new[] { Lift() } });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        (status, _) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetId = "nothing" });
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task List_PagesTheCallersSessions()
    {
        await using var host = await StartAsync();
        string[] ids = [await Open(host, Lift()), await Open(host, Lift()), await Open(host, Lift())];

        var (_, first) = await Call(host, HttpMethod.Get, "sessions?pageSize=2");
        var token = first.GetProperty("nextPageToken").GetString();
        var (_, second) = await Call(host, HttpMethod.Get, $"sessions?pageSize=2&pageToken={token}");

        var seen = first.GetProperty("sessions").EnumerateArray().Concat(second.GetProperty("sessions").EnumerateArray())
            .Select(s => s.GetProperty("sessionId").GetString()).ToList();
        Assert.Equal(ids.Order(StringComparer.Ordinal), seen);
        Assert.False(second.TryGetProperty("nextPageToken", out var none) && none.GetString()!.Length > 0);
    }

    [Fact]
    public async Task HostShutdown_SendsNeutral_AndClosesTheChannels()
    {
        var host = await StartAsync();
        try
        {
            var id = await Open(host, Lift());
            await Take(host, id);
            await Call(host, HttpMethod.Post, $"sessions/{id}:set", new { bindingId = "lift", value = 0.9 });

            await host.App.StopAsync(TestContext.Current.CancellationToken);

            Assert.Equal([0.9, 0.0], _target.Values());
            Assert.Equal("close", _target.Log.Last());
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    public async Task TakeAndClose_GoToTheHostsAuditLog()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bowire-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var audit = new Kuestenlogik.Bowire.Auth.BowireAuditLog(dir);
            await using (var host = await StartAsync(audit))
            {
                var (_, opened) = await Call(host, HttpMethod.Post, "sessions", new { serverUrl = "fake://twin", presetId = "drone" });
                var id = opened.GetProperty("sessionId").GetString()!;
                await Take(host, id);
                await Call(host, HttpMethod.Delete, $"sessions/{id}");
            }

            var lines = (await File.ReadAllLinesAsync(audit.File, TestContext.Current.CancellationToken)).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Equal(["control.take", "control.release"], lines.Select(l => l.GetProperty("action").GetString()));
            Assert.All(lines, l => Assert.Contains("drone", l.GetProperty("detail").GetString(), StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // #1207: two sticks guidance moves; the map's position feeds; its route one waypoint 100 m north.
    private static object Guided(string id, string input, int axis) => new
    {
        id, input, service = "HidJoystick", method = "ReportAxis", template = "{\"Axis\":{\"KeyAxisIndex\":" + axis + ",\"Value\":0}}",
        valuePath = "Axis.Value", min = -1, max = 1, neutral = 0, deadMan = true, targetKeyPath = "Axis.KeyAxisIndex",
    };

    private static object MapCockpit(object? mission = null) => new
    {
        serverUrl = "fake://twin",
        bindings = new[] { Guided("forward", "left.y", 1), Guided("yaw", "right.x", 2) },
        feeds = new object[]
        {
            new { id = "lat", element = "map", value = "latitude", service = "Frame", method = "Positions", request = "{}", valuePath = "Lat" },
            new { id = "lon", element = "map", value = "longitude", service = "Frame", method = "Positions", request = "{}", valuePath = "Lon" },
        },
        elements = new object[]
        {
            mission is null
                ? new
                {
                    id = "map", kind = "map", label = "Map",
                    waypoints = new[] { new { latitude = 47.0508983, longitude = 8.31 } },
                    guidance = new
                    {
                        forward = new { input = "left.y" }, yaw = new { input = "right.x" }, fullSpeedMps = 32, fullYawDegPerS = 90,
                        speedLimitMps = 12, arrivalToleranceM = 4, slowdownM = 25, yawFullAtDeg = 45,
                    },
                }
                : new { id = "map", kind = "map", label = "Map", mission },
        },
    };

    private static async Task<string> OpenMap(Host host, object? mission = null)
    {
        var (status, body) = await Call(host, HttpMethod.Post, "sessions", MapCockpit(mission));
        Assert.True(status == HttpStatusCode.OK, body.ToString());
        return body.GetProperty("sessionId").GetString()!;
    }

    private static string RouteState(JsonElement session) => session.GetProperty("route").GetProperty("state").GetString()!;

    [Fact]
    public async Task Fly_GuidesTheElementsRoute_WithItsGuidanceAndFeeds_PausesResumesAndAborts()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);
        await Take(host, id);

        var (status, flying) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "map" });
        Assert.True(status == HttpStatusCode.OK, flying.ToString());
        Assert.Equal("flying", RouteState(flying));
        // 100 m south of the waypoint: guidance pushes forward.
        _plugin.Report("""{"Lat":47.05,"Lon":8.31}""");
        await _target.When(() => _target.Values(1).Any(v => v > 0));

        var (_, paused) = await Call(host, HttpMethod.Post, $"sessions/{id}:pause", new { });
        Assert.Equal("paused", RouteState(paused));
        Assert.Equal(0, _target.Values(1)[^1]);
        var (_, resumed) = await Call(host, HttpMethod.Post, $"sessions/{id}:resume", new { });
        Assert.Equal("flying", RouteState(resumed));

        var (_, stopped) = await Call(host, HttpMethod.Post, $"sessions/{id}:abort", new { });
        Assert.Equal("stopped", RouteState(stopped));
        Assert.Equal("abort", stopped.GetProperty("route").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Fly_GivenWaypoints_FlyThoseInPlaceOfTheElements_AndAnUnflyableRouteIsRefusedWithWhy()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);

        var (_, refused) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "map" });
        Assert.Equal("refused", RouteState(refused));
        Assert.Equal("take control first", refused.GetProperty("route").GetProperty("reason").GetString());

        await Take(host, id);
        (_, refused) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly",
            new { element = "map", waypoints = new[] { new { latitude = 95.0, longitude = 8.31 } } });
        Assert.Equal("a waypoint is off the globe", refused.GetProperty("route").GetProperty("reason").GetString());

        var (status, unknown) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "radar" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("No element 'radar'", unknown.ToString(), StringComparison.Ordinal);
    }

    // A coordinate left out is no 0: the route is refused, not flown to the equator or the prime meridian.
    [Theory]
    [InlineData("""{"longitude":8.31}""")]
    [InlineData("""{"latitude":47.05}""")]
    [InlineData("""{"altitude":80}""")]
    public async Task Fly_AWaypointWithoutACoordinate_IsRefused(string waypoint)
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);
        await Take(host, id);

        var (_, refused) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly",
            new { element = "map", waypoints = new[] { JsonDocument.Parse(waypoint).RootElement } });

        Assert.Equal("refused", RouteState(refused));
        Assert.Equal("a waypoint needs both a latitude and a longitude", refused.GetProperty("route").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Fly_ACoordinateOfZeroThatIsGiven_IsFlown()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);
        await Take(host, id);

        var (_, flying) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly",
            new { element = "map", waypoints = new[] { new { latitude = 0.0, longitude = 0.0 } } });

        Assert.Equal("flying", RouteState(flying));
    }

    // #1225: a fly naming no element flies the session's one element with a route, so a CLI or LLM need not know it.
    [Fact]
    public async Task Fly_NamingNoElement_FliesTheSessionsOneRouteElement()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host);
        await Take(host, id);

        var (status, flying) = await Call(host, HttpMethod.Post, $"sessions/{id}:fly",
            new { waypoints = new[] { new { latitude = 47.0508983, longitude = 8.31 } } });

        Assert.True(status == HttpStatusCode.OK, flying.ToString());
        Assert.Equal("map", flying.GetProperty("route").GetProperty("element").GetString());
        Assert.Equal("flying", RouteState(flying));
    }

    // A route in flight keeps the session open past the idle window; it closes once the route has ended.
    [Fact]
    public async Task Idle_ARouteInFlight_KeepsTheSessionOpen()
    {
        await using var host = await StartAsync(settings: new()
        {
            ["Bowire:Control:SessionIdleMs"] = "10000", ["Bowire:Control:RouteFixTimeoutMs"] = "600000",
        });
        var id = await OpenMap(host);
        await Take(host, id);
        await Call(host, HttpMethod.Post, $"sessions/{id}:fly", new { element = "map" });

        host.Time.Advance(TimeSpan.FromMilliseconds(10000));
        var (status, state) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("flying", RouteState(state));

        await Call(host, HttpMethod.Post, $"sessions/{id}:abort", new { });
        var closes = _target.Log.Count(l => l == "close");
        host.Time.Advance(TimeSpan.FromMilliseconds(10000));
        await _target.When(() => _target.Log.Count(l => l == "close") > closes);
        (status, _) = await Call(host, HttpMethod.Get, $"sessions/{id}");
        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    // #1214: with no route flown here, abort names the element whose mission the device flies on its own.
    [Fact]
    public async Task Abort_AMissionTheDeviceFliesOnItsOwn_CallsItsAbort()
    {
        await using var host = await StartAsync();
        var id = await OpenMap(host, new
        {
            abort = new { service = "Mission", method = "Abort", template = """{"Id":7}""" }, continuesWithoutOperator = true,
        });
        await Take(host, id);

        var (status, stopped) = await Call(host, HttpMethod.Post, $"sessions/{id}:abort", new { element = "map" });

        Assert.True(status == HttpStatusCode.OK, stopped.ToString());
        Assert.Equal("stopped", RouteState(stopped));
        Assert.Contains("""Abort {"Id":7}""", _target.Log);
    }

    // A session belongs to its opener: another user's call is refused, an unknown id is not found.
    [Fact]
    public async Task Get_AnotherUsersSession_IsRefused()
    {
        var held = new HeldSessions(new ServiceCollection().BuildServiceProvider());
        var registry = new BowireProtocolRegistry();
        registry.Register(new TwinPlugin(_target));
        var pipeline = new Invocation.BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
        var alice = new OperateOwner("alice", "Alice", null, false);
        var bob = new OperateOwner("bob", "Bob", null, false);
        var session = held.Create(closed => new HeldSession(
            [new BowireControlBinding("lift", "left.y", "HidJoystick", "ReportAxis", """{"Axis":{"Value":0}}""", "Axis.Value", -1, 1, 0, true, null)],
            [], [], "fake://twin", "fake", "", pipeline, new ControlOptions(), new FakeTimeProvider(), new OperateSessions(), alice, null, closed));
        await using (session)
        {
            await session.OpenAsync(TestContext.Current.CancellationToken);

            Assert.Same(session, held.Get(session.Id, alice));
            var refused = Assert.Throws<Grpc.Core.RpcException>(() => held.Get(session.Id, bob));
            Assert.Equal(Grpc.Core.StatusCode.PermissionDenied, refused.StatusCode);
            Assert.Empty(held.Of(bob, null, 10));
            Assert.Equal(Grpc.Core.StatusCode.NotFound, Assert.Throws<Grpc.Core.RpcException>(() => held.Get("nothing", alice)).StatusCode);
        }
    }
}
