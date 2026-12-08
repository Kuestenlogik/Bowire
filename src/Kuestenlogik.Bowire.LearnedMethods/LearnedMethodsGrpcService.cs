// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.LearnedMethods;

/// <summary>The LearnedMethods gRPC service over the host's protocol registry.</summary>
internal sealed partial class LearnedMethodsGrpcService(ILogger<LearnedMethodsGrpcService> logger)
    : V1.LearnedMethods.LearnedMethodsBase
{
    public override async Task<ForgetLearnedMethodResponse> ForgetLearnedMethod(
        ForgetLearnedMethodRequest request, ServerCallContext context)
    {
        var response = await LearnedMethodsRpc.ForgetAsync(
            BowireEndpointHelpers.GetRegistry().Protocols, request, context.CancellationToken).ConfigureAwait(false);
        LogForgotten(logger, request.Protocol, request.Service, request.Method, request.ServerUrl, request.WorkspaceId);
        return response;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Forgot learned method {Protocol} {Service}/{Method} on {ServerUrl} in workspace {WorkspaceId}")]
    private static partial void LogForgotten(
        ILogger logger, string protocol, string service, string method, string serverUrl, string workspaceId);
}
