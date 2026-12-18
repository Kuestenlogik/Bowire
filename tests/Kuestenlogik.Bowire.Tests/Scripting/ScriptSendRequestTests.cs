// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Scripting;

namespace Kuestenlogik.Bowire.Tests.Scripting;

/// <summary>
/// #1111 — <c>await ctx.sendRequest(...)</c> on the server side: through the
/// session of a run, the request reaches the protocol plugin it names, and the
/// script continues with its answer. The request scope runs from a call's
/// pre-request to its post-response script; the collection scope for the run.
/// </summary>
public sealed class ScriptSendRequestTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static (BowireScriptSession Session, TokenProtocol Plugin) Session(TimeProvider? clock = null)
    {
        var registry = new BowireProtocolRegistry();
        var plugin = new TokenProtocol();
        registry.Register(plugin);
        var runner = clock is null ? new JintScriptRunner() : new JintScriptRunner(clock);
        var session = new BowireScriptSession(new BowireScriptLimits(), runner)
        {
            SendRequest = BowireScriptSender.Through(registry),
        };
        return (session, plugin);
    }

    [Fact]
    public async Task A_Pre_Request_Script_Logs_In_Through_A_Plugin_And_Uses_The_Token()
    {
        var (session, plugin) = Session();
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };
        var env = new Dictionary<string, string>(StringComparer.Ordinal) { ["user"] = "ada" };

        var failure = await session.RunPreAsync(
            "var res = await ctx.sendRequest({ protocol: 'token', serverUrl: 'http://auth.local', service: 'Auth', method: 'Login', body: { user: ctx.env.get('user') } });"
            + " ctx.request.headers.set('Authorization', 'Bearer ' + res.json().token);",
            "rest", "Orders", "List", request, env, new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal("Bearer t-ada", request.Headers["Authorization"]);
        Assert.Equal(("http://auth.local", "Auth", "Login", """{"user":"ada"}"""), plugin.Last);
    }

    // Three logins in a row: the runner checks the time a script has used
    // before it sends each request, so the later checks see what the slices
    // before them were charged.
    private const string ThreeLogins =
        "var token = '';"
        + " for (var i = 0; i < 3; i++) { var res = await ctx.sendRequest({ protocol: 'token', serverUrl: 'http://auth.local', service: 'Auth', method: 'Login', body: { user: 'ada' } }); token = res.json().token; }"
        + " ctx.request.headers.set('Authorization', 'Bearer ' + token);";

    [Fact]
    public async Task A_Script_Is_Not_Charged_While_It_Waits_For_A_Request()
    {
        // #1164, #1171 — a script's time is its own work, read on the
        // runner's clock around each slice it runs. Each request here takes
        // an hour on that clock, far beyond the 5 s budget, and the script
        // still finishes: the wait is not on its clock. Only the test moves
        // this clock, so no load on the machine can move the result.
        var clock = new ScriptClock();
        var (session, _) = Session(clock);
        var through = session.SendRequest!;
        session.SendRequest = (request, ct) =>
        {
            clock.Advance(TimeSpan.FromHours(1));
            return through(request, ct);
        };
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };

        var failure = await session.RunPreAsync(ThreeLogins,
            "rest", "Orders", "List", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal("Bearer t-ada", request.Headers["Authorization"]);
    }

    [Fact]
    public async Task A_Scripts_Own_Slices_Add_Up_Against_Its_Budget()
    {
        // The counterpart: what the script runs between its requests is
        // charged, slice by slice. Each slice takes 3 s on the runner's
        // clock: the first fits the 5 s budget and sends a request; with the
        // second the script has used 6 s and is stopped before its next one.
        var clock = new ScriptClock { Step = TimeSpan.FromSeconds(3) };
        var (session, plugin) = Session(clock);
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };

        var failure = await session.RunPreAsync(ThreeLogins,
            "rest", "Orders", "List", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Equal("pre-request script: the script ran longer than 5 s and was stopped", failure);
        Assert.Equal(1, plugin.Calls);
    }

    [Fact]
    public async Task The_Slice_After_The_Last_Request_Counts_Against_The_Budget()
    {
        // #1175 — one login, then the script ends. Each slice takes 3 s on
        // the runner's clock: 3 s before the request fit the 5 s budget, the
        // 3 s after it make 6 s. The script is stopped even though no send
        // follows to check the total before.
        var clock = new ScriptClock { Step = TimeSpan.FromSeconds(3) };
        var (session, plugin) = Session(clock);
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };

        var failure = await session.RunPreAsync(
            "var res = await ctx.sendRequest({ protocol: 'token', serverUrl: 'http://auth.local', service: 'Auth', method: 'Login', body: { user: 'ada' } });"
            + " ctx.request.headers.set('Authorization', 'Bearer ' + res.json().token);",
            "rest", "Orders", "List", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Equal("pre-request script: the script ran longer than 5 s and was stopped", failure);
        Assert.Equal(1, plugin.Calls);
        Assert.False(request.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task A_Script_Within_Its_Budget_Across_A_Request_Succeeds()
    {
        // The boundary: 2 s before the request and 2 s after it are 4 s,
        // within the 5 s budget.
        var clock = new ScriptClock { Step = TimeSpan.FromSeconds(2) };
        var (session, _) = Session(clock);
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };

        var failure = await session.RunPreAsync(
            "var res = await ctx.sendRequest({ protocol: 'token', serverUrl: 'http://auth.local', service: 'Auth', method: 'Login', body: { user: 'ada' } });"
            + " ctx.request.headers.set('Authorization', 'Bearer ' + res.json().token);",
            "rest", "Orders", "List", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal("Bearer t-ada", request.Headers["Authorization"]);
    }

    [Fact]
    public async Task A_Script_Without_Requests_Is_Held_To_Its_Budget_On_The_Runners_Clock()
    {
        // A single slice of 6 s on the runner's clock: over the 5 s budget,
        // though the engine's own wall-clock interval never fired.
        var clock = new ScriptClock { Step = TimeSpan.FromSeconds(6) };
        var (session, _) = Session(clock);
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };

        var failure = await session.RunPreAsync("ctx.request.headers.set('X-A', '1');",
            "rest", "Orders", "List", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Equal("pre-request script: the script ran longer than 5 s and was stopped", failure);
        Assert.False(request.Headers.ContainsKey("X-A"));
    }

    [Fact]
    public async Task A_Plugin_That_Is_Not_Loaded_Fails_The_Script_With_The_Reason()
    {
        var (session, _) = Session();

        var failure = await session.RunPreAsync(
            "await ctx.sendRequest({ protocol: 'nope', serverUrl: 'http://x', method: 'M' });",
            "rest", "S", "M", new BowireScriptRequest(), new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Equal("pre-request script: ctx.sendRequest failed: no protocol plugin 'nope' is loaded", failure);
    }

    [Fact]
    public async Task The_Request_Scope_Carries_To_The_Post_Script_And_Ends_With_The_Call()
    {
        var (session, _) = Session();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var request = new BowireScriptRequest();
        var response = new BowireScriptResponse { Body = "{}", Status = "OK" };

        Assert.Null(await session.RunPreAsync("ctx.vars.request.mark = 'one'; ctx.vars.collection.calls = (ctx.vars.collection.calls || 0) + 1;",
            "rest", "S", "M", request, env, new List<string>(), Ct));
        Assert.Null(await session.RunPostAsync("ctx.assert.equal(ctx.vars.request.mark, 'one');",
            "rest", "S", "M", request, response, env, new List<string>(), Ct));

        // The next call starts with an empty request scope; the collection
        // scope carries on.
        Assert.Null(await session.RunPostAsync("ctx.assert.equal(ctx.vars.request.mark, undefined); ctx.assert.equal(ctx.vars.collection.calls, 1);",
            "rest", "S", "M2", request, response, env, new List<string>(), Ct));
        Assert.Equal("""{"calls":1}""", session.CollectionVarsJson);
    }

    [Fact]
    public async Task Without_A_Sender_The_Script_Says_It_Is_Not_Available()
    {
        var session = new BowireScriptSession(new BowireScriptLimits(), new JintScriptRunner());

        var failure = await session.RunPreAsync("await ctx.sendRequest({ url: 'http://x' });",
            "rest", "S", "M", new BowireScriptRequest(), new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Equal("pre-request script: ctx.sendRequest failed: ctx.sendRequest is not available in this host", failure);
    }

    // The runner's clock, moved only by the test: by Advance, and by Step on
    // every read, so each slice the runner times takes exactly Step.
    private sealed class ScriptClock : TimeProvider
    {
        private long _ticks;
        public TimeSpan Step { get; init; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Add(ref _ticks, Step.Ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    // Answers Auth/Login with a token named after the user it was sent.
    private sealed class TokenProtocol : IBowireProtocol
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public (string Url, string Service, string Method, string Body) Last { get; private set; }
        public string Id => "token";
        public string Name => "Token";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            Last = (serverUrl, service, method, jsonMessages[0]);
            var user = System.Text.Json.JsonDocument.Parse(jsonMessages[0]).RootElement.GetProperty("user").GetString();
            return Task.FromResult(new InvokeResult($$"""{"token":"t-{{user}}"}""", 2, "OK", new Dictionary<string, string>()));
        }

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.Yield();
            yield break;
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
