// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Security;

namespace Kuestenlogik.Bowire.Security.Scanner;

/// <summary>Per-entry status after rolling a scan's findings up against the OWASP catalog.</summary>
internal enum OwaspEntryStatus
{
    /// <summary>At least one finding tagged to this entry came back Vulnerable.</summary>
    Vulnerable,
    /// <summary>Findings ran for this entry and none were Vulnerable.</summary>
    Safe,
    /// <summary>No finding in this scan maps to this entry — no probe exercised it yet.</summary>
    NotCovered,
    /// <summary>Every finding that mapped to this entry errored (probe couldn't complete).</summary>
    Error,
}

/// <summary>Roll-up of one OWASP Top-10 entry for a single scan.</summary>
internal sealed record OwaspEntryResult(OwaspApiEntry Entry, OwaspEntryStatus Status, int VulnCount, int ProbeCount);

/// <summary>
/// A default probe for one OWASP API Top 10 (2023) entry. Runs when
/// <c>--suite=owasp-api</c> is active and emits findings tagged with the
/// entry's <c>APIn-2023-</c> id so they roll up into that entry's row. A
/// probe that finds nothing should still emit one Safe finding so the entry
/// reads as "covered, clean" rather than "no probe yet".
/// </summary>
internal interface IOwaspApiProbe
{
    /// <summary>The OWASP Top-10 entry this probe covers.</summary>
    OwaspApiEntry Entry { get; }

    /// <summary>
    /// Run the probe against the scan's target and return its findings.
    /// </summary>
    /// <remarks>
    /// A probe reads what it needs off <paramref name="ctx"/> and ignores the
    /// rest — a second identity's headers for the cross-identity checks, an
    /// out-of-band callback channel for the ones that can use one.
    /// </remarks>
    Task<IReadOnlyList<ScanFinding>> RunAsync(OwaspApiProbeContext ctx, CancellationToken ct);
}

/// <summary>
/// The <c>--suite=owasp-api</c> view. It does not run its own probes —
/// instead it rolls the scan's existing findings (templates + built-ins,
/// each carrying an <c>OwaspApi</c> tag) up against
/// <see cref="OwaspApiCatalog"/> so the operator sees, per OWASP API Top 10
/// (2023) entry, whether this scan exercised it and whether it was clean.
/// Entries with no mapped finding surface as <see cref="OwaspEntryStatus.NotCovered"/>
/// — an honest "not assessed" rather than a false pass. All ten entries now
/// have a dedicated probe; a row stays <c>[----]</c> only when its probe
/// skipped (it lacked a required input, or — for API6 / API10 — found no
/// black-box signal), never because no probe exists.
/// </summary>
internal static class OwaspApiSuite
{
    /// <summary>
    /// The dedicated default probes — one per Top-10 entry, all ten present.
    /// API6 (business-flow friction) and API10 (unsafe upstream consumption)
    /// have no clean generic black-box check, so their probes are conservative:
    /// they emit a real Safe / Vulnerable verdict only on a strong signal and
    /// otherwise Skip with a review-only reason rather than a false pass.
    /// </summary>
    public static IReadOnlyList<IOwaspApiProbe> Probes { get; } =
    [
        new Api1BolaProbe(),
        new Api2AuthProbe(),
        new Api3BoplaProbe(),
        new Api4ResourceProbe(),
        new Api5AuthorizationProbe(),
        new Api6BusinessFlowProbe(),
        new Api7SsrfProbe(),
        new Api8ConfigProbe(),
        new Api9InventoryProbe(),
        new Api10UnsafeConsumptionProbe(),
    ];

    /// <summary>
    /// Run every registered OWASP probe against the target and return the
    /// merged findings. A probe that throws is isolated into a single Error
    /// finding for its entry so one wedged probe can't sink the suite.
    /// </summary>
    public static Task<IReadOnlyList<ScanFinding>> RunProbesAsync(
        string target, HttpClient http, IList<string> authHeaders, IList<string> authHeadersB, CancellationToken ct)
        => RunProbesAsync(
            new OwaspApiProbeContext
            {
                Target = target,
                Http = http,
                AuthHeaders = authHeaders,
                AuthHeadersB = authHeadersB,
            },
            ct);

