// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Protocol.Soap;

/// <summary>
/// Bowire protocol plugin for SOAP / WSDL 1.1 endpoints. Discovery
/// fetches the WSDL document (either the URL the user typed directly,
/// or the URL with <c>?wsdl</c> appended), parses PortType operations
/// + SOAP bindings into <see cref="BowireServiceInfo"/> entries, and
/// invocation wraps the JSON-form payload in a SOAP envelope before
/// POSTing it to the operation endpoint.
/// </summary>
/// <remarks>
/// <para>
/// SOAP 1.1 is the default wire version; passing <c>soap_version=1.2</c>
/// in the invoke metadata flips both the envelope namespace and the
/// Content-Type header per WS-I BP 1.1.
/// </para>
/// <para>
/// Streaming and channel surfaces aren't part of the SOAP wire — every
/// SOAP operation is request/response. The plugin returns empty
/// streams + null channels accordingly.
/// </para>
/// </remarks>
public sealed class BowireSoapProtocol : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IBowireUploadedSchemaReader, IBowireRequestPreview, IDisposable
{
    /// <summary>The stored kind of an uploaded WSDL (#994).</summary>
    internal const string WsdlKind = "wsdl";

    private static readonly XNamespace Wsdl11 = "http://schemas.xmlsoap.org/wsdl/";

    /// <summary>
    /// The service's WSDL saved to a file, for a service that does not
    /// serve it at <c>?wsdl</c> (#994).
    /// </summary>
    public IReadOnlyList<BowireUploadedSchemaKind> UploadedSchemaKinds { get; } =
        [new(WsdlKind, "WSDL", [".wsdl"])];

    /// <summary>
    /// A WSDL 1.1 document's root element is <c>definitions</c> in the WSDL
    /// namespace, which is what tells one saved as <c>.xml</c> from an EDMX
    /// model.
    /// </summary>
    public bool LooksLikeUploadedSchema(string kind, ReadOnlyMemory<byte> document)
        => BowireUploadedSchemas.XmlRoot(document) is { LocalName: "definitions" } root
            && root.Namespace == Wsdl11.NamespaceName;

    /// <summary>
    /// The port types an uploaded WSDL declares, as discovery reports them
    /// from <c>?wsdl</c>.
    /// </summary>
    public IReadOnlyList<BowireServiceInfo> ReadUploadedSchema(
        string kind, ReadOnlyMemory<byte> document, string sourceName)
        => WsdlParser.Parse(ParseWsdl(document), originUrl: null);

