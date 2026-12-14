// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using Google.Protobuf;
using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>
/// #1225: the control rpcs as the CLI calls them, through their HTTP forms on a
/// Bowire host: the REST transcoding of each unary rpc, the newline-delimited
/// JSON of Watch, and the Operate WebSocket. The same rpc, rights, audit and
/// errors as a gRPC call; the HTTP form needs no HTTP/2 on the host.
/// </summary>
/// <param name="http">Sends the calls; the client does not own it.</param>
/// <param name="baseUri">Where the host maps Bowire, ending with '/': <c>http://localhost:5080/</c>.</param>
internal sealed class ControlClient(HttpClient http, Uri baseUri) : IControlCalls
{
    private static readonly JsonParser s_parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    public Uri BaseUri => baseUri;

    public Task<ListPresetsResponse> ListPresetsAsync(string? pageToken, CancellationToken ct)
        => SendAsync<ListPresetsResponse>(HttpMethod.Get, "api/v1/control/presets" + Query(("pageToken", pageToken)), null, ct);

    public Task<Cockpit> GetCockpitAsync(string name, string? workspaceId, CancellationToken ct)
        => SendAsync<Cockpit>(HttpMethod.Get, "api/v1/control/cockpits/" + Uri.EscapeDataString(name) + Query(("workspaceId", workspaceId)), null, ct);

    public Task<ControlDefault> GetDefaultAsync(string? workspaceId, CancellationToken ct)
        => SendAsync<ControlDefault>(HttpMethod.Get, "api/v1/control/default" + Query(("workspaceId", workspaceId)), null, ct);

    public Task<CheckCockpitResponse> CheckAsync(CheckCockpitRequest request, CancellationToken ct)
        => SendAsync<CheckCockpitResponse>(HttpMethod.Post, "api/v1/control:check", request, ct);

    public Task<ControlSession> OpenSessionAsync(OpenSessionRequest request, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Post, "api/v1/control/sessions", request, ct);

    public Task<ControlSession> GetSessionAsync(string id, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Get, Session(id), null, ct);

    public Task<TakeSessionResponse> TakeSessionAsync(string id, bool takeOver, CancellationToken ct)
        => SendAsync<TakeSessionResponse>(HttpMethod.Post, Session(id) + ":take", new TakeSessionRequest { TakeOver = takeOver }, ct);

    public Task<SetSessionResponse> SetSessionAsync(string id, string bindingId, double value, int holdMs, CancellationToken ct)
        => SendAsync<SetSessionResponse>(HttpMethod.Post, Session(id) + ":set",
            new SetSessionRequest { BindingId = bindingId, Value = value, HoldMs = holdMs }, ct);

    public Task<ControlSession> ReleaseSessionAsync(string id, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Post, Session(id) + ":release", new ReleaseSessionRequest(), ct);

    public Task<ControlSession> FlySessionAsync(string id, FlySessionRequest request, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Post, Session(id) + ":fly", request, ct);

    public Task<ControlSession> PauseSessionAsync(string id, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Post, Session(id) + ":pause", new PauseSessionRequest(), ct);

    public Task<ControlSession> ResumeSessionAsync(string id, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Post, Session(id) + ":resume", new ResumeSessionRequest(), ct);

    public Task<ControlSession> AbortSessionAsync(string id, string? element, CancellationToken ct)
        => SendAsync<ControlSession>(HttpMethod.Post, Session(id) + ":abort", new AbortSessionRequest { Element = element ?? "" }, ct);

    public Task<CloseSessionResponse> CloseSessionAsync(string id, CancellationToken ct)
        => SendAsync<CloseSessionResponse>(HttpMethod.Delete, Session(id), null, ct);

