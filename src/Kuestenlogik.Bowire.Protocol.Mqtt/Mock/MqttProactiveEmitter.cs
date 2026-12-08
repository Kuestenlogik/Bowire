// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Mocking;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.Protocol.Mqtt.Mock;

/// <summary>
/// Proactive emitter for Phase 2f: replays the MQTT publishes captured in a
/// <see cref="BowireRecording"/> onto an embedded MQTTnet broker on a
/// schedule. No HTTP trigger needed — the scheduler fires as soon as a
/// subscriber is attached (or after the startup-grace timeout, whichever
/// comes first). Subscribers that connect late miss already-fired
/// publishes (retained messages stick around per MQTT semantics).
/// </summary>
internal sealed class MqttProactiveEmitter : IAsyncDisposable
{
    private readonly MqttServer _broker;
    private readonly BowireRecording _recording;
    private readonly double _speed;
    private readonly bool _loop;
    private readonly TimeSpan? _loopInterval;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource _firstSubscribeSignal =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _schedulerTask;

    /// <param name="broker">The embedded broker the recording is injected into.</param>
    /// <param name="recording">The capture whose MQTT steps are replayed.</param>
    /// <param name="speed">
    /// Frame pacing inside one run: <c>1.0</c> keeps the captured cadence,
    /// <c>0</c> emits every frame immediately.
    /// </param>
    /// <param name="logger">Logger scoped to the mock server.</param>
    /// <param name="loop">Replay the recording on repeat while the mock is up.</param>
    /// <param name="loopInterval">
    /// Explicit cycle length for <paramref name="loop"/> mode, or
    /// <c>null</c> to pace cycles by the recording's own duration (#708).
    /// <see cref="TimeSpan.Zero"/> asks for no pacing at all.
    /// </param>
    public MqttProactiveEmitter(
        MqttServer broker,
        BowireRecording recording,
        double speed,
        ILogger logger,
        bool loop = false,
        TimeSpan? loopInterval = null)
    {
        _broker = broker;
        _recording = recording;
        _speed = speed;
        _loop = loop;
        _loopInterval = loopInterval;
        _logger = logger;
    }

    /// <summary>Kick off the schedule on a background task.</summary>
    public void Start()
    {
        // Hook the post-subscribe event so we know when a client's
        // subscription has actually been registered in the broker's
        // routing table. `InterceptingSubscriptionAsync` fires too
        // early — before the subscription lands — so an emit that
        // wins the race against the broker's own bookkeeping produces
        // an MQTT message with no matching routes and the subscriber
        // sees nothing. `ClientSubscribedTopicAsync` fires after the
        // subscription is live, eliminating that window.
        _broker.ClientSubscribedTopicAsync += OnClientSubscribed;
        _schedulerTask = Task.Run(() => RunAsync(_cts.Token));
    }

    private Task OnClientSubscribed(ClientSubscribedTopicEventArgs args)
    {
        _firstSubscribeSignal.TrySetResult();
        return Task.CompletedTask;
    }

    // Maximum startup grace before the scheduler fires without a
    // subscriber. Serves as a backstop when the recording is replayed
    // into a detached broker (nobody's listening, nobody will) so the
    // emitter doesn't hang forever. 2s is generous enough to cover CI
    // load + slow subscriber connects while still feeling instant in
    // interactive use.
    private static readonly TimeSpan s_startupGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// One scheduled broker injection. Publish steps yield one emission
    /// at their capture offset; subscription steps (ServerStreaming with
    /// <c>receivedMessages</c>) yield one emission per captured frame —
    /// the frames ARE the publishes the original broker delivered, so
    /// replaying them is what makes a mock subscriber see the recorded
    /// stream (#511).
    /// </summary>
    private sealed record Emission(
        long OffsetMs,
        string Topic,
        string Payload,
        IDictionary<string, string>? Metadata,
        string StepId,
        byte[]? Binary = null);

