// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using Kuestenlogik.Bowire.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Microsoft.Extensions.Hosting;

namespace Kuestenlogik.Bowire.Tests.Hosting;

/// <summary>
/// #1114 — a host Bowire builds does not watch its configuration files: the
/// watcher covered the working directory with everything below it, and a
/// start from the home directory spent minutes walking it.
/// </summary>
public sealed class BowireHostArgsTests
{
    private static IEnumerable<JsonConfigurationSource> JsonSources(ConfigurationManager configuration)
        => configuration.Sources.OfType<JsonConfigurationSource>();

    [Fact]
    public void A_Web_Host_Built_With_Them_Reads_Appsettings_Without_Watching()
    {
        var builder = WebApplication.CreateBuilder(BowireHostArgs.With());

        var sources = JsonSources(builder.Configuration).ToList();
        Assert.NotEmpty(sources);
        Assert.All(sources, source => Assert.False(source.ReloadOnChange));
    }

    [Fact]
    public void A_Generic_Host_Built_With_Them_Does_Not_Watch_Either()
    {
        var builder = Host.CreateApplicationBuilder(BowireHostArgs.With());

        Assert.All(JsonSources(builder.Configuration), source => Assert.False(source.ReloadOnChange));
    }

    [Fact]
    public void Without_Them_The_Host_Would_Watch()
    {
        // The default this guards against, so a framework change that drops
        // the watcher shows up here rather than going unnoticed.
        var builder = WebApplication.CreateBuilder();

        Assert.Contains(JsonSources(builder.Configuration), source => source.ReloadOnChange);
    }

    [Fact]
    public void The_Callers_Arguments_Come_First()
        => Assert.Equal(["--port", "5080", BowireHostArgs.NoConfigReload], BowireHostArgs.With("--port", "5080"));
}
