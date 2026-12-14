// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Text.Json;
using Kuestenlogik.Bowire.Mcp;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Plugins;
using Kuestenlogik.Bowire.Recording;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Kuestenlogik.Bowire.Mcp.Tests;

/// <summary>
/// #1154: <c>bowire.learned-methods.forget</c> forgets a learned method over
/// the LearnedMethods rpc handler, behind the confirmation gate.
/// </summary>
public sealed class LearnedMethodsMcpToolTests : IAsyncDisposable
{
    private readonly BowireMockHandleRegistry _handles = new();

    public ValueTask DisposeAsync() => _handles.DisposeAsync();

    private BowireMcpTools Tools(IBowireProtocol protocol, bool requireConfirmation = false)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(protocol);
        return new BowireMcpTools(
            registry,
            _handles,
            new BowireMcpConfirmationStore(),
            new BowireRecordingSession(),
            Options.Create(new BowireMcpOptions
            {
                LoadAllowlistFromEnvironments = false,
                RequireConfirmationForMutations = requireConfirmation,
            }),
            NullLogger<BowireMcpTools>.Instance);
    }

    [Fact]
    public async Task The_Plugin_Forgets_The_Method_In_The_Named_Workspace()
    {
        var learning = new LearningProtocol { Answer = true };

        var result = await Tools(learning).LearnedMethodsForget(
            "learning", "http://localhost:3000", "Socket.IO", "tick", "harbor", ct: TestContext.Current.CancellationToken);

        using var json = JsonDocument.Parse(result);
        Assert.True(json.RootElement.GetProperty("forgotten").GetBoolean());
        Assert.Equal(("http://localhost:3000", "Socket.IO", "tick"), learning.Asked);
        Assert.Equal("harbor", learning.Scope?.WorkspaceId);
    }

    [Fact]
    public async Task The_First_Call_Only_Parks_A_Plan_When_Confirmation_Is_Required()
    {
        var learning = new LearningProtocol { Answer = true };
        var tools = Tools(learning, requireConfirmation: true);

        var pending = await tools.LearnedMethodsForget(
            "learning", "http://localhost:3000", "Socket.IO", "tick", "harbor", ct: TestContext.Current.CancellationToken);
        Assert.Null(learning.Asked);
        using (var json = JsonDocument.Parse(pending))
        {
            Assert.True(json.RootElement.GetProperty("pending").GetBoolean());
            Assert.Contains("Socket.IO/tick", json.RootElement.GetProperty("plan").GetString(), StringComparison.Ordinal);
        }

        await tools.LearnedMethodsForget(
            "learning", "http://localhost:3000", "Socket.IO", "tick", "harbor", confirm: true, ct: TestContext.Current.CancellationToken);
        Assert.NotNull(learning.Asked);
    }

    [Theory]
    [InlineData("learning", "harbor", false, "was not learned on")]
    [InlineData("mqtt", "harbor", true, "is not loaded")]
    [InlineData("learning", "", true, "workspace_id is required")]
    public async Task A_Refusal_Carries_The_Rpc_Detail(string protocol, string workspace, bool answer, string detail)
    {
        var result = await Tools(new LearningProtocol { Answer = answer }).LearnedMethodsForget(
            protocol, "http://localhost:3000", "Socket.IO", "tick", workspace, ct: TestContext.Current.CancellationToken);

        Assert.StartsWith("bowire.learned-methods.forget: ", result, StringComparison.Ordinal);
        Assert.Contains(detail, result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_Mcp_Registry_Hands_Its_Plugins_The_Workspace_State()
    {
        // Without it a plugin under `bowire mcp serve` could neither list nor
        // forget what it learned in a workspace.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBowireMcp();
        await using var sp = services.BuildServiceProvider();

        var probe = sp.GetRequiredService<BowireProtocolRegistry>().Protocols.OfType<StateProbeProtocol>().Single();
        Assert.IsType<BowirePluginStateStore>(probe.State);
    }

    [Fact(Timeout = 30_000)] // the circular resolution deadlocked rather than threw
    public async Task A_Plugin_That_Asks_For_The_Registry_While_Initialized_Gets_The_One_Being_Built()
    {
        // AsyncApi does, to route to the wire plugins: asking the container
        // re-entered the registry's factory, and `bowire mcp serve` failed its
        // first tool call with a circular dependency.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddBowireMcp();
        await using var sp = services.BuildServiceProvider();

        // on a thread of its own, so a deadlock ends at the test's timeout
        var cancel = TestContext.Current.CancellationToken;
        var registry = await Task.Run(sp.GetRequiredService<BowireProtocolRegistry>, cancel).WaitAsync(cancel);

        var probe = registry.Protocols.OfType<RegistryProbeProtocol>().Single();
        Assert.Same(registry, probe.Registry);
        Assert.IsType<BowirePluginStateStore>(probe.State);
    }

    /// <summary>
    /// Abstract, and the learning one has no public constructor, so the
    /// registry's assembly scan in other tests of this assembly finds neither.
    /// </summary>
    private abstract class PlainProtocol : IBowireProtocol
    {
        public abstract string Id { get; }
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
        internal LearningProtocol() { }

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

    /// <summary>Found by the registry's assembly scan; records what <see cref="Initialize"/> handed it.</summary>
    private sealed class RegistryProbeProtocol : PlainProtocol, IBowireProtocol
    {
        public override string Id => "mcp-tests-registry-probe";
        public BowireProtocolRegistry? Registry { get; private set; }
        public IBowirePluginState? State { get; private set; }

        public void Initialize(IServiceProvider? serviceProvider)
        {
            Registry = serviceProvider?.GetService(typeof(BowireProtocolRegistry)) as BowireProtocolRegistry;
            State = serviceProvider?.GetService(typeof(IBowirePluginState)) as IBowirePluginState;
        }
    }

    private sealed class StateProbeProtocol : PlainProtocol, IBowireProtocol
    {
        public override string Id => "mcp-tests-state-probe";
        public IBowirePluginState? State { get; private set; }

        public void Initialize(IServiceProvider? serviceProvider)
            => State = serviceProvider?.GetService(typeof(IBowirePluginState)) as IBowirePluginState;
    }
}
