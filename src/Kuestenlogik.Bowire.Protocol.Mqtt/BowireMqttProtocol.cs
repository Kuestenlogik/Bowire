// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Models;
using MQTTnet;
using MQTTnet.Protocol;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Protocol.Mqtt;

/// <summary>
/// Bowire protocol plugin for MQTT 3.1.1 / 5.0 brokers via MQTTnet.
///
/// Discovery model:
///   - Connects to the broker and subscribes to <c>#</c> (all topics) for
///     a short window, collecting active topic prefixes.
///   - Each top-level topic prefix becomes a <see cref="BowireServiceInfo"/>.
///   - Individual sub-topics become methods: <c>Publish</c> (Unary) and
///     <c>Subscribe</c> (ServerStreaming).
///
/// Payload handling:
///   - Payloads are tried as JSON first, then UTF-8 text, then hex-dumped.
///     This makes the plugin usable for both structured IoT data (JSON)
///     and raw binary payloads.
///
/// Auto-discovered by <see cref="BowireProtocolRegistry"/>.
/// </summary>
public sealed class BowireMqttProtocol : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IBowireStreamSubscriber, IBowireFrameSend
{
    /// <summary>The method types the freeform form offers (#995); the workbench has its own form for this protocol.</summary>
    public BowireManualEntryForm DescribeManualEntry() => BowireManualEntryForm.ForMethodTypes("Duplex");

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.None;

    /// <inheritdoc />
    public string? ProxyNote => "MQTT connects to the broker over plain TCP; there is no HTTP proxy in that path.";

    /// <inheritdoc />
    public string? ProxyNoteKey => "plugin.mqtt.proxyNote";

    /// <inheritdoc />
    public string Name => "MQTT";
    /// <inheritdoc />
    public string Description => "Publish / subscribe over MQTT 3.1.1 + 5 brokers.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.mqtt.description";
    /// <inheritdoc />
    public string Id => "mqtt";

    // Official mqtt.org logo (simpleicons).
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 24 24" fill="#660066" width="16" height="16" aria-hidden="true"><path d="M10.657 23.994h-9.45A1.212 1.212 0 0 1 0 22.788v-9.18h.071c5.784 0 10.504 4.65 10.586 10.386Zm7.606 0h-4.045C14.135 16.246 7.795 9.977 0 9.942V6.038h.071c9.983 0 18.121 8.044 18.192 17.956Zm4.53 0h-.97C21.754 12.071 11.995 2.407 0 2.372v-1.16C0 .55.544.006 1.207.006h7.64C15.733 2.49 21.257 7.789 24 14.508v8.291c0 .663-.544 1.195-1.207 1.195ZM16.713.006h6.092A1.19 1.19 0 0 1 24 1.2v5.914c-.91-1.242-2.046-2.65-3.158-3.762C19.588 2.11 18.122.987 16.714.005Z"/></svg>""";

    /// <inheritdoc />
    public IReadOnlyList<BowirePluginSetting> Settings =>
    [
        new("autoInterpretJson", "Auto-interpret JSON",
            "Parse JSON payloads for structured display instead of raw text",
            "bool", true)
        {
            LabelKey = "plugin.mqtt.autoInterpretJson.label",
            DescriptionKey = "plugin.mqtt.autoInterpretJson.desc",
        },
        new("scanDuration", "Topic scan duration",
            "How long to subscribe to # during discovery (seconds)",
            "number", 3)
        {
            LabelKey = "plugin.mqtt.scanDuration.label",
            DescriptionKey = "plugin.mqtt.scanDuration.desc",
        }
    ];

    /// <summary>
    /// Resolved in <see cref="Initialize"/>; null when the host registered
    /// none, which is every call before #640 and still the CLI's case.
    /// </summary>
    private IBowirePluginSettings? _settings;

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
        => _settings = serviceProvider?.GetService(typeof(IBowirePluginSettings)) as IBowirePluginSettings;

    /// <summary>How long to listen for topics, per the workspace's setting.</summary>
    private TimeSpan ScanDuration()
        => _settings?.GetSeconds(Id, "scanDuration", TimeSpan.FromSeconds(3)) ?? TimeSpan.FromSeconds(3);

    /// <inheritdoc />
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            return [];

        var brokerUri = MqttConnectionHelper.ParseBrokerUrl(serverUrl);
        if (brokerUri is null)
            return [];

