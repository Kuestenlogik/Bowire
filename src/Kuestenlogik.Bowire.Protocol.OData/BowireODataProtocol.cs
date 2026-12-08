// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;

namespace Kuestenlogik.Bowire.Protocol.OData;

/// <summary>
/// Bowire protocol plugin for OData v4 services. Discovers entity sets
/// and operations via the $metadata endpoint, maps them to Bowire
/// services and methods.
///
/// Discovery: GET {baseUrl}/$metadata → parse EDMX → entity sets become
/// services, CRUD verbs (GET/POST/PATCH/DELETE) become methods, and the
/// functions and actions bound to an entity type or its collection become
/// additional methods of its set; unbound function and action imports form
/// one more service named after the container (#529).
///
/// Auto-discovered by <see cref="BowireProtocolRegistry"/>.
/// </summary>
public sealed class BowireODataProtocol : IBowireProtocol, IBowireManualEntry, Kuestenlogik.Bowire.Net.IBowireProxySupport, IBowireUploadedSchemaReader, IDisposable
{
    /// <summary>The method types the freeform form offers (#995); the workbench has its own form for this protocol.</summary>
    public BowireManualEntryForm DescribeManualEntry() => BowireManualEntryForm.ForMethodTypes("Unary");

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Full;

    // Built lazily from BowireHttpClientFactory in Initialize() so the
    // localhost-cert opt-in (Bowire:TrustLocalhostCert) reaches the
    // certificate validation callback. Discovery uses a 10 s timeout, but
    // invocations may be slower (server-side joins) — give them the default.
    private HttpClient _http = Kuestenlogik.Bowire.Net.BowireHttpClientFactory.Create(null, "odata");

    /// <summary>
    /// Declared key property name per entity set, captured during
    /// discovery. The invoke path needs it to (a) lift the addressing key
    /// out of a form payload that names it properly ("Id"), not "key", and
    /// (b) strip that same property from a PATCH body, where OData refuses
    /// it. Discovery and invoke run on the same plugin instance, so this
    /// survives between them; the invoke path degrades to a first-scalar
    /// heuristic when a caller invokes without discovering first. Whether
    /// the key is an Edm.String rides along so the URL quotes it however
    /// its value looks (#867).
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, EntityKey> _entitySetKeys =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record EntityKey(string Name, bool IsString);

    /// <summary>
    /// The parameter types of each discovered function and action, by method
    /// full name (#529): a function writes its parameters into the URL, where
    /// a string is quoted and a number or GUID is not. A call without a
    /// discovery first goes by the JSON value instead.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ODataOperations.Signature> _operations =
        new(StringComparer.Ordinal);

    /// <inheritdoc />
    public string Name => "OData";
    /// <inheritdoc />
    public string Description => "OData V4 entity-set queries, actions, and metadata-driven discovery.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.odata.description";
    /// <inheritdoc />
    public string Id => "odata";

    // OData has no official SVG; cylinder glyph ("queryable dataset") matches the site.
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 24 24" fill="none" stroke="#eab308" stroke-width="1.5" width="16" height="16" aria-hidden="true"><ellipse cx="12" cy="5" rx="9" ry="3"/><path d="M21 5v6c0 1.66-4.03 3-9 3s-9-1.34-9-3V5"/><path d="M21 11v6c0 1.66-4.03 3-9 3s-9-1.34-9-3v-6"/></svg>""";

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
    {
        var config = serviceProvider?.GetService<IConfiguration>();
        _http = BowireHttpClientFactory.Create(config, Id);
    }

    /// <summary>
    /// Dispose the lazily-built <see cref="HttpClient"/>. Owners (registry
    /// or test 'using var') release the handler at scope exit.
    /// </summary>
    public void Dispose()
    {
        _http.Dispose();
    }

