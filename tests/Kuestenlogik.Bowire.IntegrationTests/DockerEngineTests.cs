// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Net.Sockets;
using System.Text;
using Kuestenlogik.Bowire.Testing;

namespace Kuestenlogik.Bowire.IntegrationTests;

/// <summary>
/// #1163 — the wait for the Docker engine: it ends with the engine's answer,
/// and at once when nothing listens.
/// </summary>
public sealed class DockerEngineTests
{
    [Fact]
    public async Task The_Wait_Ends_With_The_Engines_Answer_And_Not_Before()
    {
        var ct = TestContext.Current.CancellationToken;
        using var engine = new TcpListener(IPAddress.Loopback, 0);
        engine.Start();
        var endpoint = new Uri($"tcp://127.0.0.1:{((IPEndPoint)engine.LocalEndpoint).Port}");

        var waiting = DockerEngine.AwakeAsync(endpoint, ct);

        // The engine has the request in hand and has not answered: the wait goes on.
        using var connection = await engine.AcceptTcpClientAsync(ct);
        var stream = connection.GetStream();
        var request = new byte[64];
        var read = await stream.ReadAsync(request, ct);
        Assert.StartsWith("GET /_ping HTTP/1.1", Encoding.ASCII.GetString(request, 0, read), StringComparison.Ordinal);
        Assert.False(waiting.IsCompleted);

        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK"u8.ToArray(), ct);
        await waiting;
    }

    [Fact]
    public async Task Nothing_Listening_Ends_The_Wait_At_Once()
    {
        using var taken = new TcpListener(IPAddress.Loopback, 0);
        taken.Start();
        var port = ((IPEndPoint)taken.LocalEndpoint).Port;
        taken.Stop(); // closed: a connect is refused

        await DockerEngine.AwakeAsync(new Uri($"tcp://127.0.0.1:{port}"), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task An_Absent_Named_Pipe_Ends_The_Wait_At_Once()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Named pipes in this form are Windows'.");
        await DockerEngine.AwakeAsync(
            new Uri($"npipe://./pipe/bowire-no-engine-{Guid.NewGuid():N}"), TestContext.Current.CancellationToken);
    }
}
