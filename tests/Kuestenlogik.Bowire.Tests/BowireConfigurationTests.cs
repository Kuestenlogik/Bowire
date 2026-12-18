// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;
using Kuestenlogik.Bowire.App.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kuestenlogik.Bowire.Tests;

/// <summary>
/// Guards the bootstrap <see cref="IConfiguration"/> pipeline the CLI
/// uses before <c>WebApplication.CreateBuilder</c> runs: same source
/// priority, same keys reach plugin loading, appsettings.json support,
/// and the <c>--plugin-dir</c> / <c>BOWIRE_PLUGIN_DIR</c> translation.
/// </summary>
// Shared CWD lock with every other config-tests class — all three
// flip Directory.SetCurrentDirectory to isolate their appsettings.json
// fixture, so xUnit must serialise them to avoid cross-class races.
// See CwdSerialisedCollectionDefinition.cs for the matching
// DisableParallelization = true definition.
[Collection("CwdSerialised")]
public sealed class BowireConfigurationTests : IDisposable
{
    private readonly string _cwdBackup;
    private readonly string _tempDir;
    private readonly string? _envBackup;

    public BowireConfigurationTests()
    {
        _cwdBackup = Directory.GetCurrentDirectory();
        _tempDir = SafePath.Combine(Path.GetTempPath(), "bowire-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        Directory.SetCurrentDirectory(_tempDir);

        _envBackup = Environment.GetEnvironmentVariable("BOWIRE_PLUGIN_DIR");
        Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR", null);
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_cwdBackup);
        Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR", _envBackup);
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* best-effort */ }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void NoSources_PluginDirIsNull()
    {
        var config = BowireConfiguration.Build([]);
        Assert.Null(BowireConfiguration.PluginDir(config));
    }

    [Fact]
    public void CliFlag_DashedName_BindsToConfigKey()
    {
        var config = BowireConfiguration.Build(["--plugin-dir", "/tmp/my-plugins"]);
        var dir = BowireConfiguration.PluginDir(config);
        Assert.Equal(Path.GetFullPath("/tmp/my-plugins"), dir);
    }

    [Fact]
    public void Network_Flags_Bind_To_The_Network_Section()
    {
        // #680 - BowireNetworkPolicy reads Bowire:Network:*; the flags have to land there.
        var config = BowireConfiguration.Build(
            ["--proxy-url", "http://proxy.corp:3128", "--no-proxy", ".corp.local", "--ca-bundle", "/etc/ssl/corp.pem"]);
        Assert.Equal("http://proxy.corp:3128", config["Bowire:Network:ProxyUrl"]);
        Assert.Equal(".corp.local", config["Bowire:Network:NoProxy"]);
        Assert.Equal("/etc/ssl/corp.pem", config["Bowire:Network:CaBundle"]);
    }

    [Theory]
    // #1235 - a switch the bootstrap pass does not know, without a value, used
    // to take the next flag as its value; the order of the flags decided.
    [InlineData("mcp serve --allow-arbitrary-urls --plugin-dir /tmp/p1235")]
    [InlineData("mcp serve --plugin-dir /tmp/p1235 --allow-arbitrary-urls")]
    [InlineData("mcp serve --no-confirm --allow-invoke --plugin-dir /tmp/p1235")]
    [InlineData("mcp serve --bind stdio --allow-arbitrary-urls --plugin-dir /tmp/p1235 --no-confirm")]
    [InlineData("--plugin-dir /tmp/p1235 mcp serve --allow-arbitrary-urls")]
    public void PluginDir_Is_Read_Whatever_The_Order_Of_The_Flags(string commandLine)
    {
        var config = BowireConfiguration.Build(commandLine.Split(' '));
        Assert.Equal(Path.GetFullPath("/tmp/p1235"), BowireConfiguration.PluginDir(config));
    }

    [Fact]
    public void Network_Flags_Are_Read_After_A_Switch_Without_A_Value()
    {
        var config = BowireConfiguration.Build(
            ["mcp", "serve", "--allow-arbitrary-urls", "--proxy-url", "http://proxy.corp:3128",
             "--no-confirm", "--ca-bundle", "/etc/ssl/corp.pem"]);
        Assert.Equal("http://proxy.corp:3128", config["Bowire:Network:ProxyUrl"]);
        Assert.Equal("/etc/ssl/corp.pem", config["Bowire:Network:CaBundle"]);
    }

