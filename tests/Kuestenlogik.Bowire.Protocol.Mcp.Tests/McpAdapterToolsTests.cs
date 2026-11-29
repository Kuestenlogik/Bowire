// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Models;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Kuestenlogik.Bowire.Protocol.Mcp.Tests;

/// <summary>
/// The adapter's tool surface: what <c>tools/list</c> offers for an upstream
/// and what <c>tools/call</c> runs, held against an in-memory plugin.
/// </summary>
public sealed class McpAdapterToolsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static BowireMcpAdapterOptions Upstream => new() { UpstreamServerUrl = "http://upstream.example" };

    [Fact]
    public async Task Unary_And_Server_Streaming_Methods_Are_Listed_As_Tools()
    {
        var (registry, _) = Registry();

        var tools = await BowireMcpAdapterServiceCollectionExtensions.ListAdapterToolsAsync(registry, Upstream, Ct);

        Assert.Equal(["weather_Weather_Get", "weather_Weather_Watch", "weather_Weather_Book"], tools.Select(t => t.Name));
        // Only the sampled one carries the bounds of its sample (#1088).
        Assert.False(tools[0].InputSchema.GetProperty("properties").TryGetProperty("_maxFrames", out _));
        var watch = tools[1].InputSchema.GetProperty("properties");
        Assert.Equal(200, watch.GetProperty("_maxFrames").GetProperty("maximum").GetInt32());
        Assert.Equal(30_000, watch.GetProperty("_durationMs").GetProperty("maximum").GetInt64());
        Assert.True(watch.TryGetProperty("city", out _));
        Assert.Contains("sample", tools[1].Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Nested_Message_Reaches_The_Agent_With_Its_Fields()
    {
        // #1090 — the shape to send, not a bare object: nested fields, the
        // names of an enum, a list of nested messages, and a type that
        // contains itself spelled out once and then left as an object.
        var (registry, _) = Registry();

        var tools = await BowireMcpAdapterServiceCollectionExtensions.ListAdapterToolsAsync(registry, Upstream, Ct);
        var book = tools.Single(t => t.Name == "weather_Weather_Book").InputSchema;

        var ship = book.GetProperty("properties").GetProperty("ship");
        Assert.Equal("object", ship.GetProperty("type").GetString());
        Assert.Equal("The ship to book.", ship.GetProperty("description").GetString());
        var shipFields = ship.GetProperty("properties");
        Assert.Equal("integer", shipFields.GetProperty("shipId").GetProperty("type").GetString());
        Assert.Equal(["shipId"], ship.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["Tanker", "Ferry"], shipFields.GetProperty("kind").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));

        var cargo = book.GetProperty("properties").GetProperty("cargo");
        Assert.Equal("array", cargo.GetProperty("type").GetString());
        Assert.Equal("integer", cargo.GetProperty("items").GetProperty("properties").GetProperty("tons").GetProperty("type").GetString());

        var escort = shipFields.GetProperty("escort");
        Assert.Equal("object", escort.GetProperty("type").GetString());
        Assert.Empty(escort.GetProperty("properties").EnumerateObject());
    }

    [Fact]
    public async Task A_Unary_Tool_Is_Called()
    {
        var (registry, stub) = Registry();

        var result = await BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
            registry, Upstream, "weather_Weather_Get", Args("""{"city":"Kiel"}"""), Ct);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(["Get"], stub.Invoked);
    }

    [Fact]
    public async Task A_Method_The_Client_Streams_Into_Is_Neither_Listed_Nor_Called()
    {
        // One tools/call cannot carry the client's half of a stream (#892):
        // calling it by its would-be name has to be as unknown as any other
        // unlisted tool, not a unary invoke or a sample.
        var (registry, stub) = Registry();

        await Assert.ThrowsAsync<McpException>(() =>
            BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
                registry, Upstream, "weather_Weather_Upload", Args("{}"), Ct));

        Assert.Empty(stub.Invoked);
        Assert.Empty(stub.Streamed);
    }

    [Fact]
    public async Task A_Sample_Stops_At_Max_Frames_And_Sends_The_Rest_As_The_Request()
    {
        var (registry, stub) = Registry();
        stub.Frames = ["""{"n":1}""", """{"n":2}""", """{"n":3}""", "not json"];
        stub.StreamWaitsForCancellation = true;

        var answer = await Sample(registry, """{"city":"Kiel","_maxFrames":2}""");

        Assert.Equal(2, answer.GetProperty("frameCount").GetInt32());
        Assert.True(answer.GetProperty("truncated").GetBoolean());
        Assert.False(answer.GetProperty("streamEnded").GetBoolean());
        // Frames that are JSON come back as JSON.
        Assert.Equal(2, answer.GetProperty("frames")[1].GetProperty("n").GetInt32());
        Assert.Equal(["""{"city":"Kiel"}"""], stub.Streamed);
    }

    [Fact]
    public async Task A_Stream_That_Ends_Ends_The_Sample()
    {
        var (registry, stub) = Registry();
        stub.Frames = ["""{"n":1}""", "plain"];

        var answer = await Sample(registry, "{}");

        Assert.Equal(2, answer.GetProperty("frameCount").GetInt32());
        Assert.Equal("plain", answer.GetProperty("frames")[1].GetString());
        Assert.True(answer.GetProperty("streamEnded").GetBoolean());
        Assert.False(answer.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task A_Quiet_Stream_Is_Sampled_Until_The_Window_Closes()
    {
        // The stub yields one frame and then waits for its token: the call
        // returns exactly when the sample's own window cancels it.
        var (registry, stub) = Registry();
        stub.Frames = ["""{"n":1}"""];
        stub.StreamWaitsForCancellation = true;

        var answer = await Sample(registry, """{"_durationMs":20}""");

        Assert.Equal(1, answer.GetProperty("frameCount").GetInt32());
        Assert.False(answer.GetProperty("streamEnded").GetBoolean());
        Assert.False(answer.GetProperty("truncated").GetBoolean());
        Assert.Equal(20, answer.GetProperty("durationMs").GetInt64());
        Assert.False(Ct.IsCancellationRequested);
    }

    [Fact]
    public async Task Bounds_Above_The_Caps_Are_Clamped()
    {
        var (registry, stub) = Registry();
        stub.Frames = ["1", "2", "3"];
        stub.StreamWaitsForCancellation = true;
        var upstream = Upstream;
        upstream.MaxSampleFrames = 2;
        upstream.MaxSampleWindow = TimeSpan.FromSeconds(1);

        var answer = await Sample(registry, """{"_maxFrames":1000,"_durationMs":3600000}""", upstream);

        Assert.Equal(2, answer.GetProperty("maxFrames").GetInt32());
        Assert.Equal(1000, answer.GetProperty("durationMs").GetInt64());
        Assert.Equal(2, answer.GetProperty("frameCount").GetInt32());
    }

    [Theory]
    [InlineData("""{"_maxFrames":0}""")]
    [InlineData("""{"_durationMs":-1}""")]
    public async Task Bounds_Out_Of_Range_Are_Refused(string arguments)
    {
        var (registry, stub) = Registry();

        var result = await BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
            registry, Upstream, "weather_Weather_Watch", Args(arguments), Ct);

        Assert.True(result.IsError);
        Assert.Empty(stub.Streamed);
    }

    [Fact]
    public async Task The_Bearer_Token_Travels_With_Discovery_And_The_Call()
    {
        var (registry, stub) = Registry();
        var upstream = Upstream;
        upstream.BearerToken = "s3cret";

        await BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
            registry, upstream, "weather_Weather_Get", Args("{}"), Ct);

        Assert.Equal("Bearer s3cret", stub.DiscoveryAuthorization);
        Assert.Equal("Bearer s3cret", stub.InvokeAuthorization);
    }

    [Fact]
    public async Task Without_A_Bearer_Token_No_Authorization_Is_Sent()
    {
        var (registry, stub) = Registry();

        await BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
            registry, Upstream, "weather_Weather_Get", Args("{}"), Ct);

        Assert.Null(stub.DiscoveryAuthorization);
        Assert.Null(stub.InvokeAuthorization);
    }

    [Fact]
    public async Task An_Upstream_Call_That_Outlasts_The_Request_Timeout_Is_Cancelled()
    {
        // The stub's invoke completes only when its token is cancelled, so
        // the call returns exactly when the adapter's own timeout fires.
        var (registry, stub) = Registry();
        stub.InvokeWaitsForCancellation = true;
        var upstream = Upstream;
        upstream.RequestTimeout = TimeSpan.FromMilliseconds(1);

        var result = await BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
            registry, upstream, "weather_Weather_Get", Args("{}"), Ct);

        Assert.True(result.IsError);
        Assert.False(Ct.IsCancellationRequested);
    }

    private static async Task<JsonElement> Sample(
        BowireProtocolRegistry registry, string arguments, BowireMcpAdapterOptions? upstream = null)
    {
        var result = await BowireMcpAdapterServiceCollectionExtensions.CallAdapterToolAsync(
            registry, upstream ?? Upstream, "weather_Weather_Watch", Args(arguments), Ct);
        Assert.NotEqual(true, result.IsError);
        using var doc = JsonDocument.Parse(((TextContentBlock)Assert.Single(result.Content)).Text);
        return doc.RootElement.Clone();
    }

    private static Dictionary<string, JsonElement> Args(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.Ordinal);
    }

    private static (BowireProtocolRegistry Registry, StubUpstream Stub) Registry()
    {
        var stub = new StubUpstream();
        var registry = new BowireProtocolRegistry();
        registry.Register(stub);
        return (registry, stub);
    }

    /// <summary>One service with a unary, a server-streaming and a client-streaming method.</summary>
    private sealed class StubUpstream : IBowireProtocol
    {
        public List<string> Invoked { get; } = [];
        public string? DiscoveryAuthorization { get; private set; }
        public string? InvokeAuthorization { get; private set; }
        public bool InvokeWaitsForCancellation { get; set; }
        public List<string> Streamed { get; } = [];
        public List<string> Frames { get; set; } = [];
        public bool StreamWaitsForCancellation { get; set; }

        public string Id => "stub";
        public string Name => "Stub";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
        {
            var msg = new BowireMessageInfo("Empty", "weather.Empty", []);
            var query = new BowireMessageInfo("Query", "weather.Query",
                [new BowireFieldInfo("city", 1, "string", "optional", IsMap: false, IsRepeated: false, MessageType: null, EnumValues: null)]);
            return Task.FromResult(new List<BowireServiceInfo>
            {
                new("weather.Weather", "weather",
                [
                    new BowireMethodInfo("Get", "weather.Weather/Get", false, false, msg, msg, "Unary"),
                    new BowireMethodInfo("Watch", "weather.Weather/Watch", false, true, query, msg, "ServerStreaming"),
                    new BowireMethodInfo("Upload", "weather.Weather/Upload", true, false, msg, msg, "ClientStreaming"),
                    new BowireMethodInfo("Book", "weather.Weather/Book", false, false, Booking(), msg, "Unary"),
                ]),
            });
        }

        /// <summary>A booking: a ship (with an enum and an escort of its own type) and a list of cargo.</summary>
        private static BowireMessageInfo Booking()
        {
            var shipFields = new List<BowireFieldInfo>
            {
                new("shipId", 1, "int32", "required", IsMap: false, IsRepeated: false, MessageType: null, EnumValues: null),
                new("kind", 2, "enum", "optional", IsMap: false, IsRepeated: false, MessageType: null,
                    EnumValues: [new BowireEnumValue("Tanker", 0), new BowireEnumValue("Ferry", 1)]),
            };
            var ship = new BowireMessageInfo("Ship", "weather.Ship", shipFields);
            // The escort is a ship again: the cycle a producer may leave in.
            shipFields.Add(new BowireFieldInfo("escort", 3, "message", "optional", IsMap: false, IsRepeated: false, MessageType: ship, EnumValues: null));
            var cargo = new BowireMessageInfo("Cargo", "weather.Cargo",
                [new BowireFieldInfo("tons", 1, "int32", "optional", IsMap: false, IsRepeated: false, MessageType: null, EnumValues: null)]);
            return new BowireMessageInfo("Booking", "weather.Booking",
            [
                new BowireFieldInfo("ship", 1, "message", "optional", IsMap: false, IsRepeated: false, MessageType: ship, EnumValues: null)
                {
                    Description = "The ship to book.",
                },
                new BowireFieldInfo("cargo", 2, "message", "repeated", IsMap: false, IsRepeated: true, MessageType: cargo, EnumValues: null),
            ]);
        }

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices,
            IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
        {
            DiscoveryAuthorization = metadata?.GetValueOrDefault("Authorization");
            return DiscoverAsync(serverUrl, showInternalServices, ct);
        }

        public async Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Invoked.Add(method);
            InvokeAuthorization = metadata?.GetValueOrDefault("Authorization");
            if (InvokeWaitsForCancellation)
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return new InvokeResult("{}", 1, "OK", new Dictionary<string, string>());
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Streamed.Add(jsonMessages[0]);
            foreach (var frame in Frames)
            {
                yield return frame;
            }
            if (StreamWaitsForCancellation)
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
