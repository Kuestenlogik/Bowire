// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.Cli;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Control.Tools;

/// <summary>
/// #1226: the host the MCP server's control tools call, for as long as the MCP
/// server runs: the host at <c>Bowire:Control:Host</c>, its sessions counting
/// with the panels', or else the control services started in this process
/// with its plugins, on first use. A session opened by one tool call is there
/// for the next. #1229: a host that signs users in gets the token at
/// <c>Bowire:Control:Token</c>, or the secret it references.
/// </summary>
internal sealed class ControlToolConnection(IConfiguration? configuration, Func<BowireProtocolRegistry>? registry) : IAsyncDisposable
{
    /// <summary>The configuration key naming a running host.</summary>
    public const string HostKey = "Bowire:Control:Host";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private ControlConnection? _connection;

    public async Task<IControlCalls> CallsAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _connection ??= await new ControlHosts(configuration, registry).ConnectAsync(configuration?[HostKey], tokenReference: null, ct).ConfigureAwait(false);
            return _connection.Client;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Stopping a host this process started sends neutral on its sessions.
        if (_connection is not null) await _connection.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
