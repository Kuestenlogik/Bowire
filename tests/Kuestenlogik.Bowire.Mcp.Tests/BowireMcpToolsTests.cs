// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Mcp;
using Kuestenlogik.Bowire.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Mcp.Tests;

/// <summary>
/// Unit tests for <see cref="BowireMcpTools"/>. Each test injects a hand-rolled
/// <see cref="BowireProtocolRegistry"/> with one or zero stub plugins so the
/// allowlist + protocol-resolution branches can be exercised without a live
/// MCP transport or HTTP server.
/// </summary>
public class BowireMcpToolsTests : IAsyncDisposable
{
    private readonly List<BowireMockHandleRegistry> _registries = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var r in _registries)
        {
            await r.DisposeAsync();
        }
        GC.SuppressFinalize(this);
    }

    private BowireMcpTools BuildTools(
        BowireProtocolRegistry? registry = null,
        BowireMcpOptions? options = null,
        BowireMockHandleRegistry? mockHandles = null,
        BowireMcpConfirmationStore? confirmations = null)
    {
        registry ??= new BowireProtocolRegistry();
        // LoadAllowlistFromEnvironments must default to false in tests so the
        // ctor doesn't read the user's actual ~/.bowire/environments.json.
        // RequireConfirmationForMutations defaults to off so the bulk of
        // existing assertions on MockStart don't have to thread a token
        // through. Tests that exercise the confirmation gate flip it
        // back on explicitly.
        options ??= new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            RequireConfirmationForMutations = false,
        };
        if (mockHandles is null)
        {
            mockHandles = new BowireMockHandleRegistry();
            _registries.Add(mockHandles);
        }
        confirmations ??= new BowireMcpConfirmationStore();

        return new BowireMcpTools(
            registry,
            mockHandles,
            confirmations,
            new Kuestenlogik.Bowire.Recording.BowireRecordingSession(),
            Options.Create(options),
            NullLogger<BowireMcpTools>.Instance);
    }

    [Fact]
    public void AllowlistShow_Returns_JSON_With_Current_Configuration()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
        };
        options.AllowedServerUrls.Add("https://api.example.com");

        var tools = BuildTools(options: options);

        var json = tools.AllowlistShow();
        using var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.GetProperty("allowArbitraryUrls").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("loadFromEnvironments").GetBoolean());
        Assert.Equal("https://api.example.com",
            doc.RootElement.GetProperty("urls")[0].GetString());
    }

    [Fact]
    public void MockList_Empty_Registry_Returns_Zero_Count()
    {
        var tools = BuildTools();

        var json = tools.MockList();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(0, doc.RootElement.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("mocks").ValueKind);
        Assert.Equal(0, doc.RootElement.GetProperty("mocks").GetArrayLength());
    }

    [Fact]
    public async Task MockStop_Unknown_Handle_Returns_Stopped_False()
    {
        var tools = BuildTools();

        var json = await tools.MockStop("not-a-real-handle");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("not-a-real-handle", doc.RootElement.GetProperty("handle").GetString());
        Assert.False(doc.RootElement.GetProperty("stopped").GetBoolean());
    }

    [Fact]
    public async Task MockStart_No_Sources_Returns_Validation_Error()
    {
        var tools = BuildTools();

        var result = await tools.MockStart(
            recording: null, schema: null, grpcSchema: null, graphqlSchema: null,
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("provide exactly one of", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MockStart_Multiple_Sources_Returns_Mutually_Exclusive_Error()
    {
        var tools = BuildTools();

        var result = await tools.MockStart(
            recording: "rec.json", schema: "api.yaml",
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("mutually exclusive", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_Url_Not_On_Allowlist_Is_Denied()
    {
        var tools = BuildTools(); // empty allowlist, AllowArbitraryUrls=false

        var result = await tools.Discover(
            "https://malicious.example.com",
            protocol: null,
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("not on the allowlist", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_With_AllowArbitraryUrls_And_No_Plugins_Reports_No_Match()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
        };
        var tools = BuildTools(options: options);

        var result = await tools.Discover(
            "http://localhost:5000",
            protocol: "nope",
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("No matching protocol plugin", result, StringComparison.Ordinal);
        Assert.Contains("nope", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_With_Stub_Plugin_Returns_Service_List()
    {
        var registry = new BowireProtocolRegistry();
        var stub = new StubProtocol("stub", "Stub");
        registry.Register(stub);

        var options = new BowireMcpOptions { LoadAllowlistFromEnvironments = false };
        options.AllowedServerUrls.Add("http://localhost:5000");

        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Discover(
            "http://localhost:5000",
            protocol: "stub",
            ct: TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal("http://localhost:5000",
            doc.RootElement.GetProperty("url").GetString());
        var services = doc.RootElement.GetProperty("services");
        Assert.Equal(1, services.GetArrayLength());
        Assert.Equal("stub", services[0].GetProperty("protocol").GetString());
        Assert.Equal("StubService", services[0].GetProperty("service").GetString());
    }

    [Fact]
    public async Task Discover_Allowlist_PathPrefix_Match_Is_Allowed()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new StubProtocol("stub", "Stub"));

        var options = new BowireMcpOptions { LoadAllowlistFromEnvironments = false };
        options.AllowedServerUrls.Add("https://api.example.com/v1");

        var tools = BuildTools(registry: registry, options: options);

        // "https://api.example.com/v1/users" starts with the allowlisted base
        var result = await tools.Discover(
            "https://api.example.com/v1/users",
            ct: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("not on the allowlist", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://api.example.com", "https://api.example.com.evil.io/")]
    [InlineData("https://api.example.com", "https://api.example.com@evil.io/")]
    [InlineData("http://localhost:5000", "http://localhost:50001")]
    [InlineData("https://api.example.com/v1", "https://api.example.com/v10/users")]
    public async Task Discover_Allowlist_Prefix_Does_Not_Cover_A_Different_Host_Or_Port(
        string allowed, string url)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new StubProtocol("stub", "Stub"));
        var options = new BowireMcpOptions { LoadAllowlistFromEnvironments = false };
        options.AllowedServerUrls.Add(allowed);
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Discover(url, ct: TestContext.Current.CancellationToken);

        Assert.Contains("not on the allowlist", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://api.example.com", "https://api.example.com/users")]
    [InlineData("https://api.example.com", "https://api.example.com?x=1")]
    [InlineData("https://api.example.com/", "https://api.example.com/users")]
    [InlineData("http://localhost:5000", "http://localhost:5000/")]
    public async Task Discover_Allowlist_Prefix_Covers_Paths_Below_The_Entry(
        string allowed, string url)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new StubProtocol("stub", "Stub"));
        var options = new BowireMcpOptions { LoadAllowlistFromEnvironments = false };
        options.AllowedServerUrls.Add(allowed);
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Discover(url, ct: TestContext.Current.CancellationToken);

        Assert.DoesNotContain("not on the allowlist", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfirmationToken_Issued_For_Another_Tool_Is_Refused()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            RequireConfirmationForMutations = true,
        };
        var tools = BuildTools(options: options);

        using var pending = JsonDocument.Parse(await tools.RecordStart(workspaceId: "ws", name: "n", ct: TestContext.Current.CancellationToken));
        var token = pending.RootElement.GetProperty("confirmationToken").GetString();

        using var doc = JsonDocument.Parse(tools.RecordReplay(
            workspaceId: "ws", recordingId: "rec-1", confirmationToken: token));

        Assert.False(doc.RootElement.TryGetProperty("replaying", out _));
        Assert.True(doc.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public void ConfirmationToken_Issued_For_Another_Plan_Is_Refused()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            RequireConfirmationForMutations = true,
        };
        var tools = BuildTools(options: options);

        using var pending = JsonDocument.Parse(tools.RecordReplay(workspaceId: "ws", recordingId: "rec-a"));
        var token = pending.RootElement.GetProperty("confirmationToken").GetString();

        using var doc = JsonDocument.Parse(tools.RecordReplay(
            workspaceId: "ws", recordingId: "rec-b", confirmationToken: token));

        Assert.False(doc.RootElement.TryGetProperty("replaying", out _));
        Assert.True(doc.RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public void ConfirmationToken_Redeemed_For_Its_Own_Call_Executes()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            RequireConfirmationForMutations = true,
        };
        var tools = BuildTools(options: options);

        using var pending = JsonDocument.Parse(tools.RecordReplay(workspaceId: "ws", recordingId: "rec-a"));
        var token = pending.RootElement.GetProperty("confirmationToken").GetString();

        using var doc = JsonDocument.Parse(tools.RecordReplay(
            workspaceId: "ws", recordingId: "rec-a", confirmationToken: token));

        Assert.True(doc.RootElement.GetProperty("replaying").GetBoolean());
    }

    [Fact]
    public async Task Invoke_Url_Not_On_Allowlist_Is_Denied()
    {
        var tools = BuildTools();

        var result = await tools.Invoke(
            "https://blocked.example.com",
            "Service",
            "Method",
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("not on the allowlist", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invoke_No_Plugin_Loaded_Reports_No_Match()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
        };
        var tools = BuildTools(options: options);

        var result = await tools.Invoke(
            "http://localhost:5000",
            "Service",
            "Method",
            protocol: "missing",
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("isn't loaded", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invoke_With_Stub_Plugin_Returns_Echoed_Response()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new StubProtocol("stub", "Stub"));

        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
        };
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Invoke(
            "http://localhost:5000",
            "StubService",
            "Echo",
            body: "{\"hello\":\"world\"}",
            ct: TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal("stub", doc.RootElement.GetProperty("protocol").GetString());
        Assert.Equal("StubService", doc.RootElement.GetProperty("service").GetString());
        Assert.Equal("Echo", doc.RootElement.GetProperty("method").GetString());
        Assert.Equal("OK", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Subscribe_Url_Not_On_Allowlist_Is_Denied()
    {
        var tools = BuildTools();

        var result = await tools.Subscribe(
            "https://blocked.example.com",
            "Service",
            "Method",
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("not on the allowlist", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subscribe_No_Plugin_Loaded_Reports_No_Match()
    {
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
        };
        var tools = BuildTools(options: options);

        var result = await tools.Subscribe(
            "http://localhost:5000",
            "Service",
            "Method",
            protocol: "missing",
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("isn't loaded", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subscribe_With_Stub_Plugin_Collects_Frames_Within_Window()
    {
        var registry = new BowireProtocolRegistry();
        var stub = new StubProtocol("stub", "Stub")
        {
            StreamFrames = ["frame-1", "frame-2", "frame-3"],
        };
        registry.Register(stub);

        // The stub's stream ends after its three frames, and that ends the
        // call. The window is only an upper bound: a short one raced the
        // stub on a loaded machine and cut the sample before frame three.
        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
            DefaultSubscribeMs = 1_000,
            MaxSubscribeMs = 600_000,
            MaxSubscribeFrames = 200,
        };
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Subscribe(
            "http://localhost:5000",
            "StubService",
            "Stream",
            durationMs: 600_000,
            ct: TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal(3, doc.RootElement.GetProperty("frameCount").GetInt32());
        Assert.False(doc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.Equal(600_000, doc.RootElement.GetProperty("durationMs").GetInt32());
    }

    [Fact]
    public async Task Subscribe_Truncates_When_Frames_Exceed_Cap()
    {
        var registry = new BowireProtocolRegistry();
        var stub = new StubProtocol("stub", "Stub")
        {
            StreamFrames = ["a", "b", "c", "d", "e"],
        };
        registry.Register(stub);

        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
            DefaultSubscribeMs = 1_000,
            MaxSubscribeMs = 2_000,
            MaxSubscribeFrames = 2,
        };
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Subscribe(
            "http://localhost:5000",
            "StubService",
            "Stream",
            ct: TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal(2, doc.RootElement.GetProperty("frameCount").GetInt32());
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Subscribe_DurationMs_Clamped_To_MaxSubscribeMs()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new StubProtocol("stub", "Stub"));

        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
            MaxSubscribeMs = 250,
        };
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Subscribe(
            "http://localhost:5000",
            "StubService",
            "Stream",
            durationMs: 10_000, // way above cap
            ct: TestContext.Current.CancellationToken);

        using var doc = JsonDocument.Parse(result);
        Assert.Equal(250, doc.RootElement.GetProperty("durationMs").GetInt32());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-5)]
    public async Task Subscribe_Negative_DurationMs_Is_Refused(int durationMs)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(new StubProtocol("stub", "Stub") { StreamFrames = ["a"] });

        var options = new BowireMcpOptions
        {
            LoadAllowlistFromEnvironments = false,
            AllowArbitraryUrls = true,
        };
        var tools = BuildTools(registry: registry, options: options);

        var result = await tools.Subscribe(
            "http://localhost:5000",
            "StubService",
            "Stream",
            durationMs: durationMs,
            ct: TestContext.Current.CancellationToken);

        Assert.Contains("durationMs", result, StringComparison.Ordinal);
        Assert.DoesNotContain("frameCount", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RecordStart_Opens_Session_When_Confirm_True()
    {
        // #285 — record.start now actually starts a session. Two-step
        // confirmation gate is exercised in BowireMcpRecordSessionTests
        // (this suite leaves RequireConfirmationForMutations off).
        var tools = BuildTools();
        var result = await tools.RecordStart(workspaceId: "ws-1", name: "my-recording", confirm: true, ct: TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(result);
        Assert.True(doc.RootElement.GetProperty("started").GetBoolean());
        Assert.Equal("ws-1", doc.RootElement.GetProperty("workspaceId").GetString());
        Assert.Equal("my-recording", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal("capture", doc.RootElement.GetProperty("mode").GetString());
    }

    [Fact]
    public void RecordStop_Without_Active_Session_Returns_No_Active_Session()
    {
        var tools = BuildTools();
        var result = tools.RecordStop(confirm: true);
        using var doc = JsonDocument.Parse(result);
        Assert.False(doc.RootElement.GetProperty("stopped").GetBoolean());
        Assert.Equal("no-active-session", doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public void RecordReplay_Without_RecordingId_Returns_Error()
    {
        var tools = BuildTools();
        var result = tools.RecordReplay(recordingId: null, confirm: true);
        using var doc = JsonDocument.Parse(result);
        Assert.False(doc.RootElement.GetProperty("replaying").GetBoolean());
        Assert.Contains("recordingId is required",
            doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public void EnvList_Returns_Path_Even_When_File_Missing()
    {
        // The static EnvList reads from ~/.bowire/environments.json. We can't
        // assume the user's box has it or doesn't — just verify the response
        // is parseable JSON with the expected shape.
        var result = BowireMcpTools.EnvList();

        using var doc = JsonDocument.Parse(result);
        Assert.True(doc.RootElement.TryGetProperty("path", out _));
        Assert.True(doc.RootElement.TryGetProperty("environments", out _));
    }

    [Fact]
    public void RecordList_Returns_Path_Even_When_File_Missing()
    {
        var result = BowireMcpTools.RecordList();

        using var doc = JsonDocument.Parse(result);
        Assert.True(doc.RootElement.TryGetProperty("path", out _));
        Assert.True(doc.RootElement.TryGetProperty("recordings", out _));
    }

    // -------------------- Test stub --------------------

    /// <summary>
    /// In-memory <see cref="IBowireProtocol"/> for the allowlist + plugin-
    /// dispatch tests. Returns a single canned service / method on
    /// discovery, echoes a hard-coded "OK" on invoke, and yields a fixed
    /// list of stream frames on InvokeStreamAsync.
    /// </summary>
    private sealed class StubProtocol : IBowireProtocol
    {
        public StubProtocol(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public string Id { get; }
        public string Name { get; }
        public string IconSvg => "<svg/>";

        public List<string> StreamFrames { get; init; } = [];

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
        {
            var msg = new BowireMessageInfo("Empty", "stub.Empty", []);
            var method = new BowireMethodInfo(
                Name: "Echo",
                FullName: "stub.StubService/Echo",
                ClientStreaming: false,
                ServerStreaming: false,
                InputType: msg,
                OutputType: msg,
                MethodType: "Unary");
            var svc = new BowireServiceInfo("StubService", "stub", [method]);
            return Task.FromResult(new List<BowireServiceInfo> { svc });
        }

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            return Task.FromResult(new InvokeResult(
                Response: "{\"ok\":true}",
                DurationMs: 1,
                Status: "OK",
                Metadata: new Dictionary<string, string>()));
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var frame in StreamFrames)
            {
                ct.ThrowIfCancellationRequested();
                yield return frame;
                await Task.Yield();
            }
        }

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
