// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.AsyncApi;

/// <summary>
/// #1148: an AsyncAPI document for a Socket.IO server, routed to the
/// Socket.IO plugin. The server's protocol is <c>socketio</c> (plain HTTP)
/// or <c>socketio-secure</c> (HTTPS), its pathname the namespace; each
/// channel is one event, named by its address.
/// </summary>
/// <remarks>
/// <para>
/// A <c>send</c> operation emits the event with the message as its
/// argument; <c>bindings.socketio.ack: true</c> on the operation waits for
/// the server's acknowledgement and returns it. A <c>receive</c> operation
/// listens for the event.
/// </para>
/// <para>
/// AsyncAPI defines no Socket.IO binding, so <c>socketio</c> is a binding id
/// of Bowire's own. The document gives what Socket.IO cannot tell: the
/// events in both directions and the shape of their messages.
/// </para>
/// </remarks>
internal sealed class SocketIoBindingResolver : IAsyncApiBindingResolver
{
    private readonly BowireProtocolRegistry _registry;

    public SocketIoBindingResolver(BowireProtocolRegistry registry, string bindingId = "socketio")
    {
        _registry = registry;
        BindingId = bindingId;
    }

    public string BindingId { get; }

    public async Task<InvokeResult> InvokeAsync(
        AsyncApiChannelContext channel, List<string> jsonMessages,
        Dictionary<string, string>? metadata, CancellationToken ct)
    {
        var plugin = Plugin();
        if (plugin is null)
        {
            return new InvokeResult(null, 0, "Error",
                new Dictionary<string, string> { ["error"] = PluginMissingMessage });
        }

        var ack = channel.BindingFields.TryGetValue("ack", out var a)
                  && string.Equals(a, "true", StringComparison.OrdinalIgnoreCase);
        return await plugin.InvokeAsync(
            serverUrl: HttpUrl(channel.ServerUrl),
            service: "Socket.IO",
            method: "emit:" + channel.ChannelAddress,
            jsonMessages: [EmitMessage(jsonMessages.FirstOrDefault(), ack)],
            showInternalServices: false,
            metadata: metadata,
            ct: ct).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<string> InvokeStreamAsync(
        AsyncApiChannelContext channel, List<string> jsonMessages,
        Dictionary<string, string>? metadata, [EnumeratorCancellation] CancellationToken ct)
    {
        var plugin = Plugin();
        if (plugin is null)
        {
            await foreach (var frame in AsyncApiStreamSupport.PluginMissing(PluginMissingMessage).ConfigureAwait(false))
                yield return frame;
            yield break;
        }

        // The plugin's per-event listen method is named after the event.
        await foreach (var frame in plugin.InvokeStreamAsync(
                           serverUrl: HttpUrl(channel.ServerUrl),
                           service: "Socket.IO",
                           method: channel.ChannelAddress,
                           jsonMessages: [],
                           showInternalServices: false,
                           metadata: metadata,
                           ct: ct).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    private const string PluginMissingMessage =
        "AsyncAPI document declares a Socket.IO server, but no Socket.IO plugin is loaded. " +
        "CLI: ships pre-bundled with the Kuestenlogik.Bowire.Tool. Embedded: add the " +
        "Kuestenlogik.Bowire.Protocol.SocketIo NuGet package to your host.";

    private IBowireProtocol? Plugin() => _registry.Protocols.FirstOrDefault(p =>
        string.Equals(p.Id, "socketio", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The Socket.IO server's HTTP URL: <c>socketio://host/ns</c> is plain
    /// HTTP, <c>socketio-secure://</c> HTTPS; a <c>ws</c>/<c>wss</c> or
    /// <c>http</c>/<c>https</c> URL (an AsyncAPI v2 server may give one)
    /// maps the same way, and a URL without a scheme is plain HTTP.
    /// </summary>
    internal static string HttpUrl(string serverUrl)
    {
        var separator = serverUrl.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0) return "http://" + serverUrl;
        var scheme = serverUrl[..separator];
        var rest = serverUrl[(separator + 3)..];
        var secure = scheme.Equals("socketio-secure", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            || scheme.Equals("wss", StringComparison.OrdinalIgnoreCase);
        return (secure ? "https://" : "http://") + rest;
    }

    /// <summary>The plugin's emit message: the document's message as the event's argument.</summary>
    internal static string EmitMessage(string? message, bool ack)
    {
        var emit = new Dictionary<string, object?>(StringComparer.Ordinal) { ["ack"] = ack };
        if (!string.IsNullOrWhiteSpace(message))
        {
            try
            {
                using var doc = JsonDocument.Parse(message);
                emit["data"] = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                emit["data"] = message;
            }
        }
        return JsonSerializer.Serialize(emit);
    }
}
