// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.LearnedMethods;

/// <summary>The handler behind <c>ForgetLearnedMethod</c>.</summary>
internal static class LearnedMethodsRpc
{
    /// <summary>
    /// Forget the request's method in the plugin that learned it, inside the
    /// request's workspace.
    /// </summary>
    public static async Task<ForgetLearnedMethodResponse> ForgetAsync(
        IEnumerable<IBowireProtocol> protocols, ForgetLearnedMethodRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(protocols);
        ArgumentNullException.ThrowIfNull(request);

        foreach (var (field, value) in (ReadOnlySpan<(string, string)>)
                 [("protocol", request.Protocol), ("server_url", request.ServerUrl),
                  ("service", request.Service), ("method", request.Method),
                  ("workspace_id", request.WorkspaceId)])
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new RpcException(new Status(StatusCode.InvalidArgument, $"{field} is required."));
        }

        var scope = WorkspaceScopeQuery.Validate(request.WorkspaceId, request.StorageRoot);
        if (scope.Error is { } error)
            throw new RpcException(new Status(StatusCode.InvalidArgument, error));

        var protocol = protocols.FirstOrDefault(p => string.Equals(p.Id, request.Protocol, StringComparison.Ordinal))
            ?? throw new RpcException(new Status(StatusCode.NotFound, $"Protocol '{request.Protocol}' is not loaded."));
        if (protocol is not IBowireLearnedMethods learned)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition,
                $"Protocol '{request.Protocol}' does not learn methods from traffic."));
        }

        bool forgotten;
        using (BowirePluginSettingsScope.Enter(scope.WorkspaceId, scope.StorageRoot))
        {
            forgotten = await learned.ForgetLearnedMethodAsync(
                request.ServerUrl, request.Service, request.Method, ct).ConfigureAwait(false);
        }

        if (!forgotten)
        {
            throw new RpcException(new Status(StatusCode.NotFound,
                $"'{request.Service}/{request.Method}' was not learned on {request.ServerUrl}."));
        }
        return new ForgetLearnedMethodResponse();
    }
}
