// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Kuestenlogik.Bowire.Control.V1;
using Kuestenlogik.Bowire.Invocation;
using Kuestenlogik.Bowire.Models;

namespace Kuestenlogik.Bowire.Control;

/// <summary>
/// #1224: an operation session the server holds for a client without a stream:
/// a shell script, an LLM. It drives an <see cref="OperateSession"/> as the
/// panel's stream does, with the same claims, take policy, takeover, audit and
/// reachability. In place of the heartbeat: a value set on a dead-man binding
/// is held for a bounded time and then neutral, and the session closes after
/// <see cref="ControlOptions.SessionIdleMs"/> without a call, sending neutral.
/// It runs its feeds as Watch does and keeps the latest reading of each.
/// </summary>
internal sealed class HeldSession : IAsyncDisposable
{
    private readonly OperateSession _session;
    private readonly BowireInvocationPipeline _pipeline;
    private readonly ControlOptions _options;
    private readonly TimeProvider _time;
    private readonly OperateSessions _sessions;
    private readonly IReadOnlyList<ControlFeed> _feeds;
    private readonly IReadOnlyList<ControlElement> _elements;
    private readonly string[] _services;
    private readonly Action<HeldSession> _closed;
    private readonly CancellationTokenSource _background = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Hold> _holds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Version, OperateRejected? Rejected)> _outcomes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, OperateRejected> _rejected = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ControlSessionReading> _readings = new(StringComparer.Ordinal);
    // #1245: the last message of a feed whose path names another value of its element, read again when that value changes.
    private readonly Dictionary<string, (JsonNode? Root, Timestamp At)> _placeheld = new(StringComparer.Ordinal);
    // #1228: what each derived feed keeps between messages, and the time (ms) of the last sample it used.
    private readonly Dictionary<string, FeedDerivation.State?> _derived = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _sampleAt = new(StringComparer.Ordinal);
    private (bool Taken, string Reason, bool Held) _lastTake;
    private OperateNeutralised? _neutralised;
    private OperateRoute? _route;
    private ControlReachability? _reachability;
    private ITimer? _idle;
    private DateTimeOffset _idleCloseAt;
    private int _closing;
    private bool _joined;
    private volatile bool _open;

    private sealed record Hold(ITimer Timer, DateTimeOffset Until);

    public HeldSession(
        IReadOnlyList<BowireControlBinding> bindings,
        IReadOnlyList<ControlFeed> feeds,
        IReadOnlyList<ControlElement> elements,
        string serverUrl,
        string? protocol,
        string cockpit,
        BowireInvocationPipeline pipeline,
        ControlOptions options,
        TimeProvider time,
        OperateSessions sessions,
        OperateOwner owner,
        Kuestenlogik.Bowire.Auth.BowireAuditLog? auditLog,
        Action<HeldSession> closed,
        bool assistant = false)
    {
        ServerUrl = serverUrl;
        Protocol = protocol;
        Cockpit = cockpit;
        _pipeline = pipeline;
        _options = options;
        _time = time;
        _sessions = sessions;
        _feeds = feeds;
        _elements = elements;
        _closed = closed;
        _services = [.. bindings.Select(b => b.Service).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];
        var audit = new OperateAudit(auditLog, owner, serverUrl, _services, cockpit);
        _session = new OperateSession(bindings, serverUrl,
            async (service, method, token) => new OperateRpc.OpenedChannel(await pipeline.OpenChannelAsync(
                new BowireInvocation(serverUrl, protocol, service, method, [], null), token).ConfigureAwait(false)),
            options, time, Record, sessions, owner, audit.Record, watchHeartbeat: false, assistant: assistant)
        {
            // #1241: a route handed over to this session flies on through its pipeline.
            Calls = new RouteCalls(Watch, Invoke),
            // #1338: the feeds its bindings' choices come from.
            Feeds = feeds,
        };
    }

    /// <summary>#1241: opened by the workbench assistant for the person chatting.</summary>
    public bool IsAssistant => _session.IsAssistant;

    public string Id => _session.Id;
    public string ServerUrl { get; }
    public string? Protocol { get; }
    public string Cockpit { get; }
    public OperateOwner Owner => _session.Owner;

    /// <summary>Opened, and not closing: calls reach it.</summary>
    public bool IsOpen => _open && Volatile.Read(ref _closing) == 0;

    /// <summary>Checks the bindings, opens their channels, starts the feeds and the idle watch.</summary>
    /// <exception cref="BowireInvocationException">InvalidInput for a binding that cannot work; a channel that does not open.</exception>
    public async Task OpenAsync(CancellationToken ct)
    {
        _session.Validate();
        if (_sessions.Stopping)
            throw ControlStatus.Error(Code.Unavailable, "CONTROL_SHUTTING_DOWN", "Bowire is stopping; no operation starts now.");
        _sessions.Join(_session);
        _joined = true;
        await _session.OpenAsync(ct).ConfigureAwait(false);
        var token = _background.Token;
        _ = _session.FollowReachabilityAsync(_pipeline.WatchReachabilityAsync(ServerUrl, Protocol, _services, token), token);
        foreach (var group in _feeds
                     .Where(f => f.Service.Length > 0 && f.Method.Length > 0 && (f.Derive.Length == 0 || FeedDerivation.IsKnown(f.Derive)))
                     .GroupBy(f => (f.Service, f.Method, Request: string.IsNullOrWhiteSpace(f.Request) ? "{}" : f.Request)))
        {
            _ = RunFeedsAsync(new BowireInvocation(ServerUrl, Protocol, group.Key.Service, group.Key.Method, [group.Key.Request], null),
                [.. group], token);
        }
        lock (_lock)
        {
            _idleCloseAt = _time.GetUtcNow() + IdleWindow;
            _idle = _time.CreateTimer(_ => OnIdle(), null, IdleWindow, Timeout.InfiniteTimeSpan);
        }
        _open = true;
    }

    /// <summary>A call came: the idle close waits another window.</summary>
    public void Touch()
    {
        lock (_lock)
        {
            if (_idle is null) return;
            _idleCloseAt = _time.GetUtcNow() + IdleWindow;
            _idle.Change(IdleWindow, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Take control, answered as the panel's take is.</summary>
    public async Task<(bool Taken, string Reason, bool Held)> TakeAsync(bool takeOver, CancellationToken ct)
    {
        await _session.TakeAsync(() => _pipeline.GetReachabilityAsync(ServerUrl, Protocol, _services, ct), takeOver).ConfigureAwait(false);
        lock (_lock) return _lastTake;
    }

    /// <summary>
    /// Send <paramref name="value"/> on a binding and wait for the target's
    /// answer. A dead-man binding holds it for <paramref name="holdMs"/> (0 is
    /// <see cref="ControlOptions.MaxHoldMs"/>, more is capped to it), then neutral.
    /// </summary>
    /// <exception cref="Grpc.Core.RpcException">INVALID_ARGUMENT for an unknown binding or a value that is no number; FAILED_PRECONDITION without control.</exception>
    public async Task<SetSessionResponse> SetAsync(string bindingId, double value, int holdMs)
    {
        var binding = _session.Bindings.FirstOrDefault(b => string.Equals(b.Id, bindingId, StringComparison.Ordinal))
            ?? throw ControlStatus.InvalidInput($"No binding '{bindingId}' in this session.", ("binding", bindingId));
        if (!double.IsFinite(value))
            throw ControlStatus.InvalidInput($"Binding '{bindingId}': {value} is not a number.", ("binding", bindingId));
        if (holdMs < 0)
            throw ControlStatus.InvalidInput($"hold_ms ({holdMs}) must not be negative.", ("binding", bindingId));
        if (!_session.InControl && _session.TakenOverBy is { } by)
            throw ControlStatus.Error(Code.FailedPrecondition, "CONTROL_TAKEN_OVER",
                $"{by} took over control in the control panel. Take control again to go on; until they release it, the take is refused.");
        if (!_session.InControl)
            throw ControlStatus.Error(Code.FailedPrecondition, "CONTROL_NOT_TAKEN", "Take control first.");

        var clamped = Math.Clamp(value, binding.Min, binding.Max);
        var hold = binding.DeadMan ? (holdMs == 0 ? _options.MaxHoldMs : Math.Min(holdMs, _options.MaxHoldMs)) : 0;
        int before;
        lock (_lock) before = _outcomes.TryGetValue(binding.Id, out var o) ? o.Version : 0;
        await _session.InputAsync(binding.Id, clamped).ConfigureAwait(false);

        (int Version, OperateRejected? Rejected) outcome;
        lock (_lock) outcome = _outcomes.TryGetValue(binding.Id, out var o) ? o : (0, null);
        if (outcome.Version == before)
            return new SetSessionResponse { Sent = false, Value = clamped, Reason = "Control ended before the value was sent." };
        if (outcome.Rejected is { } rejected)
            return new SetSessionResponse { Sent = false, Value = clamped, Reason = rejected.Message };

        lock (_lock)
        {
            _values[binding.Id] = clamped;
            if (_holds.Remove(binding.Id, out var old)) old.Timer.Dispose();
            if (hold > 0)
            {
                ITimer? timer = null;
                timer = _time.CreateTimer(_ => HoldEnded(binding, timer!), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _holds[binding.Id] = new Hold(timer, _time.GetUtcNow().AddMilliseconds(hold));
                timer.Change(TimeSpan.FromMilliseconds(hold), Timeout.InfiniteTimeSpan);
            }
        }
        return new SetSessionResponse { Sent = true, Value = clamped, HoldMs = hold };
    }

    /// <summary>
    /// #1207/#1208: fly <paramref name="elementId"/>'s route, or hand it to the
    /// target as its mission, with the guidance and position feeds the session's
    /// elements and feeds give, as the panel's route tab picks them.
    /// </summary>
    /// <exception cref="Grpc.Core.RpcException">INVALID_ARGUMENT for an element the session does not have, or with none named, no single element with a route.</exception>
    public void Fly(string elementId, IEnumerable<ControlWaypoint> waypoints, ControlGuidance? guidance)
    {
        var fly = RouteFeeds.Fly(Element(elementId), _feeds, waypoints, guidance);
        _session.Fly(fly, Watch, Invoke);
    }

    private IAsyncEnumerable<string> Watch(ControlFeed feed, CancellationToken token) => OperateRpc.Messages(_pipeline,
        new BowireInvocation(ServerUrl, Protocol, feed.Service, feed.Method, [string.IsNullOrWhiteSpace(feed.Request) ? "{}" : feed.Request], null),
        token);

    /// <summary>Hold the route: neutral on the guidance's bindings.</summary>
    public Task PauseAsync() => _session.PauseAsync();

    /// <summary>Fly on from the active waypoint.</summary>
    public void Resume() => _session.Resume();

    /// <summary>Stop the route; with none flown, abort the mission <paramref name="elementId"/>'s device flies on its own.</summary>
    /// <exception cref="Grpc.Core.RpcException">INVALID_ARGUMENT for an element the session does not have.</exception>
    public Task AbortAsync(string elementId)
    {
        var abort = new OperateAbort();
        if (!string.IsNullOrEmpty(elementId))
        {
            var element = Element(elementId);
            abort.Element = element.Id;
            if (element.Mission is not null) abort.Mission = element.Mission;
        }
        return _session.AbortAsync(abort, Invoke);
    }

    private Task Invoke(string service, string method, string json, CancellationToken token) => _pipeline.InvokeAsync(
        new BowireInvocation(ServerUrl, Protocol, service, method, [string.IsNullOrWhiteSpace(json) ? "{}" : json], null), token);

    private ControlElement Element(string elementId)
    {
        var (element, problem) = RouteFeeds.Element(_elements, elementId);
        return element ?? throw ControlStatus.InvalidInput(problem!, ("element", elementId ?? ""));
    }

    /// <summary>Neutral on the dead-man bindings; control is kept.</summary>
    public Task ReleaseAsync() => _session.ReleaseAsync();

    /// <summary>The session as a client without a stream sees it.</summary>
    public ControlSession ToMessage()
    {
        var message = new ControlSession
        {
            SessionId = Id, ServerUrl = ServerUrl, Protocol = Protocol ?? "", Cockpit = Cockpit, Owner = Owner.Name,
            InControl = _session.InControl, Assistant = _session.IsAssistant,
        };
        var (holders, _) = _sessions.Operators(ServerUrl);
        message.Operators = new ControlOperators();
        message.Operators.Operators.AddRange(holders.OrderBy(h => h.Id, StringComparer.Ordinal)
            .Select(h => h.Describe(Owner.Subject)));
        lock (_lock)
        {
            if (_reachability is not null) message.Reachability = _reachability;
            if (_neutralised is not null) message.Neutralised = _neutralised;
            if (_route is not null) message.Route = _route;
            message.IdleCloseAt = Timestamp.FromDateTimeOffset(_idleCloseAt);
            foreach (var b in _session.Bindings)
            {
                var row = new ControlSessionBinding
                {
                    Id = b.Id, Input = b.Input ?? "", Min = b.Min, Max = b.Max, Neutral = b.Neutral, DeadMan = b.DeadMan,
                };
                if (_values.TryGetValue(b.Id, out var v)) row.Value = v;
                if (_holds.TryGetValue(b.Id, out var hold)) row.HeldUntil = Timestamp.FromDateTimeOffset(hold.Until);
                message.Bindings.Add(row);
            }
            message.Rejected.AddRange(_rejected.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => r.Value));
            foreach (var feed in _feeds)
            {
                if (feed.Derive.Length > 0 && !FeedDerivation.IsKnown(feed.Derive))
                {
                    // The raw value under a derivation's name would mislead.
                    message.Readings.Add(Reading(feed, null, error: $"'{feed.Derive}' is not a derivation this host knows."));
                    continue;
                }
                message.Readings.Add(_readings.TryGetValue(feed.Id, out var reading)
                    ? reading
                    : new ControlSessionReading { FeedId = feed.Id, Element = feed.Element, ValueName = feed.Value });
            }
        }
        return message;
    }

    /// <summary>Close without a call for the idle window, sending neutral; a route in flight keeps the session open.</summary>
    private void OnIdle()
    {
        if (_session.Flying)
        {
            Touch();
            return;
        }
        _ = CloseAsync("idle");
    }

    /// <summary>Close for <paramref name="cause"/>: neutral when in control, then the channels close.</summary>
    public async Task CloseAsync(string cause)
    {
        if (Interlocked.Exchange(ref _closing, 1) == 1) return;
        _closed(this);
        if (cause != "close") await _session.NeutraliseAsync(cause).ConfigureAwait(false);
        await DisposeCoreAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(CloseAsync("close"));

    private async Task DisposeCoreAsync()
    {
        await _background.CancelAsync().ConfigureAwait(false);
        lock (_lock)
        {
            _idle?.Dispose();
            _idle = null;
            foreach (var hold in _holds.Values) hold.Timer.Dispose();
            _holds.Clear();
        }
        try
        {
            await _session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_joined) _sessions.Leave(_session);
            _background.Dispose();
        }
    }

    private TimeSpan IdleWindow => TimeSpan.FromMilliseconds(_options.SessionIdleMs);

    /// <summary>The hold of <paramref name="binding"/> ended: neutral, unless a later set replaced it.</summary>
    private void HoldEnded(BowireControlBinding binding, ITimer timer)
    {
        lock (_lock)
        {
            if (!_holds.TryGetValue(binding.Id, out var hold) || !ReferenceEquals(hold.Timer, timer)) return;
            _holds.Remove(binding.Id);
            _values.Remove(binding.Id);
            timer.Dispose();
        }
        _ = _session.InputAsync(binding.Id, binding.Neutral);
    }

    /// <summary>What the session reports, kept for the next call to read.</summary>
    private void Record(OperateServerMessage message)
    {
        lock (_lock)
        {
            switch (message.KindCase)
            {
                case OperateServerMessage.KindOneofCase.Taken:
                    _lastTake = (true, "", false);
                    break;
                case OperateServerMessage.KindOneofCase.TakeRefused:
                    _lastTake = (false, message.TakeRefused.Reason, message.TakeRefused.Held);
                    break;
                case OperateServerMessage.KindOneofCase.Sent:
                    Outcome(message.Sent.BindingId, null);
                    _rejected.Remove(message.Sent.BindingId);
                    break;
                case OperateServerMessage.KindOneofCase.Rejected:
                    Outcome(message.Rejected.BindingId, message.Rejected);
                    _rejected[message.Rejected.BindingId] = message.Rejected;
                    break;
                case OperateServerMessage.KindOneofCase.Neutralised:
                    _neutralised = message.Neutralised;
                    // The dead-man bindings went neutral: their holds are over.
                    foreach (var b in _session.Bindings.Where(b => b.DeadMan))
                    {
                        _values.Remove(b.Id);
                        if (_holds.Remove(b.Id, out var hold)) hold.Timer.Dispose();
                    }
                    break;
                case OperateServerMessage.KindOneofCase.Reachability:
                    _reachability = message.Reachability;
                    break;
                case OperateServerMessage.KindOneofCase.Route:
                    _route = message.Route;
                    break;
            }
        }
    }

    private void Outcome(string bindingId, OperateRejected? rejected)
    {
        var version = _outcomes.TryGetValue(bindingId, out var o) ? o.Version : 0;
        _outcomes[bindingId] = (version + 1, rejected);
    }

    /// <summary>One call's stream, read for every feed on it, as Watch reads it, with the panel's path reading and (#1228) derivations.</summary>
    private async Task RunFeedsAsync(BowireInvocation call, ControlFeed[] feeds, CancellationToken ct)
    {
        string ended;
        try
        {
            await foreach (var frame in _pipeline.StreamAsync(call, null, ct).ConfigureAwait(false))
            {
                var at = Timestamp.FromDateTimeOffset(_time.GetUtcNow());
                if (frame.Error is { } error)
                {
                    lock (_lock)
                        foreach (var feed in feeds) _readings[feed.Id] = Reading(feed, at, error: error.Message);
                    continue;
                }
                JsonNode? root;
                try
                {
                    root = JsonNode.Parse(frame.Data ?? "");
                }
                catch (JsonException)
                {
                    continue;
                }
                lock (_lock)
                {
                    foreach (var feed in feeds)
                    {
                        if (!FeedPath.Matches(root, feed.Match)) continue;
                        if (FeedPath.Placeholders(feed.ValuePath).Count > 0) _placeheld[feed.Id] = (root, at);
                        Read(feed, root, at);
                    }
                }
            }
            ended = "The stream ended.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (BowireInvocationException ex)
        {
            ended = ex.Message;
        }
        lock (_lock)
        {
            foreach (var feed in feeds)
            {
                var last = _readings.TryGetValue(feed.Id, out var r) ? r : Reading(feed, null);
                _readings[feed.Id] = new ControlSessionReading(last) { Error = ended };
            }
        }
    }

    /// <summary>
    /// A feed's value out of a message, under the lock. #1245: a value that changes
    /// reads again the feeds of its element whose path names it.
    /// </summary>
    private void Read(ControlFeed feed, JsonNode? root, Timestamp at)
    {
        if (feed.Derive.Length > 0)
        {
            ReadDerived(feed, root, at);
            return;
        }
        var before = _readings.TryGetValue(feed.Id, out var prior) && prior.Error.Length == 0 ? Text(prior) : null;
        _readings[feed.Id] = FeedPath.TryRead(root, feed.ValuePath, ValuesOf(feed.Element), out var value)
            ? Reading(feed, at, value)
            : Reading(feed, at, error: $"'{feed.ValuePath}' finds no value in the message.");
        if (feed.Value.Length == 0 || Text(_readings[feed.Id]) == before) return;
        foreach (var other in _feeds)
        {
            if (other.Id == feed.Id || other.Element != feed.Element || !_placeheld.TryGetValue(other.Id, out var held)) continue;
            if (FeedPath.Placeholders(other.ValuePath).Contains(feed.Value)) Read(other, held.Root, held.At);
        }
    }

    /// <summary>
    /// #1228: a derived feed's value out of a message, under the lock, as the
    /// panel takes it (<c>bowireControlTakeSample</c>): the message's time from
    /// the feed's time path, else when the host received it; a message older
    /// than the last one used changes nothing; the value or the position goes
    /// through <see cref="FeedDerivation.Derive"/>. Until a window of time has
    /// passed there is no value, and no error.
    /// </summary>
    private void ReadDerived(ControlFeed feed, JsonNode? root, Timestamp at)
    {
        var taken = feed.TimePath.Length > 0 && FeedPath.TryRead(root, feed.TimePath, out var time) ? FeedDerivation.TakenAt(time) : null;
        var ms = taken ?? at.ToDateTimeOffset().ToUnixTimeMilliseconds();
        FeedDerivation.Sample sample;
        if (FeedDerivation.ReadsPosition(feed.Derive))
        {
            if (!FeedPath.TryRead(root, feed.ValuePath, out var lat) || !FeedPath.TryRead(root, feed.LongitudePath, out var lon))
            {
                var missing = FeedPath.TryRead(root, feed.ValuePath, out _) ? feed.LongitudePath : feed.ValuePath;
                _readings[feed.Id] = Reading(feed, at, error: $"'{missing}' finds no value in the message.");
                return;
            }
            sample = new FeedDerivation.Sample(ms, Lat: FeedDerivation.NumberOf(lat), Lon: FeedDerivation.NumberOf(lon));
        }
        else
        {
            if (!FeedPath.TryRead(root, feed.ValuePath, ValuesOf(feed.Element), out var value))
            {
                _readings[feed.Id] = Reading(feed, at, error: $"'{feed.ValuePath}' finds no value in the message.");
                return;
            }
            sample = new FeedDerivation.Sample(ms, Value: FeedDerivation.NumberOf(value));
        }
        // #1200: a replayed or out-of-order message never moves an instrument back.
        if (_sampleAt.TryGetValue(feed.Id, out var last) && ms < last) return;
        _sampleAt[feed.Id] = ms;
        var (state, shown) = FeedDerivation.Derive(feed.Derive, _derived.GetValueOrDefault(feed.Id), sample);
        _derived[feed.Id] = state;
        var reading = new ControlSessionReading { FeedId = feed.Id, Element = feed.Element, ValueName = feed.Value, ReceivedAt = at };
        if (shown is { } number) reading.Value = number;
        _readings[feed.Id] = reading;
    }

    /// <summary>#1245: the element's values known so far, as text, for the placeholders of its feeds' paths.</summary>
    private Dictionary<string, string> ValuesOf(string element)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reading in _readings.Values)
        {
            if (reading.Element == element && reading.ValueName.Length > 0 && reading.Error.Length == 0 && Text(reading) is { } text)
                values[reading.ValueName] = text;
        }
        return values;
    }

    /// <summary>A reading's value as the browser's <c>String(value)</c> writes it; null when it has none.</summary>
    private static string? Text(ControlSessionReading reading)
    {
        if (reading.HasValue) return reading.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (reading.Json.Length == 0) return null;
        try
        {
            return JsonNode.Parse(reading.Json) is { } node ? FeedPath.Text(node) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ControlSessionReading Reading(ControlFeed feed, Timestamp? at, JsonNode? value = null, string? error = null)
    {
        var reading = new ControlSessionReading { FeedId = feed.Id, Element = feed.Element, ValueName = feed.Value, Error = error ?? "" };
        if (at is not null) reading.ReceivedAt = at;
        if (error is null)
        {
            if (value is JsonValue v && v.TryGetValue<double>(out var number)) reading.Value = number;
            else reading.Json = value?.ToJsonString() ?? "null";
        }
        return reading;
    }
}
