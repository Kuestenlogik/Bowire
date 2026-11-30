// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Text;
using Kuestenlogik.Bowire.App.Cli;

namespace Kuestenlogik.Bowire.Tests.Cli;

/// <summary>
/// #1100 — <c>bowire mock-data</c> is a client of a running mock's control
/// surface: it sends the token, prints the answer, and names a refusal.
/// </summary>
public sealed class MockDataCommandTests
{
    private sealed class Recorder(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Seen { get; private set; }
        public string? SeenBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen = request;
            SeenBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private static async Task<(int Exit, string Out, string Err, Recorder Handler)> Run(
        HttpStatusCode status, string answer, string? token, HttpMethod method, string sub, string? body = null)
    {
        using var handler = new Recorder(status, answer);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = await MockDataCommand.RunAsync(http, "http://localhost:6000/", token, method, sub, body,
            CommandIo.Resolve(stdout, stderr), TestContext.Current.CancellationToken);
        return (exit, stdout.ToString(), stderr.ToString(), handler);
    }

    [Fact]
    public async Task It_Sends_The_Token_To_The_Control_Surface_And_Prints_The_Answer()
    {
        var (exit, output, _, handler) = await Run(HttpStatusCode.OK, """{"routes":[{"path":"/users","bucket":"users","enabled":false}]}""",
            "s3cret", HttpMethod.Post, "routes/enabled", """{"path":"/users","enabled":false}""");

        Assert.Equal(0, exit);
        Assert.Equal("http://localhost:6000/__bowire/mock/routes/enabled", handler.Seen!.RequestUri!.ToString());
        Assert.Equal("s3cret", handler.Seen.Headers.GetValues("X-Bowire-Mock-Token").Single());
        Assert.Equal("""{"path":"/users","enabled":false}""", handler.SeenBody);
        Assert.Contains("\"enabled\": false", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_A_Token_Nothing_Is_Sent()
    {
        var (exit, _, error, handler) = await Run(HttpStatusCode.OK, "{}", null, HttpMethod.Get, "buckets");

        Assert.Equal(2, exit);
        Assert.Null(handler.Seen);
        Assert.Contains("--control-token", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", "control token does not match")]
    [InlineData(HttpStatusCode.NotFound, "", "start it with --control-token")]
    [InlineData(HttpStatusCode.BadRequest, """{"error":"The bucket 'users' holds records; send a JSON array."}""", "send a JSON array")]
    public async Task A_Refusal_Is_Named(HttpStatusCode status, string answer, string reason)
    {
        var (exit, _, error, _) = await Run(status, answer, "s3cret", HttpMethod.Put, "buckets/users", "{}");

        Assert.Equal(1, exit);
        Assert.Contains(reason, error, StringComparison.Ordinal);
    }
}
