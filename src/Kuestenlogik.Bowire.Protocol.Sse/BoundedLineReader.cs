// Copyright 2026 Küstenlogik
// SPDX-License-Identifier: Apache-2.0

using System.Text;

namespace Kuestenlogik.Bowire.Protocol.Sse;

/// <summary>
/// Reads lines like <see cref="TextReader.ReadLineAsync(CancellationToken)"/>
/// (CRLF, LF or CR end a line), but stops at <c>maxLineChars</c>: a server
/// that sends one endless line is reported, not buffered until memory runs out.
/// </summary>
internal sealed class BoundedLineReader(TextReader reader, int maxLineChars)
{
    private readonly char[] _buffer = new char[8192];
    private readonly StringBuilder _line = new();
    private int _pos;
    private int _len;
    private bool _afterCr;

    /// <summary>
    /// The next line, or <c>Line = null</c> at the end of the stream.
    /// <c>TooLong</c> is set, with no line, when a line passes the limit.
    /// </summary>
    public async ValueTask<(string? Line, bool TooLong)> ReadLineAsync(CancellationToken ct)
    {
        _line.Clear();
        while (true)
        {
            if (_pos == _len)
            {
                _len = await reader.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                _pos = 0;
                if (_len == 0) return (_line.Length > 0 ? _line.ToString() : null, false);
            }

            var c = _buffer[_pos++];
            if (_afterCr)
            {
                _afterCr = false;
                if (c == '\n') continue; // the LF of a CRLF
            }
            if (c == '\n') return (_line.ToString(), false);
            if (c == '\r')
            {
                _afterCr = true;
                return (_line.ToString(), false);
            }
            if (_line.Length >= maxLineChars) return (null, true);
            _line.Append(c);
        }
    }
}
