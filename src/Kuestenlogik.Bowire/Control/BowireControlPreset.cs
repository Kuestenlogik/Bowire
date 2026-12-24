// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>A named set of control bindings, for example "drone".</summary>
/// <param name="Id">Stable identifier within the plugin.</param>
/// <param name="DisplayName">What the panel shows.</param>
/// <param name="Bindings">The inputs and what each one sends.</param>
/// <param name="Elements">The controls on the panel, which the bindings' inputs name.</param>
/// <param name="Feeds">What the display elements show (#1188); none when null.</param>
/// <param name="Gamepad">Which controller axes and buttons move the elements (#1189); none when null.</param>
public sealed record BowireControlPreset(
    string Id,
    string DisplayName,
    IReadOnlyList<BowireControlBinding> Bindings,
    IReadOnlyList<BowireControlElement> Elements,
    IReadOnlyList<BowireControlFeed>? Feeds = null,
    IReadOnlyList<BowireControlGamepadMapping>? Gamepad = null);

/// <summary>
/// A control on the panel. A binding names it as its input: <c>&lt;id&gt;.x</c> or
/// <c>&lt;id&gt;.y</c> for a stick, <c>&lt;id&gt;</c> for every other kind.
/// </summary>
/// <param name="Id">Letters, digits, <c>_</c> and <c>-</c>; unique on the panel.</param>
/// <param name="Kind">One of <see cref="BowireControlElementKinds.All"/>.</param>
/// <param name="Label">What the panel shows on or beside it.</param>
/// <param name="Orientation"><c>horizontal</c> (the default) or <c>vertical</c>, for a lever or a stepper.</param>
/// <param name="Centered">A lever that runs both ways from the middle (-1..1) instead of one way (0..1).</param>
/// <param name="Springs">A lever that goes back to rest when let go, like a springing stick.</param>
public sealed record BowireControlElement(
    string Id,
    string Kind,
    string Label,
    string? Orientation = null,
    bool Centered = false,
    bool Springs = false)
{
    // #1203 added the three below as init properties, so a plugin built
    // against an older Bowire keeps the constructor it calls.

    /// <summary>The framed group it is drawn in on the deck, by its title; none when empty.</summary>
    public string? Group { get; init; }

    /// <summary>The row of its group it sits in, from 1; 0 puts it after the placed rows, in list order.</summary>
    public int Row { get; init; }

    /// <summary>Its place in that row, from 1; 0 keeps list order.</summary>
    public int Column { get; init; }

    /// <summary>#1206: a route, for an element that holds one (the map): its waypoints in order.</summary>
    public IReadOnlyList<BowireControlWaypoint>? Waypoints { get; init; }

    /// <summary>#1207: how guidance flies its route on stick input; none for an element that is not flown.</summary>
    public BowireControlGuidance? Guidance { get; init; }

    /// <summary>#1208: how the target takes the route as a mission and flies it itself.</summary>
    public BowireControlMission? Mission { get; init; }

    /// <summary>
    /// #1289: what an element of an extension's kind is drawn with (a tape's
    /// scale, a dial's range, a compact variant), by names the extension reads.
    /// Names are letters, digits and <c>_</c>; values are text.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Settings { get; init; }

    /// <summary>#1290: drawn over another element (a video) instead of in the layout.</summary>
    public BowireControlOverlay? Overlay { get; init; }

    /// <summary>#1290: drawn without its background, with a dark outline on lines and text.</summary>
    public bool Transparent { get; init; }

    /// <summary>#1290: how opaque it is drawn, above 0 up to 1; null is 1.</summary>
    public double? Opacity { get; init; }
}

