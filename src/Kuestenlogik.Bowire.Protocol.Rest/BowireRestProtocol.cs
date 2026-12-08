// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Protocol.Rest;

/// <summary>
/// Bowire protocol plugin for REST APIs. Discovers endpoints by fetching an
/// OpenAPI 3 / Swagger document from the configured server URL, then exercises
/// them via <see cref="RestInvoker"/>. Auto-discovered by
/// <see cref="BowireProtocolRegistry"/>.
/// </summary>
public sealed class BowireRestProtocol
    : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IInlineHttpInvoker, IBowireDiscoveryDiagnostics, IDisposable
{
    /// <summary>The method types the freeform form offers (#995); the workbench has its own form for this protocol.</summary>
    public BowireManualEntryForm DescribeManualEntry() => BowireManualEntryForm.ForMethodTypes("Unary");

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Full;

    // One HttpClient for the lifetime of the plugin — fine for a dev tool.
    // 30s timeout matches the OAuth proxy timeout used elsewhere in Bowire.
    // Built lazily from BowireHttpClientFactory in Initialize() so the
    // localhost-cert opt-in (Bowire:TrustLocalhostCert) reaches the
    // certificate validation callback. Falls back to a vanilla HttpClient
    // for test paths that skip Initialize.
    // Before Initialize (the CLI never calls it) the client still comes from the
    // factory: proxy, CA bundle (#680) and Negotiate / NTLM / Digest (#679).
    private HttpClient _http = Kuestenlogik.Bowire.Net.BowireHttpClientFactory.Create(null, "rest", TimeSpan.FromSeconds(30));

    // Cache parsed OpenAPI docs per server URL so InvokeAsync doesn't re-fetch.
    // Key: serverUrl. Value: discovered services + lookup index.
    private readonly ConcurrentDictionary<string, RestSchemaCache> _cache = new(StringComparer.Ordinal);

    // Cache resolved OpenAPI doc URLs per entered URL, so the next
    // DiscoverInternal pass against the same URL hits the right document on
    // the first try instead of replaying the 8-probe sweep. Key: the URL the
    // operator entered. Value: the well-known doc URL that won the probe.
    // #907 - keyed by URL, not origin: per origin, a spec URL entered later
    // for the same host was answered with the earlier sweep's document and
    // never fetched.
    private readonly ConcurrentDictionary<string, string> _probeResolved = new(StringComparer.Ordinal);

    // Captured during Initialize() in embedded mode so DiscoverAsync can read
    // the host's API descriptions directly instead of fetching an OpenAPI doc
    // over HTTP.
    private IServiceProvider? _serviceProvider;

    // Well-known OpenAPI document paths, ordered most-common-first.
    // Probed only when the supplied URL doesn't itself look like a spec URL
    // AND the initial fetch returned non-OpenAPI content. See
    // ProbeWellKnownPathsAsync.
    private static readonly string[] WellKnownOpenApiPaths =
    [
        "/openapi.json",          // .NET 10 minimal-API, Springdoc default
        "/openapi/v1.json",       // .NET 10 native AddOpenApi / MapOpenApi
        "/swagger/v1/swagger.json", // Swashbuckle ASP.NET default
        "/swagger.json",          // older Swashbuckle / Swagger UI default
        "/v3/api-docs",           // Springdoc OpenAPI 3 default
        "/v3/api-docs.yaml",
        "/api-docs",              // older Springfox
        "/openapi.yaml",          // common YAML alternative
    ];

    // Per-probe timeout — short so the 8-probe sweep doesn't block discovery
    // when the origin is unreachable.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <inheritdoc />
    public string Name => "REST";
    /// <inheritdoc />
    public string Description => "OpenAPI / Swagger — discover + invoke HTTP services described by an OpenAPI document.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.rest.description";
    /// <inheritdoc />
    public string Id => "rest";

    /// <summary>
    /// <see cref="InvokeAsync"/> needs no discovery beforehand: an ad-hoc call
    /// (a verb and a URL) has nothing to look up, and a call by operation
    /// discovers its server URL itself on a cold cache (#1053).
    /// </summary>
    public bool InvokeNeedsDiscovery => false;

    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" width="16" height="16"><path d="M8 3H6a2 2 0 00-2 2v4c0 1.1-.9 2-2 2 1.1 0 2 .9 2 2v4a2 2 0 002 2h2"/><path d="M16 3h2a2 2 0 012 2v4c0 1.1.9 2 2 2-1.1 0-2 .9-2 2v4a2 2 0 01-2 2h-2"/></svg>""";

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
    {
        _serviceProvider = serviceProvider;
        var config = serviceProvider?.GetService<IConfiguration>();
        _http = BowireHttpClientFactory.Create(config, Id, TimeSpan.FromSeconds(30));
    }

    /// <inheritdoc />
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
        => (await DiscoverWithDiagnosticsAsync(serverUrl, showInternalServices, ct)
            .ConfigureAwait(false)).Services;

    /// <summary>
    /// Discovery plus the sweep's own account of itself (#544). Everything
    /// this reports is what <see cref="RestProbeLog"/> already recorded —
    /// the difference is that core cannot read a plugin-local static ring
    /// buffer, so "no OpenAPI document found at http://localhost:5181"
    /// rendered in the diagnostics table as the generic "returned no
    /// services".
    /// </summary>
    /// <remarks>
    /// The <c>details</c> lines are accumulated into a list allocated by
    /// this call and threaded down as a parameter — never into a field.
    /// That duplicates a handful of <see cref="RestProbeLog"/> writes on
    /// purpose, and the duplication must stay: core must not read the
    /// static (a process-global buffer keyed by nothing can hand URL A's
    /// entry to URL B's probe, which is the exact bug this seam removes),
    /// and the ring buffer keeps serving its own tests and UI.
    /// </remarks>
    public async Task<BowireDiscoveryReport> DiscoverWithDiagnosticsAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        // Uploaded OpenAPI documents (via /api/openapi/upload) take precedence
        // when present so users can override or augment runtime discovery with
        // a local schema file. Multiple uploads are merged.
        var uploadedServices = await DiscoverFromUploadsAsync(ct).ConfigureAwait(false);

        // Embedded discovery — the host's own API, read in-process (no HTTP).
        var embeddedServices = await DiscoverEmbeddedAsync(ct).ConfigureAwait(false);
        if (embeddedServices.Count > 0) CacheEmbeddedSchemas(embeddedServices);

        // URL discovery — only fires when a serverUrl is supplied (standalone).
        List<BowireServiceInfo> urlServices = [];
        BowireDiscoveryDiagnostic? diagnostic = null;
        if (!string.IsNullOrEmpty(serverUrl))
            (urlServices, diagnostic) = await DiscoverInternalAsync(serverUrl, ct).ConfigureAwait(false);

        // Merge in priority order: uploads > embedded > URL.
        if (uploadedServices.Count == 0 && embeddedServices.Count == 0)
            return new BowireDiscoveryReport(urlServices, diagnostic);

        var merged = new List<BowireServiceInfo>(uploadedServices);
        merged.AddRange(embeddedServices);
        // Avoid duplicating services that came in via the URL when an upload or
        // embedded source already covered the same tag — uploads/embedded win.
        var taken = new HashSet<string>(merged.ConvertAll(s => s.Name), StringComparer.Ordinal);
        foreach (var svc in urlServices)
        {
            if (taken.Add(svc.Name)) merged.Add(svc);
        }

        // The diagnostic is about the URL leg. Keep it when that leg is what
        // the operator is looking at (it contributed) or when nothing was
        // found at all (it is the explanation). Dropped otherwise: "3
        // services — no OpenAPI document found at …" is a contradiction to
        // anyone reading the row, and the uploads that produced those three
        // services never went near the sweep.
        return new BowireDiscoveryReport(
            merged,
            urlServices.Count > 0 || merged.Count == 0 ? diagnostic : null);
    }

    private async Task<List<BowireServiceInfo>> DiscoverFromUploadsAsync(CancellationToken ct)
    {
        var docs = OpenApiUploadStore.GetAll();
        if (docs.Count == 0) return [];
        var adapter = BowireOpenApiAdapterRegistry.TryGet();
        if (adapter is null) return [];

        var all = new List<BowireServiceInfo>();
        foreach (var doc in docs)
        {
            var parsed = await adapter.ParseAndDiscoverAsync(doc.Content, doc.SourceName, ct).ConfigureAwait(false);
            if (parsed is null) continue;

            var apiBaseUrl = parsed.ApiBaseUrl ?? string.Empty;
            var services = parsed.Services;
            foreach (var svc in services)
            {
                svc.OriginUrl = doc.SourceName;
                svc.IsUploaded = true;
            }

            // Index for invocation lookup, keyed by source name
            var index = BuildMethodIndex(services);
            _cache[doc.SourceName] = new RestSchemaCache(services, index, apiBaseUrl);

            all.AddRange(services);
        }
        return all;
    }

    /// <summary>
    /// The host's own HTTP API: from the OpenAPI document it generates when
    /// it registers one (#993), from ApiExplorer otherwise.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The document wins because it is what the host publishes. ApiExplorer
    /// plus reflection over the body types yields the shapes the CLR types
    /// have, which is not the same thing once a schema transformer, a
    /// converter or a naming policy has had its say, and it carries no
    /// examples or descriptions at all.
    /// </para>
    /// <para>
    /// The fallback covers three hosts: one without OpenAPI, one whose
    /// generator fails, and one that has a generator but no OpenAPI adapter
    /// package for this plugin to parse the document with. A generator that
    /// throws is the host's bug, but it is not a reason for the workbench to
    /// show nothing when ApiExplorer can still list the routes.
    /// </para>
    /// </remarks>
    private async Task<List<BowireServiceInfo>> DiscoverEmbeddedAsync(CancellationToken ct)
    {
        var fromDocument = await DiscoverFromHostDocumentsAsync(ct).ConfigureAwait(false);
        if (fromDocument.Count > 0) return fromDocument;

        return EmbeddedDiscovery.TryDiscover(_serviceProvider, out var fromApiExplorer) ? fromApiExplorer : [];
    }

    private async Task<List<BowireServiceInfo>> DiscoverFromHostDocumentsAsync(CancellationToken ct)
    {
        if (_serviceProvider is null) return [];
        var adapter = BowireOpenApiAdapterRegistry.TryGet();
        if (adapter is null) return [];

        IReadOnlyList<(string Name, string Json)> documents;
        try
        {
            documents = await EmbeddedOpenApiDocument.ReadAllAsync(_serviceProvider, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The generator is the host's code and its transformers': any failure there falls back to ApiExplorer, per the remarks above.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            RestProbeLog.Info($"The host's OpenAPI document could not be generated ({ex.GetBaseException().Message}); using ApiExplorer.");
            return [];
        }

        var all = new List<BowireServiceInfo>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, json) in documents)
        {
            var parsed = await adapter.ParseAndDiscoverAsync(json, "host:" + name, ct).ConfigureAwait(false);
            if (parsed is null) continue;

            // Two documents of one host can both list a tag (a public and an
            // internal document, say). The first one keeps the name.
            foreach (var svc in parsed.Services)
            {
                if (taken.Add(svc.Name)) all.Add(svc);
            }
        }

        return all;
    }

    private void CacheEmbeddedSchemas(List<BowireServiceInfo> services)
    {
        // Empty key marks "embedded mode" — invocation falls through to whatever
        // serverUrl the BowireApiEndpoints layer resolves from the request.
        _cache[string.Empty] = new RestSchemaCache(services, BuildMethodIndex(services), string.Empty);
    }

    /// <summary>
    /// Build the <c>{service}::{method}</c> → method lookup used at invoke
    /// time. Duplicate keys are tolerated (first wins): an OpenAPI surface
    /// can legitimately yield the same operation twice — the same handler
    /// mapped to several routes, an operation listed under multiple tags,
    /// or two documents describing one endpoint. A raw ToDictionary threw
    /// ArgumentException there and took the WHOLE discovery pass down, so
    /// a single duplicate left the operator staring at "0 services /
    /// Disconnected" with the real reason only in the host log (#514).
    /// </summary>
    private static Dictionary<string, BowireMethodInfo> BuildMethodIndex(List<BowireServiceInfo> services)
    {
        var index = new Dictionary<string, BowireMethodInfo>(StringComparer.Ordinal);
        foreach (var svc in services)
        {
            foreach (var method in svc.Methods)
            {
                index.TryAdd(svc.Name + "::" + method.Name, method);
            }
        }
        return index;
    }

    private async Task<(List<BowireServiceInfo> Services, BowireDiscoveryDiagnostic? Diagnostic)>
        DiscoverInternalAsync(string docUrl, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(docUrl)) return ([], null);
        var adapter = BowireOpenApiAdapterRegistry.TryGet();
        if (adapter is null)
        {
            // The single worst diagnosis Bowire could give: a missing
            // OPTIONAL PACKAGE rendered as "returned no services", which
            // reads as "your URL is not a REST API". Say what is actually
            // missing and how to install it.
            return ([], new BowireDiscoveryDiagnostic(
                BowireDiscoverySeverity.Note,
                "no OpenAPI parser installed — run `bowire plugin install "
                + "Kuestenlogik.Bowire.Protocol.Rest.OpenApi3`"));
        }

        // Fast path: a previous call with this same URL needed the probe
        // sweep — fetch from the resolved URL directly so we don't re-run it.
        if (_probeResolved.TryGetValue(docUrl, out var cachedUrl))
        {
            var (fromCache, _) = await TryDiscoverAtAsync(adapter, cachedUrl, ct).ConfigureAwait(false);
            // CommitDiscovery uses cachedUrl as the cache key + base for
            // apiBaseUrl resolution, but the SERVICES' OriginUrl must
            // carry the operator-supplied docUrl so the workbench groups
            // them under the URL the operator actually typed — not the
            // well-known path the probe found. Operator feedback: 'when I
            // have http://localhost:5181 I get 2 entries after discover:
            // http://localhost:5181 → 0 services and
            // http://localhost:5181/openapi/v1.json → 5 services. that is
            // odd, I would have expected them under http://localhost:5181
            // and only one entry.'
            if (fromCache is not null)
            {
                var result = CommitDiscovery(cachedUrl, fromCache);
                RetagOriginUrl(result, docUrl);
                AliasSchemaCache(cachedUrl, docUrl);
                return (result, ResolvedVia(cachedUrl));
            }
            // Cached URL stopped responding — fall through to the regular path.
            _probeResolved.TryRemove(docUrl, out _);
        }

        var discovered = await adapter.FetchAndDiscoverAsync(docUrl, _http, ct).ConfigureAwait(false);
        if (discovered is null)
        {
            // The URL is not an OpenAPI document — drop any cache entry, then
            // try the well-known OpenAPI doc paths against the same origin
            // before giving up. Skips when the supplied URL itself already
            // looks like a spec URL (e.g. `/foo.json` that returned non-OpenAPI
            // — probing then is noise).
            _cache.TryRemove(docUrl, out _);

            if (!LooksLikeSpecUrl(docUrl) && TryGetOrigin(docUrl, out var origin))
            {
                // Per-call accumulator: one line per swept path, allocated
                // here and handed down. Never a field — see the remarks on
                // DiscoverWithDiagnosticsAsync.
                var details = new List<string>();
                var (probedUrl, probedResult) = await ProbeWellKnownPathsAsync(
                    adapter, origin, details, ct).ConfigureAwait(false);
                if (probedResult is not null)
                {
                    _probeResolved[docUrl] = probedUrl;
                    RestProbeLog.Info(
                        $"REST discovery resolved {origin} via well-known path {probedUrl}");
                    var probed = CommitDiscovery(probedUrl, probedResult);
                    RetagOriginUrl(probed, docUrl);
                    AliasSchemaCache(probedUrl, docUrl);
                    return (probed, ResolvedVia(probedUrl));
                }

                RestProbeLog.Debug($"no OpenAPI document found at {origin}");

                // Let other protocol plugins try this URL — but say why REST
                // bowed out. This is the #544 REST half: the diagnostics row
                // stops reading "returned no services" and starts naming the
                // origin the sweep exhausted, with every path it tried
                // behind it.
                return ([], new BowireDiscoveryDiagnostic(
                    BowireDiscoverySeverity.Note,
                    $"no OpenAPI document found at {origin}")
                {
                    Details = details.Count > 0 ? details : null,
                });
            }

            // Let other protocol plugins try this URL.
            return ([], null);
        }

        return (CommitDiscovery(docUrl, discovered), null);
    }

    /// <summary>
    /// The "we found it somewhere else" note. Answers the standing operator
    /// question about why <c>http://localhost:5181</c> yields services that
    /// live at <c>/openapi/v1.json</c> — see the feedback quoted in
    /// <see cref="RetagOriginUrl"/>. Same line
    /// <see cref="RestProbeLog"/> records at Info level, on a channel core
    /// can actually read.
    /// </summary>
    private static BowireDiscoveryDiagnostic ResolvedVia(string probedUrl)
        => new(BowireDiscoverySeverity.Note, $"resolved via well-known path {probedUrl}");

    /// <summary>
    /// Overwrite the <see cref="BowireServiceInfo.OriginUrl"/> on every
    /// service so the workbench groups them under the operator-supplied URL
    /// rather than the well-known spec path the probe resolved. CommitDiscovery
    /// always tags services with whatever doc URL it cached against; this
    /// helper retags the result for the auto-probe paths.
    /// </summary>
    private static void RetagOriginUrl(List<BowireServiceInfo> services, string originUrl)
    {
        foreach (var svc in services)
        {
            svc.OriginUrl = originUrl;
        }
    }

    /// <summary>
    /// Add a second key into <see cref="_cache"/> that resolves to the same
    /// <see cref="RestSchemaCache"/> entry. Called from the probe paths so
    /// <see cref="InvokeAsync"/> finds the schema when it looks up by the
    /// operator-supplied URL (alias) — the original key is the probed
    /// spec URL the probe actually fetched from. Without this, invoke fell
    /// through to a cold discover that re-resolved to the spec URL and
    /// stored under that key only, never under the operator URL — so the
    /// second lookup also missed and the call surfaced 'No OpenAPI
    /// document found at &lt;serverUrl&gt;' on every Execute. Operator
    /// feedback: 'ListLocations -&gt; Error … No OpenAPI document found
    /// at http://localhost:5181 when I call execute.'
    /// </summary>
    private void AliasSchemaCache(string realUrl, string aliasUrl)
    {
        if (string.Equals(realUrl, aliasUrl, StringComparison.Ordinal)) return;
        if (_cache.TryGetValue(realUrl, out var cache))
        {
            _cache[aliasUrl] = cache;
        }
    }

    /// <summary>
    /// Stamp a successful discovery into the schema cache, tag each service
    /// with its origin doc URL, and return the service list. Shared by the
    /// direct-fetch path and the probe-resolved path.
    /// </summary>
    private List<BowireServiceInfo> CommitDiscovery(string docUrl, BowireOpenApiDiscoveryResult discovered)
    {
        // Compute the actual API base URL — preferred source is OpenAPI's
        // servers[0]. When that's missing or relative, fall back to the doc
        // URL's origin (scheme + host + port).
        var apiBaseUrl = ResolveApiBaseUrl(docUrl, discovered.ApiBaseUrl);

        var services = discovered.Services;

        // Tag each service with its origin doc URL so the multi-URL future
        // (and the embedded discovery path) can route invocations correctly.
        foreach (var svc in services)
        {
            svc.OriginUrl = docUrl;
        }

        // Build a lookup index so InvokeAsync can find a method by (service,
        // method). #904 - the same duplicate-tolerant index as the upload and
        // embedded paths (#514); a raw ToDictionary threw on one duplicate.
        _cache[docUrl] = new RestSchemaCache(services, BuildMethodIndex(services), apiBaseUrl);

        return services;
    }

    /// <summary>
    /// Sweep the well-known OpenAPI doc paths against <paramref name="origin"/>
    /// until one of them returns a parseable spec. Each probe gets its own
    /// short timeout so the sweep can't stall discovery on an unreachable
    /// host. Defensive — a 5xx or DNS failure on one probe doesn't kill the
    /// loop; that path just gets logged at debug-level.
    /// <para>
    /// <c>details</c> is a per-call accumulator for the sweep's own account
    /// of itself — one line per path that did not answer, which is what
    /// reaches core as the attempt's <c>details</c> array (#544). Null when
    /// the caller has nothing to report it through.
    /// </para>
    /// </summary>
    private async Task<(string ProbeUrl, BowireOpenApiDiscoveryResult? Result)> ProbeWellKnownPathsAsync(
        IBowireOpenApiAdapter adapter, string origin, List<string>? details, CancellationToken ct)
    {
        // Fire every candidate at once instead of walking them one 3s timeout
        // at a time. A single slow or hanging path used to serialise onto all
        // the others — worst case 8 paths × ProbeTimeout = 24s, comfortably
        // past core's 8s discovery ceiling, so a served-but-late origin got
        // dropped as "no services" under load (#585). Concurrent dispatch
        // bounds the whole sweep to a single ProbeTimeout window.
        var probes = new (string ProbeUrl, Task<(BowireOpenApiDiscoveryResult? Result, string? Detail)> Pending)[
            WellKnownOpenApiPaths.Length];
        for (var i = 0; i < WellKnownOpenApiPaths.Length; i++)
        {
            var probeUrl = origin + WellKnownOpenApiPaths[i];
            probes[i] = (probeUrl, TryDiscoverAtAsync(adapter, probeUrl, ct));
        }

        // Observe the results in most-common-first order so the earliest path
        // that yields a parseable spec wins deterministically, even when a
        // later path happened to answer sooner. Misses come back fast (a 404,
        // not the full timeout), so the walk seldom waits past the winner.
        for (var i = 0; i < probes.Length; i++)
        {
            var (result, _) = await probes[i].Pending.ConfigureAwait(false);
            if (result is not null) return (probes[i].ProbeUrl, result);
        }

        // Nothing parsed. Drain each already-completed probe in priority order
        // and record its miss line, so the #544 breakdown reads the same way
        // regardless of which probe happened to settle first.
        if (details is not null)
        {
            foreach (var (_, pending) in probes)
            {
                var (_, detail) = await pending.ConfigureAwait(false);
                if (detail is not null) details.Add(detail);
            }
        }

        return (string.Empty, null);
    }

    /// <summary>
    /// One attempt at the adapter's FetchAndDiscoverAsync wrapped in a
    /// per-probe timeout + try/catch so a single misbehaving probe URL
    /// (timeout, DNS failure, 500…) can't take down the rest of the sweep.
    /// </summary>
    private async Task<(BowireOpenApiDiscoveryResult? Result, string? Detail)> TryDiscoverAtAsync(
        IBowireOpenApiAdapter adapter, string probeUrl, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ProbeTimeout);
        try
        {
            var result = await adapter.FetchAndDiscoverAsync(probeUrl, _http, cts.Token).ConfigureAwait(false);
            // The quiet miss, and the common one. Both shipped adapters funnel
            // a non-success status, a network error and a parse failure through
            // OpenApiDiscovery.FetchAndParseAsync, which answers `null` rather
            // than throwing. Hand the miss line back to the sweep — running
            // concurrently, the probes must not share-mutate the accumulator,
            // so the caller records them in priority order (#544).
            return result is null ? (null, $"no document at {probeUrl}") : (result, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Per-probe timeout fired (the linked CancelAfter, not the caller's
            // token) — this path is out, the concurrent walk moves on.
            RestProbeLog.Debug($"probe timeout: {probeUrl}");
            return (null, $"probe timeout: {probeUrl}");
        }
        catch (Exception ex)
        {
            // HttpRequestException (network unreachable, DNS, refused),
            // 5xx that the adapter surfaces as a throw, JSON / YAML parse
            // crash — record at debug level so the sweep keeps going.
            RestProbeLog.Debug($"probe failed: {probeUrl} ({ex.GetType().Name})");
            return (null, $"probe failed: {probeUrl} ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// True when <paramref name="url"/> already looks like an OpenAPI / Swagger
    /// document URL — by path suffix (<c>.json / .yaml / .yml</c>) or by a
    /// substring marker (<c>swagger / openapi / api-docs</c>). Skips the
    /// probe sweep so a user-supplied <c>/foo.json</c> that came back as
    /// non-OpenAPI doesn't trigger 8 superfluous round-trips against the
    /// origin.
    /// </summary>
    private static bool LooksLikeSpecUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        var path = uri.AbsolutePath;
        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Contains("swagger", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Contains("openapi", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Contains("api-docs", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Extract the scheme+authority origin from <paramref name="url"/>.
    /// Returns false when the input isn't a usable absolute URL — probing
    /// only makes sense when we have a real origin to swap paths against.
    /// </summary>
    private static bool TryGetOrigin(string url, out string origin)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            origin = $"{uri.Scheme}://{uri.Authority}";
            return true;
        }
        origin = string.Empty;
        return false;
    }

    /// <summary>
    /// Determines the URL Bowire will fire HTTP requests at when invoking a
    /// REST method. Priority:
    /// 1. <c>servers[0].url</c> from the OpenAPI document (most reliable;
    ///    pre-resolved by the adapter, passed in as <paramref name="fromSpec"/>)
    /// 2. The origin (scheme://host:port) of the document URL itself
    /// </summary>
    private static string ResolveApiBaseUrl(string docUrl, string? fromSpec)
    {
        if (!string.IsNullOrEmpty(fromSpec))
        {
            if (Uri.IsWellFormedUriString(fromSpec, UriKind.Absolute))
                return fromSpec.TrimEnd('/');

            // Relative server URL — resolve against the doc URL
            if (Uri.TryCreate(docUrl, UriKind.Absolute, out var docUri)
                && Uri.TryCreate(docUri, fromSpec, out var combined))
            {
                return combined.ToString().TrimEnd('/');
            }
        }

        // No usable servers entry — strip the path off the doc URL and use the origin
        if (Uri.TryCreate(docUrl, UriKind.Absolute, out var fallbackUri))
        {
            return $"{fallbackUri.Scheme}://{fallbackUri.Authority}";
        }
        return docUrl;
    }

    /// <inheritdoc />
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        // #256 — Ad-hoc REST routing. When the operator drops a freeform
        // request without a discovered OpenAPI document, the freeform
        // builder sends an empty service + an HTTP verb (GET / POST /
        // …) as the 'method'. Detect that shape and skip the schema-
        // index lookup entirely; RestInvoker.InvokeAdHocAsync fires
        // a plain HttpClient call against the supplied serverUrl.
        // gRPC / GraphQL / other protocols' freeform flows still need
        // a service+method pair, so the convention is REST-specific.
        //
        // #1055 — an imported request (Postman, Insomnia, Bruno, Yaak, .http)
        // is saved with its URL as the service and again as the server URL.
        // That is ad hoc as well: a discovered OpenAPI service is a tag
        // name, never an absolute URL, so the two shapes cannot meet. The
        // server URL is the one the caller substituted variables into, so it
        // is the target; the service only when no server URL came along.
        if (IsAdHocVerb(method) && (string.IsNullOrEmpty(service) || IsAbsoluteHttpUrl(service)))
        {
            var body = jsonMessages.Count > 0 ? jsonMessages[0] : null;
            var target = string.IsNullOrEmpty(serverUrl) ? service : serverUrl;
            return await RestInvoker.InvokeAdHocAsync(_http, target, method, body, metadata, ct)
                .ConfigureAwait(false);
        }

        // Embedded path: when running in-process, prime the embedded cache on
        // the fly if Discover hasn't been called yet. Lookup by (service, method)
        // hits the empty-key cache that EmbeddedDiscovery populates.
        if (!_cache.ContainsKey(string.Empty))
        {
            var embeddedServices = await DiscoverEmbeddedAsync(ct).ConfigureAwait(false);
            if (embeddedServices.Count > 0) CacheEmbeddedSchemas(embeddedServices);
        }

        if (_cache.TryGetValue(string.Empty, out var embeddedCache)
            && embeddedCache.Index.TryGetValue(service + "::" + method, out var embeddedMethod))
        {
            return await RestInvoker.InvokeAsync(_http, serverUrl, embeddedMethod, jsonMessages, metadata, ct)
                .ConfigureAwait(false);
        }

        if (!_cache.TryGetValue(serverUrl, out var cache))
        {
            // Cold cache — discover lazily so the first call after a server URL
            // change still works without forcing the user to refresh services first.
            await DiscoverInternalAsync(serverUrl, ct).ConfigureAwait(false);
            _cache.TryGetValue(serverUrl, out cache);
        }

        if (cache is null)
        {
            return new InvokeResult(
                Response: null,
                DurationMs: 0,
                Status: "Error",
                Metadata: new Dictionary<string, string>
                {
                    ["error"] = "No OpenAPI document found at " + serverUrl
                });
        }

        if (!cache.Index.TryGetValue(service + "::" + method, out var methodInfo))
        {
            return new InvokeResult(
                Response: null,
                DurationMs: 0,
                Status: "Error",
                Metadata: new Dictionary<string, string>
                {
                    ["error"] = "Unknown REST method: " + service + "/" + method
                });
        }

        // Use the OpenAPI servers[0] base URL when present — that's the actual
        // API endpoint, even if the OpenAPI doc was hosted somewhere else.
        var effectiveBase = cache.ApiBaseUrl ?? serverUrl;
        return await RestInvoker.InvokeAsync(_http, effectiveBase, methodInfo, jsonMessages, metadata, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        => AsyncEnumerable.Empty<string>();

    /// <inheritdoc />
    public Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);

    /// <summary>
    /// Dispose the lazily-built <see cref="HttpClient"/>. The registry that
    /// owns the plugin instance disposes the plugin at host shutdown — same
    /// pattern as other long-lived HTTP-based protocol plugins.
    /// </summary>
    public void Dispose()
    {
        _http.Dispose();
    }

    /// <summary>
    /// <see cref="IInlineHttpInvoker"/> implementation. Lets the BowireApi
    /// /api/invoke endpoint dispatch a generic <see cref="BowireMethodInfo"/>
    /// over HTTP — used by the gRPC plugin's transcoded methods so the same
    /// call can be tested via gRPC OR via HTTP. The method info is supplied
    /// inline by the JS layer; no cache lookup happens.
    /// </summary>
    public Task<InvokeResult> InvokeHttpAsync(
        string serverUrl,
        BowireMethodInfo methodInfo,
        List<string> jsonMessages,
        Dictionary<string, string>? metadata,
        CancellationToken ct = default)
    {
        return RestInvoker.InvokeAsync(_http, serverUrl, methodInfo, jsonMessages, metadata, ct);
    }

    // A URL with a scheme, or one that still carries a {{variable}} where
    // the scheme and host go (an import keeps "{{host}}/api/echo" as written).
    private static bool IsAbsoluteHttpUrl(string service) =>
        service.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || service.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || service.StartsWith("{{", StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="token"/> looks like one of the seven
    /// standard HTTP verbs. Drives the schema-free ad-hoc routing
    /// branch in <see cref="InvokeAsync"/> (#256).
    /// </summary>
    private static bool IsAdHocVerb(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var t = token.Trim();
        return string.Equals(t, "GET", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "POST", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "PUT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "DELETE", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "PATCH", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "HEAD", StringComparison.OrdinalIgnoreCase)
            || string.Equals(t, "OPTIONS", StringComparison.OrdinalIgnoreCase);
    }
}

internal sealed record RestSchemaCache(
    List<BowireServiceInfo> Services,
    Dictionary<string, BowireMethodInfo> Index,
    string ApiBaseUrl);
