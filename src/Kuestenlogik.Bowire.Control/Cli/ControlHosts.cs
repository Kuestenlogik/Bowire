// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Kuestenlogik.Bowire.Secrets;

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>A host the control commands talk to, for as long as the command runs.</summary>
internal sealed class ControlConnection : IAsyncDisposable
{
    private readonly HttpClient _http = new();
    private readonly Func<ValueTask>? _stop;

    /// <param name="baseUri">Where the host maps Bowire, ending with '/'.</param>
    /// <param name="held">A host that outlives the command (<c>--host</c>).</param>
    /// <param name="stop">Stops a host the command started; null for one it found.</param>
    /// <param name="token">#1229: the bearer token every call presents; null for none.</param>
    public ControlConnection(Uri baseUri, bool held, Func<ValueTask>? stop, string? token = null)
    {
        if (token is not null) _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        Client = new ControlClient(_http, baseUri);
        Held = held;
        _stop = stop;
    }

    public ControlClient Client { get; }

    /// <summary>A host that outlives the command (<c>--host</c>), so a session opened on it stays open.</summary>
    public bool Held { get; }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_stop is not null) await _stop().ConfigureAwait(false);
    }
}

/// <summary>Where the control commands find a host.</summary>
internal interface IControlHosts
{
    /// <summary>
    /// The host at <paramref name="hostUrl"/>, or one this process starts when it is empty.
    /// #1229: <paramref name="tokenReference"/> (<c>--token</c>) or the configured token
    /// signs the calls to a host at a URL in.
    /// </summary>
    Task<ControlConnection> ConnectAsync(string? hostUrl, string? tokenReference, CancellationToken ct);
}

/// <summary>
/// #1225: a running host by its URL (<c>--host</c>), its sessions counting with
/// the panel's; without one, the control services started in this process with
/// the plugins the CLI loaded (<c>--plugin-dir</c>) and the CLI's configuration,
/// on a loopback port only this process uses. Both are called the same way.
/// </summary>
/// <param name="configuration">The CLI's configuration: appsettings, <c>BOWIRE_</c> variables, flags.</param>
/// <param name="registry">The protocols for an in-process host; null: the plugins the host discovers.</param>
/// <param name="secrets">#1229: reads a token's secret reference; null: the sources installed in this process.</param>
internal sealed class ControlHosts(IConfiguration? configuration, Func<BowireProtocolRegistry>? registry = null,
    Func<BowireSecretResolver>? secrets = null) : IControlHosts
{
    public async Task<ControlConnection> ConnectAsync(string? hostUrl, string? tokenReference, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(hostUrl))
        {
            if (!Uri.TryCreate(hostUrl.EndsWith('/') ? hostUrl : hostUrl + "/", UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ControlCliException($"--host '{hostUrl}' is no http or https URL.");
            var resolver = secrets?.Invoke() ?? BowireSecretResolver.ForInstalledSources();
            var token = await ControlHostToken.ResolveAsync(tokenReference, configuration, resolver, ct).ConfigureAwait(false);
            // #1229: a token over plain http to another machine is readable on the way.
            if (token is not null && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
                throw new ControlCliException($"A token is sent only over https, or over http to this machine; '{hostUrl}' is neither.");
            return new ControlConnection(uri, held: true, stop: null, token);
        }
        // A host this process starts signs no one in: it needs no token.
        return await StartAsync(ct).ConfigureAwait(false);
    }

    private async Task<ControlConnection> StartAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        if (configuration is not null) builder.Configuration.AddConfiguration(configuration);
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        builder.Services.AddBowire();
        var app = builder.Build();
        app.MapBowire("/bowire");
        // Without one given, the host finds the loaded plugins as any Bowire host does.
        if (registry is not null) app.Services.GetRequiredService<BowireHostRegistry>().Set(registry());
        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return new ControlConnection(new Uri(app.Urls.First().TrimEnd('/') + "/bowire/"), held: false, async () =>
        {
            // Stopping sends neutral on every session still in control, as a host shutdown does.
            await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        });
    }
}
