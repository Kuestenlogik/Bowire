// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kuestenlogik.Bowire.SecretSources;

/// <summary>Registers gRPC with JSON transcoding for the SecretSources service.</summary>
public sealed class BowireSecretSourcesServiceContribution : IBowireServiceContribution
{
    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        // Idempotent, as for LearnedMethods: a host that runs gRPC of its own
        // keeps its options; transcoding only adds the HTTP routes.
        services.AddGrpc().AddJsonTranscoding();
        services.TryAddSingleton<InstalledSecretSources>();
    }
}

/// <summary>
/// Maps the SecretSources service inside the workbench's route group, behind
/// the same base path and auth gate as every other Bowire endpoint.
/// </summary>
public sealed class BowireSecretSourcesEndpointContribution : IBowireEndpointContribution
{
    /// <inheritdoc />
    public string? FeatureId => "secret-sources";

    /// <inheritdoc />
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var group = string.IsNullOrEmpty(basePath) ? endpoints : endpoints.MapGroup(basePath);
        group.MapGrpcService<SecretSourcesGrpcService>();
    }
}

/// <summary>
/// Tells the workbench the service is there: it resolves secret references
/// only in a host that maps it.
/// </summary>
public sealed class BowireSecretSourcesModuleContribution : IBowireModuleContribution
{
    /// <inheritdoc />
    public string Id => "secret-sources";

    /// <inheritdoc />
    public string DisplayName => "Secret sources";

    /// <inheritdoc />
    public string Description
        => "Resolve {{vault.…}} and other secret-store references just before a send; the values never reach a workspace file, an export or a recording.";
}
