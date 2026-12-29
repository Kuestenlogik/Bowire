// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Security;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SocketIOClient;
using SocketIOClient.Protocol.WebSocket;

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>
/// Builds every Socket.IO client the plugin opens, so each one goes through
/// the same network rules as Bowire's other HTTP clients: the host's target
/// policy, the shared HTTP client for the polling transport (redirect guard,
/// proxy, CA bundle, localhost-certificate opt-in, HTTP auth), the same proxy
/// and certificate rules on the WebSocket transport, and the call's headers
/// on the handshake.
/// </summary>
internal static class SocketIoClientFactory
{
    /// <summary>Plugin id used for <c>Bowire:socketio:*</c> overrides.</summary>
    public const string PluginId = "socketio";

    /// <summary>
    /// A client for <paramref name="url"/>. Throws
    /// <see cref="BowireTargetRefusedException"/> when the target policy in
    /// force does not allow the URL, before anything is dialled.
    /// </summary>
    public static SocketIOClient.SocketIO Create(
        string url, SocketIOOptions options, IConfiguration? configuration,
        IReadOnlyDictionary<string, string>? metadata)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (BowireTargetPolicyScope.Current is { } policy && !policy.Allows(url))
            throw new BowireTargetRefusedException(url);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in BowireMetadataKeys.WireHeaders(metadata))
        {
            if (string.Equals(key, BowireSocketIoProtocol.NamespaceMetadataKey, StringComparison.OrdinalIgnoreCase)) continue;
            headers[key] = value;
        }
        if (headers.Count > 0) options.ExtraHeaders = headers;

        var auth = BowireHttpAuth.TryParse(metadata);
        var trustLocalhost = LocalhostCertTrust.IsTrustedFor(configuration, PluginId, url);

        return new SocketIOClient.SocketIO(new Uri(url), options, services =>
        {
            // Polling transport: the shared client, owned by the container.
            services.AddSingleton(_ => BowireHttpClientFactory.CreateAuthenticated(configuration, PluginId, timeout: null, auth));
            // WebSocket transport: the same proxy and certificate rules.
            services.AddSingleton(new WebSocketOptions
            {
                Proxy = BowireNetworkPolicy.Proxy,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                    errors == SslPolicyErrors.None
                    || BowireNetworkPolicy.TrustsCustomCa(certificate, chain, errors)
                    || trustLocalhost,
            });
        });
    }
}