    /// <summary>
    /// Run every registered probe with the scan's full context.
    /// </summary>
    /// <remarks>
    /// The overload above is the flag-free call every existing caller makes.
    /// This one is what a caller with an out-of-band callback channel uses —
    /// see <see cref="OwaspApiProbeContext.Oast"/>.
    /// </remarks>
    public static async Task<IReadOnlyList<ScanFinding>> RunProbesAsync(
        OwaspApiProbeContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var merged = new List<ScanFinding>();
        foreach (var probe in Probes)
        {
            try
            {
                merged.AddRange(await probe.RunAsync(ctx, ct).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                merged.Add(new ScanFinding
                {
                    Template = SyntheticTemplate.Build(
                        id: $"BWR-OWASP-{probe.Entry.Id.Replace(':', '-')}-ERROR",
                        name: $"{probe.Entry.Title} probe errored",
                        cwe: null, owaspApi: probe.Entry.Tag, severity: "info", cvss: null,
                        remediation: "Diagnostic — the probe could not complete; re-run with --verbose or check target reachability."),
                    Status = ScanFindingStatus.Error,
                    Detail = ex.Message,
                });
            }
        }
        return merged;
    }

    /// <summary>
    /// The protocol-specific probes. Each drives one of Bowire's protocol
    /// plugins through its own invoke / discovery path to reach a
    /// vulnerability class that only exists at the protocol layer, and tags
    /// its findings to the same OWASP entry as the HTTP probes. Runs only
    /// when the matching plugin is deployed next to the host.
    /// </summary>
    public static IReadOnlyList<IOwaspProtocolProbe> ProtocolProbes { get; } =
    [
        new GraphQLIntrospectionProbe(),
        new GraphQLResourceLimitProbe(),
        new GraphQLQueryDepthProbe(),
        new GrpcReflectionProbe(),
        new GrpcAuthorizationProbe(),
        new McpDiscoveryProbe(),
        new McpResourceTraversalProbe(),
        new McpToolInjectionProbe(),
        // #812: reads each MCP App's ui:// resource; never calls a tool.
        new McpAppsProbe(),
        new WebSocketAuthProbe(),
        // Passive: three handshakes, no frames. Silent without
        // --auth-header-b, because a cross-identity check with one identity
        // has nothing to compare (Bowire.VulnDb#23).
        new WebSocketAuthorizationProbe(),
        new WebSocketResourceLimitProbe(),
        new MqttAuthProbe(),
        // Passive: connects and closes, publishes nothing. The auth probe asks
        // whether anyone may in; this one asks what the link exposes to anyone
        // watching, which a broker that correctly demands credentials still
        // gets wrong (Bowire.VulnDb#25).
        new MqttCleartextProbe(),
        new SseAuthProbe(),
    ];

    /// <summary>
    /// The active (mutating / aggressive) protocol probes — #395–#400. These
    /// run ONLY under <c>--active</c>: they may publish, hold connections, or
    /// open many streams. Kept separate from <see cref="ProtocolProbes"/> so the
    /// default scan can never trigger a side effect.
    /// </summary>
    public static IReadOnlyList<IActiveProtocolProbe> ActiveProtocolProbes { get; } =
    [
        new MqttRetainedPoisoningProbe(),
        new MqttWildcardSubscribeProbe(),
        new MqttWillMessageAbuseProbe(),
        new GrpcConcurrentStreamProbe(),
        new WebSocketSlowLorisProbe(),
        new WebSocketCompressionBombProbe(),
        new SseSlowConsumptionProbe(),
    ];

    /// <summary>
    /// Run the active protocol probes (opt-in, <c>--active</c>). Same
    /// plugin-resolution + timeout isolation as
    /// <see cref="RunProtocolProbesAsync(string, BowireProtocolRegistry, IList{string}, TimeSpan, CancellationToken)"/>,
    /// but each probe carries the
    /// operator-set <see cref="ActiveScanOptions"/> budgets and may mutate the
    /// target. Callers must have surfaced the mutating-mode warning already.
    /// </summary>
    public static Task<IReadOnlyList<ScanFinding>> RunActiveProtocolProbesAsync(
        string target, BowireProtocolRegistry registry, IList<string> authHeaders,
        ActiveScanOptions active, TimeSpan perProbeTimeout, CancellationToken ct)
        => RunActiveProtocolProbesAsync(target, registry, authHeaders, active, pipeline: null, perProbeTimeout, ct);

    /// <summary>
    /// #1168 — same, through <paramref name="pipeline"/> (null: a local one
    /// over <paramref name="registry"/>), as
    /// <see cref="RunProtocolProbesAsync(string, BowireProtocolRegistry, IList{string}, IList{string}, IReadOnlyDictionary{string, string}?, BowireInvocationPipeline?, TimeSpan, CancellationToken)"/>.
    /// </summary>
    public static async Task<IReadOnlyList<ScanFinding>> RunActiveProtocolProbesAsync(
        string target, BowireProtocolRegistry registry, IList<string> authHeaders,
        ActiveScanOptions active, BowireInvocationPipeline? pipeline, TimeSpan perProbeTimeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(active);
        pipeline ??= BowireInvocationPipeline.ForLocal(registry);
        var merged = new List<ScanFinding>();
        foreach (var probe in ActiveProtocolProbes)
        {
            var protocol = registry.GetById(probe.ProtocolId);
            if (protocol is null)
            {
                merged.Add(ActiveMarker(probe, ScanFindingStatus.Skipped, "PLUGIN-ABSENT",
                    $"The '{probe.ProtocolId}' protocol plugin is not loaded — install it (bowire plugin install …) to run this active check."));
                continue;
            }

            try
            {
                protocol.Initialize(null);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(perProbeTimeout);
                // Same path-awareness as the passive dispatch — reach a
                // sub-path-mounted protocol (/ws, /events, …) before spending
                // the active probe's budget on the wrong URL.
                IReadOnlyList<ScanFinding> result = [];
                foreach (var candidate in CandidateTargets(target, probe.ProtocolId))
                {
                    if (Refusal(pipeline, candidate) is { } refused)
                    {
                        result = [ActiveMarker(probe, ScanFindingStatus.Skipped, "TARGET-NOT-ALLOWED", refused)];
                        continue;
                    }
                    result = await probe.RunAsync(candidate, pipeline.AsProtocol(protocol), authHeaders, active, cts.Token).ConfigureAwait(false);
                    if (Reached(result)) break;
                }
                merged.AddRange(result);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                merged.Add(ActiveMarker(probe, ScanFindingStatus.Skipped, "TIMEOUT",
                    $"The active '{probe.ProtocolId}' check timed out after {perProbeTimeout.TotalSeconds:0}s — the target likely does not speak {probe.ProtocolId}."));
            }
            catch (Exception ex)
            {
                merged.Add(ActiveMarker(probe, ScanFindingStatus.Error, "ERROR", ex.Message));
            }
        }
        return merged;
    }

    /// <summary>Why <paramref name="pipeline"/>'s target policy refuses <paramref name="url"/>, or null when it allows it.</summary>
    private static string? Refusal(BowireInvocationPipeline pipeline, string url)
    {
        try
        {
            pipeline.EnsureAllowed(url);
            return null;
        }
        catch (BowireInvocationException ex)
        {
            return ex.Reason + ": " + ex.Message;
        }
    }

    private static ScanFinding ActiveMarker(IActiveProtocolProbe probe, ScanFindingStatus status, string suffix, string detail) => new()
    {
        Template = SyntheticTemplate.Build(
            id: $"BWR-OWASP-{probe.Entry.Id.Replace(':', '-')}-{probe.ProtocolId.ToUpperInvariant()}-ACTIVE-{suffix}",
            name: $"{probe.ProtocolId} active {probe.Entry.Title} probe ({status})",
            cwe: null, owaspApi: probe.Entry.Tag, severity: "info", cvss: null,
            remediation: $"Diagnostic marker for the active {probe.ProtocolId} protocol probe."),
        Status = status,
        Detail = detail,
    };

    /// <summary>
    /// Run the protocol-specific probes, resolving each one's plugin from
    /// <paramref name="registry"/>. A probe whose plugin isn't loaded is
    /// skipped (not falsely passed); each call is bounded by
    /// <paramref name="perProbeTimeout"/> so a target that doesn't speak the
    /// protocol can't stall the scan, and a throwing probe is isolated into a
    /// single Error finding for its entry.
    /// </summary>
    public static async Task<IReadOnlyList<ScanFinding>> RunProtocolProbesAsync(
        string target, BowireProtocolRegistry registry, IList<string> authHeaders, TimeSpan perProbeTimeout, CancellationToken ct)
        => await RunProtocolProbesAsync(target, registry, authHeaders, [], perProbeTimeout, ct).ConfigureAwait(false);

    /// <summary>
    /// Same, with the scan's optional second identity (<c>--auth-header-b</c>)
    /// available to probes that compare two of them.
    /// </summary>
    public static async Task<IReadOnlyList<ScanFinding>> RunProtocolProbesAsync(
        string target, BowireProtocolRegistry registry, IList<string> authHeaders,
        IList<string> authHeadersB, TimeSpan perProbeTimeout, CancellationToken ct)
        => await RunProtocolProbesAsync(target, registry, authHeaders, authHeadersB,
            protocolMetadata: null, perProbeTimeout, ct).ConfigureAwait(false);

    /// <summary>
    /// Same, with plugin configuration for this scan —
    /// <c>--schema</c> and anything else that travels in the
    /// metadata bag rather than as a header.
    /// </summary>
    public static Task<IReadOnlyList<ScanFinding>> RunProtocolProbesAsync(
        string target, BowireProtocolRegistry registry, IList<string> authHeaders,
        IList<string> authHeadersB, IReadOnlyDictionary<string, string>? protocolMetadata,
        TimeSpan perProbeTimeout, CancellationToken ct)
        => RunProtocolProbesAsync(target, registry, authHeaders, authHeadersB, protocolMetadata, pipeline: null, perProbeTimeout, ct);

    /// <summary>
    /// #1168 — same, with every plugin call going through
    /// <paramref name="pipeline"/> (null: a local one over
    /// <paramref name="registry"/>, as <c>bowire scan</c> runs). A candidate
    /// URL its target policy refuses is not probed; when it refuses them all,
    /// the probe gives one skipped <c>TARGET-NOT-ALLOWED</c> finding.
    /// </summary>
    public static async Task<IReadOnlyList<ScanFinding>> RunProtocolProbesAsync(
        string target, BowireProtocolRegistry registry, IList<string> authHeaders,
        IList<string> authHeadersB, IReadOnlyDictionary<string, string>? protocolMetadata,
        BowireInvocationPipeline? pipeline, TimeSpan perProbeTimeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        pipeline ??= BowireInvocationPipeline.ForLocal(registry);
        var merged = new List<ScanFinding>();
        foreach (var probe in ProtocolProbes)
        {
            var protocol = registry.GetById(probe.ProtocolId);
            if (protocol is null)
            {
                merged.Add(ProtocolMarker(probe, ScanFindingStatus.Skipped, "PLUGIN-ABSENT",
                    $"The '{probe.ProtocolId}' protocol plugin is not loaded — install it (bowire plugin install …) to run this check."));
                continue;
            }

            try
            {
                protocol.Initialize(null);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(perProbeTimeout);
                // Path-awareness: the plugin's discover/invoke path drives a
                // single URL, so a root scan misses a protocol mounted below
                // the root (GraphQL at /graphql, MCP at /mcp, …). Try the
                // target as-is first, then well-known sub-paths, and keep the
                // first candidate that actually reaches the protocol (a real
                // verdict, not a skip marker).
                IReadOnlyList<ScanFinding> result = [];
                foreach (var candidate in CandidateTargets(target, probe.ProtocolId))
                {
                    if (Refusal(pipeline, candidate) is { } refused)
                    {
                        result = [ProtocolMarker(probe, ScanFindingStatus.Skipped, "TARGET-NOT-ALLOWED", refused)];
                        continue;
                    }
                    result = await probe.RunAsync(new OwaspProbeContext
                    {
                        Target = candidate,
                        Protocol = pipeline.AsProtocol(protocol),
                        AuthHeaders = authHeaders,
                        AuthHeadersB = authHeadersB,
                        ProtocolMetadata = protocolMetadata,
                    }, cts.Token).ConfigureAwait(false);
                    if (Reached(result)) break;
                }
                merged.AddRange(result);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                merged.Add(ProtocolMarker(probe, ScanFindingStatus.Skipped, "TIMEOUT",
                    $"The '{probe.ProtocolId}' check timed out after {perProbeTimeout.TotalSeconds:0}s — the target likely does not speak {probe.ProtocolId}."));
            }
            catch (Exception ex)
            {
                merged.Add(ProtocolMarker(probe, ScanFindingStatus.Error, "ERROR", ex.Message));
            }
        }
        return merged;
    }

    /// <summary>
    /// Run the security checks the loaded plugins contribute through
    /// <see cref="IBowireSecurityChecks"/> (#1119), each bounded by
    /// <paramref name="perPluginTimeout"/>. Each result becomes a finding under
    /// the OWASP entry it names; a plugin that throws or runs out of time gives
    /// one error finding, and a result naming no OWASP API Top 10 (2023) entry
    /// is refused as an error rather than dropped.
    /// </summary>
    /// <remarks>
    /// The plugins are called as they are: the workbench hands its host's own
    /// instances, which an embedded plugin needs to see its host; the CLI
    /// hands fresh ones it initialised itself.
    /// </remarks>
    public static async Task<IReadOnlyList<ScanFinding>> RunPluginSecurityChecksAsync(
        string target, IEnumerable<IBowireProtocol> protocols, IList<string> authHeaders,
        IReadOnlyDictionary<string, string>? protocolMetadata, TimeSpan perPluginTimeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(protocols);
        var context = new BowireSecurityCheckContext(target)
        {
            AuthHeaders = [.. authHeaders],
            Metadata = protocolMetadata,
        };
        var merged = new List<ScanFinding>();
        foreach (var protocol in protocols)
        {
            if (protocol is not IBowireSecurityChecks checks) continue;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(perPluginTimeout);
                var results = await checks.RunSecurityChecksAsync(context, cts.Token).WaitAsync(cts.Token).ConfigureAwait(false);
                merged.AddRange(results.Select(r => PluginFinding(protocol.Id, r)));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                merged.Add(PluginMarker(protocol.Id, ScanFindingStatus.Error, "TIMEOUT",
                    $"The '{protocol.Id}' plugin's security checks did not finish within {perPluginTimeout.TotalSeconds:0}s."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                merged.Add(PluginMarker(protocol.Id, ScanFindingStatus.Error, "ERROR", ex.Message));
            }
        }
        return merged;
    }

    private static readonly string[] s_severities = ["info", "low", "medium", "high", "critical"];

    private static ScanFinding PluginFinding(string protocolId, BowireSecurityCheckResult result)
    {
        var entry = OwaspApiCatalog.Entries.FirstOrDefault(e => string.Equals(e.Id, result.OwaspApi?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return PluginMarker(protocolId, ScanFindingStatus.Error, $"{result.Id}-NO-OWASP-ENTRY",
                $"The '{protocolId}' check '{result.Id}' names '{result.OwaspApi}', which is no OWASP API Security Top 10 (2023) entry (API1:2023 … API10:2023).");
        }
        var severity = s_severities.FirstOrDefault(s => string.Equals(s, result.Severity, StringComparison.OrdinalIgnoreCase)) ?? "medium";
        return new ScanFinding
        {
            Template = SyntheticTemplate.Build(
                id: $"BWR-PLUGIN-{protocolId.ToUpperInvariant()}-{result.Id}",
                name: result.Title,
                cwe: result.Cwe, owaspApi: entry.Tag, severity: severity, cvss: null,
                remediation: result.Remediation ?? ""),
            Status = result.Status switch
            {
                BowireSecurityCheckStatus.Vulnerable => ScanFindingStatus.Vulnerable,
                BowireSecurityCheckStatus.Safe => ScanFindingStatus.Safe,
                _ => ScanFindingStatus.Skipped,
            },
            Detail = result.Detail,
        };
    }

    private static ScanFinding PluginMarker(string protocolId, ScanFindingStatus status, string suffix, string detail) => new()
    {
        Template = SyntheticTemplate.Build(
            id: $"BWR-PLUGIN-{protocolId.ToUpperInvariant()}-{suffix}",
            name: $"{protocolId} security checks ({status})",
            cwe: null, owaspApi: null, severity: "info", cvss: null,
            remediation: $"Diagnostic marker for the {protocolId} plugin's security checks."),
        Status = status,
        Detail = detail,
    };

    /// <summary>
    /// Well-known sub-paths to try for a protocol that may be mounted below the
    /// target root. The built-in protocol probes drive a plugin's discover /
    /// invoke path against one URL, so a root scan would miss a GraphQL
    /// endpoint at <c>/graphql</c>, MCP at <c>/mcp</c>, &amp;c. Candidates are
    /// ordered target-as-is first (an operator who passed the exact path wins),
    /// then base + each suffix. Protocols reached by host authority (gRPC) or a
    /// non-http scheme (MQTT) only try the target as-is.
    /// </summary>
    internal static IReadOnlyList<string> CandidateTargets(string target, string protocolId)
    {
        var trimmed = target.TrimEnd('/');
        string[] suffixes = protocolId.ToUpperInvariant() switch
        {
            "GRAPHQL" => ["", "/graphql", "/api/graphql", "/query", "/v1/graphql"],
            "MCP" => ["", "/mcp", "/sse", "/message", "/api/mcp"],
            "WEBSOCKET" => ["", "/ws", "/websocket", "/socket", "/hub"],
            "SSE" => ["", "/events", "/stream", "/sse"],
            _ => [""],
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<string>();
        foreach (var s in suffixes)
        {
            var url = s.Length == 0 ? target : trimmed + s;
            if (seen.Add(url)) list.Add(url);
        }
        return list;
    }

    /// <summary>
    /// True when a probe's findings show it actually reached the protocol
    /// (produced a real Vulnerable / Safe verdict) rather than only emitting a
    /// skip / error diagnostic marker — the signal to stop trying candidate
    /// paths.
    /// </summary>
    private static bool Reached(IReadOnlyList<ScanFinding> findings)
        => findings.Any(f => f.Status is ScanFindingStatus.Vulnerable or ScanFindingStatus.Safe);

    private static ScanFinding ProtocolMarker(IOwaspProtocolProbe probe, ScanFindingStatus status, string suffix, string detail) => new()
    {
        Template = SyntheticTemplate.Build(
            id: $"BWR-OWASP-{probe.Entry.Id.Replace(':', '-')}-{probe.ProtocolId.ToUpperInvariant()}-{suffix}",
            name: $"{probe.ProtocolId} {probe.Entry.Title} probe ({status})",
            cwe: null, owaspApi: probe.Entry.Tag, severity: "info", cvss: null,
            remediation: $"Diagnostic marker for the {probe.ProtocolId} protocol probe."),
        Status = status,
        Detail = detail,
    };

    /// <summary>Group the findings by OWASP entry and derive a per-entry status for all ten.</summary>
    public static IReadOnlyList<OwaspEntryResult> Rollup(IEnumerable<ScanFinding> findings)
    {
        var byEntry = new Dictionary<string, List<ScanFinding>>(StringComparer.Ordinal);
        foreach (var finding in findings)
        {
            var entry = OwaspApiCatalog.Match(finding.Template.Recording.Vulnerability?.OwaspApi);
            if (entry is null) continue;
            if (!byEntry.TryGetValue(entry.Id, out var bucket))
            {
                bucket = [];
                byEntry[entry.Id] = bucket;
            }
            bucket.Add(finding);
        }

        var results = new List<OwaspEntryResult>(OwaspApiCatalog.Entries.Count);
        foreach (var entry in OwaspApiCatalog.Entries)
        {
            if (!byEntry.TryGetValue(entry.Id, out var bucket) || bucket.Count == 0)
            {
                results.Add(new OwaspEntryResult(entry, OwaspEntryStatus.NotCovered, 0, 0));
                continue;
            }

            // Only an actual Safe or Vulnerable verdict counts as "assessed".
            // A bucket that is entirely Skipped (the probe needed input it
            // didn't have — no credential, no URL parameter) must NOT read as a
            // clean pass: report NotCovered so the coverage table stays honest.
            var vuln = bucket.Count(f => f.Status == ScanFindingStatus.Vulnerable);
            var safe = bucket.Count(f => f.Status == ScanFindingStatus.Safe);
            OwaspEntryStatus status;
            if (vuln > 0) status = OwaspEntryStatus.Vulnerable;
            else if (safe > 0) status = OwaspEntryStatus.Safe;
            else if (bucket.All(f => f.Status == ScanFindingStatus.Error)) status = OwaspEntryStatus.Error;
            else status = OwaspEntryStatus.NotCovered;
            results.Add(new OwaspEntryResult(entry, status, vuln, bucket.Count));
        }
        return results;
    }

    /// <summary>Write the per-entry OWASP coverage table to the report stream.</summary>
    public static async Task WriteSummaryAsync(IEnumerable<ScanFinding> findings, TextWriter stdout)
    {
        var rollup = Rollup(findings);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync("  OWASP API Security Top 10 (2023) — suite coverage:").ConfigureAwait(false);
        foreach (var result in rollup)
        {
            var marker = result.Status switch
            {
                OwaspEntryStatus.Vulnerable => "[VULN]",
                OwaspEntryStatus.Safe => "[ok]  ",
                OwaspEntryStatus.Error => "[err] ",
                _ => "[----]",
            };
            var note = result.Status switch
            {
                OwaspEntryStatus.Vulnerable => $"{result.VulnCount} finding(s) across {result.ProbeCount} probe(s)",
                OwaspEntryStatus.Safe => $"{result.ProbeCount} probe(s), clean",
                OwaspEntryStatus.Error => "probe error",
                _ => "not assessed — probe skipped (missing input, or no black-box signal)",
            };
            await stdout.WriteLineAsync($"  {marker} {result.Entry.Id,-10} {result.Entry.Title,-48} {note}").ConfigureAwait(false);
        }

        var covered = rollup.Count(r => r.Status != OwaspEntryStatus.NotCovered);
        var vulnerable = rollup.Count(r => r.Status == OwaspEntryStatus.Vulnerable);
        await stdout.WriteLineAsync().ConfigureAwait(false);
        await stdout.WriteLineAsync($"  {covered}/10 Top-10 entries exercised; {vulnerable} with vulnerability finding(s).").ConfigureAwait(false);
        if (covered < OwaspApiCatalog.Entries.Count)
        {
            await stdout.WriteLineAsync("  '[----]' entries were not assessed — a clean scan is NOT a pass for them.").ConfigureAwait(false);
        }
    }
}
