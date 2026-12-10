// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// #1169 — one call's deadline: a token that ends at the deadline or when the
/// caller goes away, the instant the plugin is told, and whether it was the
/// deadline that ended the call. Without a deadline the token is the caller's.
/// </summary>
internal sealed class BowireCallDeadline : IDisposable
{
    // The longest delay a CancellationTokenSource timer takes.
    private static readonly TimeSpan s_longest = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    private readonly CancellationToken _caller;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource? _timer;
    private readonly CancellationTokenSource? _linked;

    private BowireCallDeadline(TimeSpan? duration, TimeProvider clock, CancellationToken caller)
    {
        _caller = caller;
        _clock = clock;
        Duration = duration;
        if (duration is not { } d)
        {
            Token = caller;
            return;
        }
        ExpiresAt = clock.GetUtcNow() + d;
        _timer = new CancellationTokenSource(d, clock);
        _linked = CancellationTokenSource.CreateLinkedTokenSource(caller, _timer.Token);
        Token = _linked.Token;
    }

    /// <summary>
    /// Starts the deadline of a call. Throws <see cref="BowireInvocationFailure.InvalidInput"/>
    /// for a deadline that is not positive or longer than a timer can hold.
    /// </summary>
    public static BowireCallDeadline Start(TimeSpan? duration, TimeProvider clock, CancellationToken caller)
    {
        if (duration is { } d && (d <= TimeSpan.Zero || d > s_longest))
        {
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput,
                $"A deadline must be positive and at most {s_longest.TotalDays.ToString("0.#", CultureInfo.InvariantCulture)} days; got {Format(d)}.");
        }
        return new BowireCallDeadline(duration, clock, caller);
    }

    /// <summary>The token the plugin gets: the deadline's, linked to the caller's.</summary>
    public CancellationToken Token { get; }

    /// <summary>The deadline as given, or null.</summary>
    public TimeSpan? Duration { get; }

    /// <summary>When the deadline expires, or null.</summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>
    /// Whether the deadline has passed while the caller is still there. The
    /// clock counts as well as the timer: a plugin whose transport has its own
    /// deadline timer (gRPC) can end the call a moment before ours fires.
    /// </summary>
    public bool Expired
        => ExpiresAt is { } at
            && !_caller.IsCancellationRequested
            && (_timer!.IsCancellationRequested || _clock.GetUtcNow() >= at);

    /// <summary><paramref name="metadata"/> with the expiry instant for the plugin (<see cref="BowireMetadataKeys.Deadline"/>).</summary>
    public Dictionary<string, string>? Stamp(Dictionary<string, string>? metadata)
    {
        if (ExpiresAt is not { } at) return metadata;
        var result = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        result[BowireMetadataKeys.Deadline] = at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        return result;
    }

    /// <summary>The failure an expired deadline ends the call with; <paramref name="details"/> gains the deadline.</summary>
    public BowireInvocationException Exceeded(
        string service, string method, Dictionary<string, string> details, Exception? inner = null)
    {
        ArgumentNullException.ThrowIfNull(details);
        var deadline = Format(Duration ?? TimeSpan.Zero);
        details["deadline"] = deadline;
        return new BowireInvocationException(BowireInvocationFailure.DeadlineExceeded,
            $"Deadline exceeded: {service}.{method} did not finish within {deadline}.", details, inner);
    }

    /// <summary>A duration as proto JSON writes one: seconds with a fraction, <c>1.5s</c>.</summary>
    internal static string Format(TimeSpan duration)
        => duration.TotalSeconds.ToString("0.#########", CultureInfo.InvariantCulture) + "s";

    /// <inheritdoc />
    public void Dispose()
    {
        _linked?.Dispose();
        _timer?.Dispose();
    }
}
