// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1185: the Operate stream over its WebSocket form against a plugin whose
/// channels record what they get. Time is a <see cref="FakeTimeProvider"/>;
/// every wait is for a message or a recorded event.
/// </summary>
public sealed class OperateSocketTests
{
    private sealed class Recorder
    {
        public ConcurrentQueue<string> Log { get; } = new();
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>When set, every send waits for it: a target that is slow to take a message.</summary>
        public TaskCompletionSource? Hold { get; init; }

        /// <summary>Completes when a send has started.</summary>
        public TaskCompletionSource Sending { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the log holds <paramref name="count"/> entries.</summary>
        public Task Reached(int count)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_waiters) _waiters.Add((count, reached));
            Check();
            return reached.Task;
        }

        public void Add(string entry)
        {
            Log.Enqueue(entry);
            Check();
        }

        private readonly List<(int Count, TaskCompletionSource Done)> _waiters = [];

        private void Check()
        {
            lock (_waiters)
            {
                foreach (var waiter in _waiters.Where(w => Log.Count >= w.Count).ToList())
                {
                    waiter.Done.TrySetResult();
                    _waiters.Remove(waiter);
                }
            }
        }

        public List<double> Values() => [.. Log
            .Where(l => l.StartsWith('{'))
            .Select(l => JsonNode.Parse(l)!["Axis"]!["Value"]!.GetValue<double>())];
    }

    private sealed class RecordingPlugin(Recorder recorder) : IBowireProtocol, IBowireReachability
    {
        /// <summary>#1215: what the plugin says about the target; null: it cannot tell.</summary>
        public BowireReachability? Reachability { get; init; }

        public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => Task.FromResult(Reachability ?? BowireReachability.Unknown(services));

        public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => new[] { Reachability ?? BowireReachability.Unknown(services) }.ToAsyncEnumerable();

        public Exception? RefuseOpen { get; init; }
        /// <summary>#1207: what a streaming call reports, written by the test.</summary>
        public Channel<string>? Positions { get; init; }
        public string Id { get; init; } = "fake";
        public string Name => "fake";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        /// <summary>#1208: unary calls, recorded as "method json".</summary>
        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            recorder.Add(method + " " + string.Join(",", jsonMessages));
            return Task.FromResult(new InvokeResult("{}", 0, "OK", []));
        }

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default)
            => Positions is { } positions ? positions.Reader.ReadAllAsync(ct) : throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            if (RefuseOpen is { } refused) throw refused;
            return Task.FromResult<IBowireChannel?>(new RecordingChannel(recorder));
        }
    }

    private sealed class RecordingChannel(Recorder recorder) : IBowireChannel
    {
        private int _sent;
        public string Id => "rec";
        public bool IsClientStreaming => true;
        public bool IsServerStreaming => false;
        public int SentCount => _sent;
        public bool IsClosed { get; private set; }
        public long ElapsedMs => 0;

        public async Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
        {
            recorder.Sending.TrySetResult();
            if (recorder.Hold is { } hold) await hold.Task.ConfigureAwait(false);
            Interlocked.Increment(ref _sent);
            recorder.Add(jsonMessage);
            return true;
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            IsClosed = true;
            recorder.Add("close");
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync()
        {
            recorder.Closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Host(WebApplication app, FakeTimeProvider time) : IAsyncDisposable
    {
        public WebApplication App => app;
        public FakeTimeProvider Time => time;
        public Uri Operate => new UriBuilder(app.Urls.First()) { Scheme = "ws", Path = "/bowire/api/v1/control/operate" }.Uri;
        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private static Task<Host> StartAsync(IBowireProtocol plugin, params IBowireProtocol[] others) => StartAsync(null, plugin, others);

    private static async Task<Host> StartAsync(Kuestenlogik.Bowire.Auth.BowireAuditLog? audit, IBowireProtocol plugin, params IBowireProtocol[] others)
    {
        _ = typeof(BowireControlServiceContribution).Assembly;
        var time = new FakeTimeProvider();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddBowire();
        builder.Services.AddSingleton<TimeProvider>(time);
        if (audit is not null) builder.Services.AddSingleton(audit);
        var app = builder.Build();
        app.MapBowire("/bowire");
        var registry = new BowireProtocolRegistry();
        registry.Register(plugin);
        foreach (var other in others) registry.Register(other);
        app.Services.GetRequiredService<BowireHostRegistry>().Set(registry);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new Host(app, time);
    }

    private const string Open = """
        {"open":{"serverUrl":"http://twin.example","bindings":[{"id":"lift","input":"axis.1","service":"HidJoystick","method":"ReportAxis",
        "template":"{\"Axis\":{\"KeyAxisIndex\":3,\"Value\":0}}","valuePath":"Axis.Value","min":-1,"max":1,"neutral":0,"deadMan":true,
        "targetKeyPath":"Axis.KeyAxisIndex"}]}}
        """;

    private static async Task<ClientWebSocket> Connect(Host host, string? origin = null)
    {
        var socket = new ClientWebSocket();
        if (origin is not null) socket.Options.SetRequestHeader("Origin", origin);
        await socket.ConnectAsync(host.Operate, TestContext.Current.CancellationToken);
        return socket;
    }

    private static Task Send(ClientWebSocket socket, string json)
        => socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);

    /// <summary>The next text frame, or null with the close status when the server closed.</summary>
    private static async Task<(JsonElement? Message, int? Close)> Next(ClientWebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        using var text = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken);
            await text.WriteAsync(buffer.AsMemory(0, result.Count), TestContext.Current.CancellationToken);
        }
        while (!result.EndOfMessage);
        if (result.MessageType == WebSocketMessageType.Close) return (null, (int?)result.CloseStatus);
        return (JsonDocument.Parse(text.ToArray()).RootElement.Clone(), null);
    }

    /// <summary>Reads frames until one has <paramref name="kind"/>.</summary>
    private static async Task<JsonElement> Until(ClientWebSocket socket, string kind)
    {
        while (true)
        {
            var (message, close) = await Next(socket);
            Assert.True(message.HasValue, $"Closed with {close} before '{kind}'.");
            if (message.Value.TryGetProperty(kind, out var value)) return value;
        }
    }

    private static async Task<ClientWebSocket> Flying(Host host, double value = 0.5)
    {
        var socket = await Connect(host);
        await Send(socket, Open);
        await Until(socket, "opened");
        await Send(socket, """{"take":{}}""");
        await Send(socket, $$$"""{"input":{"bindingId":"lift","value":{{{value.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}}}""");
        await Until(socket, "sent");
        return socket;
    }

    // #1215: a target that is not there is not taken.
    [Fact]
    public async Task Operate_Take_AgainstAnUnreachableTarget_IsRefused()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder)
        {
            Reachability = new BowireReachability(BowireReachabilityState.Unreachable, "twin gone", []),
        });
        using var socket = await Connect(host);
        await Send(socket, Open);
        await Until(socket, "opened");
        Assert.Equal("unreachable", (await Until(socket, "reachability")).GetProperty("target").GetString());

        await Send(socket, """{"take":{}}""");

        Assert.Equal("twin gone", (await Until(socket, "takeRefused")).GetProperty("reason").GetString());
        await Send(socket, """{"close":{}}""");
        await Until(socket, "done");
        Assert.DoesNotContain(recorder.Log, l => l.StartsWith('{'));
    }

    [Fact]
    public async Task Operate_Take_AgainstAReachableTarget_SaysTaken()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder)
        {
            Reachability = new BowireReachability(BowireReachabilityState.Reachable, "", []),
        });
        using var socket = await Connect(host);
        await Send(socket, Open);
        await Until(socket, "opened");

        await Send(socket, """{"take":{}}""");
        await Until(socket, "taken");
        await Send(socket, """{"input":{"bindingId":"lift","value":0.5}}""");

        await Until(socket, "sent");
        Assert.Equal([0.5], recorder.Values());
    }

    // #1207: two sticks guidance moves, and a route one waypoint 100 m north of the start.
    private const string OpenGuided = """
        {"open":{"serverUrl":"http://twin.example","bindings":[
        {"id":"forward","input":"left.y","service":"HidJoystick","method":"ReportAxis","template":"{\"Axis\":{\"KeyAxisIndex\":1,\"Value\":0}}",
         "valuePath":"Axis.Value","min":-1,"max":1,"neutral":0,"deadMan":true,"targetKeyPath":"Axis.KeyAxisIndex"},
        {"id":"yaw","input":"right.x","service":"HidJoystick","method":"ReportAxis","template":"{\"Axis\":{\"KeyAxisIndex\":2,\"Value\":0}}",
         "valuePath":"Axis.Value","min":-1,"max":1,"neutral":0,"deadMan":true,"targetKeyPath":"Axis.KeyAxisIndex"}]}}
        """;

    private const string Fly = """
        {"fly":{"element":"map","waypoints":[{"latitude":47.0508983,"longitude":8.31}],
         "guidance":{"forward":{"input":"left.y"},"yaw":{"input":"right.x"},"fullSpeedMps":32,"fullYawDegPerS":90,"speedLimitMps":12,
           "arrivalToleranceM":4,"slowdownM":25,"yawFullAtDeg":45},
         "latitude":{"service":"Frame","method":"Positions","request":"{}","valuePath":"Lat"},
         "longitude":{"service":"Frame","method":"Positions","request":"{}","valuePath":"Lon"}}}
        """;

    [Fact]
    public async Task Operate_Fly_FollowsThePositionStream_AndEndsDoneAtTheLastWaypoint()
    {
        var recorder = new Recorder();
        var positions = Channel.CreateUnbounded<string>();
        await using var host = await StartAsync(new RecordingPlugin(recorder) { Positions = positions });
        using var socket = await Connect(host);
        await Send(socket, OpenGuided);
        await Until(socket, "opened");
        await Send(socket, """{"take":{}}""");

        await Send(socket, Fly);
        Assert.Equal("flying", (await Until(socket, "route")).GetProperty("state").GetString());
        await positions.Writer.WriteAsync("""{"Lat":47.05,"Lon":8.31}""", TestContext.Current.CancellationToken);
        await Until(socket, "sent");
        await positions.Writer.WriteAsync("""{"Lat":47.0508983,"Lon":8.31}""", TestContext.Current.CancellationToken);

        JsonElement route;
        do route = await Until(socket, "route");
        while (route.GetProperty("state").GetString() != "done");
        Assert.Equal(1, route.GetProperty("active").GetInt32());
        Assert.Equal(0, recorder.Values()[^1]);
    }

    // #1208: the route as a mission: stored, performed, its status followed, aborted.
    private const string FlyMission = """
        {"fly":{"element":"map","waypoints":[{"latitude":47.05,"longitude":8.31},{"latitude":47.06,"longitude":8.32}],
         "mission":{"store":{"service":"Mission","method":"Store","template":"{\"Points\":[]}"},"waypointsPath":"Points",
           "waypointTemplate":"{\"Lat\":0,\"Lon\":0}","latitudePath":"Lat","longitudePath":"Lon",
           "perform":{"service":"Mission","method":"Perform","template":"{}"},"abort":{"service":"Mission","method":"Abort","template":"{}"},
           "status":{"service":"Mission","method":"Status","request":"{}","valuePath":"Index"},"statePath":"State","doneStates":["Completed"]}}}
        """;

    [Fact]
    public async Task Operate_FlyAMission_StoresAndPerformsIt_FollowsItsStatus_AndAbortsIt()
    {
        var recorder = new Recorder();
        var status = Channel.CreateUnbounded<string>();
        await using var host = await StartAsync(new RecordingPlugin(recorder) { Positions = status });
        using var socket = await Connect(host);
        await Send(socket, OpenGuided);
        await Until(socket, "opened");
        await Send(socket, """{"take":{}}""");

        await Send(socket, FlyMission);
        await recorder.Reached(2);
        Assert.Equal("""Store {"Points":[{"Lat":47.05,"Lon":8.31},{"Lat":47.06,"Lon":8.32}]}""", recorder.Log.First());
        Assert.StartsWith("Perform", recorder.Log.Last(), StringComparison.Ordinal);
        await status.Writer.WriteAsync("""{"Index":1,"State":"Running"}""", TestContext.Current.CancellationToken);
        JsonElement route;
        do route = await Until(socket, "route");
        while (!route.TryGetProperty("active", out var active) || active.GetInt32() != 1);

        await Send(socket, """{"abort":{}}""");
        do route = await Until(socket, "route");
        while (route.GetProperty("state").GetString() != "stopped");
        Assert.Equal("abort", route.GetProperty("reason").GetString());
        Assert.Contains(recorder.Log, l => l.StartsWith("Abort", StringComparison.Ordinal));
    }

    // #1214: a mission the device flies on its own is aborted over the operation,
    // with control taken: the abort names the element and its mission.
    private const string AbortAutonomous = """
        {"abort":{"element":"map","mission":{"abort":{"service":"Mission","method":"Abort","template":"{\"Id\":7}"},"continuesWithoutOperator":true}}}
        """;

    [Fact]
    public async Task Operate_AbortAnAutonomousMission_InControl_CallsItsAbort_AndReportsItStopped()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Connect(host);
        await Send(socket, OpenGuided);
        await Until(socket, "opened");
        await Send(socket, """{"take":{}}""");

        await Send(socket, AbortAutonomous);

        var route = await Until(socket, "route");
        Assert.Equal(("map", "stopped", "abort"),
            (route.GetProperty("element").GetString(), route.GetProperty("state").GetString(), route.GetProperty("reason").GetString()));
        Assert.Equal("""Abort {"Id":7}""", Assert.Single(recorder.Log));
    }

    [Fact]
    public async Task Operate_AbortAnAutonomousMission_WithoutControl_IsRefused_AndCallsNothing()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Connect(host);
        await Send(socket, OpenGuided);
        await Until(socket, "opened");

        await Send(socket, AbortAutonomous);

        var route = await Until(socket, "route");
        Assert.Equal(("autonomous", "take control first"), (route.GetProperty("state").GetString(), route.GetProperty("reason").GetString()));
        Assert.Empty(recorder.Log);
    }

    [Fact]
    public async Task Operate_OverTheWebSocket_SendsTheFilledTemplate()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));

        using var socket = await Flying(host, 0.5);

        Assert.Equal("""{"Axis":{"KeyAxisIndex":3,"Value":0.5}}""", Assert.Single(recorder.Log));
    }

    [Fact]
    public async Task Operate_WithoutAProtocol_TakesItFromTheAddressScheme()
    {
        // Saved bindings that did not start from a preset name no protocol; "rec://" says which plugin drives.
        // Without it the pipeline would take its default, gRPC, which cannot reach "rec://".
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder) { Id = "rec" },
            new RecordingPlugin(new Recorder()) { Id = "grpc", RefuseOpen = new InvalidOperationException("The default protocol was asked.") });
        using var socket = await Connect(host);

        await Send(socket, Open.Replace("http://twin.example", "rec://twin", StringComparison.Ordinal));
        await Until(socket, "opened");
        await Send(socket, """{"take":{}}""");
        await Send(socket, """{"input":{"bindingId":"lift","value":0.25}}""");
        await Until(socket, "sent");

        Assert.Equal([0.25], recorder.Values());
    }

    [Fact]
    public async Task Operate_WhileTheTargetIsSlow_KeepsReadingThePanel()
    {
        // The dead man watches the panel, not the target: a send that takes long must not leave
        // the panel's next messages (its heartbeats among them) unread.
        var recorder = new Recorder { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Connect(host);
        await Send(socket, Open);
        await Until(socket, "opened");
        await Send(socket, """{"take":{}}""");
        await Send(socket, """{"input":{"bindingId":"lift","value":0.5}}""");
        await recorder.Sending.Task.WaitAsync(TestContext.Current.CancellationToken);

        await Send(socket, """{"input":{"bindingId":"nope","value":1}}""");

        // The first send is still held. The bound only turns a stuck read loop into a failure
        // instead of a hang; the answer comes at once when the loop reads on.
        var rejected = await Until(socket, "rejected").WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("nope", rejected.GetProperty("bindingId").GetString());
        recorder.Hold!.SetResult();
        await Until(socket, "sent");
        Assert.Equal([0.5], recorder.Values());
    }

    [Fact]
    public async Task Operate_ClientDisconnects_SendsNeutralThenClosesThePluginChannel()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        var socket = await Flying(host, 0.5);

        socket.Abort();
        socket.Dispose();
        await recorder.Closed.Task.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal([0.5, 0], recorder.Values());
        Assert.Equal("close", recorder.Log.Last());
    }

    [Fact]
    public async Task Operate_CloseMessage_SendsNeutralAndEndsWithDone()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Flying(host, 0.5);

        await Send(socket, """{"close":{}}""");

        Assert.Equal("close", (await Until(socket, "neutralised")).GetProperty("cause").GetString());
        await Until(socket, "done");
        Assert.Equal([0.5, 0], recorder.Values());
    }

    [Fact]
    public async Task Operate_NoHeartbeat_SendsNeutral()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Flying(host, 0.7);

        host.Time.Advance(TimeSpan.FromMilliseconds(251));

        Assert.Equal("dead_man", (await Until(socket, "neutralised")).GetProperty("cause").GetString());
        Assert.Equal([0.7, 0], recorder.Values());
    }

    [Fact]
    public async Task Operate_ASecondSessionOnTheSameTarget_OpensToWatch_ItsTakeIsRefused_AndTheFirstKeepsDriving()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var first = await Flying(host, 0.5);

        // #1211: opening claims nothing; the take is what another session's control refuses.
        using var second = await Connect(host);
        await Send(second, Open);
        await Until(second, "opened");
        await Send(second, """{"take":{}}""");
        var refused = await Until(second, "takeRefused");

        Assert.Contains("Another session", refused.GetProperty("reason").GetString(), StringComparison.Ordinal);
        await Send(first, """{"input":{"bindingId":"lift","value":0.25}}""");
        await Until(first, "sent");
        Assert.Equal([0.5, 0.25], recorder.Values());
    }

    // #1211: on a single-user install the caller administers it, so a takeover is allowed.
    [Fact]
    public async Task Operate_ATakeover_NeutralisesTheHolder_WhoLandsInWatch_AndTheNewSessionDrives()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var first = await Flying(host, 0.5);
        using var second = await Connect(host);
        await Send(second, Open);
        await Until(second, "opened");

        await Send(second, """{"take":{"takeOver":true}}""");

        var neutralised = await Until(first, "neutralised");
        Assert.Equal("taken_over", neutralised.GetProperty("cause").GetString());
        Assert.False(string.IsNullOrEmpty(neutralised.GetProperty("by").GetString()));
        await Until(second, "taken");
        await Send(second, """{"input":{"bindingId":"lift","value":0.25}}""");
        await Until(second, "sent");
        Assert.Equal([0.5, 0, 0.25], recorder.Values());
    }

    // #1211: where the host keeps an audit log, taking control and its end are recorded, with the cockpit.
    [Fact]
    public async Task Operate_TakeAndClose_GoToTheHostsAuditLog()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bowire-audit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var audit = new Kuestenlogik.Bowire.Auth.BowireAuditLog(dir);
            var recorder = new Recorder();
            await using (var host = await StartAsync(audit, new RecordingPlugin(recorder)))
            {
                using var socket = await Connect(host);
                await Send(socket, Open.Replace("\"bindings\"", "\"cockpit\":\"Drone\",\"bindings\"", StringComparison.Ordinal));
                await Until(socket, "opened");
                await Send(socket, """{"take":{}}""");
                await Until(socket, "taken");
                await Send(socket, """{"close":{}}""");
                await Until(socket, "done");
            }

            var lines = (await File.ReadAllLinesAsync(audit.File, TestContext.Current.CancellationToken)).Select(l => JsonDocument.Parse(l).RootElement).ToList();
            Assert.Equal(["control.take", "control.release"], lines.Select(l => l.GetProperty("action").GetString()));
            Assert.All(lines, l => Assert.Contains("Drone", l.GetProperty("detail").GetString(), StringComparison.Ordinal));
            Assert.Contains("close", lines[1].GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Operate_HostShutdown_SendsNeutralOnEveryDeadManBinding()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Flying(host, 0.6);

        var stopping = host.App.StopAsync(TestContext.Current.CancellationToken);
        // Before the server stops and drops the socket, not as its lost-stream aftermath.
        Assert.Equal("shutdown", (await Until(socket, "neutralised")).GetProperty("cause").GetString());
        await stopping;

        Assert.Equal([0.6, 0], recorder.Values());
    }

    [Fact]
    public async Task Operate_APluginThatRefusesSending_ClosesWithFailedPrecondition()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder)
        {
            RefuseOpen = new BowireInvocationException(BowireInvocationFailure.Refused, "Sending is off for connection 'twin'."),
        });
        using var socket = await Connect(host);

        await Send(socket, Open);
        var (status, _) = await Next(socket);
        var (_, close) = await Next(socket);

        Assert.Equal(4009, close);
        Assert.Contains("Sending is off", status!.Value.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(recorder.Log);
    }

    // #1191 — a message larger than the bound is refused, not buffered.
    // Without the bound the server buffers on and never answers: the timeout
    // turns that into a failure.
    [Fact(Timeout = 60_000)]
    public async Task Operate_AMessageOverTheSizeBound_ClosesWithInvalidArgument()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Connect(host);
        await Send(socket, Open);
        await Until(socket, "opened");

        // Sent in frames of one message, so the server sees it grow past the bound.
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)' ');
        for (var sent = 0; sent <= OperateSocket.MaxMessageBytes; sent += chunk.Length)
        {
            try
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Text, endOfMessage: false, TestContext.Current.CancellationToken);
            }
            catch (WebSocketException)
            {
                break; // the server closed while we were still sending
            }
        }

        string? status = null;
        int? close = null;
        while (close is null)
        {
            var (message, closed) = await Next(socket);
            if (message is { } m && m.TryGetProperty("message", out var text)) status = text.GetString();
            close = closed;
        }

        Assert.Equal(4003, close);
        Assert.Contains($"larger than {OperateSocket.MaxMessageBytes} bytes", status, StringComparison.Ordinal);
        Assert.DoesNotContain(recorder.Log, l => l.StartsWith('{'));
    }

    [Fact]
    public async Task Operate_AMessageJustUnderTheSizeBound_IsRead()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));
        using var socket = await Connect(host);
        await Send(socket, Open);
        await Until(socket, "opened");

        // A close message padded with whitespace to just under the bound.
        const string close = """{"close":{}}""";
        var padded = new string(' ', OperateSocket.MaxMessageBytes - close.Length) + close;
        await Send(socket, padded);

        await Until(socket, "done");
    }

    [Fact]
    public async Task Operate_FromAForeignOrigin_IsRefused()
    {
        var recorder = new Recorder();
        await using var host = await StartAsync(new RecordingPlugin(recorder));

        var ex = await Assert.ThrowsAsync<WebSocketException>(() => Connect(host, "http://evil.example"));

        Assert.Contains("403", ex.Message, StringComparison.Ordinal);
    }
}
