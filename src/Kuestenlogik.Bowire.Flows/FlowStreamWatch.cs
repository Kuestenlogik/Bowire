// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Flows.Expectations;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Flows;

/// <summary>
/// #1050 — a stream a flow step watches: subscribed before the step's call,
/// asked after it whether the expected frames arrived. <c>bowire test</c> and
/// the workbench (through <c>/api/flows/stream-watch</c>) both use it, so a
/// stream expectation reads the same in both.
/// <para>
/// Where the plugin implements <see cref="IBowireStreamSubscriber"/>,
/// <see cref="StartAsync"/> returns once the subscription is in place and a
/// frame the step causes cannot be missed. Otherwise the stream is opened
/// through the invocation pipeline (#1168), which cannot say when it took
/// hold; <see cref="Confirmed"/> is false and a failing result says so.
/// Either way the pipeline's target policy is asked first: a server it
/// refuses is refused with <c>TARGET_NOT_ALLOWED</c> before anything is opened.
/// </para>
/// </summary>
public sealed class FlowStreamWatch : IAsyncDisposable
{
    /// <summary>The wait when a stream expectation names none.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The most frames a failing result lists.</summary>
    private const int ListedFrames = 5;

    private readonly CancellationTokenSource _life = new();
    private readonly Channel<string> _arrivals = Channel.CreateUnbounded<string>();
    private readonly List<string> _received = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private IBowireStreamSubscription? _subscription;
    private Task _pump = Task.CompletedTask;
    private string? _streamError;

    private readonly IBowireProtocol _protocol;
    private readonly BowireInvocationPipeline _pipeline;
    private bool _started;

    /// <summary>A watch on a stream of <paramref name="protocol"/>, on the user's own machine (no target policy); <see cref="StartAsync"/> subscribes.</summary>
    public FlowStreamWatch(IBowireProtocol protocol) : this(protocol, null)
    {
    }

    /// <summary>
    /// #1168 — a watch on a stream of <paramref name="protocol"/> through
    /// <paramref name="pipeline"/>: its target policy, trace stamp and error
    /// shape. Null runs a local pipeline over <paramref name="protocol"/>.
    /// </summary>
    public FlowStreamWatch(IBowireProtocol protocol, BowireInvocationPipeline? pipeline)
    {
        ArgumentNullException.ThrowIfNull(protocol);
        _protocol = protocol;
        _pipeline = pipeline ?? LocalPipeline(protocol);
    }

