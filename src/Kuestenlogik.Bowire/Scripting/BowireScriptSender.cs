// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Scripting;

/// <summary>
/// #1111 — <c>ctx.sendRequest</c> on the server side: the request goes to the
/// protocol plugin it names, the way <c>bowire call</c> and <c>bowire test</c>
/// invoke (a request by URL is an ad-hoc call of the REST plugin).
/// </summary>
public static class BowireScriptSender
{
    /// <summary>A sender that invokes through <paramref name="registry"/>'s plugins.</summary>
    public static Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>> Through(
        BowireProtocolRegistry registry, Microsoft.Extensions.Configuration.IConfiguration? configuration)
        => Through(registry, BowireInvocationPipeline.ServicesFor(configuration));

    /// <summary>
    /// A sender that invokes through <paramref name="registry"/>'s plugins with
    /// the caller's services (configuration, telemetry), as the MCP server has them.
    /// </summary>
    public static Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>> Through(
        BowireProtocolRegistry registry, IServiceProvider? services = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return async (request, ct) =>
        {
            var plugin = registry.Protocols.FirstOrDefault(p =>
                string.Equals(p.Id, request.Protocol, StringComparison.OrdinalIgnoreCase));
            if (plugin is null)
                return new BowireScriptSendResponse { Error = $"no protocol plugin '{request.Protocol}' is loaded" };

            var metadata = request.Headers.Count == 0 ? null : new Dictionary<string, string>(request.Headers, StringComparer.Ordinal);
            var started = Stopwatch.GetTimestamp();
            try
            {
                var outcome = await BowireInvocationPipeline.ForLocal(registry, services).InvokeAsync(
                    new BowireInvocation(request.ServerUrl, plugin.Id, request.Service, request.Method, [request.Body], metadata),
                    ct).ConfigureAwait(false);
                var result = outcome.Result;
                return new BowireScriptSendResponse
                {
                    Status = result.Status,
                    Body = result.Response,
                    Headers = result.Metadata,
                    DurationMs = result.DurationMs > 0 ? result.DurationMs : (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                };
            }
            // The pipeline wraps what the plugin throws; the script sees it as the request's failure.
            catch (BowireInvocationException ex) when (ex.Failure != BowireInvocationFailure.Canceled)
            {
                return new BowireScriptSendResponse { Error = ex.Message };
            }
        };
    }
}