    [Fact]
    public void A_Switch_With_A_Value_Keeps_It_And_A_Negative_Number_Is_A_Value()
    {
        // An unknown switch followed by a value is a pair; a negative number
        // after a switch is its value, not a switch of its own.
        var config = BowireConfiguration.Build(
            ["mock", "--recording", "r.json", "--loop-interval-ms", "-1", "--plugin-dir", "/tmp/p1235"]);
        Assert.Equal("r.json", config["recording"]);
        Assert.Equal("-1", config["Bowire:_LoopIntervalMs"]);
        Assert.Equal(Path.GetFullPath("/tmp/p1235"), BowireConfiguration.PluginDir(config));
    }

    [Fact]
    public void ExpandKnownBooleanFlags_Gives_Every_Bare_Switch_An_Explicit_Value()
    {
        string[] args = ["--allow-arbitrary-urls", "--catalogue-provider", "local", "--no-browser"];
        Assert.Equal(
            ["--allow-arbitrary-urls", "true", "--catalogue-provider", "local", "--no-browser", "true"],
            BowireConfiguration.ExpandKnownBooleanFlags(args));
    }

    [Fact]
    public void ExpandKnownBooleanFlags_Leaves_A_Line_Without_Bare_Switches_As_It_Is()
    {
        string[] args = ["--plugin-dir", "/x", "list", "http://localhost"];
        Assert.Same(args, BowireConfiguration.ExpandKnownBooleanFlags(args));
    }

    [Fact]
    public void CliFlag_EqualsForm_Works()
    {
        var config = BowireConfiguration.Build(["--plugin-dir=/tmp/plugins-eq"]);
        var dir = BowireConfiguration.PluginDir(config);
        Assert.Equal(Path.GetFullPath("/tmp/plugins-eq"), dir);
    }

    [Fact]
    public void LegacyEnvVar_BindsToConfigKey()
    {
        var expected = SafePath.Combine(_tempDir, "env-plugins");
        Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR", expected);
        try
        {
            var config = BowireConfiguration.Build([]);
            var dir = BowireConfiguration.PluginDir(config);
            Assert.Equal(Path.GetFullPath(expected), dir);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR", null);
        }
    }

    [Fact]
    public void AppSettings_Json_ProvidesDefault()
    {
        File.WriteAllText(SafePath.Combine(_tempDir, "appsettings.json"),
            """{ "Bowire": { "PluginDir": "from-appsettings" } }""");

        var config = BowireConfiguration.Build([]);
        Assert.Equal(Path.GetFullPath("from-appsettings"),
            BowireConfiguration.PluginDir(config));
    }

    [Fact]
    public void CliFlag_Overrides_EnvVar_Overrides_AppSettings()
    {
        // appsettings.json → env → CLI: CLI wins.
        File.WriteAllText(SafePath.Combine(_tempDir, "appsettings.json"),
            """{ "Bowire": { "PluginDir": "from-json" } }""");
        Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR",
            SafePath.Combine(_tempDir, "from-env"));

