// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// The live operation sessions of this host. One session per target: a second
/// panel that binds an axis another panel drives is refused, so two tabs
/// never fight over it. On host shutdown every session sends its neutral
/// values before the server stops.
/// </summary>
internal sealed class OperateSessions : IHostedLifecycleService
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, OperateSession> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<OperateSession> _live = [];
    /// <summary>True once the host stops: the shutdown neutral is final, no operation starts again.</summary>
    public bool Stopping { get; private set; }

    /// <summary>Claims every target of <paramref name="session"/>, or none.</summary>
    /// <returns>Null when claimed; otherwise the first target another session drives.</returns>
    public string? TryClaim(OperateSession session)
    {
        var targets = session.Targets();
        lock (_lock)
        {
            foreach (var target in targets)
            {
                if (_owners.TryGetValue(target, out var owner) && !ReferenceEquals(owner, session)) return target;
            }
            foreach (var target in targets) _owners[target] = session;
            _live.Add(session);
            return null;
        }
    }

    public void Release(OperateSession session)
    {
        lock (_lock)
        {
            foreach (var key in _owners.Where(o => ReferenceEquals(o.Value, session)).Select(o => o.Key).ToList())
                _owners.Remove(key);
            _live.Remove(session);
        }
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
