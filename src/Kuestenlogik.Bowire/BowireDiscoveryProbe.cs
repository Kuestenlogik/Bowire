// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Telemetry;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire;

/// <summary>
/// The registry fan-out behind every discovery surface Bowire has (#534):
/// the <c>/api/services</c> endpoint, <c>bowire discover</c> on the CLI,
/// and the <c>bowire.discover</c> MCP tool. Each of those used to own a
/// private copy of "loop the plugins, call DiscoverAsync, swallow what
/// throws" — and each swallowed a different amount of the diagnosis, so
/// the three surfaces disagreed about why a URL produced nothing.
/// <para>
/// One pass produces two things: the merged service list, and one
/// <see cref="BowireDiscoveryAttempt"/> per probed plugin — including the
/// plugins that ran cleanly and found nothing, which is precisely the case
/// the old error-only reporting hid.
/// </para>
/// <para>
/// Static because it is pure: no cache, no ring buffer, no registry of its
/// own. Every input arrives as a parameter. Should it ever need to
/// remember something between calls, it has to become an injected service
/// instead. <see cref="IBowireDiscoveryDiagnostics"/> (#544) does not
/// change that: the probe <em>reads</em> a diagnostic off the return value
/// of the same await it was already making, into a local that dies with
/// the task. It stores nothing, and it never goes back to a plugin to ask
/// what happened.
/// </para>
/// </summary>
public static class BowireDiscoveryProbe
{
    /// <summary>
    /// Probe <paramref name="serverUrl"/> with every registered protocol
    /// plugin (or just the hinted one) in parallel and report what each
    /// one found.
    /// </summary>
    /// <param name="registry">The protocol registry to fan out over.</param>
    /// <param name="serverUrl">
    /// The bare target URL — <em>without</em> a <c>hint@</c> prefix. Split
    /// it with <see cref="BowireServerUrl.Parse"/> first and pass the hint
    /// separately.
    /// </param>
    /// <param name="pluginHint">
    /// When non-null, only the plugin it names is probed: the plugin whose
    /// <see cref="IBowireProtocol.Id"/> matches (case-insensitively), or for a
    /// transport variant such as <c>grpcweb</c> the plugin
    /// <see cref="BowireUrlHints.Resolve"/> maps it to, with the transport
    /// marked on the URL it dials (#1017). Saves the ~12 s cost of
    /// probing every plugin against a URL the caller already knows the
    /// owner of. An unknown hint yields zero attempts — callers that need
    /// to tell "unknown hint" apart from "no plugins loaded" check the
    /// registry themselves.
    /// </param>
    /// <param name="showInternalServices">Forwarded to each plugin's DiscoverAsync.</param>
    /// <param name="perProbeCeiling">
    /// Hard cap on any single plugin's probe. Plugins enforce their own
    /// timeouts, but a wedged one would otherwise drag the whole fan-out
    /// past the browser's 12 s abort — total wall-clock is
    /// max(per-probe), not the sum, because the probes run in parallel.
    /// </param>
    /// <param name="metadata">
    /// Plugin configuration for this probe — a gRPC descriptor set, for a
    /// server that does not answer reflection — so a target the plain
    /// discovery path cannot enumerate still reports its services. Forwarded
    /// with <paramref name="pluginHint"/> merged in under
    /// <see cref="BowireMetadataKeys.PluginHint"/>; a plugin with nothing to
    /// read in it ignores both.
    /// </param>
    /// <param name="logger">Optional; receives one warning per failed probe.</param>
    /// <param name="ct">Caller cancellation, linked into the ceiling.</param>
    public static async Task<BowireDiscoveryProbeResult> RunAsync(
        BowireProtocolRegistry registry,
        string serverUrl,
        string? pluginHint,
        bool showInternalServices,
        TimeSpan perProbeCeiling,
        IReadOnlyDictionary<string, string>? metadata = null,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registry);

        // A transport variant (`grpcweb`, `connect`) pins its plugin and
        // marks the transport on the URL, since DiscoverAsync has no
        // metadata bag for it. Resolved here, so the workbench, `bowire
        // discover` and the MCP tools cannot differ on a hint (#1017).
        if (pluginHint is not null)
        {
            var target = BowireUrlHints.Resolve(pluginHint);
            pluginHint = target.PluginId;
            serverUrl = target.DiscoveryUrl(serverUrl);
        }

