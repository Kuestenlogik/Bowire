// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using System.Text.Json;
using Kuestenlogik.Bowire.Control.Cli;
using Kuestenlogik.Bowire.Models;
using Kuestenlogik.Bowire.Secrets;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.IntegrationTests.Control;

/// <summary>
/// #1225: <c>bowire control</c> against a host (<c>--host</c>) and with the
/// control services in its own process: check, a session the host holds, and
/// set and fly held by the command for as long as it runs.
/// </summary>
public sealed class ControlCliTests
{
    private readonly TwinTarget _target = new();
    private readonly TwinPlugin _plugin;

    public ControlCliTests() => _plugin = new TwinPlugin(_target);

    private sealed record Result(int Exit, string Output, string Error);

    /// <summary>Keys pressed one after another; then the input closes.</summary>
    private sealed class Keys(params ConsoleKey[] keys) : IControlKeys
    {
        private readonly Queue<ConsoleKey> _keys = new(keys);

        public Task<ConsoleKeyInfo?> ReadAsync(CancellationToken ct)
            => Task.FromResult<ConsoleKeyInfo?>(_keys.TryDequeue(out var key) ? new ConsoleKeyInfo('\0', key, false, false, false) : null);
    }

    private Task<Result> Run(params string[] args) => Run(null, args);

    /// <summary>Runs <c>bowire control …</c>; with no host given, its in-process host serves the twin.</summary>
    private Task<Result> Run(IControlKeys? keys, params string[] args) => Run(null, keys, args);

    /// <summary>#1229: with <paramref name="configuration"/> as the CLI's configuration.</summary>
    private async Task<Result> Run(IConfiguration? configuration, IControlKeys? keys, params string[] args)
    {
        var registry = new BowireProtocolRegistry();
        registry.Register(_plugin);
        var command = new ControlCliCommand(cfg => new ControlHosts(cfg, () => registry, () => s_secrets), keys).Build(configuration);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await command.Parse(args).InvokeAsync(new InvocationConfiguration { Output = output, Error = error },
            TestContext.Current.CancellationToken);
        return new Result(exit, output.ToString(), error.ToString());
    }

    private static string Host(TwinHost host) => host.App.Urls.First() + "/bowire";

    /// <summary>#1229: a secret store holding the host token.</summary>
    private sealed class Vault : IBowireSecretSource
    {
        public string Prefix => "vault";

        public Task<BowireSecretLookup> ResolveAsync(string reference, CancellationToken ct = default)
            => Task.FromResult(reference == "secret/bowire#token" ? BowireSecretLookup.Found("t0ken-from-vault") : BowireSecretLookup.NotFound("no such secret"));
    }

    private static readonly BowireSecretResolver s_secrets = new(new Dictionary<string, IBowireSecretSource> { ["vault"] = new Vault() });

    private static IConfiguration Config(params (string Key, string Value)[] settings) => new ConfigurationBuilder()
        .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build();

