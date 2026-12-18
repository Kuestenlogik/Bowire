// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The live operation sessions of this host. #1211: a session claims its
/// targets when it takes control and frees them when control ends; under
/// <see cref="ControlTakePolicy.OnePerTarget"/> a take on a target another
/// session holds is refused. On host shutdown every session sends its
/// neutral values before the server stops.
/// </summary>
/// <remarks>
/// This is no lock at the target: a pub/sub target takes inputs from anyone
/// allowed to publish. It keeps the sessions of this host from steering one
/// target against each other.
/// </remarks>
internal sealed class OperateSessions(ControlTakePolicy policy = ControlTakePolicy.OnePerTarget) : IHostedLifecycleService
{
    private readonly Lock _lock = new();
    private readonly Dictionary<OperateSession, IReadOnlyList<string>> _claims = [];
    private readonly HashSet<OperateSession> _live = [];
    // Completed and replaced at each change of the claims: a watch waits on it, never polls.
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>True once the host stops: the shutdown neutral is final, no operation starts again.</summary>
    public bool Stopping { get; private set; }

    /// <summary>What a take on a target another session holds gets.</summary>
    public ControlTakePolicy Policy => policy;

    /// <summary>A session that is open: it gets the shutdown neutral.</summary>
    public void Join(OperateSession session)
    {
        lock (_lock) _live.Add(session);
    }

    /// <summary>A session that ended: no shutdown neutral, no claims.</summary>
    public void Leave(OperateSession session)
    {
        lock (_lock)
        {
            _live.Remove(session);
            if (_claims.Remove(session)) Changed();
        }
    }

    /// <summary>
    /// #1211: the sessions in control of <paramref name="serverUrl"/> now, and a
    /// task that completes at the next change of any claim.
    /// </summary>
    public (IReadOnlyList<OperateSession> Holders, Task Changed) Operators(string serverUrl)
    {
        lock (_lock)
        {
            return ([.. _claims.Keys.Where(s => string.Equals(s.ServerUrl, serverUrl, StringComparison.Ordinal))], _changed.Task);
        }
    }

    /// <summary>#1241: what a holder shows changed (an assistant's route or values): the watches hear of it.</summary>
    public void Touched()
    {
        lock (_lock) Changed();
    }

    /// <summary>Under the lock: wakes every watch waiting for a change.</summary>
    private void Changed()
    {
        var changed = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        changed.TrySetResult();
    }

    /// <summary>Claims every target of <paramref name="session"/>, or none.</summary>
    /// <returns>Null when claimed; otherwise why the take is refused.</returns>
    public string? TryClaim(OperateSession session)
    {
        var targets = session.Targets();
        lock (_lock)
        {
            if (policy == ControlTakePolicy.OnePerTarget)
            {
                foreach (var (other, held) in _claims)
                {
                    if (ReferenceEquals(other, session)) continue;
                    var shared = held.FirstOrDefault(h => targets.Any(t => Overlap(h, t)));
                    if (shared is not null)
                        return $"Another session on this host operates {Describe(shared)}. Take control there, or wait until it releases.";
                }
            }
            var known = _claims.ContainsKey(session);
            _claims[session] = targets;
            if (!known) Changed();
            return null;
        }
    }

    /// <summary>#1211: the other sessions holding a target <paramref name="session"/> would claim.</summary>
    public IReadOnlyList<OperateSession> Holding(OperateSession session)
    {
        var targets = session.Targets();
        lock (_lock)
        {
            return [.. _claims.Where(c => !ReferenceEquals(c.Key, session) && c.Value.Any(h => targets.Any(t => Overlap(h, t)))).Select(c => c.Key)];
        }
    }

    /// <summary>Frees the targets of <paramref name="session"/>: its control ended.</summary>
    public void Release(OperateSession session)
    {
        lock (_lock)
        {
            if (_claims.Remove(session)) Changed();
        }
    }

    /// <summary>#1223: those of <paramref name="targets"/> some session of this host holds now.</summary>
    public IReadOnlyList<string> Held(IReadOnlyCollection<string> targets)
    {
        lock (_lock)
        {
            return [.. targets.Where(t => _claims.Values.Any(held => held.Any(h => Overlap(h, t))))];
        }
    }

    /// <summary>A target key as people read it: service, method and the key value, without the server.</summary>
    internal static string Describe(string target)
    {
        var parts = target.Split('\u001f');
        return string.Join(' ', parts.Skip(1).Where(p => p.Length > 0 && p != OperateSession.WholeMethod));
    }

    /// <summary>
    /// #1191: whether two targets (<see cref="OperateSession.TargetOf"/>) are
    /// one: the same server, service and method, and the same key, or one of
    /// them drives the whole method.
    /// </summary>
    internal static bool Overlap(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        var x = a.Split('\u001f');
        var y = b.Split('\u001f');
        if (x.Length != 4 || y.Length != 4) return false;
        for (var i = 0; i < 3; i++)
            if (!string.Equals(x[i], y[i], StringComparison.Ordinal)) return false;
        return x[3] == OperateSession.WholeMethod || y[3] == OperateSession.WholeMethod;
    }

    /// <summary>Runs before the server stops: every live session sends neutral.</summary>
    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        List<OperateSession> live;
        lock (_lock)
        {
            Stopping = true;
            live = [.. _live];
        }
        return Task.WhenAll(live.Select(s => s.NeutraliseAsync("shutdown"))).WaitAsync(cancellationToken);
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
