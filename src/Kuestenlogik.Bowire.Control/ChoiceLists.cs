// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1338: the texts a binding with a choices feed sends: the list its feed last
/// reported, read on the server as the panel reads it (value path and filter),
/// so the index the panel sends names the choice its buttons showed.
/// </summary>
internal sealed class ChoiceLists
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<string>> _lists = new(StringComparer.Ordinal);
    private readonly List<(string BindingId, int Count, TaskCompletionSource Done)> _waiting = [];

    /// <summary>The list <paramref name="bindingId"/>'s feed last reported; null before the first.</summary>
    public IReadOnlyList<string>? For(string bindingId) => _lists.TryGetValue(bindingId, out var list) ? list : null;

    /// <summary>A value as a list of choices: every entry of a list as the browser's <c>String(entry)</c> writes it; null for anything else.</summary>
    public static IReadOnlyList<string>? Of(JsonNode? value)
        => value is JsonArray list ? [.. list.Where(entry => entry is not null).Select(FeedPath.Text)] : null;

    /// <summary>Folds one message of <paramref name="feed"/> into <paramref name="bindingId"/>'s list; a message the feed does not read changes nothing.</summary>
    public void Take(string bindingId, ControlFeed feed, string message)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(message);
        }
        catch (JsonException)
        {
            return;
        }
        if (!FeedPath.Matches(root, feed.Match)) return;
        if (!FeedPath.TryRead(root, feed.ValuePath, out var value) || Of(value) is not { } choices) return;
        _lists[bindingId] = choices;
        lock (_waiting)
        {
            foreach (var w in _waiting.Where(w => w.BindingId == bindingId && w.Count == choices.Count).ToList())
            {
                _waiting.Remove(w);
                w.Done.TrySetResult();
            }
        }
    }

    /// <summary>Completes once <paramref name="bindingId"/>'s feed has reported a list of <paramref name="count"/> choices.</summary>
    public Task Reported(string bindingId, int count)
    {
        lock (_waiting)
        {
            if (For(bindingId) is { } list && list.Count == count) return Task.CompletedTask;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Add((bindingId, count, done));
            return done.Task;
        }
    }

    /// <summary>
    /// Reads <paramref name="feed"/> for <paramref name="bindingId"/> until
    /// <paramref name="ct"/> ends it. A stream that ends or fails keeps the last
    /// list: the target refuses a name it no longer has.
    /// </summary>
    public async Task FollowAsync(string bindingId, ControlFeed feed,
        Func<ControlFeed, CancellationToken, IAsyncEnumerable<string>> watch, CancellationToken ct)
    {
        try
        {
            await foreach (var message in watch(feed, ct).ConfigureAwait(false)) Take(bindingId, feed, message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (BowireInvocationException)
        {
        }
    }
}
