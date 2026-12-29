// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using SocketIOClient;

namespace Kuestenlogik.Bowire.Protocol.SocketIo;

/// <summary>
/// Bowire protocol plugin for Socket.IO 4.x servers via SocketIOClient.
/// </summary>
public sealed class BowireSocketIoProtocol : IBowireProtocol, IBowireStreamSubscriber, IBowireManualEntry, IBowireLearnedMethods, Kuestenlogik.Bowire.Net.IBowireProxySupport
{
    /// <inheritdoc />
    public BowireManualEntryForm DescribeManualEntry() => SocketIoManualEntry.Form;

    /// <inheritdoc />
    public Kuestenlogik.Bowire.Net.BowireProxySupport ProxySupport => Kuestenlogik.Bowire.Net.BowireProxySupport.Partial;

    /// <inheritdoc />
    public string? ProxyNote => "Follows the proxy in the standalone tool through the process default; embedded in another app, the Socket.IO client connects directly, and the CA bundle does not apply.";

    /// <inheritdoc />
    public string? ProxyNoteKey => "plugin.socketio.proxyNote";

    /// <inheritdoc />
    public string Name => "Socket.IO";
    /// <inheritdoc />
    public string Description => "Engine.IO-based bidirectional event emitter — Node.js ecosystem.";

    // #691 - the catalogue key beside the text; the text stays
    // as the fallback for a host whose catalogue lacks the entry.
    /// <inheritdoc />
    public string DescriptionKey => "plugin.socketio.description";
    /// <inheritdoc />
    public string Id => "socketio";

    /// <summary>
    /// Optional metadata header key that selects the Socket.IO namespace
    /// the client should connect to. Set to a path-prefixed value like
    /// <c>/harbor</c>. When absent, the plugin connects to the root
    /// namespace (<c>/</c>). Equivalent to passing
    /// <c>http://host:port/harbor</c> as the server URL — both forms
    /// work; the metadata header lets the user keep a clean base URL
    /// across multiple methods.
    /// </summary>
    public const string NamespaceMetadataKey = "X-Bowire-SocketIo-Namespace";

    // Official Socket.IO logo (simpleicons).
    /// <inheritdoc />
    public string IconSvg => """<svg viewBox="0 0 24 24" fill="currentColor" width="16" height="16" aria-hidden="true"><path d="M11.9362.0137a12.1694 12.1694 0 00-2.9748.378C4.2816 1.5547.5678 5.7944.0918 10.6012c-.59 4.5488 1.7079 9.2856 5.6437 11.6345 3.8608 2.4179 9.0926 2.3199 12.8734-.223 3.3969-2.206 5.5118-6.2277 5.3858-10.2845-.058-4.0159-2.31-7.9167-5.7588-9.9796C16.354.5876 14.1431.0047 11.9362.0137zm-.063 1.696c4.9448-.007 9.7886 3.8137 10.2815 8.9245.945 5.6597-3.7528 11.4125-9.4875 11.5795-5.4538.544-10.7245-4.0798-10.8795-9.5566-.407-4.4338 2.5159-8.8346 6.6977-10.2995a9.1126 9.1126 0 013.3878-.647zm5.0908 3.2248c-2.6869 2.0849-5.2598 4.3078-7.8886 6.4567 1.2029.017 2.4118.016 3.6208.01 1.41-2.165 2.8589-4.3008 4.2678-6.4667zm-5.6647 7.6536c-1.41 2.166-2.86 4.3088-4.2699 6.4737 2.693-2.0799 5.2548-4.3198 7.9017-6.4557a255.4132 255.4132 0 00-3.6318-.018z"/></svg>""";

    /// <inheritdoc />
    public IReadOnlyList<BowirePluginSetting> Settings =>
    [
        new(SocketIoConfiguredEvents.EmitSetting, "Events the client sends",
            "Event names the server handles, separated by commas, e.g. join-dock, radio. Each gets an emit method.",
            "string", "")
        {
            LabelKey = "plugin.socketio.emitEvents.label",
            DescriptionKey = "plugin.socketio.emitEvents.desc",
        },
        new(SocketIoConfiguredEvents.ListenSetting, "Events the server sends",
            "Event names the server emits, separated by commas, e.g. port-call-changed. Each gets a listen method.",
            "string", "")
        {
            LabelKey = "plugin.socketio.listenEvents.label",
            DescriptionKey = "plugin.socketio.listenEvents.desc",
        },
    ];

    /// <summary>Resolved in <see cref="Initialize"/>; null where the host registered none (the CLI).</summary>
    private IBowirePluginSettings? _settings;

