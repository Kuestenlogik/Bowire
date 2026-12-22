// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.App;
using Kuestenlogik.Bowire.Flows.Expectations;
using TestResult = Kuestenlogik.Bowire.App.TestResult;

namespace Kuestenlogik.Bowire.Tests.Reports;

/// <summary>
/// #359 — the exact bytes every <c>bowire test</c> report writes today, for
/// both inputs (a recording / test collection and a flow) and every format
/// (JUnit, HTML, SARIF).
/// </summary>
/// <remarks>
/// <para>
/// The runner/reporter pairs are to be folded into one run-report model with
/// one emitter set. A CI reporter reading the JUnit file, a person opening the
/// HTML and a code-scanning upload of the SARIF must not notice. The unit
/// suites parse the documents and check what matters to each reader; these
/// files pin everything else, so a refactor that changes a byte has to change
/// a golden file in the same commit, where a reviewer sees it.
/// </para>
/// <para>
/// To accept a deliberate change, run the suite once with
/// <c>BOWIRE_UPDATE_GOLDEN=1</c>: it rewrites the files under
/// <c>Reports/golden/</c> in the source tree and fails, so the run is never
/// mistaken for a pass.
/// </para>
/// </remarks>
public sealed class ReportGoldenTests
{
    public static TheoryData<string> Files =>
    [
        "recording.junit.xml",
        "recording-data.junit.xml",
        "recording.html",
        "recording.sarif.json",
        "flow.junit.xml",
        "flow.html",
        "flow.sarif.json",
    ];