/// <summary>
/// #1290: where an element lies over another one, in fractions of the visible
/// picture, so the placement holds when the panel is resized or the picture's
/// aspect ratio changes.
/// </summary>
/// <param name="Over">The element it lies over: one whose kind hosts overlays (<see cref="BowireControlElementKind.HostsOverlays"/>).</param>
/// <param name="X">Where its anchor point lies across the picture, 0..1.</param>
/// <param name="Y">Where its anchor point lies down the picture, 0..1.</param>
/// <param name="Width">Its width as a fraction of the picture's, above 0 up to 1.</param>
/// <param name="Height">Its height as a fraction of the picture's, above 0 up to 1.</param>
/// <param name="Anchor">Which point of it lies at <paramref name="X"/>, <paramref name="Y"/>: <c>top-left</c> (null) to <c>bottom-right</c>.</param>
/// <param name="Order">Higher is drawn on top among the overlays of one element.</param>
public sealed record BowireControlOverlay(string Over, double X, double Y, double Width, double Height, string? Anchor = null, int Order = 0);

/// <summary>
/// #1208: a route the target flies itself. Every method and shape comes from
/// the preset; Bowire fixes none of them.
/// </summary>
public sealed record BowireControlMission
{
    /// <summary>Stores the route: its template gets the waypoint list at <see cref="WaypointsPath"/>.</summary>
    public BowireControlMissionCall? Store { get; init; }

    /// <summary>Where the waypoint list goes in the store template: a list there.</summary>
    public string WaypointsPath { get; init; } = "";

    /// <summary>One waypoint as a JSON object; its latitude, longitude and altitude are written at their paths.</summary>
    public string WaypointTemplate { get; init; } = "{}";

    /// <summary>Where a waypoint's latitude goes in the waypoint template.</summary>
    public string LatitudePath { get; init; } = "";

    /// <summary>Where a waypoint's longitude goes in the waypoint template.</summary>
    public string LongitudePath { get; init; } = "";

    /// <summary>Where a waypoint's altitude goes; empty to leave the template's.</summary>
    public string? AltitudePath { get; init; }

    /// <summary>Starts the stored mission.</summary>
    public BowireControlMissionCall? Perform { get; init; }

    /// <summary>Stops it.</summary>
    public BowireControlMissionCall? Abort { get; init; }

    /// <summary>How it goes: a streaming call; its value path names the active waypoint (from 0).</summary>
    public BowireControlFeed? Status { get; init; }

    /// <summary>Where a status message says the target's state.</summary>
    public string StatePath { get; init; } = "";

    /// <summary>The target's states that end the mission as done.</summary>
    public IReadOnlyList<string>? DoneStates { get; init; }

    /// <summary>The target's states that end the mission as stopped.</summary>
    public IReadOnlyList<string>? StoppedStates { get; init; }

    /// <summary>
    /// #1210: the device flies the mission on when the ground link goes, a capability its plugin declares.
    /// Then the dead man and a closed operation leave it running; only an abort stops it.
    /// </summary>
    public bool ContinuesWithoutOperator { get; init; }
}

/// <summary>#1208: one call of a mission.</summary>
/// <param name="Service">The service the target offers it on.</param>
/// <param name="Method">The unary method.</param>
/// <param name="Template">The request as a JSON object.</param>
public sealed record BowireControlMissionCall(string Service, string Method, string Template = "{}");

/// <summary>
/// #1207: how guidance flies a route where the target takes only stick input:
/// the stick inputs it moves and how the vehicle answers full deflection.
/// </summary>
public sealed record BowireControlGuidance
{
    /// <summary>The stick input that flies forward; needed.</summary>
    public BowireControlGuidanceAxis? Forward { get; init; }

    /// <summary>The stick input that moves sideways; none leaves it alone.</summary>
    public BowireControlGuidanceAxis? Lateral { get; init; }

    /// <summary>The stick input that turns; needed.</summary>
    public BowireControlGuidanceAxis? Yaw { get; init; }

    /// <summary>The stick input that climbs; none flies at the altitude the vehicle has.</summary>
    public BowireControlGuidanceAxis? Vertical { get; init; }

    /// <summary>Horizontal speed at full deflection, m/s.</summary>
    public double FullSpeedMps { get; init; }

    /// <summary>Turn rate at full deflection, degrees per second.</summary>
    public double FullYawDegPerS { get; init; }

