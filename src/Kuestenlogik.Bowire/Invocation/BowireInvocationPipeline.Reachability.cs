// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Telemetry;

namespace Kuestenlogik.Bowire.Invocation;

public sealed partial class BowireInvocationPipeline
{
    /// <summary>
    /// #1215 — whether the target and <paramref name="services"/> are there, by
    /// the plugin's <see cref="IBowireReachability"/>. Target policy, <c>hint@url</c>
    /// and the protocol pick apply as for a call. A plugin without the capability,
    /// or one whose check fails, reads as unknown, with the failure as the reason.
    /// </summary>
    public async Task<BowireReachability> GetReachabilityAsync(
        string serverUrl, string? protocol, IReadOnlyList<string> services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        var (plugin, url) = ResolveReachability(serverUrl, protocol);
        if (plugin is not IBowireReachability reachability) return BowireReachability.Unknown(services);

        using var activity = StartReachability(plugin, url);
        try
        {
            return await reachability.GetReachabilityAsync(url, services, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        // Plugin capability: third-party transports, failure surface unbounded.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            return BowireReachability.Unknown(services, ex.Message);
        }
    }

    /// <summary>
    /// #1215 — the target's reachability now and at each change, as the plugin
    /// reports it. A plugin without the capability yields unknown once and ends;
    /// a plugin whose watch fails yields unknown with the reason and ends.
    /// </summary>
    public async IAsyncEnumerable<BowireReachability> WatchReachabilityAsync(
        string serverUrl, string? protocol, IReadOnlyList<string> services,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        var (plugin, url) = ResolveReachability(serverUrl, protocol);
        if (plugin is not IBowireReachability reachability)
        {
            yield return BowireReachability.Unknown(services);
            yield break;
        }

        using var activity = StartReachability(plugin, url);
        IAsyncEnumerator<BowireReachability>? changes = null;
        string? failure = null;
        // #1217: a plugin can throw creating its enumerator as well as moving it.
        try
        {
            changes = reachability.WatchReachabilityAsync(url, services, ct).GetAsyncEnumerator(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        // Plugin capability: third-party transports, failure surface unbounded.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            failure = ex.Message;
        }
        if (changes is null)
        {
            yield return BowireReachability.Unknown(services, failure ?? "");
            yield break;
        }

        try
        {
            while (true)
            {
                BowireReachability? next = null;
                try
                {
                    if (await changes.MoveNextAsync().ConfigureAwait(false)) next = changes.Current;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                // Plugin capability: third-party transports, failure surface unbounded.
#pragma warning disable CA1031 // Do not catch general exception types
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    failure = ex.Message;
                }

                if (failure is not null)
                {
                    yield return BowireReachability.Unknown(services, failure);
                    yield break;
                }
                if (next is null) yield break;
                yield return next;
            }
        }
        finally
        {
            await DisposeQuietlyAsync(changes, activity).ConfigureAwait(false);
        }
    }

    /// <summary>#1217: a plugin enumerator that fails to dispose ends the watch all the same.</summary>
    private static async ValueTask DisposeQuietlyAsync(IAsyncEnumerator<BowireReachability> changes, Activity? activity)
    {
        try
        {
            await changes.DisposeAsync().ConfigureAwait(false);
        }
        // Plugin capability: third-party transports, failure surface unbounded.
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception ex)
#pragma warning restore CA1031
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
        }
    }

    /// <summary>Target policy, <c>hint@url</c> and the protocol pick for a reachability question.</summary>
    private (IBowireProtocol Plugin, string ServerUrl) ResolveReachability(string serverUrl, string? protocol)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        Allow(serverUrl);
        var (hint, url) = BowireServerUrl.Parse(serverUrl);
        var protocolId = hint is null ? protocol : BowireUrlHints.Resolve(hint).PluginId;
        return (PickProtocol(protocolId), url);
    }

    private static Activity? StartReachability(IBowireProtocol plugin, string serverUrl)
    {
        var activity = BowireTelemetry.ActivitySource.StartActivity("bowire.reachability", ActivityKind.Client);
        activity?.SetTag("protocol", plugin.Id);
        activity?.SetTag("server", serverUrl);
        return activity;
    }
}
