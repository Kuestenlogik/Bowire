// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Security.Templates.Nuclei;

/// <summary>
/// Plain-old representation of a Nuclei YAML template, populated by
/// <see cref="NucleiTemplateReader"/>. Kept deliberately denormalised
/// (string-valued scalars, list-of-string sequences) so the
/// <see cref="NucleiTemplateConverter"/> can map onto Bowire's typed
/// recording / predicate shape without first reconstructing Nuclei's
/// own typed object model.
///
/// Field surface covers what Phase 2a needs: id, the <c>info</c> block,
/// the first <c>http</c> entry, its first matcher group. Multi-request
/// chains, OAST callbacks, payload matrices, and non-HTTP transports
/// (<c>dns</c>, <c>network</c>, <c>tcp</c>, …) arrive in later phases.
/// </summary>
public sealed class NucleiTemplate
{
    /// <summary>The template's top-level <c>id</c>; empty when the YAML has none.</summary>
    public string Id { get; set; } = "";
    /// <summary>The <c>info:</c> block; all fields empty when the template has none.</summary>
    public NucleiInfo Info { get; set; } = new();
    /// <summary>The <c>http:</c> block, one entry per request. Empty for non-HTTP templates.</summary>
    public List<NucleiHttpRequest> Http { get; init; } = [];

    /// <summary>The <c>dns:</c> block — Phase 2g's first non-HTTP transport pass.
    /// Empty for HTTP-only templates.</summary>
    public List<NucleiDnsRequest> Dns { get; init; } = [];

    /// <summary>The <c>network:</c> (alias <c>tcp:</c>) block — raw send/expect
    /// over a socket. Empty unless the template carries one.</summary>
    public List<NucleiNetworkRequest> Network { get; init; } = [];

    /// <summary>The <c>ssl:</c> block — TLS handshake plus certificate
    /// inspection. Empty unless the template carries one.</summary>
    public List<NucleiSslRequest> Ssl { get; init; } = [];

    /// <summary>The <c>code:</c> and <c>javascript:</c> blocks. These run
    /// arbitrary code on the scanning machine, so they only ever execute
    /// behind an explicit opt-in.</summary>
    public List<NucleiCodeRequest> Code { get; init; } = [];
}

/// <summary>
/// One entry in the <c>code:</c> or <c>javascript:</c> array (#491,
/// #35 Phase 2g).
/// </summary>
/// <remarks>
/// The two block names are NOT the same thing and are deliberately not
/// flattened together. <c>code:</c> names an interpreter and hands it source,
/// which a subprocess can run. <c>javascript:</c> runs inside Nuclei's own
/// embedded JS runtime and calls its <c>nuclei/*</c> module library
/// (<c>require("nuclei/mysql")</c> and friends); handing that to node would
/// fail on the very first require. Both are read so the scanner can account
/// for them, and <see cref="IsNucleiJavaScript"/> is what lets it say which
/// one it is refusing and why.
/// </remarks>
public sealed class NucleiCodeRequest
{
    /// <summary>Interpreter candidates, in the template's order of preference
    /// (<c>py</c>, <c>python3</c>, <c>bash</c>, …). Empty for a
    /// <c>javascript:</c> block.</summary>
    public List<string> Engine { get; init; } = [];

    /// <summary>The program to run.</summary>
    public string Source { get; set; } = "";

    /// <summary>True when this came from a <c>javascript:</c> block, which
    /// needs Nuclei's embedded runtime rather than an interpreter.</summary>
    public bool IsNucleiJavaScript { get; set; }

    /// <summary>How matchers compose: <c>and</c> / <c>or</c> (default).</summary>
    public string MatchersCondition { get; set; } = "or";

    /// <summary>Matchers over the program's output.</summary>
    public List<NucleiMatcher> Matchers { get; init; } = [];
}

/// <summary>
/// One entry in the <c>network:</c> / <c>tcp:</c> array (#491, #35 Phase 2g).
/// Opens a socket, writes the inputs in order, reads the reply, and matches
/// over it — the shape behind unauthenticated-Redis, exposed-Memcached and
/// banner-grab templates.
/// </summary>
public sealed class NucleiNetworkRequest
{
    /// <summary>Address candidates. Nuclei writes <c>{{Hostname}}</c> (host and
    /// port) or pins the port itself, e.g. <c>{{Host}}:6379</c>.</summary>
    public List<string> Host { get; init; } = [];

