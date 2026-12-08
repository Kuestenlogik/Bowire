// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Grpc.Core;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Kuestenlogik.Bowire.LearnedMethods.Tests;

/// <summary>#1151: the handler behind <c>ForgetLearnedMethod</c>.</summary>
public sealed class LearnedMethodsRpcTests
{
    private static ForgetLearnedMethodRequest Request(string protocol = "learning") => new()
    {
        Protocol = protocol,
        ServerUrl = "http://localhost:3000",
        Service = "Socket.IO",
        Method = "tick",
        WorkspaceId = "harbor",
    };

    [Fact]
    public async Task The_Plugin_Forgets_Inside_The_Request_Workspace()
    {
        var learning = new LearningProtocol { Answer = true };
        var request = Request();
        request.StorageRoot = Path.GetTempPath();

        await LearnedMethodsRpc.ForgetAsync([learning], request, NullLogger.Instance, TestContext.Current.CancellationToken);

        Assert.Equal(("http://localhost:3000", "Socket.IO", "tick"), learning.Asked);
        Assert.Equal(("harbor", (string?)request.StorageRoot), learning.Scope);
        Assert.Null(BowirePluginSettingsScope.Current);
    }

    [Fact]
    public async Task A_Forgotten_Method_Is_Logged_And_A_Refused_One_Is_Not()
    {
        // #1154: the gRPC service, the MCP tool and the CLI all log through the handler.
        var logger = new CapturingLogger();
        await LearnedMethodsRpc.ForgetAsync([new LearningProtocol { Answer = true }], Request(), logger, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<RpcException>(() =>
            LearnedMethodsRpc.ForgetAsync([new LearningProtocol { Answer = false }], Request(), logger, TestContext.Current.CancellationToken));

        var line = Assert.Single(logger.Lines);
        Assert.Equal("Forgot learned method learning Socket.IO/tick on http://localhost:3000 in workspace harbor", line);
    }

    [Fact]
    public async Task A_Method_That_Was_Not_Learned_Is_Not_Found()
    {
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            LearnedMethodsRpc.ForgetAsync([new LearningProtocol { Answer = false }], Request(), NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.NotFound, error.StatusCode);
    }

    [Fact]
    public async Task A_Protocol_That_Is_Not_Loaded_Is_Not_Found()
    {
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            LearnedMethodsRpc.ForgetAsync([new LearningProtocol()], Request("mqtt"), NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.NotFound, error.StatusCode);
    }

    [Fact]
    public async Task A_Protocol_That_Does_Not_Learn_Is_A_Failed_Precondition()
    {
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            LearnedMethodsRpc.ForgetAsync([new PlainProtocol()], Request("plain"), NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
    }

    [Theory]
    [InlineData("protocol")]
    [InlineData("server_url")]
    [InlineData("service")]
    [InlineData("method")]
    [InlineData("workspace_id")]
    public async Task Every_Field_But_The_Storage_Root_Is_Required(string field)
    {
        var request = Request();
        switch (field)
        {
            case "protocol": request.Protocol = ""; break;
            case "server_url": request.ServerUrl = " "; break;
            case "service": request.Service = ""; break;
            case "method": request.Method = ""; break;
            default: request.WorkspaceId = ""; break;
        }
        var error = await Assert.ThrowsAsync<RpcException>(() =>
            LearnedMethodsRpc.ForgetAsync([new LearningProtocol { Answer = true }], request, NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Contains(field, error.Status.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../etc", null)]
    [InlineData("harbor", "relative/root")]
    public async Task A_Workspace_The_Store_Would_Refuse_Is_An_Invalid_Argument(string workspace, string? root)
    {
        var request = Request();
        request.WorkspaceId = workspace;
        if (root is not null) request.StorageRoot = root;
        var learning = new LearningProtocol { Answer = true };

        var error = await Assert.ThrowsAsync<RpcException>(() =>
            LearnedMethodsRpc.ForgetAsync([learning], request, NullLogger.Instance, TestContext.Current.CancellationToken));
        Assert.Equal(StatusCode.InvalidArgument, error.StatusCode);
        Assert.Null(learning.Asked);
    }

    private class PlainProtocol : IBowireProtocol
    {
        public virtual string Id => "plain";
        public string Name => Id;
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices, Dictionary<string, string>? metadata = null,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult<IBowireChannel?>(null);
    }

    private sealed class LearningProtocol : PlainProtocol, IBowireLearnedMethods
    {
        public override string Id => "learning";
        public bool Answer { get; init; }
        public (string Url, string Service, string Method)? Asked { get; private set; }
        public (string WorkspaceId, string? StorageRoot)? Scope { get; private set; }

        public Task<bool> ForgetLearnedMethodAsync(string serverUrl, string service, string method, CancellationToken ct = default)
        {
            Asked = (serverUrl, service, method);
            Scope = BowirePluginSettingsScope.Current;
            return Task.FromResult(Answer);
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
