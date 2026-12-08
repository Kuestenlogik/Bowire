// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>
/// One emit, read from the message the workbench sends:
/// <c>{"event": "join-dock", "data": 3, "ack": true}</c>. A per-event method
/// names the event itself, so its message has only <c>data</c> and
/// <c>ack</c>.
/// </summary>
/// <remarks>
/// <c>data</c> is the event's argument. A JSON value is sent as that value;
/// text in a string field that reads as JSON (<c>"3"</c>, <c>"{\"dock\":3}"</c>)
/// is sent as the value it reads as, since the form's field is text. Other
/// text is sent as a string. A message that is not JSON at all is sent as
/// the argument of the event <c>message</c>, as before (#854).
/// </remarks>
internal sealed record SocketIoEmitRequest(string Event, object[] Arguments, bool Ack)
{
    public const string DefaultEvent = "message";

    public static SocketIoEmitRequest Parse(string payload, string? methodEvent)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new SocketIoEmitRequest(methodEvent ?? DefaultEvent, [payload], false);
        }

        if (root.ValueKind != JsonValueKind.Object)
            return new SocketIoEmitRequest(methodEvent ?? DefaultEvent, [root], false);

        var name = methodEvent
            ?? (root.TryGetProperty("event", out var ev) && ev.ValueKind == JsonValueKind.String && ev.GetString() is { Length: > 0 } n
                ? n
                : DefaultEvent);
        var ack = root.TryGetProperty("ack", out var a) && a.ValueKind == JsonValueKind.True;
        object[] arguments = root.TryGetProperty("data", out var data) ? [Argument(data)] : [];
        return new SocketIoEmitRequest(name, arguments, ack);
    }

    private static JsonElement Argument(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.String) return data;
        var text = data.GetString()!;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return data;
        }
    }
}