    private static BowireInvocationPipeline LocalPipeline(IBowireProtocol protocol)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        return BowireInvocationPipeline.ForLocal(registry);
    }

    /// <summary>The stream's protocol id, for messages.</summary>
    public string ProtocolId => _protocol.Id;

    /// <summary>The stream method, for messages.</summary>
    public string Method { get; private set; } = string.Empty;

    /// <summary>Whether the plugin confirmed the subscription before <see cref="StartAsync"/> returned.</summary>
    public bool Confirmed { get; private set; }

    /// <summary>
    /// Subscribe to the stream. Returns once the subscription is in place
    /// where the plugin can say so; a failure to subscribe throws.
    /// </summary>
    public async Task StartAsync(string serverUrl, string service, string method, string? body,
        Dictionary<string, string>? metadata, CancellationToken ct = default)
    {
        if (_started) throw new InvalidOperationException("The watch is already started.");
        _started = true;
        Method = method;
        _pipeline.EnsureAllowed(serverUrl);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _life.Token);
        var messages = string.IsNullOrEmpty(body) ? new List<string>() : [body];
        IAsyncEnumerable<string> frames;
        if (_protocol is IBowireStreamSubscriber subscriber)
        {
            _subscription = await subscriber.SubscribeAsync(serverUrl, service, method, messages, metadata, linked.Token).ConfigureAwait(false);
            Confirmed = true;
            frames = _subscription.ReadFramesAsync(_life.Token);
        }
        else
        {
            var call = new BowireInvocation(serverUrl, _protocol.Id, service, method, messages, metadata);
            frames = Data(_pipeline.StreamAsync(call, null, _life.Token));
        }
        _pump = PumpAsync(frames);
    }

    private static async IAsyncEnumerable<string> Data(IAsyncEnumerable<BowireInvocationFrame> frames)
    {
        await foreach (var frame in frames.ConfigureAwait(false))
            yield return frame.Data;
    }

    private async Task PumpAsync(IAsyncEnumerable<string> frames)
    {
        try
        {
            await foreach (var frame in frames.ConfigureAwait(false))
            {
                await _arrivals.Writer.WriteAsync(frame, _life.Token).ConfigureAwait(false);
            }
        }
        catch (Exception) when (_life.IsCancellationRequested)
        {
            // disposed (the pipeline reports a cancelled stream as its own failure)
        }
        catch (BowireInvocationException ex)
        {
            _streamError = ex.Reason + ": " + ex.Message;
        }
        catch (Exception ex) when (NonFatal(ex))
        {
            _streamError = ex.Message;
        }
        finally
        {
            _arrivals.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Wait until the frames <paramref name="expectation"/> asks for arrived,
    /// the stream ended, or <paramref name="timeout"/> passed, and say which.
    /// The wait ends on the frame that completes the expectation, not on a clock.
    /// </summary>
    public async Task<FlowExpectationResult> AwaitAsync(FlowStreamExpectation expectation, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(expectation);
        var matcher = new Matcher(expectation);
        var started = _clock.Elapsed;

        // Frames that arrived before the wait began count: the subscription
        // was opened before the step for exactly that reason.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var ended = false;
        try
        {
            while (!matcher.Done)
            {
                if (!await _arrivals.Reader.WaitToReadAsync(limit.Token).ConfigureAwait(false))
                {
                    ended = true;
                    break;
                }
                while (!matcher.Done && _arrivals.Reader.TryRead(out var frame))
                {
                    _received.Add(frame);
                    matcher.Offer(frame);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // the time limit
        }

        var waited = (_clock.Elapsed - started).TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        var what = $"stream {ProtocolId} {Method}";
        if (matcher.Done)
        {
            return Result(true, matcher.Describe(), matcher.MatchedJson(),
                $"{what}: {matcher.Progress()} within {waited} s");
        }

        var limitText = timeout.TotalSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        var message = _streamError is not null
            ? $"{what}: the stream failed: {_streamError}; {matcher.Progress()}"
            : ended
                ? $"{what}: the stream ended after {_received.Count} frame(s); {matcher.Progress()}"
                : _received.Count == 0
                    ? $"{what}: nothing arrived within {limitText} s"
                    : $"{what}: {matcher.Progress()} within {limitText} s; {_received.Count} frame(s) arrived";
        if (!Confirmed)
            message += $"; the {ProtocolId} plugin cannot confirm when its subscription took hold, so a frame sent before that is missed";
        var listed = new JsonArray([.. _received.TakeLast(ListedFrames).Select(f => (JsonNode?)JsonValue.Create(f))]);
        return Result(false, matcher.Describe(), listed.ToJsonString(), message);
    }

    private static FlowExpectationResult Result(bool passed, string expected, string? actual, string message) => new()
    {
        Id = "stream",
        Passed = passed,
        Expected = expected,
        Actual = actual,
        Message = message,
        Kind = FlowExpectationKind.Stream,
    };

    /// <summary>The wait a stream expectation asks for, or the configured default.</summary>
    public static TimeSpan TimeoutOf(FlowStreamExpectation expectation, string? configuredMs)
    {
        ArgumentNullException.ThrowIfNull(expectation);
        if (expectation.TimeoutMs is > 0) return TimeSpan.FromMilliseconds(expectation.TimeoutMs.Value);
        return int.TryParse(configuredMs, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) && ms > 0
            ? TimeSpan.FromMilliseconds(ms)
            : DefaultTimeout;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!_life.IsCancellationRequested) await _life.CancelAsync().ConfigureAwait(false);
        if (_subscription is not null)
        {
            try { await _subscription.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (NonFatal(ex)) { /* the subscription is gone either way */ }
        }
        try { await _pump.ConfigureAwait(false); }
        catch (Exception ex) when (NonFatal(ex)) { /* recorded by the pump */ }
        _life.Dispose();
    }

    // A plugin's stream may throw anything; only states no handler recovers
    // from escape (the Tool's PluginBoundary rule).
    private static bool NonFatal(Exception ex) => ex is not OutOfMemoryException and not AccessViolationException;

    /// <summary>
    /// A frame as the conditions read it: its JSON, with a string field that
    /// holds JSON (an MQTT payload, a Kafka value) read as that JSON. A frame
    /// that is not JSON is matched as text.
    /// </summary>
    internal static string Readable(string frame)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(frame); }
        catch (JsonException) { return frame; }
        if (root is JsonObject obj)
        {
            foreach (var (key, value) in obj.ToList())
            {
                if (value is JsonValue v && v.TryGetValue<string>(out var text) && LooksLikeJson(text))
                {
                    try { obj[key] = JsonNode.Parse(text); }
                    catch (JsonException) { /* stays text */ }
                }
            }
        }
        return root?.ToJsonString() ?? frame;
    }

    private static bool LooksLikeJson(string text)
    {
        var t = text.TrimStart();
        return t.StartsWith('{') || t.StartsWith('[');
    }

    // Count mode: frames meeting every condition until there are enough.
    // Sequence mode: frames meeting each entry's conditions, in order.
    private sealed class Matcher(FlowStreamExpectation expectation)
    {
        private readonly List<List<FlowExpectation>> _steps =
            expectation.Sequence is { Count: > 0 } sequence ? sequence : [expectation.Match ?? []];
        private readonly bool _sequence = expectation.Sequence is { Count: > 0 };
        private readonly int _needed = expectation.Sequence is { Count: > 0 } s ? s.Count : Math.Max(1, expectation.Count);
        private readonly List<string> _matched = [];

        public bool Done => _matched.Count >= _needed;

        public void Offer(string frame)
        {
            var conditions = _sequence ? _steps[_matched.Count] : _steps[0];
            var envelope = new FlowRequestEnvelope { Status = "OK", Body = Readable(frame) };
            if (conditions.All(c => FlowExpectationEvaluator.Evaluate(c, envelope).Passed)) _matched.Add(frame);
        }

        public string Progress() => _sequence
            ? $"{_matched.Count} of {_needed} frames in order"
            : $"{_matched.Count} of {_needed} matching frame(s)";

        public string MatchedJson() => new JsonArray([.. _matched.Select(f => (JsonNode?)JsonValue.Create(f))]).ToJsonString();

        public string Describe() => _sequence
            ? "in order: " + string.Join(" → ", _steps.Select(Conditions))
            : $"{_needed} frame(s)" + (_steps[0].Count == 0 ? "" : " where " + Conditions(_steps[0]));

        private static string Conditions(List<FlowExpectation> conditions) =>
            conditions.Count == 0 ? "any frame" : string.Join(" and ", conditions.Select(Condition));

        private static string Condition(FlowExpectation c)
        {
            var target = c.Kind == FlowExpectationKind.BodyText ? "frame" : c.Target ?? "$";
            var op = c.Operator switch
            {
                FlowExpectationOperator.Equals => "=",
                FlowExpectationOperator.NotEquals => "≠",
                FlowExpectationOperator.Contains => "contains",
                FlowExpectationOperator.LessThan => "<",
                FlowExpectationOperator.LessThanOrEquals => "≤",
                FlowExpectationOperator.GreaterThan => ">",
                FlowExpectationOperator.GreaterThanOrEquals => "≥",
                FlowExpectationOperator.Exists => "exists",
                FlowExpectationOperator.NotExists => "does not exist",
                FlowExpectationOperator.Regex => "matches",
                _ => c.Operator.ToString(),
            };
            return c.Operator is FlowExpectationOperator.Exists or FlowExpectationOperator.NotExists
                ? $"{target} {op}"
                : $"{target} {op} {c.Expected}";
        }
    }
}
