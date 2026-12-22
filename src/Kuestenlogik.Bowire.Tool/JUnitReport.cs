// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Xml;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// Renders a <see cref="RunReport"/> as a JUnit XML document. The format
/// is the de-facto CI standard — Jenkins, GitLab CI, Azure DevOps, GitHub
/// Actions test reporters all consume it natively. Schema follows the
/// surface-area Apache Ant emits and that downstream tools agree on
/// (testsuites → testsuite → testcase → failure | error).
/// </summary>
internal static class JUnitReport
{
    /// <summary>
    /// Render the run report as a JUnit XML document. Each Bowire test
    /// becomes one <c>&lt;testcase&gt;</c>; a failed assertion maps to a
    /// <c>&lt;failure&gt;</c> child and a call that threw to an
    /// <c>&lt;error&gt;</c> child, each with a human-readable message
    /// attribute and the details inside. The <c>failures</c> and
    /// <c>errors</c> counts match those children.
    /// </summary>
    public static string Render(RunReport report, SecretRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        redactor ??= SecretRedactor.Empty;

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = "  ",
            OmitXmlDeclaration = false
        };

        var sb = new StringBuilder();
        using (var sw = new Utf8StringWriter(sb))
        using (var w = XmlWriter.Create(sw, settings))
        {
            // <testsuites> aggregate — single suite for one collection,
            // but the wrapper is required by some tools (Azure DevOps).
            var suiteName = report.CollectionName;
            var totalSeconds = (report.DurationMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture);
            // #359 — a call that threw is written as <error>, so it counts
            // under errors, not failures: a reporter that sums the
            // attributes must not see it twice or under the wrong heading.
            var errors = report.Tests.Count(t => !string.IsNullOrEmpty(t.Error));
            var failures = Math.Max(report.FailedTests - errors, 0);
            w.WriteStartElement("testsuites");
            w.WriteAttributeString("name", suiteName);
            w.WriteAttributeString("tests", report.Tests.Count.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("failures", failures.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("errors", errors.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("time", totalSeconds);

            // #675 — a data-driven run: one <testsuite> per iteration, named
            // after the row, and one <testcase> per assertion, so a CI
            // reporter groups by iteration and a failure names row 137.
            if (report.DataSetName is not null)
            {
                foreach (var iteration in report.Tests.GroupBy(t => t.Iteration))
                    WriteIterationSuite(w, suiteName, iteration.Key, [.. iteration], redactor);
                w.WriteEndElement(); // testsuites
                w.Flush();
                return sb.ToString();
            }

            // <testsuite> — one per collection.
            w.WriteStartElement("testsuite");
            w.WriteAttributeString("name", suiteName);
            w.WriteAttributeString("tests", report.Tests.Count.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("failures", failures.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("errors", errors.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("skipped", "0");
            w.WriteAttributeString("time", totalSeconds);
            w.WriteAttributeString("timestamp", report.StartedAt.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));

            foreach (var test in report.Tests)
            {
                WriteTestCase(w, test, suiteName, redactor);
            }

            w.WriteEndElement(); // testsuite
            w.WriteEndElement(); // testsuites
        }

        return sb.ToString();
    }

    private static void WriteTestCase(XmlWriter w, TestResult test, string suiteName, SecretRedactor redactor)
    {
        // classname doubles as the service name (Jenkins / GitLab group
        // tests by classname in their UI). Method goes into the test name.
        var className = string.IsNullOrEmpty(test.Service) ? suiteName : test.Service;
        var caseName = string.IsNullOrEmpty(test.Name) ? test.Method : test.Name;
        var seconds = (test.DurationMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

        w.WriteStartElement("testcase");
        w.WriteAttributeString("classname", className);
        w.WriteAttributeString("name", caseName);
        w.WriteAttributeString("time", seconds);

        // Invocation error → single <error> (the call itself blew up,
        // distinct from an assertion failure).
        if (!string.IsNullOrEmpty(test.Error))
        {
            var err = redactor.Redact(test.Error);
            w.WriteStartElement("error");
            w.WriteAttributeString("message", err);
            w.WriteAttributeString("type", "InvocationError");
            w.WriteString(err);
            w.WriteEndElement();
        }
        else
        {
            // Each failed assertion → one <failure>. Multiple failures per
            // testcase are valid per the schema and many tools render them.
            foreach (var a in test.Assertions.Where(a => !a.Passed))
            {
                var msg = redactor.Redact($"{a.Path} {a.Op} {Truncate(a.Expected, 80)}");
                w.WriteStartElement("failure");
                w.WriteAttributeString("message", msg);
                w.WriteAttributeString("type", "AssertionFailed");
                var detail = a.Error is not null
                    ? $"{msg}\n  error: {redactor.Redact(a.Error)}"
                    : $"{msg}\n  expected: {redactor.Redact(a.Expected)}\n  actual:   {redactor.Redact(a.ActualText)}";
                w.WriteString(detail);
                w.WriteEndElement();
            }
        }

        w.WriteEndElement(); // testcase
    }

    private static void WriteIterationSuite(XmlWriter w, string collectionName, int iteration, List<TestResult> tests, SecretRedactor redactor)
    {
        var source = tests.FirstOrDefault()?.Source;
        var cases = tests.Sum(t => string.IsNullOrEmpty(t.Error) ? Math.Max(t.Assertions.Count, 1) : 1);
        var failures = tests.Sum(t => string.IsNullOrEmpty(t.Error) ? t.Assertions.Count(a => !a.Passed) : 0);
        var errors = tests.Count(t => !string.IsNullOrEmpty(t.Error));
        var seconds = (tests.Sum(t => t.DurationMs) / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

        w.WriteStartElement("testsuite");
        w.WriteAttributeString("name", $"{collectionName} · iteration {iteration.ToString(CultureInfo.InvariantCulture)} ({source})");
        w.WriteAttributeString("tests", cases.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("failures", failures.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("errors", errors.ToString(CultureInfo.InvariantCulture));
        w.WriteAttributeString("skipped", "0");
        w.WriteAttributeString("time", seconds);

        foreach (var test in tests)
        {
            // The test's own name, without the "[iteration n, …]" suffix the suite already carries.
            var bracket = test.Name.LastIndexOf(" [iteration ", StringComparison.Ordinal);
            var className = bracket > 0 ? test.Name[..bracket] : test.Name;
            var testSeconds = (test.DurationMs / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

            if (!string.IsNullOrEmpty(test.Error) || test.Assertions.Count == 0)
            {
                w.WriteStartElement("testcase");
                w.WriteAttributeString("classname", className);
                w.WriteAttributeString("name", $"{className} · iteration {iteration.ToString(CultureInfo.InvariantCulture)}");
                w.WriteAttributeString("time", testSeconds);
                if (!string.IsNullOrEmpty(test.Error))
                {
                    var err = redactor.Redact($"{test.Error} ({source})");
                    w.WriteStartElement("error");
                    w.WriteAttributeString("message", err);
                    w.WriteAttributeString("type", "InvocationError");
                    w.WriteString(err);
                    w.WriteEndElement();
                }
                w.WriteEndElement();
                continue;
            }

            foreach (var a in test.Assertions)
            {
                var label = redactor.Redact($"{a.Path} {a.Op} {Truncate(a.Expected, 80)}");
                w.WriteStartElement("testcase");
                w.WriteAttributeString("classname", className);
                w.WriteAttributeString("name", $"{label} · iteration {iteration.ToString(CultureInfo.InvariantCulture)}");
                w.WriteAttributeString("time", testSeconds);
                if (!a.Passed)
                {
                    w.WriteStartElement("failure");
                    w.WriteAttributeString("message", $"{label} ({source})");
                    w.WriteAttributeString("type", "AssertionFailed");
                    w.WriteString(a.Error is not null
                        ? $"{label}\n  row: {source}\n  error: {redactor.Redact(a.Error)}"
                        : $"{label}\n  row: {source}\n  expected: {redactor.Redact(a.Expected)}\n  actual:   {redactor.Redact(a.ActualText)}");
                    w.WriteEndElement();
                }
                w.WriteEndElement();
            }
        }
        w.WriteEndElement(); // testsuite
    }

    private static string Truncate(string s, int max)
    {
        if (s.Length <= max) return s;
        return string.Concat(s.AsSpan(0, max), "…");
    }
}
