// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Endpoints;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// #1071 — the parts of running an MCP App that need no browser: which message
/// an expectation accepts, the harness session's handshake, and how a browser
/// is opened headless or as a window.
/// </summary>
public sealed class McpAppHarnessTests
{
    private static JsonObject Message(string json) => JsonNode.Parse(json)!.AsObject();

    [Theory]
    [InlineData("""{ "name": "save" }""", true)]
    [InlineData("""{ "name": "save", "arguments": { "note": "hi" } }""", true)]
    [InlineData("""{ "arguments": { "tags": [ "b" ] } }""", true)]
    [InlineData("""{ "name": "load" }""", false)]
    [InlineData("""{ "arguments": { "note": "other" } }""", false)]
    [InlineData("""{ "arguments": { "tags": [ "c" ] } }""", false)]
    public void An_Expectation_Accepts_A_Message_That_Contains_Its_Params(string expected, bool matches)
    {
        var message = Message("""{ "jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": { "name": "save", "arguments": { "note": "hi", "tags": [ "a", "b" ] } } }""");

        Assert.Equal(matches, McpAppMessageMatch.Matches(message, "tools/call", JsonNode.Parse(expected)));
    }

    [Fact]
    public void Another_Method_Never_Matches()
    {
        var message = Message("""{ "jsonrpc": "2.0", "method": "ui/notifications/initialized", "params": {} }""");

        Assert.False(McpAppMessageMatch.Matches(message, "tools/call", null));
        Assert.True(McpAppMessageMatch.Matches(message, "ui/notifications/initialized", null));
    }

    [Fact]
    public async Task A_Session_Answers_As_Soon_As_The_App_Sends_The_Message()
    {
        var session = BowireMcpAppHarnessEndpoints.Create(new JsonObject { ["tool"] = "board" });
        try
        {
            var waiting = session.ExpectAsync("tools/call", null, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(waiting.IsCompleted);

            session.Add(new JsonObject { ["kind"] = "message", ["direction"] = "out", ["message"] = Message("""{ "jsonrpc": "2.0", "method": "tools/call" }""") });
            session.Add(new JsonObject { ["kind"] = "message", ["direction"] = "in", ["message"] = Message("""{ "jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {} }""") });

            var outcome = await waiting;
            Assert.True(outcome["matched"]!.GetValue<bool>());
        }
        finally
        {
            BowireMcpAppHarnessEndpoints.Remove(session.Id);
        }
    }

    [Fact]
    public async Task A_Session_That_Times_Out_Lists_What_The_App_Sent()
    {
        var session = BowireMcpAppHarnessEndpoints.Create(new JsonObject { ["tool"] = "board" });
        try
        {
            session.Add(new JsonObject { ["kind"] = "message", ["direction"] = "in", ["message"] = Message("""{ "jsonrpc": "2.0", "id": 1, "method": "ui/initialize" }""") });

            var outcome = await session.ExpectAsync("ui/message", null, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);

            Assert.False(outcome["matched"]!.GetValue<bool>());
            Assert.Equal("ui/initialize", outcome["sent"]![0]!["method"]!.GetValue<string>());
        }
        finally
        {
            BowireMcpAppHarnessEndpoints.Remove(session.Id);
        }
    }

    [Fact]
    public async Task An_App_That_Never_Sends_Anything_Ends_The_Wait_At_The_Start_Bound()
    {
        // #1112 — the app's own window would be ten minutes; it never opens.
        var session = BowireMcpAppHarnessEndpoints.Create(new JsonObject { ["tool"] = "board" });
        try
        {
            var outcome = await session.ExpectAsync("ui/message", null, TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(10), TestContext.Current.CancellationToken);

            Assert.False(outcome["matched"]!.GetValue<bool>());
            Assert.Empty(outcome["sent"]!.AsArray());
        }
        finally
        {
            BowireMcpAppHarnessEndpoints.Remove(session.Id);
        }
    }

    [Fact]
    public async Task The_Apps_Window_Opens_With_Its_First_Message()
    {
        // #1112 — a slow start (here: ten minutes allowed) does not eat the
        // app's window; the window starts when the app first speaks.
        var session = BowireMcpAppHarnessEndpoints.Create(new JsonObject { ["tool"] = "board" });
        try
        {
            var waiting = session.ExpectAsync("ui/message", null, TimeSpan.FromMinutes(10), TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
            session.Add(new JsonObject { ["kind"] = "status", ["status"] = "loading" });
            session.Add(new JsonObject { ["kind"] = "message", ["direction"] = "in", ["message"] = Message("""{ "jsonrpc": "2.0", "id": 1, "method": "ui/initialize" }""") });

            var outcome = await waiting;

            Assert.False(outcome["matched"]!.GetValue<bool>());
            Assert.Equal("ui/initialize", outcome["sent"]![0]!["method"]!.GetValue<string>());
        }
        finally
        {
            BowireMcpAppHarnessEndpoints.Remove(session.Id);
        }
    }

    [Fact]
    public async Task A_Harness_Error_Ends_The_Wait_With_It()
    {
        var session = BowireMcpAppHarnessEndpoints.Create(new JsonObject { ["tool"] = "board" });
        try
        {
            session.Add(new JsonObject { ["kind"] = "error", ["error"] = "The app ui://x has no HTML." });

            var outcome = await session.ExpectAsync("tools/call", null, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            Assert.Equal("The app ui://x has no HTML.", outcome["error"]!.GetValue<string>());
        }
        finally
        {
            BowireMcpAppHarnessEndpoints.Remove(session.Id);
        }
    }

    [Fact]
    public void A_Headless_Browser_Opens_The_Page_Without_A_Window_And_A_Headed_One_As_An_App_Window()
    {
        var headless = ChromiumBrowser.ArgumentsFor("http://127.0.0.1:1/h", "C:/p", headed: false);
        var headed = ChromiumBrowser.ArgumentsFor("http://127.0.0.1:1/h", "C:/p", headed: true);

        Assert.Contains("--headless=new", headless);
        Assert.Contains("http://127.0.0.1:1/h", headless);
        Assert.Contains("--user-data-dir=C:/p", headless);
        Assert.DoesNotContain("--headless=new", headed);
        Assert.Contains("--app=http://127.0.0.1:1/h", headed);
    }

    [Fact]
    public void A_Configured_Browser_That_Does_Not_Exist_Is_Not_Found()
    {
        Assert.Null(ChromiumBrowser.Find(Path.Combine(Path.GetTempPath(), "no-such-browser-1071.exe")));
    }
}
