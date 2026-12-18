// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.CommandLine;
using Kuestenlogik.Bowire.Cli;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>
/// #1225: <c>bowire control</c>, the control panel without the panel. Each
/// subcommand is one or a few control rpcs, called through a running host
/// (<c>--host</c>) or the control services this process starts with its plugins.
/// With <c>--session</c> a command works on a session the host holds (#1224) and
/// leaves it open; without, <c>set</c> and <c>fly</c> hold an operation for as
/// long as they run, its heartbeat holding the dead man.
/// </summary>
public sealed class ControlCliCommand : IBowireCliCommand
{
    private readonly Func<IConfiguration?, IControlHosts> _hosts;
    private readonly IControlKeys? _keys;

    /// <summary>The command the CLI's assembly scan creates.</summary>
    public ControlCliCommand() : this(cfg => new ControlHosts(cfg))
    {
    }

    /// <param name="hosts">Where the commands find a host.</param>
    /// <param name="keys">The keys operate reads; null: the terminal's.</param>
    internal ControlCliCommand(Func<IConfiguration?, IControlHosts> hosts, IControlKeys? keys = null)
    {
        _hosts = hosts;
        _keys = keys;
    }

    /// <inheritdoc/>
    public string Id => "control";

    /// <inheritdoc/>
    public Command Build() => Build(null);

    /// <inheritdoc/>
    public Command Build(IConfiguration? configuration)
    {
        var o = new Options(configuration);
        var control = new Command("control", BowireLocale.T("cli.control.command"));

        var check = Sub("check", BowireLocale.T("cli.control.check.command"), o.Target, o.Source);
        check.SetAction((pr, ct) => Run(pr, configuration, (c, ct2) => c.CheckAsync(o.Read(pr), ct2), ct));
        control.Add(check);

        var open = Sub("open", BowireLocale.T("cli.control.open.command"), o.Target, o.Source);
        open.SetAction((pr, ct) => Run(pr, configuration, (c, ct2) => c.OpenAsync(o.Read(pr), ct2), ct));
        control.Add(open);

        var takeOver = new Option<bool>("--take-over") { Description = BowireLocale.T("cli.control.take-over") };
        var take = Sub("take", BowireLocale.T("cli.control.take.command"), o.Target, o.SessionOnly);
        take.Add(takeOver);
        take.SetAction((pr, ct) => Run(pr, configuration, (c, ct2) => c.TakeAsync(o.Read(pr), pr.GetValue(takeOver), ct2), ct));
        control.Add(take);

        var binding = new Argument<string>("binding") { Description = BowireLocale.T("cli.control.set.binding") };
        // Text, read with a point for decimals whatever the culture: "0.6" must not read as 6.
        var value = new Argument<string>("value") { Description = BowireLocale.T("cli.control.set.value") };
        var hold = new Option<int>("--hold") { Description = BowireLocale.T("cli.control.set.hold") };
        var set = Sub("set", BowireLocale.T("cli.control.set.command"), o.Target, o.Source, o.SessionOnly);
        set.Add(binding);
        set.Add(value);
        set.Add(hold);
        set.SetAction((pr, ct) => Run(pr, configuration,
            (c, ct2) => c.SetAsync(o.Read(pr), pr.GetValue(binding)!, pr.GetValue(value)!, pr.GetValue(hold), ct2), ct));
        control.Add(set);

        var to = new Option<string[]>("--to")
        {
            Description = BowireLocale.T("cli.control.fly.to"),
            Required = true,
            AllowMultipleArgumentsPerToken = false,
        };
        var element = new Option<string?>("--element") { Description = BowireLocale.T("cli.control.element") };
        var fly = Sub("fly", BowireLocale.T("cli.control.fly.command"), o.Target, o.Source, o.SessionOnly);
        fly.Add(to);
        fly.Add(element);
        fly.SetAction((pr, ct) => Run(pr, configuration,
            (c, ct2) => c.FlyAsync(o.Read(pr), pr.GetValue(to) ?? [], pr.GetValue(element), ct2), ct));
        control.Add(fly);

        foreach (var (name, description, act) in new (string, string, Func<ControlCommands, Options.Values, string?, CancellationToken, Task<int>>)[]
                 {
                     ("pause", BowireLocale.T("cli.control.pause.command"), (c, v, _, ct2) => c.PauseAsync(v, ct2)),
                     ("resume", BowireLocale.T("cli.control.resume.command"), (c, v, _, ct2) => c.ResumeAsync(v, ct2)),
                     ("abort", BowireLocale.T("cli.control.abort.command"), (c, v, e, ct2) => c.AbortAsync(v, e, ct2)),
                     ("release", BowireLocale.T("cli.control.release.command"), (c, v, _, ct2) => c.ReleaseAsync(v, ct2)),
                     ("close", BowireLocale.T("cli.control.close.command"), (c, v, _, ct2) => c.CloseAsync(v, ct2)),
                 })
        {
            var command = Sub(name, description, o.Target, o.SessionOnly);
            var abortElement = new Option<string?>("--element") { Description = BowireLocale.T("cli.control.element") };
            if (name == "abort") command.Add(abortElement);
            command.SetAction((pr, ct) => Run(pr, configuration, (c, ct2) => act(c, o.Read(pr), pr.GetValue(abortElement), ct2), ct));
            control.Add(command);
        }

        var operate = Sub("operate", BowireLocale.T("cli.control.operate.command"), o.Target, o.Source);
        operate.SetAction((pr, ct) => Run(pr, configuration, (c, ct2) => c.OperateAsync(o.Read(pr), ct2), ct));
        control.Add(operate);

        var state = Sub("state", BowireLocale.T("cli.control.state.command"), o.Target, o.Source, o.SessionOnly);
        state.SetAction((pr, ct) => Run(pr, configuration, (c, ct2) => c.StateAsync(o.Read(pr), ct2), ct));
        control.Add(state);

        return control;
    }

