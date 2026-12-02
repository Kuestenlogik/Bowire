// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Kuestenlogik.Bowire.Protocol.Mcp.Tests;

/// <summary>
/// #1071 — a flow step runs the MCP App its tool shows, in a headless browser,
/// with the call's input and result, and expects a message from it. The app
/// here answers the tool result by calling <c>save</c> with what it was given;
/// a step expecting a message it never sends fails and lists what it sent.
/// </summary>
public sealed class FlowMcpAppRunTests : IDisposable
{
    private readonly string _tempDir = SafePath.Combine(Path.GetTempPath(), "bowire-flow-app-run-" + Guid.NewGuid().ToString("N"));

    public FlowMcpAppRunTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    // A minimal MCP App, without the SDK: initialize, then on the tool's
    // result call `save` with the input's note and the result's text.
    private const string AppHtml = """
        <!doctype html><html><body><p>board</p><script>
        var id = 0, pending = {}, input = {};
        function send(m) { parent.postMessage(m, '*'); }
        function request(method, params) { var i = ++id; send({ jsonrpc: '2.0', id: i, method: method, params: params }); return new Promise(function (r) { pending[i] = r; }); }
        window.addEventListener('message', function (e) {
          var m = e.data; if (!m || !m.jsonrpc) return;
          if (m.id && pending[m.id] && !m.method) { pending[m.id](m.result); delete pending[m.id]; return; }
          if (m.method === 'ui/notifications/tool-input') input = (m.params && m.params.arguments) || {};
          if (m.method === 'ui/notifications/tool-result') {
            var text = (m.params && m.params.content && m.params.content[0] && m.params.content[0].text) || '';
            request('tools/call', { name: 'save', arguments: { note: input.note, shown: text } }).then(function (r) {
              var said = (r && r.content && r.content[0] && r.content[0].text) || '';
              request('ui/message', { role: 'user', content: [{ type: 'text', text: 'got ' + said }] });
            });
          }
        });
        request('ui/initialize', { appInfo: { name: 'board', version: '1' }, appCapabilities: {}, protocolVersion: '2026-01-26' })
          .then(function () { send({ jsonrpc: '2.0', method: 'ui/notifications/initialized', params: {} }); });
        </script></body></html>
        """;

    private async Task<(int Code, string Output)> RunFlowAsync(string serverUrl, string app)
    {
        var flow = $$"""
        {
          "id":"flow_app_run","name":"App run",
          "nodes":[
            { "id":"board","type":"request","protocol":"mcp","serverUrl":"{{serverUrl}}",
              "service":"Tools","method":"board","body":"{\"note\":\"hello\"}",
              "app": {{app}} }
          ]
        }
        """;
        var ct = TestContext.Current.CancellationToken;
        var flowPath = SafePath.Combine(_tempDir, "flow.json");
        await File.WriteAllTextAsync(flowPath, flow, ct);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var rc = await FlowTestRunner.RunAsync(new FlowTestCliOptions { FlowPath = flowPath }, stdout, stderr, ct);
        return (rc, stdout + stderr.ToString());
    }

    private static void SkipWithoutBrowser()
    {
        var configured = Environment.GetEnvironmentVariable("BOWIRE_BROWSER");
        Assert.SkipWhen(ChromiumBrowser.Find(configured) is null, "No Chromium-based browser on this machine.");
    }

    [Fact]
    public async Task The_App_Sends_The_Expected_Call_With_What_The_Tool_Gave_It()
    {
        SkipWithoutBrowser();
        await using var server = await AppServer.StartAsync(TestContext.Current.CancellationToken);

        var (code, output) = await RunFlowAsync(server.Url,
            """{ "method": "tools/call", "params": { "name": "save", "arguments": { "note": "hello", "shown": "board for hello" } }, "timeoutMs": 30000 }""");

        Assert.True(code == 0, output);
        Assert.Contains("app sent tools/call", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Message_The_App_Never_Sends_Fails_The_Step_With_What_It_Did_Send()
    {
        SkipWithoutBrowser();
        await using var server = await AppServer.StartAsync(TestContext.Current.CancellationToken);

        var (code, output) = await RunFlowAsync(server.Url,
            """{ "method": "ui/open-link", "timeoutMs": 4000 }""");

        Assert.NotEqual(0, code);
        Assert.Contains("app did not send ui/open-link", output, StringComparison.Ordinal);
        Assert.Contains("ui/initialize", output, StringComparison.Ordinal);
        Assert.Contains("tools/call", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Recorded_Session_Replays_Without_Its_Server()
    {
        // The app's document and the answers it got, as the recorder keeps
        // them; no MCP server runs at all.
        var browser = ChromiumBrowser.Find(Environment.GetEnvironmentVariable("BOWIRE_BROWSER"));
        Assert.SkipWhen(browser is null, "No Chromium-based browser on this machine.");
        var ct = TestContext.Current.CancellationToken;
        await using var host = await McpAppTestHost.StartAsync(new BowireProtocolRegistry(), browser, headed: false, ct);
        var spec = new JsonObject
        {
            ["tool"] = "board",
            ["html"] = AppHtml,
            ["ui"] = new JsonObject(),
            ["arguments"] = new JsonObject { ["note"] = "hello" },
            ["result"] = JsonNode.Parse("""{ "content": [ { "type": "text", "text": "board for hello" } ] }"""),
            ["replay"] = JsonNode.Parse("""
                { "tools": [ { "key": "save", "arguments": { "note": "hello", "shown": "board for hello" },
                               "result": { "content": [ { "type": "text", "text": "saved from the recording" } ] } } ],
                  "resources": [] }
                """),
        };

        var outcome = await host.RunAsync(spec, "ui/message",
            JsonNode.Parse("""{ "content": [ { "text": "got saved from the recording" } ] }"""), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), ct);

        Assert.True(outcome["matched"]?.GetValue<bool>() == true, outcome.ToJsonString());
    }

    private sealed class AppServer(WebApplication app, string url) : IAsyncDisposable
    {
        public string Url { get; } = url;

        public static async Task<AppServer> StartAsync(CancellationToken ct)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
            builder.Logging.ClearProviders();
            var meta = new JsonObject { ["ui"] = new JsonObject { ["resourceUri"] = "ui://test/board.html" } };
            builder.Services.AddMcpServer()
                .WithHttpTransport(o => o.Stateless = true)
                .WithTools(
                [
                    McpServerTool.Create((string note) => "board for " + note, new McpServerToolCreateOptions { Name = "board", Meta = meta }),
                    McpServerTool.Create((string note, string shown) => "saved " + note, new McpServerToolCreateOptions { Name = "save" }),
                ])
                .WithResources(
                [
                    McpServerResource.Create(
                        () => new TextResourceContents { Uri = "ui://test/board.html", MimeType = BowireMcpProtocol.AppsMimeType, Text = AppHtml },
                        new McpServerResourceCreateOptions { UriTemplate = "ui://test/board.html", Name = "board", MimeType = BowireMcpProtocol.AppsMimeType }),
                ]);
            var app = builder.Build();
            app.MapMcp();
            await app.StartAsync(ct);
            return new AppServer(app, app.Urls.First());
        }

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
