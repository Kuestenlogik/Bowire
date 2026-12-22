// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using Kuestenlogik.Bowire.Endpoints;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Net;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Security.Scanner;

/// <summary>
/// Workbench-side surface for the OWASP API Top 10 suite — auto-discovered by
/// Core at <c>MapBowire()</c> time via <see cref="IBowireEndpointContribution"/>.
/// Lets the Security rail render the ten entries and run the suite against a
/// target without shelling out to <c>bowire scan</c>.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><c>GET  {base}/api/security/owasp-catalog</c> — the ten entries as
///   static metadata (id / title / reference), so the rail can list them even
///   before a scan.</item>
///   <item><c>POST {base}/api/security/owasp-scan</c> — runs the built-in
///   passive checks + the dedicated per-entry probes against a target and
///   returns the per-entry roll-up (status + findings).</item>
/// </list>
/// </remarks>
public sealed class OwaspScanEndpoints : IBowireEndpointContribution
{
    private static readonly JsonSerializerOptions s_jsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <inheritdoc />
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5400:HttpClient may be created without enabling CheckCertificateRevocationList",
        Justification = "CRL is set explicitly below based on the caller's allowSelfSignedCerts choice, mirroring the fuzz endpoint.")]
    public void MapEndpoints(IEndpointRouteBuilder endpoints, string basePath)
    {
        endpoints.MapGet($"{basePath}/api/security/owasp-catalog", () =>
            Results.Json(OwaspApiCatalog.Entries.Select(e => new
            {
                id = e.Id,
                title = e.Title,
                reference = e.Reference,
            }).ToArray())).ExcludeFromDescription();

        endpoints.MapPost($"{basePath}/api/security/owasp-scan", async (HttpContext ctx) =>
        {
            OwaspScanRequest? req;
            try
            {
                req = await JsonSerializer.DeserializeAsync<OwaspScanRequest>(ctx.Request.Body, s_jsonOpts, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (JsonException ex)
            {
                return Results.Problem(title: "Request body isn't valid JSON", detail: ex.Message, statusCode: 400);
            }
            if (req is null || string.IsNullOrWhiteSpace(req.Target))
                return Results.Problem(title: "'target' is required", statusCode: 400);

            // #1168 — a host locked to its server URLs scans only those: the
            // whole scan dials the target, its HTTP probes as much as its
            // protocol probes, so the target is refused before any of them.
            var options = ctx.RequestServices.GetService<IOptions<BowireOptions>>()?.Value ?? new BowireOptions();
            var policy = BowireTargetPolicy.For(options, ctx.Request);
            if (policy.Refuse(ctx, req.Target) is { } refused)
                return refused;

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            if (req.AllowSelfSignedCerts) handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            else handler.CheckCertificateRevocationList = true;
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(req.TimeoutSeconds > 0 ? req.TimeoutSeconds : 30) };

            var authA = (IList<string>)(req.AuthHeaders ?? []);
            var authB = (IList<string>)(req.AuthHeadersB ?? []);

            var findings = new List<ScanFinding>();
            try
            {
                if (req.RunBuiltins)
                    findings.AddRange(await SecurityBuiltins.RunAllAsync(req.Target, http, authA, ctx.RequestAborted).ConfigureAwait(false));
                // #486 — hand the probes the OAST session when the operator
                // configured an interaction server. SSRF is the one that uses
                // it today: a callback arriving is the target making the
                // request, where the timing check only infers it. Null
                // otherwise, and the probes fall back to what they can prove
                // without one.
                var oast = ctx.RequestServices.GetService<OastWorkbenchSession>();
                findings.AddRange(await OwaspApiSuite.RunProbesAsync(
                    new OwaspApiProbeContext
                    {
                        Target = req.Target,
                        Http = http,
                        AuthHeaders = authA,
                        AuthHeadersB = authB,
                        Oast = oast is { Configured: true } ? oast : null,
                    },
                    ctx.RequestAborted).ConfigureAwait(false));

                // Protocol-specific probes (GraphQL introspection, gRPC
                // reflection / transport auth) — parity with `bowire scan`.
                // Only the plugins loaded in this workbench process are
                // available; absent ones skip. Bounded so a non-matching
                // target can't stall the request.
                // Their plugin calls go through the request's invocation
                // pipeline (#1168): target policy, trace stamp, metrics.
                var registry = BowireProtocolRegistry.Discover();
                var pipeline = new BowireInvocationPipeline(registry, options, policy, ctx.RequestServices);
                findings.AddRange(await OwaspApiSuite.RunProtocolProbesAsync(req.Target, registry, authA, authB,
                    protocolMetadata: null, pipeline, TimeSpan.FromSeconds(12), ctx.RequestAborted).ConfigureAwait(false));

                // Checks the plugins contribute (#1119), on the host's own
                // instances: an embedded plugin sees its host. The built-in
                // probes above re-initialise theirs, so they keep fresh ones.
                findings.AddRange(await OwaspApiSuite.RunPluginSecurityChecksAsync(req.Target,
                    BowireEndpointHelpers.GetRegistry().Protocols, authA, protocolMetadata: null,
                    TimeSpan.FromSeconds(12), ctx.RequestAborted).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or UriFormatException or IOException)
            {
                return Results.Problem(title: "OWASP scan failed", detail: ex.Message, statusCode: 500);
            }

            var rollup = OwaspApiSuite.Rollup(findings);
            var byEntry = findings
                .Select(f => (Entry: OwaspApiCatalog.Match(f.Template.Recording.Vulnerability?.OwaspApi), Finding: f))
                .Where(x => x.Entry is not null)
                .GroupBy(x => x.Entry!.Id)
                .ToDictionary(g => g.Key, g => g.Select(x => x.Finding).ToList(), StringComparer.Ordinal);

            var entries = rollup.Select(r => new
            {
                id = r.Entry.Id,
                title = r.Entry.Title,
                reference = r.Entry.Reference,
                status = r.Status.ToString(),
                vulnCount = r.VulnCount,
                findings = (byEntry.TryGetValue(r.Entry.Id, out var fs) ? fs : [])
                    .Select(f => new
                    {
                        id = f.Template.Recording.Vulnerability?.Id,
                        name = f.Template.Recording.Name,
                        severity = f.Template.Recording.Vulnerability?.Severity,
                        cwe = f.Template.Recording.Vulnerability?.Cwe,
                        cvss = f.Template.Recording.Vulnerability?.Cvss,
                        status = f.Status.ToString(),
                        detail = f.Detail,
                    }).ToArray(),
            }).ToArray();

            return Results.Json(new
            {
                target = req.Target,
                covered = rollup.Count(r => r.Status is not OwaspEntryStatus.NotCovered),
                vulnerable = rollup.Count(r => r.Status is OwaspEntryStatus.Vulnerable),
                total = OwaspApiCatalog.Entries.Count,
                entries,
                compliance = BuildCompliance(findings.Where(f => f.Status == ScanFindingStatus.Vulnerable)),
            });
        }).ExcludeFromDescription();

        // #176 — endpoint discovery for the Security rail. Runs the same
        // SpiderCommand.CrawlAsync the CLI uses, returns the candidate list.
        endpoints.MapPost($"{basePath}/api/security/spider", async (HttpContext ctx) =>
        {
            SpiderApiRequest? req;
            try { req = await JsonSerializer.DeserializeAsync<SpiderApiRequest>(ctx.Request.Body, s_jsonOpts, ctx.RequestAborted).ConfigureAwait(false); }
            catch (JsonException ex) { return Results.Problem(title: "Request body isn't valid JSON", detail: ex.Message, statusCode: 400); }
            if (req is null || string.IsNullOrWhiteSpace(req.Url)) return Results.Problem(title: "'url' is required", statusCode: 400);

            // The crawl dials req.Url and what it finds from there, so the
            // start URL answers to the same policy as a scan's target. The
            // handler below follows no redirect. A caller-supplied scope
            // names further hosts the crawl may reach; on a locked host it
            // is dropped, which keeps the crawl on the start URL's own host.
            var spiderOptions = ctx.RequestServices.GetService<IOptions<BowireOptions>>()?.Value ?? new BowireOptions();
            var spiderPolicy = BowireTargetPolicy.For(spiderOptions, ctx.Request);
            if (spiderPolicy.Refuse(ctx, req.Url) is { } spiderRefused)
                return spiderRefused;

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            if (req.AllowSelfSignedCerts) handler.ServerCertificateCustomValidationCallback = (_, _, _, _) => true;
            else handler.CheckCertificateRevocationList = true;
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(req.TimeoutSeconds > 0 ? req.TimeoutSeconds : 30) };

            IReadOnlyList<SpiderCandidate> candidates;
            try
            {
                candidates = await SpiderCommand.CrawlAsync(new SpiderOptions
                {
                    Url = req.Url,
                    Scope = spiderPolicy.IsEnforced ? [] : req.Scope ?? [],
                    AuthHeaders = req.AuthHeaders ?? [],
                    TimeoutSeconds = req.TimeoutSeconds,
                    RespectRobots = req.RespectRobots,
                    AllowSelfSignedCerts = req.AllowSelfSignedCerts,
                    MaxCandidates = req.Max > 0 ? req.Max : 500,
                }, http, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or UriFormatException or IOException)
            {
                return Results.Problem(title: "Spider failed", detail: ex.Message, statusCode: 500);
            }

            return Results.Json(new
            {
                url = req.Url,
                count = candidates.Count,
                candidates = candidates.Select(c => new { method = c.Method, url = c.Url, source = c.Source, status = c.Status }).ToArray(),
            });
        }).ExcludeFromDescription();
    }

    /// <summary>Severity buckets, most-severe first — the fixed order the compliance view renders.</summary>
    private static readonly string[] s_severityOrder = ["critical", "high", "medium", "low"];

    /// <summary>
    /// Roll the scan's vulnerable findings up into the OWASP / CWE / CVSS
    /// compliance overview the Security rail renders beyond the per-entry
    /// coverage table: a severity histogram, a per-CWE breakdown, and the peak
    /// CVSS. Built from the vulnerable findings only — coverage / clean status
    /// lives in the per-entry roll-up.
    /// </summary>
    private static object BuildCompliance(IEnumerable<ScanFinding> vulnerable)
    {
        var vulns = vulnerable.ToList();

        var severity = s_severityOrder.ToDictionary(
            s => s,
            s => vulns.Count(f => string.Equals(f.Template.Recording.Vulnerability?.Severity, s, StringComparison.OrdinalIgnoreCase)));

        var cwe = vulns
            .Where(f => !string.IsNullOrEmpty(f.Template.Recording.Vulnerability?.Cwe))
            .GroupBy(f => f.Template.Recording.Vulnerability!.Cwe!, StringComparer.OrdinalIgnoreCase)
            .Select(g => new
            {
                id = g.Key,
                count = g.Count(),
                maxCvss = g.Max(f => f.Template.Recording.Vulnerability?.Cvss ?? 0),
                maxSeverity = s_severityOrder.FirstOrDefault(s =>
                    g.Any(f => string.Equals(f.Template.Recording.Vulnerability?.Severity, s, StringComparison.OrdinalIgnoreCase))) ?? "info",
            })
            .OrderByDescending(x => x.maxCvss)
            .ThenByDescending(x => x.count)
            .ToArray();

        var maxCvss = vulns.Select(f => f.Template.Recording.Vulnerability?.Cvss ?? 0).DefaultIfEmpty(0).Max();

        return new
        {
            findingCount = vulns.Count,
            severity,
            cwe,
            maxCvss,
        };
    }

    private sealed class SpiderApiRequest
    {
        public string Url { get; init; } = "";
        public string[]? Scope { get; init; }
        public string[]? AuthHeaders { get; init; }
        public int TimeoutSeconds { get; init; } = 30;
        public bool RespectRobots { get; init; } = true;
        public bool AllowSelfSignedCerts { get; init; }
        public int Max { get; init; }
    }

    private sealed class OwaspScanRequest
    {
        public string Target { get; init; } = "";
        public string[]? AuthHeaders { get; init; }
        public string[]? AuthHeadersB { get; init; }
        public int TimeoutSeconds { get; init; } = 30;
        public bool AllowSelfSignedCerts { get; init; }
        public bool RunBuiltins { get; init; } = true;
    }
}
