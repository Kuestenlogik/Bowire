// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using NATS.Client.Core;

namespace Kuestenlogik.Bowire.IntegrationTests.Nats;

/// <summary>
/// #1160 - the tests' own connections to a nats-server, connected before
/// they are used.
/// </summary>
/// <remarks>
/// The server is up by the time a test runs: the fixture waits for its
/// listening line. What failed under load was the client's connect handshake
/// (TCP, INFO, CONNECT, PING/PONG), which NATS.Net gives up on after its
/// default of 2 s - on a machine busy with other suites, it takes longer. The
/// handshake itself is the wait here; <see cref="DeadAfter"/> is only the
/// point at which a server that never answers counts as failed, the same one
/// the fixture uses for a server that never starts.
/// </remarks>
internal static class NatsTestConnection
{
    /// <summary>A server that has not answered by then counts as failed.</summary>
    internal static readonly TimeSpan DeadAfter = TimeSpan.FromSeconds(20);

    /// <summary>Open a connection to <paramref name="url"/> and finish its handshake.</summary>
    public static async Task<NatsConnection> ConnectAsync(string url)
    {
        var connection = new NatsConnection(NatsOpts.Default with { Url = url, ConnectTimeout = DeadAfter });
        try
        {
            await connection.ConnectAsync().ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return connection;
    }
}
