// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using Kuestenlogik.Bowire.Mock;

namespace Kuestenlogik.Bowire.Mcp;

/// <summary>
/// In-memory registry of <see cref="MockServer"/> instances spawned by
/// <c>bowire.mock.start</c>. The MCP host is the owner — handles live
/// for the duration of the host process. <c>bowire.mock.stop</c> looks
/// up and disposes; <c>bowire.mock.list</c> enumerates.
///
/// <para>
/// Registered as a singleton in <see cref="BowireMcpServiceCollectionExtensions.AddBowireMcp"/>
/// so the dictionary is shared across the tool class's lifetime.
/// </para>
/// </summary>
public sealed class BowireMockHandleRegistry : IAsyncDisposable
{
    // Stored as IAsyncDisposable so the dispose-loop's catch-all is
    // reachable from tests via RegisterRaw (MockServer is sealed and
    // never throws on dispose, so we can't otherwise exercise the
    // fault path). Public surface still operates on MockServer — the
    // typed accessors filter with `as MockServer`.
    private readonly ConcurrentDictionary<string, IAsyncDisposable> _handles = new();

    /// <summary>Takes ownership of a running mock server and returns its new handle.</summary>
    /// <param name="server">The started mock server; disposed when it is removed or the registry is disposed.</param>
    /// <returns>A random 12-character hex handle for <c>bowire.mock.stop</c>.</returns>
    public string Register(MockServer server)
    {
        var handle = Guid.NewGuid().ToString("N")[..12];
        _handles[handle] = server;
        return handle;
    }

    /// <summary>Looks up a mock server by handle.</summary>
    /// <param name="handle">Handle returned by <see cref="Register(MockServer)"/>.</param>
    /// <param name="server">The mock server, or <c>null</c> when the handle is unknown.</param>
    /// <returns><c>true</c> when the handle names a registered mock server.</returns>
    public bool TryGet(string handle, out MockServer? server)
    {
        if (_handles.TryGetValue(handle, out var s) && s is MockServer ms)
        {
            server = ms;
            return true;
        }
        server = null;
        return false;
    }

    /// <summary>Copies the current handle-to-server map; later registrations do not change the copy.</summary>
    public IReadOnlyDictionary<string, MockServer> Snapshot()
    {
        var result = new Dictionary<string, MockServer>(_handles.Count);
        foreach (var kvp in _handles)
        {
            if (kvp.Value is MockServer ms) result[kvp.Key] = ms;
        }
        return result;
    }

    /// <summary>Removes a mock server and stops it.</summary>
    /// <param name="handle">Handle returned by <see cref="Register(MockServer)"/>.</param>
    /// <returns><c>false</c> when the handle is unknown or was already removed.</returns>
    public async Task<bool> RemoveAndDisposeAsync(string handle)
    {
        if (!_handles.TryRemove(handle, out var server)) return false;
        await server.DisposeAsync().ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Test-only seam: register an arbitrary <see cref="IAsyncDisposable"/>
    /// (e.g. a stub that throws on dispose) so <see cref="DisposeAsync"/>'s
    /// catch-all path can be exercised. Production callers use
    /// <see cref="Register(MockServer)"/>.
    /// </summary>
    internal string RegisterRaw(IAsyncDisposable disposable)
    {
        var handle = Guid.NewGuid().ToString("N")[..12];
        _handles[handle] = disposable;
        return handle;
    }

    /// <summary>Stops every registered mock server. A server that fails to dispose does not stop the others.</summary>
    public async ValueTask DisposeAsync()
    {
        foreach (var kvp in _handles.ToArray())
        {
            // CA2000 false-positive: this *is* the dispose path. Roslyn
            // doesn't recognise `await server.DisposeAsync()` as the
            // disposal it asks for (it pattern-matches `IDisposable.Dispose`
            // only, not the async overload), and a structural rewrite to
            // a try/finally just re-fires the same warning because the
            // analyzer wants the same shape it can't follow. The handle
            // table contract is documented: ownership *is* released here.
#pragma warning disable CA2000
            if (_handles.TryRemove(kvp.Key, out var server))
#pragma warning restore CA2000
            {
                try { await server.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { /* best-effort shutdown; agent is going away */ }
            }
        }
    }
}
