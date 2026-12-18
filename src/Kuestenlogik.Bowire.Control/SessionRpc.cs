// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1224: the server-held session rpcs. Each call on a session counts as a sign
/// of life: the idle close waits another window.
/// </summary>
internal static class SessionRpc
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    /// <summary>What a server-held session's call needs from its host and caller.</summary>
    internal sealed record Context(
        HeldSessions Held,
        OperateSessions Sessions,
        ControlOptions Options,
        TimeProvider Time,
        OperateOwner Caller,
        Kuestenlogik.Bowire.Auth.BowireAuditLog? AuditLog,
        bool Assistant = false);

    /// <summary>Open a session on a saved cockpit, a preset, or the bindings and feeds given.</summary>
    /// <exception cref="Grpc.Core.RpcException">INVALID_ARGUMENT unless exactly one source is named; NOT_FOUND for an unknown cockpit or preset.</exception>
    /// <exception cref="BowireInvocationException">A binding that cannot work, a channel that does not open.</exception>
    public static async Task<ControlSession> OpenAsync(OpenSessionRequest request, Context context, BowireInvocationPipeline pipeline,
        IEnumerable<IBowireProtocol> protocols, string? defaultServerUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sources = (request.Cockpit.Length > 0 ? 1 : 0) + (request.PresetId.Length > 0 ? 1 : 0) + (request.Bindings.Count > 0 ? 1 : 0);
        if (sources != 1)
            throw ControlStatus.InvalidInput("Name exactly one of a saved cockpit, a preset, or the bindings.");

        string label;
        IEnumerable<ControlBinding> bindings;
        IEnumerable<ControlFeed> feeds;
        IEnumerable<ControlElement> elements;
        if (request.Cockpit.Length > 0)
        {
            var cockpit = ControlCockpitStore.Get(request.WorkspaceId, request.StorageRoot, request.Cockpit);
            (label, bindings, feeds, elements) = (cockpit.Name, cockpit.Bindings, cockpit.Feeds, cockpit.Elements);
        }
        else if (request.PresetId.Length > 0)
        {
            var preset = protocols
                .Where(p => request.PresetPluginId.Length == 0 || string.Equals(p.Id, request.PresetPluginId, StringComparison.Ordinal))
                .OfType<IBowireControlPresets>()
                .SelectMany(p => p.GetControlPresets())
                .FirstOrDefault(p => string.Equals(p.Id, request.PresetId, StringComparison.Ordinal))
                ?? throw ControlStatus.Error(Google.Rpc.Code.NotFound, "CONTROL_PRESET_NOT_FOUND",
                    $"No plugin offers the preset '{request.PresetId}'.", ("preset", request.PresetId));
            (label, bindings, feeds, elements) = (preset.Id, preset.Bindings.Select(ControlRpc.ToMessage),
                (preset.Feeds ?? []).Select(ControlRpc.ToMessage), preset.Elements.Select(ControlRpc.ToMessage));
        }
        else
        {
            (label, bindings, feeds, elements) = ("", request.Bindings, request.Feeds, request.Elements);
        }

        var serverUrl = string.IsNullOrEmpty(request.ServerUrl) ? defaultServerUrl ?? "" : request.ServerUrl;
        var protocol = string.IsNullOrEmpty(request.Protocol) ? OperateRpc.SchemeProtocol(serverUrl) : request.Protocol;
        // The registry holds the session from here; it is found only once open.
        var session = context.Held.Create(closed => new HeldSession([.. bindings.Select(ControlRpc.FromMessage)], [.. feeds], [.. elements],
            serverUrl, protocol, label, pipeline, context.Options, context.Time, context.Sessions, context.Caller, context.AuditLog, closed,
            context.Assistant));
        try
        {
            await session.OpenAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return session.ToMessage();
    }

    /// <summary>The caller's sessions by id; the token is the last id seen.</summary>
    public static ListSessionsResponse List(ListSessionsRequest request, Context context)
    {
        ArgumentNullException.ThrowIfNull(request);
        var size = request.PageSize <= 0 ? DefaultPageSize : Math.Min(request.PageSize, MaxPageSize);
        var page = context.Held.Of(context.Caller, string.IsNullOrEmpty(request.PageToken) ? null : request.PageToken, size + 1);
        var response = new ListSessionsResponse();
        response.Sessions.AddRange(page.Take(size).Select(s => s.ToMessage()));
        if (page.Count > size) response.NextPageToken = response.Sessions[^1].SessionId;
        return response;
    }

    public static ControlSession Get(GetSessionRequest request, Context context)
        => Touched(request.SessionId, context).ToMessage();

    public static async Task<TakeSessionResponse> TakeAsync(TakeSessionRequest request, Context context, CancellationToken ct)
    {
        var session = Touched(request.SessionId, context);
        var (taken, reason, held) = await session.TakeAsync(request.TakeOver, ct).ConfigureAwait(false);
        return new TakeSessionResponse { Taken = taken, Reason = reason, Held = held, Session = session.ToMessage() };
    }

    public static Task<SetSessionResponse> SetAsync(SetSessionRequest request, Context context)
        => Touched(request.SessionId, context).SetAsync(request.BindingId, request.Value, request.HoldMs);

    public static async Task<ControlSession> ReleaseAsync(ReleaseSessionRequest request, Context context)
    {
        var session = Touched(request.SessionId, context);
        await session.ReleaseAsync().ConfigureAwait(false);
        return session.ToMessage();
    }

    public static async Task<CloseSessionResponse> CloseAsync(CloseSessionRequest request, Context context)
    {
        await context.Held.Get(request.SessionId, context.Caller).CloseAsync("close").ConfigureAwait(false);
        return new CloseSessionResponse();
    }

    public static ControlSession Fly(FlySessionRequest request, Context context)
    {
        var session = Touched(request.SessionId, context);
        session.Fly(request.Element, request.Waypoints, request.Guidance);
        return session.ToMessage();
    }

    public static async Task<ControlSession> PauseAsync(PauseSessionRequest request, Context context)
    {
        var session = Touched(request.SessionId, context);
        await session.PauseAsync().ConfigureAwait(false);
        return session.ToMessage();
    }

    public static ControlSession Resume(ResumeSessionRequest request, Context context)
    {
        var session = Touched(request.SessionId, context);
        session.Resume();
        return session.ToMessage();
    }

    public static async Task<ControlSession> AbortAsync(AbortSessionRequest request, Context context)
    {
        var session = Touched(request.SessionId, context);
        await session.AbortAsync(request.Element).ConfigureAwait(false);
        return session.ToMessage();
    }

    private static HeldSession Touched(string id, Context context)
    {
        var session = context.Held.Get(id, context.Caller);
        session.Touch();
        return session;
    }
}
