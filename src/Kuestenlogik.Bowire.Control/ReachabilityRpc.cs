// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Control;

/// <summary>#1215: whether the target and its services are there, on the control service.</summary>
internal static class ReachabilityRpc
{
    /// <summary>The one look of <c>GetReachability</c>.</summary>
    public static async Task<ControlReachability> GetAsync(GetReachabilityRequest request,
        BowireInvocationPipeline pipeline, string? defaultServerUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pipeline);
        var serverUrl = string.IsNullOrEmpty(request.ServerUrl) ? defaultServerUrl ?? "" : request.ServerUrl;
        var protocol = string.IsNullOrEmpty(request.Protocol) ? OperateRpc.SchemeProtocol(serverUrl) : request.Protocol;
        var reachability = await pipeline.GetReachabilityAsync(serverUrl, protocol, [.. request.Services], ct).ConfigureAwait(false);
        return ToMessage(reachability);
    }

    /// <summary>The wire form of <paramref name="reachability"/>.</summary>
    public static ControlReachability ToMessage(BowireReachability reachability)
    {
        ArgumentNullException.ThrowIfNull(reachability);
        var message = new ControlReachability { Target = Text(reachability.Target), Reason = reachability.Reason };
        message.Services.AddRange(reachability.Services.Select(s =>
            new ControlServiceReachability { Service = s.Service, State = Text(s.State), Reason = s.Reason }));
        return message;
    }

    /// <summary>A state as the wire names it.</summary>
    public static string Text(BowireReachabilityState state) => state switch
    {
        BowireReachabilityState.Reachable => "reachable",
        BowireReachabilityState.Unreachable => "unreachable",
        _ => "unknown",
    };
}
