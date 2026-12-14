// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Protocol.Sse;

/// <summary>
/// Bowire protocol plugin for Server-Sent Events (SSE).
/// Discovers SSE endpoints via <see cref="SseEndpointAttribute"/>, <c>Produces("text/event-stream")</c>
/// metadata, or manual registration. Auto-discovered by <see cref="BowireProtocolRegistry"/>.
/// Also implements <see cref="IInlineSseSubscriber"/> so other plugins (MCP
/// notifications, GraphQL graphql-sse subscriptions) can reuse the SSE
/// event-stream parser via <see cref="BowireProtocolRegistry.FindSseSubscriber"/>
/// without taking a compile-time dependency on this assembly.
/// </summary>
// CA1001: _http lives for the lifetime of the protocol registry, which is
// the lifetime of the host process. Adding IDisposable to IBowireProtocol
// just to dispose a singleton at shutdown would ripple through every plugin
// without payoff.
#pragma warning disable CA1001
public sealed class BowireSseProtocol : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IInlineSseSubscriber
#pragma warning restore CA1001
{
    /// <summary>The method types the freeform form offers (#995); the workbench has its own form for this protocol.</summary>
    public BowireManualEntryForm DescribeManualEntry() => BowireManualEntryForm.ForMethodTypes("ServerStreaming");

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Full;

    private static readonly List<SseEndpointInfo> s_registeredEndpoints = [];
    private IServiceProvider? _serviceProvider;

    // Built lazily from BowireHttpClientFactory in Initialize() so the
    // localhost-cert opt-in (Bowire:TrustLocalhostCert) reaches the
    // certificate validation callback. SSE connections are long-lived, so
    // a 1-hour timeout — short enough that an actual broken connection
    // eventually surfaces, long enough that legitimate keep-alive
    // streams (every 5 s) keep the channel open indefinitely.
    private HttpClient _http = Kuestenlogik.Bowire.Net.BowireHttpClientFactory.Create(null, "sse", TimeSpan.FromHours(1));

    /// <inheritdoc />
    public string Name => "SSE";
    /// <inheritdoc />
    public string Description => "Server-Sent Events — subscribe to a one-way server-pushed event stream.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.sse.description";
    /// <inheritdoc />
    public string Id => "sse";

    // SSE has no official logo; one-way broadcast glyph matches the site card.
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 24 24" fill="none" stroke="#fb923c" stroke-width="1.5" width="16" height="16" aria-hidden="true"><path d="M5 8h14l-4-4"/><path d="M5 12h10"/><path d="M5 16h6"/></svg>""";

    /// <summary>
    /// Endpoints registered statically via <see cref="RegisterEndpoint"/>.
    /// </summary>
    internal static IReadOnlyList<SseEndpointInfo> RegisteredEndpoints => s_registeredEndpoints;

    /// <summary>
    /// Register an SSE endpoint for Bowire discovery.
    /// Call before <c>MapBowire()</c> or during startup.
    /// </summary>
    public static void RegisterEndpoint(SseEndpointInfo endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        s_registeredEndpoints.Add(endpoint);
    }

    /// <summary>
    /// Clears all statically registered endpoints. Primarily for testing.
    /// </summary>
    internal static void ClearRegisteredEndpoints() => s_registeredEndpoints.Clear();

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
    {
        _serviceProvider = serviceProvider;
        var config = serviceProvider?.GetService<IConfiguration>();
        _http = BowireHttpClientFactory.Create(config, Id, TimeSpan.FromHours(1));
    }

    /// <summary>
    /// Side-channel marker the discovery endpoint appends to the URL when
    /// the caller explicitly hinted <c>sse@…</c>. DiscoverAsync has no
    /// hint parameter, and the ad-hoc fallback below must never fire on
    /// the hint-less all-plugins fan-out (any URL that happens to answer
    /// text/event-stream — legacy MCP SSE transport, graphql-sse — would
    /// grow a phantom "SSE Endpoints" service next to the owning
    /// plugin's real one).
    /// </summary>
    /// <remarks>
    /// Reads the shared <see cref="BowireMetadataKeys.PluginHint"/> marker
    /// rather than a private one. The private version needed a constant here
    /// and a matching literal in BowireDiscoveryEndpoints, kept together by a
    /// comment; SignalR had a second copy of the same arrangement, and the
    /// third plugin to want this bit got it wrong instead.
    /// </remarks>
    /// <inheritdoc />
    public Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
        => DiscoverAsync(serverUrl, showInternalServices, null, ct);

    /// <summary>
    /// Was this plugin the one the caller pinned with <c>hint@url</c>?
    /// </summary>
    /// <remarks>
    /// Read from metadata, not from the URL. A marker on the URL is
    /// dialled by whichever plugin receives it unless that plugin strips
    /// it, so a marker is only safe where it has an owner; metadata is a
    /// bag the plugin reads and never a string it sends.
    /// </remarks>
    private bool IsPinnedToThisPlugin(IReadOnlyDictionary<string, string>? metadata)
        => metadata is not null
            && metadata.TryGetValue(BowireMetadataKeys.PluginHint, out var pinned)
            && string.Equals(pinned, Id, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
    {
        // Read from the bag, so nothing needs stripping: the self-origin
        // check, the probe, OriginUrl and the ad-hoc method path all see
        // the URL the caller typed.
        var hinted = IsPinnedToThisPlugin(metadata);

        // serverUrl threaded into Discover so the self-origin gate inside
        // can decide whether to scan the local EndpointDataSource — see
        // the comment block on SseEndpointDiscovery.Discover.
        var services = SseEndpointDiscovery.Discover(s_registeredEndpoints, _serviceProvider, serverUrl);

        // Separate-target mode (`bowire --url sse@https://host/stream`):
        // the local-endpoint scan above is self-origin-gated, so an
        // external URL yields nothing even though the plugin ran — the
        // documented standalone flow dead-ended in a 502. Mirror the
        // WebSocket plugin's ad-hoc fallback; but SSE has no dedicated
        // URI scheme to key on, so this only runs for an explicit sse@
        // hint AND only after the server confirms it actually speaks
        // text/event-stream.
        if (hinted
            && services.Count == 0
            && IsHttpUrl(serverUrl)
            && !Helpers.SelfOriginCheck.IsSelfOrigin(serverUrl, _serviceProvider)
            && await SpeaksEventStreamAsync(serverUrl, ct).ConfigureAwait(false))
        {
            services.Add(SseEndpointDiscovery.BuildAdHocService(serverUrl));
        }

        foreach (var svc in services)
            svc.OriginUrl ??= serverUrl;

        return services;
    }

    /// <summary>
    /// Probes the URL with <c>Accept: text/event-stream</c> and reports
    /// whether the server answers with an event-stream content type.
    /// Headers-only read — SSE endpoints stream forever, so the body is
    /// never awaited; disposing the response drops the connection.
    /// </summary>
    private async Task<bool> SpeaksEventStreamAsync(string serverUrl, CancellationToken ct)
    {
        try
        {
            // Own deadline: _http.Timeout is one hour (sized for the
            // long-lived subscription streams), and not every discovery
            // caller passes a bounded token — a header-stalling server
            // must not wedge discovery.
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(TimeSpan.FromSeconds(4));
            using var request = new HttpRequestMessage(HttpMethod.Get, serverUrl);
            request.Headers.Accept.ParseAdd("text/event-stream");
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, probeCts.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode
                && string.Equals(
                    response.Content.Headers.ContentType?.MediaType,
                    "text/event-stream",
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (HttpRequestException) { return false; }
        catch (OperationCanceledException) { return false; }
        catch (UriFormatException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private static bool IsHttpUrl(string url) =>
        !string.IsNullOrEmpty(url) &&
        (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
         url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        // SSE is streaming-only — unary invocation is not applicable
        return Task.FromResult(new InvokeResult(
            null, 0,
            "SSE endpoints are streaming only. Use the streaming view to subscribe.",
            new Dictionary<string, string>()));
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var url = ResolveUrl(serverUrl, method, jsonMessages);

        await using var subscriber = new SseSubscriber(_http);
        await foreach (var evt in subscriber.SubscribeAsync(url, metadata, ct))
            yield return evt;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> SubscribeAsync(
        string url,
        Dictionary<string, string>? headers,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        // Cross-plugin entry point — open a brand-new SseSubscriber so the
        // caller's lifetime is independent of any other in-flight stream.
        await using var subscriber = new SseSubscriber(_http);
        await foreach (var evt in subscriber.SubscribeAsync(url, headers, ct))
            yield return evt;
    }

    /// <inheritdoc />
    public Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
    {
        // SSE is unidirectional (server -> client), no interactive channel
        return Task.FromResult<IBowireChannel?>(null);
    }

    /// <summary>
    /// Whether <paramref name="path"/> lies in the same tree as the path of
    /// <paramref name="serverUrl"/> (the same first segment), so it is a path
    /// from the host's root; <paramref name="origin"/> is the URL's scheme and authority.
    /// </summary>
    private static bool SharesFirstSegment(string serverUrl, string path, out string origin)
    {
        origin = "";
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)) return false;
        var first = uri.AbsolutePath.Trim('/').Split('/')[0];
        if (first.Length == 0) return false;
        origin = uri.GetLeftPart(UriPartial.Authority);
        return path.StartsWith("/" + first + "/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path.TrimEnd('/'), "/" + first, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resolves the SSE endpoint URL from the method's full name and optional JSON body override.
    /// The method FullName is encoded as "SSE{path}" (e.g., "SSE/events/ticker").
    /// </summary>
    private string ResolveUrl(string serverUrl, string method, List<string> jsonMessages)
    {
        // The frontend's invokeStreaming sends method.name (the human-readable
        // label, e.g. 'Slow keep-alive tick…') rather than method.fullName
        // (the route-bearing 'SSE/events/heartbeat'). Run discovery to recover
        // the path the same way /api/services would — covers both manual
        // RegisterEndpoint registrations and Produces("text/event-stream")
        // auto-discovered endpoints. Fall back to the legacy fullName parse
        // for callers that still pass the synthesised 'SSE/...' shape.
        string path;
        // Resolve serverUrl too so the self-origin gate matches the
        // DiscoverAsync path (only return local-scanned endpoints when
        // the streaming target is the workbench host itself).
        var match = SseEndpointDiscovery.Discover(s_registeredEndpoints, _serviceProvider, serverUrl)
            .SelectMany(s => s.Methods)
            .FirstOrDefault(m =>
                string.Equals(m.Name, method, StringComparison.Ordinal) ||
                string.Equals(m.FullName, method, StringComparison.Ordinal));
        if (match is not null)
        {
            // FullName is "SSE{path}" — strip the prefix to get the route.
            path = match.FullName.StartsWith("SSE", StringComparison.Ordinal)
                ? match.FullName[3..]
                : match.FullName;
        }
        else if (method.StartsWith("SSE", StringComparison.Ordinal))
        {
            path = method[3..];
        }
        else
        {
            path = method.StartsWith('/') ? method : "/" + method;
        }

        // Ad-hoc separate-target case: the connection URL already IS the
        // endpoint (the method path was derived from the URL itself) —
        // appending it again would double the path. The leading '/' in
        // `path` keeps this from matching partial segments; both sides
        // are slash-trimmed because the ad-hoc path keeps the URL's
        // trailing slash while serverUrl loses it here.
        var trimmed = serverUrl.TrimEnd('/');
        var url = trimmed.EndsWith(path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : SharesFirstSegment(trimmed, path, out var origin)
                // A sibling of the endpoint the URL names (a catalogue entry is
                // one endpoint; discovery there finds the others): its path is
                // from the host's root, not below the endpoint.
                ? origin + path
                : trimmed + path;

        // Allow URL override from the request body. The override is
        // only honoured when it's an absolute http(s) URL or a path
        // anchored at root ('/...'). Bare strings — e.g. the form
        // builder echoes back the schema type name 'string' when the
        // user never typed anything into an optional field — would
        // otherwise concatenate to an invalid URI like
        // 'https://localhost:5114string' and surface as a confusing
        // 'Invalid port specified' on Execute. Ignoring garbage here
        // keeps the default endpoint working out of the box.
        if (jsonMessages.Count > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(jsonMessages[0]);
                if (doc.RootElement.TryGetProperty("url", out var urlProp))
                {
                    var customUrl = urlProp.GetString();
                    if (!string.IsNullOrEmpty(customUrl))
                    {
                        if (customUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                            url = customUrl;
                        else if (customUrl.StartsWith('/'))
                            url = serverUrl.TrimEnd('/') + customUrl;
                        // else: bare string, treat as 'no override'
                    }
                }
            }
            catch (JsonException)
            {
                // Malformed JSON — ignore and use the default URL
            }
        }

        return url;
    }
}
