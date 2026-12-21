// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Mocking;

namespace Kuestenlogik.Bowire.Flows;

/// <summary>#1051 — one send of a playback: where it goes, what it carries, and when after the start.</summary>
public sealed record FlowReplaySend(
    long OffsetMs,
    string Protocol,
    string? ServerUrl,
    string Service,
    string Method,
    string Body,
    IReadOnlyDictionary<string, string>? Metadata);

/// <summary>#1051 — how a playback went: how many sends went out, and why it stopped if it did.</summary>
public sealed record FlowReplayOutcome(int Sent, int Total, int Skipped, string? Error, long DurationMs)
{
    /// <summary>Every send went out.</summary>
    public bool Completed => Error is null && Sent == Total;
}

/// <summary>
/// #1051 — plays a recording back into a system: each recorded call as one
/// send, each recorded stream as one send per frame, through the invocation
/// pipeline (#1168: target policy, trace stamp, one error shape), at the
/// recorded pace or back to back. The first send the
/// target refuses (an Akka host's Tell policy, a broker's ACL) stops the
/// playback, and the outcome says which send and why. <c>bowire test</c> and
/// the workbench both play through here.
/// </summary>
public static class FlowReplay
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// A recording from a file's text: a single recording, or a store from
    /// which <paramref name="select"/> (id or name) picks one. Throws
    /// <see cref="InvalidDataException"/> saying what is wrong.
    /// </summary>
    public static BowireRecording ParseRecording(string json, string? select, string source)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("recordings", out _))
        {
            var store = JsonSerializer.Deserialize<BowireRecordingStore>(json, JsonOptions)
                ?? throw new InvalidDataException($"'{source}' holds no recordings.");
            var names = string.Join(", ", store.Recordings.Select(r => $"'{r.Name}' ({r.Id})"));
            if (select is not null)
            {
                return store.Recordings.FirstOrDefault(r => r.Id == select || r.Name == select)
                    ?? throw new InvalidDataException($"No recording '{select}' in '{source}'. It holds: {names}.");
            }
            return store.Recordings.Count switch
            {
                0 => throw new InvalidDataException($"'{source}' holds no recordings."),
                1 => store.Recordings[0],
                _ => throw new InvalidDataException($"'{source}' holds {store.Recordings.Count} recordings ({names}); name one with select."),
            };
        }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("steps", out _))
        {
            return JsonSerializer.Deserialize<BowireRecording>(json, JsonOptions)
                ?? throw new InvalidDataException($"'{source}' is not a recording.");
        }
        throw new InvalidDataException($"'{source}' is neither a recording (with 'steps') nor a store of them (with 'recordings').");
    }

    /// <summary>
    /// The sends that reproduce <paramref name="recording"/>, in order, each
    /// with its offset from the first. A recorded stream gives one send per
    /// frame where the plugin can map frames back to sends; frames and steps
    /// that cannot be sent again (a channel, a frame the plugin does not map)
    /// are counted in <paramref name="skipped"/>.
    /// </summary>
    public static List<FlowReplaySend> SendsOf(BowireRecording recording, BowireProtocolRegistry registry, FlowReplaySpec spec, out int skipped)
    {
        ArgumentNullException.ThrowIfNull(recording);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(spec);
        skipped = 0;
        var chosen = recording.Steps
            .Where(s => spec.Steps is not { Count: > 0 } || spec.Steps.Contains(s.Id, StringComparer.Ordinal))
            .ToList();
        if (chosen.Count == 0) return [];
        var start = chosen.Min(s => s.CapturedAt);

        var sends = new List<FlowReplaySend>();
        foreach (var step in chosen)
        {
            var stepOffset = Math.Max(0, step.CapturedAt - start);
            var frames = step.ReceivedMessages ?? [];
            var isChannel = step.MethodType.Equals("Duplex", StringComparison.OrdinalIgnoreCase)
                || step.MethodType.Equals("ClientStreaming", StringComparison.OrdinalIgnoreCase)
                || (step.SentMessages is { Count: > 0 });
            if (frames.Count > 0 && !isChannel)
            {
                var mapper = registry.GetById(step.Protocol) as IBowireFrameSend;
                foreach (var frame in frames)
                {
                    if (spec.From is { } from && frame.Index < from) continue;
                    if (spec.To is { } to && frame.Index > to) continue;
                    var send = mapper?.SendFor(step.Service, step.Method, FrameJson(frame));
                    if (send is null)
                    {
                        skipped++;
                        continue;
                    }
                    sends.Add(new FlowReplaySend(stepOffset + Math.Max(0, frame.TimestampMs ?? 0), step.Protocol, step.ServerUrl,
                        send.Service, send.Method, send.Body, send.Metadata));
                }
            }
            else if (!isChannel && !step.MethodType.Equals("ServerStreaming", StringComparison.OrdinalIgnoreCase))
            {
                var body = step.Body ?? step.Messages.FirstOrDefault() ?? "{}";
                sends.Add(new FlowReplaySend(stepOffset, step.Protocol, step.ServerUrl, step.Service, step.Method, body,
                    step.Metadata is null ? null : new Dictionary<string, string>(step.Metadata, StringComparer.Ordinal)));
            }
            else
            {
                skipped++;
            }
        }
        return [.. sends.OrderBy(s => s.OffsetMs)];
    }

    private static string FrameJson(BowireRecordingFrame frame) => frame.Data switch
    {
        null => frame.Body ?? "null",
        JsonElement { ValueKind: JsonValueKind.String } text => text.GetString() ?? "",
        JsonElement element => element.GetRawText(),
        string text => text,
        var other => JsonSerializer.Serialize(other),
    };

    /// <summary>
    /// Send <paramref name="sends"/> in order. With <paramref name="originalPace"/>
    /// each waits until its recorded offset from the start — the pace is the
    /// point of the playback — otherwise they go back to back. <paramref name="resolve"/>
    /// substitutes variables in the method, body and server URL;
    /// <paramref name="refuseTarget"/>, when given, names a reason a server
    /// URL may not be dialled. The first send that fails or is refused stops
    /// the playback.
    /// </summary>
    public static Task<FlowReplayOutcome> PlayAsync(
        IReadOnlyList<FlowReplaySend> sends, BowireProtocolRegistry registry, bool originalPace, string? serverUrl,
        Func<string, string>? resolve, Func<string, string?>? refuseTarget, int skipped, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return PlayCoreAsync(sends, BowireInvocationPipeline.ForLocal(registry), originalPace, serverUrl, resolve, refuseTarget, skipped, ct);
    }

    /// <summary>
    /// #1168 — <see cref="PlayAsync(IReadOnlyList{FlowReplaySend}, BowireProtocolRegistry, bool, string?, Func{string, string}?, Func{string, string?}?, int, CancellationToken)"/>
    /// through <paramref name="pipeline"/>: a target its policy refuses stops
    /// the playback before that send, with <c>TARGET_NOT_ALLOWED</c>.
    /// </summary>
    public static Task<FlowReplayOutcome> PlayAsync(
        IReadOnlyList<FlowReplaySend> sends, BowireInvocationPipeline pipeline, bool originalPace, string? serverUrl,
        Func<string, string>? resolve, int skipped, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        return PlayCoreAsync(sends, pipeline, originalPace, serverUrl, resolve, null, skipped, ct);
    }

    private static async Task<FlowReplayOutcome> PlayCoreAsync(
        IReadOnlyList<FlowReplaySend> sends, BowireInvocationPipeline pipeline, bool originalPace, string? serverUrl,
        Func<string, string>? resolve, Func<string, string?>? refuseTarget, int skipped, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sends);
        resolve ??= static s => s;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < sends.Count; i++)
        {
            var send = sends[i];
            var label = $"send {(i + 1).ToString(CultureInfo.InvariantCulture)} of {sends.Count.ToString(CultureInfo.InvariantCulture)} ({send.Protocol} {resolve(send.Method)})";
            if (originalPace)
            {
                // Task.Delay ends on the timer's clock, which (on Linux) can fall a
                // fraction of a millisecond short of the Stopwatch's: wait until the
                // Stopwatch itself has reached the offset, so no send leaves early.
                var at = TimeSpan.FromMilliseconds(send.OffsetMs);
                while (clock.Elapsed < at)
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, (at - clock.Elapsed).TotalMilliseconds)), ct).ConfigureAwait(false);
            }
            var url = resolve(serverUrl ?? send.ServerUrl ?? string.Empty);
            if (refuseTarget?.Invoke(url) is { } refusal)
                return Stop(i, $"{label}: {refusal}");
            try
            {
                var call = new BowireInvocation(url, send.Protocol, send.Service, resolve(send.Method), [resolve(send.Body)],
                    send.Metadata is null ? null : new Dictionary<string, string>(send.Metadata, StringComparer.Ordinal));
                var result = (await pipeline.InvokeAsync(call, ct).ConfigureAwait(false)).Result;
                if (!string.Equals(result.Status, "OK", StringComparison.OrdinalIgnoreCase))
                {
                    var why = string.IsNullOrWhiteSpace(result.Response) ? result.Status : $"{result.Status}: {result.Response}";
                    return Stop(i, $"{label} was refused: {why}");
                }
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (BowireInvocationException ex) when (ex.IsRefusal)
            {
                // Refused before anything went out: the target, the protocol or the input.
                return Stop(i, $"{label}: {ex.Reason}: {ex.Message}");
            }
            catch (BowireInvocationException ex)
            {
                return Stop(i, $"{label} failed: {ex.Reason}: {ex.Message}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not AccessViolationException)
            {
                return Stop(i, $"{label} failed: {ex.Message}");
            }
        }
        return new FlowReplayOutcome(sends.Count, sends.Count, skipped, null, clock.ElapsedMilliseconds);

        FlowReplayOutcome Stop(int sent, string error) =>
            new(sent, sends.Count, skipped, error + "; the playback stopped there", clock.ElapsedMilliseconds);
    }

    /// <summary>Whether <paramref name="pace"/> asks for the recorded spacing (the default) rather than <c>fast</c>.</summary>
    public static bool IsOriginalPace(string? pace) =>
        !string.Equals(pace, "fast", StringComparison.OrdinalIgnoreCase);
}