    /// <exception cref="FormatException">The document is not a WSDL 1.1 document.</exception>
    private static XDocument ParseWsdl(ReadOnlyMemory<byte> document)
    {
        XDocument parsed;
        try
        {
            using var stream = new MemoryStream(document.ToArray(), writable: false);
            using var reader = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
            {
                // A schema file is data from outside: no DTD, no external
                // entity, nothing fetched while reading it.
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            parsed = XDocument.Load(reader);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormatException("Not a WSDL document: it is not XML. " + ex.Message, ex);
        }

        if (parsed.Root is null || parsed.Root.Name != Wsdl11 + "definitions")
        {
            throw new FormatException(
                "Not a WSDL 1.1 document: its root element is "
                + (parsed.Root is null ? "missing" : "<" + parsed.Root.Name.LocalName + ">")
                + ", not <definitions> in " + Wsdl11.NamespaceName + ". WSDL 2.0 is not read.");
        }
        return parsed;
    }

    // #994 - the SOAPAction and target namespace of each operation in the
    // uploaded WSDLs, keyed on what is stored.
    private readonly Lock _uploadedLock = new();
    private string? _uploadedFor;
    private IReadOnlyDictionary<string, SoapOperationAddress> _uploadedAddresses =
        new Dictionary<string, SoapOperationAddress>();

    private IReadOnlyDictionary<string, SoapOperationAddress> UploadedAddresses()
    {
        var docs = BowireUploadedSchemas.GetAll(WsdlKind);
        var stored = string.Join(",", docs.Select(d => d.Id));

        lock (_uploadedLock)
        {
            if (string.Equals(_uploadedFor, stored, StringComparison.Ordinal)) return _uploadedAddresses;

            var all = new Dictionary<string, SoapOperationAddress>(StringComparer.Ordinal);
            foreach (var doc in docs)
            {
                try
                {
                    foreach (var (key, address) in SoapOperationAddresses.Parse(ParseWsdl(doc.Document)))
                        all.TryAdd(key, address);
                }
                catch (FormatException)
                {
                    // Refused at upload if it never read; skipped if it
                    // stopped reading since.
                }
            }

            _uploadedFor = stored;
            _uploadedAddresses = all;
            return all;
        }
    }

    /// <inheritdoc />
    public BowireManualEntryForm DescribeManualEntry() => SoapManualEntry.Form;

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Full;

    private HttpClient _http = Kuestenlogik.Bowire.Net.BowireHttpClientFactory.Create(null, "soap", TimeSpan.FromSeconds(30));

    // #1000 - the SOAPAction and target namespace of each operation, per WSDL
    // URL. Discovery fills it; an invoke that arrives first (the CLI, a flow,
    // a recording) loads the WSDL once itself. A URL without a WSDL caches
    // as empty, so a call typed in by hand does not fetch it again each time.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<IReadOnlyDictionary<string, SoapOperationAddress>>> _addresses =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string Name => "SOAP";
    /// <inheritdoc />
    public string Description => "Legacy SOAP services — WSDL discovery + envelope invoke.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.soap.description";

    /// <summary>
    /// Resolved in <see cref="Initialize"/>; null when the host registered
    /// none, which is every call before #640 and still the CLI's case.
    /// </summary>
    private IBowirePluginSettings? _settings;
    /// <inheritdoc />
    public string Id => "soap";

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
    {
        var config = serviceProvider?.GetService<IConfiguration>();
        _http = BowireHttpClientFactory.Create(config, Id, TimeSpan.FromSeconds(30));
        _settings = serviceProvider?.GetService<IBowirePluginSettings>();
    }

    /// <summary>
    /// Dispose the lazily-built <see cref="HttpClient"/>. Owners (registry
    /// or test 'using var') release the handler at scope exit.
    /// </summary>
    public void Dispose()
    {
        _http.Dispose();
    }

    // Generic SOAP mark — envelope outline with the "SOAP" word inside,
    // no vendor branding. Kept monochrome so it picks up the sidebar's
    // currentColor.
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" width="16" height="16" aria-hidden="true"><path d="M3 6l9 5 9-5"/><rect x="3" y="6" width="18" height="13" rx="1"/><path d="M8 13h8"/><path d="M8 16h5"/></svg>""";

    /// <inheritdoc />
    public IReadOnlyList<BowirePluginSetting> Settings =>
    [
        new("defaultSoapVersion", "Default SOAP version",
            "Envelope namespace used when the WSDL doesn't pin one",
            "string", "1.1")
        {
            LabelKey = "plugin.soap.defaultSoapVersion.label",
            DescriptionKey = "plugin.soap.defaultSoapVersion.desc",
        },
    ];

    /// <inheritdoc />
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        if (!TryResolveWsdlUri(serverUrl, out var wsdlUri)) return [];

        string text;
        try
        {
            using var resp = await _http.GetAsync(wsdlUri, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return [];
            text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return [];
        }

        XDocument doc;
        try { doc = XDocument.Parse(text); }
        catch (System.Xml.XmlException) { return []; }

        _addresses[wsdlUri.AbsoluteUri] = Task.FromResult(SoapOperationAddresses.Parse(doc));
        return WsdlParser.Parse(doc, serverUrl);
    }

    /// <summary>
    /// The address of <paramref name="operation"/> from the WSDL behind
    /// <paramref name="serverUrl"/>, loading it when discovery has not; null
    /// when there is no WSDL or it does not name the operation.
    /// </summary>
    private async Task<SoapOperationAddress?> FindAddressAsync(string serverUrl, string service, string operation)
    {
        // #994 - an uploaded WSDL first: it is how the workbench listed the
        // operation, and it spares a service without ?wsdl the request.
        if (SoapOperationAddresses.Find(UploadedAddresses(), service, operation) is { } uploaded)
            return uploaded;

        if (!TryResolveWsdlUri(serverUrl, out var wsdlUri)) return null;
        var addresses = await _addresses.GetOrAdd(wsdlUri.AbsoluteUri, _ => LoadAddressesAsync(wsdlUri)).ConfigureAwait(false);
        return SoapOperationAddresses.Find(addresses, service, operation);
    }

    // Shared by every caller of one URL, so it runs on its own deadline rather
    // than on the token of whichever call happened to start it.
    private async Task<IReadOnlyDictionary<string, SoapOperationAddress>> LoadAddressesAsync(Uri wsdlUri)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await _http.GetAsync(wsdlUri, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new Dictionary<string, SoapOperationAddress>();
            var text = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return SoapOperationAddresses.Parse(XDocument.Parse(text));
        }
        // A missing, slow or malformed WSDL only means there is nothing to
        // fill in: the call goes out with what its metadata says.
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Xml.XmlException)
        {
            return new Dictionary<string, SoapOperationAddress>();
        }
    }

    // #1064 — what a call sends: the endpoint, the SOAP version and action,
    // and the envelope. One place, so a code snippet (PrepareRequestAsync)
    // sends exactly what InvokeAsync does.
    private sealed record PreparedCall(Uri Endpoint, string SoapVersion, string SoapAction, string Envelope);

    private async Task<PreparedCall?> PrepareCallAsync(
        string serverUrl, string service, string method,
        IReadOnlyList<string> jsonMessages, IReadOnlyDictionary<string, string>? metadata)
    {
        if (!TryResolveEndpointUri(serverUrl, out var endpoint)) return null;

        // The user can override the wire endpoint via metadata (handy
        // when the WSDL was on host A but the actual service lives on
        // host B — common with on-prem mirrors).
        if (metadata?.TryGetValue("endpoint_url", out var overrideUrl) == true
            && Uri.TryCreate(overrideUrl, UriKind.Absolute, out var overrideUri))
        {
            endpoint = overrideUri;
        }

        // #640 — the per-call metadata still wins; the workspace's
        // defaultSoapVersion is what applies when the caller says nothing,
        // which is what the setting has always claimed to do.
        var soapVersion = metadata?.GetValueOrDefault("soap_version")
            ?? _settings?.GetValue(Id, "defaultSoapVersion")
            ?? "1.1";
        var soapAction = metadata?.GetValueOrDefault("soap_action");
        var targetNamespace = metadata?.GetValueOrDefault("target_namespace");

        var bodyXml = jsonMessages.Count > 0 ? jsonMessages[0] : "";
        var operation = ExtractOperationName(method);

        // #1000 - what the metadata does not say comes from the WSDL; what it
        // says wins.
        if (soapAction is null || targetNamespace is null)
        {
            var address = await FindAddressAsync(serverUrl, service, operation).ConfigureAwait(false);
            soapAction ??= address?.SoapAction;
            targetNamespace ??= address?.TargetNamespace;
        }
        soapAction ??= "";
        targetNamespace ??= "";
        var envelope = SoapEnvelopeBuilder.BuildRequestEnvelope(
            operation, targetNamespace, bodyXml, soapVersion);
        return new PreparedCall(endpoint, soapVersion, soapAction, envelope);
    }

    /// <summary>
    /// #1064 — the request a call would send, for a code snippet: the
    /// envelope, its content type for the SOAP version and, in SOAP 1.1, the
    /// <c>SOAPAction</c> header.
    /// </summary>
    public async Task<BowirePreparedRequest?> PrepareRequestAsync(
        string serverUrl, string service, string method,
        IReadOnlyList<string> jsonMessages, IReadOnlyDictionary<string, string>? metadata,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(jsonMessages);
        var call = await PrepareCallAsync(serverUrl, service, method, jsonMessages, metadata).ConfigureAwait(false);
        if (call is null) return null;
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Content-Type"] = SoapEnvelopeBuilder.ContentTypeFor(call.SoapVersion, call.SoapAction),
        };
        if (call.SoapVersion != "1.2") headers["SOAPAction"] = "\"" + call.SoapAction + "\"";
        return new BowirePreparedRequest("POST", call.Endpoint.AbsoluteUri, headers, call.Envelope);
    }

    /// <inheritdoc />
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        var startedAt = DateTime.UtcNow;
        var call = await PrepareCallAsync(serverUrl, service, method, jsonMessages, metadata).ConfigureAwait(false);
        if (call is null)
        {
            return new InvokeResult(null, 0,
                "Could not parse SOAP endpoint URL '" + serverUrl + "'", new());
        }
        var (endpoint, soapVersion, soapAction, envelope) = (call.Endpoint, call.SoapVersion, call.SoapAction, call.Envelope);

        using var content = new StringContent(envelope, SoapEnvelopeBuilder.Utf8NoBom);
        content.Headers.ContentType =
            MediaTypeHeaderValue.Parse(SoapEnvelopeBuilder.ContentTypeFor(soapVersion, soapAction));

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
        // Headers from the metadata (auth helpers, custom headers) and the
        // Negotiate / NTLM / Digest credentials (#679). SOAP used to send none
        // of them, so an authenticated SOAP service was unreachable. The four
        // SOAP settings are read above and are not headers.
        Kuestenlogik.Bowire.Auth.BowireHttpAuth.ApplyMetadata(req, metadata, IsSoapSetting);
        // SOAP 1.1 spec: the SOAPAction header is required (may be empty
        // string, but the header itself must be present). SOAP 1.2 folds
        // it into Content-Type so we leave it off there.
        if (soapVersion != "1.2")
            req.Headers.TryAddWithoutValidation("SOAPAction", "\"" + soapAction + "\"");

        try
        {
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            var responseText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var parsed = SoapEnvelopeBuilder.ParseResponseEnvelope(responseText);
            var elapsedMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;

            var meta = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["http_status"] = ((int)resp.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["soap_version"] = soapVersion,
            };
            if (!string.IsNullOrEmpty(soapAction)) meta["soap_action"] = soapAction;

            // SOAP Faults surface as Status="Fault" + the fault XML in
            // the response field — same shape the JSON-RPC plugin uses
            // for application-level errors.
            var status = parsed.IsFault
                ? "Fault"
                : resp.IsSuccessStatusCode ? "OK" : "HTTP " + (int)resp.StatusCode;

            return new InvokeResult(parsed.Body, elapsedMs, status, meta);
        }
        catch (Exception ex)
        {
            var elapsedMs = (long)(DateTime.UtcNow - startedAt).TotalMilliseconds;
            return new InvokeResult(null, elapsedMs, ex.Message, new());
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        // SOAP has no streaming primitive — every operation is unary
        // request/response. WS-RM exists but is out of scope.
        return AsyncEnumerable.Empty<string>();
    }

    /// <inheritdoc />
    public Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);

    // ----- helpers ------------------------------------------------------

    /// <summary>
    /// Resolve the URL to fetch the WSDL from. If the user already
    /// typed a URL ending in <c>?wsdl</c> / <c>.wsdl</c>, take it
    /// verbatim. Otherwise append <c>?wsdl</c> — the most common
    /// convention across .NET/Java SOAP stacks.
    /// </summary>
    internal static bool TryResolveWsdlUri(string serverUrl, out Uri wsdlUri)
    {
        wsdlUri = null!;
        if (string.IsNullOrWhiteSpace(serverUrl)) return false;
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not "http" and not "https") return false;

        var hasWsdl = uri.Query.Contains("wsdl", StringComparison.OrdinalIgnoreCase)
            || uri.AbsolutePath.EndsWith(".wsdl", StringComparison.OrdinalIgnoreCase);
        wsdlUri = hasWsdl
            ? uri
            : new Uri(uri, uri.Query.Length == 0 ? uri.AbsolutePath + "?wsdl" : uri.AbsolutePath + uri.Query + "&wsdl");
        return true;
    }

    /// <summary>
    /// Resolve the URL the invoke POST should hit. We strip <c>?wsdl</c>
    /// off so the same workbench-side URL (the one the user pasted)
    /// works for both discovery and invocation. Callers can still
    /// override via the <c>endpoint_url</c> metadata field.
    /// </summary>
    internal static bool TryResolveEndpointUri(string serverUrl, out Uri endpointUri)
    {
        endpointUri = null!;
        if (string.IsNullOrWhiteSpace(serverUrl)) return false;
        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not "http" and not "https") return false;

        if (uri.Query.Contains("wsdl", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Query = "" };
            endpointUri = builder.Uri;
            return true;
        }
        endpointUri = uri;
        return true;
    }

    /// <summary>
    /// FullName comes through as <c>PortType/Operation</c> from
    /// discovery. Anything else is treated as a bare operation name
    /// the user typed.
    /// </summary>
    private static bool IsSoapSetting(string key) =>
        key.Equals("endpoint_url", StringComparison.OrdinalIgnoreCase)
        || key.Equals("soap_version", StringComparison.OrdinalIgnoreCase)
        || key.Equals("soap_action", StringComparison.OrdinalIgnoreCase)
        || key.Equals("target_namespace", StringComparison.OrdinalIgnoreCase);

    internal static string ExtractOperationName(string method)
    {
        if (string.IsNullOrEmpty(method)) return "";
        var slash = method.LastIndexOf('/');
        return slash >= 0 ? method[(slash + 1)..] : method;
    }
}
