// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Kuestenlogik.Bowire.Control.V1;
using Microsoft.Extensions.Configuration;

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>#1225: what each <c>bowire control</c> subcommand does.</summary>
internal sealed class ControlCommands(IControlHosts hosts, IConfiguration? configuration, TextWriter output, TextWriter error, IControlKeys? keys = null)
{
    private static readonly string[] s_routeEnds = ["done", "stopped", "lost", "refused", "autonomous"];
    private ControlOptions Settings => configuration?.GetSection(ControlOptions.Section).Get<ControlOptions>() ?? new ControlOptions();

    // ---- check

    public async Task<int> CheckAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
    {
        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        var source = await ResolveAsync(host.Client, v, ct).ConfigureAwait(false);
        var request = new CheckCockpitRequest { ServerUrl = v.ServerUrl ?? "", Protocol = v.Protocol ?? "" };
        request.Bindings.AddRange(source.Bindings);
        request.Feeds.AddRange(source.Feeds);
        var rows = new List<ControlCheck>();
        do
        {
            var page = await host.Client.CheckAsync(request, ct).ConfigureAwait(false);
            rows.AddRange(page.Checks);
            request.PageToken = page.NextPageToken;
        }
        while (request.PageToken.Length > 0);

        if (v.Json)
        {
            var all = new CheckCockpitResponse();
            all.Checks.AddRange(rows);
            await output.WriteLineAsync(JsonFormatter.Default.Format(all)).ConfigureAwait(false);
        }
        else
        {
            foreach (var row in rows)
            {
                var line = $"[{row.State}] {row.Kind} {row.Subject}";
                if (row.Reason.Length > 0) line += ": " + row.Reason;
                await output.WriteLineAsync(line).ConfigureAwait(false);
            }
        }
        return rows.Any(r => r.State == "problem") ? ControlCliExit.Refused : ControlCliExit.Ok;
    }

    // ---- server-held sessions

    public async Task<int> OpenAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
    {
        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        if (!host.Held)
            throw new ControlCliException("A session lives on a host: name it with --host, or use set and fly without a session.");
        var request = new OpenSessionRequest { ServerUrl = v.ServerUrl ?? "", Protocol = v.Protocol ?? "", WorkspaceId = v.Workspace ?? "" };
        var (cockpit, preset) = await NamedSourceAsync(host.Client, v, ct).ConfigureAwait(false);
        if (cockpit is not null) request.Cockpit = cockpit;
        else (request.PresetPluginId, request.PresetId) = SplitPreset(preset!);
        var session = await host.Client.OpenSessionAsync(request, ct).ConfigureAwait(false);
        if (v.Json) await output.WriteLineAsync(JsonFormatter.Default.Format(session)).ConfigureAwait(false);
        else await output.WriteLineAsync(session.SessionId).ConfigureAwait(false);
        return ControlCliExit.Ok;
    }

    public Task<int> TakeAsync(ControlCliCommand.Options.Values v, bool takeOver, CancellationToken ct) => OnSessionAsync(v, async (client, id) =>
    {
        var take = await client.TakeSessionAsync(id, takeOver, ct).ConfigureAwait(false);
        if (v.Json) await output.WriteLineAsync(JsonFormatter.Default.Format(take)).ConfigureAwait(false);
        else await output.WriteLineAsync(take.Taken ? "Taken." : $"Refused: {take.Reason}{(take.Held ? " (held; an administrator may --take-over)" : "")}").ConfigureAwait(false);
        return take.Taken ? ControlCliExit.Ok : ControlCliExit.Refused;
    }, ct);

    public Task<int> ReleaseAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
        => OnSessionAsync(v, async (client, id) => await ShowAsync(v, await client.ReleaseSessionAsync(id, ct).ConfigureAwait(false)).ConfigureAwait(false), ct);

    public Task<int> PauseAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
        => OnSessionAsync(v, async (client, id) => await ShowAsync(v, await client.PauseSessionAsync(id, ct).ConfigureAwait(false)).ConfigureAwait(false), ct);

    public Task<int> ResumeAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
        => OnSessionAsync(v, async (client, id) => await ShowAsync(v, await client.ResumeSessionAsync(id, ct).ConfigureAwait(false)).ConfigureAwait(false), ct);

    public Task<int> AbortAsync(ControlCliCommand.Options.Values v, string? element, CancellationToken ct)
        => OnSessionAsync(v, async (client, id) => await ShowAsync(v, await client.AbortSessionAsync(id, element, ct).ConfigureAwait(false)).ConfigureAwait(false), ct);

