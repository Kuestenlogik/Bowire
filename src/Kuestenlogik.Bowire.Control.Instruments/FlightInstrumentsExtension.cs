// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.Control.Instruments;

/// <summary>
/// #1194: the flight instruments as element kinds of the control panel (#1193).
/// The bundle draws them; this descriptor declares them, so the host takes
/// cockpits that use them while the package is loaded.
/// </summary>
/// <remarks>
/// Values arrive in SI units (degrees, metres, metres per second); a feed's
/// unit picks what the instrument shows: <c>ft</c> for an altimeter,
/// <c>km/h</c> or <c>kn</c> for a speed, <c>ft/min</c> for a vertical speed.
/// </remarks>
[BowireExtension]
public sealed class FlightInstrumentsExtension : IBowireUiExtension
{
    /// <summary>Sky and ground behind a fixed aircraft symbol: roll and pitch, in degrees.</summary>
    public const string Attitude = "kuestenlogik.attitude";

    /// <summary>Two needles and a window: the altitude, in metres.</summary>
    public const string Altimeter = "kuestenlogik.altimeter";

    /// <summary>A compass card under a lubber line: the heading or course, in degrees from north.</summary>
    public const string Heading = "kuestenlogik.heading";

    /// <summary>A needle over a scale: the speed, in metres per second.</summary>
    public const string Speed = "kuestenlogik.speed";

    /// <summary>A needle resting at nine o'clock: the climb rate, in metres per second.</summary>
    public const string VerticalSpeed = "kuestenlogik.vertical-speed";

    /// <inheritdoc />
    public string Id => "kuestenlogik.flight-instruments";

    /// <inheritdoc />
    public string BowireApiRange => "1.x";

    /// <inheritdoc />
    public IReadOnlyList<string> Kinds { get; } = [];

    /// <inheritdoc />
    public ExtensionCapabilities Capabilities => ExtensionCapabilities.None;

    /// <inheritdoc />
    public string BundleResourceName => "wwwroot/js/flight-instruments.js";

    /// <inheritdoc />
    public string? StylesResourceName => "wwwroot/css/flight-instruments.css";

    /// <inheritdoc />
    public IReadOnlyList<BowireControlElementKind> ControlElements { get; } =
    [
        new(Attitude, "Attitude indicator", ["roll", "pitch"]),
        new(Altimeter, "Altimeter", ["altitude"]),
        new(Heading, "Heading indicator", ["heading"]),
        new(Speed, "Speed indicator", ["speed"]),
        new(VerticalSpeed, "Vertical speed indicator", ["climb"]),
    ];
}
