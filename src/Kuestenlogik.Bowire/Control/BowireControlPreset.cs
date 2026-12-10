// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>A named set of control bindings, for example "drone".</summary>
/// <param name="Id">Stable identifier within the plugin.</param>
/// <param name="DisplayName">What the panel shows.</param>
/// <param name="Bindings">The inputs and what each one sends.</param>
/// <param name="Elements">The controls on the panel, which the bindings' inputs name.</param>
public sealed record BowireControlPreset(
    string Id,
    string DisplayName,
    IReadOnlyList<BowireControlBinding> Bindings,
    IReadOnlyList<BowireControlElement> Elements);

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
    bool Springs = false);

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
    public static IReadOnlyList<string> All { get; } = [StickSpring, StickHold, Lever, Stepper, Toggle, Button];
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
    string? TargetKeyPath);
