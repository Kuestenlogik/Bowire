// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire;

/// <summary>
/// Messages for the trimming and Native AOT annotations on Bowire's
/// entry points. Bowire scans assemblies for protocol plugins, loads
/// plugin DLLs at run time, reflects over SignalR hubs and REST body
/// types, and serialises its API with reflection-based
/// <c>System.Text.Json</c>. A trimmed or AOT-compiled host therefore gets
/// a warning on <c>AddBowire</c> / <c>MapBowire</c> instead of a
/// workbench that breaks silently at run time.
/// </summary>
/// <remarks>See <c>docs/embedding/options.md</c>, "Trimming and Native AOT".</remarks>
internal static class BowireTrimming
{
    internal const string Unreferenced =
        "Bowire discovers protocol plugins by scanning assemblies, loads plugin DLLs at run time and "
        + "serialises its API with reflection-based System.Text.Json; trimming can remove the code it needs. "
        + "Bowire does not support trimmed hosts.";

    internal const string Dynamic =
        "Bowire serialises its API with reflection-based System.Text.Json and creates plugin types at run time, "
        + "which needs dynamic code. Bowire does not support Native AOT hosts.";
}
