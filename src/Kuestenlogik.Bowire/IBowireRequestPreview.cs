// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// Optional capability of a protocol plugin that builds the HTTP request it
/// sends itself, from things only it knows (#1064): the SOAP plugin wraps the
/// body in an envelope whose namespace and <c>SOAPAction</c> come from the
/// WSDL. The workbench asks for the request without sending it
/// (the <c>PrepareInvoke</c> rpc of bowire.invoke.v1), so a code snippet sends what an invoke
/// would send.
/// </summary>
public interface IBowireRequestPreview
{
    /// <summary>
    /// The request <see cref="IBowireProtocol.InvokeAsync"/> would send for the
    /// same arguments, without sending it; null when the plugin cannot say
    /// (no endpoint, an operation it does not know).
    /// </summary>
    /// <remarks>
    /// The headers are the ones the plugin itself decides (content type,
    /// protocol headers). Headers from <paramref name="metadata"/> that a
    /// caller adds as they are are not repeated.
    /// </remarks>
    Task<BowirePreparedRequest?> PrepareRequestAsync(
        string serverUrl,
        string service,
        string method,
        IReadOnlyList<string> jsonMessages,
        IReadOnlyDictionary<string, string>? metadata,
        CancellationToken ct = default);
}

/// <summary>An HTTP request a plugin would send (#1064).</summary>
/// <param name="HttpMethod">The verb, e.g. <c>POST</c>.</param>
/// <param name="Url">The absolute URL.</param>
/// <param name="Headers">The headers the plugin sets, the content type among them.</param>
/// <param name="Body">The body as text; null for none.</param>
public sealed record BowirePreparedRequest(
    string HttpMethod,
    string Url,
    IReadOnlyDictionary<string, string> Headers,
    string? Body);
