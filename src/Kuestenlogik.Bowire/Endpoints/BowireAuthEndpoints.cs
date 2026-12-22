// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using System.Text.Json;
using Kuestenlogik.Bowire.Auth;
using Kuestenlogik.Bowire.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Endpoints;

/// <summary>
/// Maps the auth-helper proxy endpoints. Browsers can't talk to most
/// OAuth token endpoints directly because the IdPs don't return CORS
/// headers — Bowire proxies the request server-side and the JS layer
/// caches the resulting access_token in memory until it nears expiry.
/// Covers the three OAuth 2.0 grants the UI knows about
/// (client_credentials, authorization_code, refresh_token), a generic
/// custom-token proxy for "Bearer with auto-refresh", and the static
/// HTML callback page IdPs redirect to after consent.
/// </summary>
internal static class BowireAuthEndpoints
{
    public static IEndpointRouteBuilder MapBowireAuthEndpoints(
        this IEndpointRouteBuilder endpoints, BowireOptions options, string basePath)
    {
        // ---- OAuth 2.0 client_credentials proxy ----
        // Browsers can't call most OAuth token endpoints directly because they
        // don't allow CORS. Bowire proxies the request server-side. The
        // browser keeps an in-memory cache so it only hits this endpoint when
        // the cached token is missing or near expiry.
        endpoints.MapPost($"{basePath}/api/auth/oauth-token", async (HttpContext ctx) =>
        {
            OauthTokenRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<OauthTokenRequest>(
                    ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body isn't valid JSON",
                    status: 400,
                    detail: ex.Message,
                    instance: ctx.Request.Path);
            }

            if (body is null || string.IsNullOrEmpty(body.TokenUrl))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing tokenUrl",
                    status: 400,
                    instance: ctx.Request.Path);
            if (string.IsNullOrEmpty(body.ClientId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing clientId",
                    status: 400,
                    instance: ctx.Request.Path);
            var authPolicy = BowireTargetPolicy.ForAuth(options, ctx.Request);
            if (authPolicy.Refuse(ctx, body.TokenUrl) is { } refused)
                return refused;

            try
            {
                var form = new List<KeyValuePair<string, string>>
                {
                    new("grant_type", "client_credentials"),
                    new("client_id", body.ClientId),
                    new("client_secret", body.ClientSecret ?? "")
                };
                if (!string.IsNullOrEmpty(body.Scope)) form.Add(new("scope", body.Scope));
                if (!string.IsNullOrEmpty(body.Audience)) form.Add(new("audience", body.Audience));

                if (!Uri.TryCreate(body.TokenUrl, UriKind.Absolute, out var tokenUri))
                    return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:invalid-token-url",
                    title: "tokenUrl is not a valid absolute URL",
                    status: 400,
                    instance: ctx.Request.Path);

                var http = ctx.RequestServices
                    .GetRequiredService<IHttpClientFactory>()
                    .CreateClient(BowireEndpointHelpers.OAuthClientName(authPolicy));
                using var content = new FormUrlEncodedContent(form);
                using var resp = await http.PostAsync(tokenUri, content, ctx.RequestAborted);
                var responseBody = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);

                if (!resp.IsSuccessStatusCode)
                {
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:auth:token-endpoint-error",
                        title: $"Identity provider returned HTTP {(int)resp.StatusCode}",
                        status: 502,
                        detail: responseBody,
                        instance: ctx.Request.Path,
                        extensions: new Dictionary<string, object?> { ["upstreamStatus"] = (int)resp.StatusCode });
                }