        try
        {
            // #640 — the scanDuration this plugin has always declared. The
            // parameter was here from the start; nothing ever passed one,
            // because until now there was nowhere to read the value from.
            var topics = await MqttDiscovery.ScanTopicsAsync(
                brokerUri.Value.host, brokerUri.Value.port, brokerUri.Value.useTls, ct, ScanDuration());
            return MqttDiscovery.BuildServices(topics, serverUrl);
        }
        catch
        {
            // Broker unreachable / connection refused — not an error for
            // discovery, just means there's nothing here.
            return [];
        }
    }

    /// <summary>
    /// #664 — discovery names a method by its topic and gives the FullName
    /// the route <c>mqtt/&lt;topic&gt;/publish|subscribe</c>; the invoke
    /// paths read the topic. Both forms are accepted: the route is reduced
    /// to its topic, a topic passes through.
    /// </summary>
    public string ResolveMethodName(string service, string method) => TopicFromMethodName(method);

    /// <summary>The topic a method name or its <c>mqtt/&lt;topic&gt;/…</c> route names.</summary>
    internal static string TopicFromMethodName(string method)
    {
        const string prefix = "mqtt/";
        if (string.IsNullOrEmpty(method) || !method.StartsWith(prefix, StringComparison.Ordinal)) return method;
        var rest = method[prefix.Length..];
        foreach (var op in new[] { "/publish", "/subscribe" })
        {
            if (rest.EndsWith(op, StringComparison.Ordinal) && rest.Length > op.Length)
                return rest[..^op.Length];
        }
        return method;
    }

    /// <inheritdoc />
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        var brokerUri = MqttConnectionHelper.ParseBrokerUrl(serverUrl);
        if (brokerUri is null)
            return new InvokeResult(null, 0, "Error", new()) { };

        // The "method" is the full topic path. The "service" is the
        // topic prefix used for grouping — not needed for invocation.
        var topic = method;
        var payload = jsonMessages.FirstOrDefault() ?? "{}";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        using var client = MqttConnectionHelper.CreateClient();
        await MqttConnectionHelper.ConnectAsync(client, brokerUri.Value.host, brokerUri.Value.port, brokerUri.Value.useTls, ct);

        try
        {
            var qos = MqttQualityOfServiceLevel.AtLeastOnce;
            if (metadata?.TryGetValue("qos", out var qosStr) == true)
                qos = Enum.TryParse<MqttQualityOfServiceLevel>(qosStr, true, out var q) ? q : qos;

            var retain = metadata?.TryGetValue("retain", out var retainStr) == true
                && string.Equals(retainStr, "true", StringComparison.OrdinalIgnoreCase);

            var msg = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(Encoding.UTF8.GetBytes(payload))
                .WithQualityOfServiceLevel(qos)
                .WithRetainFlag(retain)
                .WithTraceContext(metadata)
                .Build();

            await client.PublishAsync(msg, ct);
            sw.Stop();

            return new InvokeResult(
                JsonSerializer.Serialize(new { topic, payload, qos = (int)qos, retain }),
                sw.ElapsedMilliseconds,
                "OK",
                new Dictionary<string, string>
                {
                    ["topic"] = topic,
                    ["qos"] = ((int)qos).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["retain"] = retain ? "true" : "false"
                });
        }
        finally
        {
            await MqttConnectionHelper.DisconnectQuietly(client);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var brokerUri = MqttConnectionHelper.ParseBrokerUrl(serverUrl);
        if (brokerUri is null)
            yield break;

        var topic = method;
        using var client = MqttConnectionHelper.CreateClient();
        await MqttConnectionHelper.ConnectAsync(client, brokerUri.Value.host, brokerUri.Value.port, brokerUri.Value.useTls, ct);

        var channel = System.Threading.Channels.Channel.CreateUnbounded<string>();

        client.ApplicationMessageReceivedAsync += e =>
        {
            channel.Writer.TryWrite(FrameOf(e.ApplicationMessage));
            return Task.CompletedTask;
        };

        await client.SubscribeAsync(
            new MqttTopicFilterBuilder().WithTopic(topic).WithQualityOfServiceLevel(QosOf(metadata)).Build(),
            ct);

        try
        {
            await foreach (var msg in channel.Reader.ReadAllAsync(ct))
            {
                yield return msg;
            }
        }
        finally
        {
            await MqttConnectionHelper.DisconnectQuietly(client);
        }
    }

    /// <summary>
    /// #1050 — subscribe to the topic <paramref name="method"/> and return once
    /// the broker acknowledged the subscription (SUBACK): a message published
    /// after this returns is delivered. Frames have the shape of
    /// <see cref="InvokeStreamAsync"/>'s.
    /// </summary>
    public async Task<IBowireStreamSubscription> SubscribeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
    {
        var brokerUri = MqttConnectionHelper.ParseBrokerUrl(serverUrl)
            ?? throw new ArgumentException($"'{serverUrl}' is not an MQTT broker URL.", nameof(serverUrl));
        IMqttClient? client = null;
        try
        {
            client = MqttConnectionHelper.CreateClient();
            await MqttConnectionHelper.ConnectAsync(client, brokerUri.host, brokerUri.port, brokerUri.useTls, ct);
            var frames = System.Threading.Channels.Channel.CreateUnbounded<string>();
            client.ApplicationMessageReceivedAsync += e =>
            {
                frames.Writer.TryWrite(FrameOf(e.ApplicationMessage));
                return Task.CompletedTask;
            };
            client.DisconnectedAsync += _ =>
            {
                frames.Writer.TryComplete();
                return Task.CompletedTask;
            };
            // SubscribeAsync completes on the broker's SUBACK.
            await client.SubscribeAsync(
                new MqttTopicFilterBuilder().WithTopic(method).WithQualityOfServiceLevel(QosOf(metadata)).Build(),
                ct);
            var subscription = new MqttStreamSubscription(client, frames);
            client = null; // the subscription owns it now
            return subscription;
        }
        finally
        {
            if (client is not null) await MqttConnectionHelper.DisconnectQuietly(client);
            client?.Dispose();
        }
    }

    /// <summary>
    /// #1051 — a received message published again: to the topic it arrived on
    /// (not the subscription's filter), with its payload, QoS and retain flag.
    /// </summary>
    public BowireFrameSend? SendFor(string service, string method, string frameJson)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(frameJson);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("topic", out var topic) || topic.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("payload", out var payload))
        {
            return null;
        }
        var body = payload.ValueKind == JsonValueKind.String ? payload.GetString() ?? "" : payload.GetRawText();
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("qos", out var qos) && qos.TryGetInt32(out var q))
            metadata["qos"] = q.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (root.TryGetProperty("retain", out var retain) && retain.ValueKind is JsonValueKind.True or JsonValueKind.False)
            metadata["retain"] = retain.GetBoolean() ? "true" : "false";
        return new BowireFrameSend(service, topic.GetString()!, body, metadata);
    }

    private static MqttQualityOfServiceLevel QosOf(Dictionary<string, string>? metadata) =>
        metadata?.TryGetValue("qos", out var qosStr) == true
            && Enum.TryParse<MqttQualityOfServiceLevel>(qosStr, true, out var q)
            ? q
            : MqttQualityOfServiceLevel.AtLeastOnce;

    private static readonly JsonSerializerOptions s_frameJson = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    // One received message as a stream frame: topic, QoS, retain flag, the
    // payload as text and its size; with MQTT 5 user properties, those, and
    // (#1052) a traceparent among them as the frame's trace context.
    private static string FrameOf(MqttApplicationMessage message)
    {
        var payloadBytes = SequenceToArray(message.Payload);
        var userProperties = MqttTraceProperties.UserPropertiesOf(message);
        return JsonSerializer.Serialize(new
        {
            topic = message.Topic,
            qos = (int)message.QualityOfServiceLevel,
            retain = message.Retain,
            payload = MqttPayloadHelper.PayloadToDisplayString(payloadBytes),
            bytes = payloadBytes.Length,
            userProperties,
            traceparent = MqttTraceProperties.TraceParentOf(userProperties),
        }, s_frameJson);
    }

    private sealed class MqttStreamSubscription(
        IMqttClient client, System.Threading.Channels.Channel<string> frames) : IBowireStreamSubscription
    {
        public IAsyncEnumerable<string> ReadFramesAsync(CancellationToken ct = default) => frames.Reader.ReadAllAsync(ct);

        public async ValueTask DisposeAsync()
        {
            frames.Writer.TryComplete();
            await MqttConnectionHelper.DisconnectQuietly(client);
            client.Dispose();
        }
    }

    /// <inheritdoc />
    public async Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
    {
        var brokerUri = MqttConnectionHelper.ParseBrokerUrl(serverUrl);
        if (brokerUri is null) return null;

        // By default we publish to AND subscribe on the method's topic so the
        // channel behaves like a raw duplex stream. For the request/response
        // pattern, metadata can point each side at a different topic.
        var publishTopic = metadata?.TryGetValue("publish_topic", out var pt) == true && !string.IsNullOrWhiteSpace(pt)
            ? pt
            : method;
        var subscribeTopic = metadata?.TryGetValue("subscribe_topic", out var st) == true && !string.IsNullOrWhiteSpace(st)
            ? st
            : method;

        var qos = MqttQualityOfServiceLevel.AtLeastOnce;
        if (metadata?.TryGetValue("qos", out var qosStr) == true)
            qos = Enum.TryParse<MqttQualityOfServiceLevel>(qosStr, true, out var q) ? q : qos;

        var retain = metadata?.TryGetValue("retain", out var retainStr) == true
            && string.Equals(retainStr, "true", StringComparison.OrdinalIgnoreCase);

        try
        {
            return await MqttBowireChannel.CreateAsync(
                brokerUri.Value.host,
                brokerUri.Value.port,
                brokerUri.Value.useTls,
                publishTopic,
                subscribeTopic,
                qos,
                retain,
                ct);
        }
        catch
        {
            // Connect / subscribe failed — return null so the UI can fall
            // back to the non-channel publish/subscribe path.
            return null;
        }
    }

    /// <summary>
    /// Convert a <see cref="ReadOnlySequence{T}"/> to a byte array.
    /// MQTTnet v5 uses sequences instead of ArraySegment, and the
    /// generic ToArray extension conflicts with ImmutableArray's.
    /// </summary>
    private static byte[] SequenceToArray(ReadOnlySequence<byte> seq)
    {
        if (seq.IsEmpty) return [];
        var arr = new byte[seq.Length];
        var pos = 0;
        foreach (var segment in seq)
        {
            segment.Span.CopyTo(arr.AsSpan(pos));
            pos += segment.Length;
        }
        return arr;
    }
}
