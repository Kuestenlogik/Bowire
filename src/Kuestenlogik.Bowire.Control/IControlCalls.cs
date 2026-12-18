// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1226: the control rpcs a command or a tool calls, whichever way it reaches
/// them: the CLI and MCP through a host's HTTP forms
/// (<see cref="Cli.ControlClient"/>), the assistant in the host with its
/// caller (<see cref="ControlLocalCalls"/>). Each method is one rpc, with its
/// rights, audit and errors.
/// </summary>
internal interface IControlCalls
{
    Task<ListPresetsResponse> ListPresetsAsync(string? pageToken, CancellationToken ct);

    Task<Cockpit> GetCockpitAsync(string name, string? workspaceId, CancellationToken ct);

    Task<ControlDefault> GetDefaultAsync(string? workspaceId, CancellationToken ct);

    Task<CheckCockpitResponse> CheckAsync(CheckCockpitRequest request, CancellationToken ct);

    Task<ControlSession> OpenSessionAsync(OpenSessionRequest request, CancellationToken ct);

    Task<ControlSession> GetSessionAsync(string id, CancellationToken ct);

    Task<TakeSessionResponse> TakeSessionAsync(string id, bool takeOver, CancellationToken ct);

    Task<SetSessionResponse> SetSessionAsync(string id, string bindingId, double value, int holdMs, CancellationToken ct);

    Task<ControlSession> ReleaseSessionAsync(string id, CancellationToken ct);

    Task<ControlSession> FlySessionAsync(string id, FlySessionRequest request, CancellationToken ct);

    Task<ControlSession> PauseSessionAsync(string id, CancellationToken ct);

    Task<ControlSession> ResumeSessionAsync(string id, CancellationToken ct);

    Task<ControlSession> AbortSessionAsync(string id, string? element, CancellationToken ct);

    Task<CloseSessionResponse> CloseSessionAsync(string id, CancellationToken ct);
}
