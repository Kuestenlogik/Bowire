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

    /// <summary>#1223: how long a check waits for a feed's first message that it reads.</summary>
    public int CheckFeedTimeoutMs { get; init; } = 3000;

    /// <summary>#1224: the longest a server-held session holds a value on a dead-man binding before neutral.</summary>
    public int MaxHoldMs { get; init; } = 5000;

    /// <summary>#1224: how long a server-held session waits for a call before it closes, sending neutral.</summary>
    public int SessionIdleMs { get; init; } = 60000;

    /// <summary>
    /// #1211: whether a take on a target another session of this host operates
    /// is refused (<see cref="ControlTakePolicy.OnePerTarget"/>, the default) or
    /// allowed (<see cref="ControlTakePolicy.Shared"/>).
    /// </summary>
    public ControlTakePolicy TakePolicy { get; init; } = ControlTakePolicy.OnePerTarget;

    /// <summary>The configured <c>TakePolicy</c> by name; absent is <see cref="ControlTakePolicy.OnePerTarget"/>.</summary>
    /// <exception cref="ArgumentException">Not one of the policy names, naming the key and the allowed values.</exception>
    public static ControlTakePolicy ParseTakePolicy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ControlTakePolicy.OnePerTarget;
        if (!int.TryParse(value, out _) && Enum.TryParse<ControlTakePolicy>(value, ignoreCase: true, out var policy) && Enum.IsDefined(policy))
            return policy;
        throw new ArgumentException(
            $"{Section}:TakePolicy is '{value}'; it must be one of {string.Join(", ", Enum.GetNames<ControlTakePolicy>())}.");
    }

    /// <summary>Throws when the timing cannot work: a heartbeat that does not come before the dead man fires.</summary>
    /// <exception cref="ArgumentException">A value is not positive, or the heartbeat is not below the dead man.</exception>
    public ControlOptions Validate()
    {
        if (DeadManMs <= 0 || HeartbeatMs <= 0 || SendIntervalMs <= 0 || RouteFixTimeoutMs <= 0 || RouteProgressMs <= 0 || CheckFeedTimeoutMs <= 0
            || MaxHoldMs <= 0 || SessionIdleMs <= 0)
            throw new ArgumentException($"{Section}: DeadManMs, HeartbeatMs, SendIntervalMs, RouteFixTimeoutMs, RouteProgressMs, CheckFeedTimeoutMs, MaxHoldMs and SessionIdleMs must be positive.");
        if (HeartbeatMs >= DeadManMs)
        {
            throw new ArgumentException(
                $"{Section}:HeartbeatMs ({HeartbeatMs}) must be below {Section}:DeadManMs ({DeadManMs}), or every pause between heartbeats fires the dead man.");
        }
        return this;
    }
}

/// <summary>#1211: what a take on a target another session of this host operates gets.</summary>
public enum ControlTakePolicy
{
    /// <summary>Refused: one operator per target. Other targets, other axes included, stay free.</summary>
    OnePerTarget,

    /// <summary>Allowed: any number of sessions take control, the same target included.</summary>
    Shared,
}