    /// <summary>Climb rate at full deflection, m/s; needed with <see cref="Vertical"/>.</summary>
    public double FullClimbMps { get; init; }

    /// <summary>The fastest guidance flies, m/s.</summary>
    public double SpeedLimitMps { get; init; }

    /// <summary>A waypoint is reached within this many metres.</summary>
    public double ArrivalToleranceM { get; init; }

    /// <summary>Within this many metres of a waypoint guidance slows down towards it.</summary>
    public double SlowdownM { get; init; }

    /// <summary>A heading error of this many degrees turns at full rate; less turns slower.</summary>
    public double YawFullAtDeg { get; init; }
}

/// <summary>#1207: one stick input guidance moves.</summary>
/// <param name="Input"><c>&lt;element&gt;.x</c> or <c>&lt;element&gt;.y</c> of a stick.</param>
/// <param name="Invert">True where the stick's positive direction is backwards, left or down.</param>
public sealed record BowireControlGuidanceAxis(string Input, bool Invert = false);

/// <summary>#1206: one point of a route.</summary>
/// <param name="Latitude">Degrees, -90..90.</param>
/// <param name="Longitude">Degrees, -180..180.</param>
/// <param name="Altitude">Metres, or none to keep the vehicle's.</param>
public sealed record BowireControlWaypoint(double Latitude, double Longitude, double? Altitude = null);

/// <summary>The kinds of <see cref="BowireControlElement"/>.</summary>
public static class BowireControlElementKinds
{
    /// <summary>Two axes, -1..1, that spring back to the middle when let go.</summary>
    public const string StickSpring = "stick_spring";

    /// <summary>Two axes, -1..1, that stay where they are left.</summary>
    public const string StickHold = "stick_hold";

    /// <summary>One axis, 0..1, that stays where it is left.</summary>
    public const string Lever = "lever";

    /// <summary>Whole steps between a binding's min and max, with a minus and a plus.</summary>
    public const string Stepper = "stepper";

    /// <summary>On or off; stays until switched again.</summary>
    public const string Toggle = "toggle";

    /// <summary>On while held.</summary>
    public const string Button = "button";

    /// <summary>Every kind.</summary>
    /// <summary>A number with its unit.</summary>
    public const string Readout = "readout";

    /// <summary>A bar filled between the feed's min and max.</summary>
    public const string Gauge = "gauge";

    /// <summary>A needle turned by the value in degrees, as a heading or a pan angle.</summary>
    public const string Dial = "dial";

    /// <summary>On for a value that is true or above zero.</summary>
    public const string Lamp = "lamp";

    /// <summary>Every kind.</summary>
    public static IReadOnlyList<string> All { get; } = [StickSpring, StickHold, Lever, Stepper, Toggle, Button, Readout, Gauge, Dial, Lamp];

    /// <summary>The kinds that show a value a feed brings (#1188); nothing is bound to them.</summary>
    public static IReadOnlyList<string> Displays { get; } = [Readout, Gauge, Dial, Lamp];
}

