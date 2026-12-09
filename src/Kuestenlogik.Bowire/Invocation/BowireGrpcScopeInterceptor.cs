// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Grpc.Core;
using Grpc.Core.Interceptors;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// What the workbench route group's endpoint filter does for minimal-API
/// routes, for Bowire's own gRPC services — group filters do not run for gRPC
/// endpoints: the baseline response headers (#625), and the workspace named by
/// <c>?workspaceId=</c> as the plugin-settings scope for the rest of the call
/// (#640). Registered only for Bowire's services, never host-wide, so an
/// embedded host's own gRPC services are untouched.
/// </summary>
internal sealed class BowireGrpcScopeInterceptor : Interceptor
{
    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using (Enter(context))
        {
            return await continuation(request, context).ConfigureAwait(false);
        }
    }

    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using (Enter(context))
        {
            await continuation(request, responseStream, context).ConfigureAwait(false);
        }
    }

    public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        ArgumentNullException.ThrowIfNull(continuation);
        using (Enter(context))
        {
            await continuation(requestStream, responseStream, context).ConfigureAwait(false);
        }
    }

    private static IDisposable Enter(ServerCallContext context)
    {
        var http = context.GetHttpContext();
        BowireResponseHeaders.ApplyBaseline(http.Response);
        var scope = WorkspaceScopeQuery.From(http);
        return BowirePluginSettingsScope.Enter(scope.WorkspaceId, scope.StorageRoot);
    }
}
