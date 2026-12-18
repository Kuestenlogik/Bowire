// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Kuestenlogik.Bowire.App.Cli;

namespace Kuestenlogik.Bowire.Tests.Cli;

/// <summary>
/// #1231 — <c>bowire mcp serve</c> on stdio keeps the protocol on a handle of
/// its own; what the process writes to its standard output goes to stderr.
/// </summary>
public sealed class StdioProtocolChannelTests
{
    [Theory]
    [InlineData("mcp serve")]
    [InlineData("mcp serve --bind stdio")]
    [InlineData("mcp serve --bind=stdio")]
    [InlineData("mcp serve --allow-arbitrary-urls --plugin-dir /x")]
    [InlineData("--plugin-dir /x mcp serve")]
    public void AppliesTo_TheStdioServer(string commandLine)
        => Assert.True(StdioProtocolChannel.AppliesTo(Split(commandLine)));

    [Theory]
    [InlineData("")]
    [InlineData("mcp")]
    [InlineData("mcp serve --bind http")]
    [InlineData("mcp serve --bind=http")]
    [InlineData("mcp serve --port 5081 --bind http")]
    [InlineData("call mcp -- serve")]
    [InlineData("list http://localhost")]
    public void AppliesTo_NothingElse(string commandLine)
        => Assert.False(StdioProtocolChannel.AppliesTo(Split(commandLine)));

    private static string[] Split(string commandLine)
        => commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

/// <summary>
/// The move itself, against pipes put in place of file descriptors 1 and 2.
/// Serial: for its duration the test process's standard output is a pipe.
/// </summary>
[Collection(StdioDescriptorsCollectionDefinition.Name)]
public sealed class StdioProtocolChannelDivertTests
{
    [Fact]
    public async Task Divert_NativeStdoutGoesToStderr_AndTheProtocolKeepsTheOriginal()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Descriptor-level test; Windows moves handles, not descriptors.");

        using var client = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var log = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var clientEnd = (int)client.ClientSafePipeHandle.DangerousGetHandle();
        var logEnd = (int)log.ClientSafePipeHandle.DangerousGetHandle();

        var savedOut = dup(1);
        var savedErr = dup(2);
        Assert.True(savedOut >= 0 && savedErr >= 0);
        try
        {
            // The client reads fd 1, the log is fd 2.
            Assert.True(dup2(clientEnd, 1) >= 0);
            Assert.True(dup2(logEnd, 2) >= 0);

            using (var protocol = StdioProtocolChannel.Divert())
            {
                Assert.NotNull(protocol);

                // A native library writing to its standard output.
                var noise = "[WARN ] native noise\n"u8.ToArray();
                Assert.Equal(noise.Length, (int)write(1, noise, (nint)noise.Length));

                var frame = "{\"jsonrpc\":\"2.0\",\"id\":1}\n"u8.ToArray();
                await protocol.WriteAsync(frame, TestContext.Current.CancellationToken);
                await protocol.FlushAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            Assert.True(dup2(savedOut, 1) >= 0);
            Assert.True(dup2(savedErr, 2) >= 0);
            Assert.Equal(0, close(savedOut));
            Assert.Equal(0, close(savedErr));
            client.DisposeLocalCopyOfClientHandle();
            log.DisposeLocalCopyOfClientHandle();
        }

        var toClient = await ReadAllAsync(client);
        var toLog = await ReadAllAsync(log);

        Assert.Contains("\"jsonrpc\":\"2.0\"", toClient, StringComparison.Ordinal);
        Assert.DoesNotContain("native noise", toClient, StringComparison.Ordinal);
        Assert.Contains("native noise", toLog, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Claim_Once_And_The_Stdio_Server_Writes_To_The_Kept_Output()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Descriptor-level test; Windows moves handles, not descriptors.");

        using var client = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        using var log = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        var clientEnd = (int)client.ClientSafePipeHandle.DangerousGetHandle();
        var logEnd = (int)log.ClientSafePipeHandle.DangerousGetHandle();

        // Touch both writers first: .NET duplicates the descriptor on first
        // use, and a copy taken while the pipes are swapped in would keep
        // them open past the end of the test.
        var consoleOut = Console.Out;
        var consoleErr = Console.Error;
        var savedOut = dup(1);
        var savedErr = dup(2);
        Assert.True(savedOut >= 0 && savedErr >= 0);
        try
        {
            Assert.True(dup2(clientEnd, 1) >= 0);
            Assert.True(dup2(logEnd, 2) >= 0);

            Assert.Null(StdioProtocolChannel.Output);
            var first = StdioProtocolChannel.Claim();
            Assert.NotNull(first);
            Assert.Same(first, StdioProtocolChannel.Claim());
            Assert.Same(first, StdioProtocolChannel.Output);

            // Managed writes to standard output now go where stderr goes.
            Assert.Same(consoleErr, Console.Out);

            // The stdio server takes the kept output; a pre-cancelled token
            // builds the host and returns at once.
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            var rc = await Kuestenlogik.Bowire.App.McpServeCommand.RunAsync(
                bind: "stdio", port: null, allowArbitraryUrls: false, noEnvAllowlist: true,
                stdout: TextWriter.Null, stderr: TextWriter.Null, ct: cancelled.Token);
            Assert.Equal(0, rc);

            await first!.WriteAsync("{\"id\":7}\n"u8.ToArray(), TestContext.Current.CancellationToken);
        }
        finally
        {
            StdioProtocolChannel.Release();
            Assert.True(dup2(savedOut, 1) >= 0);
            Assert.True(dup2(savedErr, 2) >= 0);
            Assert.Equal(0, close(savedOut));
            Assert.Equal(0, close(savedErr));
            Console.SetOut(consoleOut);
            client.DisposeLocalCopyOfClientHandle();
            log.DisposeLocalCopyOfClientHandle();
        }

        var toClient = await ReadAllAsync(client);
        Assert.Equal("{\"id\":7}\n", toClient);
        Assert.Null(StdioProtocolChannel.Output);
    }

    private static async Task<string> ReadAllAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
    }

#pragma warning disable SYSLIB1054 // blittable signatures; the test project allows no unsafe code
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int dup(int fd);
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int dup2(int oldFd, int newFd);
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern int close(int fd);
    [DllImport("libc"), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)] private static extern nint write(int fd, byte[] buffer, nint count);
#pragma warning restore SYSLIB1054
}

/// <summary>Tests that put pipes in place of the process's standard descriptors.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1515:Consider making public types internal", Justification = "xUnit collection definition must be public.")]
public sealed class StdioDescriptorsCollectionDefinition
{
    /// <summary>The collection's name.</summary>
    public const string Name = "StdioDescriptors";
}
