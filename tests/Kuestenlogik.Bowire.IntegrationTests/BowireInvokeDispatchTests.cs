// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// <c>POST /api/v1/invoke</c> (the transcoded Invoke rpc) and its stream —
/// everything that happens to a request between the
/// workbench and the protocol plugin.
/// </summary>
/// <remarks>
/// <para>
/// The handler does a surprising amount before dispatch: it splits a
/// <c>hint@url</c>, moves query-string API keys off the metadata dictionary and
/// onto the URL, and smuggles a binary body through metadata under reserved
/// keys. Each of those rewrites what the plugin sees, and none of them is
/// visible in the response — a mistake here sends a well-formed request to
/// almost the right place and reports success.
/// </para>
/// <para>
/// So the assertions are on what the plugin was handed, captured by a stub
/// protocol registered as the host's own registry.
/// </para>
/// </remarks>
public sealed class BowireInvokeDispatchTests
{
    private readonly RecordingProtocol _plugin = new();

    // #751 — the hint tests below pin "grpc" and used to be dispatched to
    // _plugin anyway, because "the named protocol, else any" swapped one for
    // the other. With that gone they need the plugin they actually name.
    private readonly RecordingProtocol _grpc = new("grpc");

    /// <summary>A protocol plugin that answers OK and remembers the call.</summary>
    private sealed class RecordingProtocol(string id = "stub") : IBowireProtocol
    {
        public string Id { get; } = id;
        public string Name => "Stub";
        public string IconSvg => "<svg/>";

        public string? ServerUrl { get; private set; }
        public string? Service { get; private set; }
        public string? Method { get; private set; }
        public List<string>? Messages { get; private set; }
        public Dictionary<string, string>? Metadata { get; private set; }
        public Exception? Throws { get; set; }

        /// <summary>Frames the stream yields; empty by default.</summary>
        public List<string> Frames { get; } = [];

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            ServerUrl = serverUrl;
            Service = service;
            Method = method;
            Messages = jsonMessages;
            Metadata = metadata;
            if (Throws is not null) throw Throws;
            return Task.FromResult(new InvokeResult(
                """{"ok":true}""", 12, "OK", new Dictionary<string, string> { ["x-stub"] = "1" }));
        }

#pragma warning disable CS1998 // The frames are in memory; nothing to await.
        public async IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ServerUrl = serverUrl;
            Service = service;
            Method = method;
            Messages = jsonMessages;
            Metadata = metadata;
            if (Throws is not null) throw Throws;
            foreach (var frame in Frames) yield return frame;
        }
