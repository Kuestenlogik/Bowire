// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

namespace Kuestenlogik.Bowire.Tests.Grpc;

/// <summary>
/// Slice 0 — calls go through bowire.invoke.v1: the transcoded
/// <c>/api/v1/invoke</c> routes and the Channel rpc's WebSocket form at
/// <c>/api/v1/channel</c>. The hand-written <c>/api/invoke</c> and
/// <c>/api/channel/</c> routes are gone, and nothing in the sources — code,
/// comments, workbench text — names them any more.
/// </summary>
public sealed class NoLegacyInvokeRoutesTests
{
    private static readonly string[] s_legacy = ["/api/invoke", "/api/channel/"];

    // Build output, packages and the bundles generated from the fragments.
    private static readonly string[] s_skippedSegments = ["/bin/", "/obj/", "/node_modules/"];
    private static readonly string[] s_generated = ["wwwroot/bowire.js", "wwwroot/js/_locales.js"];

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Kuestenlogik.Bowire.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    [Fact]
    public void No_Source_Names_The_Removed_Invoke_Or_Channel_Routes()
    {
        var root = RepoRoot();
        var src = Path.Combine(root, "src");
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(src, "*.*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            var extension = Path.GetExtension(file);
            if (extension is not (".cs" or ".js" or ".json" or ".proto" or ".md")) continue;
            if (s_skippedSegments.Any(s => ("/" + relative).Contains(s, StringComparison.Ordinal))) continue;
            if (s_generated.Any(g => relative.EndsWith(g, StringComparison.Ordinal))) continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (s_legacy.Any(l => lines[i].Contains(l, StringComparison.Ordinal)))
                    hits.Add($"{relative}:{i + 1}: {lines[i].Trim()}");
            }
        }

        Assert.True(hits.Count == 0, "the removed routes are still named:\n" + string.Join('\n', hits));
    }
}