    public Task<int> CloseAsync(ControlCliCommand.Options.Values v, CancellationToken ct) => OnSessionAsync(v, async (client, id) =>
    {
        await client.CloseSessionAsync(id, ct).ConfigureAwait(false);
        if (!v.Json) await output.WriteLineAsync("Closed.").ConfigureAwait(false);
        return ControlCliExit.Ok;
    }, ct);

    // ---- set, fly, state: on a session, or held by this process

    public async Task<int> SetAsync(ControlCliCommand.Options.Values v, string bindingId, string valueText, int holdMs, CancellationToken ct)
    {
        if (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
            throw new ControlCliException($"'{valueText}' is no number (a point for decimals).");
        if (holdMs < 0) throw new ControlCliException($"--hold ({holdMs}) must not be negative.");
        if (!string.IsNullOrEmpty(v.Session))
        {
            return await OnSessionAsync(v, async (client, id) =>
            {
                var set = await client.SetSessionAsync(id, bindingId, value, holdMs, ct).ConfigureAwait(false);
                if (v.Json) await output.WriteLineAsync(JsonFormatter.Default.Format(set)).ConfigureAwait(false);
                else await output.WriteLineAsync(set.Sent ? Sent(bindingId, set.Value, set.HoldMs) : $"Not sent: {set.Reason}").ConfigureAwait(false);
                return set.Sent ? ControlCliExit.Ok : ControlCliExit.Refused;
            }, ct).ConfigureAwait(false);
        }

        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        var source = await ResolveAsync(host.Client, v, ct).ConfigureAwait(false);
        var binding = source.Bindings.FirstOrDefault(b => b.Id == bindingId)
            ?? throw new ControlCliException($"No binding '{bindingId}' in {source.Label}: {string.Join(", ", source.Bindings.Select(b => b.Id))}.");
        await using var operation = await OperateAsync(host.Client, v, source, ct).ConfigureAwait(false);
        await operation.SendAsync(new OperateClientMessage { Input = new OperateInput { BindingId = bindingId, Value = value } }, ct).ConfigureAwait(false);
        var answer = await operation.NextAsync(m => (m.KindCase == OperateServerMessage.KindOneofCase.Sent && m.Sent.BindingId == bindingId)
            || (m.KindCase == OperateServerMessage.KindOneofCase.Rejected && m.Rejected.BindingId == bindingId), ct).ConfigureAwait(false);
        if (answer.KindCase == OperateServerMessage.KindOneofCase.Rejected)
        {
            await operation.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await output.WriteLineAsync($"Rejected: {answer.Rejected.Message}").ConfigureAwait(false);
            return ControlCliExit.Refused;
        }
        var clamped = Math.Clamp(value, binding.Min, binding.Max);
        var hold = binding.DeadMan ? (holdMs == 0 ? Settings.MaxHoldMs : Math.Min(holdMs, Settings.MaxHoldMs)) : 0;
        await output.WriteLineAsync(Sent(bindingId, clamped, hold)).ConfigureAwait(false);
        try
        {
            // The hold asked for: the operation's heartbeat keeps the value until then.
            if (hold > 0) await Task.Delay(hold, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped early: closing sends neutral now.
        }
        await operation.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        return ControlCliExit.Ok;
    }

    public async Task<int> FlyAsync(ControlCliCommand.Options.Values v, IReadOnlyList<string> to, string? elementId, CancellationToken ct)
    {
        var waypoints = to.Select(Waypoint).ToList();
        if (!string.IsNullOrEmpty(v.Session))
        {
            return await OnSessionAsync(v, async (client, id) =>
            {
                var request = new FlySessionRequest { Element = elementId ?? "" };
                request.Waypoints.AddRange(waypoints);
                var session = await client.FlySessionAsync(id, request, ct).ConfigureAwait(false);
                await ShowAsync(v, session).ConfigureAwait(false);
                return session.Route is { State: "refused" } ? ControlCliExit.Refused : ControlCliExit.Ok;
            }, ct).ConfigureAwait(false);
        }

        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        var source = await ResolveAsync(host.Client, v, ct).ConfigureAwait(false);
        var (element, problem) = RouteFeeds.Element(source.Elements, elementId);
        if (element is null) throw new ControlCliException(problem!);
        await using var operation = await OperateAsync(host.Client, v, source, ct).ConfigureAwait(false);
        await operation.SendAsync(new OperateClientMessage { Fly = RouteFeeds.Fly(element, source.Feeds, waypoints, null) }, ct).ConfigureAwait(false);

        OperateRoute? last = null;
        try
        {
            while (true)
            {
                var route = (await operation.NextAsync(m => m.KindCase == OperateServerMessage.KindOneofCase.Route, ct, Report).ConfigureAwait(false)).Route;
                if (last is null || route.State != last.State || route.Active != last.Active)
                    await output.WriteLineAsync(Describe(route)).ConfigureAwait(false);
                last = route;
                if (s_routeEnds.Contains(route.State)) break;
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C: stop the route before letting go.
            await operation.SendAsync(new OperateClientMessage { Abort = new OperateAbort() }, CancellationToken.None).ConfigureAwait(false);
            await output.WriteLineAsync("Aborted.").ConfigureAwait(false);
        }
        await operation.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        return last is { State: "done" } ? ControlCliExit.Ok : ControlCliExit.Refused;
    }

    public async Task<int> StateAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(v.Session))
            return await OnSessionAsync(v, async (client, id) => await ShowAsync(v, await client.GetSessionAsync(id, ct).ConfigureAwait(false)).ConfigureAwait(false), ct).ConfigureAwait(false);

        // Without a session: a watch, until every feed has read a value or the check's feed timeout passes.
        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        var source = await ResolveAsync(host.Client, v, ct).ConfigureAwait(false);
        var watch = new WatchRequest { ServerUrl = v.ServerUrl ?? "", Protocol = v.Protocol ?? "" };
        var read = source.Feeds.Where(f => f.Derive.Length == 0).ToList();
        watch.Feeds.AddRange(read);
        watch.Services.AddRange(source.Bindings.Select(b => b.Service).Concat(read.Select(f => f.Service)).Where(s => s.Length > 0).Distinct());
        var readings = new Dictionary<string, string>(StringComparer.Ordinal);
        ControlReachability? reachability = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Settings.CheckFeedTimeoutMs);
        try
        {
            await foreach (var e in host.Client.WatchAsync(watch, deadline.Token).ConfigureAwait(false))
            {
                if (e.KindCase == WatchEvent.KindOneofCase.Reachability) reachability = e.Reachability;
                if (e.KindCase == WatchEvent.KindOneofCase.Ended)
                {
                    foreach (var id in e.Ended.FeedIds) readings.TryAdd(id, e.Ended.Message.Length > 0 ? "ended: " + e.Ended.Message : "the stream ended");
                }
                if (e.KindCase == WatchEvent.KindOneofCase.Message)
                {
                    var root = e.Message.Error.Length > 0 ? null : JsonNode.Parse(e.Message.Data);
                    foreach (var feed in read.Where(f => e.Message.FeedIds.Contains(f.Id) && !readings.ContainsKey(f.Id) && FeedPath.Matches(root, f.Match)))
                    {
                        if (FeedPath.TryRead(root, feed.ValuePath, out var value)) readings[feed.Id] = FeedPath.Text(value);
                    }
                }
                if (reachability is not null && read.All(f => readings.ContainsKey(f.Id))) break;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The feed timeout: what was read is the answer.
        }

        await output.WriteLineAsync($"Target: {reachability?.Target ?? "unknown"}{(reachability is { Reason.Length: > 0 } ? " (" + reachability.Reason + ")" : "")}").ConfigureAwait(false);
        foreach (var feed in source.Feeds)
        {
            var text = feed.Derive.Length > 0 ? $"not computed here ({feed.Derive})"
                : readings.TryGetValue(feed.Id, out var r) ? r : $"nothing read within {Settings.CheckFeedTimeoutMs} ms";
            await output.WriteLineAsync($"{Name(feed)}: {text}").ConfigureAwait(false);
        }
        return ControlCliExit.Ok;
    }

    // ---- operate: interactive, held while the process runs

    /// <summary>
    /// Keys move the bindings in steps of a tenth of their range: a terminal
    /// reports no key let go, so nothing springs back. 1–9 pick a binding, ↑/↓
    /// (or +/-) move it, 0 sets it neutral, space releases (neutral on the
    /// dead-man bindings, control kept), t takes control again, q or Esc closes.
    /// </summary>
    public async Task<int> OperateAsync(ControlCliCommand.Options.Values v, CancellationToken ct)
    {
        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        var source = await ResolveAsync(host.Client, v, ct).ConfigureAwait(false);
        if (source.Bindings.Count == 0) throw new ControlCliException($"{source.Label} has no bindings to operate.");
        var bindings = source.Bindings.Take(9).ToList();
        var values = bindings.ToDictionary(b => b.Id, b => b.Neutral, StringComparer.Ordinal);
        await using var operation = await OperateAsync(host.Client, v, source, ct).ConfigureAwait(false);

        await output.WriteLineAsync($"In control of {source.Label}. 1-{bindings.Count} pick, Up/Down move, 0 neutral, Space release, t take, q quit.").ConfigureAwait(false);
        for (var i = 0; i < bindings.Count; i++)
            await output.WriteLineAsync($"  {i + 1} {bindings[i].Id} ({bindings[i].Input})").ConfigureAwait(false);
        var picked = 0;
        var pump = PumpAsync(operation, bindings, values);
        var input = keys ?? new ConsoleKeys();
        try
        {
            while (await input.ReadAsync(ct).ConfigureAwait(false) is { } key)
            {
                var binding = bindings[picked];
                double? move = null;
                switch (key.Key)
                {
                    case ConsoleKey.Q or ConsoleKey.Escape:
                        return await LetGoAsync().ConfigureAwait(false);
                    case ConsoleKey.UpArrow or ConsoleKey.Add or ConsoleKey.OemPlus:
                        move = Step(binding, values[binding.Id], +1);
                        break;
                    case ConsoleKey.DownArrow or ConsoleKey.Subtract or ConsoleKey.OemMinus:
                        move = Step(binding, values[binding.Id], -1);
                        break;
                    case ConsoleKey.D0 or ConsoleKey.NumPad0:
                        move = binding.Neutral;
                        break;
                    case ConsoleKey.Spacebar:
                        await operation.SendAsync(new OperateClientMessage { Release = new OperateRelease() }, ct).ConfigureAwait(false);
                        break;
                    case ConsoleKey.T:
                        await operation.SendAsync(new OperateClientMessage { Take = new OperateTake() }, ct).ConfigureAwait(false);
                        break;
                    case >= ConsoleKey.D1 and <= ConsoleKey.D9 when key.Key - ConsoleKey.D1 < bindings.Count:
                        picked = key.Key - ConsoleKey.D1;
                        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{bindings[picked].Id} = {values[bindings[picked].Id]}")).ConfigureAwait(false);
                        break;
                }
                if (move is { } next)
                {
                    lock (values) values[binding.Id] = next;
                    await operation.SendAsync(new OperateClientMessage { Input = new OperateInput { BindingId = binding.Id, Value = next } }, ct).ConfigureAwait(false);
                    await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture, $"{binding.Id} = {next}")).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C: let go as q does.
        }
        return await LetGoAsync().ConfigureAwait(false);

        async Task<int> LetGoAsync()
        {
            await operation.CloseAsync(CancellationToken.None).ConfigureAwait(false);
            await pump.ConfigureAwait(false);
            await output.WriteLineAsync("Closed.").ConfigureAwait(false);
            return ControlCliExit.Ok;
        }
    }

    /// <summary>What the operation reports while keys are read; a neutral puts the dead-man bindings back.</summary>
    private async Task PumpAsync(OperateStream operation, IReadOnlyList<ControlBinding> bindings, Dictionary<string, double> values)
    {
        await foreach (var message in operation.Messages.ReadAllAsync().ConfigureAwait(false))
        {
            switch (message.KindCase)
            {
                case OperateServerMessage.KindOneofCase.Done:
                    return;
                case OperateServerMessage.KindOneofCase.Taken:
                    await output.WriteLineAsync("Taken.").ConfigureAwait(false);
                    break;
                case OperateServerMessage.KindOneofCase.TakeRefused:
                    await output.WriteLineAsync($"Refused: {message.TakeRefused.Reason}").ConfigureAwait(false);
                    break;
                case OperateServerMessage.KindOneofCase.Neutralised:
                    lock (values)
                        foreach (var b in bindings.Where(b => b.DeadMan)) values[b.Id] = b.Neutral;
                    var lost = message.Neutralised.Cause != "release";
                    await output.WriteLineAsync($"Neutral ({message.Neutralised.Cause}{(message.Neutralised.By.Length > 0 ? " by " + message.Neutralised.By : "")})"
                        + (lost ? "; press t to take control again." : ".")).ConfigureAwait(false);
                    break;
                default:
                    Report(message);
                    break;
            }
        }
    }

    /// <summary>A tenth of the binding's range up or down, within it.</summary>
    private static double Step(ControlBinding binding, double value, int direction)
        => Math.Round(Math.Clamp(value + direction * (binding.Max - binding.Min) / 10, binding.Min, binding.Max), 6);

    // ---- helpers

    private sealed record Source(string Label, IReadOnlyList<ControlBinding> Bindings, IReadOnlyList<ControlFeed> Feeds, IReadOnlyList<ControlElement> Elements);

    /// <summary>The cockpit or preset named, else the workspace's default.</summary>
    private static async Task<(string? Cockpit, string? Preset)> NamedSourceAsync(ControlClient client, ControlCliCommand.Options.Values v, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(v.Cockpit) && !string.IsNullOrEmpty(v.Preset))
            throw new ControlCliException("Name a cockpit or a preset, not both.");
        if (!string.IsNullOrEmpty(v.Cockpit)) return (v.Cockpit, null);
        if (!string.IsNullOrEmpty(v.Preset)) return (null, v.Preset);
        var fallback = await client.GetDefaultAsync(v.Workspace, ct).ConfigureAwait(false);
        if (fallback.Cockpit.Length > 0) return (fallback.Cockpit, null);
        if (fallback.Preset.Length > 0) return (null, fallback.Preset);
        throw new ControlCliException("Name a cockpit (--cockpit) or a preset (--preset): the workspace has no default.");
    }

