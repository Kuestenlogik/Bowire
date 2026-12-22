// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Bowire relies on reflection (plugin scan, plugin DLL loading, hub and
/// body-type reflection, reflection-based JSON). A trimmed or Native AOT
/// host must get a build warning on the entry points it calls rather than
/// a workbench that breaks at run time (#997).
/// </summary>
public sealed class TrimmingAnnotationTests
{
    public static TheoryData<string, string> EntryPoints() => new()
    {
        { nameof(BowireServiceCollectionExtensions), nameof(BowireServiceCollectionExtensions.AddBowire) },
        { nameof(BowireServiceCollectionExtensions), nameof(BowireServiceCollectionExtensions.AddBowirePlugins) },
        { nameof(BowireEndpointRouteBuilderExtensions), nameof(BowireEndpointRouteBuilderExtensions.MapBowire) },
        { nameof(BowireProtocolRegistry), nameof(BowireProtocolRegistry.Discover) },
    };

    [Theory]
    [MemberData(nameof(EntryPoints))]
    public void Every_Overload_Warns_A_Trimmed_And_An_Aot_Host(string typeName, string methodName)
    {
        var type = typeof(BowireProtocolRegistry).Assembly.GetType($"Kuestenlogik.Bowire.{typeName}", throwOnError: true)!;
        var overloads = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == methodName)
            .ToList();

        Assert.NotEmpty(overloads);
        foreach (var method in overloads)
        {
            var unreferenced = method.GetCustomAttribute<RequiresUnreferencedCodeAttribute>();
            var dynamicCode = method.GetCustomAttribute<RequiresDynamicCodeAttribute>();
            Assert.True(unreferenced is not null, $"{method} has no RequiresUnreferencedCode");
            Assert.True(dynamicCode is not null, $"{method} has no RequiresDynamicCode");
            Assert.Contains("trimm", unreferenced!.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("AOT", dynamicCode!.Message, StringComparison.Ordinal);
        }
    }
}
