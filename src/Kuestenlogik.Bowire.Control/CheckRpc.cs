// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1223: <c>CheckCockpit</c>, a dry run of what Take control would find. One
/// row per subject (target, binding, method, service, feed, claims) in a stable
/// order; a page checks only its own rows. Channels are opened and closed and
/// feeds read through the invocation pipeline; nothing is sent to the target.
/// </summary>
internal static class CheckRpc
{
    private const int DefaultPageSize = 100;
    private const int MaxPageSize = 500;

    /// <summary>A row and the key that orders it; the page token is the last key of a page.</summary>
    private sealed record Row(string Key, ControlCheck Check);

    public static async Task<CheckCockpitResponse> RunAsync(CheckCockpitRequest request, BowireInvocationPipeline pipeline,
        string? defaultServerUrl, OperateSessions? sessions, ControlOptions options, TimeProvider time, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        var serverUrl = string.IsNullOrEmpty(request.ServerUrl) ? defaultServerUrl ?? "" : request.ServerUrl;
        var protocol = string.IsNullOrEmpty(request.Protocol) ? OperateRpc.SchemeProtocol(serverUrl) : request.Protocol;
        var bindings = request.Bindings.Select(ControlRpc.FromMessage).ToList();
        var feeds = request.Feeds.ToList();

        // Every subject, in order, before anything is checked: the page picks from them.
        var rows = new List<Row> { new("0", Subject("target", serverUrl, [])) };
        for (var i = 0; i < bindings.Count; i++)
            rows.Add(new($"1:{i:D5}", Subject("binding", Name(bindings[i].Id, i), [ElementOf(bindings[i].Input)])));
        var methods = bindings.Where(b => b.Service.Length > 0 && b.Method.Length > 0)
            .GroupBy(b => (b.Service, b.Method)).OrderBy(g => g.Key.Service + "/" + g.Key.Method, StringComparer.Ordinal).ToList();
        for (var i = 0; i < methods.Count; i++)
            rows.Add(new($"2:{i:D5}", Subject("method", methods[i].Key.Service + "/" + methods[i].Key.Method,
                methods[i].Select(b => ElementOf(b.Input)))));
        var services = bindings.Select(b => (b.Service, Element: ElementOf(b.Input)))
            .Concat(feeds.Select(f => (f.Service, f.Element)))
            .Where(s => s.Service.Length > 0)
            .GroupBy(s => s.Service).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        for (var i = 0; i < services.Count; i++)
            rows.Add(new($"3:{i:D5}", Subject("service", services[i].Key, services[i].Select(s => s.Element))));
        for (var i = 0; i < feeds.Count; i++)
            rows.Add(new($"4:{i:D5}", Subject("feed", Name(feeds[i].Id, i), [feeds[i].Element])));
        rows.Add(new("5", Subject("claims", "claims", [])));

        var after = Decode(request.PageToken);
        var size = request.PageSize <= 0 ? DefaultPageSize : Math.Min(request.PageSize, MaxPageSize);
        var window = rows.Where(r => string.CompareOrdinal(r.Key, after) > 0).Take(size + 1).ToList();
        var next = window.Count > size ? Encode(window[size - 1].Key) : "";
        var keyed = window.Take(size).ToDictionary(r => r.Key, r => r.Check, StringComparer.Ordinal);
        var page = window.Take(size).Select(r => r.Check).ToList();

        CheckBindings(keyed, bindings);
        await Task.WhenAll(
            CheckReachabilityAsync(page, pipeline, serverUrl, protocol, [.. services.Select(s => s.Key)], ct),
            CheckMethodsAsync(page, pipeline, serverUrl, protocol, ct),
            CheckFeedsAsync(keyed, feeds, pipeline, serverUrl, protocol, options, time, ct)).ConfigureAwait(false);
        CheckClaims(page, bindings, serverUrl, sessions);

        var response = new CheckCockpitResponse { NextPageToken = next };
        response.Checks.AddRange(page);
        return response;
    }

    private static ControlCheck Subject(string kind, string subject, IEnumerable<string> elements)
    {
        var check = new ControlCheck { Kind = kind, Subject = subject, State = "unknown" };
        check.Elements.AddRange(elements.Where(e => e.Length > 0).Distinct(StringComparer.Ordinal));
        return check;
    }

    private static void Say(ControlCheck check, string state, string reason)
    {
        check.State = state;
        check.Reason = reason;
    }

    /// <summary>A binding or feed as people name it: its id, or its place when it has none.</summary>
    private static string Name(string id, int index) => string.IsNullOrWhiteSpace(id) ? $"#{index + 1}" : id;

    /// <summary>The panel element an input belongs to: "left.x" is the stick "left".</summary>
    private static string ElementOf(string input)
    {
        var dot = input.IndexOf('.', StringComparison.Ordinal);
        return dot < 0 ? input : input[..dot];
    }

