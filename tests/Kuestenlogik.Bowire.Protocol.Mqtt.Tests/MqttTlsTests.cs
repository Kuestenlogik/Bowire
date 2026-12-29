// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using Kuestenlogik.Bowire.Testing;
using MQTTnet;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.Protocol.Mqtt.Tests;

/// <summary>
/// A secure broker address (<c>mqtts://</c>, <c>ssl://</c>, <c>tls://</c>)
/// connects over TLS and never falls back to plain text.
/// </summary>
public sealed class MqttTlsTests : IAsyncLifetime
{
    private static readonly Type s_helper = typeof(BowireMqttProtocol).Assembly
        .GetType("Kuestenlogik.Bowire.Protocol.Mqtt.MqttConnectionHelper", throwOnError: true)!;

    private MqttServer? _plainBroker;
    private int _port;
    private int _connections;
    private int _publishes;

    public async ValueTask InitializeAsync()
    {
        var factory = new MqttServerFactory();
        _port = await LoopbackHost.OnAFreePortAsync(async port =>
        {
            _plainBroker = factory.CreateMqttServer(new MqttServerOptionsBuilder()
                .WithDefaultEndpoint().WithDefaultEndpointPort(port)
                .WithDefaultEndpointBoundIPV6Address(System.Net.IPAddress.None).Build());
            _plainBroker.ClientConnectedAsync += _ => { Interlocked.Increment(ref _connections); return Task.CompletedTask; };
            _plainBroker.InterceptingPublishAsync += _ => { Interlocked.Increment(ref _publishes); return Task.CompletedTask; };
            await _plainBroker.StartAsync();
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (_plainBroker is not null)
        {
            await _plainBroker.StopAsync();
            _plainBroker.Dispose();
        }
    }

    [Theory]
    [InlineData("mqtts://broker.example", 8883, true)]
    [InlineData("ssl://broker.example", 8883, true)]
    [InlineData("TLS://broker.example:9883", 9883, true)]
    [InlineData("mqtt://broker.example", 1883, false)]
    [InlineData("tcp://broker.example:1884", 1884, false)]
    [InlineData("broker.example", 1883, false)]
    public void The_Scheme_Decides_Transport_And_Default_Port(string url, int port, bool useTls)
    {
        var parsed = (ValueTuple<string, int, bool>?)s_helper
            .GetMethod("ParseBrokerUrl", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, [url]);

        Assert.Equal(("broker.example", port, useTls), parsed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_Client_Options_Carry_Tls_Only_When_Asked(bool useTls)
    {
        var options = (MqttClientOptions)s_helper
            .GetMethod("BuildOptions", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, ["broker.example", 8883, useTls])!;

        var tcp = Assert.IsType<MqttClientTcpOptions>(options.ChannelOptions);
        Assert.Equal(useTls, tcp.TlsOptions.UseTls);
    }

    [Fact]
    public async Task A_Secure_Address_Does_Not_Publish_To_A_Plain_Text_Broker()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireMqttProtocol();

        await Assert.ThrowsAnyAsync<Exception>(() => protocol.InvokeAsync(
            $"mqtts://127.0.0.1:{_port}", "", "orders/created", ["""{"order":42}"""], false, null, ct));

        Assert.Equal(0, Volatile.Read(ref _connections));
        Assert.Equal(0, Volatile.Read(ref _publishes));
    }

    [Fact]
    public async Task A_Plain_Address_Still_Publishes_To_The_Same_Broker()
    {
        var ct = TestContext.Current.CancellationToken;
        var protocol = new BowireMqttProtocol();

        var result = await protocol.InvokeAsync(
            $"mqtt://127.0.0.1:{_port}", "", "orders/created", ["""{"order":42}"""], false, null, ct);

        Assert.Equal("OK", result.Status);
        Assert.Equal(1, Volatile.Read(ref _publishes));
    }
}
