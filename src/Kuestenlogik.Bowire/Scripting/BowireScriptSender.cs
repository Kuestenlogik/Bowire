// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;

namespace Kuestenlogik.Bowire.Scripting;

/// <summary>
/// #1111 — <c>ctx.sendRequest</c> on the server side: the request goes to the
/// protocol plugin it names, the way <c>bowire call</c> and <c>bowire test</c>
/// invoke (a request by URL is an ad-hoc call of the REST plugin).
/// </summary>
public static class BowireScriptSender
{
    /// <summary>A sender that invokes through <paramref name="registry"/>'s plugins.</summary>
    public static Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>> Through(BowireProtocolRegistry registry)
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
                var result = await plugin.InvokeAsync(request.ServerUrl, request.Service, request.Method,
                    [request.Body], showInternalServices: false, metadata, ct).ConfigureAwait(false);
                return new BowireScriptSendResponse
                {
                    Status = result.Status,
                    Body = result.Response,
                    Headers = result.Metadata,
                    DurationMs = result.DurationMs > 0 ? result.DurationMs : (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                };
            }
            // A plugin is third-party code; whatever it throws is the request's
            // failure for the script to see, except what no process survives.
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException and not AccessViolationException)
            {
                return new BowireScriptSendResponse { Error = ex.Message };
            }
        };
    }
}
