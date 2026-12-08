// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>
/// The methods of the Socket.IO service: the generic <c>emit</c> and
/// <c>listen</c>, and one method per known event. An event the server sends
/// is a stream named after it; an event the client sends is
/// <c>emit:&lt;event&gt;</c>, whose result is the server's ack when asked for.
/// </summary>
internal static class SocketIoMethods
{
    /// <summary>The prefix of a per-event emit method's name.</summary>
    public const string EmitPrefix = "emit:";

    public static List<BowireMethodInfo> Build(IEnumerable<(string Name, SocketIoDirection Direction)> events)
    {
        var methods = new List<BowireMethodInfo>
        {
            new("emit", "socketio/emit", false, false, EmitInput(withEvent: true), EmitOutput(), "Unary")
            { Summary = "Emit an event to the server" },
            new("listen", "socketio/listen", false, true, ListenInput(), EventOutput(), "ServerStreaming")
            { Summary = "Listen for events from the server" },
        };

        foreach (var (name, direction) in events
                     .Distinct()
                     .OrderBy(e => e.Name, StringComparer.Ordinal)
                     .ThenBy(e => e.Direction))
        {
            methods.Add(direction == SocketIoDirection.Listen
                ? new BowireMethodInfo(name, $"socketio/{name}/listen", false, true, Empty(), EventOutput(), "ServerStreaming")
                { Summary = $"Listen for '{name}' events" }
                : new BowireMethodInfo(EmitPrefix + name, $"socketio/{name}/emit", false, false, EmitInput(withEvent: false), EmitOutput(), "Unary")
                { Summary = $"Emit '{name}' to the server" });
        }
        return methods;
    }

    /// <summary>The event a per-event emit method sends, or null for any other method.</summary>
    public static string? EmitEventOf(string method)
    {
        if (method.StartsWith(EmitPrefix, StringComparison.Ordinal) && method.Length > EmitPrefix.Length)
            return method[EmitPrefix.Length..];
        // The full name, socketio/<event>/emit, names it as well.
        if (method.StartsWith("socketio/", StringComparison.Ordinal) && method.EndsWith("/emit", StringComparison.Ordinal)
            && method.Length > "socketio//emit".Length)
            return method["socketio/".Length..^"/emit".Length];
        return null;
    }

    private static BowireMessageInfo EmitInput(bool withEvent)
    {
        var fields = new List<BowireFieldInfo>();
        if (withEvent)
        {
            fields.Add(new BowireFieldInfo("event", fields.Count + 1, "string", "LABEL_OPTIONAL", false, false, null, null)
            { Description = "Event name to emit", Required = true, Example = "\"message\"" });
        }
        fields.Add(new BowireFieldInfo("data", fields.Count + 1, "string", "LABEL_OPTIONAL", false, false, null, null)
        {
            Description = "The event's argument as JSON, e.g. 3, {\"dock\": 3} or \"text\"; text that is not JSON is sent as a string.",
        });
        fields.Add(new BowireFieldInfo("ack", fields.Count + 1, "bool", "LABEL_OPTIONAL", false, false, null, null)
        {
            Description = "Wait for the server's acknowledgement and show it as the result.",
        });
        return new BowireMessageInfo("SocketIoEmitRequest", "socketio.EmitRequest", fields);
    }

    private static BowireMessageInfo ListenInput() => new(
        "SocketIoListenRequest", "socketio.ListenRequest",
        [new BowireFieldInfo("event", 1, "string", "LABEL_OPTIONAL", false, false, null, null)
         { Description = "Event name to listen for (empty = all events)" }]);

    private static BowireMessageInfo Empty() => new("Empty", "socketio.Empty", []);

    private static BowireMessageInfo EmitOutput() => new(
        "SocketIoEmitResponse", "socketio.EmitResponse",
        [
            new BowireFieldInfo("event", 1, "string", "LABEL_OPTIONAL", false, false, null, null),
            new BowireFieldInfo("status", 2, "string", "LABEL_OPTIONAL", false, false, null, null)
            { Description = "'emitted', or 'acknowledged' with the ack in 'ack'." },
            new BowireFieldInfo("ack", 3, "string", "LABEL_OPTIONAL", false, false, null, null),
        ]);

    private static BowireMessageInfo EventOutput() => new(
        "SocketIoEvent", "socketio.Event",
        [
            new BowireFieldInfo("event", 1, "string", "LABEL_OPTIONAL", false, false, null, null),
            new BowireFieldInfo("data", 2, "string", "LABEL_OPTIONAL", false, false, null, null),
            new BowireFieldInfo("timestamp", 3, "string", "LABEL_OPTIONAL", false, false, null, null),
        ]);
}
