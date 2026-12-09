// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.IO.Pipes;
using System.Net.Sockets;

namespace Kuestenlogik.Bowire.Testing;

/// <summary>
/// #1163 - waiting for the Docker engine to answer before Testcontainers asks
/// whether it is there.
/// </summary>
/// <remarks>
/// <para>
/// Testcontainers decides once per process whether Docker is available: it
/// pings the engine on the first container build and keeps the answer. That
/// ping gives up after the Docker client's request timeout (100 s). Docker
/// Desktop pauses its VM after a few idle minutes and holds a request until
/// the VM is back; on a machine busy with other test suites, waking it took
/// longer than those 100 s, the ping was cancelled, and every test in the
/// assembly failed with "Docker is either not running or misconfigured".
/// </para>
/// <para>
/// <see cref="AwakeAsync"/> sends the same ping and waits for its answer, as
/// long as the test run lets it: the answer is the signal that the engine is
/// up. A fixture calls it before it builds its first container. When nothing
/// listens on the endpoint at all, it returns at once and leaves the verdict
/// to Testcontainers, which then reports Docker as missing as before.
/// </para>
/// </remarks>
public static class DockerEngine
{
    /// <summary>Wait until the Docker engine answers a ping, or nothing listens on its endpoint.</summary>
    public static Task AwakeAsync(CancellationToken cancellationToken)
    {
        var endpoint = Environment.GetEnvironmentVariable("DOCKER_HOST");
        if (string.IsNullOrEmpty(endpoint))
            endpoint = OperatingSystem.IsWindows() ? "npipe://./pipe/docker_engine" : "unix:///var/run/docker.sock";
        return AwakeAsync(new Uri(endpoint), cancellationToken);
    }

    /// <summary>Wait until the Docker engine at <paramref name="endpoint"/> answers a ping, or nothing listens there.</summary>
    public static async Task AwakeAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        Stream stream;
        try
        {
            stream = await ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or UnauthorizedAccessException)
        {
            return; // No engine here: Testcontainers says so.
        }

        await using (stream.ConfigureAwait(false))
        {
            var request = "GET /_ping HTTP/1.1\r\nHost: docker\r\nConnection: close\r\n\r\n"u8.ToArray();
            await stream.WriteAsync(request, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            // The engine answers once it is up: the first byte of the status
            // line is the handshake. Whatever it says, Testcontainers reads it
            // properly next.
            var buffer = new byte[1];
            await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<Stream> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {

        switch (uri.Scheme)
        {
            case "npipe":
            {
                // npipe://./pipe/docker_engine: host ".", pipe name after "/pipe/".
                var name = uri.AbsolutePath.StartsWith("/pipe/", StringComparison.Ordinal)
                    ? uri.AbsolutePath["/pipe/".Length..]
                    : uri.AbsolutePath.TrimStart('/');
                var pipe = new NamedPipeClientStream(uri.Host, name, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    // An absent pipe fails at once; a present one connects at once.
                    await pipe.ConnectAsync(0, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    await pipe.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
                return pipe;
            }
            case "unix":
                return await ConnectSocketAsync(new UnixDomainSocketEndPoint(uri.AbsolutePath), cancellationToken).ConfigureAwait(false);
            case "tcp":
                return await ConnectSocketAsync(new System.Net.DnsEndPoint(uri.Host, uri.Port), cancellationToken).ConfigureAwait(false);
            default:
                throw new IOException($"Docker endpoint scheme '{uri.Scheme}' is not one this wait knows.");
        }
    }

    private static async Task<Stream> ConnectSocketAsync(System.Net.EndPoint endPoint, CancellationToken cancellationToken)
    {
        Socket? socket = null;
        try
        {
            socket = endPoint is UnixDomainSocketEndPoint
                ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            socket = null; // the stream owns it now
            return stream;
        }
        finally
        {
            socket?.Dispose();
        }
    }
}