/// <summary>
/// One input bound to one method call. The input's value, scaled onto
/// <see cref="Min"/>..<see cref="Max"/>, is written at <see cref="ValuePath"/>
/// into <see cref="Template"/>, and the result is sent on the method's channel.
/// </summary>
/// <param name="Id">Stable identifier within the binding set.</param>
/// <param name="Input">The element it reads: <c>&lt;element&gt;.x</c> or <c>&lt;element&gt;.y</c> for a stick, <c>&lt;element&gt;</c> otherwise.</param>
/// <param name="Service">The service of the bound method.</param>
/// <param name="Method">The bound method.</param>
/// <param name="Template">The request as a JSON object.</param>
/// <param name="ValuePath">Dotted path of the field the value goes into, for example <c>Axis.Value</c>.</param>
/// <param name="Min">The value sent at the input's low end.</param>
/// <param name="Max">The value sent at the input's high end.</param>
/// <param name="Neutral">The value that means "at rest"; sent when the input is let go or the dead man fires.</param>
/// <param name="DeadMan">True for a control that springs back (a stick axis): the server sends <see cref="Neutral"/> when the panel goes quiet. False for an absolute control such as a zoom level, which keeps its value.</param>
/// <param name="TargetKeyPath">Dotted path of the template field that tells targets apart, for example <c>Axis.KeyAxisIndex</c>; null when the method is the target.</param>
public sealed record BowireControlBinding(
    string Id,
    string Input,
    string Service,
    string Method,
    string Template,
    string ValuePath,
    double Min,
    double Max,
    double Neutral,
    bool DeadMan,
    string? TargetKeyPath)
{
    /// <summary>
    /// #1246: texts to send instead of the number, for a target that selects a
    /// channel, a mode or a profile by name. The input's value is then an index
    /// into the list, and the chosen text is written at <see cref="ValuePath"/>;
    /// <see cref="Min"/>, <see cref="Max"/> and <see cref="Neutral"/> are whole
    /// indices within it. None or empty: the number is sent.
    /// </summary>
    public IReadOnlyList<string>? Choices { get; init; }

    /// <summary>
    /// #1338: the id of a feed whose value is a list of texts, the choices as
    /// the target reports them (the channels a camera has). Used when
    /// <see cref="Choices"/> is empty, which wins when both are given: the
    /// input's value is an index into the list the feed last reported, and
    /// <see cref="Min"/>, <see cref="Max"/> and <see cref="Neutral"/> are whole
    /// indices, clamped to that list.
    /// </summary>
    public string? ChoicesFeed { get; init; }

    /// <summary>
    /// The panel turns the input around before it scales it: a stick's up
    /// sends <see cref="Min"/>'s side, a lever's high end <see cref="Min"/>.
    /// For a target whose positive direction is the stick's negative one,
    /// such as a gimbal that tilts down on a positive rate.
    /// </summary>
    public bool Invert { get; init; }

    /// <summary>
    /// The share of a stick's travel around its centre, 0..1, that the panel
    /// reads as rest. 0: none.
    /// </summary>
    public double DeadZone { get; init; }
}

/// <summary>
/// #1188 — what an instrument shows: one value out of the messages a
/// server-streaming method reports. The stream runs through the invocation
/// pipeline like any other call while the control panel is shown, in control or not.
/// </summary>
/// <param name="Id">Unique on the panel.</param>
/// <param name="Element">The display element the value goes to: a readout, gauge, dial or lamp, or an element of a kind a UI extension adds.</param>
/// <param name="Service">The service of the streaming method.</param>
/// <param name="Method">The server-streaming method.</param>
/// <param name="Request">The request it is opened with, as JSON.</param>
/// <param name="ValuePath">Where the value sits in each message: dotted, with <c>[n]</c> for a list entry.</param>
/// <param name="Min">The low end of a gauge.</param>
/// <param name="Max">The high end of a gauge.</param>
/// <param name="Unit">Shown after the value, such as <c>m</c> or <c>°</c>.</param>
/// <param name="Match">Only messages where a field has a value count, as <c>KeyId=Drone_1</c>: a stream may report several targets.</param>
public sealed record BowireControlFeed(
    string Id,
    string Element,
    string Service,
    string Method,
    string Request,
    string ValuePath,
    double Min,
    double Max,
    string? Unit = null,
    string? Match = null)
{
    // #1193 added the three below (#1200 a fourth) as init properties rather than constructor
    // parameters: a plugin built against 2.15 calls the ten-parameter
    // constructor, and a longer one would fail it with MissingMethodException.

    /// <summary>
    /// Which value of the element the feed fills, one its kind names (<c>roll</c>, <c>pitch</c>);
    /// empty for a readout, gauge, dial or lamp, which show one value.
    /// </summary>
    public string? Value { get; init; }

    /// <summary>
    /// What the feed shows of what it reads, one of <see cref="BowireControlFeedDerivations"/>:
    /// empty for the value itself.
    /// </summary>
    public string? Derive { get; init; }

    /// <summary>
    /// For a ground speed or a course: where the longitude sits, in degrees; <see cref="ValuePath"/> then names the latitude.
    /// </summary>
    public string? LongitudePath { get; init; }

    /// <summary>
    /// #1200: where the message says when it was taken, as seconds and nanoseconds or ISO 8601 text.
    /// Derivations run over that time, and a message older than the last one used is skipped.
    /// Empty: the time the host received the message.
    /// </summary>
    public string? TimePath { get; init; }
}