                // Pass the token endpoint's JSON body straight through
                return Results.Content(responseBody, "application/json");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or IOException)
            {
                // Token-endpoint upstream surface: network failure
                // (HttpRequestException / IOException), HttpClient timeout
                // (TaskCanceledException), client disconnect
                // (OperationCanceledException), or DI/HttpClient misuse
                // (InvalidOperationException).
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "OAuth client_credentials proxy failed for {TokenUrl}", body.TokenUrl);
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:upstream-error",
                    title: "Identity provider call failed",
                    status: 502,
                    detail: ex.Message + (ex.InnerException is { } inner ? "\n\nInner: " + inner.Message : string.Empty),
                    instance: ctx.Request.Path,
                    extensions: new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
            }
        }).ExcludeFromDescription();

        // OAuth 2.0 authorization_code: exchange the code returned to the
        // browser callback for an access_token + refresh_token pair. Acts
        // as a CORS-bypass proxy so the JS doesn't need to call the
        // identity provider's token endpoint directly (most providers
        // don't enable CORS on /token).
        endpoints.MapPost($"{basePath}/api/auth/oauth-code-exchange", async (HttpContext ctx) =>
        {
            OauthCodeExchangeRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<OauthCodeExchangeRequest>(
                    ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body isn't valid JSON",
                    status: 400,
                    detail: ex.Message,
                    instance: ctx.Request.Path);
            }

            if (body is null || string.IsNullOrEmpty(body.TokenUrl) || string.IsNullOrEmpty(body.Code) ||
                string.IsNullOrEmpty(body.ClientId) || string.IsNullOrEmpty(body.RedirectUri))
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing one of: tokenUrl, code, clientId, redirectUri",
                    status: 400,
                    instance: ctx.Request.Path);
            }
            if (!Uri.TryCreate(body.TokenUrl, UriKind.Absolute, out var tokenUri))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:invalid-token-url",
                    title: "tokenUrl is not a valid absolute URL",
                    status: 400,
                    instance: ctx.Request.Path);
            var authPolicy = BowireTargetPolicy.ForAuth(options, ctx.Request);
            if (authPolicy.Refuse(ctx, body.TokenUrl) is { } refused)
                return refused;

            try
            {
                var form = new List<KeyValuePair<string, string>>
                {
                    new("grant_type", "authorization_code"),
                    new("code", body.Code),
                    new("redirect_uri", body.RedirectUri),
                    new("client_id", body.ClientId)
                };
                if (!string.IsNullOrEmpty(body.CodeVerifier)) form.Add(new("code_verifier", body.CodeVerifier));
                if (!string.IsNullOrEmpty(body.ClientSecret)) form.Add(new("client_secret", body.ClientSecret));

                var http = ctx.RequestServices
                    .GetRequiredService<IHttpClientFactory>()
                    .CreateClient(BowireEndpointHelpers.OAuthClientName(authPolicy));
                using var content = new FormUrlEncodedContent(form);
                using var resp = await http.PostAsync(tokenUri, content, ctx.RequestAborted);
                var responseBody = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);

                if (!resp.IsSuccessStatusCode)
                {
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:auth:token-endpoint-error",
                        title: $"Identity provider returned HTTP {(int)resp.StatusCode}",
                        status: 502,
                        detail: responseBody,
                        instance: ctx.Request.Path,
                        extensions: new Dictionary<string, object?> { ["upstreamStatus"] = (int)resp.StatusCode });
                }
                return Results.Content(responseBody, "application/json");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or IOException)
            {
                // Same upstream surface as client_credentials above.
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "OAuth authorization_code proxy failed for {TokenUrl}", body.TokenUrl);
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:upstream-error",
                    title: "Identity provider call failed",
                    status: 502,
                    detail: ex.Message + (ex.InnerException is { } inner ? "\n\nInner: " + inner.Message : string.Empty),
                    instance: ctx.Request.Path,
                    extensions: new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
            }
        }).ExcludeFromDescription();

        // OAuth 2.0 refresh_token: trade an old refresh_token for a fresh
        // access_token (and possibly a rotated refresh_token). Same CORS
        // bypass story as the code exchange above.
        endpoints.MapPost($"{basePath}/api/auth/oauth-refresh", async (HttpContext ctx) =>
        {
            OauthRefreshRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<OauthRefreshRequest>(
                    ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body isn't valid JSON",
                    status: 400,
                    detail: ex.Message,
                    instance: ctx.Request.Path);
            }

            if (body is null || string.IsNullOrEmpty(body.TokenUrl) || string.IsNullOrEmpty(body.RefreshToken) ||
                string.IsNullOrEmpty(body.ClientId))
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing one of: tokenUrl, refreshToken, clientId",
                    status: 400,
                    instance: ctx.Request.Path);
            }
            if (!Uri.TryCreate(body.TokenUrl, UriKind.Absolute, out var tokenUri))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:invalid-token-url",
                    title: "tokenUrl is not a valid absolute URL",
                    status: 400,
                    instance: ctx.Request.Path);
            var authPolicy = BowireTargetPolicy.ForAuth(options, ctx.Request);
            if (authPolicy.Refuse(ctx, body.TokenUrl) is { } refused)
                return refused;

            try
            {
                var form = new List<KeyValuePair<string, string>>
                {
                    new("grant_type", "refresh_token"),
                    new("refresh_token", body.RefreshToken),
                    new("client_id", body.ClientId)
                };
                if (!string.IsNullOrEmpty(body.ClientSecret)) form.Add(new("client_secret", body.ClientSecret));
                if (!string.IsNullOrEmpty(body.Scope)) form.Add(new("scope", body.Scope));

                var http = ctx.RequestServices
                    .GetRequiredService<IHttpClientFactory>()
                    .CreateClient(BowireEndpointHelpers.OAuthClientName(authPolicy));
                using var content = new FormUrlEncodedContent(form);
                using var resp = await http.PostAsync(tokenUri, content, ctx.RequestAborted);
                var responseBody = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);

                if (!resp.IsSuccessStatusCode)
                {
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:auth:token-endpoint-error",
                        title: $"Identity provider returned HTTP {(int)resp.StatusCode}",
                        status: 502,
                        detail: responseBody,
                        instance: ctx.Request.Path,
                        extensions: new Dictionary<string, object?> { ["upstreamStatus"] = (int)resp.StatusCode });
                }
                return Results.Content(responseBody, "application/json");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or IOException)
            {
                // Same upstream surface as client_credentials above.
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "OAuth refresh_token proxy failed for {TokenUrl}", body.TokenUrl);
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:upstream-error",
                    title: "Identity provider call failed",
                    status: 502,
                    detail: ex.Message + (ex.InnerException is { } inner ? "\n\nInner: " + inner.Message : string.Empty),
                    instance: ctx.Request.Path,
                    extensions: new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
            }
        }).ExcludeFromDescription();

        // Custom token endpoint proxy — exchanges a generic { url, method,
        // body, headers } request for the response body so the JS layer can
        // pluck a token out of an arbitrary HTTP endpoint without hitting
        // CORS. Used by the "Bearer with auto-refresh" auth helper.
        endpoints.MapPost($"{basePath}/api/auth/custom-token", async (HttpContext ctx) =>
        {
            CustomTokenRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync<CustomTokenRequest>(
                    ctx.Request.Body, BowireEndpointHelpers.JsonOptions, ctx.RequestAborted);
            }
            catch (JsonException ex)
            {
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Request body isn't valid JSON",
                    status: 400,
                    detail: ex.Message,
                    instance: ctx.Request.Path);
            }

            if (body is null || string.IsNullOrEmpty(body.Url))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing 'url' field",
                    status: 400,
                    instance: ctx.Request.Path);
            if (!Uri.TryCreate(body.Url, UriKind.Absolute, out var tokenUri))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:invalid-url",
                    title: "url is not a valid absolute URL",
                    status: 400,
                    instance: ctx.Request.Path);
            var authPolicy = BowireTargetPolicy.ForAuth(options, ctx.Request);
            if (authPolicy.Refuse(ctx, body.Url) is { } refused)
                return refused;

            try
            {
                var http = ctx.RequestServices
                    .GetRequiredService<IHttpClientFactory>()
                    .CreateClient(BowireEndpointHelpers.OAuthClientName(authPolicy));
                using var request = new HttpRequestMessage(
                    new HttpMethod(string.IsNullOrEmpty(body.Method) ? "POST" : body.Method.ToUpperInvariant()),
                    tokenUri);

                if (body.Headers is not null)
                {
                    foreach (var (k, v) in body.Headers)
                        request.Headers.TryAddWithoutValidation(k, v);
                }

                if (!string.IsNullOrEmpty(body.Body))
                {
                    var contentType = body.ContentType ?? "application/json";
                    request.Content = new StringContent(body.Body, Encoding.UTF8, contentType);
                }

                using var resp = await http.SendAsync(request, ctx.RequestAborted);
                var responseBody = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);

                if (!resp.IsSuccessStatusCode)
                {
                    return BowireEndpointHelpers.Problem(
                        type: "urn:bowire:auth:token-endpoint-error",
                        title: $"Identity provider returned HTTP {(int)resp.StatusCode}",
                        status: 502,
                        detail: responseBody,
                        instance: ctx.Request.Path,
                        extensions: new Dictionary<string, object?> { ["upstreamStatus"] = (int)resp.StatusCode });
                }

                return Results.Content(responseBody, resp.Content.Headers.ContentType?.MediaType ?? "application/json");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or IOException or FormatException)
            {
                // Same upstream surface as client_credentials above, plus
                // FormatException for the caller-supplied custom HTTP method
                // that gets fed into new HttpMethod(...).
                BowireEndpointHelpers.GetLogger(ctx).LogWarning(ex,
                    "Custom token proxy failed for {Url}", body.Url);
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:auth:upstream-error",
                    title: "Identity provider call failed",
                    status: 502,
                    detail: ex.Message + (ex.InnerException is { } inner ? "\n\nInner: " + inner.Message : string.Empty),
                    instance: ctx.Request.Path,
                    extensions: new Dictionary<string, object?> { ["exceptionType"] = ex.GetType().Name });
            }
        }).ExcludeFromDescription();

        // OAuth 2.0 callback page — the IdP redirects the user's browser
        // here after they approve the consent screen. The page reads the
        // ?code=...&state=... from its own URL and postMessages them to
        // its window.opener (the Bowire UI), then closes itself.
        endpoints.MapGet($"{basePath}/oauth-callback", (HttpContext ctx) =>
        {
            // The route group's filter has already stamped the API policy,
            // default-src 'none', on this response - right for JSON, fatal
            // for a page whose whole job is one inline script: the browser
            // refused it, nothing was posted to the opener, and the popup
            // sat on "Authentication complete" while the workbench waited
            // for a code that never arrived. A nonce per response, on a
            // policy that allows that script and nothing else.
            var nonce = BowireResponseHeaders.NewNonce();
            BowireResponseHeaders.ApplyForDocument(ctx.Response, nonce, OauthCallbackPolicyFormat);

            ctx.Response.ContentType = "text/html; charset=utf-8";
            return Results.Content(
                OauthCallbackHtml.Replace(NoncePlaceholder, nonce, StringComparison.Ordinal), "text/html");
        }).ExcludeFromDescription();

        // ---- Cookie jar inspect / clear ----
        // The "Persist cookies between requests" toggle on the env-auth UI
        // calls these to render the current jar contents and to clear the
        // jar when the user wants to log out / start over. The actual
        // store lives in Kuestenlogik.Bowire.Auth.CookieJar (in-memory, per envId).
        // #679 — which challenge-response schemes this host can use. The
        // workbench hides Windows-integrated auth on a host where it cannot
        // work and says why, instead of offering something that will fail.
        endpoints.MapGet($"{basePath}/api/auth/capabilities", () => Results.Json(new
        {
            schemes = BowireHttpAuth.Capabilities.Select(c => new { id = c.Id, available = c.Available, reason = c.Reason }),
        }, BowireEndpointHelpers.JsonOptions)).ExcludeFromDescription();

        endpoints.MapGet($"{basePath}/api/auth/cookie-jar", (HttpContext ctx) =>
        {
            var envId = ctx.Request.Query["env"].ToString();
            if (string.IsNullOrEmpty(envId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing 'env' query parameter",
                    status: 400,
                    instance: ctx.Request.Path);
            var snapshot = CookieJar.Snapshot(envId);
            return Results.Json(new { env = envId, cookies = snapshot }, BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();

        endpoints.MapDelete($"{basePath}/api/auth/cookie-jar", (HttpContext ctx) =>
        {
            var envId = ctx.Request.Query["env"].ToString();
            if (string.IsNullOrEmpty(envId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing 'env' query parameter",
                    status: 400,
                    instance: ctx.Request.Path);
            // #681 — one cookie (domain + name [+ path]), one domain, or all.
            var jar = CookieJar.For(envId);
            var domain = ctx.Request.Query["domain"].ToString();
            var name = ctx.Request.Query["name"].ToString();
            int removed;
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(domain))
            {
                var path = ctx.Request.Query["path"].ToString();
                removed = jar.Remove(domain, string.IsNullOrEmpty(path) ? "/" : path, name) ? 1 : 0;
            }
            else if (!string.IsNullOrEmpty(domain))
            {
                removed = jar.ClearDomain(domain);
            }
            else
            {
                removed = jar.Clear();
            }
            return Results.Json(new { env = envId, cleared = removed > 0, removed, cookies = jar.Snapshot() }, BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();

        // #681 — every persisted jar of the workspace, for the workspace export / import.
        endpoints.MapGet($"{basePath}/api/auth/cookie-jars", () =>
            Results.Content(CookieJar.ExportJson(), "application/json")).ExcludeFromDescription();

        endpoints.MapPut($"{basePath}/api/auth/cookie-jars", async (HttpContext ctx) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ctx.RequestAborted).ConfigureAwait(false);
            try
            {
                var count = CookieJar.ImportJson(string.IsNullOrWhiteSpace(body) ? "{}" : body);
                return Results.Json(new { imported = count }, BowireEndpointHelpers.JsonOptions);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                return Results.Json(new { error = ex.Message }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            }
        }).ExcludeFromDescription();

        // #681 — add a cookie, or replace the one with the same domain, path and name.
        endpoints.MapPut($"{basePath}/api/auth/cookie-jar", async (HttpContext ctx) =>
        {
            var envId = ctx.Request.Query["env"].ToString();
            if (string.IsNullOrEmpty(envId))
                return BowireEndpointHelpers.Problem(
                    type: "urn:bowire:invalid-input",
                    title: "Missing 'env' query parameter",
                    status: 400,
                    instance: ctx.Request.Path);
            CookieSnapshot? cookie;
            try
            {
                cookie = await ctx.Request.ReadFromJsonAsync<CookieSnapshot>(BowireEndpointHelpers.JsonOptions, ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
            {
                return Results.Json(new { error = "Malformed cookie: " + ex.Message }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            }
            if (cookie is null) return Results.Json(new { error = "Request body required." }, BowireEndpointHelpers.JsonOptions, statusCode: 400);

            var jar = CookieJar.For(envId);
            try
            {
                // Replacing an edited cookie: the old key goes first when it changed.
                var originalName = ctx.Request.Query["name"].ToString();
                var originalDomain = ctx.Request.Query["domain"].ToString();
                if (!string.IsNullOrEmpty(originalName) && !string.IsNullOrEmpty(originalDomain))
                {
                    var originalPath = ctx.Request.Query["path"].ToString();
                    jar.Remove(originalDomain, string.IsNullOrEmpty(originalPath) ? "/" : originalPath, originalName);
                }
                jar.Set(cookie);
            }
            catch (Exception ex) when (ex is ArgumentException or System.Net.CookieException)
            {
                return Results.Json(new { error = ex.Message }, BowireEndpointHelpers.JsonOptions, statusCode: 400);
            }
            return Results.Json(new { env = envId, cookies = jar.Snapshot() }, BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();

        // #32: hand the workbench's own bearer/JWT-bearer access token
        // back to the request-pane Auth tab. The token is the one the
        // browser used to call /api/auth/session itself — the bearer
        // authentication scheme stashed it on the authentication ticket
        // (provider sets SaveToken=true on JwtBearerOptions). We don't
        // synthesise tokens, we don't introspect them; we just relay
        // whatever's already been verified, gated by the standard
        // RequireAuthorization on bowireGroup (anonymous callers get
        // 401 / 403 before this handler runs).
        endpoints.MapGet($"{basePath}/api/auth/session", async (HttpContext ctx) =>
        {
            if (ctx.User?.Identity?.IsAuthenticated != true)
            {
                return Results.Json(new { hasToken = false, reason = "anonymous" },
                    BowireEndpointHelpers.JsonOptions);
            }
            // GetTokenAsync resolves to the access_token saved on the
            // ticket. The bearer/JWT scheme's name is the standard one
            // ASP.NET registers under. Null result means SaveToken
            // wasn't enabled by the active provider -- surface the
            // null so the UI can show "your provider doesn't support
            // session-token forwarding" instead of just blanking out.
            var token = await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions
                .GetTokenAsync(ctx, "access_token");
            if (string.IsNullOrEmpty(token))
            {
                return Results.Json(new { hasToken = false, reason = "no-token-on-ticket" },
                    BowireEndpointHelpers.JsonOptions);
            }
            return Results.Json(new { hasToken = true, token, scheme = "Bearer" },
                BowireEndpointHelpers.JsonOptions);
        }).ExcludeFromDescription();

        return endpoints;
    }

    private sealed record OauthTokenRequest(
        string TokenUrl,
        string ClientId,
        string? ClientSecret,
        string? Scope,
        string? Audience);

    private sealed record OauthCodeExchangeRequest(
        string TokenUrl,
        string Code,
        string RedirectUri,
        string ClientId,
        string? ClientSecret,
        string? CodeVerifier);

    private sealed record OauthRefreshRequest(
        string TokenUrl,
        string RefreshToken,
        string ClientId,
        string? ClientSecret,
        string? Scope);

    private sealed record CustomTokenRequest(
        string Url,
        string? Method,
        string? Body,
        string? ContentType,
        Dictionary<string, string>? Headers);

    private const string NoncePlaceholder = "__BOWIRE_NONCE__";

    /// <summary>
    /// The policy for the OAuth callback page: its one nonce-carrying
    /// script and its inline style block, and nothing else - no network,
    /// no images, no framing. <c>{0}</c> is the nonce.
    /// </summary>
    internal const string OauthCallbackPolicyFormat =
        "default-src 'none'; script-src 'nonce-{0}'; style-src 'unsafe-inline'; "
        + "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <summary>
    /// Static HTML page served at <c>/{basePath}/oauth-callback</c>. The IdP
    /// redirects the browser here after the user approves consent; the
    /// page parses the <c>?code=...&amp;state=...</c> from its own URL and
    /// posts them to its <c>window.opener</c> via <c>postMessage</c>, then
    /// closes itself. The auth helper in the main UI listens for that
    /// message and trades the code for tokens via the proxy endpoint above.
    /// </summary>
    private const string OauthCallbackHtml = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="UTF-8">
        <title>Bowire — OAuth callback</title>
        <style>
          body { font-family: system-ui, sans-serif; background: #0f0f17; color: #e8e8f0; padding: 40px; text-align: center; }
          h1 { color: #60a5fa; font-size: 16px; font-weight: 600; }
          p  { color: #94a3b8; font-size: 13px; line-height: 1.5; }
          code { background: #1c1c2e; padding: 2px 6px; border-radius: 3px; font-size: 12px; }
        </style>
        </head>
        <body>
        <h1>Authentication complete</h1>
        <p>Bowire received the authorization response. You can close this window.</p>
        <script nonce="__BOWIRE_NONCE__">
        (function () {
          var params = new URLSearchParams(window.location.search);
          var payload = {
            type: 'bowire-oauth-callback',
            code: params.get('code'),
            state: params.get('state'),
            error: params.get('error'),
            errorDescription: params.get('error_description')
          };
          if (window.opener) {
            try { window.opener.postMessage(payload, window.location.origin); }
            catch (e) { console.error('postMessage failed', e); }
            setTimeout(function () { window.close(); }, 250);
          } else {
            // Built as nodes, never as markup: the payload is the query
            // string of this very URL, so anyone who can hand out a link
            // chooses what it says.
            var note = document.createElement('p');
            note.appendChild(document.createTextNode('No opener window — copy the response manually:'));
            note.appendChild(document.createElement('br'));
            var code = document.createElement('code');
            code.textContent = JSON.stringify(payload);
            note.appendChild(code);
            document.body.appendChild(note);
          }
        })();
        </script>
        </body>
        </html>
        """;
}
