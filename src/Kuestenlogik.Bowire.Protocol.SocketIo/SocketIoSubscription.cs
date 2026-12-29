// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Threading.Channels;
using Kuestenlogik.Bowire.Plugins;
using SocketIOClient;

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>
/// A connected Socket.IO client that hands every event (or one event) to a
/// channel as the frame the workbench shows, and learns each event it sees
/// for the URL (#1148). It is in place once <see cref="StartAsync"/>
/// returns: the client is connected and its handler registered.
/// </summary>
internal sealed class SocketIoSubscription : IBowireStreamSubscription
{
    private readonly SocketIOClient.SocketIO _client;
    private readonly Channel<string> _frames =
        Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private int _disposed;

    private SocketIoSubscription(SocketIOClient.SocketIO client) => _client = client;

    public static async Task<SocketIoSubscription> StartAsync(
        string url, string? specificEvent, SocketIoEventCatalog catalog,
        Microsoft.Extensions.Configuration.IConfiguration? configuration,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct)
    {
        var client = SocketIoClientFactory.Create(url, new SocketIOOptions
        { Reconnection = false, ConnectionTimeout = TimeSpan.FromSeconds(10) }, configuration, metadata);
        var subscription = new SocketIoSubscription(client);

        // #1151 - events arrive on the client's threads, after the request
        // that started the listen has returned: learn them in its workspace.
        var scope = BowirePluginSettingsScope.Current;

        client.OnAny((name, response) =>
        {
            using (BowirePluginSettingsScope.Enter(scope?.WorkspaceId, scope?.StorageRoot))
            {
                catalog.Learn(url, name, SocketIoDirection.Listen);
            }
            if (specificEvent is not null && name != specificEvent) return Task.CompletedTask;
            subscription._frames.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                @event = name,
                // The event's arguments without its name; see ExtractPayload.
                data = BowireSocketIoProtocol.ExtractPayload(response),
                timestamp = DateTime.UtcNow
            }));
            return Task.CompletedTask;
        });

        try
        {
            await client.ConnectAsync(ct);
            return subscription;
        }
        catch
        {
            await subscription.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<string> ReadFramesAsync(CancellationToken ct = default) => _frames.Reader.ReadAllAsync(ct);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _frames.Writer.TryComplete();
        try
        {
            if (_client.Connected) await _client.DisconnectAsync(CancellationToken.None);
        }
        finally
        {
            _client.Dispose();
        }
    }
}