    // #1229: against a host that signs users in, every call and the Operate socket carry the token.
    [Fact]
    public async Task AgainstAHost_TheConfiguredToken_GoesWithEveryCall_AndTheOperateSocket()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string? Authorization)>();
        await using var host = await TwinHost.StartAsync(_plugin, requests: requests);
        var config = Config((ControlHostToken.ConfigKey, "t0ken"));
        var on = new[] { "--host", Host(host) };

        var open = await Run(config, null, ["open", .. on, "--url", "fake://twin", "--preset", "drone"]);
        var set = await Run(config, null, ["set", "lift", "0.6", .. on, "--url", "fake://twin", "--preset", "drone"]);

        Assert.True(open.Exit == 0, open.Error);
        Assert.True(set.Exit == 0, set.Output + set.Error);
        var calls = requests.Where(r => r.Path.StartsWith("/bowire/api/", StringComparison.Ordinal)).ToList();
        Assert.Contains(calls, c => c.Path == "/bowire/api/v1/control/sessions");
        Assert.Contains(calls, c => c.Path == "/bowire/api/v1/control/operate");
        Assert.All(calls, c => Assert.Equal("Bearer t0ken", c.Authorization));
    }

    [Fact]
    public async Task AgainstAHost_TheTokenOption_TakesAReference_AndSendsTheSecret()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string? Authorization)>();
        await using var host = await TwinHost.StartAsync(_plugin, requests: requests);

        var open = await Run(null, null, ["open", "--host", Host(host), "--token", "{{vault.secret/bowire#token}}", "--url", "fake://twin", "--preset", "drone"]);

        Assert.True(open.Exit == 0, open.Error);
        Assert.All(requests.Where(r => r.Path.StartsWith("/bowire/api/", StringComparison.Ordinal)),
            c => Assert.Equal("Bearer t0ken-from-vault", c.Authorization));
    }

    [Fact]
    public async Task TheTokenOption_WithTheTokenItself_IsRefused_AndNothingIsSent()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string? Authorization)>();
        await using var host = await TwinHost.StartAsync(_plugin, requests: requests);

        var open = await Run(null, null, ["open", "--host", Host(host), "--token", "t0ken", "--url", "fake://twin", "--preset", "drone"]);

        Assert.Equal(1, open.Exit);
        Assert.Contains(ControlHostToken.ConfigKey, open.Error, StringComparison.Ordinal);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task WithoutAToken_NoAuthorizationIsSent()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string? Authorization)>();
        await using var host = await TwinHost.StartAsync(_plugin, requests: requests);

        var open = await Run(null, null, ["open", "--host", Host(host), "--url", "fake://twin", "--preset", "drone"]);

        Assert.True(open.Exit == 0, open.Error);
        Assert.All(requests, c => Assert.Null(c.Authorization));
    }

    [Fact]
    public async Task Check_AgainstAHost_ReportsEveryRow_AndExitsZeroWhenAllIsWell()
    {
        await using var host = await TwinHost.StartAsync(_plugin);

        var result = await Run("check", "--host", Host(host), "--url", "fake://twin", "--preset", "fake/drone");

        Assert.True(result.Exit == 0, result.Output + result.Error);
        Assert.Contains("[ok] target fake://twin", result.Output, StringComparison.Ordinal);
        Assert.Contains("[ok] binding lift", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_AnUnreachableTarget_ExitsTwo_AndJsonGivesTheRows()
    {
        _plugin.Reachability = new BowireReachability(BowireReachabilityState.Unreachable, "Nothing answers.", []);

        var result = await Run("check", "--url", "fake://twin", "--preset", "drone", "--json");

        Assert.Equal(2, result.Exit);
        var checks = JsonDocument.Parse(result.Output).RootElement.GetProperty("checks");
        var target = checks.EnumerateArray().First(c => c.GetProperty("kind").GetString() == "target");
        Assert.Equal("problem", target.GetProperty("state").GetString());
        Assert.Equal("Nothing answers.", target.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Session_OpenTakeSetStateClose_OnAHost()
    {
        await using var host = await TwinHost.StartAsync(_plugin);
        var on = new[] { "--host", Host(host) };

        var open = await Run(["open", .. on, "--url", "fake://twin", "--preset", "drone"]);
        Assert.True(open.Exit == 0, open.Error);
        var id = open.Output.Trim();
        var session = new[] { "--session", id };

        Assert.Equal("Taken.", (await Run(["take", .. on, .. session])).Output.Trim());
        var set = await Run(["set", "lift", "0.6", "--hold", "2000", .. on, .. session]);
        Assert.Equal("Sent lift = 0.6, held 2000 ms", set.Output.Trim());
        Assert.Equal([0.6], _target.Values());

        var state = await Run(["state", .. on, .. session]);
        Assert.Contains("In control: yes; target reachable", state.Output, StringComparison.Ordinal);
        Assert.Contains("lift = 0.6 until", state.Output, StringComparison.Ordinal);

        var close = await Run(["close", .. on, .. session]);
        Assert.Equal(0, close.Exit);
        Assert.Equal([0.6, 0.0], _target.Values());
        var gone = await Run(["state", .. on, .. session]);
        Assert.Equal(1, gone.Exit);
        Assert.Contains("No control session", gone.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_ATakeAnotherSessionHolds_ExitsTwo()
    {
        await using var host = await TwinHost.StartAsync(_plugin);
        var on = new[] { "--host", Host(host) };
        var first = (await Run(["open", .. on, "--url", "fake://twin", "--preset", "drone"])).Output.Trim();
        await Run(["take", .. on, "--session", first]);
        var second = (await Run(["open", .. on, "--url", "fake://twin", "--preset", "drone"])).Output.Trim();

        var take = await Run(["take", .. on, "--session", second]);

        Assert.Equal(2, take.Exit);
        Assert.StartsWith("Refused: Another session on this host operates", take.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Session_WithoutASessionOrAHost_SaysWhatIsMissing()
    {
        var take = await Run("take");
        Assert.Equal(1, take.Exit);
        Assert.Contains("--session", take.Error, StringComparison.Ordinal);

        var open = await Run("open", "--url", "fake://twin", "--preset", "drone");
        Assert.Equal(1, open.Exit);
        Assert.Contains("--host", open.Error, StringComparison.Ordinal);
    }

    // Without a session the command holds the operation: it takes control, sends, holds, and lets go with neutral.
    [Fact]
    public async Task Set_WithoutASession_TakesControl_HoldsTheValue_AndLetsGoWithNeutral()
    {
        var result = await Run("set", "lift", "0.6", "--hold", "50", "--url", "fake://twin", "--preset", "drone");

        Assert.True(result.Exit == 0, result.Error);
        Assert.Equal("Sent lift = 0.6, held 50 ms", result.Output.Trim());
        Assert.Equal([0.6, 0.0], _target.Values());
    }

    [Fact]
    public async Task Fly_WithoutASession_FollowsTheRouteUntilItIsDone()
    {
        // The rover stands on the waypoint: the route is done at the first position.
        _plugin.Report("""{"Lat":47.0508983,"Lon":8.31}""");

        var result = await Run("fly", "--to", "47.0508983,8.31", "--url", "fake://twin", "--preset", "rover");

        Assert.True(result.Exit == 0, result.Output + result.Error);
        Assert.Contains("map flying", result.Output, StringComparison.Ordinal);
        Assert.Contains("map done", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fly_ACockpitWithoutARoute_OrABadCoordinate_IsRefusedWithWhy()
    {
        var noRoute = await Run("fly", "--to", "47.05,8.31", "--url", "fake://twin", "--preset", "drone");
        Assert.Equal(1, noRoute.Exit);
        Assert.Contains("no element with a route", noRoute.Error, StringComparison.Ordinal);

        var bad = await Run("fly", "--to", "47.05", "--url", "fake://twin", "--preset", "rover");
        Assert.Equal(1, bad.Exit);
        Assert.Contains("no LAT,LON", bad.Error, StringComparison.Ordinal);
    }

    // Keys move the picked binding a tenth of its range a press; leaving sends neutral.
    [Fact]
    public async Task Operate_KeysMoveTheBindings_AndLeavingSendsNeutral()
    {
        var result = await Run(new Keys(ConsoleKey.D1, ConsoleKey.UpArrow, ConsoleKey.UpArrow, ConsoleKey.Q),
            "operate", "--url", "fake://twin", "--preset", "drone");

        Assert.True(result.Exit == 0, result.Output + result.Error);
        Assert.Contains("lift = 0.2", result.Output, StringComparison.Ordinal);
        Assert.Contains("lift = 0.4", result.Output, StringComparison.Ordinal);
        Assert.EndsWith("Closed.", result.Output.TrimEnd(), StringComparison.Ordinal);
        // The server sends the newest value per binding, so 0.2 may be overtaken; 0.4 and the neutral are not.
        Assert.Equal(0.4, _target.Values()[^2]);
        Assert.Equal(0.0, _target.Values()[^1]);
    }

    [Fact]
    public async Task State_WithoutASession_ReadsEachFeedOnce()
    {
        _plugin.Report("""{"Lat":47.05,"Lon":8.31}""");

        var result = await Run("state", "--url", "fake://twin", "--preset", "rover");

        Assert.True(result.Exit == 0, result.Error);
        Assert.Contains("Target: reachable", result.Output, StringComparison.Ordinal);
        Assert.Contains("map.latitude: 47.05", result.Output, StringComparison.Ordinal);
        Assert.Contains("map.longitude: 8.31", result.Output, StringComparison.Ordinal);
    }
}