        // Materialised so the caller's terminal diagnostics can tell
        // "no plugin matched the hint" apart from "no plugins at all".
        var protocolsToProbe = (pluginHint is null
            ? registry.Protocols
            : registry.Protocols.Where(p =>
                string.Equals(p.Id, pluginHint, StringComparison.OrdinalIgnoreCase))).ToList();

        // The hint reaches the plugins as metadata, and it is merged here
        // rather than by each caller. Five call sites pass `pluginHint`;
        // when only the HTTP endpoint also stuffed it into the bag,
        // `bowire discover signalr@…` and the `bowire.discover` MCP tool
        // silently lost the pinned-only surfaces the UI got. One merge
        // point, every surface.
        var probeMetadata = WithPluginHint(metadata, pluginHint);

        var services = new List<BowireServiceInfo>();
        var attempts = new List<BowireDiscoveryAttempt>(protocolsToProbe.Count);
        if (protocolsToProbe.Count == 0)
        {
            // Still merged: an uploaded schema does not come from a plugin, so
            // "no plugin matched" is not a reason to withhold it. A host with
            // none loaded, or a hint that names one that is not installed,
            // would otherwise answer "nothing here" about a schema the
            // operator had just handed over.
            return new BowireDiscoveryProbeResult(WithUploadedSchemas(services, serverUrl, registry), attempts);
        }

        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probeCts.CancelAfter(perProbeCeiling);
        var probeCt = probeCts.Token;
        var ceilingSeconds = perProbeCeiling.TotalSeconds;

        var probeTasks = protocolsToProbe.Select(async protocol =>
        {
            var probeStart = Stopwatch.GetTimestamp();
            var outcome = BowireDiscoveryAttempt.OutcomeOk;
            var found = new List<BowireServiceInfo>();
            // A local, read from the return value of the await below and
            // dead when this task ends. Two concurrent probes of the same
            // plugin instance for two URLs cannot see each other's — which
            // is the whole reason the channel is a return value and not a
            // "ask the plugin afterwards" lookup (#544).
            BowireDiscoveryDiagnostic? diagnostic = null;
            string message;
            try
            {
                if (protocol is IBowireDiscoveryDiagnostics reporter)
                {
                    var report = await reporter.DiscoverWithDiagnosticsAsync(
                        serverUrl, showInternalServices, probeCt);
                    found = report.Services;
                    diagnostic = report.Diagnostic;
                }
                else
                {
                    found = await protocol.DiscoverAsync(serverUrl, showInternalServices, probeMetadata, probeCt);
                }

                foreach (var svc in found)
                {
                    svc.Source = protocol.Id;
                    // Tag every service with its origin URL so multi-URL setups
                    // can route invocations back to the right base. Plugins may
                    // have already set this (e.g. REST does); we only fill it in
                    // when missing.
                    svc.OriginUrl ??= serverUrl;
                }

                if (found.Count == 0)
                {
                    // "Ran and found nothing" is the outcome the old
                    // error-only reporting dropped on the floor, and it is
                    // the most common one — every plugin that doesn't own
                    // the URL lands here.
                    outcome = BowireDiscoveryAttempt.OutcomeEmpty;
                    message = "returned no services";
                }
                else
                {
                    message = $"{found.Count} service{(found.Count == 1 ? "" : "s")}";
                }

                // A plugin that reported something gets to overwrite both,
                // because "5 services" is a worse answer than "5 services,
                // but tools/list returned a payload this MCP revision
                // rejects". Runs before the telemetry block below so the
                // `outcome` tag picks `partial` up for free.
                if (diagnostic is not null)
                    (outcome, message) = ApplyDiagnostic(diagnostic, found.Count);
            }
            // Plugin DiscoverAsync calls into third-party transports
            // (HTTP, gRPC reflection, MQTT broker connect, ...) and can
            // throw anything from HttpRequestException to SocketException
            // to plugin-author-defined types. The fan-out MUST tolerate
            // any one plugin's failure and report it as an attempt
            // instead of poisoning the whole result. CA1031 is switched
            // off repo-wide in .editorconfig for exactly this shape — no
            // pragma needed.
            catch (Exception ex)
            {
                found = [];
                // The exception is the better diagnosis — it says what
                // actually stopped the probe. Anything the plugin managed
                // to report before throwing is superseded, so it must not
                // leave its `details` hanging off an `error` attempt whose
                // message now comes from somewhere else.
                diagnostic = null;
                if (ex is OperationCanceledException)
                {
                    outcome = BowireDiscoveryAttempt.OutcomeTimeout;
                    message = ct.IsCancellationRequested
                        ? "discovery was cancelled by the caller"
                        : $"probe exceeded the {ceilingSeconds:0.#} s ceiling";
                }
                else
                {
                    outcome = BowireDiscoveryAttempt.OutcomeError;
                    // No "{plugin}: " prefix — the attempt record already
                    // carries the plugin name, and a prefixed message
                    // renders as "gRPC — gRPC: connection refused".
                    message = ex.Message;
                }

                if (logger is not null)
                {
                    logger.LogWarning(ex,
                        "Discovery failed for protocol {Protocol} at {ServerUrl}",
                        protocol.Name, BowireEndpointHelpers.SafeLog(serverUrl));
                }
            }

            var elapsedMs = (long)((Stopwatch.GetTimestamp() - probeStart)
                / (double)Stopwatch.Frequency * 1000.0);

            BowireTelemetry.DiscoverCount.Add(1, new TagList
            {
                { "protocol", protocol.Id },
                { "outcome", outcome },
                { "services_found", found.Count },
            });

            // Id and Name come from a plugin, so they are only as
            // non-null as its author made them. The attempt table pads and
            // sorts on both — `bowire discover` measures the column width
            // with `.Length` — so a plugin that returns null takes the
            // command down while rendering the very table that exists to
            // explain what plugins did. Substituting here keeps every
            // consumer (CLI table, workbench diagnostics) safe at once.
            return (Services: found, Attempt: new BowireDiscoveryAttempt(
                protocol.Id ?? "(unknown)", protocol.Name ?? protocol.Id ?? "(unnamed plugin)",
                outcome, found.Count, elapsedMs, message)
            {
                Details = diagnostic?.Details,
            });
        }).ToArray();

