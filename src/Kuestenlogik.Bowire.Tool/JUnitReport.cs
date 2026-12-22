// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// Renders a <see cref="RunReport"/> as a JUnit XML document. The format
/// is the de-facto CI standard — Jenkins, GitLab CI, Azure DevOps, GitHub
/// Actions test reporters all consume it natively. Schema follows the
/// surface-area Apache Ant emits and that downstream tools agree on
/// (testsuites → testsuite → testcase → failure | error).
/// </summary>
/// <remarks>
/// #359 — this class only decides what a recording run puts into a
/// <see cref="JUnitDocument"/>; the XML is written there, shared with
/// <see cref="FlowJUnitReport"/>.
/// </remarks>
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
        return Project(report, redactor ?? SecretRedactor.Empty).Write();
    }

    internal static JUnitDocument Project(RunReport report, SecretRedactor redactor)
    {
        var suiteName = report.CollectionName;
        var totalSeconds = JUnitDocument.Seconds(report.DurationMs);
        // #359 — a call that threw is written as <error>, so it counts
        // under errors, not failures: a reporter that sums the
        // attributes must not see it twice or under the wrong heading.
        var errors = report.Tests.Count(t => !string.IsNullOrEmpty(t.Error));
        var failures = Math.Max(report.FailedTests - errors, 0);

        // #675 — a data-driven run: one <testsuite> per iteration, named
        // after the row, and one <testcase> per assertion, so a CI
        // reporter groups by iteration and a failure names row 137.
        IReadOnlyList<JUnitSuite> suites = report.DataSetName is not null
            ? [.. report.Tests.GroupBy(t => t.Iteration).Select(i => IterationSuite(suiteName, i.Key, [.. i], redactor))]
            :
            [
                new JUnitSuite(suiteName, report.Tests.Count, failures, errors, Skipped: 0, totalSeconds,
                    report.StartedAt, [.. report.Tests.Select(t => TestCase(t, suiteName, redactor))]),
            ];

        return new JUnitDocument(suiteName, report.Tests.Count, failures, errors, totalSeconds, suites);
    }

    private static JUnitCase TestCase(TestResult test, string suiteName, SecretRedactor redactor)
    {
        // classname doubles as the service name (Jenkins / GitLab group
        // tests by classname in their UI). Method goes into the test name.
        var className = string.IsNullOrEmpty(test.Service) ? suiteName : test.Service;
        var caseName = string.IsNullOrEmpty(test.Name) ? test.Method : test.Name;
        var seconds = JUnitDocument.Seconds(test.DurationMs);

        // Invocation error → single <error> (the call itself blew up,
        // distinct from an assertion failure).
        if (!string.IsNullOrEmpty(test.Error))
        {
            var err = redactor.Redact(test.Error);
            return new JUnitCase(className, caseName, seconds,
                [new JUnitOutcome(JUnitOutcomeKind.Error, err, "InvocationError", err)]);
        }

        // Each failed assertion → one <failure>. Multiple failures per
        // testcase are valid per the schema and many tools render them.
        List<JUnitOutcome> outcomes = [];
        foreach (var a in test.Assertions.Where(a => !a.Passed))
        {
            var msg = redactor.Redact($"{a.Path} {a.Op} {Truncate(a.Expected, 80)}");
            var detail = a.Error is not null
                ? $"{msg}\n  error: {redactor.Redact(a.Error)}"
                : $"{msg}\n  expected: {redactor.Redact(a.Expected)}\n  actual:   {redactor.Redact(a.ActualText)}";
            outcomes.Add(new JUnitOutcome(JUnitOutcomeKind.Failure, msg, "AssertionFailed", detail));
        }
        return new JUnitCase(className, caseName, seconds, outcomes);
    }

    private static JUnitSuite IterationSuite(string collectionName, int iteration, List<TestResult> tests, SecretRedactor redactor)
    {
        var source = tests.FirstOrDefault()?.Source;
        var cases = tests.Sum(t => string.IsNullOrEmpty(t.Error) ? Math.Max(t.Assertions.Count, 1) : 1);
        var failures = tests.Sum(t => string.IsNullOrEmpty(t.Error) ? t.Assertions.Count(a => !a.Passed) : 0);
        var errors = tests.Count(t => !string.IsNullOrEmpty(t.Error));
        var seconds = JUnitDocument.Seconds(tests.Sum(t => t.DurationMs));
        var number = iteration.ToString(CultureInfo.InvariantCulture);

        List<JUnitCase> rows = [];
        foreach (var test in tests)
        {
            // The test's own name, without the "[iteration n, …]" suffix the suite already carries.
            var bracket = test.Name.LastIndexOf(" [iteration ", StringComparison.Ordinal);
            var className = bracket > 0 ? test.Name[..bracket] : test.Name;
            var testSeconds = JUnitDocument.Seconds(test.DurationMs);

            if (!string.IsNullOrEmpty(test.Error) || test.Assertions.Count == 0)
            {
                List<JUnitOutcome> outcome = [];
                if (!string.IsNullOrEmpty(test.Error))
                {
                    var err = redactor.Redact($"{test.Error} ({source})");
                    outcome.Add(new JUnitOutcome(JUnitOutcomeKind.Error, err, "InvocationError", err));
                }
                rows.Add(new JUnitCase(className, $"{className} · iteration {number}", testSeconds, outcome));
                continue;
            }

            foreach (var a in test.Assertions)
            {
                var label = redactor.Redact($"{a.Path} {a.Op} {Truncate(a.Expected, 80)}");
                IReadOnlyList<JUnitOutcome> outcome = a.Passed
                    ? []
                    :
                    [
                        new JUnitOutcome(JUnitOutcomeKind.Failure, $"{label} ({source})", "AssertionFailed",
                            a.Error is not null
                                ? $"{label}\n  row: {source}\n  error: {redactor.Redact(a.Error)}"
                                : $"{label}\n  row: {source}\n  expected: {redactor.Redact(a.Expected)}\n  actual:   {redactor.Redact(a.ActualText)}"),
                    ];
                rows.Add(new JUnitCase(className, $"{label} · iteration {number}", testSeconds, outcome));
            }
        }

        return new JUnitSuite($"{collectionName} · iteration {number} ({source})", cases, failures, errors,
            Skipped: 0, seconds, Timestamp: null, rows);
    }

    private static string Truncate(string s, int max)
    {
        if (s.Length <= max) return s;
        return string.Concat(s.AsSpan(0, max), "…");
    }
}
