// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire;

/// <summary>
/// Optional capability of a protocol plugin that can tell whether a target
/// application is there and which of its services are (#1215): a control panel
/// refuses to take control of a target that is not, and greys out what has no
/// connection. Implemented next to <see cref="IBowireProtocol"/> on the same
/// class. Nothing is sent to the target to find out; a plugin looks at what its
/// transport already knows (DDS discovery, an open connection).
/// </summary>
/// <remarks>
/// Callers reach it only through the invocation pipeline, which applies the
/// target policy and the protocol pick first. A plugin without it reads as
/// <see cref="BowireReachabilityState.Unknown"/>.
/// </remarks>
public interface IBowireReachability
{
    /// <summary>One look: the target's state and each of <paramref name="services"/>'.</summary>
    Task<BowireReachability> GetReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct);

    /// <summary>
    /// The current state first, then each change while <paramref name="ct"/>
    /// runs. A plugin that does no live checking yields the first state and ends.
    /// </summary>
    IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(string serverUrl, IReadOnlyList<string> services, CancellationToken ct);
}
