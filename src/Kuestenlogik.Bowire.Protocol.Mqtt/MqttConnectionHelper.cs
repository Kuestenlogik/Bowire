// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using MQTTnet;

namespace Kuestenlogik.Bowire.Protocol.Mqtt;

/// <summary>
/// Shared helpers for MQTT client creation and broker URL parsing.
/// </summary>
internal static class MqttConnectionHelper
{
    /// <summary>Default port of a broker reached in plain text.</summary>
    public const int PlainPort = 1883;

    /// <summary>Default port of a broker reached over TLS.</summary>
    public const int TlsPort = 8883;

    private static readonly string[] s_plainSchemes = ["mqtt://", "tcp://"];
    private static readonly string[] s_tlsSchemes = ["mqtts://", "ssl://", "tls://"];

    /// <summary>
    /// Parse a broker URL like <c>mqtt://host:1883</c>, <c>mqtts://host:8883</c>,
    /// <c>tcp://host:1883</c>, or plain <c>host:1883</c> into host, port and
    /// whether the connection must use TLS. <c>mqtts://</c>, <c>ssl://</c> and
    /// <c>tls://</c> ask for TLS and default to port 8883; everything else is
    /// plain text on 1883. Returns null if the URL doesn't look like an MQTT
    /// broker address.
    /// </summary>
    public static (string host, int port, bool useTls)? ParseBrokerUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;

        var raw = url.Trim();
        var useTls = false;

        // Strip known MQTT schemes; the secure ones decide the transport.
        foreach (var scheme in s_tlsSchemes)
        {
            if (raw.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                raw = raw[scheme.Length..];
                useTls = true;
                break;
            }
        }
        if (!useTls)
        {
            foreach (var scheme in s_plainSchemes)
            {
                if (raw.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
                {
                    raw = raw[scheme.Length..];
                    break;
                }
            }
        }

        // Also strip http(s):// for convenience — the user might paste
        // the same URL they use for other protocols.
        foreach (var scheme in new[] { "https://", "http://" })
        {
            if (raw.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                raw = raw[scheme.Length..];
                break;
            }
        }

        // Strip trailing path segments (e.g. /mqtt from ws URLs)
        var slashIdx = raw.IndexOf('/');
        if (slashIdx >= 0) raw = raw[..slashIdx];

        // Split host:port
        var colonIdx = raw.LastIndexOf(':');
        if (colonIdx > 0 && int.TryParse(raw[(colonIdx + 1)..], out var port))
            return (raw[..colonIdx], port, useTls);

        // No port → the scheme's default port
        if (raw.Length > 0)
            return (raw, useTls ? TlsPort : PlainPort, useTls);

        return null;
    }

    public static IMqttClient CreateClient()
    {
        return new MqttClientFactory().CreateMqttClient();
    }

    /// <summary>
    /// The client options for one connection. With <paramref name="useTls"/>
    /// the connection is TLS with the platform's certificate validation; it
    /// never falls back to plain text.
    /// </summary>
    public static MqttClientOptions BuildOptions(string host, int port, bool useTls)
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(host, port)
            .WithClientId($"bowire-{Guid.NewGuid():N}"[..24])
            .WithCleanSession(true)
            .WithTimeout(TimeSpan.FromSeconds(10));
        if (useTls)
            builder = builder.WithTlsOptions(tls => tls.UseTls());
        return builder.Build();
    }

    public static async Task ConnectAsync(IMqttClient client, string host, int port, bool useTls, CancellationToken ct)
    {
        var options = BuildOptions(host, port, useTls);

        // MQTTnet's WithTimeout only covers the MQTT-protocol handshake, not the
        // underlying TCP connect. When a host silently drops SYN packets to :1883
        // (e.g. https://example.com pasted into the broker field) the kernel's TCP
        // retransmit retry runs for ~4m30s before giving up, which blocks the whole
        // discovery call. Cap the connect at 15s via a linked CTS.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        await client.ConnectAsync(options, cts.Token);
    }

    public static async Task DisconnectQuietly(IMqttClient client)
    {
        try
        {
            if (client.IsConnected)
                await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder().Build());
        }
        catch
        {
            // Best-effort disconnect — don't let cleanup failures bubble up.
        }
    }
}
