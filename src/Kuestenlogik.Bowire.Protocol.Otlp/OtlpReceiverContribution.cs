// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Kuestenlogik.Bowire.Protocol.Otlp;

/// <summary>
/// #1052 — the OTLP receiver wherever the plugin is loaded: the workbench
/// host maps <c>{basePath}/otlp/v1/traces</c> (and <c>/metrics</c>,
/// <c>/logs</c>), so an exporter pointed at
/// <c>http://localhost:5080/otlp</c> reaches it without the host wiring
/// anything, behind the workbench's own authentication. A host that mounts
/// the receiver itself (<see cref="OtlpReceiverEndpoints.MapBowireOtlpReceiver"/>)
/// keeps its own path; this one sits beside it under <c>/otlp</c>.
/// </summary>
public sealed class OtlpReceiverContribution : IBowireEndpointContribution
{
    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        Map(endpoints, $"{basePath}/otlp/v1/traces", OtlpSignalKind.Traces);
        Map(endpoints, $"{basePath}/otlp/v1/metrics", OtlpSignalKind.Metrics);
        Map(endpoints, $"{basePath}/otlp/v1/logs", OtlpSignalKind.Logs);
    }

    private static void Map(IEndpointRouteBuilder endpoints, string path, OtlpSignalKind kind) =>
        endpoints.MapPost(path, (Func<HttpContext, Task<IResult>>)(ctx =>
                OtlpReceiverEndpoints.HandleAsync(ctx, OtlpEnvelopeStore.For(ctx.RequestServices), kind)))
            .ExcludeFromDescription();
}