    /// <inheritdoc />
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)) return [];
        var baseUrl = serverUrl.TrimEnd('/');
        if (!baseUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return [];

        try
        {
            // 10 s discovery timeout is plenty for an EDMX fetch — anything
            // longer is the server being broken, and we'd rather drop than
            // hang the discovery probe loop.
            using var discoveryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            discoveryCts.CancelAfter(TimeSpan.FromSeconds(10));

            var metadataUrl = baseUrl.EndsWith("$metadata", StringComparison.OrdinalIgnoreCase)
                ? baseUrl
                : baseUrl + "/$metadata";

            var resp = await _http.GetAsync(new Uri(metadataUrl), discoveryCts.Token);
            if (!resp.IsSuccessStatusCode) return [];

            var xml = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = XmlReader.Create(xml);

            if (!CsdlReader.TryParse(reader, out var model, out var errors))
                return [];

            // Strip /$metadata from the origin URL so invocations
            // route to the OData base (e.g. /odata/Products, not
            // /odata/$metadata/Products).
            var odataBase = baseUrl.EndsWith("/$metadata", StringComparison.OrdinalIgnoreCase)
                ? baseUrl[..^10]
                : baseUrl;
            return ServicesOf(model, odataBase);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// One service per entity set of <paramref name="model"/>, with the
    /// CRUD methods OData gives every set.
    /// </summary>
    /// <param name="model">The parsed EDMX.</param>
    /// <param name="odataBase">
    /// The service root the model was fetched from, or null for an uploaded
    /// model (#994), which names no server: the URL the workbench is pointed
    /// at then decides where a call goes.
    /// </param>
    private List<BowireServiceInfo> ServicesOf(IEdmModel model, string? odataBase)
    {
            var services = new List<BowireServiceInfo>();
            var container = model.EntityContainer;
            if (container is null) return [];

            // Each entity set → a service
            foreach (var entitySet in container.EntitySets())
            {
                var entityType = entitySet.EntityType;
                var methods = new List<BowireMethodInfo>();
                var inputFields = BuildFieldsFromType(entityType);

                // Remember the declared key so the invoke path can address
                // entities and keep the key out of PATCH bodies.
                var declaredKey = entityType.DeclaredKey?.FirstOrDefault();
                if (!string.IsNullOrEmpty(declaredKey?.Name))
                    _entitySetKeys[entitySet.Name] = new EntityKey(declaredKey.Name, declaredKey.Type.IsString());
                var inputType = new BowireMessageInfo(entityType.Name, entityType.FullName(), inputFields);
                var outputType = new BowireMessageInfo(entityType.Name + "Response", entityType.FullName() + "Response", inputFields);

                // Standard CRUD methods
                methods.Add(new BowireMethodInfo(
                    "GET", $"odata/{entitySet.Name}/GET", false, false, BuildEmptyInput(), outputType, "Unary")
                {
                    HttpMethod = "GET", HttpPath = $"/{entitySet.Name}",
                    Summary = $"Query {entitySet.Name} entities",
                    Description = "Supports $filter, $select, $expand, $orderby, $top, $skip"
                });
                methods.Add(new BowireMethodInfo(
                    "GET_BY_KEY", $"odata/{entitySet.Name}/GET_BY_KEY", false, false, BuildKeyInput(entityType), outputType, "Unary")
                {
                    HttpMethod = "GET", HttpPath = $"/{entitySet.Name}({{key}})",
                    Summary = $"Get {entitySet.Name} by key"
                });
                methods.Add(new BowireMethodInfo(
                    "POST", $"odata/{entitySet.Name}/POST", false, false, inputType, outputType, "Unary")
                {
                    HttpMethod = "POST", HttpPath = $"/{entitySet.Name}",
                    Summary = $"Create a new {entitySet.Name} entity"
                });
                methods.Add(new BowireMethodInfo(
                    "PATCH", $"odata/{entitySet.Name}/PATCH", false, false, inputType, outputType, "Unary")
                {
                    HttpMethod = "PATCH", HttpPath = $"/{entitySet.Name}({{key}})",
                    Summary = $"Update a {entitySet.Name} entity"
                });
                methods.Add(new BowireMethodInfo(
                    "DELETE", $"odata/{entitySet.Name}/DELETE", false, false, BuildKeyInput(entityType), BuildEmptyInput(), "Unary")
                {
                    HttpMethod = "DELETE", HttpPath = $"/{entitySet.Name}({{key}})",
                    Summary = $"Delete a {entitySet.Name} entity"
                });

                // #529 - the functions and actions bound to the entity type or
                // to a collection of it.
                foreach (var (operation, signature) in ODataOperations.BoundTo(model, entityType, entitySet.Name, BuildKeyInput(entityType)))
                {
                    _operations[operation.FullName] = signature;
                    methods.Add(operation);
                }

                var svc = new BowireServiceInfo(entitySet.Name, "odata", methods)
                {
                    Source = "odata",
                    OriginUrl = odataBase,
                    Description = $"OData entity set: {entitySet.Name} ({entityType.FullName()})"
                };
                services.Add(svc);
            }

            // #529 - unbound function and action imports, as one service named
            // after the container.
            var imports = new List<BowireMethodInfo>();
            foreach (var (operation, signature) in ODataOperations.Imports(container))
            {
                _operations[operation.FullName] = signature;
                imports.Add(operation);
            }
            if (imports.Count > 0)
            {
                services.Add(new BowireServiceInfo(container.Name, "odata", imports)
                {
                    Source = "odata",
                    OriginUrl = odataBase,
                    Description = $"OData function and action imports of {container.Name}",
                });
            }

            return services;
    }

    /// <summary>The stored kind of an uploaded EDMX document (#994).</summary>
    internal const string EdmxKind = "edmx";

    /// <summary>
    /// The service's <c>$metadata</c> document saved to a file, for a
    /// service that does not serve it (#994).
    /// </summary>
    public IReadOnlyList<BowireUploadedSchemaKind> UploadedSchemaKinds { get; } =
        [new(EdmxKind, "OData EDMX", [".edmx", ".csdl"])];

    /// <summary>
    /// An EDMX document's root element is <c>Edmx</c>, which is what tells
    /// one saved as <c>.xml</c> from a WSDL.
    /// </summary>
    public bool LooksLikeUploadedSchema(string kind, ReadOnlyMemory<byte> document)
        => BowireUploadedSchemas.XmlRoot(document) is { LocalName: "Edmx" };

    /// <summary>
    /// The entity sets an uploaded EDMX document declares, as discovery
    /// reports them from <c>$metadata</c>.
    /// </summary>
    public IReadOnlyList<BowireServiceInfo> ReadUploadedSchema(
        string kind, ReadOnlyMemory<byte> document, string sourceName)
        => ServicesOf(ParseEdmx(document), odataBase: null);

    /// <exception cref="FormatException">The document is not an EDMX model.</exception>
    private static IEdmModel ParseEdmx(ReadOnlyMemory<byte> document)
    {
        try
        {
            using var stream = new MemoryStream(document.ToArray(), writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                // A schema file is data from outside: no DTD, no external
                // entity, nothing fetched while reading it.
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            if (CsdlReader.TryParse(reader, out var model, out var errors)) return model;

            throw new FormatException(
                "Not an OData EDMX document: " + string.Join("; ", errors.Select(e => e.ErrorMessage)));
        }
        catch (XmlException ex)
        {
            throw new FormatException("Not an OData EDMX document: it is not XML. " + ex.Message, ex);
        }
    }

    /// <summary>
    /// Learn the entity keys of the uploaded models, for a call to an entity
    /// set that was never listed in this process: a flow, a recording, the
    /// command line.
    /// </summary>
    /// <remarks>
    /// Listing fills <see cref="_entitySetKeys"/> as a side effect, and a
    /// call that arrives first would address an entity without knowing its
    /// key is a string. Read once per set of stored documents.
    /// </remarks>
    private void LearnUploadedKeys()
    {
        var docs = BowireUploadedSchemas.GetAll(EdmxKind);
        if (docs.Count == 0) return;
        var stored = string.Join(",", docs.Select(d => d.Id));
        if (string.Equals(Volatile.Read(ref _uploadedKeysFor), stored, StringComparison.Ordinal)) return;

        foreach (var doc in docs)
        {
            try
            {
                ServicesOf(ParseEdmx(doc.Document), odataBase: null);
            }
            catch (FormatException)
            {
                // Refused at upload if it never read; skipped if it stopped
                // reading since.
            }
        }
        Volatile.Write(ref _uploadedKeysFor, stored);
    }

    private string? _uploadedKeysFor;

    /// <inheritdoc />
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        var baseUrl = serverUrl.TrimEnd('/');
        // Remove /$metadata suffix if present
        if (baseUrl.EndsWith("/$metadata", StringComparison.OrdinalIgnoreCase))
            baseUrl = baseUrl[..^10];

        // #994 - the keys an uploaded model declares, when nothing listed it
        // in this process first.
        LearnUploadedKeys();

        var payload = jsonMessages.FirstOrDefault() ?? "{}";
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Parse method to determine HTTP verb and path
        var parts = method.Split('/');
        var httpVerb = parts.Length >= 3 ? parts[2] : "GET";
        var entitySet = parts.Length >= 2 ? parts[1] : service;

        if (parts.Length >= 4 && ODataOperations.IsOperationVerb(httpVerb))
            return await InvokeOperationAsync(baseUrl, method, entitySet, httpVerb, parts[3], payload, metadata, sw, ct).ConfigureAwait(false);

        var requestUrl = new Uri($"{baseUrl}/{entitySet}");

        // Parse body for key-based operations.
        //
        // The key can arrive two ways and BOTH have to work:
        //   * as a literal "key" property — the shape older callers and
        //     hand-written payloads use;
        //   * under the entity's REAL key name ("Id", "Number", …) — which
        //     is what BuildKeyInput generates, so it is what the workbench
        //     form actually submits.
        // Only the first was handled, so a form-driven GET_BY_KEY / DELETE
        // never found a key and silently addressed the COLLECTION
        // (/Products instead of /Products(2)) — delete-by-key hit the set,
        // get-by-key returned the whole list.
        string? key = null;
        var keyPropertyName = "key";
        try
        {
            var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("key", out var k))
            {
                key = k.ToString();
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object
                && httpVerb is "GET_BY_KEY" or "DELETE" or "PATCH")
            {
                // Preferred: the key name discovery recorded for this
                // entity set. Fallback (invoke without a prior discover):
                // the first scalar property, which is what BuildKeyInput
                // emits for GET_BY_KEY / DELETE. PATCH carries the whole
                // entity, so guessing there would be wrong — it relies on
                // the recorded name.
                if (_entitySetKeys.TryGetValue(entitySet, out var known)
                    && doc.RootElement.TryGetProperty(known.Name, out var kv))
                {
                    key = kv.ToString();
                    keyPropertyName = known.Name;
                }
                else if (httpVerb is "GET_BY_KEY" or "DELETE")
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) continue;
                        if (prop.Name.StartsWith('$')) continue;
                        key = prop.Value.ToString();
                        keyPropertyName = prop.Name;
                        break;
                    }
                }
            }
            if (doc.RootElement.TryGetProperty("$filter", out var f))
                requestUrl = new Uri($"{baseUrl}/{entitySet}?$filter={Uri.EscapeDataString(f.GetString() ?? "")}");
            if (doc.RootElement.TryGetProperty("$select", out var s))
                requestUrl = new Uri(requestUrl + (requestUrl.Query.Length > 0 ? "&" : "?") + "$select=" + Uri.EscapeDataString(s.GetString() ?? ""));
        }
        catch { /* payload is just a body */ }

        if (key is not null && (httpVerb == "GET_BY_KEY" || httpVerb == "PATCH" || httpVerb == "DELETE"))
        {
            var isStringKey = _entitySetKeys.TryGetValue(entitySet, out var declared) && declared.IsString;
            requestUrl = new Uri($"{baseUrl}/{entitySet}({FormatKey(key, isStringKey)})");
        }
        if (httpVerb == "GET_BY_KEY") httpVerb = "GET";

        HttpResponseMessage resp;
        if (httpVerb == "POST" || httpVerb == "PATCH")
        {
            // The addressing key travels in the URL — leaving it in the
            // body too makes OData reject the document ("key" is not a
            // declared property; a declared key must not be re-stated in
            // a PATCH). Same for the $-query helpers, which are URL
            // options, not payload.
            var body = StripNonPayloadProperties(payload, httpVerb == "PATCH" ? keyPropertyName : null);
            using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            using var req = new HttpRequestMessage(new HttpMethod(httpVerb), requestUrl) { Content = content };
            // Headers and Negotiate / NTLM / Digest credentials (#679) — OData
            // used to send none of the metadata, so no auth reached it.
            Kuestenlogik.Bowire.Auth.BowireHttpAuth.ApplyMetadata(req, metadata);
            resp = await _http.SendAsync(req, ct);
        }
        else
        {
            using var req = new HttpRequestMessage(httpVerb == "DELETE" ? HttpMethod.Delete : HttpMethod.Get, requestUrl);
            Kuestenlogik.Bowire.Auth.BowireHttpAuth.ApplyMetadata(req, metadata);
            resp = await _http.SendAsync(req, ct);
        }

        var responseBody = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        return new InvokeResult(
            responseBody,
            sw.ElapsedMilliseconds,
            resp.IsSuccessStatusCode ? "OK" : $"HTTP {(int)resp.StatusCode}",
            new Dictionary<string, string>
            {
                ["httpStatus"] = ((int)resp.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["contentType"] = resp.Content.Headers.ContentType?.ToString() ?? ""
            });
    }

    /// <summary>A call to a function or an action (#529).</summary>
    private async Task<InvokeResult> InvokeOperationAsync(
        string baseUrl, string method, string setOrContainer, string verb, string operationName, string payload,
        Dictionary<string, string>? metadata, System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        _entitySetKeys.TryGetValue(setOrContainer, out var key);
        _operations.TryGetValue(method, out var signature);
        var (url, body) = ODataOperations.Request(
            baseUrl, setOrContainer, verb, operationName, payload, key?.Name, key?.IsString ?? false, signature, FormatKey);

        using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body is not null) req.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        Kuestenlogik.Bowire.Auth.BowireHttpAuth.ApplyMetadata(req, metadata);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        var responseBody = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        sw.Stop();

        return new InvokeResult(
            responseBody,
            sw.ElapsedMilliseconds,
            resp.IsSuccessStatusCode ? "OK" : $"HTTP {(int)resp.StatusCode}",
            new Dictionary<string, string>
            {
                ["httpStatus"] = ((int)resp.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["contentType"] = resp.Content.Headers.ContentType?.ToString() ?? "",
            });
    }

    /// <inheritdoc />
    public IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => AsyncEnumerable.Empty<string>();

    /// <inheritdoc />
    public Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);

    // ---- Schema helpers ----
    /// <summary>
    /// Fields for an entity's request/response shape.
    /// </summary>
    /// <remarks>
    /// Structural properties only. <c>IEdmStructuredType.Properties()</c>
    /// also yields NAVIGATION properties, and MapEdmType falls through to
    /// "string" for them — so a model with <c>Product.Category</c>
    /// produced a write template containing <c>"Category": ""</c>, which
    /// every OData reader rejects (a navigation property carries a nested
    /// resource or an @odata.bind annotation, never a primitive). The
    /// generated template 400'd before the operator typed anything, which
    /// reads as "the tool is broken". Related links stay reachable through
    /// <c>$expand</c> on the collection GET.
    /// </remarks>
    private static List<BowireFieldInfo> BuildFieldsFromType(IEdmStructuredType type)
    {
        var fields = new List<BowireFieldInfo>();
        var i = 1;
        foreach (var prop in type.StructuralProperties())
        {
            fields.Add(new BowireFieldInfo(
                prop.Name, i++,
                MapEdmType(prop.Type),
                "LABEL_OPTIONAL",
                false, false, null, null)
            {
                Description = $"Type: {prop.Type.FullName()}"
            });
        }
        return fields;
    }

    /// <summary>
    /// OData addresses string keys quoted (<c>/People('alice')</c>) and
    /// numeric keys bare (<c>/Products(2)</c>). A key discovery declared as
    /// Edm.String is always quoted: by shape alone "1234" went out bare and
    /// OData read it as a number (#867). Otherwise the key arrives as text
    /// of unknown type, so decide by shape: anything that isn't a plain
    /// number (or a GUID, which OData also takes bare) gets quoted.
    /// </summary>
    private static string FormatKey(string key, bool isStringKey)
    {
        if (key.Length == 0) return "''";
        if (key.StartsWith('\'')) return key; // caller already quoted
        if (isStringKey) return Quote(key);
        var numeric = key.All(c => char.IsDigit(c) || c is '-' or '.' or '+');
        if (numeric) return key;
        if (Guid.TryParse(key, out _)) return key;
        return Quote(key);
    }

    private static string Quote(string key) => "'" + key.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Strip everything from a write payload that is URL-level rather
    /// than document-level: the <c>$</c>-prefixed query helpers, the
    /// synthetic <c>key</c> field, and — for PATCH — the entity's own key
    /// property (already in the URL; restating it makes OData 400).
    /// Returns the payload untouched when it isn't a JSON object, so a
    /// hand-written body is never rewritten.
    /// </summary>
    private static string StripNonPayloadProperties(string payload, string? keyPropertyName)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payload); }
        catch (JsonException) { return payload; }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return payload;

            var buffer = new System.IO.MemoryStream();
            using (var writer = new System.Text.Json.Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.StartsWith('$')) continue;
                    if (string.Equals(prop.Name, "key", StringComparison.Ordinal)) continue;
                    if (keyPropertyName is not null
                        && string.Equals(prop.Name, keyPropertyName, StringComparison.Ordinal)) continue;
                    prop.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    private static BowireMessageInfo BuildEmptyInput() => new("Empty", "odata.Empty", []);

    private static BowireMessageInfo BuildKeyInput(IEdmEntityType entityType)
    {
        var keyFields = new List<BowireFieldInfo>();
        var i = 1;
        foreach (var key in entityType.DeclaredKey)
        {
            keyFields.Add(new BowireFieldInfo(
                key.Name, i++,
                MapEdmType(key.Type),
                "LABEL_OPTIONAL",
                false, false, null, null)
            { Required = true, Description = "Entity key" });
        }
        return new BowireMessageInfo("KeyInput", "odata.KeyInput", keyFields);
    }

    private static string MapEdmType(IEdmTypeReference typeRef)
    {
        if (typeRef.IsString()) return "string";
        if (typeRef.IsInt32() || typeRef.IsInt64() || typeRef.IsInt16()) return "int64";
        if (typeRef.IsDouble() || typeRef.IsSingle() || typeRef.IsDecimal()) return "double";
        if (typeRef.IsBoolean()) return "bool";
        if (typeRef.IsDateTimeOffset() || typeRef.IsDate()) return "string";
        if (typeRef.IsGuid()) return "string";
        return "string";
    }
}