    private static Command Sub(string name, string description, params Option[][] groups)
    {
        var command = new Command(name, description);
        foreach (var option in groups.SelectMany(g => g).Distinct()) command.Add(option);
        return command;
    }

    private async Task<int> Run(ParseResult pr, IConfiguration? configuration,
        Func<ControlCommands, CancellationToken, Task<int>> act, CancellationToken ct)
    {
        var output = pr.InvocationConfiguration.Output;
        var error = pr.InvocationConfiguration.Error;
        try
        {
            return await act(new ControlCommands(_hosts(configuration), configuration, output, error, _keys), ct).ConfigureAwait(false);
        }
        catch (ControlCliException ex)
        {
            await error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
    }

    /// <summary>The options the subcommands share, each with its configuration key.</summary>
    internal sealed class Options
    {
        private readonly Option<string?> _host;
        private readonly Option<string?> _url;
        private readonly Option<string?> _protocol;
        private readonly Option<string?> _cockpit;
        private readonly Option<string?> _preset;
        private readonly Option<string?> _workspace;
        private readonly Option<string?> _session;
        private readonly Option<bool> _json;
        private readonly Option<string?> _token;

        public Options(IConfiguration? cfg)
        {
            _host = new Option<string?>("--host")
            {
                Description = BowireLocale.T("cli.control.host"),
                DefaultValueFactory = _ => cfg?["Bowire:Control:Host"],
            };
            _url = new Option<string?>("--url", "-u")
            {
                Description = BowireLocale.T("cli.control.url"),
                DefaultValueFactory = _ => cfg?["Bowire:ServerUrl"],
            };
            _protocol = new Option<string?>("--protocol") { Description = BowireLocale.T("cli.control.protocol") };
            _cockpit = new Option<string?>("--cockpit") { Description = BowireLocale.T("cli.control.cockpit") };
            _preset = new Option<string?>("--preset") { Description = BowireLocale.T("cli.control.preset") };
            _workspace = new Option<string?>("--workspace") { Description = BowireLocale.T("cli.control.workspace") };
            _session = new Option<string?>("--session")
            {
                Description = BowireLocale.T("cli.control.session"),
                DefaultValueFactory = _ => cfg?["Bowire:Control:Session"],
            };
            _json = new Option<bool>("--json") { Description = BowireLocale.T("cli.control.json") };
            // #1229: a secret reference only; the configured Bowire:Control:Token applies without it.
            _token = new Option<string?>("--token") { Description = BowireLocale.T("cli.control.token") };
            Target = [_host, _token, _json];
            Source = [_url, _protocol, _cockpit, _preset, _workspace];
            SessionOnly = [_session];
        }

        /// <summary>Which host, and how to answer.</summary>
        public Option[] Target { get; }

        /// <summary>What to fly: the target server and the cockpit or preset.</summary>
        public Option[] Source { get; }

        public Option[] SessionOnly { get; }

        public Values Read(ParseResult pr) => new(
            pr.GetValue(_host), pr.GetValue(_url), pr.GetValue(_protocol), pr.GetValue(_cockpit), pr.GetValue(_preset),
            pr.GetValue(_workspace), pr.GetValue(_session), pr.GetValue(_json), pr.GetValue(_token));

        internal sealed record Values(string? Host, string? ServerUrl, string? Protocol, string? Cockpit, string? Preset,
            string? Workspace, string? Session, bool Json, string? Token = null);
    }
}
