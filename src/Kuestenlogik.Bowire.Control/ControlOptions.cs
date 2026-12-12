// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The control panel's timing, bound from <c>Bowire:Control</c>.
/// </summary>
/// <param name="DeadManMs">How long the server waits for a heartbeat before it sends neutral values.</param>
/// <param name="HeartbeatMs">How often the panel sends a heartbeat; below <paramref name="DeadManMs"/>.</param>
/// <param name="SendIntervalMs">The shortest gap between two values the panel sends for one input.</param>
public sealed record ControlOptions(int DeadManMs = 250, int HeartbeatMs = 80, int SendIntervalMs = 50)
{
    /// <summary>The configuration section.</summary>
    public const string Section = "Bowire:Control";

    /// <summary>#1207: how long a flown route waits for a position before it stops as lost.</summary>
    public int RouteFixTimeoutMs { get; init; } = 1000;

    /// <summary>#1207: how often a flown route reports its progress while nothing else changes.</summary>
    public int RouteProgressMs { get; init; } = 250;

    /// <summary>Throws when the timing cannot work: a heartbeat that does not come before the dead man fires.</summary>
    /// <exception cref="ArgumentException">A value is not positive, or the heartbeat is not below the dead man.</exception>
    public ControlOptions Validate()
    {
        if (DeadManMs <= 0 || HeartbeatMs <= 0 || SendIntervalMs <= 0 || RouteFixTimeoutMs <= 0 || RouteProgressMs <= 0)
            throw new ArgumentException($"{Section}: DeadManMs, HeartbeatMs, SendIntervalMs, RouteFixTimeoutMs and RouteProgressMs must be positive.");
        if (HeartbeatMs >= DeadManMs)
        {
            throw new ArgumentException(
                $"{Section}:HeartbeatMs ({HeartbeatMs}) must be below {Section}:DeadManMs ({DeadManMs}), or every pause between heartbeats fires the dead man.");
        }
        return this;
    }
}
