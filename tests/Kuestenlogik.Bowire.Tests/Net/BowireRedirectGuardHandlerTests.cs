// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Kuestenlogik.Bowire.Net;

namespace Kuestenlogik.Bowire.Tests.Net;

/// <summary>
/// A locked host checks the URL a caller names. These pin that it also checks
/// where that URL redirects: the plugin handlers used to follow a 302 from an
/// allowed target to any address at all.
/// </summary>
public sealed class BowireRedirectGuardHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Answers from a script of (status, location) per URL and records what it was asked.</summary>
    private sealed class ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, bool HasBody, bool HasAuth)> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Seen.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Content is not null, request.Headers.Authorization is not null));
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Redirect(HttpStatusCode status, string location)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }

    private static BowireTargetPolicy Locked(params string[] allowed)
    {
        var options = new BowireOptions { Mode = BowireMode.Standalone, LockServerUrl = true };
        foreach (var url in allowed) options.ServerUrls.Add(url);
        return BowireTargetPolicy.For(options);
    }

    /// <summary>
    /// The guard over two scripted pipelines. Owns all three, so a test
    /// disposes one thing.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private static HttpResponseMessage Unused(HttpRequestMessage _)
            => throw new InvalidOperationException("this pipeline must not be used");

        private readonly BowireRedirectGuardHandler _guard;
        private readonly HttpMessageInvoker _http;

        public Rig(Func<HttpRequestMessage, HttpResponseMessage>? following = null,
            Func<HttpRequestMessage, HttpResponseMessage>? direct = null)
        {
            Following = new ScriptedHandler(following ?? Unused);
            Direct = new ScriptedHandler(direct ?? Unused);
            _guard = new BowireRedirectGuardHandler(Following, Direct);
            _http = new HttpMessageInvoker(_guard, disposeHandler: false);
        }

        public ScriptedHandler Following { get; }
        public ScriptedHandler Direct { get; }

        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _http.SendAsync(request, Ct);

        public void Dispose()
        {
            _http.Dispose();
            _guard.Dispose();
        }
    }

    [Fact]
    public async Task Without_A_Policy_The_Following_Pipeline_Is_Used_Unchanged()
    {
        using var rig = new Rig(following: _ => new HttpResponseMessage(HttpStatusCode.OK));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://anything.example/x");

        using var response = await rig.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(rig.Following.Seen);
    }

    [Fact]
    public async Task An_Unenforced_Policy_Is_The_Same_As_None()
    {
        using var rig = new Rig(following: _ => new HttpResponseMessage(HttpStatusCode.OK));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://anything.example/x");

        using (BowireTargetPolicyScope.Enter(BowireTargetPolicy.Unrestricted))
        {
            using var response = await rig.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Single(rig.Following.Seen);
    }

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://internal.example/admin")]
    [InlineData("//169.254.169.254/x")]
    public async Task A_Redirect_Out_Of_The_Allowed_Targets_Is_Refused_And_Not_Followed(string location)
    {
        using var rig = new Rig(direct: _ => Redirect(HttpStatusCode.Found, location));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://api.example/start");

        using (BowireTargetPolicyScope.Enter(Locked("http://api.example")))
        {
            var ex = await Assert.ThrowsAsync<BowireTargetRefusedException>(() => rig.SendAsync(request));
            Assert.Contains("redirect", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("--allowed-server-url", ex.Message, StringComparison.Ordinal);
        }

        // One request: the allowed one. The refused hop never left.
        var only = Assert.Single(rig.Direct.Seen);
        Assert.Equal("http://api.example/start", only.Url);
    }

    [Fact]
    public async Task A_Redirect_Within_The_Allowed_Targets_Is_Followed()
    {
        using var rig = new Rig(direct: r => r.RequestUri!.AbsolutePath == "/old"
            ? Redirect(HttpStatusCode.MovedPermanently, "/new?x=1")
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://api.example/old");

        using (BowireTargetPolicyScope.Enter(Locked("http://api.example")))
        {
            using var response = await rig.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(["http://api.example/old", "http://api.example/new?x=1"], rig.Direct.Seen.Select(s => s.Url));
    }

    [Fact]
    public async Task The_First_Url_Is_Checked_Too()
    {
        using var rig = new Rig(direct: _ => new HttpResponseMessage(HttpStatusCode.OK));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://elsewhere.example/");

        using (BowireTargetPolicyScope.Enter(Locked("http://api.example")))
        {
            await Assert.ThrowsAsync<BowireTargetRefusedException>(() => rig.SendAsync(request));
        }
        Assert.Empty(rig.Direct.Seen);
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, "POST", "GET", false)]
    [InlineData(HttpStatusCode.Found, "POST", "GET", false)]
    [InlineData(HttpStatusCode.SeeOther, "PUT", "GET", false)]
    [InlineData(HttpStatusCode.TemporaryRedirect, "POST", "POST", true)]
    [InlineData(HttpStatusCode.PermanentRedirect, "PUT", "PUT", true)]
    [InlineData(HttpStatusCode.Found, "PUT", "PUT", true)]
    public async Task A_Followed_Hop_Keeps_Or_Drops_Method_And_Body_As_The_Platform_Does(
        HttpStatusCode status, string method, string expectedMethod, bool expectBody)
    {
        using var rig = new Rig(direct: r => r.RequestUri!.AbsolutePath == "/a"
            ? Redirect(status, "/b")
            : new HttpResponseMessage(HttpStatusCode.OK));
        using var request = new HttpRequestMessage(new HttpMethod(method), "http://api.example/a")
        {
            Content = new StringContent("{}"),
        };
        request.Headers.Authorization = new("Bearer", "t");

        using (BowireTargetPolicyScope.Enter(Locked("http://api.example")))
        {
            using var response = await rig.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(2, rig.Direct.Seen.Count);
        Assert.True(rig.Direct.Seen[0].HasAuth);
        Assert.Equal(expectedMethod, rig.Direct.Seen[1].Method.Method);
        Assert.Equal(expectBody, rig.Direct.Seen[1].HasBody);
        // Authorization is never carried across a redirect.
        Assert.False(rig.Direct.Seen[1].HasAuth);
    }

    [Fact]
    public async Task Https_Is_Not_Followed_Down_To_Http()
    {
        using var rig = new Rig(direct: _ => Redirect(HttpStatusCode.Found, "http://api.example/plain"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example/secure");

        using (BowireTargetPolicyScope.Enter(Locked("https://api.example", "http://api.example")))
        {
            using var response = await rig.SendAsync(request);
            // The 302 itself is the answer, as with the platform's handler.
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        }
        Assert.Single(rig.Direct.Seen);
    }

    [Fact]
    public async Task A_Redirect_Loop_Ends_With_The_Last_Redirect()
    {
        using var rig = new Rig(direct: _ => Redirect(HttpStatusCode.Found, "/again"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://api.example/again");

        using (BowireTargetPolicyScope.Enter(Locked("http://api.example")))
        {
            using var response = await rig.SendAsync(request);
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        }
        Assert.Equal(BowireRedirectGuardHandler.MaxRedirects + 1, rig.Direct.Seen.Count);
    }

    [Fact]
    public async Task The_Scope_Restores_What_Was_There_Before()
    {
        Assert.Null(BowireTargetPolicyScope.Current);
        var outer = Locked("http://a.example");
        using (BowireTargetPolicyScope.Enter(outer))
        {
            using (BowireTargetPolicyScope.Enter(BowireTargetPolicy.Unrestricted))
                Assert.Same(BowireTargetPolicy.Unrestricted, BowireTargetPolicyScope.Current);
            Assert.Same(outer, BowireTargetPolicyScope.Current);
            await Task.Yield();
            Assert.Same(outer, BowireTargetPolicyScope.Current);
        }
        Assert.Null(BowireTargetPolicyScope.Current);
    }
}
