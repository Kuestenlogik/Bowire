// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Auth;

namespace Kuestenlogik.Bowire.Protocol.Rest;

/// <summary>
/// The connection options a REST call carries in its metadata markers,
/// resolved in one place (#445): the mTLS client certificate, AWS SigV4
/// signing credentials, the cookie-jar environment and Negotiate / NTLM /
/// Digest credentials. Every invoke path resolves them through
/// <see cref="Resolve"/>, so a schema-driven call and an ad-hoc or imported
/// request connect the same way.
/// </summary>
internal sealed record RestConnectionOptions(
    MtlsConfig? Mtls,
    RestInvoker.AwsSigV4Config? AwsSigV4,
    string? CookieEnvironment,
    BowireHttpAuthConfig? HttpAuth)
{
    /// <summary>A call without any connection option.</summary>
    public static RestConnectionOptions None { get; } = new(null, null, null, null);

    /// <summary>
    /// The options in <paramref name="metadata"/> and the caller's headers:
    /// the metadata without any Bowire-internal marker, including the ones
    /// this plugin does not read. Markers that do not parse leave their
    /// option unset and still stay off the wire.
    /// </summary>
    public static (RestConnectionOptions Options, Dictionary<string, string> Headers) Resolve(
        IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return (None, []);

        RestInvoker.AwsSigV4Config? aws = null;
        string? cookieEnvironment = null;
        var headers = new Dictionary<string, string>(metadata.Count, StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (string.Equals(key, RestInvoker.AwsSigV4MarkerKey, StringComparison.Ordinal))
                aws = RestInvoker.AwsSigV4Config.TryParse(value);
            else if (string.Equals(key, CookieJar.MarkerKey, StringComparison.Ordinal) && !string.IsNullOrEmpty(value))
                cookieEnvironment = value;
            else if (!BowireMetadataKeys.IsInternal(key))
                headers[key] = value;
        }

        var options = new RestConnectionOptions(
            MtlsConfig.TryParseFromMetadata(metadata),
            aws,
            cookieEnvironment,
            BowireHttpAuth.TryParse(metadata));
        return (options, headers);
    }
}
