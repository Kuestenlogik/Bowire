// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;

namespace Kuestenlogik.Bowire.Protocol.WebSocket;

/// <summary>
/// The connection options of a WebSocket upgrade, resolved in one place
/// (#445): the mTLS client certificate, Negotiate / NTLM / Digest
/// credentials, the cookie-jar environment, the requested sub-protocols and
/// whether a localhost development certificate is trusted.
/// </summary>
internal sealed record WebSocketConnectionOptions(
    MtlsConfig? Mtls,
    BowireHttpAuthConfig? HttpAuth,
    string? CookieEnvironment,
    IReadOnlyList<string>? SubProtocols,
    bool TrustLocalhostCert)
{
    /// <summary>
    /// The options in <paramref name="metadata"/> and the caller's headers:
    /// the metadata without any Bowire-internal marker and without the
    /// sub-protocol hint (<see cref="BowireWebSocketProtocol.SubProtocolMetadataKey"/>,
    /// any casing).
    /// </summary>
    public static (WebSocketConnectionOptions Options, Dictionary<string, string> Headers) Resolve(
        IReadOnlyDictionary<string, string>? metadata, bool trustLocalhostCert)
    {
        IReadOnlyList<string>? subProtocols = null;
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (metadata is not null)
        {
            foreach (var (key, value) in metadata)
            {
                if (string.Equals(key, BowireWebSocketProtocol.SubProtocolMetadataKey, StringComparison.OrdinalIgnoreCase))
                {
                    subProtocols ??= string.IsNullOrWhiteSpace(value)
                        ? null
                        : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
                else if (!BowireMetadataKeys.IsInternal(key))
                {
                    headers[key] = value;
                }
            }
        }

        var options = new WebSocketConnectionOptions(
            MtlsConfig.TryParseFromMetadata(metadata),
            BowireHttpAuth.TryParse(metadata),
            CookieJar.EnvIdOf(metadata),
            subProtocols,
            trustLocalhostCert);
        return (options, headers);
    }
}
