// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Tests.Endpoints;

/// <summary>
/// <c>POST /api/v1/invoke:stream</c>, the transcoded InvokeStream rpc — the
/// branches the happy path does not reach (#216).
/// </summary>
/// <remarks>
/// <para>
/// The body is line-delimited JSON: the trace id first, one
/// <c>{"frame":…}</c> line per frame, and on a failure after frames a last
/// line with the <c>google.rpc.Status</c>. A failure before any frame is the
/// HTTP status with the Status as the body.
/// </para>
/// <para>
/// Each frame is a contract with two readers — the workbench renders it
/// live, and the recorder writes it to disk for replay. A field dropped here
/// is a recording that cannot be replayed, discovered much later.
/// </para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Test scope — app + client disposed by the caller.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5399:HttpClient created without enabling CheckCertificateRevocationList", Justification = "Loopback-only test traffic.")]
public sealed class BowireInvokeStreamTests
{
    // ---- frames ----

    [Fact]
    public async Task Each_Frame_Carries_What_A_Recording_Needs_To_Replay_It()
    {
        // index to order them, data to render, timestampMs to pace a replay
        // at the cadence they arrived at.
        await using var host = await StartAsync(new StubProtocol(streamFrames: ["""{"n":1}""", """{"n":2}"""]));

        var frames = await ReadFramesAsync(host);

        Assert.Equal(2, frames.Count);
        Assert.Equal(0, Index(frames[0]));
        Assert.Equal(1, Index(frames[1]));
        Assert.Equal("""{"n":1}""", frames[0].GetProperty("data").GetString());
        Assert.True(frames[0].TryGetProperty("timestampMs", out _));
    }

