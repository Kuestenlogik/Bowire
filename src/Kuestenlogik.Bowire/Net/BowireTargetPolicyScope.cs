// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Net;

/// <summary>
/// The target policy the current call runs under, for code that sits on the
/// wire and is handed nothing but a request.
/// </summary>
/// <remarks>
/// <para>
/// The endpoints check a target once, before they dial it. A redirect is
/// decided below them, inside the HTTP handler, where the only thing in hand
/// is the next URL. <see cref="BowireRedirectGuardHandler"/> needs the policy
/// there, and the plugin contract between the two carries a URL and a token.
/// Ambient state is the same trade <see cref="Plugins.BowirePluginSettingsScope"/>
/// makes, for the same reason.
/// </para>
/// <para>
/// Two sources, in this order. A scope entered with <see cref="Enter"/> - the
/// invocation pipeline does that around a call, which covers callers with no
/// HTTP request behind them (the CLI, the MCP server on stdio, a schedule).
/// Otherwise the HTTP request being served: its policy is stamped on
/// <see cref="HttpContext.Items"/> by the Bowire route group, and computed
/// from the registered options for an endpoint mapped outside that group.
/// The request is the source that survives a streamed response, which is
/// written after the endpoint's own async flow has returned.
/// </para>
/// </remarks>
public static class BowireTargetPolicyScope
{
    private static readonly AsyncLocal<BowireTargetPolicy?> s_explicit = new();
    private static readonly HttpContextAccessor s_http = new();
    private static readonly object s_itemKey = new();

    /// <summary>
    /// The policy in force for the current call, or <c>null</c> when nothing
    /// names one. Null is not "unrestricted by decision"; it is "no caller
    /// said", and is treated as unrestricted because that is what every call
    /// was before this existed.
    /// </summary>
    public static BowireTargetPolicy? Current
    {
        get
        {
            if (s_explicit.Value is { } scoped) return scoped;
            if (s_http.HttpContext is not { } ctx) return null;

            try
            {
                if (ctx.Items.TryGetValue(s_itemKey, out var stamped)) return stamped as BowireTargetPolicy;

                var options = ctx.RequestServices?.GetService<IOptions<BowireOptions>>()?.Value;
                var policy = options is null ? null : BowireTargetPolicy.For(options, ctx.Request);
                ctx.Items[s_itemKey] = policy;
                return policy;
            }
            catch (ObjectDisposedException)
            {
                // The request ended while a background send it started was
                // still running. Nothing to read a policy from any more.
                return null;
            }
        }
    }

    /// <summary>
    /// Run the rest of this async flow under <paramref name="policy"/>.
    /// Dispose restores whatever was in scope before.
    /// </summary>
    public static IDisposable Enter(BowireTargetPolicy? policy)
    {
        var previous = s_explicit.Value;
        s_explicit.Value = policy;
        return new Restore(previous);
    }

    /// <summary>Name <paramref name="policy"/> as the one this request is served under.</summary>
    internal static void Stamp(HttpContext ctx, BowireTargetPolicy policy) => ctx.Items[s_itemKey] = policy;

    private sealed class Restore(BowireTargetPolicy? previous) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            s_explicit.Value = previous;
        }
    }
}
