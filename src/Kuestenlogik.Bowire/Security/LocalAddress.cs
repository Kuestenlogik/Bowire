// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;

namespace Kuestenlogik.Bowire.Security;

/// <summary>
/// Whether a URL names this machine. One answer for the scan report, which
/// shows such a target as code rather than as a link nobody else can open
/// (#1146), and for the plaintext checks, which do not rate a connection that
/// never crosses a network as one that does (#1147).
/// </summary>
internal static class LocalAddress
{
    /// <summary>
    /// The host is loopback: <c>localhost</c>, a <c>*.localhost</c> name,
    /// <c>127.0.0.0/8</c> or <c>::1</c>. Traffic to it never leaves the machine.
    /// </summary>
    internal static bool IsLoopback(string url)
        => TryHost(url, out var host, out var ip) && (IsLoopbackName(host) || (ip is not null && IPAddress.IsLoopback(ip)));

    /// <summary>
    /// The host is loopback or the unspecified address (<c>0.0.0.0</c>,
    /// <c>::</c>): an address on this machine. Unspecified is not loopback —
    /// a service bound there listens on every interface.
    /// </summary>
    internal static bool IsOnThisMachine(string url)
        => IsLoopback(url)
            || (TryHost(url, out _, out var ip) && ip is not null && (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)));

    private static bool IsLoopbackName(string host)
        => host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

    private static bool TryHost(string url, out string host, out IPAddress? ip)
    {
        host = "";
        ip = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        host = uri.Host.Trim('[', ']');
        if (IPAddress.TryParse(host, out var parsed)) ip = parsed;
        return true;
    }
}
