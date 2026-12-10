// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Semantics;

/// <summary>
/// Strongly-typed wrapper around the namespaced kind-string that names
/// the semantic meaning of a schema field (<c>"coordinate.latitude"</c>,
/// <c>"image.bytes"</c>, …).
/// </summary>
/// <remarks>
/// <para>
/// The set of valid values is open — extension authors register their own
/// kinds at runtime — so this type does not constrain to a closed enum.
/// What it does provide is type-safety on the wire (no random
/// <see cref="string"/> can be confused for a semantic tag) and a single
/// catalogue of the well-known kinds the framework ships with under
/// <see cref="BuiltInSemanticTags"/>.
/// </para>
/// <para>
/// The special tag <see cref="BuiltInSemanticTags.None"/> (kind-string
/// <c>"none"</c>) is a real value, not a separate suppression flag: the
/// resolver treats it as "the user explicitly said this is NOT
/// something" and lets it override any auto-detector proposal beneath.
/// <see cref="IsNone"/> distinguishes the suppression case from any
/// other tag.
/// </para>
/// </remarks>
/// <param name="Kind">
/// Namespaced kind-string. Conventionally dotted
/// (<c>family.subkind</c>) but the framework only requires a non-empty
/// case-sensitive identifier; the dot is convention, not syntax.
/// </param>
public sealed record SemanticTag(string Kind)
{
    /// <summary>
    /// True when this tag is the explicit-suppression value
    /// <see cref="BuiltInSemanticTags.None"/>.
    /// </summary>
    public bool IsNone => string.Equals(Kind, BuiltInSemanticTags.NoneKind, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override string ToString() => Kind;
}

/// <summary>
/// Catalogue of well-known semantic kinds the framework ships with.
/// Extensions register their own kinds at runtime and don't appear
/// here — this list is the contract between the core and the
/// built-in detectors / viewers documented in the
/// frame-semantics-framework ADR.
/// </summary>
public static class BuiltInSemanticTags
{
    /// <summary>The raw <c>"none"</c> kind-string.</summary>
    public const string NoneKind = "none";

    // ------------------------------------------------------------
    // Suppression
    // ------------------------------------------------------------

    /// <summary>
    /// Explicit suppression — "this field carries NO recognised
    /// semantic." Higher-priority sources win over lower-priority
    /// proposals; a user-supplied <see cref="None"/> overrides a
    /// plugin- or auto-detector-supplied coordinate tag.
    /// </summary>
    public static SemanticTag None { get; } = new(NoneKind);

    // ------------------------------------------------------------
    // Coordinates
    // ------------------------------------------------------------

    /// <summary>WGS84 latitude in decimal degrees, range <c>[-90, 90]</c>.</summary>
    public static SemanticTag CoordinateLatitude { get; } = new("coordinate.latitude");

    /// <summary>WGS84 longitude in decimal degrees, range <c>[-180, 180]</c>.</summary>
    public static SemanticTag CoordinateLongitude { get; } = new("coordinate.longitude");

    /// <summary>Earth-Centred-Earth-Fixed X coordinate (metres).</summary>
    public static SemanticTag CoordinateEcefX { get; } = new("coordinate.ecef.x");

    /// <summary>Earth-Centred-Earth-Fixed Y coordinate (metres).</summary>
    public static SemanticTag CoordinateEcefY { get; } = new("coordinate.ecef.y");

    /// <summary>Earth-Centred-Earth-Fixed Z coordinate (metres).</summary>
    public static SemanticTag CoordinateEcefZ { get; } = new("coordinate.ecef.z");

    // ------------------------------------------------------------
    // Image
    // ------------------------------------------------------------

    /// <summary>Raw image bytes (PNG, JPEG, …).</summary>
    public static SemanticTag ImageBytes { get; } = new("image.bytes");

    /// <summary>Mime-type companion for <see cref="ImageBytes"/>.</summary>
    public static SemanticTag ImageMimeType { get; } = new("image.mime-type");

    // ------------------------------------------------------------
    // Audio
    // ------------------------------------------------------------

    /// <summary>Raw audio bytes (WAV, Opus, …).</summary>
    public static SemanticTag AudioBytes { get; } = new("audio.bytes");

    /// <summary>Sample-rate companion for <see cref="AudioBytes"/>.</summary>
    public static SemanticTag AudioSampleRate { get; } = new("audio.sample-rate");

    // ------------------------------------------------------------
    // Time series / tabular
    // ------------------------------------------------------------

    /// <summary>Timestamp field on a time-series record.</summary>
    public static SemanticTag TimeseriesTimestamp { get; } = new("timeseries.timestamp");

    /// <summary>Value field on a time-series record.</summary>
    public static SemanticTag TimeseriesValue { get; } = new("timeseries.value");

    /// <summary>Array-of-records grid payload.</summary>
    public static SemanticTag TableRowArray { get; } = new("table.row-array");

    // ------------------------------------------------------------
    // Conversations (#1048): who sent a frame to whom, and which
    // frames belong together. A viewer draws them as a sequence.
    // ------------------------------------------------------------

    /// <summary>The party that sent the message the frame carries: an actor path, a client id, a topic.</summary>
    public static SemanticTag MessageSender { get; } = new("message.sender");

    /// <summary>The party the message is for.</summary>
    public static SemanticTag MessageRecipient { get; } = new("message.recipient");

    /// <summary>
    /// A value shared by the frames of one exchange: a request and its
    /// reply carry the same one.
    /// </summary>
    public static SemanticTag MessageCorrelation { get; } = new("message.correlation");

    /// <summary>
    /// The frame's part in its exchange: <c>request</c> (or <c>ask</c>) or
    /// <c>reply</c> (or <c>response</c>).
    /// Without it, the first frame of a correlation is the request and
    /// the later ones are replies.
    /// </summary>
    public static SemanticTag MessageRole { get; } = new("message.role");

    // ------------------------------------------------------------
    // Tracing (#1052): the W3C trace context a frame carries, so the
    // frame can be followed to everything else in the same trace.
    // ------------------------------------------------------------

    /// <summary>
    /// A W3C <c>traceparent</c> value
    /// (<c>00-&lt;trace id&gt;-&lt;span id&gt;-&lt;flags&gt;</c>). A plugin puts
    /// the one its protocol carries (an MQTT v5 user property, a Kafka
    /// header) in a top-level <c>traceparent</c> field of the frame.
    /// </summary>
    public static SemanticTag TraceParent { get; } = new("trace.parent");

    // ------------------------------------------------------------
    // Topology (#1049): what is connected to what.
    // ------------------------------------------------------------

    /// <summary>
    /// A topology: an object with <c>nodes</c> (each with an <c>id</c>) and
    /// optional <c>edges</c>, the shape
    /// <see cref="Kuestenlogik.Bowire.Topology.BowireTopology"/> writes. A
    /// viewer draws it as a graph.
    /// </summary>
    public static SemanticTag TopologyGraph { get; } = new("topology.graph");

    // ------------------------------------------------------------
    // Control (#1185): fields a control panel can drive.
    // ------------------------------------------------------------

    /// <summary>
    /// A number a control panel input drives, such as a joystick axis value
    /// or a zoom level. The binding gives its range.
    /// </summary>
    public static SemanticTag ControlAxis { get; } = new("control.axis");

    /// <summary>A field a control panel button drives (pressed or released).</summary>
    public static SemanticTag ControlButton { get; } = new("control.button");
}
