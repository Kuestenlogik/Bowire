// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Scripting;

/// <summary>
/// The pre-request and post-response scripts of one run (#672): the runner,
/// the values scripts share across the run (<c>ctx.vars.captured</c>) and the
/// sandbox limits from configuration. Used by <c>bowire test</c>, and since
/// #1059 by <c>bowire call</c> and the MCP tool <c>bowire.invoke</c>.
/// </summary>
public sealed class BowireScriptSession(BowireScriptLimits limits, IBowireScriptRunner? runner)
{
    private string _capturedJson = "{}";

    // #1111 — ctx.vars.request: from a call's pre-request to its
    // post-response script; the post-response script ends it.
    private string _requestVarsJson = "{}";

    /// <summary>
    /// #1111 — how a script's <c>ctx.sendRequest</c> goes out (see
    /// <see cref="BowireScriptSender.Through(BowireProtocolRegistry, IServiceProvider?)"/>); null: it fails, saying it is
    /// not available here.
    /// </summary>
    public Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>>? SendRequest { get; set; }

    /// <summary>
    /// #1111 — <c>ctx.vars.collection</c> for the run, as a JSON object: the
    /// caller seeds it from the collection or flow and may store it after.
    /// </summary>
    public string CollectionVarsJson { get; set; } = "{}";

    /// <summary>The installed runner, with limits read from <c>Bowire:Scripting:*</c>.</summary>
    public static BowireScriptSession FromConfiguration(Microsoft.Extensions.Configuration.IConfiguration? cfg)
        => new(BowireScriptLimits.FromConfiguration(cfg), BowireScriptRunners.Find());

    /// <summary>
    /// Run <paramref name="source"/> before the call. Returns the failure to
    /// report, or <c>null</c>. Without an installed engine a script is a
    /// failure, never skipped: a run that ignored it would report a request
    /// that was not the one tested.
    /// </summary>
    public string? RunPre(string source, string protocol, string service, string method,
        BowireScriptRequest request, IDictionary<string, string> environment, ICollection<string> log)
    {
        if (runner is null) return BowireScriptRunners.NotInstalled;
        var script = Call(source, protocol, service, method, request, null, environment);
        var result = runner.RunPreRequest(script);
        Finish(script, result, environment, log);
        return result.Ok ? null : "pre-request script: " + result.Error;
    }

    /// <summary>
    /// #1111 — <see cref="RunPre"/> for a script that may await: a
    /// <c>ctx.sendRequest</c> goes out through <see cref="SendRequest"/>.
    /// </summary>
    public async Task<string?> RunPreAsync(string source, string protocol, string service, string method,
        BowireScriptRequest request, IDictionary<string, string> environment, ICollection<string> log, CancellationToken ct = default)
    {
        if (runner is null) return BowireScriptRunners.NotInstalled;
        _requestVarsJson = "{}";
        var script = Call(source, protocol, service, method, request, null, environment);
        var result = await runner.RunPreRequestAsync(script, ct).ConfigureAwait(false);
        Finish(script, result, environment, log);
        return result.Ok ? null : "pre-request script: " + result.Error;
    }

    /// <summary>#1111 — <see cref="RunPost"/> for a script that may await.</summary>
    public async Task<string?> RunPostAsync(string source, string protocol, string service, string method,
        BowireScriptRequest request, BowireScriptResponse response, IDictionary<string, string> environment, ICollection<string> log, CancellationToken ct = default)
    {
        if (runner is null) return BowireScriptRunners.NotInstalled;
        var script = Call(source, protocol, service, method, request, response, environment);
        var result = await runner.RunPostResponseAsync(script, ct).ConfigureAwait(false);
        Finish(script, result, environment, log);
        _requestVarsJson = "{}";
        return result.Ok ? null : "post-response script: " + result.Error;
    }

    /// <summary>Run <paramref name="source"/> against the response. Returns the failure to report, or <c>null</c>.</summary>
    public string? RunPost(string source, string protocol, string service, string method,
        BowireScriptRequest request, BowireScriptResponse response, IDictionary<string, string> environment, ICollection<string> log)
    {
        if (runner is null) return BowireScriptRunners.NotInstalled;
        var script = Call(source, protocol, service, method, request, response, environment);
        var result = runner.RunPostResponse(script);
        Finish(script, result, environment, log);
        return result.Ok ? null : "post-response script: " + result.Error;
    }

    private BowireScriptCall Call(string source, string protocol, string service, string method,
        BowireScriptRequest request, BowireScriptResponse? response, IDictionary<string, string> environment) => new()
    {
        Source = source,
        Shape = ShapeOf(protocol),
        Service = service,
        Method = method,
        Request = request,
        Response = response,
        Environment = new Dictionary<string, string>(environment, StringComparer.Ordinal),
        CapturedJson = _capturedJson,
        RequestVarsJson = _requestVarsJson,
        CollectionVarsJson = CollectionVarsJson,
        SendRequest = SendRequest,
        Limits = limits,
    };

    private void Finish(BowireScriptCall script, BowireScriptResult result, IDictionary<string, string> environment, ICollection<string> log)
    {
        _capturedJson = script.CapturedJson;
        _requestVarsJson = script.RequestVarsJson;
        CollectionVarsJson = script.CollectionVarsJson;
        // ctx.env.set writes through, so later tests of the run see it, as
        // the workbench keeps it in the active environment.
        foreach (var (key, value) in script.Environment) environment[key] = value;
        foreach (var line in result.Log) log.Add(line);
    }

    // The shapes scripts.js knows; everything else gets the REST surface,
    // as detectScriptProtocolShape does in the browser.
    /// <summary>
    /// The script-context shape for a protocol id: <c>grpc</c>, <c>mqtt</c>,
    /// <c>websocket</c>, or <c>rest</c> for anything else (null included).
    /// Case-insensitive.
    /// </summary>
    public static string ShapeOf(string? protocol) => (protocol ?? "").ToUpperInvariant() switch
    {
        "GRPC" or "GRPC-WEB" => "grpc",
        "MQTT" => "mqtt",
        "WEBSOCKET" or "WS" or "SOCKET.IO" or "SOCKETIO" => "websocket",
        _ => "rest",
    };
}
