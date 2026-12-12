// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Microsoft.AspNetCore.Http;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Render-path tests for <see cref="BowireHtmlGenerator"/>. The class is
/// internal so these live next door, with InternalsVisibleTo enabled.
/// We feed in a hand-rolled <see cref="DefaultHttpContext"/> request and
/// assert on the resulting HTML — the JS-string escaping, the route prefix
/// stripping, the merged ServerUrls handling, and the Standalone-mode flag
/// flip.
/// </summary>
public class BowireHtmlGeneratorRenderTests
{
    private static HttpRequest BuildRequest()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("example.com", 443);
        return ctx.Request;
    }

    [Fact]
    public void GenerateIndexHtml_Embeds_Title_Description_And_Theme()
    {
        var options = new BowireOptions
        {
            Title = "Workbench",
            Description = "Staging API",
            Theme = BowireTheme.Light,
            RoutePrefix = "ui",
        };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("<title>Workbench — Staging API</title>", html, StringComparison.Ordinal);
        Assert.Contains("data-theme=\"light\"", html, StringComparison.Ordinal);
        Assert.Contains("title: \"Workbench\"", html, StringComparison.Ordinal);
        Assert.Contains("description: \"Staging API\"", html, StringComparison.Ordinal);
        Assert.Contains("theme: \"light\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Strips_Leading_And_Trailing_Slashes_From_Route_Prefix()
    {
        var options = new BowireOptions { RoutePrefix = "/tools/api/" };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("prefix: \"/tools/api\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Renders_Internal_Services_Toggle_From_Options()
    {
        var optionsHidden = new BowireOptions { ShowInternalServices = false };
        var optionsVisible = new BowireOptions { ShowInternalServices = true };

        var hiddenHtml = BowireHtmlGenerator.GenerateIndexHtml(optionsHidden, BuildRequest());
        var visibleHtml = BowireHtmlGenerator.GenerateIndexHtml(optionsVisible, BuildRequest());

        Assert.Contains("showInternalServices: false", hiddenHtml, StringComparison.Ordinal);
        Assert.Contains("showInternalServices: true", visibleHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Lock_Server_Url_Flag_Round_Trips()
    {
        var options = new BowireOptions { LockServerUrl = true };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("lockServerUrl: true", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Embedded_Mode_Sets_True_Flag()
    {
        var options = new BowireOptions { Mode = BowireMode.Embedded };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("embeddedMode: true", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Standalone_Mode_Sets_False_Flag()
    {
        var options = new BowireOptions { Mode = BowireMode.Standalone };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("embeddedMode: false", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_AutoCreateInitialWorkspace_Unset_Emits_Null()
    {
        // #535 — tri-state. An unset option means "the host has no
        // stance", which the JS resolver turns into the per-browser
        // toggle or the mode default. Emitting `false` here would look
        // like an explicit opt-out and lock the Settings row read-only.
        var options = new BowireOptions(); // AutoCreateInitialWorkspace null

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("autoCreateInitialWorkspace: null", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_AutoCreateInitialWorkspace_Explicit_Values_Round_Trip()
    {
        var on = new BowireOptions { AutoCreateInitialWorkspace = true };
        var off = new BowireOptions { AutoCreateInitialWorkspace = false };

        var onHtml = BowireHtmlGenerator.GenerateIndexHtml(on, BuildRequest());
        var offHtml = BowireHtmlGenerator.GenerateIndexHtml(off, BuildRequest());

        Assert.Contains("autoCreateInitialWorkspace: true", onHtml, StringComparison.Ordinal);
        Assert.Contains("autoCreateInitialWorkspace: false", offHtml, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_HostName_Prefers_Explicit_Title()
    {
        // A host that bothered to set a Title wrote the name it wants
        // operators to see — it beats the entry assembly and the origin.
        var options = new BowireOptions { Title = "Payments API" };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("hostName: \"Payments API\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_HostName_Falls_Through_When_Title_Is_The_Default()
    {
        // Default Title ("Bowire") is not a host stance, so the chain
        // moves on to the entry assembly and then the request host. The
        // exact value depends on the test runner, but it must never be
        // empty and must never be the placeholder — a nameless workspace
        // is the failure this fallback exists to prevent.
        var options = new BowireOptions(); // Title == "Bowire"

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("hostName: \"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("hostName: \"\"", html, StringComparison.Ordinal);
        // The Tool's own assembly is deliberately skipped so the
        // standalone CLI never names a workspace after itself.
        Assert.DoesNotContain("hostName: \"Kuestenlogik.Bowire", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Escapes_Quotes_And_Backslashes_In_Title()
    {
        // EscapeJs replaces the backslash, the double-quote, and the LF
        // before interpolation into the JSON-like inline config block.
        var options = new BowireOptions
        {
            Title = "He said \"hi\"\\\nworld",
            Description = "x",
        };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("title: \"He said \\\"hi\\\"\\\\\\nworld\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Merges_Legacy_ServerUrl_Into_ServerUrls_Array()
    {
        // The legacy single ServerUrl gets prepended to ServerUrls when
        // it isn't already in the list. The output array reflects that.
        var options = new BowireOptions
        {
            ServerUrl = "https://api.legacy",
        };
        options.ServerUrls.Add("https://api.new");

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("\"https://api.legacy\"", html, StringComparison.Ordinal);
        Assert.Contains("\"https://api.new\"", html, StringComparison.Ordinal);
        var legacyIdx = html.IndexOf("https://api.legacy", StringComparison.Ordinal);
        var newIdx = html.IndexOf("https://api.new", StringComparison.Ordinal);
        Assert.True(legacyIdx > 0 && newIdx > 0);
        Assert.True(legacyIdx < newIdx,
            "Legacy ServerUrl must be inserted before the explicit ServerUrls entries.");
    }

    [Fact]
    public void GenerateIndexHtml_ServerUrl_Already_In_ServerUrls_Is_Not_Duplicated()
    {
        var options = new BowireOptions
        {
            ServerUrl = "https://api.example",
        };
        options.ServerUrls.Add("https://api.example");

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        // The merged JSON array contains the URL exactly once.
        var jsonStart = html.IndexOf("serverUrls:", StringComparison.Ordinal);
        Assert.True(jsonStart > 0);
        var jsonLine = html.Substring(jsonStart, Math.Min(120, html.Length - jsonStart));
        var firstUrl = jsonLine.IndexOf("https://api.example", StringComparison.Ordinal);
        var secondUrl = jsonLine.IndexOf("https://api.example", firstUrl + 1, StringComparison.Ordinal);
        Assert.True(firstUrl > 0);
        Assert.Equal(-1, secondUrl);
    }

    [Fact]
    public void GenerateIndexHtml_Empty_Server_Url_Renders_Empty_String()
    {
        var options = new BowireOptions(); // ServerUrl null

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("serverUrl: \"\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_MapTrackSeconds_Unset_Is_Null()
    {
        // #1195: unset, the control panel's map keeps no track.
        var html = BowireHtmlGenerator.GenerateIndexHtml(new BowireOptions(), BuildRequest());

        Assert.Contains("mapTrackSeconds: null", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_MapTrackSeconds_Round_Trips_As_A_Number()
    {
        var html = BowireHtmlGenerator.GenerateIndexHtml(new BowireOptions { MapTrackSeconds = 90.5 }, BuildRequest());

        Assert.Contains("mapTrackSeconds: 90.5", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_MapBasemap_Defaults_To_Null()
    {
        // Unset MapBasemap (the empty-state default) emits JSON null
        // — the widget's bowireMapBasemapSpec() reads that as "use the
        // built-in demotiles default" and pays no network egress until
        // an operator opts in.
        var options = new BowireOptions(); // MapBasemap null

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("mapBasemap: null", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_MapBasemap_Named_Alias_Round_Trips()
    {
        // Operators set Bowire:MapBasemap=satellite (or any other alias)
        // and the widget's spec resolver picks up the ESRI / OSM /
        // demotiles config branch. The HTML carries it as a JSON
        // string literal — quoting is the generator's job because the
        // widget reads it as window.__BOWIRE_CONFIG__.mapBasemap.
        var options = new BowireOptions { MapBasemap = "satellite" };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains("mapBasemap: \"satellite\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_MapBasemap_Custom_Url_Round_Trips_With_Escaping()
    {
        // Custom tile URL with backslashes and quotes in it (paranoid —
        // real URLs don't, but the JS-string escape needs to survive
        // hostile input the same way Title does). Confirms the same
        // EscapeJs helper that protects every other config string also
        // protects MapBasemap.
        var options = new BowireOptions
        {
            MapBasemap = "https://maps.example.com/\"odd\\path\"/{z}/{x}/{y}.png"
        };

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        Assert.Contains(
            "mapBasemap: \"https://maps.example.com/\\\"odd\\\\path\\\"/{z}/{x}/{y}.png\"",
            html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Carries_Assembly_Version_From_Manifest()
    {
        var options = new BowireOptions();

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        // Either the InformationalVersion or the file version — both are
        // non-empty on a built assembly. We don't pin the exact string
        // because every release rolls it.
        Assert.Contains("version:", html, StringComparison.Ordinal);
        Assert.DoesNotContain("version: \"\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("version: \"unknown\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GenerateIndexHtml_Inlines_Css_And_Js_Embedded_Resources()
    {
        var options = new BowireOptions();

        var html = BowireHtmlGenerator.GenerateIndexHtml(options, BuildRequest());

        // The HTML opens with <!DOCTYPE html> and contains a <style> block
        // pulled from the embedded bowire.css plus a <script> with the
        // concatenated bowire.js. Pin the structural markers; trust the
        // build to populate the contents.
        Assert.Contains("<!DOCTYPE html>", html, StringComparison.Ordinal);
        Assert.Contains("<style>", html, StringComparison.Ordinal);
        // App root carries role + aria-label since the Edge Reader Mode
        // suppression fix (#8ba5683); match the id attribute alone so
        // future markup additions don't break this assertion.
        Assert.Contains("id=\"bowire-app\"", html, StringComparison.Ordinal);
        Assert.Contains("window.__BOWIRE_CONFIG__", html, StringComparison.Ordinal);
    }

    // #311 — rail JS fragment stitching contract. The bundle ships a
    // pair of marker comments inside the IIFE; BowireHtmlGenerator
    // replaces the slice between them with the concatenation of every
    // embedded JS resource on every loaded `Kuestenlogik.Bowire.Rail.*`
    // assembly. The Tests project sees Bowire core directly but the
    // rail dlls only ride in via test-runtime probing — which still
    // suffices because ForceLoadBowireAssemblies has not been called
    // here, so we assert the negative shape: the markers MUST survive
    // into the assembled JS so the runtime stitcher has somewhere to
    // splice. The positive end-to-end shape (rail JS appearing in the
    // bundle when the rail dll is loaded) is exercised by the
    // integration tests where AddBowire() force-loads every Rail.*.

    [Fact]
    public void An_Assembly_That_Declares_A_UI_Extension_Is_Not_Stitched_In()
    {
        // #1048 — an extension's bundle is loaded by extensions.js with its
        // stylesheet; stitched in as well, it registered first, the loader
        // skipped it, and the stylesheet never came. This test assembly
        // carries a stub extension; the core carries none.
        Assert.True(BowireHtmlGenerator.DeclaresUiExtension(typeof(BowireHtmlGeneratorRenderTests).Assembly));
        Assert.False(BowireHtmlGenerator.DeclaresUiExtension(typeof(BowireHtmlGenerator).Assembly));
    }

    [Fact]
    public void StitchRailFragments_LeavesBundle_When_Marker_Missing()
    {
        const string bundle = "var x = 1;";
        var stitched = BowireHtmlGenerator.StitchRailFragments(bundle);
        Assert.Equal(bundle, stitched);
    }

    [Fact]
    public void StitchRailFragments_Preserves_Marker_Sentinels()
    {
        const string bundle = "(function(){ /*BOWIRE_RAIL_FRAGMENTS_BEGIN*/\n/*BOWIRE_RAIL_FRAGMENTS_END*/ })();";
        var stitched = BowireHtmlGenerator.StitchRailFragments(bundle);
        // Both sentinels survive — the begin marker stays for re-stitching;
        // the end marker is the splice anchor.
        Assert.Contains("/*BOWIRE_RAIL_FRAGMENTS_BEGIN*/", stitched, StringComparison.Ordinal);
        Assert.Contains("/*BOWIRE_RAIL_FRAGMENTS_END*/", stitched, StringComparison.Ordinal);
        // Sentinels still wrap the IIFE.
        Assert.StartsWith("(function(){", stitched, StringComparison.Ordinal);
        Assert.EndsWith(" })();", stitched, StringComparison.Ordinal);
    }
}