        try
        {
            // With only JSON + env set, env wins.
            var envOnly = BowireConfiguration.Build([]);
            Assert.Equal(Path.GetFullPath(SafePath.Combine(_tempDir, "from-env")),
                BowireConfiguration.PluginDir(envOnly));

            // Add a CLI flag: CLI wins over env and over JSON.
            var cliOverrides = BowireConfiguration.Build(
                ["--plugin-dir", SafePath.Combine(_tempDir, "from-cli")]);
            Assert.Equal(Path.GetFullPath(SafePath.Combine(_tempDir, "from-cli")),
                BowireConfiguration.PluginDir(cliOverrides));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BOWIRE_PLUGIN_DIR", null);
        }
    }

    [Fact]
    public void PerPluginSection_AvailableUnderBowirePlugins()
    {
        // Verifies the documented config convention — plugins bind their
        // section via IConfiguration.GetSection("Bowire:Plugins:<name>").
        File.WriteAllText(SafePath.Combine(_tempDir, "appsettings.json"),
            """
            {
              "Bowire": {
                "Plugins": {
                  "Mqtt": { "BrokerPort": 1883, "Topic": "sensors/#" }
                }
              }
            }
            """);

        var config = BowireConfiguration.Build([]);
        var mqtt = config.GetSection("Bowire:Plugins:Mqtt");

        Assert.Equal("1883", mqtt["BrokerPort"]);
        Assert.Equal("sensors/#", mqtt["Topic"]);
    }

    [Fact]
    public void AddBowirePlugins_IConfigurationOverload_NoKey_IsNoOp()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var result = services.AddBowirePlugins(config);
        Assert.Same(services, result);
    }

    [Fact]
    public void BuildBrowserUiOptions_RepeatedDisablePluginCommaSeparated_MergesIntoList()
    {
        // Both forms — repeated --disable-plugin and a single
        // comma-separated value — drop into DisabledPlugins without
        // duplicates.
        var config = new ConfigurationBuilder().Build();
        var options = BowireConfiguration.BuildBrowserUiOptions(
            config,
            ["--disable-plugin", "grpc",
             "--disable-plugin=signalr,mqtt",
             "--disable-plugin", "GRPC"]); // dup, case-insensitive

        Assert.Equal(3, options.DisabledPlugins.Count);
        Assert.Contains("grpc", options.DisabledPlugins, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("signalr", options.DisabledPlugins, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("mqtt", options.DisabledPlugins, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildBrowserUiOptions_UrlEqualsForm_AndShortFlag_PopulateServerUrls()
    {
        // -u=, --url=, and -u <value> all feed ExtractRepeatedUrls.
        var config = new ConfigurationBuilder().Build();
        var options = BowireConfiguration.BuildBrowserUiOptions(
            config,
            ["-u=http://a.local",
             "--url=http://b.local",
             "-u", "http://c.local"]);

        Assert.Equal(3, options.ServerUrls.Count);
        Assert.Equal("http://a.local", options.ServerUrls[0]);
        Assert.Equal("http://b.local", options.ServerUrls[1]);
        Assert.Equal("http://c.local", options.ServerUrls[2]);
        Assert.True(options.LockServerUrl);
    }

    [Fact]
    public void BuildBrowserUiOptions_AllowedServerUrls_MergeConfigAndRepeatedFlag()
    {
        // Bowire:AllowedServerUrls from config plus --allowed-server-url
        // (repeated, '=' form and comma-separated), de-duplicated
        // case-insensitively — the list BrowserUiHost forwards into
        // BowireOptions.AllowedServerUrls for server-side enforcement.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bowire:AllowedServerUrls:0"] = "https://a.local",
            })
            .Build();
        var options = BowireConfiguration.BuildBrowserUiOptions(
            config,
            ["--allowed-server-url", "https://b.local,https://c.local",
             "--allowed-server-url=HTTPS://A.LOCAL"]);

        Assert.Equal("https://a.local,https://b.local,https://c.local", string.Join(',', options.AllowedServerUrls));
        // An allowlist alone does not lock the UI.
        Assert.False(options.LockServerUrl);
    }

    [Fact]
    public void BuildBrowserUiOptions_AllowedAuthUrls_MergeConfigAndRepeatedFlag()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bowire:AllowedAuthUrls:0"] = "https://login.local/realms/a",
            })
            .Build();
        var options = BowireConfiguration.BuildBrowserUiOptions(
            config,
            ["--allowed-auth-url", "https://idp-b.local,https://idp-c.local",
             "--allowed-auth-url=HTTPS://LOGIN.LOCAL/realms/a"]);

        Assert.Equal("https://login.local/realms/a,https://idp-b.local,https://idp-c.local", string.Join(',', options.AllowedAuthUrls));
        // Auth URLs never widen the server-target list.
        Assert.Empty(options.AllowedServerUrls);
    }

    [Fact]
    public void AddBowirePlugins_IConfigurationOverload_UsesBoundPluginDir()
    {
        // An empty but valid directory — the extension is a no-op since
        // there are no DLLs, but it must NOT throw on a configured path.
        var configDir = SafePath.Combine(_tempDir, "plugins");
        Directory.CreateDirectory(configDir);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Bowire:PluginDir"] = configDir
            })
            .Build();

        var services = new ServiceCollection();
        var result = services.AddBowirePlugins(config);
        Assert.Same(services, result);
    }
}