    [Theory]
    [MemberData(nameof(Files))]
    public void The_Report_Matches_Its_Golden_File(string file)
    {
        var actual = Normalise(Render(file));

        if (Environment.GetEnvironmentVariable("BOWIRE_UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(Path.Combine(SourceDirectory(), "golden", file), actual);
            Assert.Fail($"Rewrote Reports/golden/{file}. Unset BOWIRE_UPDATE_GOLDEN and run again.");
        }

        var path = Path.Combine(AppContext.BaseDirectory, "Reports", "golden", file);
        Assert.True(File.Exists(path),
            $"{file} was not copied next to the test assembly (looked at {path}). "
            + "Check the <Content Include=\"Reports\\golden\\*\"> item in the test project.");

        Assert.Equal(Normalise(File.ReadAllText(path)), actual);
    }

    private static string Render(string file) => file switch
    {
        "recording.junit.xml" => JUnitReport.Render(Recording()),
        "recording-data.junit.xml" => JUnitReport.Render(DataDriven()),
        "recording.html" => HtmlReport.Render(Recording()),
        "recording.sarif.json" => TestSarifReport.Render(Recording()),
        "flow.junit.xml" => FlowJUnitReport.Render(Flow()),
        "flow.html" => FlowHtmlReport.Render(Flow()),
        "flow.sarif.json" => TestSarifReport.Render(Flow()),
        _ => throw new ArgumentOutOfRangeException(nameof(file), file, null),
    };

    // Git may check the files out with CRLF; the reports are compared by content.
    private static string Normalise(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    /// <summary>A passing call, a failed assertion, a call that threw, and markup that must be escaped.</summary>
    private static RunReport Recording()
    {
        var report = new RunReport
        {
            CollectionName = "orders <regression>",
            CollectionPath = "tests/orders.json",
            StartedAt = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
            DurationMs = 1250,
            TotalAssertions = 3,
            PassedAssertions = 1,
            FailedTests = 2,
        };

        var passed = new TestResult
        {
            Name = "get order",
            TestName = "get order",
            Service = "orders.v1.OrderService",
            Method = "GetOrder",
            DurationMs = 120,
            Status = "OK",
            Response = """{"id":"42"}""",
        };
        passed.Assertions.Add(new AssertionResult { Path = "status", Op = "eq", Expected = "OK", ActualText = "OK", Passed = true });

        var failed = new TestResult
        {
            Name = "list orders",
            TestName = "list orders",
            Service = "orders.v1.OrderService",
            Method = "ListOrders",
            DurationMs = 340,
            Status = "OK",
            Response = """{"orders":[]}""",
        };
        failed.Assertions.Add(new AssertionResult { Path = "response.orders.length", Op = "gt", Expected = "0", ActualText = "0", Passed = false });
        failed.ScriptLog.Add("checked <orders> & totals");

        var errored = new TestResult
        {
            Name = "cancel order",
            TestName = "cancel order",
            Service = "orders.v1.OrderService",
            Method = "CancelOrder",
            DurationMs = 15,
            Error = "Unavailable: connection refused \"127.0.0.1:5001\"",
        };
        errored.Assertions.Add(new AssertionResult { Path = "status", Op = "eq", Expected = "OK", ActualText = "", Passed = false, Error = "no response" });

        report.Tests.AddRange([passed, failed, errored]);
        return report;
    }

    /// <summary>
    /// A data-driven run (#675): two iterations from a CSV, one passing row,
    /// one with a failed assertion and one call that threw.
    /// </summary>
    private static RunReport DataDriven()
    {
        var report = new RunReport
        {
            CollectionName = "orders by region",
            CollectionPath = "tests/orders.json",
            StartedAt = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
            DurationMs = 600,
            TotalAssertions = 4,
            PassedAssertions = 2,
            FailedTests = 2,
            DataSetName = "regions.csv",
            Iterations = 2,
        };

        TestResult Row(int iteration, string source, bool passes, string? error = null)
        {
            var test = new TestResult
            {
                Name = $"list orders [iteration {iteration}, {source}]",
                TestName = "list orders",
                Service = "orders.v1.OrderService",
                Method = "ListOrders",
                DurationMs = 100 * iteration,
                Status = error is null ? "OK" : null,
                Error = error,
                Iteration = iteration,
                Source = source,
            };
            if (error is null)
            {
                test.Assertions.Add(new AssertionResult { Path = "status", Op = "eq", Expected = "OK", ActualText = "OK", Passed = true });
                test.Assertions.Add(new AssertionResult
                {
                    Path = "response.region", Op = "eq", Expected = "north", ActualText = passes ? "north" : "south", Passed = passes,
                });
            }
            return test;
        }

        report.Tests.AddRange(
        [
            Row(1, "regions.csv line 2", passes: true),
            Row(2, "regions.csv line 3", passes: false),
            Row(2, "regions.csv line 3", passes: false, error: "DeadlineExceeded after 5 s"),
        ]);
        return report;
    }

    /// <summary>A passing step, a failed expectation, a step that threw, and a skipped control node.</summary>
    private static FlowRunReport Flow()
    {
        var report = new FlowRunReport
        {
            FlowId = "flow-checkout",
            FlowName = "checkout <happy path>",
            FlowPath = "flows/checkout.json",
            StartedAt = new DateTime(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc),
            DurationMs = 980,
            Iterations = 1,
            IterationCount = 1,
        };

        var passed = new FlowStepRunResult
        {
            StepId = "create",
            Service = "orders.v1.OrderService",
            Method = "CreateOrder",
            Status = "200",
            LatencyMs = 210,
            ResponseBody = """{"id":"42"}""",
        };
        passed.Expectations.Add(Expectation(passed: true));

        var failed = new FlowStepRunResult
        {
            StepId = "pay",
            Service = "payments.v1.PaymentService",
            Method = "Pay",
            Status = "404",
            LatencyMs = 95,
            ResponseBody = """{"error":"no such order"}""",
        };
        failed.Expectations.Add(Expectation(passed: false));
        failed.ScriptLog.Add("amount < limit & currency set");

        var errored = new FlowStepRunResult
        {
            StepId = "ship",
            Service = "shipping.v1.ShippingService",
            Method = "Ship",
            LatencyMs = 5,
            Error = "Unavailable: connection refused \"127.0.0.1:5002\"",
        };

        var skipped = new FlowStepRunResult { StepId = "branch", StepType = "condition", Skipped = true };

        report.Steps.AddRange([passed, failed, errored, skipped]);
        report.TotalExpectations = 2;
        report.PassedExpectations = 1;
        report.FailedExpectations = 1;
        report.StepErrors = 1;
        report.ExitCode = 1;
        return report;
    }

    private static FlowExpectationResult Expectation(bool passed) => new()
    {
        Passed = passed,
        Message = passed ? "status equals 200" : "status equals 200 (was 404)",
        Kind = FlowExpectationKind.Status,
        Operator = FlowExpectationOperator.Equals,
        Actual = passed ? "200" : "404",
        Expected = "200",
    };
}
