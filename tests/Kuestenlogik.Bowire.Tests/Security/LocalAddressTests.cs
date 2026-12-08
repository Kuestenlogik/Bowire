// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Security;
using Kuestenlogik.Bowire.Security.Scanner;

namespace Kuestenlogik.Bowire.Tests.Security;

/// <summary>
/// One answer to "is this URL on this machine" for the scan report (#1146) and
/// the plaintext checks (#1147): loopback is; the unspecified address is on
/// this machine but not loopback.
/// </summary>
public sealed class LocalAddressTests
{
    [Theory]
    [InlineData("http://localhost:5000", true, true)]
    [InlineData("http://LOCALHOST", true, true)]
    [InlineData("http://app.localhost:8080", true, true)]
    [InlineData("https://127.0.0.1:6000/api", true, true)]
    [InlineData("http://127.255.0.1", true, true)]
    [InlineData("grpc://[::1]:5001", true, true)]
    [InlineData("ws://127.0.0.1:9000/socket", true, true)]
    [InlineData("http://0.0.0.0:8080", false, true)]
    [InlineData("http://[::]:8080", false, true)]
    [InlineData("http://10.0.0.5:4053", false, false)]
    [InlineData("https://api.example.com", false, false)]
    [InlineData("http://localhost.example.com", false, false)]
    [InlineData("not a url", false, false)]
    public void Loopback_is_on_this_machine_and_unspecified_is_not_loopback(string url, bool loopback, bool onThisMachine)
    {
        Assert.Equal(loopback, LocalAddress.IsLoopback(url));
        Assert.Equal(onThisMachine, LocalAddress.IsOnThisMachine(url));
    }

    // #1147 — the MQTT cleartext finding follows the same rule as plaintext
    // http://: info on loopback, medium wherever the CONNECT crosses a network.
    [Theory]
    [InlineData("mqtt://localhost:1883", "info", null)]
    [InlineData("mqtt://127.0.0.1:1883", "info", null)]
    [InlineData("tcp://[::1]:1883", "info", null)]
    [InlineData("mqtt://0.0.0.0:1883", "medium", 5.9)]
    [InlineData("mqtt://broker.example.com:1883", "medium", 5.9)]
    public void The_mqtt_cleartext_finding_is_info_on_loopback(string target, string severity, double? cvss)
    {
        var finding = new MqttCleartextProbe().CleartextFinding(target, target[..target.IndexOf("://", StringComparison.Ordinal)]);

        Assert.Equal("BWR-OWASP-API8-MQTT-CLEARTEXT", finding.Template.Recording.Vulnerability!.Id);
        Assert.Equal(severity, finding.Template.Recording.Vulnerability.Severity);
        Assert.Equal(cvss, finding.Template.Recording.Vulnerability.Cvss);
        Assert.Equal(ScanFindingStatus.Vulnerable, finding.Status);
    }
}
