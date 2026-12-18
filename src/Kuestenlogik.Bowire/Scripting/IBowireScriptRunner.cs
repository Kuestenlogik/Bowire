// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Scripting;

/// <summary>
/// Runs a request's pre-request and post-response scripts outside the
/// browser (#672): in <c>bowire test</c>, and anywhere else a call is made on
/// the server side.
/// </summary>
/// <remarks>
/// <para>
/// The scripts are the ones a person writes in the workbench, against the
/// <c>ctx</c> surface of <c>wwwroot/js/scripts.js</c>. An implementation must
/// give them the same <c>ctx</c> and the same outcome as the browser; the one
/// in <c>Kuestenlogik.Bowire.Scripting</c> runs that very file in a sandboxed
/// JavaScript engine, and a conformance suite holds both to the same fixtures.
/// </para>
/// <para>
/// Core carries only this contract, so a host that embeds Bowire gains no
/// JavaScript engine. Where none is installed, <see cref="BowireScriptRunners.Find"/>
/// answers <c>null</c>, and a caller with a script to run must fail the call
/// saying so, never skip the script.
/// </para>
/// </remarks>
public interface IBowireScriptRunner
{
    /// <summary>Run a pre-request script; it may change <see cref="BowireScriptCall.Request"/>.</summary>
    BowireScriptResult RunPreRequest(BowireScriptCall script);

    /// <summary>Run a post-response script against <see cref="BowireScriptCall.Response"/>.</summary>
    BowireScriptResult RunPostResponse(BowireScriptCall script);

    /// <summary>
    /// #1111 — run a pre-request script that may await: a
    /// <c>ctx.sendRequest</c> goes out through <see cref="BowireScriptCall.SendRequest"/>
    /// while the script waits. The default runs it as <see cref="RunPreRequest"/>,
    /// for a runner that predates awaiting scripts.
    /// </summary>
    ValueTask<BowireScriptResult> RunPreRequestAsync(BowireScriptCall script, CancellationToken ct = default)
        => ValueTask.FromResult(RunPreRequest(script));

    /// <summary>#1111 — <see cref="RunPostResponse"/> for a script that may await.</summary>
    ValueTask<BowireScriptResult> RunPostResponseAsync(BowireScriptCall script, CancellationToken ct = default)
        => ValueTask.FromResult(RunPostResponse(script));
}

/// <summary>One script run: the script, the request it belongs to and the scope it may read and write.</summary>
public sealed class BowireScriptCall
{
    /// <summary>The script's source.</summary>
    public required string Source { get; init; }

    /// <summary>The protocol shape that decides the <c>ctx</c> members: <c>rest</c>, <c>grpc</c>, <c>mqtt</c> or <c>websocket</c>.</summary>
    public string Shape { get; init; } = "rest";

    /// <summary>The service the call goes to, as <c>ctx.service</c>.</summary>
    public string Service { get; init; } = "";

    /// <summary>The method the call invokes, as <c>ctx.method</c>.</summary>
    public string Method { get; init; } = "";

    /// <summary>The request. A pre-request script's changes are written back here.</summary>
    public BowireScriptRequest Request { get; init; } = new();

    /// <summary>The response, for a post-response script.</summary>
    public BowireScriptResponse? Response { get; init; }

    /// <summary>The environment, as <c>ctx.env</c>. <c>ctx.env.set</c> writes here.</summary>
    public IDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The values scripts share across the calls of one run, as
    /// <c>ctx.vars.captured</c>, as a JSON object. Written back after the run.
    /// </summary>
    public string CapturedJson { get; set; } = "{}";

    /// <summary>
    /// #1111 — <c>ctx.vars.request</c>: values from the pre-request to the
    /// post-response script of one call, as a JSON object. The caller hands
    /// the pre-request script's result to the post-response script.
    /// </summary>
    public string RequestVarsJson { get; set; } = "{}";

