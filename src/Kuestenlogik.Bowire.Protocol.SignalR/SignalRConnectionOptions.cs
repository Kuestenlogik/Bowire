// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;

namespace Kuestenlogik.Bowire.Protocol.SignalR;

/// <summary>
/// The connection options of a hub connection, resolved in one place
/// (#445): the mTLS client certificate, Negotiate / NTLM / Digest
/// credentials, the cookie-jar environment and whether a localhost
/// development certificate is trusted.
/// </summary>
internal sealed record SignalRConnectionOptions(
    MtlsConfig? Mtls,
    BowireHttpAuthConfig? HttpAuth,
    string? CookieEnvironment,
    bool TrustLocalhostCert)
{
    /// <summary>A connection without any option.</summary>
    public static SignalRConnectionOptions None { get; } = new(null, null, null, false);

    /// <summary>
    /// The options in <paramref name="metadata"/> and the caller's headers:
    /// the metadata without any Bowire-internal marker.
    /// </summary>
    public static (SignalRConnectionOptions Options, Dictionary<string, string> Headers) Resolve(
        IReadOnlyDictionary<string, string>? metadata, bool trustLocalhostCert)
    {
        var options = new SignalRConnectionOptions(
            MtlsConfig.TryParseFromMetadata(metadata),
            BowireHttpAuth.TryParse(metadata),
            CookieJar.EnvIdOf(metadata),
            trustLocalhostCert);
        return (options, new Dictionary<string, string>(BowireMetadataKeys.WireHeaders(metadata), StringComparer.Ordinal));
    }
}
