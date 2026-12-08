// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kuestenlogik.Bowire.Protocol.JsonRpc;

/// <summary>
/// Minimal JSON-RPC 2.0 client over HTTP. Owns no transport state
/// beyond the supplied <see cref="HttpClient"/> — callers stand up
/// the client once per Bowire-protocol invocation and the HTTP layer
/// pools connections.
/// </summary>
/// <remarks>
/// <para>
/// Scope: request/response only. The "notifications" half of the
/// spec (one-way messages, <c>id</c> omitted) and batch requests
/// (array envelope) are not exposed here — Bowire's protocol surface
/// is unary by default, so a single <see cref="CallAsync"/> per
/// invoke step is the natural shape.
/// </para>
/// <para>
/// The plugin uses this directly; future polyglot-sidecar work can
/// reuse the same client over a stdio transport by swapping
/// <see cref="HttpClient"/> for a streaming send/receive pair (the
/// envelope shape is identical across transports).
/// </para>
/// </remarks>
internal sealed class JsonRpcClient
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly IReadOnlyDictionary<string, string>? _headers;
    private long _idSeed;

    public JsonRpcClient(
        HttpClient http,
        Uri endpoint,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        _http = http;
        _endpoint = endpoint;
        _headers = headers;
    }

    /// <summary>
    /// Send a single JSON-RPC request and return the decoded
    /// <c>result</c> element. Errors arrive via <see cref="JsonRpcException"/>
    /// carrying the spec's <c>code</c> + <c>message</c> + optional
    /// <c>data</c>.
    /// </summary>
    /// <param name="method">JSON-RPC method name.</param>
    /// <param name="parameters">
    /// Either a JSON object (named params) or a JSON array (positional
    /// params). Pass <see langword="null"/> or
    /// <see cref="JsonValueKind.Undefined"/> to omit the field
    /// entirely — some servers reject an explicit <c>params: null</c>.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<JsonElement> CallAsync(
        string method,
        JsonElement? parameters,
        CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _idSeed);
        var envelope = BuildRequestEnvelope(method, parameters, id);

        using var content = new StringContent(envelope, Encoding.UTF8, "application/json");
        using var req = new HttpRequestMessage(HttpMethod.Post, _endpoint) { Content = content };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (_headers is not null)
        {
            foreach (var (k, v) in BowireMetadataKeys.WireHeaders(_headers))
            {
                req.Headers.TryAddWithoutValidation(k, v);
            }
            Kuestenlogik.Bowire.Auth.BowireHttpAuth.Attach(req, _headers);
        }

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        // JSON-RPC servers should answer 2xx + JSON regardless of
        // application-level success. Some still surface 4xx/5xx on
        // logical errors though — handle both shapes.
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch (JsonException ex)
        {
            throw new JsonRpcException(
                code: -32700,
                message: $"Server returned non-JSON body (HTTP {(int)resp.StatusCode}): {ex.Message}",
                data: default);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonRpcException(
                    code: -32700,
                    message: $"JSON-RPC envelope must be an object, got {root.ValueKind}.",
                    data: default);
            }

            // JSON-RPC 2.0 has the response carry the request's id; one
            // with a different id answers some other call (a proxy
            // re-ordering responses) and must not pass as this call's
            // result (#866). A null id is the spec's answer to a request
            // the server could not read, so that error still belongs here.
            if (root.TryGetProperty("id", out var replyId)
                && replyId.ValueKind != JsonValueKind.Null
                && !IsRequestId(replyId, id))
            {
                throw new JsonRpcException(
                    code: -32603,
                    message: $"JSON-RPC response id {replyId.GetRawText()} does not match request id {id}.",
                    data: default);
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number
                    ? c.GetInt32() : -32603;
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString() ?? "" : "Unknown JSON-RPC error";
                var data = error.TryGetProperty("data", out var d)
                    ? (JsonElement?)d.Clone() : null;
                throw new JsonRpcException(code, message, data);
            }

            if (root.TryGetProperty("result", out var result))
            {
                return result.Clone();
            }

            throw new JsonRpcException(
                code: -32603,
                message: "JSON-RPC response carried neither 'result' nor 'error'.",
                data: default);
        }
    }

    /// <summary>
    /// The request goes out with a numeric id; a server that echoes it as
    /// the same number in string form is still answering this call.
    /// </summary>
    private static bool IsRequestId(JsonElement replyId, long id) => replyId.ValueKind switch
    {
        JsonValueKind.Number => replyId.TryGetInt64(out var n) && n == id,
        JsonValueKind.String => replyId.GetString() == id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => false,
    };

    private static string BuildRequestEnvelope(
        string method, JsonElement? parameters, long id)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", method);
            if (parameters is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } p)
            {
                writer.WritePropertyName("params");
                p.WriteTo(writer);
            }
            writer.WriteNumber("id", id);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}

/// <summary>
/// Thrown when a JSON-RPC call surfaces an <c>error</c> envelope
/// (well-formed JSON-RPC reply with a numeric <c>code</c> and a
/// <c>message</c>). Also wraps malformed-envelope and non-JSON-body
/// situations with synthetic codes from the spec's reserved range
/// (-32700 parse error, -32603 internal).
/// </summary>
public sealed class JsonRpcException : Exception
{
    /// <summary>
    /// The JSON-RPC error code: the server's <c>error.code</c>, or a synthetic
    /// -32700 / -32603 when the reply itself was unusable. 0 when the exception
    /// was built without a code.
    /// </summary>
    public int Code { get; }

    /// <summary>
    /// A clone of the server's <c>error.data</c> member; null when the error
    /// carried none or the exception was raised by the client itself.
    /// </summary>
    public JsonElement? RpcData { get; }

    /// <summary>Creates an exception with no message and code 0.</summary>
    public JsonRpcException() { }

    /// <summary>Creates an exception with the given message and code 0.</summary>
    /// <param name="message">The error message.</param>
    public JsonRpcException(string message) : base(message) { }

    /// <summary>Creates an exception with the given message and cause, and code 0.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public JsonRpcException(string message, Exception innerException)
        : base(message, innerException) { }

    /// <summary>Creates an exception for a JSON-RPC error.</summary>
    /// <param name="code">The JSON-RPC error code; becomes <see cref="Code"/>.</param>
    /// <param name="message">The error message, usually the server's <c>error.message</c>.</param>
    /// <param name="data">The server's <c>error.data</c>, or null when there is none.</param>
    public JsonRpcException(int code, string message, JsonElement? data)
        : base(message)
    {
        Code = code;
        RpcData = data;
    }
}
