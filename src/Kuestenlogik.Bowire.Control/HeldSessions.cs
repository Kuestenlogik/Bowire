// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Google.Rpc;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1224: the server-held sessions of this host, by id. A session belongs to the
/// user who opened it: another user's call on it is refused. When the host
/// stops, every one closes (their neutral has gone out with the panel's
/// sessions, in <see cref="OperateSessions"/>).
/// </summary>
/// <param name="services">The host's root services: a held session outlives the request that opened it.</param>
internal sealed class HeldSessions(IServiceProvider services) : IHostedService
{
    private readonly Lock _lock = new();
    private readonly SortedDictionary<string, HeldSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>The services a held session's pipeline resolves from, after its request has ended.</summary>
    public IServiceProvider Services => services;

    /// <summary>
    /// Holds the session <paramref name="create"/> makes, handing it the callback
    /// that drops it when it closes. It is found once it is open.
    /// </summary>
    public HeldSession Create(Func<Action<HeldSession>, HeldSession> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        var session = create(Remove);
        lock (_lock) _sessions[session.Id] = session;
        return session;
    }

    /// <summary>A session that closed: it is no longer found.</summary>
    public void Remove(HeldSession session)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(session.Id, out var known) && ReferenceEquals(known, session)) _sessions.Remove(session.Id);
        }
    }

    /// <summary>The session <paramref name="id"/>, when <paramref name="caller"/> opened it.</summary>
    /// <exception cref="Grpc.Core.RpcException">NOT_FOUND for an id this host does not hold; PERMISSION_DENIED for another user's session.</exception>
    public HeldSession Get(string id, OperateOwner caller)
    {
        HeldSession? session;
        lock (_lock) _sessions.TryGetValue(id ?? "", out session);
        if (session is not { IsOpen: true })
            throw ControlStatus.Error(Code.NotFound, "CONTROL_SESSION_NOT_FOUND", $"No control session '{id}' on this host; it may have closed.", ("session", id ?? ""));
        if (session.Owner.Subject != caller.Subject)
            throw ControlStatus.Error(Code.PermissionDenied, "CONTROL_SESSION_NOT_YOURS", "This control session belongs to another user.", ("session", id ?? ""));
        return session;
    }

    /// <summary><paramref name="caller"/>'s sessions after <paramref name="after"/>, by id.</summary>
    public IReadOnlyList<HeldSession> Of(OperateOwner caller, string? after, int take)
    {
        lock (_lock)
        {
            return [.. _sessions.Values
                .Where(s => s.IsOpen && s.Owner.Subject == caller.Subject && (after is null || string.CompareOrdinal(s.Id, after) > 0))
                .Take(take)];
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The host stops: every held session closes.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        HeldSession[] all;
        lock (_lock) all = [.. _sessions.Values];
        await Task.WhenAll(all.Select(s => s.DisposeAsync().AsTask())).WaitAsync(cancellationToken).ConfigureAwait(false);
    }
}
