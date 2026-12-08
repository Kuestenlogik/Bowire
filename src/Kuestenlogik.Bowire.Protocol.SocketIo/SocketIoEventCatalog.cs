// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json;
using Kuestenlogik.Bowire.Plugins;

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
/// shows them as methods of their own.
/// </summary>
/// <remarks>
/// <para>
/// Socket.IO has no reflection: an event that has not crossed the wire yet
/// is known only from configuration or an AsyncAPI document.
/// </para>
/// <para>
/// #1151: what is learned is kept per workspace (<see cref="IBowirePluginState"/>,
/// one key per URL), so it is listed again after a restart, and can be
/// forgotten. Which workspace is the one in
/// <see cref="BowirePluginSettingsScope"/> when an event is learned. Without
/// a workspace (the CLI, an embedded host without workspaces) events are kept
/// in memory only, as before.
/// </para>
/// <para>
/// #1154: with a workspace the store is the list, and memory only spares the
/// store a write for an event it already holds. Another process can forget an
/// event (<c>bowire forget</c>, the MCP tool), and the workbench then stops
/// listing it at once. Listing also takes memory back to the store, so an
/// event forgotten elsewhere is learned again when it arrives again.
/// </para>
/// </remarks>
internal sealed class SocketIoEventCatalog
{
    private const string PluginId = "socketio";
    private const string KeyPrefix = "learnedEvents:";

    /// <summary>The events Socket.IO itself sends; they are never methods.</summary>
    private static readonly HashSet<string> s_reserved = new(StringComparer.Ordinal)
    {
        "connect", "connect_error", "disconnect", "disconnecting", "newListener", "removeListener",
    };

    /// <summary>Learned while this process runs, by workspace and URL; the store holds them across restarts.</summary>
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<(string Name, SocketIoDirection Direction), byte>> _byScope =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Serialises the read-modify-write of a URL's stored list.</summary>
    private readonly Lock _storeGate = new();

    /// <summary>Where learned events are kept per workspace; null where the host has none.</summary>
    public IBowirePluginState? State { get; set; }

    /// <summary>Record that <paramref name="name"/> travelled <paramref name="direction"/> on <paramref name="url"/>.</summary>
    public void Learn(string url, string name, SocketIoDirection direction)
    {
        if (string.IsNullOrWhiteSpace(name) || s_reserved.Contains(name)) return;
        var added = _byScope.GetOrAdd(ScopeKey(url), _ => new()).TryAdd((name, direction), 0);
        if (!added || State is not { } state || BowirePluginSettingsScope.Current is null) return;

        lock (_storeGate)
        {
            var stored = Read(state, url);
            if (stored.Add((name, direction))) Write(state, url, stored);
        }
    }

    /// <summary>The events learned on <paramref name="url"/>, by name.</summary>
    public IReadOnlyList<(string Name, SocketIoDirection Direction)> Known(string url)
    {
        var known = new HashSet<(string Name, SocketIoDirection Direction)>();
        if (State is { } state && BowirePluginSettingsScope.Current is not null)
        {
            known.UnionWith(Read(state, url));
            _byScope[ScopeKey(url)] = new(known.Select(e => KeyValuePair.Create(e, (byte)0)));
        }
        else if (_byScope.TryGetValue(ScopeKey(url), out var events))
        {
            known.UnionWith(events.Keys);
        }
        return known.OrderBy(e => e.Name, StringComparer.Ordinal).ThenBy(e => e.Direction).ToList();
    }

    /// <summary>
    /// #1151: forget a learned event, for a name the server no longer uses.
    /// A listen or an emit that sees it again learns it again.
    /// </summary>
    /// <returns>Whether it was learned on <paramref name="url"/>.</returns>
    public bool Forget(string url, string name, SocketIoDirection direction)
    {
        var forgotten = _byScope.TryGetValue(ScopeKey(url), out var events) && events.TryRemove((name, direction), out _);
        if (State is not { } state || BowirePluginSettingsScope.Current is null) return forgotten;

        lock (_storeGate)
        {
            var stored = Read(state, url);
            if (stored.Remove((name, direction)))
            {
                Write(state, url, stored);
                forgotten = true;
            }
        }
        return forgotten;
    }

    internal static bool IsReserved(string name) => s_reserved.Contains(name);

    private static string Key(string url) => url.Trim().TrimEnd('/');

    private static string ScopeKey(string url) =>
        (BowirePluginSettingsScope.Current?.WorkspaceId ?? string.Empty) + "\n" + Key(url);

    private static string StateKey(string url) => KeyPrefix + Key(url);

    /// <summary>A URL's stored list: <c>[{"event":"tick","direction":"listen"}]</c>.</summary>
    private static HashSet<(string Name, SocketIoDirection Direction)> Read(IBowirePluginState state, string url)
    {
        var result = new HashSet<(string Name, SocketIoDirection Direction)>();
        if (state.GetValue(PluginId, StateKey(url)) is not { Length: > 0 } json) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("event", out var name) || name.ValueKind != JsonValueKind.String
                    || !entry.TryGetProperty("direction", out var dir) || dir.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                var direction = dir.GetString() switch
                {
                    "emit" => SocketIoDirection.Emit,
                    "listen" => SocketIoDirection.Listen,
                    _ => (SocketIoDirection?)null,
                };
                if (direction is { } d && name.GetString() is { Length: > 0 } n && !s_reserved.Contains(n))
                    result.Add((n, d));
            }
        }
        catch (JsonException)
        {
            // A hand-edited value that is not JSON: what was learned is lost,
            // and the next event learned writes a valid list again.
        }
        return result;
    }

    private static void Write(IBowirePluginState state, string url, HashSet<(string Name, SocketIoDirection Direction)> events)
    {
        if (events.Count == 0)
        {
            state.SetValue(PluginId, StateKey(url), null);
            return;
        }
        var ordered = events
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ThenBy(e => e.Direction)
            .Select(e => new LearnedEvent(e.Name, e.Direction == SocketIoDirection.Emit ? "emit" : "listen"));
        state.SetValue(PluginId, StateKey(url), JsonSerializer.Serialize(ordered, s_json));
    }

    private static readonly JsonSerializerOptions s_json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed record LearnedEvent(string Event, string Direction);
}