    /// <summary>Payloads to write, in order.</summary>
    public List<NucleiNetworkInput> Inputs { get; init; } = [];

    /// <summary>Bytes to read back. Nuclei's default is 1024.</summary>
    public int ReadSize { get; set; } = 1024;

    /// <summary>
    /// Explicit <c>port:</c>. When set it wins over any port carried by
    /// <see cref="Host"/> — <c>{{Hostname}}</c> resolves to the scan target's
    /// port, and a template that names 4786 means 4786, not whatever the
    /// target happened to be. 0 means unset.
    /// </summary>
    public int Port { get; set; }

    /// <summary>How matchers compose: <c>and</c> / <c>or</c> (default).</summary>
    public string MatchersCondition { get; set; } = "or";

    /// <summary>Matchers over what came back.</summary>
    public List<NucleiMatcher> Matchers { get; init; } = [];
}

/// <summary>One <c>inputs:</c> entry on a network request.</summary>
public sealed class NucleiNetworkInput
{
    /// <summary>The payload. Carries Go-style escapes (<c>\r\n</c>, <c>\x00</c>)
    /// unless <see cref="Type"/> says <c>hex</c>.</summary>
    public string Data { get; set; } = "";

    /// <summary><c>hex</c> when <see cref="Data"/> is hex-encoded; empty for text.</summary>
    public string Type { get; set; } = "";
}

/// <summary>
/// One entry in the <c>ssl:</c> array (#491, #35 Phase 2g). Completes a TLS
/// handshake and matches over the presented certificate.
/// </summary>
public sealed class NucleiSslRequest
{
    /// <summary>Address to connect to, e.g. <c>{{Host}}:{{Port}}</c>.</summary>
    public string Address { get; set; } = "";

    /// <summary>How matchers compose: <c>and</c> / <c>or</c> (default).</summary>
    public string MatchersCondition { get; set; } = "or";

    /// <summary>Matchers over the rendered certificate.</summary>
    public List<NucleiMatcher> Matchers { get; init; } = [];
}

/// <summary>
/// One entry in the <c>dns:</c> array (#35 Phase 2g). A DNS query (name + record
/// type) plus matchers over the resolved answer — the same word / regex / negative
/// matcher shape HTTP uses, applied to the DNS response instead of an HTTP body.
/// </summary>
public sealed class NucleiDnsRequest
{
    /// <summary>The name to resolve. Nuclei uses <c>{{FQDN}}</c> / <c>{{Host}}</c> placeholders.</summary>
    public string Name { get; set; } = "";

    /// <summary>Record type: <c>A</c> / <c>AAAA</c> / <c>CNAME</c> / <c>TXT</c> / <c>MX</c> / … Default <c>A</c>.</summary>
    public string RecordType { get; set; } = "A";

    /// <summary>How matchers compose: <c>and</c> / <c>or</c> (default).</summary>
    public string MatchersCondition { get; set; } = "or";

    /// <summary>Matchers over the resolved answer (reuses <see cref="NucleiMatcher"/>).</summary>
    public List<NucleiMatcher> Matchers { get; init; } = [];
}

/// <summary>The <c>info:</c> block on a Nuclei template — author,
/// severity, references, tags, the human-readable name + description.</summary>
public sealed class NucleiInfo
{
    /// <summary>Human-readable template name; empty when absent.</summary>
    public string Name { get; set; } = "";
    /// <summary>The <c>author</c> scalar as written, often a comma-separated list; empty when absent.</summary>
    public string Author { get; set; } = "";
    /// <summary>
    /// The <c>severity</c> scalar as written (<c>critical</c>, <c>high</c>, <c>medium</c>, <c>low</c>, <c>info</c>,
    /// in any casing); empty when absent. The converter treats unknown values as <c>info</c>.
    /// </summary>
    public string Severity { get; set; } = "";
    /// <summary>Free-text description; empty when absent.</summary>
    public string Description { get; set; } = "";
    /// <summary>Reference URLs; a single scalar becomes a one-entry list.</summary>
    public List<string> Reference { get; init; } = [];
    /// <summary>Category tags; a scalar such as <c>cve,rce</c> is split on commas.</summary>
    public List<string> Tags { get; init; } = [];
}

