// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// #359 — the HTML page every <c>bowire test</c> run writes, whatever its
/// input. <see cref="HtmlReport"/> (a recording or test collection) and
/// <see cref="FlowHtmlReport"/> (a flow) only decide what goes onto the page;
/// <see cref="Write"/> is the one place that lays it out.
/// </summary>
/// <remarks>
/// Every <c>…Html</c> member is markup that is already escaped (and passed
/// through the run's secret redactor) by the projection that built it. The
/// writer adds only the page's own fixed markup around it.
/// </remarks>
internal sealed record HtmlRunDocument
{
    /// <summary>The report's kind in its title, <c>Test</c> or <c>Flow</c>.</summary>
    public required string Kind { get; init; }
    /// <summary>The page's inline stylesheet.</summary>
    public required string Css { get; init; }
    /// <summary>The label of the first meta row, <c>Collection</c> or <c>Flow</c>.</summary>
    public required string SubjectLabel { get; init; }
    public required string SubjectHtml { get; init; }
    public required string SourceHtml { get; init; }
    public required DateTime StartedAt { get; init; }
    public required long DurationMs { get; init; }
    public required bool Failed { get; init; }
    /// <summary>The three summary tiles: value and label.</summary>
    public required IReadOnlyList<(string Value, string Label)> Stats { get; init; }
    /// <summary>The class each item carries, <c>test</c> or <c>step</c>.</summary>
    public required string ItemClass { get; init; }
    /// <summary>The class of an item's row list, <c>assertions</c> or <c>expectations</c>.</summary>
    public required string RowsClass { get; init; }
    public required IReadOnlyList<HtmlRunItem> Items { get; init; }
    public required string FooterHtml { get; init; }

    public string Write()
    {
        var sb = new StringBuilder(8 * 1024);

        sb.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<title>Bowire ").Append(Kind).Append(" Report — ").Append(SubjectHtml).Append("</title>");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append("<style>").Append(Css).Append("</style></head><body>");

        sb.Append("<header><div class=\"title\"><span class=\"logo\">⚓</span> Bowire ").Append(Kind).Append(" Report</div>");
        sb.Append("<div class=\"meta\">");
        sb.Append("<div><span class=\"label\">").Append(SubjectLabel).Append("</span> ").Append(SubjectHtml).Append("</div>");
        sb.Append("<div><span class=\"label\">Source</span> ").Append(SourceHtml).Append("</div>");
        sb.Append("<div><span class=\"label\">Started</span> ").Append(StartedAt.ToString("u", CultureInfo.InvariantCulture)).Append("</div>");
        sb.Append("<div><span class=\"label\">Duration</span> ").Append(DurationMs).Append(" ms</div>");
        sb.Append("</div></header>");

        sb.Append("<section class=\"summary ").Append(Failed ? "fail" : "pass").Append("\">");
        foreach (var (value, label) in Stats)
            sb.Append("<div class=\"stat\"><div class=\"stat-value\">").Append(value).Append("</div><div class=\"stat-label\">").Append(label).Append("</div></div>");
        sb.Append("</section>");

        sb.Append("<main>");
        foreach (var item in Items)
            item.Write(sb, ItemClass, RowsClass);
        sb.Append("</main>");

        sb.Append("<footer>").Append(FooterHtml).Append("</footer>");
        sb.Append("</body></html>");
        return sb.ToString();
    }

    /// <summary>HTML-escapes text for an element body or an attribute value.</summary>
    public static string Escape(string s) => s
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal);
}

/// <summary>Whether an item passed, failed, or was not run.</summary>
internal enum HtmlRunState
{
    Pass,
    Fail,
    Skip,
}

/// <summary>
/// One test or step. <see cref="StatusHtml"/> and <see cref="DurationMs"/>
/// are left out of the header when null.
/// </summary>
internal sealed record HtmlRunItem
{
    public required HtmlRunState State { get; init; }
    public required string NameHtml { get; init; }
    public required string EndpointHtml { get; init; }
    public string? StatusHtml { get; init; }
    public long? DurationMs { get; init; }
    public string? ErrorHtml { get; init; }
    /// <summary>A response excerpt shown in a collapsed block, or null for none.</summary>
    public string? ResponseHtml { get; init; }
    public IReadOnlyList<HtmlRunRow> Rows { get; init; } = [];

    internal void Write(StringBuilder sb, string itemClass, string rowsClass)
    {
        var state = State switch { HtmlRunState.Pass => "pass", HtmlRunState.Fail => "fail", _ => "skip" };
        var icon = State switch { HtmlRunState.Pass => "✓", HtmlRunState.Fail => "✗", _ => "−" };

        sb.Append("<article class=\"").Append(itemClass).Append(' ').Append(state).Append("\">");
        sb.Append("<header class=\"").Append(itemClass).Append("-header\">");
        sb.Append("<span class=\"icon\">").Append(icon).Append("</span>");
        sb.Append("<span class=\"name\">").Append(NameHtml).Append("</span>");
        sb.Append("<span class=\"endpoint\">").Append(EndpointHtml).Append("</span>");
        if (StatusHtml is not null) sb.Append("<span class=\"status\">").Append(StatusHtml).Append("</span>");
        if (DurationMs is { } duration) sb.Append("<span class=\"duration\">").Append(duration).Append(" ms</span>");
        sb.Append("</header>");

        if (ErrorHtml is not null)
            sb.Append("<div class=\"error\">").Append(ErrorHtml).Append("</div>");

        if (ResponseHtml is not null)
            sb.Append("<details class=\"response\"><summary>Response excerpt</summary><pre><code>").Append(ResponseHtml).Append("</code></pre></details>");

        if (Rows.Count > 0)
        {
            sb.Append("<ul class=\"").Append(rowsClass).Append("\">");
            foreach (var row in Rows)
            {
                sb.Append("<li class=\"").Append(row.Passed ? "pass" : "fail").Append("\">");
                sb.Append("<span class=\"icon\">").Append(row.Passed ? "✓" : "✗").Append("</span>");
                sb.Append("<code>").Append(row.CodeHtml).Append("</code>");
                if (row.DetailHtml is not null) sb.Append(row.DetailHtml);
                sb.Append("</li>");
            }
            sb.Append("</ul>");
        }

        sb.Append("</article>");
    }
}

/// <summary>An assertion or expectation row; <see cref="DetailHtml"/> follows the code when it did not hold.</summary>
internal sealed record HtmlRunRow(bool Passed, string CodeHtml, string? DetailHtml = null);
