// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Xml;

namespace Kuestenlogik.Bowire.App;

/// <summary>
/// #359 — the JUnit document every <c>bowire test</c> run writes, whatever
/// its input. <see cref="JUnitReport"/> (a recording or test collection) and
/// <see cref="FlowJUnitReport"/> (a flow) only decide what goes into it;
/// <see cref="Write"/> is the one place that turns it into Surefire XML.
/// </summary>
/// <remarks>
/// Times are carried as the text that is written, because the two inputs
/// have always written them differently (a flow's expectation rows carry
/// <c>0</c>, every other row three decimals) and a CI reporter must not see
/// the consolidation.
/// </remarks>
internal sealed record JUnitDocument(
    string Name, int Tests, int Failures, int Errors, string Time, IReadOnlyList<JUnitSuite> Suites)
{
    /// <summary>Serialises the document as UTF-8 Surefire XML, indented by two spaces.</summary>
    public string Write()
    {
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = "  ",
            OmitXmlDeclaration = false,
        };

        var sb = new StringBuilder();
        using (var sw = new Utf8StringWriter(sb))
        using (var w = XmlWriter.Create(sw, settings))
        {
            w.WriteStartElement("testsuites");
            w.WriteAttributeString("name", Name);
            w.WriteAttributeString("tests", Count(Tests));
            w.WriteAttributeString("failures", Count(Failures));
            w.WriteAttributeString("errors", Count(Errors));
            w.WriteAttributeString("time", Time);

            foreach (var suite in Suites)
                suite.Write(w);

            w.WriteEndElement();
        }
        return sb.ToString();
    }

    /// <summary>Seconds with three decimals, the form every duration in the report takes.</summary>
    public static string Seconds(long milliseconds)
        => (milliseconds / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

    internal static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One <c>&lt;testsuite&gt;</c>. <paramref name="Timestamp"/> is left out when null.</summary>
internal sealed record JUnitSuite(
    string Name, int Tests, int Failures, int Errors, int Skipped, string Time, DateTime? Timestamp,
    IReadOnlyList<JUnitCase> Cases)
{
    internal void Write(XmlWriter w)
    {
        w.WriteStartElement("testsuite");
        w.WriteAttributeString("name", Name);
        w.WriteAttributeString("tests", JUnitDocument.Count(Tests));
        w.WriteAttributeString("failures", JUnitDocument.Count(Failures));
        w.WriteAttributeString("errors", JUnitDocument.Count(Errors));
        w.WriteAttributeString("skipped", JUnitDocument.Count(Skipped));
        w.WriteAttributeString("time", Time);
        if (Timestamp is { } timestamp)
            w.WriteAttributeString("timestamp", timestamp.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));

        foreach (var testCase in Cases)
            testCase.Write(w);

        w.WriteEndElement();
    }
}

/// <summary>One <c>&lt;testcase&gt;</c> and what went wrong in it, if anything.</summary>
internal sealed record JUnitCase(string ClassName, string Name, string Time, IReadOnlyList<JUnitOutcome> Outcomes)
{
    internal void Write(XmlWriter w)
    {
        w.WriteStartElement("testcase");
        w.WriteAttributeString("classname", ClassName);
        w.WriteAttributeString("name", Name);
        w.WriteAttributeString("time", Time);

        foreach (var outcome in Outcomes)
            outcome.Write(w);

        w.WriteEndElement();
    }
}

/// <summary>The element a case carries when it did not simply pass.</summary>
internal enum JUnitOutcomeKind
{
    /// <summary>An assertion or expectation did not hold.</summary>
    Failure,
    /// <summary>The call itself did not complete.</summary>
    Error,
    /// <summary>The case was not run.</summary>
    Skipped,
}

/// <summary>
/// A <c>&lt;failure&gt;</c>, <c>&lt;error&gt;</c> or <c>&lt;skipped&gt;</c>
/// child. <paramref name="Type"/> and <paramref name="Text"/> are left out
/// when null, as a skipped marker has neither.
/// </summary>
internal sealed record JUnitOutcome(JUnitOutcomeKind Kind, string Message, string? Type = null, string? Text = null)
{
    internal void Write(XmlWriter w)
    {
        w.WriteStartElement(Kind switch
        {
            JUnitOutcomeKind.Failure => "failure",
            JUnitOutcomeKind.Error => "error",
            _ => "skipped",
        });
        w.WriteAttributeString("message", Message);
        if (Type is not null) w.WriteAttributeString("type", Type);
        if (Text is not null) w.WriteString(Text);
        w.WriteEndElement();
    }
}