    private static async Task<Source> ResolveAsync(ControlClient client, ControlCliCommand.Options.Values v, CancellationToken ct)
    {
        var (cockpit, preset) = await NamedSourceAsync(client, v, ct).ConfigureAwait(false);
        if (cockpit is not null)
        {
            var found = await client.GetCockpitAsync(cockpit, v.Workspace, ct).ConfigureAwait(false);
            return new Source(found.Name, found.Bindings, found.Feeds, found.Elements);
        }
        var (pluginId, presetId) = SplitPreset(preset!);
        string? token = null;
        do
        {
            var page = await client.ListPresetsAsync(token, ct).ConfigureAwait(false);
            var match = page.Presets.FirstOrDefault(p => p.Id == presetId && (pluginId.Length == 0 || p.PluginId == pluginId));
            if (match is not null) return new Source(match.Id, match.Bindings, match.Feeds, match.Elements);
            token = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(token));
        throw new ControlCliException($"No plugin offers the preset '{preset}'.");
    }

    /// <summary>"plugin/id" or "id".</summary>
    private static (string PluginId, string Id) SplitPreset(string preset)
    {
        var slash = preset.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? ("", preset) : (preset[..slash], preset[(slash + 1)..]);
    }

    /// <summary>An operation held by this process, in control.</summary>
    private static async Task<OperateStream> OperateAsync(ControlClient client, ControlCliCommand.Options.Values v, Source source, CancellationToken ct)
    {
        var operation = await client.OperateAsync(ct).ConfigureAwait(false);
        try
        {
            var open = new OperateOpen { ServerUrl = v.ServerUrl ?? "", Protocol = v.Protocol ?? "", Cockpit = source.Label };
            open.Bindings.AddRange(source.Bindings);
            await operation.OpenAsync(open, ct).ConfigureAwait(false);
            await operation.SendAsync(new OperateClientMessage { Take = new OperateTake() }, ct).ConfigureAwait(false);
            var take = await operation.NextAsync(m => m.KindCase is OperateServerMessage.KindOneofCase.Taken or OperateServerMessage.KindOneofCase.TakeRefused, ct).ConfigureAwait(false);
            if (take.KindCase == OperateServerMessage.KindOneofCase.TakeRefused)
                throw new ControlCliException($"Take control refused: {take.TakeRefused.Reason}", ControlCliExit.Refused);
            return operation;
        }
        catch
        {
            await operation.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<int> OnSessionAsync(ControlCliCommand.Options.Values v, Func<ControlClient, string, Task<int>> act, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(v.Session))
            throw new ControlCliException("Name the session with --session (bowire control open --host … prints it).");
        if (string.IsNullOrEmpty(v.Host))
            throw new ControlCliException("A session lives on a host: name it with --host.");
        await using var host = await hosts.ConnectAsync(v.Host, ct).ConfigureAwait(false);
        return await act(host.Client, v.Session).ConfigureAwait(false);
    }

    private async Task<int> ShowAsync(ControlCliCommand.Options.Values v, ControlSession session)
    {
        if (v.Json)
        {
            await output.WriteLineAsync(JsonFormatter.Default.Format(session)).ConfigureAwait(false);
            return ControlCliExit.Ok;
        }
        var lines = new List<string>
        {
            $"Session {session.SessionId} ({(session.Cockpit.Length > 0 ? session.Cockpit : "bindings given")}) on {session.ServerUrl}",
            $"In control: {(session.InControl ? "yes" : "no")}; target {session.Reachability?.Target ?? "unknown"}"
                + (session.Reachability is { Reason.Length: > 0 } ? $" ({session.Reachability.Reason})" : ""),
        };
        if (session.Operators?.Operators.Count > 0)
            lines.Add("Operators: " + string.Join(", ", session.Operators.Operators.Select(o => o.SessionId + (o.SameUser ? " (you)" : ""))));
        if (session.Route is { } route) lines.Add("Route: " + Describe(route));
        foreach (var b in session.Bindings.Where(b => b.HasValue))
            lines.Add($"{b.Id} = {b.Value.ToString(CultureInfo.InvariantCulture)}" + (b.HeldUntil is { } until ? $" until {until.ToDateTimeOffset().ToLocalTime():HH:mm:ss.fff}" : ""));
        foreach (var r in session.Readings)
            lines.Add($"{(r.ValueName.Length > 0 ? r.Element + "." + r.ValueName : r.Element.Length > 0 ? r.Element : r.FeedId)}: "
                + (r.Error.Length > 0 ? r.Error : r.HasValue ? r.Value.ToString(CultureInfo.InvariantCulture) : r.Json.Length > 0 ? r.Json : "nothing read yet"));
        if (session.Neutralised is { } neutral) lines.Add($"Last neutral: {neutral.Cause}{(neutral.By.Length > 0 ? " by " + neutral.By : "")}");
        foreach (var r in session.Rejected) lines.Add($"Rejected {r.BindingId}: {r.Message}");
        foreach (var line in lines) await output.WriteLineAsync(line).ConfigureAwait(false);
        return ControlCliExit.Ok;
    }

    /// <summary>What the operation reports besides the route, as it comes.</summary>
    private void Report(OperateServerMessage message)
    {
        var line = message.KindCase switch
        {
            OperateServerMessage.KindOneofCase.Rejected => $"Rejected {message.Rejected.BindingId}: {message.Rejected.Message}",
            OperateServerMessage.KindOneofCase.Neutralised => $"Neutral ({message.Neutralised.Cause}{(message.Neutralised.By.Length > 0 ? " by " + message.Neutralised.By : "")})",
            OperateServerMessage.KindOneofCase.Reachability when message.Reachability.Target == "unreachable" => $"Target unreachable: {message.Reachability.Reason}",
            _ => null,
        };
        if (line is not null) error.WriteLine(line);
    }

    private static string Describe(OperateRoute route)
        => $"{route.Element} {route.State}"
           + (route.State is "flying" or "paused" ? string.Create(CultureInfo.InvariantCulture, $", waypoint {route.Active + 1}, {route.DistanceM:0} m") : "")
           + (route.Reason.Length > 0 ? ": " + route.Reason : "");

    private static string Sent(string bindingId, double value, int holdMs)
        => string.Create(CultureInfo.InvariantCulture, $"Sent {bindingId} = {value}") + (holdMs > 0 ? string.Create(CultureInfo.InvariantCulture, $", held {holdMs} ms") : "");

    private static string Name(ControlFeed feed) => feed.Value.Length > 0 ? feed.Element + "." + feed.Value : feed.Element.Length > 0 ? feed.Element : feed.Id;

    /// <summary>"LAT,LON" or "LAT,LON,ALT", with a point for decimals.</summary>
    private static ControlWaypoint Waypoint(string text)
    {
        var parts = text.Split(',', StringSplitOptions.TrimEntries);
        var numbers = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN).ToArray();
        if (parts.Length is < 2 or > 3 || numbers.Any(n => !double.IsFinite(n)))
            throw new ControlCliException($"--to '{text}' is no LAT,LON or LAT,LON,ALT.");
        var waypoint = new ControlWaypoint { Latitude = numbers[0], Longitude = numbers[1] };
        if (numbers.Length == 3) waypoint.Altitude = numbers[2];
        return waypoint;
    }
}
