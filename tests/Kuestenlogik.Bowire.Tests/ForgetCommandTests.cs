// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using Kuestenlogik.Bowire.App.Cli;
using Kuestenlogik.Bowire.LearnedMethods.V1;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// #1154: <c>bowire forget</c> forgets a learned method over the LearnedMethods
/// rpc handler, with the workspace state store handed to the plugin.
/// </summary>
public sealed class ForgetCommandTests
{
    private static ForgetLearnedMethodRequest Request(string protocol = "learning", string workspace = "harbor") => new()
    {
        Protocol = protocol,
        ServerUrl = "http://localhost:3000",
        Service = "Socket.IO",
        Method = "tick",
        WorkspaceId = workspace,
    };

    private static async Task<(int Exit, string Out, string Err)> Run(IBowireProtocol protocol, ForgetLearnedMethodRequest request)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exit = await ForgetCommand.RunAsync([protocol], request, new CommandIo(stdout, stderr), TestContext.Current.CancellationToken);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task The_Plugin_Forgets_With_The_Workspace_State_In_Hand()
    {
        var learning = new LearningProtocol { Answer = true };

        var (exit, stdout, stderr) = await Run(learning, Request());

        Assert.Equal(0, exit);
        Assert.Empty(stderr);
        Assert.Contains("Forgot Socket.IO/tick (learning) on http://localhost:3000 in workspace 'harbor'.", stdout, StringComparison.Ordinal);
        Assert.Equal(("http://localhost:3000", "Socket.IO", "tick"), learning.Asked);
        Assert.Equal("harbor", learning.Scope?.WorkspaceId);
        // What it learned lives in the workspace's plugin-state.json; without the
        // store the plugin could only forget what this process learned.
        Assert.IsType<BowirePluginStateStore>(learning.State);
    }

    [Theory]
    [InlineData("learning", "harbor", false, 66, "was not learned on")]
    [InlineData("mqtt", "harbor", true, 66, "is not loaded")]
    [InlineData("learning", "", true, 64, "workspace_id is required")]
    [InlineData("learning", "../etc", true, 64, "single path segment")]
    public async Task A_Refusal_Names_The_Rpc_Detail_And_Exits_Non_Zero(
        string protocol, string workspace, bool answer, int expectedExit, string detail)
    {
        var (exit, stdout, stderr) = await Run(new LearningProtocol { Answer = answer }, Request(protocol, workspace));

        Assert.Equal(expectedExit, exit);
        Assert.Empty(stdout);
        Assert.StartsWith("bowire forget: ", stderr, StringComparison.Ordinal);
        Assert.Contains(detail, stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Protocol_That_Does_Not_Learn_Is_A_Data_Error()
    {
        var (exit, _, stderr) = await Run(new PlainProtocol("plain"), Request("plain"));

        Assert.Equal(65, exit);
        Assert.Contains("does not learn methods", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Command_Takes_Four_Arguments_And_The_Workspace()
    {
        var command = ForgetCommand.Build();

        Assert.Equal("forget", command.Name);
        Assert.Equal(["protocol", "url", "service", "method"], command.Arguments.Select(a => a.Name));
        Assert.Contains(command.Options, o => o.Name == "--workspace");
        Assert.Contains(command.Options, o => o.Name == "--storage-root");
    }

    /// <summary>No public constructor, so the registry's assembly scan in other tests never finds it.</summary>
    private class PlainProtocol : IBowireProtocol
    {
        internal PlainProtocol(string id) => Id = id;

        public string Id { get; }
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

    private sealed class LearningProtocol : PlainProtocol, IBowireProtocol, IBowireLearnedMethods
    {
        internal LearningProtocol() : base("learning") { }

        public bool Answer { get; init; }
        public IBowirePluginState? State { get; private set; }
        public (string Url, string Service, string Method)? Asked { get; private set; }
        public (string WorkspaceId, string? StorageRoot)? Scope { get; private set; }

        public void Initialize(IServiceProvider? serviceProvider)
            => State = serviceProvider?.GetService(typeof(IBowirePluginState)) as IBowirePluginState;

        public Task<bool> ForgetLearnedMethodAsync(string serverUrl, string service, string method, CancellationToken ct = default)
        {
            Asked = (serverUrl, service, method);
            Scope = BowirePluginSettingsScope.Current;
            return Task.FromResult(Answer);
        }
    }
}
