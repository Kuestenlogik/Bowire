// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.App;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// #1058 — the pre-request and post-response scripts of a flow's request
/// steps in <c>bowire test</c>, against the stub protocol, which echoes the
/// request's <c>id</c>: <c>ctx.env</c> over the flow's environment,
/// <c>ctx.vars.captured</c> across the run, and a failing script failing its
/// step with its message.
/// </summary>
public sealed class FlowStepScriptTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bowire-flow-scripts-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    private static string Step(string id, string body, string? pre = null, string? post = null, string expectations = "[]") => $$"""
        {
          "id": "{{id}}", "type": "request", "protocol": "_test_runner_stub", "serverUrl": "http://stub.local",
          "service": "Svc", "method": "Echo", "body": {{System.Text.Json.JsonSerializer.Serialize(body)}},
          "preScript": {{System.Text.Json.JsonSerializer.Serialize(pre)}},
          "postScript": {{System.Text.Json.JsonSerializer.Serialize(post)}},
          "expectations": {{expectations}}
        }
        """;

    private async Task<(int Code, string Out)> RunAsync(params string[] steps)
    {
        var path = Path.Combine(_dir, "flow.json");
        await File.WriteAllTextAsync(path, $$"""
            { "id": "flow_scripts", "name": "scripted", "nodes": [ {{string.Join(",", steps)}} ] }
            """, TestContext.Current.CancellationToken);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await FlowTestRunner.RunAsync(
            new FlowTestCliOptions { FlowPath = path, EnvOverrides = ["seed=41"] }, stdout, stderr, TestContext.Current.CancellationToken);
        return (code, stdout + stderr.ToString());
    }

    [Fact]
    public async Task A_Pre_Script_Changes_The_Request_From_The_Flows_Environment()
    {
        var (code, output) = await RunAsync(Step("n1", "{\"id\":\"0\"}",
            pre: "var b = JSON.parse(ctx.request.body); b.id = String(Number(ctx.env.get('seed')) + 1); ctx.request.body = JSON.stringify(b); ctx.log('signed', b.id);",
            expectations: """[ { "id": "e1", "kind": "body-path", "operator": "equals", "target": "$.echo", "expected": "42" } ]"""));

        Assert.True(code == 0, output);
        Assert.Contains("log: signed 42", output, StringComparison.Ordinal);
        Assert.Contains("1/1 expectations passed", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Env_And_Captured_Values_Carry_From_Step_To_Step()
    {
        var (code, output) = await RunAsync(
            Step("first", "{\"id\":\"7\"}",
                post: "ctx.vars.captured.lastEcho = ctx.response.json().echo; ctx.env.set('token', 'tok-' + ctx.response.json().echo);"),
            Step("second", "{\"id\":\"{{token}}\"}",
                pre: "ctx.assert.equal(ctx.vars.captured.lastEcho, '7', 'captured value'); ctx.log('token', ctx.env.get('token'));",
                expectations: """[ { "id": "e1", "kind": "body-path", "operator": "equals", "target": "$.echo", "expected": "tok-7" } ]"""));

        Assert.True(code == 0, output);
        Assert.Contains("log: token tok-7", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Failed_Assertion_In_A_Post_Script_Fails_The_Step_With_Its_Message()
    {
        var (code, output) = await RunAsync(Step("n1", "{\"id\":\"1\"}",
            post: "ctx.assert.equal(ctx.response.json().echo, '2', 'echo should be 2');"));

        Assert.NotEqual(0, code);
        Assert.Contains("post-response script", output, StringComparison.Ordinal);
        Assert.Contains("echo should be 2", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Step_Without_Scripts_Runs_As_Before()
    {
        var (code, output) = await RunAsync(Step("n1", "{\"id\":\"5\"}",
            expectations: """[ { "id": "e1", "kind": "body-path", "operator": "equals", "target": "$.echo", "expected": "5" } ]"""));

        Assert.True(code == 0, output);
        Assert.DoesNotContain("log:", output, StringComparison.Ordinal);
    }
}
