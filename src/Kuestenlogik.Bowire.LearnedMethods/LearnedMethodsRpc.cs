// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.LearnedMethods;

/// <summary>
/// The handler behind <c>ForgetLearnedMethod</c>. The gRPC service, the
/// <c>bowire.learned.forget</c> MCP tool and <c>bowire forget</c> all call it,
/// so they check, fail and log alike (#1154).
/// </summary>
public static partial class LearnedMethodsRpc
{
    /// <summary>
    /// Forget the request's method in the plugin that learned it, inside the
    /// request's workspace.
    /// </summary>
    /// <param name="protocols">The loaded protocol plugins.</param>
    /// <param name="request">What to forget, and in which workspace.</param>
    /// <param name="logger">Receives the line that records a forgotten method.</param>
    /// <param name="ct">Cancels the plugin's work.</param>
    /// <returns>The empty response.</returns>
    /// <exception cref="RpcException">
    /// <c>INVALID_ARGUMENT</c> for a missing field or a workspace scope this
    /// host will not act on; <c>NOT_FOUND</c> when the protocol is not loaded
    /// or the method was not learned on that URL; <c>FAILED_PRECONDITION</c>
    /// when the protocol does not learn methods.
    /// </exception>
    public static async Task<ForgetLearnedMethodResponse> ForgetAsync(
        IEnumerable<IBowireProtocol> protocols, ForgetLearnedMethodRequest request, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(protocols);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(logger);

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
        LogForgotten(logger, request.Protocol, request.Service, request.Method, request.ServerUrl, request.WorkspaceId);
        return new ForgetLearnedMethodResponse();
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Forgot learned method {Protocol} {Service}/{Method} on {ServerUrl} in workspace {WorkspaceId}")]
    private static partial void LogForgotten(
        ILogger logger, string protocol, string service, string method, string serverUrl, string workspaceId);
}