    private List<Emission> BuildSchedule()
    {
        var mqttSteps = _recording.Steps
            .Where(s => string.Equals(s.Protocol, "mqtt", StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.CapturedAt)
            .ToList();
        if (mqttSteps.Count == 0) return [];

        var baseCapturedAt = mqttSteps[0].CapturedAt;
        var emissions = new List<Emission>();
        foreach (var step in mqttSteps)
        {
            var stepOffset = step.CapturedAt - baseCapturedAt;
            if (IsMqttPublish(step))
            {
                // Publish steps: step.method is the topic path.
                if (string.IsNullOrEmpty(step.Method))
                {
                    _logger.LogWarning("Skipping MQTT step '{StepId}' — no topic on the 'method' field.", step.Id);
                    continue;
                }
                var payload = step.Body ?? step.Messages.FirstOrDefault() ?? "{}";
                emissions.Add(new Emission(stepOffset, step.Method, payload, step.Metadata, step.Id));
            }
            else if (string.Equals(step.MethodType, "ServerStreaming", StringComparison.OrdinalIgnoreCase)
                && step.ReceivedMessages is { Count: > 0 } frames)
            {
                var topic = SubscriptionTopic(step);
                if (string.IsNullOrEmpty(topic))
                {
                    _logger.LogWarning("Skipping MQTT step '{StepId}' — no topic on 'service' or 'method'.", step.Id);
                    continue;
                }
                foreach (var frame in frames)
                {
                    var payload = FramePayload(frame);
                    if (payload is null) continue;
                    var offset = stepOffset + (frame.TimestampMs ?? 0);
                    if (!TryReadRecordedEnvelope(payload, out var envelope))
                    {
                        emissions.Add(new Emission(offset, topic, payload, step.Metadata, step.Id));
                        continue;
                    }
                    if (envelope.Text is null && envelope.Binary is null)
                    {
                        _logger.LogWarning(
                            "Skipping a frame of MQTT step '{StepId}' — its binary payload was recorded truncated and cannot be replayed.",
                            LogSanitizer.Strip(step.Id));
                        continue;
                    }
                    emissions.Add(new Emission(
                        offset, envelope.Topic, envelope.Text ?? "", step.Metadata, step.Id, envelope.Binary));
                }
            }
        }
        return emissions.OrderBy(e => e.OffsetMs).ToList();
    }

    /// <summary>
    /// The topic a recorded subscription listened on (#858). The workbench
    /// records it as the plugin names it: service = the topic group (the
    /// first segment), method = the topic, or its full name
    /// <c>mqtt/&lt;topic&gt;/subscribe</c> (#664). Hand-written lean
    /// recordings put the topic on service and a label on method instead.
    /// </summary>
    private static string SubscriptionTopic(BowireRecordingStep step)
    {
        var method = BowireMqttProtocol.TopicFromMethodName(step.Method);
        var isLabel = string.IsNullOrEmpty(method)
            || string.Equals(method, "receive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(method, "subscribe", StringComparison.OrdinalIgnoreCase);
        return isLabel && !string.IsNullOrEmpty(step.Service) ? step.Service : method;
    }

    /// <summary>The message a recorded subscription envelope stands for (#888).</summary>
    internal sealed record RecordedMessage(string Topic, string? Text, byte[]? Binary);

    private static readonly HashSet<string> s_envelopeKeys =
        new(StringComparer.Ordinal) { "type", "topic", "payload", "qos", "retain", "bytes" };

    private static readonly JsonWriterOptions s_compactJson = new()
    {
        // The display form escaped non-ASCII (\u00B0); a device sends it raw.
        // This is an MQTT payload, not HTML, so nothing needs the escaping.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Read a frame the workbench recorded from a subscription (#888): the
    /// plugin's own envelope <c>{topic, qos, retain, payload, bytes}</c>
    /// (the channel adds <c>type</c>), whose <c>payload</c> is the display
    /// form — JSON indented, text as is, binary as a hex dump. Recognised
    /// narrowly (string <c>topic</c> and <c>payload</c>, numeric
    /// <c>bytes</c>, no other keys) so a device message of any other shape
    /// is published as recorded. A binary payload whose dump was truncated
    /// yields neither <see cref="RecordedMessage.Text"/> nor
    /// <see cref="RecordedMessage.Binary"/>.
    /// </summary>
    internal static bool TryReadRecordedEnvelope(string frame, out RecordedMessage message)
    {
        message = null!;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(frame); }
        catch (JsonException) { return false; }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            foreach (var property in root.EnumerateObject())
            {
                if (!s_envelopeKeys.Contains(property.Name)) return false;
            }
            if (!root.TryGetProperty("topic", out var topicEl) || topicEl.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(topicEl.GetString())
                || !root.TryGetProperty("payload", out var payloadEl) || payloadEl.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("bytes", out var bytesEl) || !bytesEl.TryGetInt32(out var byteCount))
            {
                return false;
            }

            var topic = topicEl.GetString()!;
            var payload = payloadEl.GetString()!;
            if (TryParseHexDump(payload, byteCount, out var binary))
            {
                message = new RecordedMessage(topic, null, binary);
            }
            else if (CompactJson(payload) is { } json)
            {
                message = new RecordedMessage(topic, json, null);
            }
            else if (Encoding.UTF8.GetByteCount(payload) == byteCount)
            {
                message = new RecordedMessage(topic, payload, null);
            }
            else
            {
                // Neither a complete dump nor text of the recorded size: the
                // plugin cut the dump at 256 bytes.
                message = new RecordedMessage(topic, null, null);
            }
            return true;
        }
    }

    /// <summary>
    /// The bytes behind <c>MqttPayloadHelper</c>'s hex dump
    /// (<c>[binary: N bytes]</c> then space-separated hex), when it holds all
    /// <paramref name="byteCount"/> of them.
    /// </summary>
    private static bool TryParseHexDump(string payload, int byteCount, out byte[] bytes)
    {
        bytes = [];
        var header = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[binary: {byteCount} bytes]");
        if (!payload.StartsWith(header, StringComparison.Ordinal)) return false;
        var tokens = payload[header.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != byteCount) return false;
        var result = new byte[byteCount];
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Length != 2 || !byte.TryParse(tokens[i], System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out result[i]))
            {
                return false;
            }
        }
        bytes = result;
        return true;
    }

    /// <summary>The display form's JSON written compactly, or null when it is not JSON.</summary>
    private static string? CompactJson(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, s_compactJson))
            {
                doc.RootElement.WriteTo(writer);
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FramePayload(BowireRecordingFrame frame) => frame.Data switch
    {
        null => frame.Body,
        string s => s,
        // A recording loaded from disk holds a string frame as a JSON string
        // element; its raw text would publish the quotes and escapes (#888).
        JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
        JsonElement el => el.GetRawText(),
        _ => System.Text.Json.JsonSerializer.Serialize(frame.Data),
    };

    // #708 — the shortest a loop cycle may take. Pacing inside a run and
    // pacing between runs were two different things, and only the first
    // one existed: `--replay-speed 0 --loop` published as fast as the CPU
    // allowed, for ever. Both switches are documented on their own and
    // both are sensible; their product was described nowhere.
    //
    // A cycle now lasts as long as the recording it replays, so "play the
    // frames as fast as you like" still leaves the recording worth N
    // seconds of traffic. An unbounded rate is something to ask for, not
    // something to fall into by combining two other switches.
    //
    // The floor is what makes that true for short recordings. A two-step
    // capture spanning 1 ms would otherwise loop a thousand times a second
    // — at any speed, including the default 1.0, where the same flood has
    // always been possible and simply went unnoticed. One second is the
    // smallest unit in which "N seconds of traffic" means anything, and a
    // looped sub-second recording is a heartbeat, for which one per second
    // is the ordinary rate.
    internal static readonly TimeSpan MinimumCycle = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long one loop cycle should take, in milliseconds: the recording's
    /// own span under the current pacing, never below
    /// <see cref="MinimumCycle"/>.
    /// </summary>
    /// <param name="spanMs">
    /// Offset of the last emission, i.e. the recording's duration.
    /// </param>
    /// <param name="speed">
    /// <c>MockEmitterOptions.ReplaySpeed</c>. At <c>0</c> the frames inside
    /// the run are not paced at all; the cycle still stands for the span the
    /// recording covers.
    /// </param>
    /// <param name="explicitInterval">
    /// <c>MockEmitterOptions.LoopInterval</c>: what the operator asked for,
    /// used as given. It overrides both the recording's span and the floor
    /// — including <see cref="TimeSpan.Zero"/>, which is how an unbounded
    /// rate is requested. A negative value is treated as zero, because a
    /// negative wait is no wait.
    /// </param>
    internal static long CycleLengthMs(long spanMs, double speed, TimeSpan? explicitInterval = null)
    {
        if (explicitInterval is { } asked)
        {
            // No floor here on purpose. The floor exists so nobody falls into
            // an unbounded rate; somebody who names one has not fallen into
            // anything.
            var ms = (long)asked.TotalMilliseconds;
            return ms > 0 ? ms : 0;
        }
        if (spanMs < 0) spanMs = 0;
        // Above 1.0 the run is compressed and the cycle compresses with it,
        // so a faster replay stays faster end to end. At or below 0 there is
        // no factor to divide by and the span stands as captured.
        var paced = speed > 0
            ? (long)Math.Round(spanMs / speed, MidpointRounding.AwayFromZero)
            : spanMs;
        return Math.Max(paced, (long)MinimumCycle.TotalMilliseconds);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var emissions = BuildSchedule();
        if (emissions.Count == 0) return;

        // The recording's own duration: offsets are relative to the first
        // step, so the last one is the span. Read once — the schedule does
        // not change between cycles.
        var cycleLengthMs = CycleLengthMs(emissions[^1].OffsetMs, _speed, _loopInterval);
        if (_loop && cycleLengthMs == 0)
        {
            // Said out loud, once, because the effect is a saturated broker
            // and a log that otherwise looks like a mock behaving normally.
            _logger.LogWarning(
                "mqtt-emit: --loop-interval-ms 0 — republishing this recording "
                + "with no pacing between cycles, as fast as this machine manages, "
                + "until the mock stops.");
        }

        // Wait for the first subscriber OR the backstop timeout. Either
        // way we proceed to emit — but the subscribe-triggered path
        // fires as soon as the subscriber is ready, which means tests
        // (and real clients) don't lose the opening burst on slow hosts.
        try
        {
            await _firstSubscribeSignal.Task.WaitAsync(s_startupGrace, ct);
        }
        catch (TimeoutException) { /* nobody subscribed — fire anyway */ }
        catch (OperationCanceledException) { return; }

        do
        {
            // Reset the wall-clock origin at the start of every loop
            // iteration so the second playthrough paces from its own
            // zero, not from way-after-the-first-run's offsets.
            var scheduleStartTicks = Environment.TickCount64;

            foreach (var emission in emissions)
            {
                ct.ThrowIfCancellationRequested();

                if (_speed > 0)
                {
                    var targetOffsetMs = (long)(emission.OffsetMs / _speed);
                    var elapsed = Environment.TickCount64 - scheduleStartTicks;
                    var waitMs = targetOffsetMs - elapsed;
                    if (waitMs > 0)
                    {
                        try { await Task.Delay(TimeSpan.FromMilliseconds(waitMs), ct); }
                        catch (OperationCanceledException) { return; }
                    }
                }

                await EmitAsync(emission, ct);
            }

            if (!_loop) return;

            // Hold the cycle open for what the recording is worth. With the
            // frames paced (speed > 0) the run has usually taken that long
            // already and this waits for nothing; with speed 0 it is the
            // only thing standing between `--loop` and an unbounded rate.
            var remaining = cycleLengthMs - (Environment.TickCount64 - scheduleStartTicks);
            if (remaining > 0)
            {
                try { await Task.Delay(TimeSpan.FromMilliseconds(remaining), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
        while (!ct.IsCancellationRequested);
    }

    private async Task EmitAsync(Emission emission, CancellationToken ct)
    {
        try
        {
            var topic = emission.Topic;

            // Apply the same dynamic-value substitution to the topic
            // that the payload already gets. Enables recorded topics
            // like "sensors/${uuid}/temp" or "cmd/${now}/ack" without
            // pre-rendering them at capture time. Clients subscribing
            // with MQTT wildcards (+/#) pick the concrete topic up via
            // the broker's native routing; no mock-side match needed.
            topic = Kuestenlogik.Bowire.Mock.Replay.ResponseBodySubstitutor.Substitute(topic);

            // A recorded binary message (#888) goes out byte for byte; the
            // substitution is a text operation.
            var payloadBytes = emission.Binary ?? Encoding.UTF8.GetBytes(
                Kuestenlogik.Bowire.Mock.Replay.ResponseBodySubstitutor.Substitute(emission.Payload));

            var qos = MqttQualityOfServiceLevel.AtLeastOnce;
            var retain = false;
            if (emission.Metadata is not null)
            {
                // Enum.TryParse also accepts the numeric forms "0"/"1"/"2" (the
                // underlying value), so a single parse covers both the named and
                // integer QoS spellings; IsDefined rejects out-of-range numbers.
                if (emission.Metadata.TryGetValue("qos", out var qosStr)
                    && Enum.TryParse<MqttQualityOfServiceLevel>(qosStr, ignoreCase: true, out var q)
                    && Enum.IsDefined(q))
                {
                    qos = q;
                }

                if (emission.Metadata.TryGetValue("retain", out var retainStr))
                    retain = string.Equals(retainStr, "true", StringComparison.OrdinalIgnoreCase);
            }

            var message = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payloadBytes)
                .WithQualityOfServiceLevel(qos)
                .WithRetainFlag(retain)
                .Build();

            var injected = new InjectedMqttApplicationMessage(message);
            await _broker.InjectApplicationMessage(injected, ct);

            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation(
                    "mqtt-emit(step={StepId}, topic={Topic}, qos={Qos}, retain={Retain}, bytes={Bytes})",
                    LogSanitizer.Strip(emission.StepId), LogSanitizer.Strip(topic), (int)qos, retain, payloadBytes.Length);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to inject MQTT message for step '{StepId}'; scheduler continues.", LogSanitizer.Strip(emission.StepId));
        }
    }

    private static bool IsMqttPublish(BowireRecordingStep step) =>
        string.Equals(step.Protocol, "mqtt", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(step.MethodType, "Unary", StringComparison.OrdinalIgnoreCase);

    private int _disposeSignaled;

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        // Atomic guard: concurrent DisposeAsync calls must not both pass and
        // double-cancel / double-dispose _cts.
        if (Interlocked.Exchange(ref _disposeSignaled, 1) == 1) return;

        // Detach the broker-event handler before tearing down so a
        // subscription happening during shutdown doesn't poke a
        // cancelled TCS.
        _broker.ClientSubscribedTopicAsync -= OnClientSubscribed;
        _firstSubscribeSignal.TrySetCanceled();

        await _cts.CancelAsync();
        if (_schedulerTask is not null)
        {
            try { await _schedulerTask; }
            catch (OperationCanceledException) { /* expected */ }
            catch (Exception ex) { _logger.LogWarning(ex, "MQTT scheduler exited with an error."); }
        }
        _cts.Dispose();
    }
}