/// <summary>
/// #1193: what a feed can show of what it reads besides the value itself.
/// A rate needs one value; a ground speed or a course a latitude and a longitude.
/// </summary>
public static class BowireControlFeedDerivations
{
    /// <summary>The value's change per second.</summary>
    public const string Rate = "rate";

    /// <summary>The speed over ground from successive positions, in metres per second.</summary>
    public const string GroundSpeed = "ground_speed";

    /// <summary>The course over ground from successive positions, in degrees from north, clockwise.</summary>
    public const string Course = "course";

    /// <summary>Every derivation, in the order the panel offers them.</summary>
    public static IReadOnlyList<string> All { get; } = [Rate, GroundSpeed, Course];

    /// <summary>Whether a derivation reads a position: a latitude and a longitude.</summary>
    public static bool ReadsAPosition(string? derive) => derive is GroundSpeed or Course;
}

/// <summary>
/// #1193: an element kind a UI extension adds to the control panel, such as an
/// attitude indicator. The extension's bundle draws it; its feeds fill the values it names.
/// </summary>
/// <param name="Kind">
/// The kind's name, with a dot so it never meets a built-in one: <c>vendor.attitude</c>.
/// </param>
/// <param name="DisplayName">Shown where the panel offers the kind.</param>
/// <param name="Values">
/// The values it shows, each filled by a feed: <c>roll</c> and <c>pitch</c>. One value for an instrument that shows one.
/// </param>
public sealed record BowireControlElementKind(string Kind, string DisplayName, IReadOnlyList<string> Values)
{
    /// <summary>
    /// #1246: the element takes input as well, as a stepper does: the panel
    /// offers it to bindings, and its bundle sends through the panel's input,
    /// so rights, audit, rate limit and claims are those of every other control.
    /// </summary>
    public bool TakesInput { get; init; }

    /// <summary>
    /// #1290: other elements may lie over it (a video): the panel draws them
    /// on its picture, and a save takes an overlay only on such an element.
    /// </summary>
    public bool HostsOverlays { get; init; }
}

/// <summary>
/// #1189 — one axis or button of a game controller, as the browser's Gamepad API
/// numbers them, moving one input of the panel: a stick's <c>&lt;id&gt;.x</c> or
/// <c>&lt;id&gt;.y</c>, or a lever, stepper, toggle or button by its id. The
/// controller acts like the on-screen element, so dead zone, scaling, rate limit
/// and dead man apply alike.
/// </summary>
/// <param name="Input">The element input it moves.</param>
/// <param name="Source"><see cref="BowireControlGamepadSources.Axis"/> (-1..1) or <see cref="BowireControlGamepadSources.Button"/> (0..1).</param>
/// <param name="Index">The axis or button number, 0..63; the standard layout puts the left stick on axes 0 and 1.</param>
/// <param name="Invert">Turns the value around: a controller's stick reports up as negative.</param>
/// <param name="Step">For a stepper, how far one press moves it (+1 or -1); 0 takes the axis direction.</param>
public sealed record BowireControlGamepadMapping(string Input, string Source, int Index, bool Invert = false, int Step = 0);

/// <summary>The sources a <see cref="BowireControlGamepadMapping"/> reads.</summary>
public static class BowireControlGamepadSources
{
    /// <summary>A stick or pad axis, -1..1.</summary>
    public const string Axis = "axis";

    /// <summary>A button or trigger, 0..1.</summary>
    public const string Button = "button";

    /// <summary>The highest axis or button number a mapping may name.</summary>
    public const int MaxIndex = 63;
}
