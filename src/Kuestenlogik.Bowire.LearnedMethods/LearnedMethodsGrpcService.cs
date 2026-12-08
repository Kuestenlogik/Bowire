// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.LearnedMethods;

/// <summary>The LearnedMethods gRPC service over the host's protocol registry.</summary>
internal sealed class LearnedMethodsGrpcService(ILogger<LearnedMethodsGrpcService> logger)
    : V1.LearnedMethods.LearnedMethodsBase
{
    public override Task<ForgetLearnedMethodResponse> ForgetLearnedMethod(
        ForgetLearnedMethodRequest request, ServerCallContext context)
        => LearnedMethodsRpc.ForgetAsync(
            BowireEndpointHelpers.GetRegistry().Protocols, request, logger, context.CancellationToken);
}
