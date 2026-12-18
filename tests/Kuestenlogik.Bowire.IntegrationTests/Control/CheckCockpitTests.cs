// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1223: CheckCockpit, a dry run of what Take control would find: the bindings,
/// the methods, the target and its services, the feeds and the claims, one row
/// each. Nothing is sent to the target.
/// </summary>
public sealed class CheckCockpitTests
{
    /// <summary>
    /// A target with HidJoystick and Frame. Channels open for every method but
    /// "Missing". Streams: "Positions" sends two messages and ends, "Silent"
    /// sends nothing until it is cancelled.
    /// </summary>
    private sealed class TwinPlugin : IBowireProtocol, IBowireReachability
    {
        public BowireReachability Reachability { get; set; } = new(BowireReachabilityState.Reachable, "",
            [new BowireServiceReachability("HidJoystick", BowireReachabilityState.Reachable, ""),
             new BowireServiceReachability("Frame", BowireReachabilityState.Reachable, "")]);

        public ConcurrentQueue<string> Sent { get; } = new();
        public ConcurrentQueue<string> Channels { get; } = new();
        public TaskCompletionSource Streaming { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string Id => "fake";
        public string Name => "fake";
        public string IconSvg => "<svg/>";

        public Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => Task.FromResult(Reachability);

        public IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            Streaming.TrySetResult();
            if (method == "Silent")
            {
                await Task.Delay(Timeout.Infinite, ct);
                yield break;
            }
            await Task.Yield();
            yield return """{"KeyId":"Drone_2","Altitude":[100]}""";
            yield return """{"KeyId":"Drone_1","Altitude":[42.5]}""";
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            if (method == "Missing")
                throw new InvalidOperationException($"'{service}/{method}' is not on the target.");
            Channels.Enqueue(service + "/" + method);
            return Task.FromResult<IBowireChannel?>(new Channel(this));
        }

        private sealed class Channel(TwinPlugin plugin) : IBowireChannel
        {
            public string Id => "c";
            public bool IsClientStreaming => true;
            public bool IsServerStreaming => false;
            public int SentCount => 0;
            public bool IsClosed { get; private set; }
            public long ElapsedMs => 0;

            public Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default)
            {
                plugin.Sent.Enqueue(jsonMessage);
                return Task.FromResult(true);
            }

            public Task CloseAsync(CancellationToken ct = default)
            {
                IsClosed = true;
                return Task.CompletedTask;
            }

            public async IAsyncEnumerable<string> ReadResponsesAsync([EnumeratorCancellation] CancellationToken ct = default)
            {
                await Task.CompletedTask;
                yield break;
            }

