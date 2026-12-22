// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Kuestenlogik.Bowire.Flows.Expectations;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// Render a <see cref="FlowRunReport"/> as a JUnit Surefire XML document.
/// One <c>&lt;testcase&gt;</c> per (step, expectation) pair so a CI's test
/// reporter shows individual expectation rows rather than collapsed
/// step-level pass/fail. Step-level invocation errors collapse to a
/// single error case so the rest of the rollup stays addressable.
/// </summary>
/// <remarks>
/// Schema follows the de-facto Surefire shape Jenkins / GitLab CI / Azure
/// DevOps / GitHub Actions test-reporter all accept:
/// <code>
/// &lt;testsuites name=… tests=N failures=K errors=M time=s&gt;
///   &lt;testsuite name=… tests=N failures=K errors=M skipped=0 time=s timestamp=…&gt;
///     &lt;testcase classname=&lt;flow.name&gt; name=&lt;step.id&gt;::&lt;exp.kind&gt;:&lt;op&gt;:&lt;target&gt; time=ms&gt;
///       &lt;failure message=… type="AssertionFailed"&gt;…&lt;/failure&gt;  ← only on fail
///       &lt;error   message=… type="StepError"&gt;…&lt;/error&gt;          ← only on step error
///     &lt;/testcase&gt;
///   &lt;/testsuite&gt;
/// &lt;/testsuites&gt;
/// </code>
/// </remarks>
internal static class FlowJUnitReport
{
    public static string Render(FlowRunReport report, SecretRedactor? redactor = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        return Project(report, redactor ?? SecretRedactor.Empty).Write();
    }

    /// <summary>
    /// #359 — what a flow run puts into the <see cref="JUnitDocument"/> it
    /// shares with <see cref="JUnitReport"/>; the XML is written there.
    /// </summary>
    internal static JUnitDocument Project(FlowRunReport report, SecretRedactor redactor)
    {
        var totalSeconds = JUnitDocument.Seconds(report.DurationMs);
        var totalTests = report.Steps.Sum(s => Math.Max(s.Expectations.Count, s.Skipped ? 1 : (string.IsNullOrEmpty(s.Error) ? 0 : 1)));
        if (totalTests == 0) totalTests = report.Steps.Count;

        var suite = new JUnitSuite(report.FlowName, totalTests, report.FailedExpectations, report.StepErrors,
            report.Steps.Count(s => s.Skipped), totalSeconds, report.StartedAt,
            [.. report.Steps.SelectMany(step => StepCases(step, report.FlowName, redactor))]);

        return new JUnitDocument(report.FlowName, totalTests, report.FailedExpectations, report.StepErrors,
            totalSeconds, [suite]);
    }

    private static IEnumerable<JUnitCase> StepCases(FlowStepRunResult step, string flowName, SecretRedactor redactor)
    {
        var stepSeconds = JUnitDocument.Seconds(step.LatencyMs);

        // Step error → single <testcase> wrapping a single <error>.
        // Expectation-level cases would be misleading because the
        // invocation never happened.
        if (!string.IsNullOrEmpty(step.Error))
        {
            var err = redactor.Redact(step.Error);
            yield return new JUnitCase(flowName, step.StepId + " :: invocation", stepSeconds,
                [new JUnitOutcome(JUnitOutcomeKind.Error, err, "StepError", err)]);
            yield break;
        }

        // Skipped control-flow step — emit a marker case so the suite
        // count stays consistent with the run summary.
        if (step.Skipped)
        {
            yield return new JUnitCase(flowName, step.StepId + " :: " + step.StepType, "0",
                [new JUnitOutcome(JUnitOutcomeKind.Skipped, "Control-flow node — not replayed by T2 v0.")]);
            yield break;
        }

        // No expectations on a successful step → emit one synthetic
        // pass-case so CI reporters can see the step ran.
        if (step.Expectations.Count == 0)
        {
            yield return new JUnitCase(flowName, step.StepId + " :: invocation", stepSeconds, []);
            yield break;
        }

        foreach (var exp in step.Expectations)
        {
            var label = $"{step.StepId} :: {KindLabel(exp.Kind)}:{OperatorLabel(exp.Operator)}";
            // Per-expectation we don't have a per-row clock, so the row
            // carries 0 rather than repeating the step's wall-clock.
            IReadOnlyList<JUnitOutcome> outcome = exp.Passed
                ? []
                :
                [
                    new JUnitOutcome(JUnitOutcomeKind.Failure, redactor.Redact(exp.Message), "AssertionFailed",
                        new StringBuilder()
                            .Append(redactor.Redact(exp.Message)).Append('\n')
                            .Append("  expected: ").Append(redactor.Redact(exp.Expected) ?? "<null>").Append('\n')
                            .Append("  actual:   ").Append(redactor.Redact(exp.Actual) ?? "<null>")
                            .ToString()),
                ];
            yield return new JUnitCase(flowName, label, "0", outcome);
        }
    }

    private static string KindLabel(FlowExpectationKind kind) => kind switch
    {
        FlowExpectationKind.Status => "status",
        FlowExpectationKind.Header => "header",
        FlowExpectationKind.BodyPath => "body-path",
        FlowExpectationKind.BodyText => "body-text",
        FlowExpectationKind.Latency => "latency",
        _ => "?",
    };

    private static string OperatorLabel(FlowExpectationOperator op) => op switch
    {
        FlowExpectationOperator.Equals => "equals",
        FlowExpectationOperator.NotEquals => "not-equals",
        FlowExpectationOperator.Contains => "contains",
        FlowExpectationOperator.GreaterThan => "gt",
        FlowExpectationOperator.GreaterThanOrEquals => "gte",
        FlowExpectationOperator.LessThan => "lt",
        FlowExpectationOperator.LessThanOrEquals => "lte",
        FlowExpectationOperator.Exists => "exists",
        FlowExpectationOperator.NotExists => "not-exists",
        FlowExpectationOperator.Regex => "regex",
        _ => "?",
    };
}
