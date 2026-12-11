// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Control;
using Kuestenlogik.Bowire.Semantics.Extensions;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1193: a UI extension that adds an element kind to the control panel, the
/// way a plugin brings its own instrument. Its bundle is never fetched here.
/// </summary>
[BowireExtension]
internal sealed class TestInstrumentExtension : IBowireUiExtension
{
    public const string Attitude = "test.attitude";

    public string Id => "test.instruments";

    public string BowireApiRange => "1.x";

    public IReadOnlyList<string> Kinds { get; } = [];

    public ExtensionCapabilities Capabilities => ExtensionCapabilities.None;

    public string BundleResourceName => "wwwroot/js/test-instruments.js";

    public string? StylesResourceName => null;

    public IReadOnlyList<BowireControlElementKind> ControlElements { get; } =
        [new(Attitude, "Attitude", ["roll", "pitch"])];
}
