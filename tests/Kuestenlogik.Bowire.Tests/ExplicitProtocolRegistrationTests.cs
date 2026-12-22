// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// #997 slice 1 - protocols registered with
/// <see cref="BowireServiceCollectionExtensions.AddBowireProtocol{TProtocol}"/>
/// reach the registry, replace a scanned protocol with the same id, and
/// are the only in-process protocols once
/// <see cref="BowireOptions.ScanForProtocols"/> is off.
/// </summary>
public sealed class ExplicitProtocolRegistrationTests
{
    [Fact]
    public void Without_The_Scan_Only_The_Registered_Protocols_Are_In_Process()
    {
        var services = new ServiceCollection();
        services.AddBowire(o => o.ScanForProtocols = false)
            .AddBowireProtocol<ExplicitOnlyProtocol>();
        using var provider = services.BuildServiceProvider();

        var registry = BowireProtocolRegistry.ForHost(provider, disabledPluginIds: null, logger: null);

        Assert.IsType<ExplicitOnlyProtocol>(registry.GetById("explicit-only"));
        // The scan would have found the many fake protocols of this test
        // assembly; with it off none of them is there.
        Assert.DoesNotContain(registry.Protocols, p =>
            p.GetType().Assembly == typeof(ExplicitProtocolRegistrationTests).Assembly
            && p is not ExplicitOnlyProtocol);
    }

    [Fact]
    public void With_The_Scan_The_Registered_Instance_Replaces_The_Scanned_One()
    {
        var services = new ServiceCollection();
        services.AddBowire().AddBowireProtocol<ExplicitOnlyProtocol>();
        using var provider = services.BuildServiceProvider();

        var registry = BowireProtocolRegistry.ForHost(provider, disabledPluginIds: null, logger: null);

        var registered = provider.GetServices<IBowireProtocol>().OfType<ExplicitOnlyProtocol>().Single();
        Assert.Same(registered, registry.GetById("explicit-only"));
        Assert.Single(registry.Protocols, p => p.Id == "explicit-only");
    }

    [Fact]
    public void The_Scan_Stays_On_By_Default()
    {
        Assert.True(new BowireOptions().ScanForProtocols);

        var services = new ServiceCollection();
        services.AddBowire();
        using var provider = services.BuildServiceProvider();

        var registry = BowireProtocolRegistry.ForHost(provider, disabledPluginIds: null, logger: null);

        Assert.NotNull(registry.GetById("explicit-only"));
    }

    [Fact]
    public void A_Disabled_Id_Also_Mutes_A_Registered_Protocol()
    {
        var services = new ServiceCollection();
        services.AddBowire(o => o.ScanForProtocols = false)
            .AddBowireProtocol<ExplicitOnlyProtocol>();
        using var provider = services.BuildServiceProvider();

        var registry = BowireProtocolRegistry.ForHost(provider, ["EXPLICIT-ONLY"], logger: null);

        Assert.Null(registry.GetById("explicit-only"));
    }

    [Fact]
    public void Registering_Twice_Adds_The_Protocol_Once()
    {
        var services = new ServiceCollection();
        services.AddBowireProtocol<ExplicitOnlyProtocol>().AddBowireProtocol<ExplicitOnlyProtocol>();

        Assert.Single(services, d => d.ServiceType == typeof(IBowireProtocol));
    }

    [Fact]
    public void ConfigureServices_Runs_Once_When_Registered_After_The_Scan()
    {
        var services = new ServiceCollection();
        services.AddBowire().AddBowireProtocol<SelfConfiguringProtocol>();

        Assert.Single(services, d => d.ServiceType == typeof(SelfConfiguringProtocol.Marker));
    }

    [Fact]
    public void ConfigureServices_Runs_Once_When_Registered_Before_The_Scan()
    {
        var services = new ServiceCollection();
        services.AddBowireProtocol<SelfConfiguringProtocol>().AddBowire();

        Assert.Single(services, d => d.ServiceType == typeof(SelfConfiguringProtocol.Marker));
    }

    [Fact]
    public void ConfigureServices_Runs_For_A_Registered_Protocol_Without_The_Scan()
    {
        var services = new ServiceCollection();
        services.AddBowire(o => o.ScanForProtocols = false).AddBowireProtocol<SelfConfiguringProtocol>();

        Assert.Single(services, d => d.ServiceType == typeof(SelfConfiguringProtocol.Marker));
    }

    [Fact]
    public void Without_The_Scan_A_Protocol_Not_Registered_Is_Not_Configured()
    {
        var services = new ServiceCollection();
        services.AddBowire(o => o.ScanForProtocols = false);

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(SelfConfiguringProtocol.Marker));
    }

    private class ExplicitOnlyProtocol : IBowireProtocol
    {
        public virtual string Name => "Explicit only";
        public virtual string Id => "explicit-only";
        public string IconSvg => "<svg/>";

        public Task<List<BowireServiceInfo>> DiscoverAsync(
            string serverUrl, bool showInternalServices, CancellationToken ct = default)
            => Task.FromResult(new List<BowireServiceInfo>());

        public Task<InvokeResult> InvokeAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => Task.FromResult(new InvokeResult(null, 0, "OK", new Dictionary<string, string>()));

        public IAsyncEnumerable<string> InvokeStreamAsync(
            string serverUrl, string service, string method,
            List<string> jsonMessages, bool showInternalServices,
            Dictionary<string, string>? metadata = null, CancellationToken ct = default)
            => AsyncEnumerable.Empty<string>();

        public Task<IBowireChannel?> OpenChannelAsync(
            string serverUrl, string service, string method,
            bool showInternalServices, Dictionary<string, string>? metadata = null,
            CancellationToken ct = default) => Task.FromResult<IBowireChannel?>(null);
    }

    private sealed class SelfConfiguringProtocol : ExplicitOnlyProtocol, IBowireProtocolServices
    {
        public override string Name => "Self configuring";
        public override string Id => "explicit-self-configuring";

        public void ConfigureServices(IServiceCollection services) => services.AddSingleton(new Marker());

        internal sealed class Marker;
    }
}