            public ValueTask DisposeAsync()
            {
                IsClosed = true;
                return ValueTask.CompletedTask;
            }
        }
    }

    private readonly TwinPlugin _plugin = new();

    private BowireInvocationPipeline Pipeline()
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(_plugin);
        return new BowireInvocationPipeline(registry, new BowireOptions(), BowireTargetPolicy.Unrestricted,
            new ServiceCollection().BuildServiceProvider());
    }

    private static ControlBinding Axis(string id, string input, int axis, double min = -1, double max = 1, string method = "ReportAxis",
        string valuePath = "Axis.Value") => new()
    {
        Id = id, Input = input, Service = "HidJoystick", Method = method,
        Template = $$$"""{"Axis":{"KeyAxisIndex":{{{axis}}},"Value":0}}""", ValuePath = valuePath,
        Min = min, Max = max, Neutral = 0, DeadMan = true, TargetKeyPath = "Axis.KeyAxisIndex",
    };

    private static ControlFeed Altitude(string id = "alt", string method = "Positions", string match = "", string path = "Altitude[0]") => new()
    {
        Id = id, Element = id + "-gauge", Service = "Frame", Method = method, Request = "{}", ValuePath = path, Match = match,
    };

    private static CheckCockpitRequest Request(IEnumerable<ControlBinding> bindings, IEnumerable<ControlFeed> feeds, int pageSize = 0, string token = "")
    {
        var request = new CheckCockpitRequest { ServerUrl = "fake://twin", PageSize = pageSize, PageToken = token };
        request.Bindings.AddRange(bindings);
        request.Feeds.AddRange(feeds);
        return request;
    }

    private Task<CheckCockpitResponse> Check(CheckCockpitRequest request, OperateSessions? sessions = null,
        ControlOptions? options = null, TimeProvider? time = null)
        => CheckRpc.RunAsync(request, Pipeline(), null, sessions ?? new OperateSessions(), options ?? new ControlOptions(),
            time ?? TimeProvider.System, TestContext.Current.CancellationToken);

    private static ControlCheck Row(CheckCockpitResponse response, string kind, string subject)
        => Assert.Single(response.Checks, c => c.Kind == kind && c.Subject == subject);

    [Fact]
    public async Task Check_AFineCockpit_IsOkOnEveryRow_InTheOrderTheyAreChecked_AndSendsNothing()
    {
        var response = await Check(Request([Axis("lift", "left.y", 3)], [Altitude(match: "KeyId=Drone_1")]));

        Assert.Equal(
            [("target", "fake://twin"), ("binding", "lift"), ("method", "HidJoystick/ReportAxis"),
             ("service", "Frame"), ("service", "HidJoystick"), ("feed", "alt"), ("claims", "claims")],
            response.Checks.Select(c => (c.Kind, c.Subject)));
        Assert.All(response.Checks, c => Assert.Equal("ok", c.State));
        Assert.Contains("42.5", Row(response, "feed", "alt").Reason, StringComparison.Ordinal);
        Assert.Equal(["left"], Row(response, "binding", "lift").Elements);
        Assert.Equal(["alt-gauge"], Row(response, "feed", "alt").Elements);
        Assert.Equal(["HidJoystick/ReportAxis"], _plugin.Channels);
        Assert.Empty(_plugin.Sent);
        Assert.Equal("", response.NextPageToken);
    }

    [Fact]
    public async Task Check_EveryBindingProblemIsReported_NotOnlyTheFirst()
    {
        var response = await Check(Request(
            [Axis("roll", "left.x", 0, min: 1, max: -1), Axis("pitch", "left.y", 1, valuePath: "Axis.Speed"), Axis("roll", "right.x", 2)], []));

        var bindings = response.Checks.Where(c => c.Kind == "binding").ToList();
        Assert.Equal(["problem", "problem", "problem"], bindings.Select(b => b.State));
        Assert.Contains("min", bindings[0].Reason, StringComparison.Ordinal);
        Assert.Contains("Axis.Speed", bindings[1].Reason, StringComparison.Ordinal);
        Assert.Contains("used twice", bindings[2].Reason, StringComparison.Ordinal);
        Assert.Equal(["right"], bindings[2].Elements);
    }

    [Fact]
    public async Task Check_AMethodThatCannotBeOpened_IsAProblem_OnItsElements()
    {
        var response = await Check(Request([Axis("lift", "left.y", 3), Axis("zoom", "zoom", 9, method: "Missing")], []));

        var missing = Row(response, "method", "HidJoystick/Missing");
        Assert.Equal("problem", missing.State);
        Assert.Contains("not on the target", missing.Reason, StringComparison.Ordinal);
        Assert.Equal(["zoom"], missing.Elements);
        Assert.Equal("ok", Row(response, "method", "HidJoystick/ReportAxis").State);
    }

    [Fact]
    public async Task Check_AnUnreachableTarget_SaysWhy_OnTheTargetAndItsServices()
    {
        _plugin.Reachability = new BowireReachability(BowireReachabilityState.Unreachable, "twin not on DDS domain 2",
            [new BowireServiceReachability("HidJoystick", BowireReachabilityState.Unreachable, "")]);

        var response = await Check(Request([Axis("lift", "left.y", 3)], []));

        var target = Row(response, "target", "fake://twin");
        Assert.Equal(("problem", "twin not on DDS domain 2"), (target.State, target.Reason));
        Assert.Equal("problem", Row(response, "service", "HidJoystick").State);
    }

    [Fact]
    public async Task Check_AFeedWhosePathFindsNothing_OrWhoseMatchNeverHolds_IsAProblem()
    {
        var response = await Check(Request([],
            [Altitude("speed", path: "Speed"), Altitude("other", match: "KeyId=Drone_9")]));

        var speed = Row(response, "feed", "speed");
        Assert.Equal("problem", speed.State);
        Assert.Contains("'Speed'", speed.Reason, StringComparison.Ordinal);
        var other = Row(response, "feed", "other");
        Assert.Equal("problem", other.State);
        Assert.Contains("KeyId=Drone_9", other.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_AFeedWithoutAMessageBeforeTheDeadline_IsAProblem()
    {
        var time = new FakeTimeProvider();
        var check = Check(Request([], [Altitude("alt", method: "Silent")]), options: new ControlOptions { CheckFeedTimeoutMs = 3000 }, time: time);
        await _plugin.Streaming.Task.WaitAsync(TestContext.Current.CancellationToken);

        time.Advance(TimeSpan.FromMilliseconds(3000));
        var response = await check;

        var alt = Row(response, "feed", "alt");
        Assert.Equal("problem", alt.State);
        Assert.Contains("3000 ms", alt.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ControlTakePolicy.OnePerTarget, "problem")]
    [InlineData(ControlTakePolicy.Shared, "ok")]
    public async Task Check_AnAxisAnotherSessionHolds_SaysWhatTakeControlWouldAnswer(ControlTakePolicy policy, string state)
    {
        var sessions = new OperateSessions(policy);
        await using var holder = new OperateSession(
            [ControlRpc.FromMessage(Axis("lift", "left.y", 3))], "fake://twin",
            async (service, method, token) => (await Pipeline().OpenChannelAsync(
                new BowireInvocation("fake://twin", "fake", service, method, [], null), token)).Channel,
            new ControlOptions(), TimeProvider.System, _ => { }, sessions);
        await holder.OpenAsync(TestContext.Current.CancellationToken);
        await holder.TakeAsync(() => Task.FromResult(BowireReachability.Unknown([])));

        var response = await Check(Request([Axis("lift", "left.y", 3), Axis("yaw", "left.x", 0)], []), sessions);

        var claims = Row(response, "claims", "claims");
        Assert.Equal(state, claims.State);
        Assert.Contains("HidJoystick ReportAxis 3", claims.Reason, StringComparison.Ordinal);
        Assert.Equal(["left"], claims.Elements);
    }

    [Fact]
    public async Task Check_Pages_ResumeAfterTheToken_WithoutARowTwice_OrOneSkipped()
    {
        var request = () => Request([Axis("lift", "left.y", 3), Axis("yaw", "left.x", 0)], [Altitude()], pageSize: 3);
        var all = (await Check(Request([Axis("lift", "left.y", 3), Axis("yaw", "left.x", 0)], [Altitude()]))).Checks
            .Select(c => (c.Kind, c.Subject)).ToList();

        var seen = new List<(string, string)>();
        var token = "";
        var pages = 0;
        do
        {
            var page = request();
            page.PageToken = token;
            var response = await Check(page);
            Assert.True(response.Checks.Count <= 3);
            seen.AddRange(response.Checks.Select(c => (c.Kind, c.Subject)));
            token = response.NextPageToken;
            pages++;
        }
        while (token.Length > 0);

        Assert.Equal(all, seen);
        Assert.Equal(3, pages);
    }

    [Fact]
    public async Task Check_TheRestForm_AnswersTheRows()
    {
        _ = typeof(BowireControlServiceContribution).Assembly;
        await using var host = await InvokeServiceTests.StartAsync(_plugin);
        using var body = new StringContent(JsonSerializer.Serialize(new
        {
            serverUrl = "fake://twin",
            bindings = new[] { new { id = "lift", input = "left.y", service = "HidJoystick", method = "ReportAxis",
                template = """{"Axis":{"KeyAxisIndex":3,"Value":0}}""", valuePath = "Axis.Value", min = -1, max = 1, neutral = 0, deadMan = true } },
        }), Encoding.UTF8, "application/json");

        using var response = await host.Http.PostAsync(new Uri("/bowire/api/v1/control:check", UriKind.Relative), body,
            TestContext.Current.CancellationToken);

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).RootElement;
        Assert.Contains(json.GetProperty("checks").EnumerateArray(),
            c => c.GetProperty("kind").GetString() == "binding" && c.GetProperty("state").GetString() == "ok");
    }
}