/// <summary>One entry in the <c>http:</c> array. Phase 2a captures the
/// flat single-request shape; multi-step / payload-matrix templates
/// surface in <see cref="Path"/> as the first listed path.</summary>
public sealed class NucleiHttpRequest
{
    /// <summary>HTTP verb (<c>GET</c> / <c>POST</c> / …). Default <c>GET</c>
    /// when the template omits it.</summary>
    public string Method { get; set; } = "GET";

    /// <summary>URL paths to probe. Nuclei uses <c>{{BaseURL}}</c>
    /// substitutions inside these — the converter resolves them when
    /// a target is bound.</summary>
    public List<string> Path { get; init; } = [];

    /// <summary>Optional inline body for POST/PUT/PATCH probes. Empty
    /// for verbs that don't carry a body.</summary>
    public string Body { get; set; } = "";

    /// <summary>How matchers compose: <c>and</c> (all-of) or <c>or</c>
    /// (any-of). Default Nuclei behaviour is <c>or</c>.</summary>
    public string MatchersCondition { get; set; } = "or";

    /// <summary>One matcher block describes how to recognise that the
    /// vulnerability fired in the response. Multiple matchers compose
    /// via <see cref="MatchersCondition"/>.</summary>
    public List<NucleiMatcher> Matchers { get; init; } = [];

    /// <summary>
    /// Per-variable payload value lists. Nuclei syntax:
    /// <c>payloads: { file: [robots.txt, .env, .git/config] }</c>.
    /// At probe time, every <c>{{file}}</c> placeholder gets the next
    /// value; when multiple variables exist, the converter expands
    /// the cross-product. Phase 2d covers single-variable + multi-
    /// variable cross-product; sniper / pitchfork / cluster-bomb
    /// attack-types arrive when corpus data demands them.
    /// </summary>
    public Dictionary<string, List<string>> Payloads { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A single matcher rule — one of Nuclei's ~14 matcher
/// types (status / word / regex / size / dsl / binary / …). Phase 2a
/// supports the three most common: status, word, regex.</summary>
public sealed class NucleiMatcher
{
    /// <summary>Matcher kind: <c>status</c>, <c>word</c>, <c>regex</c>, …</summary>
    public string Type { get; set; } = "";

    /// <summary>For <c>status</c> matchers: list of acceptable
    /// HTTP status codes. Empty for non-status types.</summary>
    public List<int> Status { get; init; } = [];

    /// <summary>For <c>word</c> matchers: list of strings the response
    /// part must contain (or any-of, depending on <see cref="Condition"/>).</summary>
    public List<string> Words { get; init; } = [];

    /// <summary>For <c>regex</c> matchers: list of regex patterns.</summary>
    public List<string> Regex { get; init; } = [];

    /// <summary>Within a single matcher, how its values compose:
    /// <c>and</c> = all must match, <c>or</c> = any matches. Default
    /// Nuclei convention is <c>or</c>.</summary>
    public string Condition { get; set; } = "or";

    /// <summary>Which part of the response the matcher inspects:
    /// <c>body</c> (default), <c>header</c>, <c>all</c>.</summary>
    public string Part { get; set; } = "body";

    /// <summary>True flips the matcher's polarity — the predicate
    /// fires when the values DON'T match. Nuclei: <c>negative: true</c>.</summary>
    public bool Negative { get; set; }

    /// <summary>
    /// Nuclei's <c>internal: true</c>. Such a matcher steers a multi-step
    /// <c>flow:</c> — "did step 1 get far enough to try step 2" — and is NOT a
    /// finding condition. Nuclei never reports on one. Treating it as a
    /// verdict is how CVE-2018-0171 reported critical against a plain HTTP
    /// file server: its only tcp matcher is internal, and it matches the empty
    /// string on purpose.
    /// </summary>
    public bool Internal { get; set; }
}
