// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using Kuestenlogik.Bowire.Protocol.Sse;

namespace Kuestenlogik.Bowire.Protocol.Sse.Tests;

/// <summary>
/// A server that sends one endless line, or one event made of endless data
/// lines, gets an error frame and a closed stream, not unbounded buffering.
/// </summary>
public sealed class SseMessageLimitTests
{
    private sealed class StreamHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var content = new StringContent(body, Encoding.UTF8);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private static async Task<List<string>> Read(string body, int max)
    {
        using var handler = new StreamHandler(body);
        using var http = new HttpClient(handler, disposeHandler: false);
        await using var subscriber = new SseSubscriber(http) { MaxMessageChars = max };
        var frames = new List<string>();
        await foreach (var frame in subscriber.SubscribeAsync("http://sse.test/events", ct: TestContext.Current.CancellationToken))
            frames.Add(frame);
        return frames;
    }

    [Fact]
    public async Task An_Event_Under_The_Limit_Arrives_As_Before()
    {
        var frames = await Read("data: hello\n\n", max: 100);
        Assert.Contains("hello", Assert.Single(frames), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Line_Over_The_Limit_Ends_The_Stream_With_An_Error()
    {
        var frames = await Read("data: ok\n\ndata: " + new string('x', 500) + "\n\ndata: never\n\n", max: 100);

        Assert.Equal(2, frames.Count);
        Assert.Contains("ok", frames[0], StringComparison.Ordinal);
        Assert.Contains("a line exceeds the limit", frames[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Event_Whose_Data_Lines_Add_Up_Over_The_Limit_Ends_The_Stream_With_An_Error()
    {
        var body = string.Concat(Enumerable.Repeat("data: " + new string('y', 40) + "\n", 10)) + "\n";
        var frames = await Read(body, max: 100);

        Assert.Contains("an event exceeds the limit", Assert.Single(frames), StringComparison.Ordinal);
    }
}
