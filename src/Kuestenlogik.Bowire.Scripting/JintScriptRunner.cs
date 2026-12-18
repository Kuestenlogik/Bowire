// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Native;
using Jint.Runtime;

namespace Kuestenlogik.Bowire.Scripting;

/// <summary>
/// Runs scripts with the workbench's own runtime, <c>wwwroot/js/scripts.js</c>,
/// in Jint (#672). The browser and <c>bowire test</c> therefore build the same
/// <c>ctx</c> from the same code: what the conformance suite checks is the
/// engine, not two implementations of one API.
/// </summary>
/// <remarks>
/// <para>
/// Sandbox: Jint exposes no .NET types unless asked to, so a script has no
/// file system, no process and no network. Every run gets a fresh engine with
/// a wall-clock timeout, a memory ceiling, a statement limit and a recursion
/// limit; reaching one stops the script with a .NET exception the script
/// cannot catch, and the run reports it.
/// </para>
/// </remarks>
public sealed class JintScriptRunner : IBowireScriptRunner
{
    private readonly TimeProvider _clock;

    /// <summary>A runner that times scripts on the system clock.</summary>
    public JintScriptRunner() : this(TimeProvider.System) { }

    /// <summary>
    /// A runner that times scripts on <paramref name="clock"/>: a script's
    /// time is what this clock shows around the slices the script itself
    /// runs, summed (#1171).
    /// </summary>
    public JintScriptRunner(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    private static readonly Lazy<Prepared<Acornima.Ast.Script>> s_runtime = new(() =>
    {
        using var stream = typeof(JintScriptRunner).Assembly.GetManifestResourceStream("Kuestenlogik.Bowire.Scripting.scripts.js")
            ?? throw new InvalidOperationException("scripts.js is not embedded");
        using var reader = new StreamReader(stream);
        // scripts.js is a fragment of the workbench's bundle: it expects the
        // bundle's `t` (only its lint calls it) and exports through `window`.
        var source = "var window = {};\nfunction t(key) { return key; }\n" + reader.ReadToEnd();
        return Engine.PrepareScript(source, "scripts.js");
    });

    // #1164 — the first run in a process pays for parsing the runtime and for
    // compiling the engine's code for what a script does: run, await a
    // request, read its answer. That start-up is the host's, not a script's,
    // so it happens once, here, in a run without limits, before any script's
    // time is counted. On a machine busy with other work it took longer than
    // a script's whole budget.
    private static readonly Lazy<bool> s_warmed = new(() =>
    {
        var call = new BowireScriptCall
        {
            Source = "var res = await ctx.sendRequest({ protocol: 'warm-up', body: { a: 1 } });"
                + " ctx.request.headers.set('X-Warm', String(res.status) + res.json().ok);",
            Request = new BowireScriptRequest { Url = "http://warm-up.invalid/", Method = "GET" },
        };
        Run(call, "pre", TimeProvider.System,
            (_, _) => Task.FromResult(new BowireScriptSendResponse { Status = "OK", Body = """{"ok":true}""" }),
            CancellationToken.None, limited: false);
        return true;
    });

    // The runtime's own entry for an engine of its own: JSON in, JSON out.
    // QuickJS in the workbench calls the same function (#1062).
    // #1111 — the script may await, so the entry leaves its JSON in
    // globalThis.__bowireDone once the script settles; the runner drives the
    // engine's jobs until then.
    private const string Bridge = "(function (inputJson) { window.__bowireScripts.runJsonInto(inputJson); })";

    /// <inheritdoc/>
    public BowireScriptResult RunPreRequest(BowireScriptCall script) => Run(script, "pre", _clock, send: null, CancellationToken.None);

    /// <inheritdoc/>
    public BowireScriptResult RunPostResponse(BowireScriptCall script) => Run(script, "post", _clock, send: null, CancellationToken.None);

    /// <inheritdoc/>
    public ValueTask<BowireScriptResult> RunPreRequestAsync(BowireScriptCall script, CancellationToken ct = default)
        => RunOnOwnThread(script, "pre", _clock, ct);

    /// <inheritdoc/>
    public ValueTask<BowireScriptResult> RunPostResponseAsync(BowireScriptCall script, CancellationToken ct = default)
        => RunOnOwnThread(script, "post", _clock, ct);

    // Jint settles a promise only on the thread its engine runs on, so an
    // awaiting script runs on a thread of its own, and waiting for a
    // ctx.sendRequest blocks that thread, never the caller.
    private static ValueTask<BowireScriptResult> RunOnOwnThread(BowireScriptCall script, string phase, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (string.IsNullOrWhiteSpace(script.Source)) return ValueTask.FromResult(new BowireScriptResult(true, null, false, []));
        return new ValueTask<BowireScriptResult>(Task.Factory.StartNew(
            () => Run(script, phase, clock, script.SendRequest, ct),
            ct, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }

    private static BowireScriptResult Run(BowireScriptCall call, string phase, TimeProvider clock,
        Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>>? send, CancellationToken ct,
        bool limited = true)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (string.IsNullOrWhiteSpace(call.Source)) return new BowireScriptResult(true, null, false, []);
        if (limited) _ = s_warmed.Value;

        var limits = call.Limits;
        using var engine = limited
            ? new Engine(o => o
                .TimeoutInterval(limits.Timeout)
                .LimitMemory(limits.MemoryBytes)
                .MaxStatements(limits.MaxStatements)
                .LimitRecursion(256))
            : new Engine();

        var pending = new List<(string Spec, Action<JsValue> Resolve)>();
        engine.SetValue("__bowireSendRequest", new Func<string, JsValue>(spec =>
        {
            var promise = engine.Advanced.RegisterPromise();
            pending.Add((spec, promise.Resolve));
            return promise.Promise;
        }));

        // The time limit is the script's own running: the engine's interval
        // is reset for each slice, and the slices are summed here, so a
        // script waiting for a request is not counted while it waits. Setting
        // up the runtime in the engine is the host's work and is not counted
        // either (#1164). The slices are read on the runner's clock (#1171);
        // the engine's own interval stops a single slice on the wall clock.
        var used = TimeSpan.Zero;
        var sent = 0;
        string resultJson;
        try
        {
            engine.Execute(s_runtime.Value);
            var bridge = engine.Evaluate(Bridge);
            var input = InputJson(call, phase);

            var started = clock.GetTimestamp();
            engine.Constraints.Reset();
            engine.Invoke(bridge, input);
            engine.Advanced.ProcessTasks();
            used += clock.GetElapsedTime(started);

            while (true)
            {
                // The total is checked after every slice, the last one too
                // (#1175): the engine's own limit restarts with each slice,
                // so without this a script could use close to twice its
                // budget (one slice just under it before a send, one after)
                // and still succeed.
                if (limited && used >= limits.Timeout) throw new TimeoutException();
                if (engine.GetValue("__bowireDone") is { } done && done.IsString())
                {
                    resultJson = done.AsString();
                    break;
                }
                if (pending.Count == 0) return Stopped("the script waited for something that never came and was stopped");

                var batch = pending.ToList();
                pending.Clear();
                foreach (var (spec, resolve) in batch)
                {
                    sent++;
                    var answer = sent > limits.MaxRequests
                        ? new BowireScriptSendResponse { Error = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"the script sent more than {limits.MaxRequests} requests with ctx.sendRequest and was stopped") }
                        : Send(send, spec, ct);
                    resolve(AnswerJson(answer));
                }

                started = clock.GetTimestamp();
                engine.Constraints.Reset();
                engine.Advanced.ProcessTasks();
                used += clock.GetElapsedTime(started);
            }
        }
        catch (TimeoutException)
        {
            return Stopped(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the script ran longer than {limits.Timeout.TotalSeconds:0.###} s and was stopped"));
        }
        catch (MemoryLimitExceededException)
        {
            return Stopped(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the script allocated more than {limits.MemoryBytes / (1024 * 1024)} MB and was stopped"));
        }
        catch (StatementsCountOverflowException)
        {
            return Stopped(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"the script ran more than {limits.MaxStatements} statements and was stopped"));
        }
        catch (RecursionDepthOverflowException)
        {
            return Stopped("the script recursed too deeply and was stopped");
        }

        return Apply(call, JsonNode.Parse(resultJson)!.AsObject());
    }

    // One ctx.sendRequest, through the caller's invoke path. Blocks the
    // script's own thread (see RunOnOwnThread); a failure is the script's
    // to see, as the request's error.
    private static BowireScriptSendResponse Send(
        Func<BowireScriptSendRequest, CancellationToken, Task<BowireScriptSendResponse>>? send, string specJson, CancellationToken ct)
    {
        if (send is null) return new BowireScriptSendResponse { Error = "ctx.sendRequest is not available in this host" };
        BowireScriptSendRequest request;
        try
        {
            var spec = JsonNode.Parse(specJson)!.AsObject();
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (spec["headers"] is JsonObject h) foreach (var (k, v) in h) headers[k] = Text(v) ?? "";
            request = new BowireScriptSendRequest
            {
                Protocol = Text(spec["protocol"]) ?? "rest",
                ServerUrl = Text(spec["serverUrl"]) ?? "",
                Service = Text(spec["service"]) ?? "",
                Method = Text(spec["method"]) ?? "",
                Headers = headers,
                Body = Text(spec["body"]) ?? "",
            };
        }
        catch (JsonException ex)
        {
            return new BowireScriptSendResponse { Error = "the request is not valid: " + ex.Message };
        }
        try
        {
            return send(request, ct).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new BowireScriptSendResponse { Error = ex.Message };
        }
    }

    private static string AnswerJson(BowireScriptSendResponse answer)
    {
        var json = new JsonObject();
        if (answer.Error is not null) json["error"] = answer.Error;
        if (answer.Status is not null) json["status"] = answer.Status;
        json["body"] = answer.Body ?? "";
        json["headers"] = ToObject(answer.Headers);
        json["durationMs"] = answer.DurationMs;
        return json.ToJsonString();
    }

    private static BowireScriptResult Stopped(string why) => new(false, why, false, []);

    private static string InputJson(BowireScriptCall call, string phase)
    {
        var request = new JsonObject
        {
            ["url"] = call.Request.Url,
            ["method"] = call.Request.Method,
            ["body"] = call.Request.Body,
            ["headers"] = ToObject(call.Request.Headers),
            ["query"] = ToObject(call.Request.Query),
        };
        if (call.Request.DeadlineSeconds > 0) request["deadlineSeconds"] = call.Request.DeadlineSeconds;

        JsonObject? response = call.Response is null ? null : new JsonObject
        {
            ["body"] = call.Response.Body,
            ["status"] = call.Response.Status,
            ["durationMs"] = call.Response.DurationMs,
            ["headers"] = ToObject(call.Response.Headers),
        };

        JsonNode captured;
        try { captured = JsonNode.Parse(string.IsNullOrWhiteSpace(call.CapturedJson) ? "{}" : call.CapturedJson) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { captured = new JsonObject(); }

        return new JsonObject
        {
            ["phase"] = phase,
            ["source"] = call.Source,
            ["shape"] = call.Shape,
            ["service"] = call.Service,
            ["method"] = call.Method,
            ["request"] = request,
            ["response"] = response,
            ["env"] = ToObject(call.Environment),
            ["captured"] = captured,
            ["requestVars"] = ParseObject(call.RequestVarsJson),
            ["collectionVars"] = ParseObject(call.CollectionVarsJson),
        }.ToJsonString();
    }

    // What the script left behind: a pre-request script's request, the
    // environment and the captured values, back onto the call.
    private static BowireScriptResult Apply(BowireScriptCall call, JsonObject result)
    {
        if (result["request"] is JsonObject request)
        {
            call.Request.Url = Text(request["url"]) ?? call.Request.Url;
            call.Request.Method = Text(request["method"]) ?? call.Request.Method;
            // A script may set the body to an object; the wire takes its JSON.
            call.Request.Body = request["body"] is JsonValue v && v.TryGetValue<string>(out var s) ? s
                : request["body"]?.ToJsonString() ?? "";
            Replace(call.Request.Headers, request["headers"] as JsonObject);
            Replace(call.Request.Query, request["query"] as JsonObject);
            if (request["deadlineSeconds"] is JsonValue d && d.TryGetValue<double>(out var seconds)) call.Request.DeadlineSeconds = seconds;
        }
        Replace(call.Environment, result["env"] as JsonObject);
        call.CapturedJson = result["captured"]?.ToJsonString() ?? "{}";
        if (result["requestVars"] is JsonObject requestVars) call.RequestVarsJson = requestVars.ToJsonString();
        if (result["collectionVars"] is JsonObject collectionVars) call.CollectionVarsJson = collectionVars.ToJsonString();

        var log = (result["log"] as JsonArray ?? []).Select(e => Text(e?["message"]) ?? "").ToList();
        return new BowireScriptResult(
            result["ok"]?.GetValue<bool>() ?? false,
            Text(result["error"]),
            result["assertFail"]?.GetValue<bool>() ?? false,
            log);
    }

    private static JsonObject ParseObject(string? json)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static JsonObject ToObject(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in pairs) obj[key] = value;
        return obj;
    }

    private static void Replace(IDictionary<string, string> target, JsonObject? source)
    {
        if (source is null) return;
        target.Clear();
        foreach (var (key, value) in source)
        {
            target[key] = value switch
            {
                null => "",
                JsonValue jv when jv.TryGetValue<string>(out var s) => s,
                _ => value.ToJsonString(),
            };
        }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString();
}