    /// <summary>
    /// #1111 — <c>ctx.vars.collection</c>: values stored with the collection
    /// or flow the call belongs to, as a JSON object. Written back after the run.
    /// </summary>
    public string CollectionVarsJson { get; set; } = "{}";

    /// <summary>
    /// #1111 — how a <c>ctx.sendRequest</c> of the script goes out: the host's
    /// invoke path (the protocol plugins for <c>bowire test</c>). Null: the
    /// script's request fails, saying it is not available here.
    /// </summary>
    public Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>>? SendRequest { get; init; }

    /// <summary>How long and how much the script may run.</summary>
    public BowireScriptLimits Limits { get; init; } = new();
}

/// <summary>#1111 — a request a script sends with <c>ctx.sendRequest</c>.</summary>
public sealed class BowireScriptSendRequest
{
    /// <summary>The protocol plugin's id; <c>rest</c> for a request by URL.</summary>
    public string Protocol { get; init; } = "rest";

    /// <summary>The server URL, or for a REST request by URL the URL itself.</summary>
    public string ServerUrl { get; init; } = "";

    /// <summary>The service, empty for a REST request by URL.</summary>
    public string Service { get; init; } = "";

    /// <summary>The method, the HTTP verb for a REST request by URL.</summary>
    public string Method { get; init; } = "";

    /// <summary>Headers or metadata.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The body, as the wire takes it.</summary>
    public string Body { get; init; } = "";
}

/// <summary>#1111 — what a <c>ctx.sendRequest</c> came back with.</summary>
public sealed class BowireScriptSendResponse
{
    /// <summary>The protocol's status (an HTTP status name, a gRPC code).</summary>
    public string? Status { get; init; }

    /// <summary>The response body.</summary>
    public string? Body { get; init; }

    /// <summary>Response headers or metadata.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>How long the call took.</summary>
    public long DurationMs { get; init; }

    /// <summary>Why the request could not be made at all; the script's call then fails with it.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// The sandbox's limits. A script that reaches one is stopped and reported,
/// so a runaway script fails its call rather than the run. The caller fills
/// them from configuration (<c>Bowire:Scripting:*</c>); these are the values
/// when it sets none.
/// </summary>
public sealed record BowireScriptLimits
{
    /// <summary>Wall-clock time per script.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Memory the script may allocate, in bytes.</summary>
    public long MemoryBytes { get; init; } = 64L * 1024 * 1024;

    /// <summary>Statements the script may execute.</summary>
    public int MaxStatements { get; init; } = 10_000_000;

    /// <summary>#1111 — how many <c>ctx.sendRequest</c> calls one script may make.</summary>
    public int MaxRequests { get; init; } = 10;

