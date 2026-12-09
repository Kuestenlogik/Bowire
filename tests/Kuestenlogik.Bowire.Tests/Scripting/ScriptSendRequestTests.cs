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

    private static (BowireScriptSession Session, TokenProtocol Plugin) Session()
    {
        var registry = new BowireProtocolRegistry();
        var plugin = new TokenProtocol();
        registry.Register(plugin);
        var session = new BowireScriptSession(new BowireScriptLimits(), new JintScriptRunner())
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

    [Fact]
    public async Task A_Script_Is_Charged_Only_For_Its_Own_Work()
    {
        // #1164 — the runner's start-up (parsing its runtime, compiling the
        // engine's code) is not the script's time: a login script fits in a
        // budget far below that start-up, also as the first script of a
        // process, where it took 200-300 ms of the budget before.
        var registry = new BowireProtocolRegistry();
        registry.Register(new TokenProtocol());
        var session = new BowireScriptSession(new BowireScriptLimits { Timeout = TimeSpan.FromMilliseconds(50) }, new JintScriptRunner())
        {
            SendRequest = BowireScriptSender.Through(registry),
        };
        var request = new BowireScriptRequest { Url = "http://api.local/orders", Method = "GET" };

        var failure = await session.RunPreAsync(
            "var res = await ctx.sendRequest({ protocol: 'token', serverUrl: 'http://auth.local', service: 'Auth', method: 'Login', body: { user: 'ada' } });"
            + " ctx.request.headers.set('Authorization', 'Bearer ' + res.json().token);",
            "rest", "Orders", "List", request, new Dictionary<string, string>(), new List<string>(), Ct);

        Assert.Null(failure);
        Assert.Equal("Bearer t-ada", request.Headers["Authorization"]);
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

    // Answers Auth/Login with a token named after the user it was sent.
    private sealed class TokenProtocol : IBowireProtocol
    {
        public (string Url, string Service, string Method, string Body) Last { get; private set; }
        public string Id => "token";
        public string Name => "Token";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
        {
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
