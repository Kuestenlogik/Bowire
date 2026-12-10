// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>A named set of control bindings, for example "drone".</summary>
/// <param name="Id">Stable identifier within the plugin.</param>
/// <param name="DisplayName">What the panel shows.</param>
/// <param name="Bindings">The inputs and what each one sends.</param>
public sealed record BowireControlPreset(string Id, string DisplayName, IReadOnlyList<BowireControlBinding> Bindings);

/// <summary>
/// One input bound to one method call. The input's value, scaled onto
/// <see cref="Min"/>..<see cref="Max"/>, is written at <see cref="ValuePath"/>
/// into <see cref="Template"/>, and the result is sent on the method's channel.
/// </summary>
/// <param name="Id">Stable identifier within the binding set.</param>
/// <param name="Input">The panel input: <c>stick.x</c>, <c>stick.y</c>, <c>axis.1</c>..<c>axis.4</c>, <c>slider.1</c>..<c>slider.4</c> or <c>button.1</c>..<c>button.4</c>.</param>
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
