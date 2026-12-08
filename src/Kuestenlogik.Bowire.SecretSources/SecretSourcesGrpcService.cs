// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Kuestenlogik.Bowire.Secrets;
using Kuestenlogik.Bowire.SecretSources.V1;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.SecretSources;

/// <summary>
/// The installed secret sources of this process, found once on first use:
/// standalone, the plugin loader has put the packages in place by then.
/// </summary>
internal sealed class InstalledSecretSources
{
    private readonly Lazy<IReadOnlyDictionary<string, IBowireSecretSource>> _sources;

    public InstalledSecretSources(ILogger<InstalledSecretSources> logger)
        => _sources = new(() => BowireSecretSourceRegistry.Discover(logger));

    public IReadOnlyDictionary<string, IBowireSecretSource> Sources => _sources.Value;
}

/// <summary>The SecretSources gRPC service.</summary>
/// <remarks>
/// A resolver per call: the workbench caches what it fetched for its session
/// and asks again after a reload, so a rotated secret is read fresh then.
/// </remarks>
internal sealed class SecretSourcesGrpcService(InstalledSecretSources installed, ILogger<SecretSourcesGrpcService> logger)
    : V1.SecretSources.SecretSourcesBase
{
    public override Task<ListSecretSourcesResponse> ListSecretSources(ListSecretSourcesRequest request, ServerCallContext context)
        => Task.FromResult(SecretSourcesRpc.List(installed.Sources, request));

    public override Task<ResolveSecretsResponse> ResolveSecrets(ResolveSecretsRequest request, ServerCallContext context)
        => SecretSourcesRpc.ResolveAsync(new BowireSecretResolver(installed.Sources), request, logger, context.CancellationToken);
}