#pragma warning restore CS1998

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default) => Task.FromResult<IBowireChannel?>(null);
    }

    private async Task<IHost> BuildHost(bool withPlugin = true, bool withGrpc = false)
    {
        var registry = new BowireProtocolRegistry();
        if (withPlugin) registry.Register(_plugin);
        if (withGrpc) registry.Register(_grpc);

        var host = new HostBuilder()
            .ConfigureWebHost(web =>
            {
                web.UseTestServer()
                   .Configure(app =>
                   {
                       var own = app.ApplicationServices.GetRequiredService<BowireHostRegistry>();
                       own.Set(registry);
                       own.SetOptions(new BowireOptions());
                       app.UseRouting();
                       app.UseEndpoints(e => e.MapGrpcService<InvokeGrpcService>());
                   })
                   .ConfigureServices(s => s.AddRouting().AddBowireInvokeRpc());
            })
            .Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        return host;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Invoke(
        IHost host, string json, string? serverUrlQuery = null)
    {
        // The server URL travels in the body; a body that is no JSON object
        // goes out as it is.
        if (serverUrlQuery is not null && JsonNode.Parse(json) is JsonObject call)
        {
            call["serverUrl"] = serverUrlQuery;
            json = call.ToJsonString();
        }
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await host.GetTestClient().PostAsync(
            new Uri("/api/v1/invoke", UriKind.Relative), content, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(
            await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (resp.StatusCode, doc.RootElement.Clone());
    }

    private const string Minimal = """
        {"protocol":"stub","service":"orders.v1.OrderService","method":"GetOrder","messages":["{}"]}
        """;

    // ---- the normal path ----

    [Fact]
    public async Task A_Call_Reaches_The_Plugin_With_What_The_Workbench_Sent()
    {
        using var host = await BuildHost();

        var (status, body) = await Invoke(host, Minimal, "https://api.example.com");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("https://api.example.com", _plugin.ServerUrl);
        Assert.Equal("orders.v1.OrderService", _plugin.Service);
        Assert.Equal("GetOrder", _plugin.Method);
        Assert.Equal("OK", body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_FullName_Is_Reduced_To_The_Name_Before_The_Plugin_Sees_It()
    {
        // #664 — the contract is the discovery `name`; a caller that reads
        // the other obvious field off the discovery response and sends
        // `fullName` reaches the same method. The seam runs every plugin's
        // ResolveMethodName; the stub inherits the default, which reduces
        // "<service>/<name>" to the name.
        using var host = await BuildHost();

        var (status, _) = await Invoke(host,
            """{"protocol":"stub","service":"orders.v1.OrderService","method":"orders.v1.OrderService/GetOrder","messages":["{}"]}""",
            "https://api.example.com");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("GetOrder", _plugin.Method);
    }

    [Fact]
    public async Task The_Stream_Path_Reduces_A_FullName_The_Same_Way()
    {
        using var host = await BuildHost();
        _plugin.Frames.Add("""{"n":1}""");

        await Stream(host, Call(method: "S/M"));

        Assert.Equal("M", _plugin.Method);
    }

    [Fact]
    public async Task The_Response_Carries_The_Fields_The_Workbench_Renders()
    {
        // Response body, duration and status are three separate panes in the
        // UI; a renamed field empties one of them silently.
        using var host = await BuildHost();

        var (_, body) = await Invoke(host, Minimal, "https://api.example.com");

        Assert.True(body.TryGetProperty("response", out _));
        Assert.True(body.TryGetProperty("durationMs", out _));
        Assert.True(body.TryGetProperty("status", out _));
        Assert.True(body.TryGetProperty("metadata", out _));
    }

    [Fact]
    public async Task A_Call_With_No_Messages_Sends_An_Empty_Object()
    {
        // Every plugin expects at least one message; defaulting to "{}" is
        // what keeps a parameterless method callable from the UI.
        using var host = await BuildHost();

        await Invoke(host,
            """{"protocol":"stub","service":"S","method":"M"}""", "https://api.example.com");

        Assert.Equal(["{}"], _plugin.Messages);
    }

    [Fact]
    public async Task A_Call_That_Names_No_Service_Still_Reaches_The_Plugin()
    {
        // A REST request with an inline URL names only its HTTP method; the
        // URL is the whole address. Collections, flows and ctx.sendRequest
        // send it so.
        using var host = await BuildHost();

        var (status, body) = await Invoke(host,
            """{"protocol":"stub","service":"","method":"GET","messages":[""]}""", "https://api.example.com/v1/orders");

        Assert.True(status == HttpStatusCode.OK, body.ToString());
        Assert.Equal("", _plugin.Service);
        Assert.Equal("GET", _plugin.Method);
    }

    [Fact]
    public async Task A_Stream_That_Names_No_Service_Still_Reaches_The_Plugin()
    {
        using var host = await BuildHost();
        _plugin.Frames.Add("""{"n":1}""");

        var (status, _) = await Stream(host, Call(service: ""));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("M", _plugin.Method);
    }

    // ---- the hint@url form ----

    [Fact]
    public async Task A_Protocol_Hint_Is_Stripped_Off_The_Url_Before_The_Plugin_Sees_It()
    {
        // The plugin gets a URL it can connect to, not the workbench's
        // routing decoration.
        using var host = await BuildHost();

        await Invoke(host, Minimal, "stub@https://api.example.com");

        Assert.Equal("https://api.example.com", _plugin.ServerUrl);
    }

    [Fact]
    public async Task A_Transport_Variant_Hint_Reaches_The_Plugin_As_Metadata()
    {
        // grpcweb@ pins the gRPC plugin and flips it to gRPC-Web. The flip
        // travels as a reserved metadata header, which is the only way the
        // plugin can tell the two apart.
        using var host = await BuildHost(withGrpc: true);

        await Invoke(host,
            """{"protocol":"stub","service":"S","method":"M","messages":["{}"]}""",
            "grpcweb@https://api.example.com");

        // The hint outranks the body's "stub": it pins gRPC, and the call goes
        // there. It used to land on the stub instead — not because anything
        // decided that, but because gRPC was missing and dispatch took what
        // was left (#751).
        Assert.NotNull(_grpc.Metadata);
        Assert.Contains(_grpc.Metadata, kv => kv.Key.Contains("Transport", StringComparison.OrdinalIgnoreCase));
        Assert.Null(_plugin.Metadata);
    }

    // ---- query-string API keys ----

    [Fact]
    public async Task A_Query_Auth_Entry_Moves_Onto_The_Url_And_Off_The_Headers()
    {
        // The apikey helper marks "this goes on the URL" with a magic prefix
        // because metadata is the only channel it has. Leaving the entry in
        // the dictionary would send the key as a header as well — the same
        // secret to the same server twice, in a place nobody expects it.
        using var host = await BuildHost();
        var body = """
            {"protocol":"stub","service":"S","method":"M","messages":["{}"],
             "metadata":{"__bowireQuery__api_key":"s3cret","X-Real-Header":"kept"}}
            """;

        await Invoke(host, body, "https://api.example.com/v1");

        Assert.Contains("api_key=s3cret", _plugin.ServerUrl!, StringComparison.Ordinal);
        Assert.NotNull(_plugin.Metadata);
        Assert.DoesNotContain(_plugin.Metadata, kv => kv.Key.StartsWith("__bowireQuery__", StringComparison.Ordinal));
        Assert.Equal("kept", _plugin.Metadata["X-Real-Header"]);
    }

    // ---- binary bodies (#290) ----

    [Fact]
    public async Task A_Binary_Body_Travels_As_Reserved_Metadata_Keys()
    {
        // Rather than a new parameter on 50-odd InvokeAsync implementations.
        // The REST plugin reads these three; everyone else ignores them.
        using var host = await BuildHost();
        var body = """
            {"protocol":"stub","service":"S","method":"M","messages":["{}"],
             "bodyBinary":"aGVsbG8=","bodyBinaryContentType":"image/png","bodyBinaryName":"logo.png"}
            """;

        var (status, response) = await Invoke(host, body, "https://api.example.com");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(_plugin.Metadata is not null, $"plugin saw no metadata; response was {response}");
        Assert.Equal("aGVsbG8=", _plugin.Metadata!["X-Bowire-Body-Binary"]);
        Assert.Equal("image/png", _plugin.Metadata["X-Bowire-Body-Binary-Content-Type"]);
        Assert.Equal("logo.png", _plugin.Metadata["X-Bowire-Body-Binary-Name"]);
    }

    [Fact]
    public async Task A_Binary_Body_Without_A_Content_Type_Falls_Back_To_Octet_Stream()
    {
        using var host = await BuildHost();
        var body = """
            {"protocol":"stub","service":"S","method":"M","messages":["{}"],"bodyBinary":"aGVsbG8="}
            """;

        var (status, response) = await Invoke(host, body, "https://api.example.com");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(_plugin.Metadata is not null, $"plugin saw no metadata; response was {response}");
        Assert.Equal("application/octet-stream", _plugin.Metadata!["X-Bowire-Body-Binary-Content-Type"]);
        Assert.DoesNotContain("X-Bowire-Body-Binary-Name", _plugin.Metadata.Keys, StringComparer.Ordinal);
    }

    [Fact]
    public async Task No_Binary_Body_Means_No_Reserved_Keys_At_All()
    {
        // The ordinary case has to stay clean: a plugin that sniffs for these
        // keys must not find empty ones.
        using var host = await BuildHost();

        await Invoke(host, Minimal, "https://api.example.com");

        Assert.True(_plugin.Metadata is null
            || !_plugin.Metadata.Keys.Any(k => k.StartsWith("X-Bowire-Body-Binary", StringComparison.Ordinal)));
    }

    // ---- refusals ----

    [Fact]
    public async Task A_Body_That_Is_Not_Json_Is_A_400()
    {
        using var host = await BuildHost();

        using var content = new StringContent("{ not json", Encoding.UTF8, "application/json");
        using var resp = await host.GetTestClient().PostAsync(
            new Uri("/api/v1/invoke", UriKind.Relative), content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Null(_plugin.Service);
    }

    [Fact]
    public async Task An_Empty_Body_Says_Which_Fields_It_Wanted()
    {
        // The message doubles as the endpoint's documentation for anyone
        // driving it by hand.
        using var host = await BuildHost();

        var (status, body) = await Invoke(host, "{}", "https://api.example.com");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("INVALID_INPUT", Reason(body));
        Assert.Contains("a method", body.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_No_Plugin_Loaded_At_All_The_Refusal_Says_What_To_Install()
    {
        // A fresh install with no protocol packages. FAILED_PRECONDITION
        // rather than NOT_FOUND: the request was fine, Bowire just has
        // nothing to dispatch it with.
        using var host = await BuildHost(withPlugin: false);

        var (status, body) = await Invoke(host, Minimal, "https://api.example.com");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("NO_PLUGIN", Reason(body));
        Assert.Contains("Install", body.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Protocol_That_Was_Named_And_Is_Not_Loaded_Is_Refused_Rather_Than_Swapped()
    {
        // #751 — the host has exactly one plugin, and the caller asked for a
        // different one. Until this, "the named protocol, else any" handed the
        // gRPC call to whatever was loaded and reported the answer as gRPC's.
        // One plugin made that predictable; it did not make it right. A caller
        // who named a transport gets that transport or an error.
        using var host = await BuildHost();

        var (status, body) = await Invoke(
            host,
            """{"protocol":"grpc","service":"S","method":"M","messages":["{}"]}""",
            "https://api.example.com");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("NO_PLUGIN", Reason(body));
        // And it names what IS there, because that is the whole remedy.
        Assert.Contains("stub", body.GetProperty("message").GetString()!, StringComparison.Ordinal);
        // The plugin was not called. This is the half that matters: a refusal
        // that still dispatched would pass every assertion above.
        Assert.Null(_plugin.Service);
    }

    [Fact]
    public async Task Naming_Nothing_Still_Reaches_The_One_Plugin_A_Host_Ships()
    {
        // The other reading, and the reason the fallback existed at all: an
        // embedded host that references a single protocol package. The caller
        // named nothing, so there is nothing to contradict.
        using var host = await BuildHost();

        var (status, _) = await Invoke(
            host,
            """{"service":"orders.v1.OrderService","method":"GetOrder","messages":["{}"]}""",
            "https://api.example.com");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("orders.v1.OrderService", _plugin.Service);
    }

    [Fact]
    public async Task Transcoding_Without_The_Rest_Plugin_Names_The_Package_To_Install()
    {
        // 501 rather than 500: the feature is not broken, it is not installed.
        using var host = await BuildHost();
        var body = """
            {"protocol":"stub","service":"S","method":"M","messages":["{}"],
             "transcodedMethod":{"httpMethod":"GET","httpPath":"/v1/orders/{id}"}}
            """;

        var (status, problem) = await Invoke(host, body, "https://api.example.com");

        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Equal("REST_PLUGIN_REQUIRED", Reason(problem));
        Assert.Contains("Kuestenlogik.Bowire.Protocol.Rest",
            problem.GetProperty("message").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Plugin_That_Throws_Becomes_An_Upstream_Error_With_Its_Message()
    {
        // Whatever a third-party plugin throws is an upstream failure, not a
        // Bowire crash — and the operator needs the plugin's own words to
        // tell a wrong URL from a wrong payload.
        using var host = await BuildHost();
        _plugin.Throws = new InvalidOperationException("upstream said no");

        var (status, body) = await Invoke(host, Minimal, "https://api.example.com");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("UPSTREAM_ERROR", Reason(body));
        Assert.Contains("upstream said no",
            body.GetProperty("message").GetString()!, StringComparison.Ordinal);
        Assert.Equal("InvalidOperationException",
            body.GetProperty("details")[0].GetProperty("metadata").GetProperty("exceptionType").GetString());
    }

    // ---- the stream ----
    //
    // Everything the unary path does to a request happens here too — the
    // hint@url split, the query-auth move, the plugin pick — through the
    // same pipeline. The tests hold that it stays the same rule.

    private static string Call(
        string service = "S", string method = "M", string serverUrl = "https://api.example.com",
        Dictionary<string, string>? metadata = null)
    {
        var call = new JsonObject { ["serverUrl"] = serverUrl, ["service"] = service, ["method"] = method };
        if (metadata is not null)
        {
            var map = new JsonObject();
            foreach (var (k, v) in metadata) map[k] = v;
            call["metadata"] = map;
        }
        return call.ToJsonString();
    }

    /// <summary>The stream's status and its JSON lines (trace id, frames, a closing status).</summary>
    private static async Task<(HttpStatusCode Status, List<JsonElement> Lines)> Stream(IHost host, string call)
    {
        using var content = new StringContent(call, Encoding.UTF8, "application/json");
        using var resp = await host.GetTestClient().PostAsync(
            new Uri("/api/v1/invoke:stream", UriKind.Relative), content, TestContext.Current.CancellationToken);
        var raw = await resp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var lines = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => { using var d = JsonDocument.Parse(l); return d.RootElement.Clone(); })
            .ToList();
        return (resp.StatusCode, lines);
    }

    private static List<JsonElement> Frames(List<JsonElement> lines)
        => lines.Where(l => l.TryGetProperty("frame", out _)).Select(l => l.GetProperty("frame")).ToList();

    private static string? Reason(JsonElement status)
        => status.GetProperty("details")[0].GetProperty("reason").GetString();

    [Fact]
    public async Task A_Stream_Without_A_Service_Or_Method_Is_A_400()
    {
        using var host = await BuildHost();

        var (status, lines) = await Stream(host, """{"serverUrl":"https://api.example.com"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("INVALID_INPUT", Reason(lines[^1]));
    }

    [Fact]
    public async Task Every_Frame_Arrives_As_Its_Own_Line_In_Order()
    {
        using var host = await BuildHost();
        _plugin.Frames.AddRange(["""{"n":1}""", """{"n":2}""", """{"n":3}"""]);

        var (_, lines) = await Stream(host, Call());

        var frames = Frames(lines);
        Assert.Equal(["""{"n":1}""", """{"n":2}""", """{"n":3}"""], frames.Select(f => f.GetProperty("data").GetString()));
        // The trace id goes first (#1052).
        Assert.True(lines[0].TryGetProperty("traceId", out _));
        Assert.Equal(2, frames[2].GetProperty("index").GetInt32());
    }

    [Fact]
    public async Task The_Stream_Ends_Without_A_Status_When_It_Completed()
    {
        // The workbench tells a finished stream from a broken one by the
        // missing status line.
        using var host = await BuildHost();
        _plugin.Frames.Add("""{"n":1}""");

        var (status, lines) = await Stream(host, Call());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain(lines, l => l.TryGetProperty("code", out _));
    }

    [Fact]
    public async Task A_Frame_Carries_Its_Offset_From_The_Start_Of_The_Stream()
    {
        // Not a wall-clock timestamp: recordings persist this so replay can
        // pace the frames at the original cadence on a host whose clock has
        // nothing to do with the capture's.
        using var host = await BuildHost();
        _plugin.Frames.Add("""{"n":1}""");

        var (_, lines) = await Stream(host, Call());

        Assert.True(Assert.Single(Frames(lines)).TryGetProperty("timestampMs", out _));
    }

    [Fact]
    public async Task A_Streaming_Hint_Is_Stripped_And_Its_Transport_Bit_Kept()
    {
        using var host = await BuildHost(withGrpc: true);

        await Stream(host, Call(serverUrl: "grpcweb@https://api.example.com"));

        Assert.Equal("https://api.example.com", _grpc.ServerUrl);
        Assert.NotNull(_grpc.Metadata);
        Assert.Contains(_grpc.Metadata, kv => kv.Key.Contains("Transport", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_Query_Auth_Entry_Moves_Onto_The_Url_Here_Too()
    {
        using var host = await BuildHost();

        await Stream(host, Call(metadata: new() { ["__bowireQuery__api_key"] = "s3cret", ["X-Real"] = "kept" }));

        Assert.Contains("api_key=s3cret", _plugin.ServerUrl!, StringComparison.Ordinal);
        Assert.DoesNotContain(_plugin.Metadata!, kv => kv.Key.StartsWith("__bowireQuery__", StringComparison.Ordinal));
    }

    [Fact]
    public async Task With_No_Plugin_The_Stream_Is_Refused_Before_It_Starts()
    {
        using var host = await BuildHost(withPlugin: false);

        var (status, lines) = await Stream(host, Call());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("NO_PLUGIN", Reason(lines[^1]));
        Assert.Contains("No protocol plugin", lines[^1].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Plugin_That_Throws_Reports_It_With_Its_Message()
    {
        using var host = await BuildHost();
        _plugin.Throws = new InvalidOperationException("upstream closed");

        var (_, lines) = await Stream(host, Call());

        Assert.Equal("UPSTREAM_ERROR", Reason(lines[^1]));
        Assert.Contains("upstream closed", lines[^1].GetProperty("message").GetString(), StringComparison.Ordinal);
    }
}
