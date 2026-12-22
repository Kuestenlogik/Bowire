// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Security;
using Kuestenlogik.Bowire.Security.Scanner;

namespace Kuestenlogik.Bowire.Security.Scanner.Tests;

/// <summary>
/// #1119 — security checks a protocol plugin contributes through
/// <see cref="IBowireSecurityChecks"/>: folded into findings under the OWASP
/// entry they name, with a misbehaving plugin isolated.
/// </summary>
public sealed class PluginSecurityChecksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task<IReadOnlyList<ScanFinding>> Run(params IBowireProtocol[] protocols) =>
        OwaspApiSuite.RunPluginSecurityChecksAsync("akka.tcp://Harbor@10.0.0.5:4053", protocols, ["Authorization: x"], null, Timeout, Ct);

    [Fact]
    public async Task Each_Result_Becomes_A_Finding_Under_The_Entry_It_Names()
    {
        var plugin = new CheckingProtocol("akka", (_, _) => Task.FromResult<IReadOnlyList<BowireSecurityCheckResult>>(
        [
            new("REMOTING-NO-TLS", "Remoting without TLS", "API8:2023", BowireSecurityCheckStatus.Vulnerable, "akka.tcp, not akka.ssl.tcp")
            {
                Severity = "high",
                Remediation = "Set akka.remote.dot-netty.tcp.enable-ssl = true.",
                Cwe = "CWE-319",
            },
            new("TELL-POLICY", "A wide Tell policy", "api5:2023", BowireSecurityCheckStatus.Safe, "Tell is off"),
        ]));

        var findings = await Run(plugin);

        Assert.Equal(2, findings.Count);
        var tls = findings[0];
        Assert.Equal(ScanFindingStatus.Vulnerable, tls.Status);
        Assert.Equal("BWR-PLUGIN-AKKA-REMOTING-NO-TLS", tls.Template.Recording.Id);
        Assert.Equal("Remoting without TLS", tls.Template.Recording.Name);
        Assert.Equal("akka.tcp, not akka.ssl.tcp", tls.Detail);
        Assert.Equal("high", tls.Template.Recording.Vulnerability!.Severity);
        Assert.Equal("CWE-319", tls.Template.Recording.Vulnerability.Cwe);
        Assert.Equal("Set akka.remote.dot-netty.tcp.enable-ssl = true.", tls.Template.Recording.Vulnerability.Remediation);
        Assert.Equal(ScanFindingStatus.Safe, findings[1].Status);

        var rollup = OwaspApiSuite.Rollup(findings).ToDictionary(r => r.Entry.Id, r => r.Status);
        Assert.Equal(OwaspEntryStatus.Vulnerable, rollup["API8:2023"]);
        Assert.Equal(OwaspEntryStatus.Safe, rollup["API5:2023"]);
    }

    [Fact]
    public async Task The_Plugin_Gets_The_Target_And_The_Auth_Headers()
    {
        BowireSecurityCheckContext? seen = null;
        await Run(new CheckingProtocol("akka", (context, _) =>
        {
            seen = context;
            return Task.FromResult<IReadOnlyList<BowireSecurityCheckResult>>([]);
        }));

        Assert.Equal("akka.tcp://Harbor@10.0.0.5:4053", seen!.Target);
        Assert.Equal(["Authorization: x"], seen.AuthHeaders);
    }

    [Fact]
    public async Task A_Result_Naming_No_Owasp_Entry_Is_Refused_As_An_Error()
    {
        var findings = await Run(new CheckingProtocol("akka", (_, _) => Task.FromResult<IReadOnlyList<BowireSecurityCheckResult>>(
            [new("X", "x", "API11:2023", BowireSecurityCheckStatus.Vulnerable, "")])));

        var finding = Assert.Single(findings);
        Assert.Equal(ScanFindingStatus.Error, finding.Status);
        Assert.Contains("API11:2023", finding.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Throwing_Plugin_Gives_One_Error_And_The_Others_Still_Run()
    {
        var findings = await Run(
            new CheckingProtocol("broken", (_, _) => throw new InvalidOperationException("wedged")),
            new CheckingProtocol("akka", (_, _) => Task.FromResult<IReadOnlyList<BowireSecurityCheckResult>>(
                [new("OK", "ok", "API8:2023", BowireSecurityCheckStatus.Safe, "")])));

        Assert.Equal(2, findings.Count);
        Assert.Equal(ScanFindingStatus.Error, findings[0].Status);
        Assert.Equal("BWR-PLUGIN-BROKEN-ERROR", findings[0].Template.Recording.Id);
        Assert.Equal("wedged", findings[0].Detail);
        Assert.Equal(ScanFindingStatus.Safe, findings[1].Status);
    }

    [Fact]
    public async Task A_Plugin_That_Does_Not_Finish_In_Time_Gives_One_Error()
    {
        var hanging = new CheckingProtocol("akka", async (_, ct) =>
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return [];
        });

        var findings = await OwaspApiSuite.RunPluginSecurityChecksAsync("akka.tcp://h@x:1", [hanging], [], null, TimeSpan.FromMilliseconds(50), Ct);

        var finding = Assert.Single(findings);
        Assert.Equal(ScanFindingStatus.Error, finding.Status);
        Assert.Equal("BWR-PLUGIN-AKKA-TIMEOUT", finding.Template.Recording.Id);
    }

    [Fact]
    public async Task A_Plugin_Without_Checks_Is_Left_Alone() =>
        Assert.Empty(await Run(new PlainProtocol()));

    private class PlainProtocol : IBowireProtocol
    {
        public virtual string Id => "plain";
        public string Name => Id;
        public string IconSvg => "";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default) =>
            Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class CheckingProtocol(
        string id, Func<BowireSecurityCheckContext, CancellationToken, Task<IReadOnlyList<BowireSecurityCheckResult>>> run)
        : PlainProtocol, IBowireSecurityChecks
    {
        public override string Id => id;

        public Task<IReadOnlyList<BowireSecurityCheckResult>> RunSecurityChecksAsync(BowireSecurityCheckContext context, CancellationToken ct) =>
            run(context, ct);
    }
}