        var probeResults = await Task.WhenAll(probeTasks);
        foreach (var (found, attempt) in probeResults)
        {
            services.AddRange(found);
            attempts.Add(attempt);
        }

        return new BowireDiscoveryProbeResult(WithUploadedSchemas(services, serverUrl, registry), attempts);
    }

    /// <summary>
    /// Fold in the services described by an uploaded <c>.proto</c>, which no
    /// plugin can find: a file on disk has no server to reflect against.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Here rather than in each caller, for the reason
    /// <see cref="WithPluginHint"/> already gives about the plugin hint. Only
    /// the HTTP endpoint merged these, so the workbench showed an uploaded
    /// schema and the other two surfaces did not: <c>bowire discover</c>
    /// found nothing, and <c>bowire.discover</c> answered an agent with
    /// <c>services: []</c> for a URL the person beside it was reading a
    /// method list for. Same identity, same store, three answers.
    /// </para>
    /// <para>
    /// An uploaded schema wins a name clash, which is the endpoint's existing
    /// rule and worth keeping: uploading one is an operator saying "describe
    /// it this way", and that outranks what reflection volunteered.
    /// </para>
    /// </remarks>
    private static List<BowireServiceInfo> WithUploadedSchemas(
        List<BowireServiceInfo> probed, string serverUrl, BowireProtocolRegistry registry)
    {
        // What the plugins read from stored documents (#994) before a
        // .proto. A descriptor set and a .proto can describe the same
        // service (#991), and the set is the one a call can be made through:
        // the .proto's entry would shadow it with names only.
        var fromPlugins = UploadedSchemaImports.GetServices(registry);
        var cached = fromPlugins.Count == 0
            ? ProtoUploadStore.GetServices()
            : [.. fromPlugins, .. ProtoUploadStore.GetServices().Where(p => fromPlugins.TrueForAll(s => s.Name != p.Name))];
        if (cached.Count == 0) return probed;

        // Copies, because that list is the store's parse cache and every
        // caller gets the same objects. Stamping the origin on them in place
        // meant the first request to arrive decided it for all of them, for
        // good: the workbench asks twice per load, once without a serverUrl,
        // and whichever landed first won. When that was the URL-less one the
        // service was pinned to "" — `??=` does not overwrite an empty string
        // — and stayed there for every URL, every workspace and every surface
        // afterwards. It showed up as a sidebar that listed an uploaded
        // schema only sometimes, but OriginUrl is what routes an invocation,
        // so the same pin sends a call to the wrong host in a multi-URL setup.
        var uploaded = cached
            .Select(s => s with
            {
                IsUploaded = true,
                OriginUrl = string.IsNullOrEmpty(serverUrl) ? s.OriginUrl : s.OriginUrl ?? serverUrl,
            })
            .ToList();

        var merged = new List<BowireServiceInfo>(uploaded);
        var taken = new HashSet<string>(uploaded.Select(s => s.Name), StringComparer.Ordinal);
        foreach (var svc in probed)
        {
            if (taken.Add(svc.Name)) merged.Add(svc);
        }
        return merged;
    }

    /// <summary>
    /// Add the pinned plugin id to the discovery metadata, so a plugin can
    /// ask whether the caller named it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="BowireServerUrl.Parse"/> consumes the <c>hint@</c> prefix
    /// before any plugin is reached, so a plugin gating on that prefix gates
    /// on something it can never see — which is exactly what the TacticalAPI
    /// plugin did, returning an empty list on every path while its own unit
    /// test passed against a prefix production never delivers.
    /// </para>
    /// <para>
    /// Metadata rather than a URL marker: a marker on the URL is dialled by
    /// whichever plugin receives it unless that plugin strips it again, and
    /// only the plugins that own a marker do. One appended for every hint has
    /// no such owner, and would reach the operator's own server as a stray
    /// query parameter.
    /// </para>
    /// </remarks>
    private static IReadOnlyDictionary<string, string>? WithPluginHint(
        IReadOnlyDictionary<string, string>? metadata, string? pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return metadata;

        var merged = metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(metadata, StringComparer.Ordinal);
        merged[BowireMetadataKeys.PluginHint] = pluginId;
        return merged;
    }

    /// <summary>
    /// Fold a plugin's <see cref="BowireDiscoveryDiagnostic"/> and the
    /// number of services it produced into the outcome + message the
    /// attempt carries (#544). Pure: the probe, not the plugin, owns the
    /// outcome vocabulary, because only the probe has both halves.
    /// <list type="bullet">
    ///   <item>Fault + services → <c>partial</c>. The tree is populated but
    ///         incomplete, which is neither <c>ok</c> nor <c>error</c>.</item>
    ///   <item>Fault + nothing → <c>error</c>. Indistinguishable from a
    ///         throw, so it reports as one.</item>
    ///   <item>Note → the outcome the service count alone would have
    ///         produced; only the message improves.</item>
    /// </list>
    /// The service count stays in the message on every branch because the
    /// CLI table and the workbench rows print <c>Message</c>, not
    /// <c>ServicesFound</c>.
    /// </summary>
    private static (string Outcome, string Message) ApplyDiagnostic(
        BowireDiscoveryDiagnostic diagnostic, int found)
    {
        var plural = found == 1 ? "" : "s";
        return (diagnostic.Severity, found) switch
        {
            (BowireDiscoverySeverity.Fault, > 0) => (
                BowireDiscoveryAttempt.OutcomePartial,
                $"{found} service{plural}, but {diagnostic.Message}"),
            (BowireDiscoverySeverity.Fault, _) => (
                BowireDiscoveryAttempt.OutcomeError,
                diagnostic.Message),
            (_, > 0) => (
                BowireDiscoveryAttempt.OutcomeOk,
                $"{found} service{plural} — {diagnostic.Message}"),
            _ => (
                BowireDiscoveryAttempt.OutcomeEmpty,
                diagnostic.Message),
        };
    }
}

/// <summary>
/// What one <see cref="BowireDiscoveryProbe.RunAsync"/> pass produced:
/// the merged services from every plugin that found something, plus one
/// <see cref="BowireDiscoveryAttempt"/> per probed plugin regardless of
/// outcome. <see cref="Attempts"/> is populated even when
/// <see cref="Services"/> is not — that is the whole point.
/// </summary>
public sealed record BowireDiscoveryProbeResult(
    List<BowireServiceInfo> Services,
    List<BowireDiscoveryAttempt> Attempts);
