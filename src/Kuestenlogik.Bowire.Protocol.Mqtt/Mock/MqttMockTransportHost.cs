// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Mocking;
using Microsoft.Extensions.Logging;
using MQTTnet.Server;

namespace Kuestenlogik.Bowire.Protocol.Mqtt.Mock;

/// <summary>
/// MQTT transport host for the Bowire mock server. Spins up an
/// embedded MQTTnet broker on its own port, then orchestrates the
/// proactive emitter (replays captured publishes) and the reactive
/// responder (matches incoming publishes against pattern-based
/// recordings and emits paired responses).
/// </summary>
/// <remarks>
/// Discovered as <see cref="IBowireMockTransportHost"/> via the
/// standard plugin-load pass. The mock server iterates every
/// registered host at startup, calls <see cref="ShouldStart"/> against
/// the loaded recording, and starts the ones that say yes. The MQTTnet
/// dependency lives entirely on this plugin — Kuestenlogik.Bowire.Mock has no
/// compile-time knowledge of MQTT after the plugin-isation refactor.
/// </remarks>
public sealed class MqttMockTransportHost : IBowireMockTransportHost, IAsyncDisposable
{
    private MqttServer? _broker;
    private BoundMqttServerAdapter? _listener;
    private MqttProactiveEmitter? _emitter;
    private MqttReactiveResponder? _reactive;

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    /// <inheritdoc/>
    public string Id => "mqtt";

    /// <inheritdoc/>
    /// <remarks>
    /// ServerStreaming steps count too (#511): a captured MQTT
    /// subscription carries the delivered publishes as
    /// <c>receivedMessages</c> frames, and the proactive emitter
    /// re-injects those into the broker on their recorded cadence —
    /// without the broker a mock subscriber could never see them.
    /// </remarks>
    public bool ShouldStart(BowireRecording recording) =>
        recording.Steps.Any(s =>
            string.Equals(s.Protocol, "mqtt", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(s.MethodType, "Unary", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(s.MethodType, "Duplex", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(s.MethodType, "ClientStreaming", StringComparison.OrdinalIgnoreCase) ||
             (string.Equals(s.MethodType, "ServerStreaming", StringComparison.OrdinalIgnoreCase) &&
              s.ReceivedMessages is { Count: > 0 })));

    /// <inheritdoc/>
    public async Task<int> StartAsync(BowireRecording recording, MockTransportContext context, CancellationToken ct)
    {
        // #1161 — the listener is bound here, before the broker starts, so
        // port 0 is bound once and the port reported is the one listened
        // on. A probe-then-rebind left a gap another socket could take.
        _listener = new BoundMqttServerAdapter(context.Host, context.RequestedPort);
        var chosenPort = _listener.Port;

        var factory = new MqttServerFactory();
        var brokerOptions = factory.CreateServerOptionsBuilder()
            .WithoutDefaultEndpoint()
            .Build();

        _broker = factory.CreateMqttServer(brokerOptions, [_listener]);
        try
        {
            await _broker.StartAsync().ConfigureAwait(false);
        }
        catch
        {
            _broker.Dispose();
            _broker = null;
            _listener.Dispose();
            _listener = null;
            throw;
        }

        _emitter = new MqttProactiveEmitter(
            _broker, recording, context.ReplaySpeed, context.Logger,
            loop: context.Loop, loopInterval: context.LoopInterval);
        _emitter.Start();

        // Reactive subscribe-match-respond. Only hooks the intercept
        // event when the recording has at least one Duplex /
        // ClientStreaming MQTT step — pure proactive recordings pay
        // nothing for this.
        _reactive = new MqttReactiveResponder(_broker, recording, context.Logger);
        _reactive.Start();

        if (context.Logger.IsEnabled(LogLevel.Information))
        {
            context.Logger.LogInformation(
                "Bowire mock MQTT broker listening on mqtt://{Host}:{Port}",
                context.Host, chosenPort);
        }

        return chosenPort;
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken ct)
    {
        _reactive?.Dispose();
        _reactive = null;

        if (_emitter is not null)
        {
            await _emitter.DisposeAsync().ConfigureAwait(false);
            _emitter = null;
        }

        if (_broker is not null)
        {
            try
            {
                await _broker.StopAsync(new MqttServerStopOptions()).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Already stopped — accept and continue.
            }
            _broker.Dispose();
            _broker = null;
        }

        _listener?.Dispose();
        _listener = null;
    }
}
