// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Kuestenlogik.Bowire.Protocol.Mqtt;
using Kuestenlogik.Bowire.Security.Scanner;
using Kuestenlogik.Bowire.Testing;
using MQTTnet;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// #1122 — the broker CVE lookup against a live in-process broker that
/// publishes <c>$SYS/broker/version</c> retained, as Mosquitto does: a version
/// in range reports the CVE, one out of range reports a clean check, and a
/// broker without the topic reports inconclusive.
/// </summary>
public sealed class MqttBrokerCveProbeIntegrationTests : IAsyncLifetime
{
    private MqttServer? _broker;
    private int _port;

    private static readonly CveDatabase s_db = new(
    [
        new CveEntry("Mosquitto", "CVE-2026-110486", Introduced: "2.1.0", Fixed: "2.1.3", Severity: "high", Cvss: 7.5),
    ]);

    public async ValueTask InitializeAsync()
    {
        var factory = new MqttServerFactory();
        _port = await LoopbackHost.OnAFreePortAsync(async port =>
        {
            _broker = factory.CreateMqttServer(
                new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port)
                    .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.None).Build());
            await _broker.StartAsync();
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_broker is not null)
        {
            await _broker.StopAsync();
            _broker.Dispose();
        }
    }

    private async Task PublishVersionAsync(string payload)
        => await _broker!.UpdateRetainedMessageAsync(new MqttApplicationMessageBuilder()
            .WithTopic("$SYS/broker/version").WithPayload(payload).WithRetainFlag().Build());

    private Task<IReadOnlyList<ScanFinding>> ScanAsync()
        => MqttBrokerCveProbe.RunAsync($"mqtt://127.0.0.1:{_port}", new BowireMqttProtocol(),
            MqttBrokerVersionSource.Defaults, s_db, TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_Broker_Version_In_The_Affected_Range_Reports_The_Cve()
    {
        await PublishVersionAsync("mosquitto version 2.1.2");

        var f = Assert.Single(await ScanAsync());

        Assert.Equal(ScanFindingStatus.Vulnerable, f.Status);
        Assert.Equal("BWR-CVE-CVE-2026-110486", f.Template.Recording.Vulnerability?.Id);
    }

    [Fact]
    public async Task A_Broker_Version_Outside_The_Range_Reports_A_Clean_Check()
    {
        await PublishVersionAsync("mosquitto version 2.1.3");

        var f = Assert.Single(await ScanAsync());

        Assert.Equal(ScanFindingStatus.Safe, f.Status);
    }

    [Fact]
    public async Task Bowire_Scan_Against_A_Broker_Reports_The_Cve_From_The_Given_Corpus()
    {
        await PublishVersionAsync("mosquitto version 2.1.2");
        var dir = Directory.CreateTempSubdirectory("bowire-1122-");
        try
        {
            var cveDb = Path.Combine(dir.FullName, "cves.json");
            await File.WriteAllTextAsync(cveDb, """
                [{ "product": "Mosquitto", "cve": "CVE-2026-110486", "introduced": "2.1.0", "fixed": "2.1.3", "severity": "high" }]
                """, TestContext.Current.CancellationToken);
            var sarif = Path.Combine(dir.FullName, "out.sarif");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            var code = await ScanCommand.RunAsync(new ScanOptions
            {
                Target = $"mqtt://127.0.0.1:{_port}",
                CveDbPath = cveDb,
                OutSarif = sarif,
                TimeoutSeconds = 2,
                VulnDbCacheRoot = dir.FullName,
            }, TestContext.Current.CancellationToken, stdout, stderr);

            Assert.True(code is 0 or 1, $"exit {code}: {stderr}");
            Assert.Contains("BWR-CVE-CVE-2026-110486", await File.ReadAllTextAsync(sarif, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_Broker_With_No_Version_Topic_Is_Inconclusive()
    {
        var f = Assert.Single(await ScanAsync());

        Assert.Equal(ScanFindingStatus.Skipped, f.Status);
        Assert.Equal("BWR-CVE-MQTT-INCONCLUSIVE", f.Template.Recording.Vulnerability?.Id);
    }
}