    [Fact]
    public async Task A_Plugin_With_Wire_Bytes_Has_Them_Carried_Too()
    {
        // The gRPC path. responseBinary is what Phase-2d streaming replay
        // re-emits; without it a recorded gRPC stream can be shown but not
        // played back.
        await using var host = await StartAsync(new WireByteProtocol(
            (Json: """{"n":1}""", Binary: new byte[] { 1, 2, 3 })));

        var frame = Assert.Single(await ReadFramesAsync(host));

        Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2, 3 }),
            frame.GetProperty("responseBinary").GetString());
    }

    [Fact]
    public async Task A_Plugin_Without_Wire_Bytes_Leaves_The_Field_Out()
    {
        // No bytes: a replayer that finds a value there will try to send it.
        // The transcoder writes the empty bytes field as "" (the workbench's
        // client reads that as null, as a recording keeps it).
        await using var host = await StartAsync(new StubProtocol(streamFrames: ["""{"n":1}"""]));

        var frame = Assert.Single(await ReadFramesAsync(host));

        Assert.True(!frame.TryGetProperty("responseBinary", out var bin) || bin.GetString()!.Length == 0);
    }

    [Fact]
    public async Task A_Stream_That_Yields_Nothing_Still_Ends()
    {
        // The workbench waits for the end; without it the run never settles
        // and the stop button is the only way out.
        await using var host = await StartAsync(new StubProtocol(streamFrames: []));

        var (status, lines) = await ReadAsync(host);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(Frames(lines));
        Assert.DoesNotContain(lines, l => l.TryGetProperty("code", out _));
    }

    // ---- failure ----

    [Fact]
    public async Task A_Plugin_Failing_Mid_Stream_Ends_With_A_Status_Not_A_Dropped_Connection()
    {
        // Frames already delivered stay delivered, and the reason arrives on
        // the same body. A dropped connection would leave the workbench
        // unable to tell a finished stream from a broken one.
        await using var host = await StartAsync(new StubProtocol(
            streamFrames: ["""{"n":1}"""], throwAfterFrames: 1));

        var (_, lines) = await ReadAsync(host);

        Assert.Single(Frames(lines));
        var last = lines[^1];
        Assert.Equal(14, last.GetProperty("code").GetInt32());
        Assert.Contains("stream boom", last.GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Plugin_Failing_Before_The_First_Frame_Still_Reports_Why()
    {
        await using var host = await StartAsync(new StubProtocol(
            streamFrames: [], throwAfterFrames: 0));

        var (status, lines) = await ReadAsync(host);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Contains("stream boom", lines[^1].GetProperty("message").GetString(), StringComparison.Ordinal);
    }

    // ---- what the request says ----

    [Theory]
    // Not a list.
    [InlineData("""{"service":"S","method":"M","protocol":"stub","messages":"notjson"}""")]
    // Metadata that is not a map.
    [InlineData("""{"service":"S","method":"M","protocol":"stub","metadata":"notjson"}""")]
    public async Task A_Malformed_Request_Is_Refused_Before_The_Plugin(string body)
    {
        var plugin = new StubProtocol(streamFrames: ["""{"n":1}"""]);
        await using var host = await StartAsync(plugin);

        using var response = await host.Http.PostAsync(
            new Uri("/api/v1/invoke:stream", UriKind.Relative),
            new StringContent(body, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(plugin.SeenMessages);
    }

    [Fact]
    public async Task Metadata_Reaches_The_Plugin()
    {
        var plugin = new StubProtocol(streamFrames: ["""{"n":1}"""]);
        await using var host = await StartAsync(plugin);

        await ReadFramesAsync(host, new Dictionary<string, string> { ["x-key"] = "v" });

        Assert.NotNull(plugin.SeenMetadata);
        Assert.Equal("v", plugin.SeenMetadata!["x-key"]);
    }

    // ---- harness ----

    private sealed record Host(WebApplication App, HttpClient Http) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await App.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<Host> StartAsync(IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(
            o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http1));
        builder.Services.AddBowireInvokeRpc();
        var app = builder.Build();
        var host = app.Services.GetRequiredService<BowireHostRegistry>();
        host.Set(registry);
        host.SetOptions(new BowireOptions());
        app.MapGrpcService<InvokeGrpcService>();
        await app.StartAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
        return new Host(app, new HttpClient { BaseAddress = new Uri(app.Urls.First()) });
    }

    /// <summary>The call's status and every JSON line of its body.</summary>
    private static async Task<(HttpStatusCode Status, List<JsonElement> Lines)> ReadAsync(
        Host host, Dictionary<string, string>? metadata = null)
    {
        var call = new Dictionary<string, object>
        {
            ["serverUrl"] = "http://upstream.test",
            ["service"] = "S",
            ["method"] = "M",
            ["protocol"] = "stub",
        };
        // proto JSON takes no null for a map: a call without metadata leaves the field out.
        if (metadata is not null) call["metadata"] = metadata;
        var body = JsonSerializer.Serialize(call);
        using var response = await host.Http.PostAsync(
            new Uri("/api/v1/invoke:stream", UriKind.Relative),
            new StringContent(body, Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);
        var raw = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var lines = new List<JsonElement>();
        foreach (var line in raw.Split('\n'))
        {
            if (line.Trim().Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            lines.Add(doc.RootElement.Clone());
        }
        return (response.StatusCode, lines);
    }

    private static List<JsonElement> Frames(List<JsonElement> lines)
        => lines.Where(l => l.TryGetProperty("frame", out _)).Select(l => l.GetProperty("frame")).ToList();

    /// <summary>The frames of a finished stream.</summary>
    private static async Task<List<JsonElement>> ReadFramesAsync(Host host, Dictionary<string, string>? metadata = null)
        => Frames((await ReadAsync(host, metadata)).Lines);

    // A field at its default may be left out: frame 0 may have no index.
    private static int Index(JsonElement frame)
        => frame.TryGetProperty("index", out var index) ? index.GetInt32() : 0;

    // ---- #712: why a stream stopped ----

    [Fact]
    public async Task An_Error_Frame_Surfaces_Beside_The_Data_Not_Inside_It()
    {
        // The frame is the level the browser already parses. Putting the
        // reason inside `data` is what made an aborted stream look like a
        // message: api.js parsed every frame as payload and then reported
        // the run as OK.
        await using var host = await StartAsync(new StubProtocol(streamFrames: [
            """{"n":1}""",
            BowireStreamErrorEnvelope.Frame(BowireStreamErrorKinds.Refused, "quota exceeded", "429"),
        ]));

        var frames = await ReadFramesAsync(host);

        Assert.Equal(2, frames.Count);
        Assert.False(frames[0].TryGetProperty("error", out _), "a data frame carries no error");

        var error = frames[1].GetProperty("error");
        Assert.Equal("refused", error.GetProperty("kind").GetString());
        Assert.Equal("quota exceeded", error.GetProperty("message").GetString());
        Assert.Equal("429", error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task An_Ordinary_Frame_Envelope_Is_Unchanged()
    {
        // The field is omitted rather than sent as null, so every existing
        // consumer and every recording on disk keeps the exact shape it had.
        await using var host = await StartAsync(new StubProtocol(streamFrames: ["""{"error":"this is payload"}"""]));

        var frames = await ReadFramesAsync(host);

        var frame = Assert.Single(frames);
        // A bare `error` key in the payload is data -- several plugins in
        // this repo emit exactly that -- and must not be mistaken for the
        // stream ending.
        Assert.False(frame.TryGetProperty("error", out _));
        Assert.Equal("""{"error":"this is payload"}""", frame.GetProperty("data").GetString());
    }

    [Fact]
    public async Task A_Wire_Bytes_Plugin_Reports_Its_Error_Through_The_Typed_Slot()
    {
        // gRPC's path. No envelope needed: StreamFrame has somewhere to put
        // it, which is what its private ConnectStreamFrame.ErrorCode was
        // standing in for.
        await using var host = await StartAsync(new WireByteErrorProtocol());

        var frames = await ReadFramesAsync(host);

        var frame = Assert.Single(frames);
        var error = frame.GetProperty("error");
        Assert.Equal("server", error.GetProperty("kind").GetString());
        Assert.Equal("8", error.GetProperty("code").GetString());
    }

    /// <summary>
    /// A wire-bytes plugin whose stream ends with a typed error (#712).
    /// </summary>
    private sealed class WireByteErrorProtocol : IBowireProtocol, IBowireStreamingWithWireBytes
    {
        public string Id => "stub";
        public string Name => "Stub";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => Task.FromResult(new InvokeResult("{}", 0, "OK", new Dictionary<string, string>()));

        public async IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield break;
#pragma warning disable CS0162 // Unreachable — the endpoint prefers the wire-bytes surface.
            await Task.Yield();
#pragma warning restore CS0162
        }

        public async IAsyncEnumerable<StreamFrame> InvokeStreamWithFramesAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return new StreamFrame("""{"status":"RESOURCE_EXHAUSTED"}""", null)
            {
                Error = new StreamError(BowireStreamErrorKinds.Server, "RESOURCE_EXHAUSTED", "8"),
            };
            await Task.Yield();
        }

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    /// <summary>A plugin that streams what it was given, and can stop badly.</summary>
    private sealed class StubProtocol(
        IEnumerable<string>? streamFrames = null,
        int? throwAfterFrames = null) : IBowireProtocol
    {
        public string Id => "stub";
        public string Name => "Stub";
        public string IconSvg => "<svg/>";

        public List<string>? SeenMessages { get; private set; }
        public Dictionary<string, string>? SeenMetadata { get; private set; }

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => Task.FromResult(new InvokeResult("{}", 0, "OK", new Dictionary<string, string>()));

        public async IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            SeenMessages = jsonMessages;
            SeenMetadata = metadata;

            var sent = 0;
            foreach (var frame in streamFrames ?? [])
            {
                if (throwAfterFrames == sent) throw new InvalidOperationException("stream boom");
                yield return frame;
                sent++;
                await Task.Yield();
            }
            if (throwAfterFrames == sent) throw new InvalidOperationException("stream boom");
        }

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    /// <summary>A plugin that also exposes the bytes that came off the wire.</summary>
    private sealed class WireByteProtocol(params (string Json, byte[] Binary)[] frames)
        : IBowireProtocol, IBowireStreamingWithWireBytes
    {
        public string Id => "stub";
        public string Name => "Stub";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => Task.FromResult(new InvokeResult("{}", 0, "OK", new Dictionary<string, string>()));

        public async IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            // Never taken for this plugin — the endpoint prefers the
            // wire-bytes surface. Present because the interface requires it.
            foreach (var frame in frames) { yield return frame.Json; await Task.Yield(); }
        }

        public async IAsyncEnumerable<StreamFrame> InvokeStreamWithFramesAsync(
            string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var frame in frames)
            {
                yield return new StreamFrame(frame.Json, frame.Binary);
                await Task.Yield();
            }
        }

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
