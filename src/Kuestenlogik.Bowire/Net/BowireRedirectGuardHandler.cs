// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;

namespace Kuestenlogik.Bowire.Net;

/// <summary>
/// Keeps a redirect from leading past the host's target policy.
/// </summary>
/// <remarks>
/// <para>
/// A locked host (<see cref="BowireOptions.LockServerUrl"/> /
/// <see cref="BowireOptions.AllowedServerUrls"/>) checks the URL a caller
/// names. It did not check where that URL sends the client next: the shared
/// plugin handlers follow redirects themselves, so an allowed target that
/// answered <c>302 Location: http://169.254.169.254/…</c> was followed to an
/// address the policy would have refused had it been asked.
/// </para>
/// <para>
/// With no policy in force this handler is a pass-through to
/// <paramref name="following"/>, the handler that follows redirects exactly as
/// before. With one in force the request goes to <paramref name="direct"/>,
/// which follows nothing, and every hop is checked here before it is taken.
/// The rules for a hop are the platform's own: 301/302 turn a POST into a GET,
/// 303 turns anything but HEAD into a GET, 307/308 repeat the request as it
/// was, <c>Authorization</c> is not carried over, and https never falls back
/// to http.
/// </para>
/// </remarks>
internal sealed class BowireRedirectGuardHandler(HttpMessageHandler following, HttpMessageHandler direct)
    : DelegatingHandler(following)
{
    // The platform's default for HttpClientHandler.MaxAutomaticRedirections.
    internal const int MaxRedirects = 50;

    private readonly HttpMessageInvoker _direct = new(direct, disposeHandler: true);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var policy = BowireTargetPolicyScope.Current;
        if (policy is null || !policy.IsEnforced)
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        // The first URL was checked by whoever named it; checking again costs
        // nothing and covers a caller that built the URL after its check.
        if (request.RequestUri is not { IsAbsoluteUri: true } first || !policy.Allows(first.AbsoluteUri))
            throw new BowireTargetRefusedException(request.RequestUri?.ToString());

        for (var hop = 0; ; hop++)
        {
            var response = await _direct.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (hop >= MaxRedirects || NextHop(request, response) is not { } next) return response;

            if (!policy.Allows(next.AbsoluteUri))
            {
                response.Dispose();
                throw new BowireTargetRefusedException(
                    "Target not allowed on this server: the redirect from " + request.RequestUri
                    + " to " + next.GetLeftPart(UriPartial.Path)
                    + " leaves the allowed targets. " + policy.Remedy(next.AbsoluteUri),
                    new HttpRequestException("Redirect refused."));
            }

            Rewrite(request, response.StatusCode, next);
            response.Dispose();
        }
    }

    /// <summary>Where <paramref name="response"/> redirects to, or null when it does not.</summary>
    internal static Uri? NextHop(HttpRequestMessage request, HttpResponseMessage response)
    {
        var redirects = response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
            or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
            or HttpStatusCode.MultipleChoices;
        if (!redirects || response.Headers.Location is not { } location || request.RequestUri is not { } from)
            return null;

        var next = location.IsAbsoluteUri ? location : new Uri(from, location);
        if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps) return null;
        // Never from https down to http, as the platform's own handler refuses.
        if (from.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp) return null;

        // A fragment is the client's; it carries over when the new URL has none.
        if (string.IsNullOrEmpty(next.Fragment) && !string.IsNullOrEmpty(from.Fragment))
            next = new UriBuilder(next) { Fragment = from.Fragment }.Uri;
        return next;
    }

    /// <summary>Turn <paramref name="request"/> into the request for the next hop.</summary>
    internal static void Rewrite(HttpRequestMessage request, HttpStatusCode status, Uri next)
    {
        var toGet = status switch
        {
            HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.MultipleChoices
                => request.Method == HttpMethod.Post,
            HttpStatusCode.SeeOther => request.Method != HttpMethod.Get && request.Method != HttpMethod.Head,
            _ => false,
        };
        if (toGet)
        {
            request.Method = HttpMethod.Get;
            request.Content = null;
            request.Headers.TransferEncodingChunked = false;
        }

        request.Headers.Authorization = null;
        request.RequestUri = next;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _direct.Dispose();
        base.Dispose(disposing);
    }
}
