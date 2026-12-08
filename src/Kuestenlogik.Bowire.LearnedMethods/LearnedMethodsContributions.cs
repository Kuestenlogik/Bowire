// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.LearnedMethods;

/// <summary>Registers gRPC with JSON transcoding for the LearnedMethods service.</summary>
public sealed class BowireLearnedMethodsServiceContribution : IBowireServiceContribution
{
    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Idempotent, as for ManualEntry: a host that runs gRPC of its own
        // keeps its options; transcoding only adds the HTTP routes.
        services.AddGrpc().AddJsonTranscoding();
    }
}

/// <summary>
/// Maps the LearnedMethods service inside the workbench's route group, behind
/// the same base path and auth gate as every other Bowire endpoint.
/// </summary>
public sealed class BowireLearnedMethodsEndpointContribution : IBowireEndpointContribution
{
    /// <inheritdoc />
    public string? FeatureId => "learned-methods";

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = string.IsNullOrEmpty(basePath) ? endpoints : endpoints.MapGroup(basePath);
        group.MapGrpcService<LearnedMethodsGrpcService>();
    }
}