    private static void CheckBindings(Dictionary<string, ControlCheck> page, List<BowireControlBinding> bindings)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            // Every binding counts for "used twice", whether or not its row is on this page.
            var why = string.IsNullOrWhiteSpace(binding.Id) ? "a binding needs an id"
                : !seen.Add(binding.Id) ? "the id is used twice"
                : OperateSession.Problem(binding);
            if (!page.TryGetValue($"1:{i:D5}", out var row)) continue;
            if (why is null) Say(row, "ok", "Fits its template.");
            else Say(row, "problem", $"Binding '{Name(binding.Id, i)}': {why}.");
        }
    }

    private static async Task CheckReachabilityAsync(List<ControlCheck> page, BowireInvocationPipeline pipeline,
        string serverUrl, string? protocol, string[] services, CancellationToken ct)
    {
        var target = page.FirstOrDefault(c => c.Kind == "target");
        var rows = page.Where(c => c.Kind == "service").ToList();
        if (target is null && rows.Count == 0) return;
        BowireReachability reachability;
        try
        {
            reachability = await pipeline.GetReachabilityAsync(serverUrl, protocol, services, ct).ConfigureAwait(false);
        }
        catch (BowireInvocationException ex)
        {
            if (target is not null) Say(target, "problem", ex.Message);
            foreach (var row in rows) Say(row, "unknown", ex.Message);
            return;
        }
        if (target is not null)
        {
            switch (reachability.Target)
            {
                case BowireReachabilityState.Reachable:
                    Say(target, "ok", Or(reachability.Reason, "The target is there."));
                    break;
                case BowireReachabilityState.Unreachable:
                    Say(target, "problem", Or(reachability.Reason, "The target is not there."));
                    break;
                default:
                    Say(target, "unknown", Or(reachability.Reason, "The plugin cannot tell whether the target is there."));
                    break;
            }
        }
        foreach (var row in rows)
        {
            var service = reachability.Services.FirstOrDefault(s => s.Service == row.Subject);
            if (service?.State == BowireReachabilityState.Reachable) Say(row, "ok", Or(service.Reason, "The service is there."));
            else if (service?.State == BowireReachabilityState.Unreachable || reachability.Target == BowireReachabilityState.Unreachable)
                Say(row, "problem", Or(service?.Reason, Or(reachability.Reason, "The service is not there.")));
            else Say(row, "unknown", Or(service?.Reason, "The plugin cannot tell whether the service is there."));
        }
    }

    private static string Or(string? text, string otherwise) => string.IsNullOrEmpty(text) ? otherwise : text;

    private static Task CheckMethodsAsync(List<ControlCheck> page, BowireInvocationPipeline pipeline,
        string serverUrl, string? protocol, CancellationToken ct)
        => Task.WhenAll(page.Where(c => c.Kind == "method").Select(async row =>
        {
            var slash = row.Subject.IndexOf('/', StringComparison.Ordinal);
            try
            {
                var opened = await pipeline.OpenChannelAsync(
                    new BowireInvocation(serverUrl, protocol, row.Subject[..slash], row.Subject[(slash + 1)..], [], null), ct).ConfigureAwait(false);
                await opened.Channel.DisposeAsync().ConfigureAwait(false);
                Say(row, "ok", "A channel opens; nothing was sent.");
            }
            catch (BowireInvocationException ex)
            {
                Say(row, "problem", ex.Message);
            }
        }));

    /// <summary>What one feed's stream showed it: how many messages, how many it reads, the value it found.</summary>
    private sealed class FeedRead(ControlFeed feed, ControlCheck row)
    {
        public ControlFeed Feed { get; } = feed;
        public ControlCheck Row { get; } = row;
        public int Seen { get; set; }
        public int Matched { get; set; }
        public JsonNode? Value { get; set; }
        public bool Found { get; set; }
    }

    private static Task CheckFeedsAsync(Dictionary<string, ControlCheck> page, List<ControlFeed> feeds, BowireInvocationPipeline pipeline,
        string serverUrl, string? protocol, ControlOptions options, TimeProvider time, CancellationToken ct)
    {
        var reads = new List<FeedRead>();
        for (var i = 0; i < feeds.Count; i++)
        {
            var feed = feeds[i];
            if (!page.TryGetValue($"4:{i:D5}", out var row)) continue;
            if (feed.Service.Length == 0 || feed.Method.Length == 0) Say(row, "problem", "A feed needs a service and a method.");
            else if (string.IsNullOrWhiteSpace(feed.ValuePath)) Say(row, "problem", "A feed needs a value path.");
            else reads.Add(new FeedRead(feed, row));
        }
        // Feeds on the same call share one stream, as Watch opens them.
        return Task.WhenAll(reads
            .GroupBy(r => (r.Feed.Service, r.Feed.Method, Request: string.IsNullOrWhiteSpace(r.Feed.Request) ? "{}" : r.Feed.Request))
            .Select(group => ReadFeedsAsync([.. group], pipeline,
                new BowireInvocation(serverUrl, protocol, group.Key.Service, group.Key.Method, [group.Key.Request], null),
                options.CheckFeedTimeoutMs, time, ct)));
    }

    private static async Task ReadFeedsAsync(List<FeedRead> reads, BowireInvocationPipeline pipeline, BowireInvocation call,
        int timeoutMs, TimeProvider time, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(timeoutMs), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        string? failure = null;
        var timedOut = false;
        try
        {
            await foreach (var frame in pipeline.StreamAsync(call, null, linked.Token).ConfigureAwait(false))
            {
                if (frame.Error is { } error)
                {
                    failure = error.Message;
                    continue;
                }
                JsonNode? message;
                try
                {
                    message = JsonNode.Parse(frame.Data ?? "");
                }
                catch (JsonException)
                {
                    continue;
                }
                foreach (var read in reads.Where(r => !r.Found)) Read(read, message);
                if (reads.All(r => r.Found)) break;
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            timedOut = true;
        }
        // The pipeline reports a cancelled call as a failure ("Call canceled"): ours, at the deadline, is no message in time.
        catch (BowireInvocationException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (BowireInvocationException ex)
        {
            failure = ex.Message;
        }
        foreach (var read in reads) Report(read, failure, timedOut, timeoutMs);
    }

    private static void Read(FeedRead read, JsonNode? message)
    {
        read.Seen++;
        if (!FeedPath.Matches(message, read.Feed.Match)) return;
        read.Matched++;
        var positional = read.Feed.Derive is "ground_speed" or "course";
        if (FeedPath.TryRead(message, read.Feed.ValuePath, out var value)
            && (!positional || FeedPath.TryRead(message, read.Feed.LongitudePath, out _)))
        {
            read.Value = value;
            read.Found = true;
        }
    }

    private static void Report(FeedRead read, string? failure, bool timedOut, int timeoutMs)
    {
        var feed = read.Feed;
        if (read.Found)
        {
            var text = FeedPath.Text(read.Value);
            Say(read.Row, "ok", $"Reads {(text.Length > 80 ? text[..80] + "…" : text)} from {feed.Service}/{feed.Method}.");
        }
        else if (read.Seen == 0 && failure is not null) Say(read.Row, "problem", failure);
        else if (read.Seen == 0)
            Say(read.Row, "problem", timedOut
                ? $"No message from {feed.Service}/{feed.Method} within {timeoutMs.ToString(CultureInfo.InvariantCulture)} ms."
                : $"{feed.Service}/{feed.Method} ended without a message.");
        else if (read.Matched == 0)
            Say(read.Row, "problem", $"{read.Seen.ToString(CultureInfo.InvariantCulture)} message(s), none with {feed.Match.Trim()}.");
        else
        {
            var paths = feed.Derive is "ground_speed" or "course" ? $"'{feed.ValuePath}' and '{feed.LongitudePath}'" : $"'{feed.ValuePath}'";
            Say(read.Row, "problem", $"Messages arrive, but {paths} finds no value in them.");
        }
    }

    private static void CheckClaims(List<ControlCheck> page, List<BowireControlBinding> bindings, string serverUrl, OperateSessions? sessions)
    {
        if (page.FirstOrDefault(c => c.Kind == "claims") is not { } row) return;
        if (sessions is null)
        {
            Say(row, "unknown", "This host keeps no operate sessions.");
            return;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var valid = bindings.Where(b => !string.IsNullOrWhiteSpace(b.Id) && seen.Add(b.Id) && OperateSession.Problem(b) is null).ToList();
        var targets = valid.Select(b => (Binding: b, Target: OperateSession.TargetOf(serverUrl, b))).ToList();
        var held = sessions.Held([.. targets.Select(t => t.Target).Distinct(StringComparer.Ordinal)]);
        if (held.Count == 0)
        {
            Say(row, "ok", "No other session on this host operates these axes.");
            return;
        }
        row.Elements.AddRange(targets.Where(t => held.Contains(t.Target)).Select(t => ElementOf(t.Binding.Input))
            .Where(e => e.Length > 0).Distinct(StringComparer.Ordinal));
        var named = string.Join(", ", held.Select(OperateSessions.Describe));
        if (sessions.Policy == ControlTakePolicy.Shared)
            Say(row, "ok", $"Another session on this host operates {named}; under the Shared policy both steer.");
        else
            Say(row, "problem", $"Another session on this host operates {named}; Take control would be refused.");
    }

    private static string Encode(string key) => Convert.ToBase64String(Encoding.UTF8.GetBytes(key));

    private static string Decode(string token)
    {
        if (string.IsNullOrEmpty(token)) return "";
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(token));
        }
        catch (FormatException)
        {
            throw new BowireInvocationException(BowireInvocationFailure.InvalidInput, "page_token is not one this check gave.");
        }
    }
}
