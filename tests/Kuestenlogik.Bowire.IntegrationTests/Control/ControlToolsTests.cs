// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Json;
using System.Text.Json;
using Kuestenlogik.Bowire.Control.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1226: the control rpcs as tools: <c>bowire.control.*</c> on an MCP server,
/// through the host at <c>Bowire:Control:Host</c> or the control services the
/// server starts itself, and <c>bowire_control_*</c> for the assistant, in the
/// host for the person chatting.
/// </summary>
public sealed class ControlToolsTests
{
    private static readonly string[] s_names =
        ["check", "open", "take", "set", "fly", "pause", "resume", "abort", "release", "state", "close"];

    private readonly TwinTarget _target = new();
    private readonly TwinPlugin _plugin;

    public ControlToolsTests() => _plugin = new TwinPlugin(_target);

    private static string Host(TwinHost host) => host.App.Urls.First() + "/bowire";

    /// <summary>The MCP tools as AI functions, calling the host at <paramref name="hostUrl"/>, or an in-process one serving the twin.</summary>
    private (Dictionary<string, AIFunction> Tools, ControlToolConnection Connection) McpTools(string? hostUrl, Func<string, string?>? refuseUrl = null)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [ControlToolConnection.HostKey] = hostUrl }).Build();
        var registry = new BowireProtocolRegistry();
        registry.Register(_plugin);
        var connection = new ControlToolConnection(config, () => registry);
        var tools = new ControlTools(connection.CallsAsync, refuseUrl).Functions(ControlMcpExtensions.ToolPrefix);
        return (tools.ToDictionary(t => t.Name[ControlMcpExtensions.ToolPrefix.Length..]), connection);
    }

    private static async Task<JsonElement> Call(Dictionary<string, AIFunction> tools, string name, object args)
    {
        var values = JsonSerializer.SerializeToElement(args).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
        var result = await tools[name].InvokeAsync(new AIFunctionArguments(values), TestContext.Current.CancellationToken);
        // Text as the tool wrote it, for an MCP client to read as the tool's text.
        var text = Assert.IsType<string>(result);
        return JsonDocument.Parse(text).RootElement;
    }

    [Fact]
    public async Task Mcp_TheServerListsTheElevenTools_WithTheirParameters()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddMcpServer().WithBowireControlTools();
        await using var provider = services.BuildServiceProvider();

        var tools = provider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!;

        Assert.Equal(s_names.Select(n => "bowire.control." + n).Order(StringComparer.Ordinal),
            tools.Select(t => t.ProtocolTool.Name).Where(n => n.StartsWith("bowire.control.", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        var fly = tools.Single(t => t.ProtocolTool.Name == "bowire.control.fly").ProtocolTool.InputSchema;
        var required = fly.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(["sessionId", "waypoints"], required);
        var waypoint = fly.GetProperty("properties").GetProperty("waypoints").GetProperty("items");
        Assert.Equal(["latitude", "longitude"], waypoint.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("number", waypoint.GetProperty("properties").GetProperty("latitude").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Mcp_FlyWithoutALatitude_IsRefusedAndNotFlownToZero()
    {
        var (tools, connection) = McpTools(null);
        await using var _ = connection;
        var id = (await Call(tools, "open", new { url = "fake://twin", preset = "rover" })).GetProperty("sessionId").GetString()!;
        await Call(tools, "take", new { sessionId = id });

        var flown = await Call(tools, "fly", new { sessionId = id, waypoints = new[] { new { longitude = 8.32 } } });

        Assert.Equal("refused", flown.GetProperty("route").GetProperty("state").GetString());
        Assert.Equal("a waypoint needs both a latitude and a longitude", flown.GetProperty("route").GetProperty("reason").GetString());
        await Call(tools, "close", new { sessionId = id });
    }

    [Fact]
    public async Task Mcp_OpenTakeSetStateClose_OnTheHostNamedInConfiguration()
    {
        await using var host = await TwinHost.StartAsync(_plugin);
        var (tools, connection) = McpTools(Host(host));
        await using var _ = connection;

        var session = await Call(tools, "open", new { url = "fake://twin", preset = "fake/drone" });
        var id = session.GetProperty("sessionId").GetString()!;
        Assert.True((await Call(tools, "take", new { sessionId = id })).GetProperty("taken").GetBoolean());
        await Call(tools, "set", new { sessionId = id, binding = "lift", value = 0.6, holdMs = 2000 });
        Assert.Equal([0.6], _target.Values());

        var state = await Call(tools, "state", new { sessionId = id });
        Assert.True(state.GetProperty("inControl").GetBoolean());

        await Call(tools, "close", new { sessionId = id });
        Assert.Equal([0.6, 0.0], _target.Values());
        var gone = await Call(tools, "state", new { sessionId = id });
        Assert.Contains("No control session", gone.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Mcp_FlyToACoordinate_IsOpenTakeAndFlyWithOneWaypoint_OnItsOwnHost()
    {
        var (tools, connection) = McpTools(null);
        await using var _ = connection;

        var check = await Call(tools, "check", new { url = "fake://twin", preset = "rover" });
        Assert.Contains(check.GetProperty("checks").EnumerateArray(), c => c.GetProperty("kind").GetString() == "binding");

        var id = (await Call(tools, "open", new { url = "fake://twin", preset = "rover" })).GetProperty("sessionId").GetString()!;
        await Call(tools, "take", new { sessionId = id });
        var flown = await Call(tools, "fly", new { sessionId = id, waypoints = new[] { new { latitude = 47.06, longitude = 8.32 } } });

        Assert.False(flown.TryGetProperty("error", out var error), error.ToString());
        Assert.Equal("map", flown.GetProperty("route").GetProperty("element").GetString());
        await Call(tools, "close", new { sessionId = id });
    }

    [Fact]
    public async Task Mcp_ACockpitWithoutARoute_AnswersThatItCannotFly()
    {
        var (tools, connection) = McpTools(null);
        await using var _ = connection;
        var id = (await Call(tools, "open", new { url = "fake://twin", preset = "drone" })).GetProperty("sessionId").GetString()!;
        await Call(tools, "take", new { sessionId = id });

        var flown = await Call(tools, "fly", new { sessionId = id, waypoints = new[] { new { latitude = 47.06, longitude = 8.32 } } });

        Assert.Contains("cannot fly a route", flown.GetProperty("error").GetString(), StringComparison.Ordinal);
        await Call(tools, "close", new { sessionId = id });
    }

    [Fact]
    public async Task Mcp_AUrlOffTheAllowlist_IsRefusedBeforeAnyCall()
    {
        var (tools, connection) = McpTools("http://127.0.0.1:9/", url => $"\"{url}\" is not on the allowlist.");
        await using var _ = connection;

        var open = await Call(tools, "open", new { url = "fake://elsewhere", preset = "drone" });

        Assert.Equal("\"fake://elsewhere\" is not on the allowlist.", open.GetProperty("error").GetString());
        Assert.Empty(_target.Log);
    }

    [Fact]
    public async Task Assistant_TheToolsRunInTheHost_ForThePersonChatting()
    {
        await using var host = await TwinHost.StartAsync(_plugin);
        var tools = host.App.Services.GetKeyedServices<AITool>(BowireAssistantTools.WriteSideKey).OfType<AIFunction>()
            .Where(t => t.Name.StartsWith(ControlAssistantTools.ToolPrefix, StringComparison.Ordinal))
            .ToDictionary(t => t.Name[ControlAssistantTools.ToolPrefix.Length..]);
        Assert.Equal(s_names.Order(StringComparer.Ordinal), tools.Keys.Order(StringComparer.Ordinal));
        await using var scope = host.App.Services.CreateAsyncScope();
        host.App.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        var id = (await Call(tools, "open", new { url = "fake://twin", preset = "drone" })).GetProperty("sessionId").GetString()!;
        Assert.True((await Call(tools, "take", new { sessionId = id })).GetProperty("taken").GetBoolean());
        await Call(tools, "set", new { sessionId = id, binding = "lift", value = 0.4, holdMs = 1000 });
        await Call(tools, "close", new { sessionId = id });

        Assert.Equal([0.4, 0.0], _target.Values());
    }

    // #1241: the person takes over from their assistant at once, and the
    // assistant's next call says so.
    [Fact]
    public async Task Assistant_ThePersonTakesOverAtOnce_AndTheAssistantsNextCallSaysSo()
    {
        await using var host = await TwinHost.StartAsync(_plugin);
        var tools = host.App.Services.GetKeyedServices<AITool>(BowireAssistantTools.WriteSideKey).OfType<AIFunction>()
            .Where(t => t.Name.StartsWith(ControlAssistantTools.ToolPrefix, StringComparison.Ordinal))
            .ToDictionary(t => t.Name[ControlAssistantTools.ToolPrefix.Length..]);
        await using var scope = host.App.Services.CreateAsyncScope();
        host.App.Services.GetRequiredService<IHttpContextAccessor>().HttpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        var assistant = (await Call(tools, "open", new { url = "fake://twin", preset = "drone" })).GetProperty("sessionId").GetString()!;
        Assert.True((await Call(tools, "take", new { sessionId = assistant })).GetProperty("taken").GetBoolean());
        await Call(tools, "set", new { sessionId = assistant, binding = "lift", value = 0.4, holdMs = 60_000 });
        Assert.True((await Call(tools, "state", new { sessionId = assistant })).GetProperty("assistant").GetBoolean());

        // The person, through the rpcs: their session is no assistant's.
        using var open = await host.Http.PostAsJsonAsync(new Uri("/bowire/api/v1/control/sessions", UriKind.Relative),
            new { serverUrl = "fake://twin", presetPluginId = "fake", presetId = "drone" }, TestContext.Current.CancellationToken);
        var person = (await open.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken)).GetProperty("sessionId").GetString()!;
        using var take = await host.Http.PostAsJsonAsync(new Uri($"/bowire/api/v1/control/sessions/{person}:take", UriKind.Relative),
            new { }, TestContext.Current.CancellationToken);
        var taken = await take.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.True(taken.GetProperty("taken").GetBoolean(), taken.ToString());
        Assert.False(taken.GetProperty("session").TryGetProperty("assistant", out var flag) && flag.GetBoolean());

        var set = await Call(tools, "set", new { sessionId = assistant, binding = "lift", value = 0.6 });
        Assert.Contains("took over control in the control panel", set.GetProperty("error").GetString(), StringComparison.Ordinal);
        var state = await Call(tools, "state", new { sessionId = assistant });
        Assert.False(state.TryGetProperty("inControl", out var inControl) && inControl.GetBoolean());
        Assert.Equal("taken_over", state.GetProperty("neutralised").GetProperty("cause").GetString());
        var retake = await Call(tools, "take", new { sessionId = assistant });
        Assert.Contains("took over from you", retake.GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal([0.4, 0.0], _target.Values());
    }
}
