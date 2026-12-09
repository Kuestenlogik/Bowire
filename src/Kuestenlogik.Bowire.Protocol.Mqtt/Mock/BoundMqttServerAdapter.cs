// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;
using MQTTnet.Adapter;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Formatter;
using MQTTnet.Implementations;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.Protocol.Mqtt.Mock;

/// <summary>
/// #1161 - the mock broker's TCP listener, bound before the broker starts, so
/// the port it listens on is the port it reports.
/// </summary>
/// <remarks>
/// MQTTnet's own listener does not tell which port the system chose for port
/// 0. The broker used to take a free port from a throwaway listener and hand
/// the number over; in between, another socket could take it (on Windows an
/// outgoing connection's local port comes from the same range), and the
/// broker then failed to start. Binding here closes that gap: port 0 is bound
/// once, and the number is read from the bound socket. Each accepted
/// connection is handed to the broker as MQTTnet's own listener hands it.
/// </remarks>
internal sealed class BoundMqttServerAdapter : IMqttServerAdapter
{
    private readonly TcpListener _listener;
    private CancellationTokenSource? _stop;
    private Task? _accepting;

    /// <summary>Bind <paramref name="host"/>:<paramref name="port"/> now; 0 lets the system choose.</summary>
    /// <exception cref="SocketException">The port is taken.</exception>
    public BoundMqttServerAdapter(IPAddress host, int port)
    {
        _listener = new TcpListener(host, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    /// <summary>The port the listener is bound to.</summary>
    public int Port { get; }

    /// <inheritdoc />
    public Func<IMqttChannelAdapter, Task>? ClientHandler { get; set; }

    /// <inheritdoc />
    public Task StartAsync(MqttServerOptions options, IMqttNetLogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _stop = new CancellationTokenSource();
        _accepting = AcceptAsync(options, logger, _stop.Token);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        if (_stop is null) return;
        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        if (_accepting is not null) await _accepting.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _stop?.Cancel();
        _listener.Dispose();
        _stop?.Dispose();
    }

    private async Task AcceptAsync(MqttServerOptions options, IMqttNetLogger logger, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) when (ct.IsCancellationRequested) { return; }

            _ = HandleAsync(client, options, logger);
        }
    }

    private async Task HandleAsync(TcpClient client, MqttServerOptions options, IMqttNetLogger logger)
    {
        using (client)
        {
            var handler = ClientHandler;
            if (handler is null) return;

            client.NoDelay = options.DefaultEndpointOptions.NoDelay;
            using var channel = new MqttTcpChannel(
                client.GetStream(), client.Client.RemoteEndPoint, client.Client.LocalEndPoint, clientCertificate: null);
            var formatter = new MqttPacketFormatterAdapter(new MqttBufferWriter(options.WriterBufferSize, options.WriterBufferSizeMax));
            using var adapter = new MqttChannelAdapter(channel, formatter, logger)
            {
                AllowPacketFragmentation = options.DefaultEndpointOptions.AllowPacketFragmentation,
            };
            try
            {
                await handler(adapter).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // The client went away; the broker has already noted it.
            }
        }
    }
}
