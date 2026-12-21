// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Invocation;

/// <summary>
/// #1168 — a plugin as a runner that speaks <see cref="IBowireProtocol"/> sees
/// it, with every call going through a <see cref="BowireInvocationPipeline"/>:
/// the pipeline's target policy, <c>hint@url</c>, query-string auth, trace
/// stamp and metrics hold, as they do for the workbench, MCP and the CLI.
/// </summary>
/// <remarks>
/// <para>
/// For runners whose own logic reads the plugin's failures as findings (the
/// security scanner's probes: a timeout, a refused connection or a protocol
/// error is the signal). A refusal by the pipeline (<c>TARGET_NOT_ALLOWED</c>,
/// <c>NO_PLUGIN</c>, <c>INVALID_INPUT</c>) surfaces as
/// <see cref="BowireInvocationException"/>; a plugin failure or a cancellation
/// surfaces as the plugin's own exception, so the runner's verdicts read the
/// same as before.
/// </para>
/// <para>
/// A call the pipeline has no shape for (a channel or a stream on a raw socket,
/// with no method to name) goes to the plugin directly, after the target
/// policy allowed its server. Discovery is the plugin's, after the same check.
/// </para>
/// </remarks>
internal sealed class BowirePipelineProtocol : IBowireProtocol
{
    private readonly BowireInvocationPipeline _pipeline;
    private readonly IBowireProtocol _inner;

    public BowirePipelineProtocol(BowireInvocationPipeline pipeline, IBowireProtocol inner)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(inner);
        _pipeline = pipeline;
        _inner = inner;
    }

    /// <summary>The plugin behind the pipeline.</summary>
    public IBowireProtocol Inner => _inner;

    public string Name => _inner.Name;
    public string Id => _inner.Id;
    public string IconSvg => _inner.IconSvg;
    public string Description => _inner.Description;
    public string DescriptionKey => _inner.DescriptionKey;
    public IReadOnlyList<BowirePluginSetting> Settings => _inner.Settings;
    public bool InvokeNeedsDiscovery => _inner.InvokeNeedsDiscovery;

    public void Initialize(IServiceProvider? serviceProvider) => _inner.Initialize(serviceProvider);

    public string ResolveMethodName(string service, string method) => _inner.ResolveMethodName(service, method);

    public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices, CancellationToken ct = default)
    {
        _pipeline.EnsureAllowed(serverUrl);
        return _inner.DiscoverAsync(serverUrl, showInternalServices, ct);
    }

    public Task<List<BowireServiceInfo>> DiscoverAsync(string serverUrl, bool showInternalServices,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct = default)
    {
        _pipeline.EnsureAllowed(serverUrl);
        return _inner.DiscoverAsync(serverUrl, showInternalServices, metadata, ct);
    }

    public async Task<InvokeResult> InvokeAsync(string serverUrl, string service, string method, List<string> jsonMessages,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        if (!Fits(method, showInternalServices))
        {
            _pipeline.EnsureAllowed(serverUrl);
            return await _inner.InvokeAsync(serverUrl, service, method, jsonMessages, showInternalServices, metadata, ct).ConfigureAwait(false);
        }
        try
        {
            return (await _pipeline.InvokeAsync(Call(serverUrl, service, method, jsonMessages, metadata), ct).ConfigureAwait(false)).Result;
        }
        catch (BowireInvocationException ex) when (PluginOwn(ex) is { } own)
        {
            ExceptionDispatchInfo.Throw(own);
            throw;
        }
    }

    public IAsyncEnumerable<string> InvokeStreamAsync(string serverUrl, string service, string method, List<string> jsonMessages,
        bool showInternalServices, Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        if (!Fits(method, showInternalServices))
        {
            _pipeline.EnsureAllowed(serverUrl);
            return _inner.InvokeStreamAsync(serverUrl, service, method, jsonMessages, showInternalServices, metadata, ct);
        }
        return StreamAsync(Call(serverUrl, service, method, jsonMessages, metadata), ct);
    }

    public Task<IBowireChannel?> OpenChannelAsync(string serverUrl, string service, string method, bool showInternalServices,
        Dictionary<string, string>? metadata = null, CancellationToken ct = default)
    {
        // A channel's life (and the deadline the pipeline would hang on it)
        // belongs to the caller here; the policy is what must hold.
        _pipeline.EnsureAllowed(serverUrl);
        return _inner.OpenChannelAsync(serverUrl, service, method, showInternalServices, metadata, ct);
    }

    private async IAsyncEnumerable<string> StreamAsync(BowireInvocation call, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var frames = _pipeline.StreamAsync(call, null, ct).GetAsyncEnumerator(ct);
        while (true)
        {
            bool more;
            try
            {
                more = await frames.MoveNextAsync().ConfigureAwait(false);
            }
            catch (BowireInvocationException ex) when (PluginOwn(ex) is { } own)
            {
                ExceptionDispatchInfo.Throw(own);
                throw;
            }
            if (!more) yield break;
            yield return frames.Current.Data;
        }
    }

    /// <summary>Whether the pipeline has a shape for the call: a method to name, and its own internal-services setting.</summary>
    private bool Fits(string method, bool showInternalServices) =>
        !string.IsNullOrEmpty(method) && showInternalServices == _pipeline.ShowsInternalServices;

    private BowireInvocation Call(string serverUrl, string service, string method, List<string> messages, Dictionary<string, string>? metadata) =>
        new(serverUrl, _inner.Id, service, method, messages, metadata);

    /// <summary>The plugin's own exception behind a pipeline failure, where there is one; null for a refusal.</summary>
    private static Exception? PluginOwn(BowireInvocationException ex) =>
        ex.Failure is BowireInvocationFailure.UpstreamError or BowireInvocationFailure.Canceled ? ex.InnerException : null;
}
