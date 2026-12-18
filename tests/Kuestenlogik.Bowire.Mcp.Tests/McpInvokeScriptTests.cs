// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Mcp;
using Kuestenlogik.Bowire.Mock;
using Kuestenlogik.Bowire.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Mcp.Tests;

/// <summary>
/// #1059 — <c>bowire.invoke</c> runs a method with the pre-request and
/// post-response scripts the workbench saved for it in a workspace's
/// <c>scripts.json</c>.
/// </summary>
[Collection(nameof(BowireConfigFixture))]
public sealed class McpInvokeScriptTests : IAsyncDisposable
{
    private const string Url = "http://127.0.0.1:1";
    private readonly string _home;
    private readonly string? _previous;
    private readonly BowireMockHandleRegistry _mocks = new();
    private readonly EchoProtocol _echo = new();
    private readonly EchoProtocol _grpc = new("grpc");

    public McpInvokeScriptTests()
    {
        _home = Path.Combine(Path.GetTempPath(), "bowire-mcp-scripts-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_home, ".bowire"));
        _previous = McpPaths.HomeDirOverride;
        McpPaths.HomeDirOverride = _home;
        File.WriteAllText(Path.Combine(_home, ".bowire", "workspaces.json"),
            """{ "workspaces": [ { "id": "ws1", "name": "One" } ] }""");
    }

    public async ValueTask DisposeAsync()
    {
        McpPaths.HomeDirOverride = _previous;
        await _mocks.DisposeAsync();
        try { Directory.Delete(_home, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private void WriteScripts(string pre, string post)
    {
        var dir = Path.Combine(_home, ".bowire", "workspaces", "ws1");
        Directory.CreateDirectory(dir);
        var doc = new { scripts = new Dictionary<string, object> { ["Orders::Get"] = new { preScript = pre, postScript = post } } };
        File.WriteAllText(Path.Combine(dir, "scripts.json"), JsonSerializer.Serialize(doc));
    }

    private BowireMcpTools Tools()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(_echo);
        registry.Register(_grpc);
        return new BowireMcpTools(registry, _mocks, new BowireMcpConfirmationStore(),
            new Kuestenlogik.Bowire.Recording.BowireRecordingSession(),
            Options.Create(new BowireMcpOptions { AllowArbitraryUrls = true, LoadAllowlistFromEnvironments = false, RequireConfirmationForMutations = false }),
            NullLogger<BowireMcpTools>.Instance);
    }

    [Fact]
    public async Task The_Workspace_Pre_Script_Shapes_The_Request_That_Goes_Out()
    {
        WriteScripts(
            "ctx.request.headers.set('x-trace', 'abc'); ctx.request.body = JSON.stringify({ id: 7 });",
            "");

        var json = await Tools().Invoke(Url, "Orders", "Get", protocol: "echo", workspaceId: "ws1", ct: TestContext.Current.CancellationToken);

        Assert.Equal("""{"id":7}""", _echo.LastBody);
        Assert.Equal("abc", _echo.LastHeaders!["x-trace"]);
        Assert.Null(JsonDocument.Parse(json).RootElement.GetProperty("scriptError").GetString());
    }

    // ---- #1176: ctx.deadline.setSeconds is the call's deadline ----

    [Fact]
    public async Task A_Grpc_Pre_Script_Deadline_Is_The_Calls_Deadline()
    {
        WriteScripts("ctx.deadline.setSeconds(42);", "");

        var before = DateTime.UtcNow;
        await Tools().Invoke(Url, "Orders", "Get", protocol: "grpc", workspaceId: "ws1",
            deadlineMs: 600_000, ct: TestContext.Current.CancellationToken);

        // The script's 42 s, not the tool's 600 s; and no header named after it.
        var deadline = BowireMetadataKeys.ReadDeadline(_grpc.LastHeaders);
        Assert.NotNull(deadline);
        Assert.InRange(deadline.Value, before.AddSeconds(41), DateTime.UtcNow.AddSeconds(42));
        Assert.False(_grpc.LastHeaders!.ContainsKey("grpc-timeout"));
    }

    [Fact]
    public async Task A_Grpc_Pre_Script_Reads_The_Deadline_The_Call_Was_Given()
    {
        WriteScripts("ctx.metadata.set('x-had', String(ctx.deadline.getSeconds()));", "");

        var before = DateTime.UtcNow;
        await Tools().Invoke(Url, "Orders", "Get", protocol: "grpc", workspaceId: "ws1",
            deadlineMs: 60_000, ct: TestContext.Current.CancellationToken);

        Assert.Equal("60", _grpc.LastHeaders!["x-had"]);
        // A script that does not set one leaves the given deadline as it was.
        Assert.InRange(BowireMetadataKeys.ReadDeadline(_grpc.LastHeaders)!.Value,
            before.AddSeconds(59), DateTime.UtcNow.AddSeconds(60));
    }

    [Fact]
    public async Task Without_A_Deadline_A_Grpc_Pre_Script_Gets_None_And_Sends_None()
    {
        WriteScripts("ctx.metadata.set('x-had', String(ctx.deadline.getSeconds()));", "");

        await Tools().Invoke(Url, "Orders", "Get", protocol: "grpc", workspaceId: "ws1",
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("0", _grpc.LastHeaders!["x-had"]);
        Assert.Null(BowireMetadataKeys.ReadDeadline(_grpc.LastHeaders));
    }

    [Fact]
    public async Task A_Failing_Post_Script_Assertion_Comes_Back_With_The_Response()
    {
        WriteScripts("", "ctx.log.info('checked'); ctx.assert.equal(ctx.response.status, 'NotFound', 'status');");

        var json = await Tools().Invoke(Url, "Orders", "Get", protocol: "echo", workspaceId: "ws1", ct: TestContext.Current.CancellationToken);

        var root = JsonDocument.Parse(json).RootElement;
        Assert.Equal("OK", root.GetProperty("status").GetString());
        Assert.StartsWith("post-response script:", root.GetProperty("scriptError").GetString(), StringComparison.Ordinal);
        Assert.Contains("checked", root.GetProperty("scriptLog")[0].GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scripts_False_And_No_Workspace_Run_None()
    {
        WriteScripts("ctx.request.body = '{\"id\":7}';", "");

        await Tools().Invoke(Url, "Orders", "Get", protocol: "echo", body: "{}", workspaceId: "ws1", scripts: false, ct: TestContext.Current.CancellationToken);
        Assert.Equal("{}", _echo.LastBody);

        var json = await Tools().Invoke(Url, "Orders", "Get", protocol: "echo", body: "{}", ct: TestContext.Current.CancellationToken);
        Assert.Equal("{}", _echo.LastBody);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(json).RootElement.GetProperty("scriptLog").ValueKind);
    }

    [Fact]
    public async Task An_Unknown_Workspace_Is_Named_In_The_Answer()
    {
        var answer = await Tools().Invoke(Url, "Orders", "Get", protocol: "echo", workspaceId: "nope", ct: TestContext.Current.CancellationToken);

        Assert.Contains("No workspace with id 'nope'", answer, StringComparison.Ordinal);
        Assert.Null(_echo.LastBody);
    }

    [Fact]
    public async Task A_Scripts_Own_Request_Is_Held_To_The_Allowlist()
    {
        // #1111 — a script cannot reach a URL the agent could not.
        WriteScripts("await ctx.sendRequest({ protocol: 'echo', serverUrl: 'http://elsewhere.local', service: 'S', method: 'M' });", "");
        var registry = new BowireProtocolRegistry();
        registry.Register(_echo);
        var tools = new BowireMcpTools(registry, _mocks, new BowireMcpConfirmationStore(),
            new Kuestenlogik.Bowire.Recording.BowireRecordingSession(),
            Options.Create(new BowireMcpOptions { AllowArbitraryUrls = false, AllowedServerUrls = { Url }, LoadAllowlistFromEnvironments = false, RequireConfirmationForMutations = false }),
            NullLogger<BowireMcpTools>.Instance);

        var json = await tools.Invoke(Url, "Orders", "Get", protocol: "echo", workspaceId: "ws1", ct: TestContext.Current.CancellationToken);

        var error = JsonDocument.Parse(json).RootElement.GetProperty("scriptError").GetString();
        Assert.Contains("elsewhere.local", error, StringComparison.Ordinal);
        Assert.Null(_echo.LastBody);
    }

    // Answers every call with OK and keeps what it was sent.
    private sealed class EchoProtocol(string id = "echo") : IBowireProtocol
    {
        public string? LastBody { get; private set; }
        public Dictionary<string, string>? LastHeaders { get; private set; }
        public string Id => id;
        public string Name => "Echo";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            LastBody = jsonMessages[0];
            LastHeaders = metadata;
            return Task.FromResult(new InvokeResult("""{"ok":true}""", 1, "OK", new Dictionary<string, string>()));
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
