// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>Which way an event travels.</summary>
internal enum SocketIoDirection
{
    /// <summary>The client emits it; the server handles it.</summary>
    Emit,

    /// <summary>The server emits it; the client listens.</summary>
    Listen,
}

/// <summary>
/// #1148: the events learned per Socket.IO URL. A <c>listen</c> learns every
/// event the server sends; an <c>emit</c> learns the event it sent. Discovery
/// shows them as methods of their own, so an event seen once stays in the
/// tree while the host runs.
/// </summary>
/// <remarks>
/// Socket.IO has no reflection: an event that has not crossed the wire yet
/// is known only from configuration or an AsyncAPI document.
/// </remarks>
internal sealed class SocketIoEventCatalog
{
    /// <summary>The events Socket.IO itself sends; they are never methods.</summary>
    private static readonly HashSet<string> s_reserved = new(StringComparer.Ordinal)
    {
        "connect", "connect_error", "disconnect", "disconnecting", "newListener", "removeListener",
    };

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(string Name, SocketIoDirection Direction), byte>> _byUrl =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Record that <paramref name="name"/> travelled <paramref name="direction"/> on <paramref name="url"/>.</summary>
    public void Learn(string url, string name, SocketIoDirection direction)
    {
        if (string.IsNullOrWhiteSpace(name) || s_reserved.Contains(name)) return;
        _byUrl.GetOrAdd(Key(url), _ => new()).TryAdd((name, direction), 0);
    }

    /// <summary>The events learned on <paramref name="url"/>, by name.</summary>
    public IReadOnlyList<(string Name, SocketIoDirection Direction)> Known(string url) =>
        _byUrl.TryGetValue(Key(url), out var events)
            ? events.Keys.OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Direction).ToList()
            : [];

    internal static bool IsReserved(string name) => s_reserved.Contains(name);

    private static string Key(string url) => url.Trim().TrimEnd('/');
}
