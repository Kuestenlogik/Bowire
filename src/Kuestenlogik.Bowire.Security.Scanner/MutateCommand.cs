// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Security;

namespace Kuestenlogik.Bowire.Security.Scanner;

/// <summary>
/// Implementation of <c>bowire scan mutate</c> (#175) — exercise the
/// schema-aware mutation engine (<see cref="SchemaMutator"/>) for a single
/// field type and print the targeted invalid inputs it produces. Seeded +
/// budgeted, so the same flags always print the same set — the reproducible
/// building block the scan/fuzz replay layer walks a whole schema with.
/// </summary>
internal static class MutateCommand
{
    /// <summary>Prints the schema-aware mutations for one field type.</summary>
    /// <param name="options">The parsed command-line flags.</param>
    /// <param name="ct">Not observed; the command does no I/O beyond writing its output.</param>
    /// <param name="output">Where the mutations are written; <see cref="Console.Out"/> when <c>null</c>.</param>
    /// <param name="error">Where the usage line is written; <see cref="Console.Error"/> when <c>null</c>.</param>
    /// <returns>The process exit code: <c>0</c> on success, <c>2</c> when <see cref="MutateOptions.Type"/> is missing or unknown.</returns>
    public static async Task<int> RunAsync(MutateOptions options, CancellationToken ct, TextWriter? output = null, TextWriter? error = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _ = ct;
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;

        var kind = SchemaMutator.ParseKind(options.Type);
        if (kind is null)
        {
            await stderr.WriteLineAsync("  Usage: bowire scan mutate --type <integer|number|string|boolean|enum|array|object> [--enum a,b,c] [--required] [--format email] [--seed N] [--budget M]").ConfigureAwait(false);
            return 2;
        }

        var enumValues = string.IsNullOrWhiteSpace(options.Enum)
            ? null
            : options.Enum.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var spec = new FuzzFieldSpec(kind.Value, options.Required, enumValues, options.Format);
        var mutations = SchemaMutator.Mutate(spec, options.Seed, options.Budget);

        await stdout.WriteLineAsync().ConfigureAwait(false);
        var pieces = $"type={options.Type}, seed={options.Seed}";
        if (options.Required) pieces += ", required";
        if (enumValues is { Length: > 0 }) pieces += $", enum=[{string.Join(",", enumValues)}]";
        if (!string.IsNullOrEmpty(options.Format)) pieces += $", format={options.Format}";
        await stdout.WriteLineAsync($"  Schema-aware mutations — {pieces} ({mutations.Count} of budget {(options.Budget > 0 ? options.Budget.ToString(System.Globalization.CultureInfo.InvariantCulture) : "∞")}):").ConfigureAwait(false);

        foreach (var m in mutations)
            await stdout.WriteLineAsync($"    [{m.Label}]  {m.ValueJson}\n          → {m.Expectation}").ConfigureAwait(false);

        return 0;
    }
}

/// <summary>Options for <c>bowire scan mutate</c>.</summary>
internal sealed class MutateOptions
{
    /// <summary>Field type to mutate: <c>integer</c>, <c>number</c>, <c>string</c>, <c>boolean</c>, <c>enum</c>, <c>array</c> or <c>object</c>. Required.</summary>
    public string? Type { get; init; }
    /// <summary>Comma-separated allowed values for an enum field; <c>null</c> or blank for none.</summary>
    public string? Enum { get; init; }
    /// <summary>Whether the field is required, which adds a missing-field mutation.</summary>
    public bool Required { get; init; }
    /// <summary>Optional format hint (e.g. <c>email</c>, <c>uuid</c>, <c>date</c>) that adds a format-violation mutation.</summary>
    public string? Format { get; init; }
    /// <summary>Seed for the deterministic shuffle; the same seed and budget print the same mutations.</summary>
    public int Seed { get; init; }
    /// <summary>The most mutations to print; zero or negative prints all of them.</summary>
    public int Budget { get; init; }
}
