// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text.Json;
using Kuestenlogik.Bowire.Protocol.Sse;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Protocol.Sse.Tests;

/// <summary>
/// Hosts a tiny in-process Kestrel SSE endpoint and exercises the full
/// <c>SseSubscriber</c> + <c>BowireSseProtocol</c> streaming path. Sits one
/// notch above pure unit tests but stays in this project because the
/// fixture is a single ~10-line Kestrel app — no external infrastructure,
/// no flaky network dependencies. Lifts <c>SseSubscriber</c> from 0% to
/// "good enough" by covering the event parser, comment lines, multi-line
/// data fields, and the retry+id+event header path.
/// </summary>
[Collection<SseTestGroup>]
public sealed class SseSubscriberLiveServerTests : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string _baseUrl;

    public SseSubscriberLiveServerTests()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.ConfigureKestrel((Action<KestrelServerOptions>)(o => o.Listen(IPAddress.Loopback, 0)));
        builder.Logging.ClearProviders();

        _app = builder.Build();

        // Three event-stream endpoints covering the cases SseSubscriber's
        // parser needs to walk:
        //   /events/simple   → one event with id+event+data+retry
        //   /events/multi    → one event whose data spans multiple lines
        //   /events/comments → one event preceded by ":heartbeat" comments
        _app.MapGet("/events/simple", WriteSimple);
        _app.MapGet("/events/multi", WriteMultiline);
        _app.MapGet("/events/comments", WriteComments);
        // A 2xx response that is NOT text/event-stream — the content-type guard
        // must surface this as an error envelope instead of parsing the body.
        _app.MapGet("/notstream", WriteHtml);
        _app.MapGet("/events/headers", WriteHeaderNames);
        // #863 — value whitespace, a bare field name, and an event
        // type that must not outlive the block it was set in.
        _app.MapGet("/events/spaced", (HttpContext ctx) => WriteRaw(ctx, "data:  indented\nevent:\ttabbed\n\n"));
        _app.MapGet("/events/bare", (HttpContext ctx) => WriteRaw(ctx, "data\n\n"));
        _app.MapGet("/events/stale-type", (HttpContext ctx) => WriteRaw(ctx, "event: stale\n\ndata: fresh\n\n"));

        _app.Start();

        var addressFeature = _app.Services
            .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>();
        _baseUrl = addressFeature!.Addresses.First();
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static async Task WriteSimple(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        await ctx.Response.WriteAsync(
            "id: 42\nevent: tick\nretry: 1500\ndata: hello world\n\n",
            ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private static async Task WriteMultiline(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        // Two data: lines should be joined with a newline; no event/id/retry.
        await ctx.Response.WriteAsync(
            "data: line1\ndata: line2\n\n",
            ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private static async Task WriteComments(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        // Comment lines start with ':' — must be ignored by the parser.
        // Then a real event after a heartbeat. The retry: line with garbage
        // exercises the int-parse failure branch (kept null on failure).
        await ctx.Response.WriteAsync(
            ": heartbeat\nretry: notanumber\ndata: payload\n\n",
            ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private static async Task WriteHeaderNames(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/event-stream";
        var names = string.Join(",", ctx.Request.Headers.Keys);
        await ctx.Response.WriteAsync("data: " + names + "\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private static async Task WriteRaw(HttpContext ctx, string body)
    {
        ctx.Response.ContentType = "text/event-stream";
        await ctx.Response.WriteAsync(body, ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
    }

    private async Task<List<JsonElement>> ReadAllEventsAsync(string path)
    {
        // The handlers write their block and return, which ends the
        // response, so the subscription ends with the stream.
        var protocol = new BowireSseProtocol();
        var events = new List<JsonElement>();
        await foreach (var json in protocol.SubscribeAsync(_baseUrl + path, headers: null, TestContext.Current.CancellationToken))
        {
            using var doc = JsonDocument.Parse(json);
            events.Add(doc.RootElement.Clone());
        }
        return events;
    }

    [Fact]
    public async Task SubscribeAsync_Strips_Exactly_One_Space_From_A_Value()
    {
        // The spec removes ONE leading U+0020 after the colon; the rest is
        // the value. TrimStart ate all leading whitespace, tabs included.
        var evt = Assert.Single(await ReadAllEventsAsync("/events/spaced"));

        Assert.Equal(" indented", evt.GetProperty("Data").GetString());
        Assert.Equal("\ttabbed", evt.GetProperty("Event").GetString());
    }

    [Fact]
    public async Task SubscribeAsync_Treats_A_Bare_Field_Name_As_An_Empty_Value()
    {
        // A line without a colon is a field name with an empty value, so a
        // bare "data" line dispatches an event with empty data. It was
        // dropped, and with it the whole event.
        var evt = Assert.Single(await ReadAllEventsAsync("/events/bare"));

        Assert.Equal("", evt.GetProperty("Data").GetString());
    }

    [Fact]
    public async Task SubscribeAsync_Resets_The_Event_Type_At_A_Blank_Line_Without_Data()
    {
        // A blank line ends the block whether or not it carried data; the
        // event type set in a data-less block must not label the next event.
        var evt = Assert.Single(await ReadAllEventsAsync("/events/stale-type"));

        Assert.Equal("fresh", evt.GetProperty("Data").GetString());
        Assert.Equal(JsonValueKind.Null, evt.GetProperty("Event").ValueKind);
    }

    private static async Task WriteHtml(HttpContext ctx)
    {
        ctx.Response.ContentType = "text/html";
        await ctx.Response.WriteAsync("<html><body>not an SSE feed</body></html>", ctx.RequestAborted);
    }

    [Fact]
    public async Task SubscribeAsync_NonEventStream_YieldsErrorEnvelope()
    {
        var protocol = new BowireSseProtocol();

        var items = new List<string>();
        await foreach (var item in protocol.SubscribeAsync(
            _baseUrl + "/notstream",
            headers: null,
            TestContext.Current.CancellationToken))
        {
            items.Add(item);
            break;
        }

        // #712 - read back through the stream contract's error form rather
        // than a bare `error` key. The bare key was indistinguishable from
        // a payload that happens to have one, so a consumer could not tell
        // "this stream ended" from "the server said something".
        var json = Assert.Single(items);
        var error = BowireStreamErrorEnvelope.TryRead(json);
        Assert.NotNull(error);
        Assert.Equal(BowireStreamErrorKinds.Protocol, error!.Kind);
        Assert.Contains("not an event-stream", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubscribeAsync_Parses_Full_Event_Fields()
    {
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.SubscribeAsync(
            _baseUrl + "/events/simple",
            headers: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break; // server closes after one event
        }

        var json = Assert.Single(events);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("42", doc.RootElement.GetProperty("Id").GetString());
        Assert.Equal("tick", doc.RootElement.GetProperty("Event").GetString());
        Assert.Equal("hello world", doc.RootElement.GetProperty("Data").GetString());
        Assert.Equal(1500, doc.RootElement.GetProperty("Retry").GetInt32());
    }

    [Fact]
    public async Task SubscribeAsync_Joins_MultiLine_Data_With_Newline()
    {
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.SubscribeAsync(
            _baseUrl + "/events/multi",
            headers: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        var json = Assert.Single(events);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("line1\nline2", doc.RootElement.GetProperty("Data").GetString());
    }

    [Fact]
    public async Task SubscribeAsync_Skips_Comments_And_Tolerates_Bad_Retry()
    {
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.SubscribeAsync(
            _baseUrl + "/events/comments",
            headers: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        var json = Assert.Single(events);
        using var doc = JsonDocument.Parse(json);
        // Comment line ":heartbeat" produced no event; the only emission is
        // the data: payload event.
        Assert.Equal("payload", doc.RootElement.GetProperty("Data").GetString());
        // Retry was unparseable → null kept.
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("Retry").ValueKind);
    }

    [Fact]
    public async Task SubscribeAsync_Forwards_Custom_Headers_To_Server()
    {
        // The server doesn't echo the header back, but we can confirm the
        // happy path doesn't break when extra headers are passed in.
        var protocol = new BowireSseProtocol();
        var headers = new Dictionary<string, string>
        {
            ["X-Trace-Id"] = "test-123",
            ["Authorization"] = "Bearer abc",
        };

        var events = new List<string>();
        await foreach (var evt in protocol.SubscribeAsync(
            _baseUrl + "/events/simple",
            headers: headers,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        Assert.Single(events);
    }

    [Fact]
    public async Task SubscribeAsync_Never_Sends_Bowire_Markers_As_Headers()
    {
        // The workbench puts plugin configuration into the same metadata bag
        // as headers — the mTLS marker carries a private key. SSE copied the
        // whole bag onto the request, so the target received it as a header.
        var protocol = new BowireSseProtocol();
        var headers = new Dictionary<string, string>
        {
            ["X-Trace-Id"] = "test-123",
            ["__bowireMtls__"] = "{\"privateKey\":\"secret\"}",
            ["__bowireCookieEnv__"] = "env-1",
            ["__bowireAwsSigV4__"] = "{}",
        };

        string? received = null;
        await foreach (var evt in protocol.SubscribeAsync(
            _baseUrl + "/events/headers",
            headers: headers,
            TestContext.Current.CancellationToken))
        {
            received = JsonDocument.Parse(evt).RootElement.GetProperty("Data").GetString();
            break;
        }

        Assert.NotNull(received);
        Assert.Contains("X-Trace-Id", received, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("__bowire", received, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task InvokeStreamAsync_With_Method_FullName_Resolves_Path()
    {
        // BowireSseProtocol.InvokeStreamAsync builds the URL by stripping the
        // "SSE" prefix from the method full-name and appending it to serverUrl.
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.InvokeStreamAsync(
            _baseUrl,
            service: "SSE Endpoints",
            method: "SSE/events/simple",
            jsonMessages: [],
            showInternalServices: false,
            metadata: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        Assert.Single(events);
    }

    // A catalogue names one endpoint as the server URL; discovery there finds
    // its siblings too, with paths from the host's root. Calling a sibling
    // goes to its own path, not to the endpoint's path with the sibling's
    // appended (/events/simple/events/multi answered 404).
    [Fact]
    public async Task InvokeStreamAsync_ASiblingOfTheEndpointNamedAsServerUrl_StreamsFromItsOwnPath()
    {
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.InvokeStreamAsync(
            _baseUrl + "/events/simple",
            service: "SSE Endpoints",
            method: "SSE/events/multi",
            jsonMessages: [],
            showInternalServices: false,
            metadata: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        using var doc = JsonDocument.Parse(Assert.Single(events));
        Assert.Equal("line1\nline2", doc.RootElement.GetProperty("Data").GetString());
    }

    [Fact]
    public async Task InvokeStreamAsync_Body_Override_Replaces_Url()
    {
        // When jsonMessages[0] contains {"url": "/different/path"} the
        // ResolveUrl helper is supposed to swap the path but reuse the
        // server URL. Use that to redirect to /events/multi.
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.InvokeStreamAsync(
            _baseUrl,
            service: "SSE Endpoints",
            method: "SSE/events/simple",
            jsonMessages: ["{\"url\":\"/events/multi\"}"],
            showInternalServices: false,
            metadata: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        var json = Assert.Single(events);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("line1\nline2", doc.RootElement.GetProperty("Data").GetString());
    }

    [Fact]
    public async Task InvokeStreamAsync_Body_Override_Absolute_Url_Used_As_Is()
    {
        var protocol = new BowireSseProtocol();
        var absoluteUrl = _baseUrl + "/events/simple";

        var events = new List<string>();
        await foreach (var evt in protocol.InvokeStreamAsync(
            "http://wrong-host:1/will-be-ignored",
            service: "SSE Endpoints",
            method: "SSE/events/x",
            jsonMessages: ["{\"url\":\"" + absoluteUrl + "\"}"],
            showInternalServices: false,
            metadata: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        Assert.Single(events);
    }

    [Fact]
    public async Task InvokeStreamAsync_Malformed_Json_Body_Falls_Back_To_Default()
    {
        // ResolveUrl swallows malformed JSON and falls through to the
        // default path. Verify the fallback succeeds against /events/simple.
        var protocol = new BowireSseProtocol();

        var events = new List<string>();
        await foreach (var evt in protocol.InvokeStreamAsync(
            _baseUrl,
            service: "SSE Endpoints",
            method: "SSE/events/simple",
            jsonMessages: ["{not valid json"],
            showInternalServices: false,
            metadata: null,
            TestContext.Current.CancellationToken))
        {
            events.Add(evt);
            break;
        }

        Assert.Single(events);
    }
}
