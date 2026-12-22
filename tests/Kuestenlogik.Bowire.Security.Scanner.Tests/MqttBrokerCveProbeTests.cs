// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Security.Scanner;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Security.Scanner.Tests;

/// <summary>
/// #1122 — the MQTT broker's version from its $SYS topic, matched against the
/// CVE database: a version in range is reported with the caveat that the
/// feature may be off, a version out of range is clean, and no version is
/// inconclusive rather than clean.
/// </summary>
public sealed class MqttBrokerCveProbeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly CveDatabase s_db = new(
    [
        new CveEntry("Mosquitto", "CVE-2026-110486", Introduced: "2.1.0", Fixed: "2.1.3", Severity: "high", Cvss: 7.5,
            Title: "websockets listener memory corruption"),
    ]);

    private static Task<IReadOnlyList<ScanFinding>> Run(StubBroker broker, string target = "mqtt://broker:1883",
        IReadOnlyList<MqttBrokerVersionSource>? sources = null)
        => MqttBrokerCveProbe.RunAsync(target, broker, sources ?? MqttBrokerVersionSource.Defaults, s_db,
            TimeSpan.FromMilliseconds(300), Ct);

    [Fact]
    public async Task A_Version_In_An_Affected_Range_Is_Reported_With_What_It_Does_Not_Prove()
    {
        var broker = new StubBroker { ["$SYS/broker/version"] = "mosquitto version 2.1.2" };

        var f = Assert.Single(await Run(broker));

        Assert.Equal(ScanFindingStatus.Vulnerable, f.Status);
        Assert.Equal("BWR-CVE-CVE-2026-110486", f.Template.Recording.Vulnerability?.Id);
        Assert.Contains("Mosquitto 2.1.2 (read from $SYS/broker/version) is in the range affected by CVE-2026-110486", f.Detail, StringComparison.Ordinal);
        Assert.Contains("does not show that the affected feature", f.Detail, StringComparison.Ordinal);
        Assert.Equal(["$SYS/broker/version"], broker.Subscribed);
    }

    [Fact]
    public async Task A_Version_Outside_Every_Range_Reports_The_Check_Ran_Clean()
    {
        var f = Assert.Single(await Run(new StubBroker { ["$SYS/broker/version"] = "mosquitto version 2.1.3" }));

        Assert.Equal(ScanFindingStatus.Safe, f.Status);
        Assert.Equal("BWR-CVE-MQTT-CLEAN", f.Template.Recording.Vulnerability?.Id);
        Assert.Contains("Mosquitto 2.1.3", f.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_Version_Within_The_Wait_Is_Inconclusive_Not_Clean()
    {
        var f = Assert.Single(await Run(new StubBroker()));

        Assert.Equal(ScanFindingStatus.Skipped, f.Status);
        Assert.Equal("BWR-CVE-MQTT-INCONCLUSIVE", f.Template.Recording.Vulnerability?.Id);
        Assert.Contains("$SYS is disabled or closed by ACL", f.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Refused_Subscription_Is_Inconclusive()
    {
        var f = Assert.Single(await Run(new StubBroker { Refuse = true }));

        Assert.Equal(ScanFindingStatus.Skipped, f.Status);
        Assert.Contains("InvalidOperationException", f.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Target_That_Is_No_Broker_Is_Left_Alone()
    {
        var broker = new StubBroker { ["$SYS/broker/version"] = "mosquitto version 2.1.2" };

        Assert.Empty(await Run(broker, target: "https://api.example"));
        Assert.Empty(broker.Subscribed);
    }

    [Fact]
    public async Task A_Configured_Source_Reads_Another_Broker_And_The_Next_Source_Is_Tried()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bowire:Security:BrokerVersions:emqx:Product"] = "EMQX",
            ["Bowire:Security:BrokerVersions:emqx:Topic"] = "$SYS/brokers/+/version",
            ["Bowire:Security:BrokerVersions:emqx:Pattern"] = @"^(?<version>\d+(\.\d+)*)",
            ["Bowire:Security:BrokerVersions:incomplete:Topic"] = "x",
        }).Build();
        var sources = MqttBrokerVersionSource.From(configuration);
        Assert.Equal(["Mosquitto", "EMQX"], sources.Select(s => s.Product));

        var broker = new StubBroker { ["$SYS/brokers/+/version"] = "5.3.0" };
        var f = Assert.Single(await Run(broker, sources: sources));

        Assert.Equal(ScanFindingStatus.Safe, f.Status);
        Assert.Contains("EMQX 5.3.0", f.Detail, StringComparison.Ordinal);
        Assert.Equal(["$SYS/broker/version", "$SYS/brokers/+/version"], broker.Subscribed);
    }

    [Fact]
    public async Task A_Pattern_That_Is_No_Regular_Expression_Is_An_Error()
    {
        var f = Assert.Single(await Run(new StubBroker(), sources: [new MqttBrokerVersionSource { Product = "X", Topic = "t", Pattern = "(" }]));

        Assert.Equal(ScanFindingStatus.Error, f.Status);
    }

    [Theory]
    [InlineData("""{"topic":"$SYS/broker/version","payload":"mosquitto version 2.1.2"}""", "mosquitto version 2.1.2")]
    [InlineData("mosquitto version 2.1.2", "mosquitto version 2.1.2")]
    public void The_Payload_Is_Read_From_A_Stream_Frame(string frame, string expected)
        => Assert.Equal(expected, MqttBrokerCveProbe.Payload(frame));

    /// <summary>A broker whose topics hold one retained message each, as the MQTT plugin streams them.</summary>
    private sealed class StubBroker : IBowireProtocol
    {
        private readonly Dictionary<string, string> _retained = new(StringComparer.Ordinal);

        public string this[string topic] { set => _retained[topic] = value; }
        public bool Refuse { get; init; }
        public List<string> Subscribed { get; } = [];
        public string Id => "mqtt";
        public string Name => "mqtt";
        public string IconSvg => "";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Subscribed.Add(method);
            if (Refuse) throw new InvalidOperationException("not authorised");
            if (_retained.TryGetValue(method, out var payload))
                yield return System.Text.Json.JsonSerializer.Serialize(new { topic = method, payload });
            await Task.Delay(Timeout.Infinite, ct);
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }
}
