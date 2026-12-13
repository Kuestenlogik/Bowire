// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Models;

/// <summary>Whether a target, or one of its services, is there (#1215).</summary>
public enum BowireReachabilityState
{
    /// <summary>Nobody can say: the plugin does not check, or the check failed.</summary>
    Unknown,

    /// <summary>The target or service is there.</summary>
    Reachable,

    /// <summary>The target or service is not there.</summary>
    Unreachable,
}

/// <summary>One service of a target and whether it is there.</summary>
/// <param name="Service">The service name, as discovery lists it.</param>
/// <param name="State">Whether it is there.</param>
/// <param name="Reason">Why not, in words for the user; empty when it is.</param>
public sealed record BowireServiceReachability(string Service, BowireReachabilityState State, string Reason);

/// <summary>A target application and its services, and whether each is there.</summary>
/// <param name="Target">Whether the target application is there.</param>
/// <param name="Reason">Why not, or why nobody can say; empty when it is.</param>
/// <param name="Services">The services asked about, in the order asked.</param>
public sealed record BowireReachability(
    BowireReachabilityState Target, string Reason, IReadOnlyList<BowireServiceReachability> Services)
{
    /// <summary>Nobody can say, for the target and each of <paramref name="services"/>.</summary>
    public static BowireReachability Unknown(IReadOnlyList<string> services, string reason = "")
    {
        ArgumentNullException.ThrowIfNull(services);
        return new(BowireReachabilityState.Unknown, reason,
            [.. services.Select(s => new BowireServiceReachability(s, BowireReachabilityState.Unknown, reason))]);
    }
}
