// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// A protocol plugin that ships ready-made control panel layouts (#1185):
/// which on-screen input drives which method, with which request template.
/// The control panel lists every plugin's presets; a user picks one and
/// adjusts it. Implemented next to <c>IBowireProtocol</c>, on the same class.
/// Presets come from the plugin's configuration, not from code.
/// </summary>
public interface IBowireControlPresets
{
    /// <summary>The presets this plugin offers now; empty when it has none configured.</summary>
    IReadOnlyList<BowireControlPreset> GetControlPresets();
}