    /// <summary>Watch's events, one JSON object a line, until the host ends the stream or <paramref name="ct"/> stops it.</summary>
    /// <exception cref="ControlCliException">The host refuses the watch.</exception>
    public async IAsyncEnumerable<WatchEvent> WatchAsync(WatchRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        using var message = Request(HttpMethod.Post, "api/v1/control:watch", request);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (line.Length > 0) yield return s_parser.Parse<WatchEvent>(line);
        }
    }

    /// <summary>Opens the Operate stream: the WebSocket form of the bidirectional rpc.</summary>
    public async Task<OperateStream> OperateAsync(CancellationToken ct)
    {
        var socket = new ClientWebSocket();
        try
        {
            var uri = new UriBuilder(new Uri(baseUri, "api/v1/control/operate"))
            {
                Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            }.Uri;
            await socket.ConnectAsync(uri, http, ct).ConfigureAwait(false);
            return new OperateStream(socket);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException)
        {
            socket.Dispose();
            throw new ControlCliException($"Cannot open the operation on {baseUri}: {ex.Message}");
        }
    }

    private static string Session(string id) => "api/v1/control/sessions/" + Uri.EscapeDataString(id);

    private static string Query(params (string Name, string? Value)[] parameters)
    {
        var set = parameters.Where(p => !string.IsNullOrEmpty(p.Value)).Select(p => p.Name + "=" + Uri.EscapeDataString(p.Value!)).ToList();
        return set.Count == 0 ? "" : "?" + string.Join("&", set);
    }

    private HttpRequestMessage Request(HttpMethod method, string path, IMessage? body)
    {
        var message = new HttpRequestMessage(method, new Uri(baseUri, path));
        if (body is not null)
        {
            message.Content = new StringContent(JsonFormatter.Default.Format(body), Encoding.UTF8);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }
        return message;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, IMessage? body, CancellationToken ct) where T : IMessage<T>, new()
    {
        using var message = Request(method, path, body);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new ControlCliException($"Cannot reach {baseUri}: {ex.Message}");
        }
        using (response)
        {
            await EnsureSuccessAsync(response, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return text.Length == 0 ? new T() : s_parser.Parse<T>(text);
        }
    }

    /// <summary>A refused call, with the host's message: the status the rpc failed with, as its HTTP form returns it.</summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        // The google.rpc.Status's message; its details (Any) are not needed to say why.
        string? reason = null;
        try
        {
            using var status = System.Text.Json.JsonDocument.Parse(text);
            if (status.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && status.RootElement.TryGetProperty("message", out var message)
                && message.ValueKind == System.Text.Json.JsonValueKind.String)
                reason = message.GetString();
        }
        catch (System.Text.Json.JsonException)
        {
            // Not a status: the host answered with something else, shown as it came.
        }
        throw new ControlCliException(string.IsNullOrEmpty(reason)
            ? $"The host answered {(int)response.StatusCode} {response.ReasonPhrase}{(text.Length > 0 ? ": " + text : "")}"
            : reason);
    }
}

/// <summary>A control command that cannot go on: the reason, and the exit code it ends with.</summary>
public sealed class ControlCliException : Exception
{
    /// <summary>A failure without a reason.</summary>
    public ControlCliException()
    {
    }

    /// <summary>A failure, exiting with <c>1</c>.</summary>
    public ControlCliException(string message) : base(message)
    {
    }

    /// <summary>A failure caused by <paramref name="innerException"/>, exiting with <c>1</c>.</summary>
    public ControlCliException(string message, Exception innerException) : base(message, innerException)
    {
    }

    /// <summary>A failure or refusal that exits with <paramref name="exitCode"/>.</summary>
    public ControlCliException(string message, int exitCode) : base(message) => ExitCode = exitCode;

    /// <summary>What the command exits with: <c>1</c> for a failure, <c>2</c> for a refusal.</summary>
    public int ExitCode { get; } = ControlCliExit.Failed;
}

/// <summary>What a control command exits with.</summary>
internal static class ControlCliExit
{
    public const int Ok = 0;
    /// <summary>A call failed: the host is not there, a call is invalid or refused by the server.</summary>
    public const int Failed = 1;
    /// <summary>The command ran and the answer is no: take refused, a check found a problem, a route did not get there.</summary>
    public const int Refused = 2;
}
