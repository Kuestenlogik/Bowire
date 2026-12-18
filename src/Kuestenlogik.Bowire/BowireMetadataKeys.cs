// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// Metadata keys that mean something to a protocol plugin instead of being
/// forwarded to the server.
/// </summary>
/// <remarks>
/// <para>
/// Per-call metadata is normally headers, but a few entries are configuration
/// for the plugin itself and are stripped before anything reaches the wire.
/// They live here because the two ends of that agreement cannot see each
/// other: a plugin is loaded at runtime and referenced by nobody, so the host
/// and the security scanner had no way to name a key except by repeating the
/// literal — which is what
/// <c>BowireDiscoveryEndpoints</c> was already doing with the transport
/// marker.
/// </para>
/// <para>
/// The double underscores are not decoration. They mark a key as belonging to
/// Bowire rather than to the caller, so a header genuinely named
/// <c>descriptors</c> cannot collide with one of these.
/// </para>
/// </remarks>
public static class BowireMetadataKeys
{
    /// <summary>
    /// A compiled gRPC descriptor set, for a server that does not answer
    /// Server Reflection (#653).
    /// </summary>
    /// <remarks>
    /// The value is either a path to a <c>.protoset</c> file or JSON with a
    /// <c>path</c> or <c>base64</c> property. Produced by
    /// <c>protoc --descriptor_set_out=api.protoset --include_imports</c>.
    /// </remarks>
    public const string GrpcDescriptorSet = "__bowireGrpcDescriptors__";

    /// <summary>
    /// gRPC transport selection (<c>web</c> for gRPC-Web).
    /// </summary>
    /// <remarks>
    /// Also accepted as a query parameter on the server URL, because discovery
    /// had no metadata bag when that path was written.
    /// </remarks>
    public const string GrpcTransport = "__bowireGrpcTransport";

    /// <summary>
    /// The plugin the caller explicitly pinned with <c>hint@url</c>, if any.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>DiscoverAsync</c> has no "was I explicitly asked for?" parameter,
    /// and some plugins need one. A plugin that discovers from a bundled
    /// schema rather than from the wire cannot probe: it would answer for
    /// every URL it is offered, so on the hint-less fan-out it invents
    /// services that are not there. The same is true of an ad-hoc
    /// separate-target fallback, which must not fire just because some
    /// unrelated endpoint happens to answer the right content type.
    /// </para>
    /// <para>
    /// The hint itself cannot carry the answer: <see cref="BowireServerUrl.Parse"/>
    /// consumes the <c>hint@</c> prefix before the plugin is reached, so a
    /// plugin gating on that prefix is gating on something it can never see.
    /// The TacticalAPI plugin did exactly that and returned an empty list on
    /// every path, including the one its own sample depends on, while its
    /// unit test passed by calling <c>DiscoverAsync</c> with a prefix
    /// production never delivers.
    /// </para>
    /// <para>
    /// So the core stitches the resolved plugin id onto the URL as this
    /// marker whenever a hint was given. One marker for every plugin, rather
    /// than the per-plugin ones SSE and SignalR each grew: those had to be
    /// kept aligned by hand across two files, and the next plugin to need
    /// the same bit either invents a third or, as here, gets it wrong.
    /// </para>
    /// </remarks>
    public const string PluginHint = "__bowirePluginHint";

    /// <summary>
    /// The method type the caller opens a channel for: <c>ClientStreaming</c>
    /// or <c>Duplex</c> (#1002).
    /// </summary>
    /// <remarks>
    /// <c>OpenChannelAsync</c> has no method-type parameter, and a plugin that
    /// can look the method up — SignalR on its own host — cannot do so for a
    /// remote hub or a call typed in by hand. SignalR then opened every such
    /// channel as duplex, which a client-streaming hub method rejects. The
    /// channel endpoint sets this marker from the <c>methodType</c> of the
    /// open request; a plugin uses it when it knows no better.
    /// </remarks>
    public const string MethodType = "__bowireMethodType__";

    /// <summary>
    /// The instant the call's deadline expires, as an ISO 8601 UTC timestamp
    /// (#1169). Read it with <see cref="ReadDeadline"/>.
    /// </summary>
    /// <remarks>
    /// The invocation pipeline sets it when the caller gave a deadline and
    /// cancels the call's token at the same instant, so every plugin honours
    /// the deadline by honouring its token. A plugin whose transport carries a
    /// deadline of its own (gRPC sets it on the call, which sends
    /// <c>grpc-timeout</c>; its Connect transport sends
    /// <c>Connect-Timeout-Ms</c>) reads it here: <c>InvokeAsync</c> has no deadline
    /// parameter. An instant rather than a duration, so the time a plugin
    /// spends before it dials does not extend the call.
    /// </remarks>
    public const string Deadline = "__bowireDeadline__";

    /// <summary>
    /// The prefix every Bowire-internal metadata key starts with.
    /// </summary>
    public const string InternalPrefix = "__bowire";

    /// <summary>
    /// Whether <paramref name="key"/> is a Bowire-internal marker rather than
    /// a header meant for the server.
    /// </summary>
    /// <remarks>
    /// Markers carry plugin configuration, and some of it is secret: the mTLS
    /// marker holds a private key, the SigV4 marker an AWS secret. Every path
    /// that turns metadata into wire headers skips these, including markers a
    /// given plugin does not itself understand; a plugin that only stripped its
    /// own sent the rest to the target as literal headers.
    /// </remarks>
    public static bool IsInternal(string key) =>
        key.StartsWith(InternalPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The call's deadline from <paramref name="metadata"/> (see
    /// <see cref="Deadline"/>) as a UTC <see cref="DateTime"/>, the form
    /// <c>Grpc.Core.CallOptions</c> takes; null when the call has none.
    /// </summary>
    public static DateTime? ReadDeadline(IReadOnlyDictionary<string, string>? metadata)
        => metadata is not null
            && metadata.TryGetValue(Deadline, out var value)
            && DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var at)
                ? DateTime.SpecifyKind(at, DateTimeKind.Utc)
                : null;

    /// <summary>
    /// <paramref name="metadata"/> without the Bowire-internal markers: what
    /// may go on the wire as headers. Empty for <c>null</c>.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> WireHeaders(
        IEnumerable<KeyValuePair<string, string>>? metadata)
    {
        if (metadata is null) yield break;
        foreach (var kv in metadata)
        {
            if (!IsInternal(kv.Key)) yield return kv;
        }
    }
}