    /// <summary>
    /// The limits <c>Bowire:Scripting:TimeoutMs</c>, <c>MemoryMb</c> and
    /// <c>MaxStatements</c> set, the defaults for any left out. One reader for
    /// <c>bowire test</c> and the workbench (#1062), so a limit means the same
    /// in both.
    /// </summary>
    public static BowireScriptLimits FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration? cfg)
    {
        var limits = new BowireScriptLimits();
        if (cfg is null) return limits;
        if (int.TryParse(cfg["Bowire:Scripting:TimeoutMs"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0)
            limits = limits with { Timeout = TimeSpan.FromMilliseconds(ms) };
        if (long.TryParse(cfg["Bowire:Scripting:MemoryMb"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mb) && mb > 0)
            limits = limits with { MemoryBytes = mb * 1024 * 1024 };
        if (int.TryParse(cfg["Bowire:Scripting:MaxStatements"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var max) && max > 0)
            limits = limits with { MaxStatements = max };
        if (int.TryParse(cfg["Bowire:Scripting:MaxRequests"], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var requests) && requests > 0)
            limits = limits with { MaxRequests = requests };
        return limits;
    }
}

/// <summary>The request a script sees and, before it is sent, may change.</summary>
public sealed class BowireScriptRequest
{
    /// <summary>The server URL the call goes to; the script sees it as <c>request.url</c>.</summary>
    public string Url { get; set; } = "";

    /// <summary>The name of the method being invoked; the script sees it as <c>request.method</c>.</summary>
    public string Method { get; set; } = "";

    /// <summary>
    /// The request body as JSON text. A script that sets an object gets it
    /// serialised back to JSON.
    /// </summary>
    public string Body { get; set; } = "{}";

    /// <summary>Request headers or metadata, name to value. A script's version replaces the whole set.</summary>
    public IDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Query parameters, name to value. A script's version replaces the whole set.</summary>
    public IDictionary<string, string> Query { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// gRPC: the call's deadline in seconds, or 0 for none. The host sets it
    /// to the deadline the call was given, so <c>ctx.deadline.getSeconds</c>
    /// reads it; a script sets it with <c>ctx.deadline.setSeconds</c>.
    /// </summary>
    public double DeadlineSeconds { get; set; }

    /// <summary>
    /// #1176 — <paramref name="deadline"/> as <see cref="DeadlineSeconds"/>,
    /// for the script to read before it runs.
    /// </summary>
    public BowireScriptRequest WithDeadline(TimeSpan? deadline)
    {
        DeadlineSeconds = deadline is { } d && d > TimeSpan.Zero ? d.TotalSeconds : 0;
        return this;
    }

    /// <summary>
    /// #1176 — the call's deadline after the script ran: what it set with
    /// <c>ctx.deadline.setSeconds</c>, or what the call was given; null for
    /// none.
    /// </summary>
    public TimeSpan? Deadline
        => DeadlineSeconds > 0 && double.IsFinite(DeadlineSeconds)
            ? TimeSpan.FromSeconds(DeadlineSeconds)
            : null;
}

/// <summary>The response a post-response script reads.</summary>
public sealed class BowireScriptResponse
{
    /// <summary>The response body as text, usually JSON; null when the call returned none.</summary>
    public string? Body { get; init; }

    /// <summary>The status the plugin reported, such as <c>OK</c> or an HTTP or gRPC status name.</summary>
    public string? Status { get; init; }

    /// <summary>How long the call took, in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Response headers or metadata, name to value; empty when there were none.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>What a script run came to.</summary>
/// <param name="Ok">The script ran to its end.</param>
/// <param name="Error">Why it did not: the exception, the failed assertion, or the limit it hit.</param>
/// <param name="AssertFail">It stopped at a <c>ctx.assert</c>.</param>
/// <param name="Log">What it wrote with <c>ctx.log</c>, in order.</param>
public sealed record BowireScriptResult(bool Ok, string? Error, bool AssertFail, IReadOnlyList<string> Log);

/// <summary>Finds the installed <see cref="IBowireScriptRunner"/>.</summary>
public static class BowireScriptRunners
{
    // The one implementation Bowire ships, named rather than scanned for:
    // the package is optional, and a type lookup is all it takes to know
    // whether it is there.
    private const string JintRunner = "Kuestenlogik.Bowire.Scripting.JintScriptRunner, Kuestenlogik.Bowire.Scripting";

    private static readonly Lazy<IBowireScriptRunner?> s_default = new(() =>
        Type.GetType(JintRunner, throwOnError: false) is { } type
            ? Activator.CreateInstance(type) as IBowireScriptRunner
            : null);

    /// <summary>
    /// The installed runner, or <c>null</c> when <c>Kuestenlogik.Bowire.Scripting</c>
    /// is not part of this host.
    /// </summary>
    public static IBowireScriptRunner? Find() => s_default.Value;

    /// <summary>The reason to give when a script has to run and <see cref="Find"/> found nothing.</summary>
    public const string NotInstalled =
        "this request has a script, and no script engine is installed: add the Kuestenlogik.Bowire.Scripting package (the bowire tool ships it)";
}
