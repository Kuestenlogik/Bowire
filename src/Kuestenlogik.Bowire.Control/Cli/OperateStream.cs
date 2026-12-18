// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Google.Protobuf;
using Kuestenlogik.Bowire.Control.V1;

namespace Kuestenlogik.Bowire.Control.Cli;

/// <summary>
/// #1225: the Operate stream as a CLI process holds it, the panel's way in. While
/// the process runs it sends the heartbeat at the rate the server names in
/// <c>opened</c>; a process that stops stops the heartbeat, and the server's dead
/// man sends neutral.
/// </summary>
internal sealed class OperateStream : IAsyncDisposable
{
    private static readonly JsonParser s_parser = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));
    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Channel<OperateServerMessage> _inbox = Channel.CreateUnbounded<OperateServerMessage>();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task<string?> _reading;
    private Task? _beating;

    public OperateStream(ClientWebSocket socket)
    {
        _socket = socket;
        _reading = ReadAsync(_stop.Token);
    }

    /// <summary>What the server reports, in order; completes when the stream ends.</summary>
    public ChannelReader<OperateServerMessage> Messages => _inbox.Reader;

    /// <summary>Opens the operation and starts the heartbeat at the rate the server asks for.</summary>
    /// <exception cref="ControlCliException">The server refuses the operation, or the stream ends first.</exception>
    public async Task<OperateOpened> OpenAsync(OperateOpen open, CancellationToken ct)
    {
        await SendAsync(new OperateClientMessage { Open = open }, ct).ConfigureAwait(false);
        var opened = (await NextAsync(m => m.KindCase == OperateServerMessage.KindOneofCase.Opened, ct).ConfigureAwait(false)).Opened;
        var every = TimeSpan.FromMilliseconds(Math.Max(1, opened.HeartbeatMs));
        _beating = BeatAsync(every, _stop.Token);
        return opened;
    }

    public async Task SendAsync(OperateClientMessage message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonFormatter.Default.Format(message));
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }
        catch (WebSocketException ex)
        {
            throw new ControlCliException($"The operation ended: {ex.Message}");
        }
        finally
        {
            _send.Release();
        }
    }

    /// <summary>
    /// The next message <paramref name="wanted"/> accepts; the others it skips
    /// go to <paramref name="seen"/>, so a caller can still report them.
    /// </summary>
    /// <exception cref="ControlCliException">The stream ends first.</exception>
    public async Task<OperateServerMessage> NextAsync(Func<OperateServerMessage, bool> wanted, CancellationToken ct,
        Action<OperateServerMessage>? seen = null)
    {
        while (await _inbox.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
        {
            while (_inbox.Reader.TryRead(out var message))
            {
                if (wanted(message)) return message;
                seen?.Invoke(message);
            }
        }
        throw new ControlCliException(await _reading.ConfigureAwait(false) ?? "The operation ended before the host answered.");
    }

    /// <summary>Closes as the panel does: neutral when in control, then <c>done</c>.</summary>
    public async Task CloseAsync(CancellationToken ct)
    {
        if (_socket.State != WebSocketState.Open) return;
        await SendAsync(new OperateClientMessage { Close = new OperateClose() }, ct).ConfigureAwait(false);
        // Until done, or the stream's end: whoever else reads the messages may take done first.
        // A stream that ends without done is covered by the server's lost-stream neutral.
        await foreach (var message in _inbox.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (message.KindCase == OperateServerMessage.KindOneofCase.Done) break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_beating is not null) await _beating.ConfigureAwait(false);
        await _reading.ConfigureAwait(false);
        _socket.Dispose();
        _send.Dispose();
        _stop.Dispose();
    }

    private async Task BeatAsync(TimeSpan every, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(every);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await SendAsync(new OperateClientMessage { Heartbeat = new OperateHeartbeat() }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The process lets go.
        }
        catch (ControlCliException)
        {
            // The stream ended; reading reports why.
        }
    }

    /// <summary>Reads the server's messages into the inbox; the reason the stream ended, or null for a clean end.</summary>
    private async Task<string?> ReadAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var frame = new MemoryStream();
        string? ended = null;
        try
        {
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (result.CloseStatus is not (null or WebSocketCloseStatus.NormalClosure))
                        ended = string.IsNullOrEmpty(result.CloseStatusDescription) ? $"The operation ended ({result.CloseStatus})." : result.CloseStatusDescription;
                    break;
                }
                await frame.WriteAsync(buffer.AsMemory(0, result.Count), ct).ConfigureAwait(false);
                if (!result.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
                frame.SetLength(0);
                // A failed operation sends its google.rpc.Status, then closes with its message:
                // that parses as no kind and is read from the close.
                var message = s_parser.Parse<OperateServerMessage>(text);
                if (message.KindCase != OperateServerMessage.KindOneofCase.None) _inbox.Writer.TryWrite(message);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (WebSocketException ex)
        {
            ended = $"The operation ended: {ex.Message}";
        }
        _inbox.Writer.TryComplete();
        return ended;
    }
}
