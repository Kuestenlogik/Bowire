// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kuestenlogik.Bowire.Protocol.Soap;
using Kuestenlogik.Bowire.Protocol.SocketIo;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.LearnedMethods.Tests;

/// <summary>
/// #1151: the LearnedMethods service as the workbench reaches it, the JSON
/// transcoding under Bowire's base path, forgetting an event the Socket.IO
/// plugin keeps in the workspace's <c>plugin-state.json</c>.
/// </summary>
public sealed class LearnedMethodsServiceTests : IAsyncLifetime
{
    private const string Harbor = "http://localhost:3000/harbor";

    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _root = null!;

    public async ValueTask InitializeAsync()
    {
        // The contribution and the protocol scans read loaded assemblies.
        _ = typeof(LearnedMethodsRpc).Assembly;
        _ = typeof(BowireSocketIoProtocol).Assembly;
        _ = typeof(BowireSoapProtocol).Assembly;
        _root = Path.Combine(Path.GetTempPath(), $"learned-methods-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddBowire();
        _app = builder.Build();
        _app.MapBowire("bowire");
        await _app.StartAsync(TestContext.Current.CancellationToken);
        _http = new HttpClient { BaseAddress = new Uri(_app.Urls.First()) };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private string StateFile => Path.Combine(_root, "plugin-state.json");

    private async Task LearnAsync(params (string Event, string Direction)[] events)
    {
        var list = JsonSerializer.Serialize(events.Select(e => new { @event = e.Event, direction = e.Direction }));
        var file = new Dictionary<string, Dictionary<string, string>>
        {
            ["socketio"] = new() { ["learnedEvents:" + Harbor] = list },
        };
        await File.WriteAllTextAsync(StateFile, JsonSerializer.Serialize(file), TestContext.Current.CancellationToken);
    }

    private Task<HttpResponseMessage> ForgetAsync(string protocol, string method, string? workspace = "harbor") =>
        _http.PostAsJsonAsync(
            new Uri("/bowire/api/v1/learned-methods:forget", UriKind.Relative),
            new { protocol, serverUrl = Harbor, service = "Socket.IO", method, workspaceId = workspace, storageRoot = _root },
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task Forget_Removes_The_Event_From_The_Workspace_File()
    {
        await LearnAsync(("tick", "listen"), ("join-dock", "emit"));

        using var response = await ForgetAsync("socketio", "tick");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var state = JsonDocument.Parse(await File.ReadAllTextAsync(StateFile, TestContext.Current.CancellationToken));
        Assert.Equal(
            """[{"event":"join-dock","direction":"emit"}]""",
            state.RootElement.GetProperty("socketio").GetProperty("learnedEvents:" + Harbor).GetString());

        using var again = await ForgetAsync("socketio", "tick");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task An_Emit_Event_Is_Forgotten_By_Its_Method_Name()
    {
        await LearnAsync(("join-dock", "emit"));

        using var response = await ForgetAsync("socketio", "emit:join-dock");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var state = JsonDocument.Parse(await File.ReadAllTextAsync(StateFile, TestContext.Current.CancellationToken));
        Assert.False(state.RootElement.TryGetProperty("socketio", out _));
    }

    [Theory]
    [InlineData("socketio", "listen", HttpStatusCode.NotFound)]
    [InlineData("mqtt-not-loaded", "tick", HttpStatusCode.NotFound)]
    [InlineData("soap", "tick", HttpStatusCode.BadRequest)]
    public async Task What_Cannot_Be_Forgotten_Is_Refused(string protocol, string method, HttpStatusCode expected)
    {
        await LearnAsync(("tick", "listen"));
        using var response = await ForgetAsync(protocol, method);
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task A_Request_Without_A_Workspace_Is_Refused()
    {
        using var response = await ForgetAsync("socketio", "tick", workspace: null);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
