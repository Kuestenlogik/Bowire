// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Hosting;

/// <summary>
/// #1114 — the arguments every host Bowire builds itself starts with.
/// </summary>
/// <remarks>
/// <para>
/// <c>WebApplication.CreateBuilder</c>, <c>CreateSlimBuilder</c> and
/// <c>Host.CreateApplicationBuilder</c> watch <c>appsettings.json</c> for
/// changes, and the watcher covers the content root — the working directory —
/// with every directory below it. Started from the home directory, as a
/// desktop launcher does, or from a large checkout, the host spent minutes
/// walking the tree before it listened.
/// </para>
/// <para>
/// Bowire reads its own configuration once at start and never reloads it, so
/// the watcher buys nothing; <c>hostBuilder:reloadConfigOnChange=false</c> is
/// the hosting switch that turns it off.
/// </para>
/// </remarks>
public static class BowireHostArgs
{
    /// <summary>The switch that keeps the host from watching its configuration files.</summary>
    public const string NoConfigReload = "--hostBuilder:reloadConfigOnChange=false";

    /// <summary><paramref name="args"/> with <see cref="NoConfigReload"/> added.</summary>
    public static string[] With(params string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return [.. args, NoConfigReload];
    }
}
