// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using Microsoft.Extensions.Logging;

namespace Kuestenlogik.Bowire.Secrets;

/// <summary>
/// #682 - the installed secret sources, found by assembly scan over
/// <c>Kuestenlogik.Bowire*</c> as protocol plugins are. A standalone install
/// adds one with <c>bowire plugin install Kuestenlogik.Bowire.Secrets.Vault</c>;
/// an embedding host with a package reference.
/// </summary>
public static partial class BowireSecretSourceRegistry
{
    /// <summary>The installed sources, keyed by <see cref="IBowireSecretSource.Prefix"/>.</summary>
    public static IReadOnlyDictionary<string, IBowireSecretSource> Discover(ILogger? logger = null)
    {
        var sources = new Dictionary<string, IBowireSecretSource>(StringComparer.Ordinal);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name;
            if (string.IsNullOrEmpty(name) || !name.StartsWith("Kuestenlogik.Bowire", StringComparison.Ordinal)) continue;

            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException ex)
            {
                // A plugin whose dependency is missing still offers the types that loaded.
                types = ex.Types.Where(t => t is not null).ToArray()!;
                if (logger is not null) LogTypesFailed(logger, name, ex);
            }

            foreach (var type in types)
            {
                if (type.IsAbstract || type.IsInterface || !typeof(IBowireSecretSource).IsAssignableFrom(type)) continue;
                if (type.GetConstructor(Type.EmptyTypes) is null) continue;
                try
                {
                    if (Activator.CreateInstance(type) is IBowireSecretSource source && !string.IsNullOrWhiteSpace(source.Prefix))
                        sources[source.Prefix] = source;
                }
                catch (TargetInvocationException ex)
                {
                    // One source whose constructor throws must not hide the others.
                    if (logger is not null) LogCreateFailed(logger, type.FullName ?? type.Name, ex.InnerException ?? ex);
                }
            }
        }
        return sources;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Some types of {Assembly} could not be loaded; its secret sources may be missing.")]
    private static partial void LogTypesFailed(ILogger logger, string assembly, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The secret source {Type} could not be created.")]
    private static partial void LogCreateFailed(ILogger logger, string type, Exception exception);
}
