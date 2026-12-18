// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1226: the control rpcs in the host, for the caller of <paramref name="http"/>:
/// what the gRPC service runs for a call, and what the assistant's tools run for
/// the person chatting. Rights, audit and errors are the rpc's: a failure is an
/// <see cref="RpcException"/>.
/// </summary>
/// <param name="services">The host's services.</param>
/// <param name="http">The request whose caller acts: its user, target policy and audit.</param>
/// <param name="assistant">#1241: the calls are the workbench assistant's: the sessions it opens are marked as its own.</param>
internal sealed class ControlLocalCalls(IServiceProvider services, HttpContext http, bool assistant = false) : IControlCalls
{
    private BowireOptions Options => services.GetService<BowireHostRegistry>()?.Options ?? new BowireOptions();

    private IEnumerable<IBowireProtocol> Protocols
        => (services.GetService<BowireHostRegistry>()?.Registry ?? BowireEndpointHelpers.GetRegistry()).Protocols;

    private string DefaultServerUrl => BowireEndpointHelpers.ResolveServerUrl(Options, http.Request);

    public ListPresetsResponse ListPresets(ListPresetsRequest request) => ControlRpc.ListPresets(Protocols, request);

    public async Task<CheckCockpitResponse> CheckCockpitAsync(CheckCockpitRequest request, CancellationToken ct)
    {
        try
        {
            return await CheckRpc.RunAsync(request, BowireInvocationPipeline.ForRequest(Options, http), DefaultServerUrl,
                services.GetService<OperateSessions>(), services.GetRequiredService<ControlOptions>(),
                services.GetService<TimeProvider>() ?? TimeProvider.System, ct).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    public async Task<ControlSession> OpenSessionAsync(OpenSessionRequest request, CancellationToken ct)
    {
        var options = Options;
        var held = SessionContext();
        // The session outlives this request: its pipeline takes the host's services, with this caller's target policy.
        var pipeline = new BowireInvocationPipeline(services.GetService<BowireHostRegistry>()?.Registry ?? BowireEndpointHelpers.GetRegistry(),
            options, Kuestenlogik.Bowire.Net.BowireTargetPolicy.For(options, http.Request), held.Held.Services);
        try
        {
            return await SessionRpc.OpenAsync(request, held, pipeline, Protocols, DefaultServerUrl, ct).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            throw InvokeStatus.ToRpcException(ex);
        }
    }

    public SessionRpc.Context SessionContext()
        => new(services.GetRequiredService<HeldSessions>(), services.GetRequiredService<OperateSessions>(),
            services.GetRequiredService<ControlOptions>(), services.GetService<TimeProvider>() ?? TimeProvider.System,
            OperateOwner.From(http), http.RequestServices.GetService<Kuestenlogik.Bowire.Auth.BowireAuditLog>(), assistant);

    // ---- IControlCalls: the same rpcs, named as the tools call them.

    Task<ListPresetsResponse> IControlCalls.ListPresetsAsync(string? pageToken, CancellationToken ct)
        => Task.FromResult(ListPresets(new ListPresetsRequest { PageToken = pageToken ?? "" }));

    Task<Cockpit> IControlCalls.GetCockpitAsync(string name, string? workspaceId, CancellationToken ct)
        => Task.FromResult(ControlRpc.GetCockpit(new GetCockpitRequest { Name = name, WorkspaceId = workspaceId ?? "" }));

    Task<ControlDefault> IControlCalls.GetDefaultAsync(string? workspaceId, CancellationToken ct)
        => Task.FromResult(ControlRpc.GetDefault(new GetDefaultRequest { WorkspaceId = workspaceId ?? "" }));

    Task<CheckCockpitResponse> IControlCalls.CheckAsync(CheckCockpitRequest request, CancellationToken ct)
        => CheckCockpitAsync(request, ct);

    Task<ControlSession> IControlCalls.GetSessionAsync(string id, CancellationToken ct)
        => Task.FromResult(SessionRpc.Get(new GetSessionRequest { SessionId = id }, SessionContext()));

    Task<TakeSessionResponse> IControlCalls.TakeSessionAsync(string id, bool takeOver, CancellationToken ct)
        => SessionRpc.TakeAsync(new TakeSessionRequest { SessionId = id, TakeOver = takeOver }, SessionContext(), ct);

    Task<SetSessionResponse> IControlCalls.SetSessionAsync(string id, string bindingId, double value, int holdMs, CancellationToken ct)
        => SessionRpc.SetAsync(new SetSessionRequest { SessionId = id, BindingId = bindingId, Value = value, HoldMs = holdMs }, SessionContext());

    Task<ControlSession> IControlCalls.ReleaseSessionAsync(string id, CancellationToken ct)
        => SessionRpc.ReleaseAsync(new ReleaseSessionRequest { SessionId = id }, SessionContext());

    Task<ControlSession> IControlCalls.FlySessionAsync(string id, FlySessionRequest request, CancellationToken ct)
    {
        var copy = request.Clone();
        copy.SessionId = id;
        return Task.FromResult(SessionRpc.Fly(copy, SessionContext()));
    }

    Task<ControlSession> IControlCalls.PauseSessionAsync(string id, CancellationToken ct)
        => SessionRpc.PauseAsync(new PauseSessionRequest { SessionId = id }, SessionContext());

    Task<ControlSession> IControlCalls.ResumeSessionAsync(string id, CancellationToken ct)
        => Task.FromResult(SessionRpc.Resume(new ResumeSessionRequest { SessionId = id }, SessionContext()));

    Task<ControlSession> IControlCalls.AbortSessionAsync(string id, string? element, CancellationToken ct)
        => SessionRpc.AbortAsync(new AbortSessionRequest { SessionId = id, Element = element ?? "" }, SessionContext());

    Task<CloseSessionResponse> IControlCalls.CloseSessionAsync(string id, CancellationToken ct)
        => SessionRpc.CloseAsync(new CloseSessionRequest { SessionId = id }, SessionContext());
}
