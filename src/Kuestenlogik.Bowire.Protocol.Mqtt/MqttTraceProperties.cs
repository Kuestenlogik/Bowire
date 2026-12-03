// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using MQTTnet;

namespace Kuestenlogik.Bowire.Protocol.Mqtt;

/// <summary>
/// #1052 — the W3C trace context on MQTT. MQTT 5 carries it in user
/// properties (<c>traceparent</c>, <c>tracestate</c>): a publish sends the
/// call's, a received message's user properties land in its frame, and its
/// <c>traceparent</c> as the frame's top-level <c>traceparent</c> field, the
/// frame-semantics convention for a trace context.
/// </summary>
internal static class MqttTraceProperties
{
    private static readonly string[] s_names = ["traceparent", "tracestate"];

    /// <summary>The call's trace context as user properties of the message being built.</summary>
    public static MqttApplicationMessageBuilder WithTraceContext(
        this MqttApplicationMessageBuilder builder, IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null) return builder;
        foreach (var (name, value) in metadata)
        {
            if (string.IsNullOrEmpty(value)) continue;
            var known = s_names.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (known is not null)
                builder = builder.WithUserProperty(known, System.Text.Encoding.UTF8.GetBytes(value));
        }
        return builder;
    }

    /// <summary>A received message's user properties (the last one wins for a repeated name), or null when it has none.</summary>
    public static Dictionary<string, string>? UserPropertiesOf(MqttApplicationMessage message)
    {
        if (message.UserProperties is not { Count: > 0 } properties) return null;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in properties) map[property.Name] = System.Text.Encoding.UTF8.GetString(property.ValueBuffer.Span);
        return map;
    }

    /// <summary>The <c>traceparent</c> among <paramref name="userProperties"/>, its name matched without regard to case.</summary>
    public static string? TraceParentOf(Dictionary<string, string>? userProperties) =>
        userProperties?.FirstOrDefault(p => string.Equals(p.Key, "traceparent", StringComparison.OrdinalIgnoreCase)).Value;
}