    /// <summary>Host configuration for the localhost-certificate opt-in; null in standalone use.</summary>
    private Microsoft.Extensions.Configuration.IConfiguration? _configuration;

    /// <summary>The one service a Socket.IO server is listed as.</summary>
    internal const string ServiceName = "Socket.IO";

    /// <summary>#1148: what a listen or an emit has shown on each URL.</summary>
    internal SocketIoEventCatalog Catalog { get; } = new();

    /// <inheritdoc />
    public void Initialize(IServiceProvider? serviceProvider)
    {
        _settings = serviceProvider?.GetService(typeof(IBowirePluginSettings)) as IBowirePluginSettings;
        _configuration = serviceProvider?.GetService(typeof(Microsoft.Extensions.Configuration.IConfiguration))
            as Microsoft.Extensions.Configuration.IConfiguration;
        // #1151 - learned events are kept with the workspace.
        Catalog.State = serviceProvider?.GetService(typeof(IBowirePluginState)) as IBowirePluginState;
    }

    /// <summary>
    /// #1148: discovery connects, which says whether a Socket.IO server is
    /// there, and lists the events it knows of: configured ones and those
    /// learned from earlier calls on the URL. It no longer listens for a
    /// fixed while; Socket.IO has no reflection, so what a short sniff
    /// catches is chance.
    /// </summary>
    public async Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)) return [];
        // Discovery doesn't take metadata, so the namespace comes from the
        // URL's path (http://host:3000/harbor); calls also take the
        // X-Bowire-SocketIo-Namespace header.
        var url = serverUrl.TrimEnd('/');
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return [];

        try
        {
            using var client = SocketIoClientFactory.Create(url, new SocketIOOptions
            {
                ConnectionTimeout = TimeSpan.FromSeconds(5),
                Reconnection = false
            }, _configuration, metadata: null);
            await client.ConnectAsync(ct);
            var connected = client.Connected;
            await client.DisconnectAsync(CancellationToken.None);
            if (!connected) return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // No Socket.IO server there: nothing to discover.
            return [];
        }

        var configured = SocketIoConfiguredEvents.Read(
            _settings?.GetValue(Id, SocketIoConfiguredEvents.EmitSetting),
            _settings?.GetValue(Id, SocketIoConfiguredEvents.ListenSetting));

        return [new BowireServiceInfo(ServiceName, "socketio", SocketIoMethods.Build(configured, Catalog.Known(url)))
        {
            Source = "socketio", OriginUrl = serverUrl,
            Description = $"Socket.IO server at {url}"
        }];
    }

    /// <summary>
    /// #1151: forget an event learned on <paramref name="serverUrl"/>, in the
    /// workspace in scope. A configured event, and the generic <c>emit</c> and
    /// <c>listen</c>, are not learned and stay.
    /// </summary>
    public Task<bool> ForgetLearnedMethodAsync(
        string serverUrl, string service, string method, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverUrl)
            || !string.Equals(service, ServiceName, StringComparison.Ordinal)
            || SocketIoMethods.EventOf(method) is not { } learned)
        {
            return Task.FromResult(false);
        }
        return Task.FromResult(Catalog.Forget(serverUrl.TrimEnd('/'), learned.Name, learned.Direction));
    }

    /// <summary>
    /// Emit one event: the generic <c>emit</c> names it in the message's
    /// <c>event</c> field, <c>emit:&lt;event&gt;</c> by its name. With
    /// <c>ack</c> set, the call waits for the server's acknowledgement and
    /// returns it; otherwise it returns once the event is sent.
    /// </summary>
    public async Task<InvokeResult> InvokeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        var url = ResolveUrl(serverUrl, metadata);
        var request = SocketIoEmitRequest.Parse(jsonMessages.FirstOrDefault() ?? "{}", SocketIoMethods.EmitEventOf(method));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        using var client = SocketIoClientFactory.Create(url, new SocketIOOptions
        { Reconnection = false, ConnectionTimeout = TimeSpan.FromSeconds(10) }, _configuration, metadata);

        await client.ConnectAsync(ct);
        try
        {
            string response;
            if (request.Ack)
            {
                var acked = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
                await client.EmitAsync(request.Event, request.Arguments, message =>
                {
                    acked.TrySetResult(ExtractAck(message.RawText));
                    return Task.CompletedTask;
                }, ct);
                var ack = await acked.Task.WaitAsync(ct);
                response = JsonSerializer.Serialize(new { @event = request.Event, status = "acknowledged", ack });
            }
            else
            {
                await client.EmitAsync(request.Event, request.Arguments, ct);
                response = JsonSerializer.Serialize(new { @event = request.Event, status = "emitted" });
            }
            Catalog.Learn(url, request.Event, SocketIoDirection.Emit);

            sw.Stop();
            return new InvokeResult(response, sw.ElapsedMilliseconds, "OK",
                new Dictionary<string, string> { ["event"] = request.Event });
        }
        finally { await client.DisconnectAsync(CancellationToken.None); }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<string> InvokeStreamAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await using var subscription = await SubscribeAsync(serverUrl, service, method, jsonMessages, metadata, ct);
        await foreach (var frame in subscription.ReadFramesAsync(ct))
            yield return frame;
    }

    /// <summary>
    /// Listen as a subscription: it returns once the client is connected,
    /// so an event the server sends afterwards is in the frames. Every event
    /// seen is learned for the URL (#1148).
    /// </summary>
    public async Task<IBowireStreamSubscription> SubscribeAsync(
        string serverUrl, string service, string method,
        List<string> jsonMessages, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
    {
        var url = ResolveUrl(serverUrl, metadata);
        // method == "listen" is the generic catch-all; a per-event method
        // is named after its event.
        var specificEvent = ExtractEventFilter(jsonMessages) ?? (method != "listen" ? method : null);
        return await SocketIoSubscription.StartAsync(url, specificEvent, Catalog, _configuration, metadata, ct);
    }

    /// <summary>
    /// Resolve the effective Socket.IO connection URL by honouring the
    /// optional namespace header. <c>http://host:port</c> becomes
    /// <c>http://host:port/harbor</c> when metadata carries
    /// <c>X-Bowire-SocketIo-Namespace = /harbor</c>. If the URL already has
    /// a non-trivial path component (the user typed
    /// <c>http://host:port/harbor</c> directly), the path wins — metadata
    /// only fills in the gap.
    /// </summary>
    private static string ResolveUrl(string serverUrl, Dictionary<string, string>? metadata)
    {
        var trimmed = serverUrl.TrimEnd('/');
        if (metadata is null || !metadata.TryGetValue(NamespaceMetadataKey, out var ns)) return trimmed;
        if (string.IsNullOrWhiteSpace(ns)) return trimmed;

        // If the user already supplied a non-root path on the URL, leave it
        // alone — explicit URL beats the catch-all metadata fallback.
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            && !string.IsNullOrEmpty(parsed.AbsolutePath)
            && parsed.AbsolutePath != "/")
        {
            return trimmed;
        }

        var nsPath = ns.StartsWith('/') ? ns : "/" + ns;
        return trimmed + nsPath;
    }

    /// <summary>
    /// Extract the user-visible payload from a SocketIOClient response.
    /// SocketIOClient 4.x exposes the full frame as RawText (the JSON
    /// array <c>["eventName", arg1, ...]</c>); ToString() returns the
    /// type name <c>SocketIOClient.EventContext</c> which is useless to
    /// users. Strip the event-name leading element and unwrap a single
    /// remaining argument so the streaming-pane shows the raw payload.
    /// </summary>
    internal static JsonElement? ExtractPayload(SocketIOClient.IEventContext? ctx)
    {
        if (ctx is null) return null;
        var raw = ctx.RawText;
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return doc.RootElement.Clone();
            var args = doc.RootElement.EnumerateArray().Skip(1).ToList();
            return args.Count switch
            {
                0 => null,
                1 => args[0].Clone(),
                _ => JsonSerializer.SerializeToElement(args.Select(a => a.Clone()).ToArray())
            };
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(raw);
        }
    }

    /// <summary>
    /// Pull the optional event-name filter from <see cref="InvokeStreamAsync"/>'s
    /// first message. When set, the streaming pane forwards only matching
    /// events; <c>null</c> (no filter, no event field, empty value, or
    /// malformed JSON) means "every event reaches the pane".
    /// </summary>
    private static string? ExtractEventFilter(List<string> jsonMessages)
    {
        if (jsonMessages.Count == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(jsonMessages[0]);
            // Same shape guard as ParseEmitPayload (#854).
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("event", out var evProp)
                || evProp.ValueKind != JsonValueKind.String) return null;
            var value = evProp.GetString();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<IBowireChannel?> OpenChannelAsync(
        string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default)
        => Task.FromResult<IBowireChannel?>(null);

    /// <summary>The ack's arguments: none is null, one is itself, more are an array.</summary>
    internal static JsonElement? ExtractAck(string? rawText)
    {
        if (string.IsNullOrEmpty(rawText)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawText);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return doc.RootElement.Clone();
            var args = doc.RootElement.EnumerateArray().Select(a => a.Clone()).ToList();
            return args.Count switch
            {
                0 => null,
                1 => args[0],
                _ => JsonSerializer.SerializeToElement(args),
            };
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(rawText);
        }
    }
}
