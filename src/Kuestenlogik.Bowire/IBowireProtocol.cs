// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire;

/// <summary>
/// Protocol plugin for Bowire. Implement this to add support for a new protocol.
/// Discovered automatically via assembly scanning.
/// </summary>
public interface IBowireProtocol
{
    /// <summary>Protocol name shown in UI tabs.</summary>
    string Name { get; }

    /// <summary>Short identifier (e.g., "grpc", "signalr").</summary>
    string Id { get; }

    /// <summary>SVG icon for the protocol tab.</summary>
    string IconSvg { get; }

    /// <summary>
    /// One-line description shown next to the plugin's display name
    /// in <c>Settings → Plugins</c>. Optional; defaults to empty so
    /// the row falls back to "DisplayName + version" without the
    /// description line. Keep it short (≤ 100 characters) — the row
    /// truncates anything wider than the manage panel.
    /// </summary>
    string Description => "";

    /// <summary>
    /// #691 — optional catalogue key for <see cref="Description"/>. When
    /// the workbench's active locale has an entry for it, that entry is
    /// shown; otherwise <see cref="Description"/> is, exactly as before.
    /// Third-party plugins leave it empty and keep today's behaviour.
    /// </summary>
    string DescriptionKey => "";

    /// <summary>Called after registration to inject the app's service provider (embedded mode).</summary>
    void Initialize(IServiceProvider? serviceProvider) { }

    /// <summary>
    /// Settings schema this plugin contributes to the Settings dialog.
    /// Each entry becomes a toggle/input in the plugin's section.
    /// Default implementation returns empty (no plugin-specific settings).
    /// </summary>
    IReadOnlyList<BowirePluginSetting> Settings => [];

    /// <summary>Discover available services and methods.</summary>
    Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default);

    /// <summary>
    /// Whether <see cref="InvokeAsync"/> needs <see cref="DiscoverAsync(string, bool, CancellationToken)"/>
    /// to have run for the server URL first. A runner that calls without
    /// showing a service tree (<c>bowire test</c>) discovers only for a plugin
    /// that says yes, and once per server URL (#1053).
    /// </summary>
    /// <remarks>
    /// The default is <c>true</c>, so a plugin that primes a cache in
    /// discovery keeps working unchanged. A plugin that discovers on demand
    /// inside its invoke, or needs no discovery to call at all, returns
    /// <c>false</c> and is spared the extra traffic: REST's discovery tries a
    /// URL as an OpenAPI document, so discovering before every call sent a GET
    /// to the call's own URL ahead of it.
    /// </remarks>
    bool InvokeNeedsDiscovery => true;

    /// <summary>
    /// Same, with the per-call metadata <see cref="InvokeAsync"/> already
    /// receives.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Discovery was the one operation with no way to carry configuration, and
    /// it is the operation that decides whether anything else can run at all.
    /// A gRPC server with reflection switched off could be invoked once a
    /// descriptor set was supplied, but could not be enumerated — so a scan
    /// could not find the methods it was meant to test, and mTLS-protected
    /// servers could not be reflected against at all.
    /// </para>
    /// <para>
    /// A default implementation that drops the metadata, so a plugin with no
    /// per-environment configuration to honour stays exactly as it is. Only a
    /// plugin that already reads a marker out of <c>metadata</c> elsewhere has
    /// any reason to override it.
    /// </para>
    /// </remarks>
    Task<List<BowireServiceInfo>> DiscoverAsync(
        string serverUrl, bool showInternalServices,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
        => DiscoverAsync(serverUrl, showInternalServices, ct);

    /// <summary>
    /// The form of <c>method</c> that <see cref="InvokeAsync"/>,
    /// <see cref="InvokeStreamAsync"/> and <see cref="OpenChannelAsync"/>
    /// expect, given what a caller sent (#664).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The contract on the invoke rpc (bowire.invoke.v1) is the method's discovery
    /// <c>name</c>. A caller that sends the <c>fullName</c> instead — the
    /// other field the discovery response carries, and the obvious one to
    /// reach for — is met halfway: the endpoints run the identifier
    /// through this before dispatch, so the plugin only ever sees the
    /// form it reads.
    /// </para>
    /// <para>
    /// The default reduces the common <c>&lt;service&gt;/&lt;name&gt;</c>
    /// shape to the name and passes anything else through untouched. A
    /// plugin whose <c>FullName</c> encodes a route rather than a
    /// service-qualified name (a topic, a subject) overrides this to
    /// accept both its name and its route.
    /// </para>
    /// </remarks>
    string ResolveMethodName(string service, string method)
    {
        if (string.IsNullOrEmpty(method) || string.IsNullOrEmpty(service)) return method;
        var prefix = service + "/";
        return method.Length > prefix.Length && method.StartsWith(prefix, StringComparison.Ordinal)
            ? method[prefix.Length..]
            : method;
    }

    /// <summary>Invoke a unary or client-streaming call.</summary>
    Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default);

    /// <summary>Invoke a server-streaming or duplex call.</summary>
    IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
        List<string> jsonMessages, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default);

    /// <summary>Open an interactive channel (for duplex/client-streaming).</summary>
    Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
        bool showInternalServices, Dictionary<string, string>? metadata = null,
        CancellationToken ct = default);
}

/// <summary>
/// Interactive bidirectional channel for duplex/client-streaming protocols.
/// </summary>
public interface IBowireChannel : IAsyncDisposable
{
    /// <summary>Unique identifier for this channel.</summary>
    string Id { get; }

    /// <summary>Whether the client can stream messages.</summary>
    bool IsClientStreaming { get; }

    /// <summary>Whether the server can stream responses.</summary>
    bool IsServerStreaming { get; }

    /// <summary>Number of messages sent so far.</summary>
    int SentCount { get; }

    /// <summary>Whether the send side has been closed.</summary>
    bool IsClosed { get; }

    /// <summary>Elapsed time since channel was opened.</summary>
    long ElapsedMs { get; }

    /// <summary>
    /// Protocol-negotiated sub-protocol, if any. WebSocket exposes the
    /// value picked by the server's handshake response so the recorder
    /// can capture it and the mock can replay a matching upgrade
    /// negotiation. Channels that don't use sub-protocols (SignalR,
    /// MCP, Socket.IO) return <c>null</c>.
    /// </summary>
    string? NegotiatedSubProtocol => null;

    /// <summary>Send a message to the channel.</summary>
    Task<bool> SendAsync(string jsonMessage, CancellationToken ct = default);

    /// <summary>Close the send side of the channel.</summary>
    Task CloseAsync(CancellationToken ct = default);

    /// <summary>Read responses as they arrive.</summary>
    IAsyncEnumerable<string> ReadResponsesAsync(CancellationToken ct = default);
}
